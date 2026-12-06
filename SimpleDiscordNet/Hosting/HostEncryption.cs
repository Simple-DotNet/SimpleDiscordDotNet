using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Sharding;

namespace SimpleDiscordNet.Hosting;

/// <summary>
/// This library's own encryption between a host (ServerHosting) and its client bots on plain http:// and ws://
/// addresses, which a client turns on with DiscordBot.Builder.WithEncryptedPlainConnections.
/// <para><b>Keys.</b> The host keeps only the SHA-256 of each client key; the client works out the same hash from its
/// key. From that hash both sides derive, with HMAC-SHA256 and fixed labels, a signing key and a client ID. The ID names
/// the client on the wire; neither it nor anything else sent gives the hash, the signing key or the client key.</para>
/// <para><b>Handshake.</b> The client sends a hello: its ID, a new ECDH P-256 public key, its clock, a one-off number and
/// an HMAC-SHA256 signature over them with the signing key. The host refuses an unknown ID, a bad signature, a clock more
/// than <see cref="MaxClockDifference"/> off or a number it has seen. It answers with a session ID, its own new P-256
/// public key and the session's lifetime, signed over those and the client's key and number, so the answer can't be
/// moved to another hello. Both sides then derive two AES-256 keys, one per direction, with HKDF-SHA256 from the ECDH
/// secret (salt: HMAC of both public keys under the signing key; info: a label and the session ID). The key pairs are
/// thrown away, so recorded traffic stays unreadable if the client key leaks later. Someone without the client key can't
/// sign a hello or an answer, so can't take part or sit in the middle.</para>
/// <para><b>REST.</b> The hello goes to POST {REST address}<see cref="HelloRoute"/>. Each call then goes to POST
/// {REST address}<see cref="CallRoute"/>, with the session ID and a sequence number in headers and the real request
/// (method, path and query, headers, body: see <see cref="WriteRequest"/>) AES-GCM encrypted in the body. The nonce is
/// the sequence number, which the host accepts once (a window of the last 1024), and the session ID is bound in as
/// associated data. The reply (status, headers, body) comes back the same way under the other key with the same
/// number. The client also names itself in <see cref="ClientHeader"/>. A call the host refuses before carrying it out
/// gets a status other than 200, the reason in <see cref="ErrorHeader"/> and a signature in <see cref="RefusalHeader"/>
/// over the status, the reason and the request (see <see cref="RefusalSignature(byte[], int, string, string, string, string, long, byte[])"/>).
/// The client takes a non-200 answer only when that signature checks out, and otherwise treats it as a failed
/// connection, since anyone on the way could have sent it. Only a signed "session" refusal (unknown or ended session)
/// makes it agree a new session and send the call once more: the host says it didn't carry it out.</para>
/// <para><b>Gateway.</b> The client opens the WebSocket with the <see cref="GatewayHeader"/> header. Right after the
/// upgrade, before Discord's HELLO, it sends the hello as one binary message and gets the answer as one binary message.
/// From then on every message both ways goes as binary chunks of at most 64 KiB of payload (see
/// <see cref="EncryptedWebSocket"/>): an 8-byte sequence number, then the AES-GCM sealed message type, a last-chunk
/// flag and the payload. Numbers start at 1 in each direction and must come in order, so nothing can be replayed,
/// dropped or reordered unnoticed, and each chunk is checked before more is read. The keys last as long as the
/// connection; each reconnect agrees new ones.</para>
/// <para><b>What stays visible:</b> the two fixed routes, the gateway address and header, the client ID (also in each
/// hello), the session ID, sequence numbers, refusal reasons, sizes, timing, and WebSocket close codes.</para>
/// </summary>
internal static class HostEncryption
{
    /// <summary>The key exchange for REST, after the REST address (/api/v10).</summary>
    public const string HelloRoute = "/sdn-encryption/hello";

    /// <summary>Every encrypted REST call, after the REST address.</summary>
    public const string CallRoute = "/sdn-encryption/call";

    /// <summary>The header a client sends on the WebSocket upgrade to ask for encryption, with <see cref="Version"/>.</summary>
    public const string GatewayHeader = "X-SDN-Encryption";

    public const string Version = "1";
    public const string SessionHeader = "X-SDN-Session";
    public const string SequenceHeader = "X-SDN-Sequence";

