using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;

namespace SimpleDiscordNet.Hosting;

/// <summary>
/// A WebSocket that encrypts every message it sends and decrypts every message it receives, over another WebSocket,
/// after a <see cref="HostEncryption"/> handshake. A message goes as one or more binary messages (chunks) of at most
/// <see cref="ChunkBytes"/> of payload each: an 8-byte big-endian sequence number, then the AES-GCM sealed chunk (a type
/// byte, 1 text or 2 binary; a flag byte, 1 on a message's last chunk; then the payload) and its 16-byte tag. The
/// number is the nonce; it starts at 1 in each direction and must arrive in order, so a chunk can't be replayed,
/// dropped or reordered unnoticed. Each chunk is checked before the next is read, so a receiver never holds more than
/// one chunk that isn't checked yet, whatever size a message claims to have. A chunk that fails any check, or a
/// message over the size allowed, ends the connection with a WebSocketException. Close frames can't be sealed and pass
/// through as they are, so anyone on the network path could send one. The side that seals its closes (the host) first
/// sends a sealed close notice (type 3: the 2-byte big-endian close code, then the reason in UTF-8), which the receiver
/// keeps as <see cref="SealedCloseStatus"/> instead of passing it on; a close code is the other side's only when it
/// matches. Callers keep the WebSocket rules: one send and one receive at a time, and on a side that seals its closes a
/// close counts as a send.
/// </summary>
internal sealed class EncryptedWebSocket : WebSocket
{
    /// <summary>The most payload one chunk carries.</summary>
    internal const int ChunkBytes = 64 * 1024;

    private const int SequenceSize = 8;
    private const int HeadSize = 2;
    private const byte TextType = 1;
    private const byte BinaryType = 2;
    private const byte CloseType = 3;
    private const byte FinalFlag = 1;
    private const int MaxCloseReasonBytes = 123;
    private const int MaxFrameBytes = SequenceSize + HeadSize + ChunkBytes + HostEncryption.TagSize;

    private readonly WebSocket _inner;
    private readonly AesGcm _send;
    private readonly AesGcm _receive;
    private readonly int _maxMessageBytes;
    private ulong _sent;
    private ulong _received;
    private byte[] _frame = new byte[16 * 1024];
    private int _incomingOffset;
    private int _incomingLength;
    private bool _incomingFinal = true;
    private long _incomingMessageBytes;
    private WebSocketMessageType _incomingType;
    private WebSocketMessageType? _sendingType;
    private readonly bool _sealsCloses;
    private bool _closeNoticeSent;

    /// <param name="inner">The connection, after the handshake.</param>
    /// <param name="sendKey">This side's sending key; wiped here once in use.</param>
    /// <param name="receiveKey">The other side's sending key; wiped here once in use.</param>
    /// <param name="maxMessageBytes">The largest message accepted from the other side, over all its chunks.</param>
    /// <param name="sealsCloses">
    /// True to send a sealed close notice before each close (the host, whose close codes can tell a client to stop).
    /// </param>
    public EncryptedWebSocket(WebSocket inner, byte[] sendKey, byte[] receiveKey, int maxMessageBytes, bool sealsCloses = false)
    {
        _sealsCloses = sealsCloses;
        _inner = inner;
        _send = new AesGcm(sendKey, HostEncryption.TagSize);
        _receive = new AesGcm(receiveKey, HostEncryption.TagSize);
        CryptographicOperations.ZeroMemory(sendKey);
        CryptographicOperations.ZeroMemory(receiveKey);
        _maxMessageBytes = maxMessageBytes;
    }

    public override WebSocketCloseStatus? CloseStatus => _inner.CloseStatus;
    public override string? CloseStatusDescription => _inner.CloseStatusDescription;
    public override WebSocketState State => _inner.State;
    public override string? SubProtocol => _inner.SubProtocol;

    public override void Abort() => _inner.Abort();

    /// <summary>
    /// The close code the other side sent in a sealed close notice, or null when none came. A close frame whose code
    /// isn't this one wasn't sent by the other side, or not as a close it meant.
    /// </summary>
    public int? SealedCloseStatus { get; private set; }