    /// <summary>
    /// Why the host refused an encrypted call: "session" (unknown or ended: agree a new one), "replay" (a number already
    /// used), "old" (a number older than the last 1024, so whether it was used can't be told), "invalid", "size",
    /// "method", "busy" (too many request bodies in memory: try again shortly) or "stopping"; or a handshake:
    /// "handshake", "required" or <see cref="PendingError"/>.
    /// </summary>
    public const string ErrorHeader = "X-SDN-Encryption-Error";

    /// <summary>The client's ID on each encrypted call, so the host can sign a refusal even for a session it doesn't know.</summary>
    public const string ClientHeader = "X-SDN-Client";

    /// <summary>The host's signature on a refused encrypted call (see <see cref="RefusalSignature"/>).</summary>
    public const string RefusalHeader = "X-SDN-Refusal";

    public const string Rest = "rest";
    public const string Gateway = "gateway";

    /// <summary>How long a REST session lasts; the client agrees a new one before then.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(1);

    /// <summary>Extra time the host keeps a REST session, so calls already on their way when it is renewed still work.</summary>
    public static readonly TimeSpan SessionGrace = TimeSpan.FromMinutes(5);

    /// <summary>REST sessions one client may hold at once; a new one replaces its oldest.</summary>
    public const int MaxSessionsPerClient = 8;

    /// <summary>The largest difference allowed between a hello's time and the host's clock.</summary>
    public static readonly TimeSpan MaxClockDifference = TimeSpan.FromMinutes(10);

    /// <summary>How long the gateway waits for the other side's handshake message.</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    public const int MaxHelloBytes = 4096;

    /// <summary>Room an encrypted call needs on top of its body: method, path, headers and the tag.</summary>
    public const int EnvelopeOverhead = 64 * 1024;

    private const int MaxTargetLength = 8192;
    private const int MaxHeaders = 100;
    private const int MaxHeaderBytes = 32 * 1024;
    internal const int TagSize = 16;
    internal const int NonceSize = 12;
    private const byte EnvelopeVersion = 1;

    private static ReadOnlySpan<byte> SlowLabel => "SimpleDiscordNet.HostEncryption.v1.slow"u8;
    private static ReadOnlySpan<byte> SignLabel => "SimpleDiscordNet.HostEncryption.v1.sign"u8;
    private static ReadOnlySpan<byte> IdLabel => "SimpleDiscordNet.HostEncryption.v1.id"u8;
    private static ReadOnlySpan<byte> SessionLabel => "SimpleDiscordNet.HostEncryption.v1.session."u8;
    private static ReadOnlySpan<byte> RequestLabel => "SimpleDiscordNet.HostEncryption.v1.request."u8;
    private static ReadOnlySpan<byte> ResponseLabel => "SimpleDiscordNet.HostEncryption.v1.response."u8;
    internal static ReadOnlySpan<byte> GatewayLabel => "SimpleDiscordNet.HostEncryption.v1.gateway"u8;

    // ----- Keys -----

    /// <summary>The SHA-256 of a client key's UTF-8 bytes: what the host stores (ServerHosting keeps it as hex).</summary>
    public static byte[] KeyHash(string clientKey) => SHA256.HashData(Encoding.UTF8.GetBytes(clientKey));

    /// <summary>
    /// PBKDF2-SHA256 rounds between the key hash and the handshake's ID and signing key. Both are seen on the wire (the
    /// ID as sent, the key through the hello's signature), so a recorded handshake lets someone test guesses of the
    /// client key; these rounds make each guess cost about 10 ms (measured 10.6 ms on one core). Random keys from
    /// ServerHosting.NewClientKey() can't be guessed at any cost; this protects keys an owner chose.
    /// </summary>
    internal const int KeyRounds = 100_000;

    /// <summary>The slow key the ID and signing key come from: <see cref="KeyRounds"/> rounds of PBKDF2 over the key hash.</summary>
    private static byte[] SlowKey(ReadOnlySpan<byte> keyHash)
        => Rfc2898DeriveBytes.Pbkdf2(keyHash, SlowLabel, KeyRounds, HashAlgorithmName.SHA256, 32);

    /// <summary>
    /// The ID that names a client on the wire and the key both sides sign the handshake with, from the key hash. Slow
    /// (<see cref="KeyRounds"/>), so each side works it out once per client and keeps it.
    /// </summary>
    public static (string Id, byte[] SigningKey) Credentials(ReadOnlySpan<byte> keyHash)
    {
        byte[] slow = SlowKey(keyHash);
        try
        {
            return (Convert.ToHexString(HMACSHA256.HashData(slow, IdLabel)), HMACSHA256.HashData(slow, SignLabel));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(slow);
        }
    }