    /// <summary>The reason in the sealed close notice; null when none came.</summary>
    public string? SealedCloseDescription { get; private set; }

    public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        await SendCloseNoticeAsync(closeStatus, statusDescription, cancellationToken).ConfigureAwait(false);
        await _inner.CloseAsync(closeStatus, statusDescription, cancellationToken).ConfigureAwait(false);
    }

    public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        await SendCloseNoticeAsync(closeStatus, statusDescription, cancellationToken).ConfigureAwait(false);
        await _inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>On a side that seals its closes, sends the sealed close notice once, while the connection can still send.</summary>
    private async Task SendCloseNoticeAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        if (!_sealsCloses || _closeNoticeSent || _inner.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        _closeNoticeSent = true;
        string reason = statusDescription ?? string.Empty;
        byte[] payload = new byte[2 + Math.Min(System.Text.Encoding.UTF8.GetByteCount(reason), MaxCloseReasonBytes)];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)closeStatus);
        int written = System.Text.Encoding.UTF8.GetByteCount(reason) <= MaxCloseReasonBytes
            ? System.Text.Encoding.UTF8.GetBytes(reason, payload.AsSpan(2))
            : 0; // a longer reason isn't cut part way through a character: only the code goes
        await _inner.SendAsync(Seal(CloseType, payload.AsSpan(0, 2 + written), true), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _inner.Dispose();
        _send.Dispose();
        _receive.Dispose();
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        => SendAsync(buffer.AsMemory(), messageType, endOfMessage, cancellationToken).AsTask();

    /// <summary>Sends the part as chunks of at most <see cref="ChunkBytes"/>; the last chunk of the message is marked.</summary>
    public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        if (messageType == WebSocketMessageType.Close) throw new ArgumentException("Close with CloseAsync or CloseOutputAsync.", nameof(messageType));
        WebSocketMessageType type = _sendingType ?? messageType;
        _sendingType = endOfMessage ? null : type;
        int offset = 0;
        do
        {
            int count = Math.Min(ChunkBytes, buffer.Length - offset);
            bool final = endOfMessage && offset + count == buffer.Length;
            if (count == 0 && !final) return; // an empty part in the middle of a message: nothing to send
            await _inner.SendAsync(Seal(type == WebSocketMessageType.Text ? TextType : BinaryType, buffer.Span.Slice(offset, count), final), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            offset += count;
        }
        while (offset < buffer.Length);
    }

    private byte[] Seal(byte type, ReadOnlySpan<byte> payload, bool final)
    {
        ulong sequence = ++_sent;
        byte[] frame = new byte[SequenceSize + HeadSize + payload.Length + HostEncryption.TagSize];
        BinaryPrimitives.WriteUInt64BigEndian(frame, sequence);
        Span<byte> body = frame.AsSpan(SequenceSize, HeadSize + payload.Length);
        body[0] = type;
        body[1] = final ? FinalFlag : (byte)0;
        payload.CopyTo(body[HeadSize..]);
        Span<byte> nonce = stackalloc byte[HostEncryption.NonceSize];
        HostEncryption.Nonce(sequence, nonce);
        _send.Encrypt(nonce, body, body, frame.AsSpan(SequenceSize + body.Length), HostEncryption.GatewayLabel);
        return frame;
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        ValueWebSocketReceiveResult result = await ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
        return result.MessageType == WebSocketMessageType.Close
            ? new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, _inner.CloseStatus, _inner.CloseStatusDescription)
            : new WebSocketReceiveResult(result.Count, result.MessageType, result.EndOfMessage);
    }

    public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        while (_incomingLength == 0)
        {
            int length = 0;
            while (true)
            {
                if (length == _frame.Length)
                {
                    // Never more than one chunk: a larger frame is refused before anything else of it is read
                    if (length >= MaxFrameBytes) throw new WebSocketException(WebSocketError.Faulted, "An encrypted chunk is larger than allowed.");
                    Array.Resize(ref _frame, Math.Min(_frame.Length * 2, MaxFrameBytes));
                }
                ValueWebSocketReceiveResult part = await _inner.ReceiveAsync(_frame.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close) return part;
                if (part.MessageType != WebSocketMessageType.Binary)
                    throw new WebSocketException(WebSocketError.InvalidMessageType, "An unencrypted message arrived on an encrypted connection.");
                length += part.Count;
                if (part.EndOfMessage) break;
            }
            if (!Open(length)) continue; // a sealed close notice: kept, and the close frame after it is read next
            // An empty last chunk ends the message; an empty chunk before it carries nothing, so the next is read
            if (_incomingLength == 0 && _incomingFinal) return new ValueWebSocketReceiveResult(0, _incomingType, true);
        }

        int count = Math.Min(buffer.Length, _incomingLength);
        _frame.AsSpan(_incomingOffset, count).CopyTo(buffer.Span);
        _incomingOffset += count;
        _incomingLength -= count;
        return new ValueWebSocketReceiveResult(count, _incomingType, _incomingLength == 0 && _incomingFinal);
    }

    /// <summary>
    /// Checks and decrypts the chunk in the frame buffer in place, and checks it against the message it belongs to.
    /// False for a sealed close notice, which is kept in <see cref="SealedCloseStatus"/> and isn't part of any message.
    /// </summary>
    private bool Open(int length)
    {
        if (length < SequenceSize + HeadSize + HostEncryption.TagSize) throw new WebSocketException(WebSocketError.Faulted, "An encrypted message is too short.");
        ulong sequence = BinaryPrimitives.ReadUInt64BigEndian(_frame);
        if (sequence != _received + 1) throw new WebSocketException(WebSocketError.Faulted, "An encrypted message was replayed, dropped or out of order.");
        Span<byte> body = _frame.AsSpan(SequenceSize, length - SequenceSize - HostEncryption.TagSize);
        Span<byte> nonce = stackalloc byte[HostEncryption.NonceSize];
        HostEncryption.Nonce(sequence, nonce);
        try
        {
            _receive.Decrypt(nonce, body, _frame.AsSpan(length - HostEncryption.TagSize, HostEncryption.TagSize), body, HostEncryption.GatewayLabel);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new WebSocketException(WebSocketError.Faulted, "An encrypted message was changed or sealed with another key.");
        }
        _received = sequence;
        if (body[0] == CloseType)
        {
            if (body[1] != FinalFlag || body.Length < HeadSize + 2 || body.Length > HeadSize + 2 + MaxCloseReasonBytes)
                throw new WebSocketException(WebSocketError.Faulted, "An encrypted close notice is malformed.");
            SealedCloseStatus = BinaryPrimitives.ReadUInt16BigEndian(body[HeadSize..]);
            SealedCloseDescription = System.Text.Encoding.UTF8.GetString(body[(HeadSize + 2)..]);
            return false;
        }
        WebSocketMessageType type = body[0] switch
        {
            TextType => WebSocketMessageType.Text,
            BinaryType => WebSocketMessageType.Binary,
            _ => throw new WebSocketException(WebSocketError.Faulted, "An encrypted message has an unknown type."),
        };
        if (body[1] > FinalFlag) throw new WebSocketException(WebSocketError.Faulted, "An encrypted message has unknown flags.");
        bool continues = !_incomingFinal;
        if (continues && type != _incomingType) throw new WebSocketException(WebSocketError.Faulted, "An encrypted message changed its type part way.");
        _incomingMessageBytes = (continues ? _incomingMessageBytes : 0) + body.Length - HeadSize;
        if (_incomingMessageBytes > _maxMessageBytes) throw new WebSocketException(WebSocketError.Faulted, "An encrypted message is larger than allowed.");
        _incomingType = type;
        _incomingFinal = body[1] == FinalFlag;
        _incomingOffset = SequenceSize + HeadSize;
        _incomingLength = body.Length - HeadSize;
        return true;
    }
}