    /// <summary>The ID and signing key for a client key, as the client works them out (slow: see <see cref="Credentials"/>).</summary>
    public static (string Id, byte[] SigningKey) ClientCredentials(string clientKey)
    {
        byte[] hash = KeyHash(clientKey);
        try
        {
            return Credentials(hash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    /// <summary>The <see cref="ErrorHeader"/> value of a hello the host can't check yet: it is still working out that client's ID.</summary>
    public const string PendingError = "pending";

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    // ----- Handshake -----

    /// <summary>A client's hello, as read by the host. The signature is checked separately, once the client is known.</summary>
    internal sealed record Hello(string Kind, string Id, byte[] PublicKey, long TimeMs, string Nonce, string Signature);

    /// <summary>The host's answer, as read by the client.</summary>
    internal sealed record HelloReply(string Session, byte[] PublicKey, int LifetimeSeconds, string Signature);

    public static byte[] WriteHello(string kind, string id, byte[] publicKey, long timeMs, string nonce, byte[] signingKey) => Json(json =>
    {
        json.WriteStartObject();
        json.WriteNumber("v", 1);
        json.WriteString("kind", kind);
        json.WriteString("id", id);
        json.WriteString("key", Convert.ToBase64String(publicKey));
        json.WriteNumber("time", timeMs);
        json.WriteString("nonce", nonce);
        json.WriteString("sig", HelloSignature(signingKey, kind, id, publicKey, timeMs, nonce));
        json.WriteEndObject();
    });

    public static byte[] WriteReply(string session, byte[] hostPublicKey, int lifetimeSeconds, Hello hello, byte[] signingKey) => Json(json =>
    {
        json.WriteStartObject();
        json.WriteNumber("v", 1);
        json.WriteString("session", session);
        json.WriteString("key", Convert.ToBase64String(hostPublicKey));
        json.WriteNumber("lifetime_seconds", lifetimeSeconds);
        json.WriteString("sig", ReplySignature(signingKey, hello.Kind, session, hostPublicKey, hello.PublicKey, hello.Nonce, lifetimeSeconds));
        json.WriteEndObject();
    });

    public static Hello? ReadHello(ReadOnlySpan<byte> utf8)
    {
        try
        {
            Utf8JsonReader reader = new(utf8);
            using JsonDocument doc = JsonDocument.ParseValue(ref reader);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Int(root, "v") != 1) return null;
            string? kind = Text(root, "kind"), id = Text(root, "id"), key = Text(root, "key"), nonce = Text(root, "nonce"), sig = Text(root, "sig");
            if (kind is not (Rest or Gateway) || id is null || key is null || nonce is null || sig is null) return null;
            if (!root.TryGetProperty("time", out JsonElement time) || time.ValueKind != JsonValueKind.Number || !time.TryGetInt64(out long timeMs)) return null;
            if (id.Length != 64 || nonce.Length is < 16 or > 64 || sig.Length != 64) return null;
            return new Hello(kind, id, Convert.FromBase64String(key), timeMs, nonce, sig);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null; // InvalidOperationException: a string that isn't valid UTF-8, which parsing lets through and reading as text doesn't
        }
    }

    public static HelloReply? ReadReply(ReadOnlySpan<byte> utf8)
    {
        try
        {
            Utf8JsonReader reader = new(utf8);
            using JsonDocument doc = JsonDocument.ParseValue(ref reader);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Int(root, "v") != 1) return null;
            string? session = Text(root, "session"), key = Text(root, "key"), sig = Text(root, "sig");
            int? lifetime = Int(root, "lifetime_seconds");
            if (session is null || key is null || sig is null || lifetime is null || session.Length is 0 or > 64) return null;
            return new HelloReply(session, Convert.FromBase64String(key), lifetime.Value, sig);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null; // InvalidOperationException: a string that isn't valid UTF-8, which parsing lets through and reading as text doesn't
        }
    }

    public static bool HelloSigned(Hello hello, byte[] signingKey)
        => SameText(hello.Signature, HelloSignature(signingKey, hello.Kind, hello.Id, hello.PublicKey, hello.TimeMs, hello.Nonce));

    public static bool ReplySigned(HelloReply reply, string kind, byte[] clientPublicKey, string clientNonce, byte[] signingKey)
        => SameText(reply.Signature, ReplySignature(signingKey, kind, reply.Session, reply.PublicKey, clientPublicKey, clientNonce, reply.LifetimeSeconds));

    /// <summary>
    /// The host's signature on a refused encrypted call, with the client's signing key: over the status and reason and
    /// over the request as the host got it (method, session and sequence headers, Content-Length or -1, and the SHA-256
    /// of the body when the host read it, or "-"). The client checks it against the request it sent, so a refusal made
    /// up on the way, or one the host gave for another request, isn't taken.
    /// </summary>
    public static string RefusalSignature(byte[] signingKey, int status, string reason, string method, string session, string sequence, long contentLength, ReadOnlySpan<byte> body, bool bodyRead)
        => Sign(signingKey, "refusal", status.ToString(CultureInfo.InvariantCulture), reason, method, session, sequence, contentLength.ToString(CultureInfo.InvariantCulture),
            bodyRead ? Convert.ToHexString(SHA256.HashData(body)) : "-");

    /// <inheritdoc cref="RefusalSignature(byte[], int, string, string, string, string, long, ReadOnlySpan{byte}, bool)"/>
    public static string RefusalSignature(byte[] signingKey, int status, string reason, string method, string session, string sequence, long contentLength, byte[]? body)
        => RefusalSignature(signingKey, status, reason, method, session, sequence, contentLength, body, body is not null);

    /// <summary>True when <paramref name="signature"/> is the host's signature for a refusal of the request described.</summary>
    public static bool RefusalSigned(string? signature, byte[] signingKey, int status, string reason, string method, string session, string sequence, long contentLength,
        ReadOnlySpan<byte> body, bool bodyRead)
        => signature is not null && SameText(signature, RefusalSignature(signingKey, status, reason, method, session, sequence, contentLength, body, bodyRead));

    public static bool IsFresh(long timeMs) => Math.Abs(NowMs() - timeMs) <= (long)MaxClockDifference.TotalMilliseconds;

    /// <summary>The two AES-256 keys, client-to-host and host-to-client. Throws CryptographicException for a key that isn't P-256.</summary>
    public static (byte[] ClientToHost, byte[] HostToClient) DeriveKeys(ECDiffieHellman own, byte[] otherPublicKey, byte[] clientPublicKey, byte[] hostPublicKey, byte[] signingKey, string session)
    {
        byte[] salt = HMACSHA256.HashData(signingKey, (byte[])[.. clientPublicKey, .. hostPublicKey]);
        byte[] info = [.. SessionLabel, .. Encoding.ASCII.GetBytes(session)];
        return ClusterCrypto.DeriveKeys(own, otherPublicKey, salt, info);
    }

    private static string HelloSignature(byte[] signingKey, string kind, string id, byte[] publicKey, long timeMs, string nonce)
        => Sign(signingKey, "hello", kind, id, Convert.ToBase64String(publicKey), timeMs.ToString(CultureInfo.InvariantCulture), nonce);

    private static string ReplySignature(byte[] signingKey, string kind, string session, byte[] hostPublicKey, byte[] clientPublicKey, string clientNonce, int lifetimeSeconds)
        => Sign(signingKey, "reply", kind, session, Convert.ToBase64String(hostPublicKey), Convert.ToBase64String(clientPublicKey), clientNonce,
            lifetimeSeconds.ToString(CultureInfo.InvariantCulture));

    private static string Sign(byte[] signingKey, params string[] parts)
        => Convert.ToHexString(HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes("SimpleDiscordNet.HostEncryption.v1\n" + string.Join('\n', parts))));

    private static bool SameText(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a.ToUpperInvariant()), Encoding.ASCII.GetBytes(b));

    private static string? Text(JsonElement root, string name)
        => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement root, string name)
        => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) ? n : null;

    private static byte[] Json(Action<Utf8JsonWriter> write)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter json = new(buffer)) write(json);
        return buffer.WrittenSpan.ToArray();
    }

    // ----- Sealing -----

    /// <summary>The 12-byte AES-GCM nonce for a sequence number: four zero bytes, then the number big-endian.</summary>
    internal static void Nonce(ulong sequence, Span<byte> nonce)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], sequence);
    }

    public static byte[] RequestContext(string session) => [.. RequestLabel, .. Encoding.ASCII.GetBytes(session)];

    public static byte[] ResponseContext(string session) => [.. ResponseLabel, .. Encoding.ASCII.GetBytes(session)];

    /// <summary>Encrypts with the sequence number as nonce: the encrypted bytes, then the 16-byte tag.</summary>
    public static byte[] Seal(byte[] key, ulong sequence, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> context)
    {
        byte[] sealedBytes = new byte[plain.Length + TagSize];
        Span<byte> nonce = stackalloc byte[NonceSize];
        Nonce(sequence, nonce);
        using AesGcm aes = new(key, TagSize);
        aes.Encrypt(nonce, plain, sealedBytes.AsSpan(0, plain.Length), sealedBytes.AsSpan(plain.Length), context);
        return sealedBytes;
    }

    /// <summary>Decrypts what <see cref="Seal"/> made, or null if it was changed, or sealed with another key, number or context.</summary>
    public static byte[]? Open(byte[] key, ulong sequence, ReadOnlySpan<byte> sealedBytes, ReadOnlySpan<byte> context)
    {
        if (sealedBytes.Length < TagSize) return null;
        byte[] plain = new byte[sealedBytes.Length - TagSize];
        Span<byte> nonce = stackalloc byte[NonceSize];
        Nonce(sequence, nonce);
        try
        {
            using AesGcm aes = new(key, TagSize);
            aes.Decrypt(nonce, sealedBytes[..plain.Length], sealedBytes[plain.Length..], plain, context);
            return plain;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }

    // ----- What a REST call carries -----

    /// <summary>A REST call or reply as carried inside the encryption.</summary>
    internal sealed record Envelope(string Method, string Target, int Status, IReadOnlyList<KeyValuePair<string, string>> Headers, ReadOnlyMemory<byte> Body);

    /// <summary>
    /// A call: version byte, method and target (path and query after the REST address), header count and each header
    /// (name, value), then the body's length and the body. Strings are UTF-8 with a 2-byte big-endian length.
    /// </summary>
    public static byte[] WriteRequest(string method, string target, IReadOnlyList<KeyValuePair<string, string>> headers, ReadOnlySpan<byte> body)
    {
        ArrayBufferWriter<byte> buffer = new(body.Length + 512);
        buffer.GetSpan(1)[0] = EnvelopeVersion;
        buffer.Advance(1);
        WriteString(buffer, method);
        WriteString(buffer, target);
        WriteRest(buffer, headers, body);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>A reply: version byte, status (2 bytes), then headers and body as in <see cref="WriteRequest"/>.</summary>
    public static byte[] WriteResponse(int status, IReadOnlyList<KeyValuePair<string, string>> headers, ReadOnlySpan<byte> body)
    {
        ArrayBufferWriter<byte> buffer = new(body.Length + 256);
        Span<byte> head = buffer.GetSpan(3);
        head[0] = EnvelopeVersion;
        BinaryPrimitives.WriteUInt16BigEndian(head[1..], (ushort)status);
        buffer.Advance(3);
        WriteRest(buffer, headers, body);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Reads a call; null when it is malformed or breaks the limits a plain request has.</summary>
    public static Envelope? ReadRequest(ReadOnlyMemory<byte> plain)
    {
        ReadOnlySpan<byte> span = plain.Span;
        int at = 0;
        if (span.Length < 1 || span[at++] != EnvelopeVersion) return null;
        string? method = ReadString(span, ref at);
        string? target = ReadString(span, ref at);
        if (method is null || target is null || method.Length is 0 or > 16 || !method.All(char.IsAsciiLetterUpper)) return null;
        if (target.Length is 0 or > MaxTargetLength || target[0] != '/' || target.Any(static c => c is < '!' or > '~')) return null;
        return ReadRest(plain, at, method, target, 0);
    }

    /// <summary>Reads a reply; null when it is malformed.</summary>
    public static Envelope? ReadResponse(ReadOnlyMemory<byte> plain)
    {
        ReadOnlySpan<byte> span = plain.Span;
        if (span.Length < 3 || span[0] != EnvelopeVersion) return null;
        int status = BinaryPrimitives.ReadUInt16BigEndian(span[1..]);
        if (status is < 100 or > 599) return null;
        return ReadRest(plain, 3, string.Empty, string.Empty, status);
    }

    private static void WriteRest(ArrayBufferWriter<byte> buffer, IReadOnlyList<KeyValuePair<string, string>> headers, ReadOnlySpan<byte> body)
    {
        BinaryPrimitives.WriteUInt16BigEndian(buffer.GetSpan(2), (ushort)headers.Count);
        buffer.Advance(2);
        foreach ((string name, string value) in headers)
        {
            WriteString(buffer, name);
            WriteString(buffer, value);
        }
        BinaryPrimitives.WriteInt32BigEndian(buffer.GetSpan(4), body.Length);
        buffer.Advance(4);
        buffer.Write(body);
    }

    private static Envelope? ReadRest(ReadOnlyMemory<byte> plain, int at, string method, string target, int status)
    {
        ReadOnlySpan<byte> span = plain.Span;
        if (span.Length - at < 2) return null;
        int count = BinaryPrimitives.ReadUInt16BigEndian(span[at..]);
        at += 2;
        if (count > MaxHeaders) return null;
        List<KeyValuePair<string, string>> headers = new(count);
        int headerBytes = 0;
        for (int i = 0; i < count; i++)
        {
            string? name = ReadString(span, ref at);
            string? value = ReadString(span, ref at);
            if (name is null || value is null || name.Length == 0 || !name.All(IsTokenChar) || value.Any(static c => c is '\r' or '\n' or '\0')) return null;
            headerBytes += name.Length + value.Length;
            if (headerBytes > MaxHeaderBytes) return null;
            headers.Add(new(name, value));
        }
        if (span.Length - at < 4) return null;
        int length = BinaryPrimitives.ReadInt32BigEndian(span[at..]);
        at += 4;
        if (length < 0 || length != span.Length - at) return null;
        return new Envelope(method, target, status, headers, plain.Slice(at, length));
    }

    private static bool IsTokenChar(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);

    private static void WriteString(ArrayBufferWriter<byte> buffer, string text)
    {
        int length = Encoding.UTF8.GetByteCount(text);
        if (length > ushort.MaxValue) throw new ArgumentException("A method, path or header is too long to send.");
        Span<byte> span = buffer.GetSpan(2 + length);
        BinaryPrimitives.WriteUInt16BigEndian(span, (ushort)length);
        Encoding.UTF8.GetBytes(text, span[2..]);
        buffer.Advance(2 + length);
    }

    private static string? ReadString(ReadOnlySpan<byte> span, ref int at)
    {
        if (span.Length - at < 2) return null;
        int length = BinaryPrimitives.ReadUInt16BigEndian(span[at..]);
        at += 2;
        if (span.Length - at < length) return null;
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(span.Slice(at, length));
        }
        catch (ArgumentException)
        {
            return null;
        }
        at += length;
        return text;
    }
}

/// <summary>
/// Which sequence numbers of a session were already used, so each is accepted once. Numbers may arrive out of order
/// (calls run side by side), within a window of the last <see cref="Size"/> numbers; older ones are refused.
/// </summary>
internal sealed class ReplayWindow
{
    public const int Size = 1024;
    private readonly ulong[] _bits = new ulong[Size / 64];
    private readonly Lock _gate = new();
    private ulong _highest;

    /// <summary>What <see cref="Take"/> found.</summary>
    public enum Use
    {
        /// <summary>Not used before: recorded now.</summary>
        Accepted,

        /// <summary>Used before (or 0).</summary>
        Used,

        /// <summary>Older than the window, so whether it was used can't be told.</summary>
        TooOld,
    }

    /// <summary>Records the number; false if it was used before, is 0 or is too old.</summary>
    public bool TryUse(ulong sequence) => Take(sequence) == Use.Accepted;

    /// <summary>Records the number if it wasn't used before, and says which it was.</summary>
    public Use Take(ulong sequence)
    {
        if (sequence == 0) return Use.Used;
        lock (_gate)
        {
            if (sequence > _highest)
            {
                if (sequence - _highest >= Size) Array.Clear(_bits);
                else for (ulong n = _highest + 1; n < sequence; n++) Set(n, false);
                _highest = sequence;
                Set(sequence, true);
                return Use.Accepted;
            }
            if (_highest - sequence >= Size) return Use.TooOld;
            if (IsSet(sequence)) return Use.Used;
            Set(sequence, true);
            return Use.Accepted;
        }
    }

    private bool IsSet(ulong n) => (_bits[(int)(n % Size / 64)] & (1UL << (int)(n % 64))) != 0;

    private void Set(ulong n, bool value)
    {
        ref ulong word = ref _bits[(int)(n % Size / 64)];
        ulong bit = 1UL << (int)(n % 64);
        word = value ? word | bit : word & ~bit;
    }
}
