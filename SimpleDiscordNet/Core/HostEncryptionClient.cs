using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Sharding;

namespace SimpleDiscordNet.Core;

/// <summary>
/// Refused by the host in this library's encryption handshake. For the gateway, <see cref="CloseCode"/> is the code the
/// host closed with (4004 when it refused the client key); 0 when the host doesn't offer the encryption.
/// </summary>
internal sealed class HostEncryptionRefusedException(string message, int closeCode = 0) : IOException(message)
{
    public int CloseCode { get; } = closeCode;
}

/// <summary>
/// A client's side of <see cref="HostEncryption"/>, turned on with builder.WithEncryptedPlainConnections(). It covers
/// only the custom http:// REST address and ws:// gateway address (their host and port), never Discord's addresses
/// and never https:// or wss:// (TLS protects those). There is no fall back: a host that doesn't offer the encryption,
/// or refuses the client key, gets no unencrypted call or connection.
/// </summary>
internal sealed class HostEncryptionClient
{
    /// <summary>
    /// The largest gateway message accepted from the host, over all its chunks. Each chunk is checked as it arrives
    /// (see EncryptedWebSocket), so nothing unchecked of that size is held.
    /// </summary>
    internal const int MaxGatewayMessageBytes = 128 * 1024 * 1024;

    /// <summary>The largest handshake answer read from the host.</summary>
    private const int MaxReplyBytes = 64 * 1024;

    /// <summary>
    /// The largest sealed answer to a REST call read from the host: the largest reply the host passes on from Discord
    /// (a raw call reads at most 16 MiB) plus room for the envelope.
    /// </summary>
    internal const int MaxSealedReplyBytes = Rest.RestClient.MaxRawResponseBytes + HostEncryption.EnvelopeOverhead;

    // Not carried inside the encryption: the session names the client, and the rest belong to the outer request
    private static readonly HashSet<string> SkippedHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "Authorization", "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Upgrade", "Expect", "Content-Length", "Proxy-Authorization", "Proxy-Connection" };

    private readonly Uri? _rest;
    private readonly string? _restBase; // the REST address without a trailing slash
    private readonly string? _restPath;
    private readonly Uri? _gateway;
    private readonly ConcurrentDictionary<string, RestSession> _sessions = new(StringComparer.Ordinal);
    // One per client ID, so one client's handshake (which may wait minutes for a host still starting) never holds up
    // another's. Not disposed: none of them hands out its wait handle, so there is nothing to free
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _handshakes = new(StringComparer.Ordinal);

    /// <summary>Each client key's ID and signing key, worked out once (slow on purpose: see HostEncryption.KeyRounds).</summary>
    private readonly ConcurrentDictionary<string, (string Id, byte[] SigningKey)> _credentials = new(StringComparer.Ordinal);

    /// <summary>How long a handshake keeps asking while the host is still working out client IDs (just started, or the client was just added).</summary>
    private static readonly TimeSpan PendingWait = TimeSpan.FromMinutes(3);

    /// <summary>
    /// How long a call keeps being sent again while the host answers "pending" (still working out client IDs) or a signed
    /// "busy". For tests: shortened.
    /// </summary>
    internal TimeSpan HeldBackWait { get; set; } = PendingWait;

    /// <summary>The longest wait honoured from a Retry-After before a call is sent again.</summary>
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

    /// <summary>For tests: how the client waits before sending a held-back call again.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = static (time, ct) => Task.Delay(time, ct);

    /// <summary>
    /// True for an answer that says the call wasn't taken yet and may be sent again as it was: "pending" (unsigned: the
    /// host can't sign before it knows the client's key) or a signed "busy". Both are 503.
    /// </summary>
    private static bool IsHeldBack(HttpResponseMessage response, string? reason, bool signed)
        => response.StatusCode == HttpStatusCode.ServiceUnavailable
           && (reason == "busy" ? signed : reason == HostEncryption.PendingError && !signed);

    /// <summary>The ID and signing key for a client key, worked out on first use and kept. Kept under a hash of the key hash, not the key.</summary>
    private (string Id, byte[] SigningKey) Credentials(string clientKey)
    {
        byte[] hash = HostEncryption.KeyHash(clientKey);
        try
        {
            string name = Convert.ToHexString(SHA256.HashData(hash));
            if (_credentials.TryGetValue(name, out (string Id, byte[] SigningKey) known)) return known;
            return _credentials.GetOrAdd(name, HostEncryption.Credentials(hash)); // two first calls at once may both work it out
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    private HostEncryptionClient(Uri? rest, Uri? gateway)
    {
        _rest = rest;
        _restBase = rest?.GetLeftPart(UriPartial.Path).TrimEnd('/');
        _restPath = rest?.AbsolutePath.TrimEnd('/');
        _gateway = gateway;
    }

    /// <summary>
    /// The encryption for the custom addresses, or null when it is off or no custom address is a plain http:// or ws://
    /// address outside Discord's domains (https and wss are already encrypted, so there is nothing to do).
    /// </summary>
    public static HostEncryptionClient? Create(bool enabled, string? customRest, Uri? customGateway)
    {
        if (!enabled) return null;
        Uri? rest = customRest is not null && Uri.TryCreate(customRest, UriKind.Absolute, out Uri? r) && IsPlain(r, "http") ? r : null;
        Uri? gateway = customGateway is not null && IsPlain(customGateway, "ws") ? customGateway : null;
        return rest is null && gateway is null ? null : new HostEncryptionClient(rest, gateway);
    }

    private static bool IsPlain(Uri address, string scheme)
        => string.Equals(address.Scheme, scheme, StringComparison.OrdinalIgnoreCase) && !HostCertificateTrust.IsDiscord(address.IdnHost);

    /// <summary>For tests: REST sessions agreed so far, one per client key.</summary>
    internal int RestSessions => _sessions.Count;

    /// <summary>True for a call to the custom http:// REST address's host and port.</summary>
    public bool AppliesToRest(Uri address) => _rest is not null && SameServer(address, _rest, "http");

    /// <summary>True for a connection to the custom ws:// gateway address's host and port.</summary>
    public bool AppliesToGateway(Uri address) => _gateway is not null && SameServer(address, _gateway, "ws");

    private static bool SameServer(Uri address, Uri custom, string scheme)
        => address.IsAbsoluteUri && string.Equals(address.Scheme, scheme, StringComparison.OrdinalIgnoreCase)
           && address.Port == custom.Port && string.Equals(address.IdnHost, custom.IdnHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>The handler for REST calls: <paramref name="inner"/> as it is when <paramref name="encryption"/> is null, else one that encrypts calls to the custom http:// address.</summary>
    public static HttpMessageHandler Handler(HostEncryptionClient? encryption, HttpMessageHandler inner)
        => encryption is null ? inner : new EncryptingHandler(encryption, inner);

    // ----- REST -----

    /// <summary>
    /// How far a new sequence number may run ahead of the oldest call still waiting for its answer. Below the host's
    /// window (<see cref="ReplayWindow.Size"/>), so a call of this client always reaches the host inside it, and the
    /// host's "old" refusal only ever meets a delayed copy.
    /// </summary>
    internal const int MaxSequenceSpread = ReplayWindow.Size - 24;

    /// <summary>An agreed REST session: its ID, keys, the sequence numbers of calls waiting for answers and when to agree a new one.</summary>
    internal sealed class RestSession(string id, byte[] sendKey, byte[] receiveKey, long renewAt)
    {
        private readonly Lock _gate = new();
        private readonly SortedSet<ulong> _waiting = [];
        private ulong _next = 1;
        private TaskCompletionSource? _room;
        public string Id { get; } = id;
        public byte[] SendKey { get; } = sendKey;
        public byte[] ReceiveKey { get; } = receiveKey;
        public bool Due => Environment.TickCount64 >= renewAt;

        /// <summary>
        /// The next sequence number, once it is less than <see cref="MaxSequenceSpread"/> past the oldest call still
        /// waiting (calls wait for that one's answer otherwise). Give it back with <see cref="Done"/>.
        /// </summary>
        public async ValueTask<ulong> TakeAsync(CancellationToken ct)
        {
            while (true)
            {
                Task room;
                lock (_gate)
                {
                    if (_waiting.Count == 0 || _next - _waiting.Min < MaxSequenceSpread)
                    {
                        ulong sequence = _next++;
                        _waiting.Add(sequence);
                        return sequence;
                    }
                    _room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    room = _room.Task;
                }
                await room.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        /// <summary>The call with this number was answered (or failed): it no longer holds numbers back.</summary>
        public void Done(ulong sequence)
        {
            TaskCompletionSource? room;
            lock (_gate)
            {
                _waiting.Remove(sequence);
                room = _room;
                _room = null;
            }
            room?.TrySetResult();
        }
    }

    private delegate Task<HttpResponseMessage> Sender(HttpRequestMessage request, CancellationToken ct);

    /// <summary>
    /// Sends one call encrypted: the method, path, query, headers and body sealed inside a POST to the call route. The
    /// answer is taken only when it decrypts (200) or is a refusal signed by the host for this request (see
    /// <see cref="HostEncryption.RefusalSignature(byte[], int, string, string, string, string, long, byte[])"/>); a signed
    /// refusal is passed on as the host sent it. A signed "session" refusal (the host no longer knows the session: it
    /// ended or the host restarted) makes the client agree a new session and send the call once more, since the host
    /// says it didn't carry it out. A call the host answers "pending" (it is still working out client IDs, so it can't
    /// sign) or with a signed "busy" is sent again after the wait the host names, up to <see cref="HeldBackWait"/>, as
    /// it was: the same session, number and bytes, so that if an earlier delivery of it ran (a refusal is signed the
    /// same for a copy of the call as for the call, and an unsigned one may be anyone's) the host refuses this one as a
    /// replay, which is reported below, and it never runs twice. Nothing else is sent twice. Throws HttpRequestException
    /// when the host doesn't offer the encryption, refuses the key, sends a reply that doesn't decrypt or is larger than
    /// <see cref="MaxSealedReplyBytes"/>, answers with an unsigned refusal, which anyone on the way could have sent (the
    /// call may or may not have run), with a signed "replay" or "old" refusal: the host had already taken a copy of
    /// this call sent by something else first, or got this one too late to tell, and a copy may have run, or with a
    /// signed "stopping" (or a "busy" that lasts past the wait), which is read the same way. A sequence
    /// number is taken only within <see cref="MaxSequenceSpread"/> of the oldest call still waiting, so a call that isn't
    /// held up on the way always reaches the host inside its window.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Sender send, CancellationToken ct)
    {
        Uri address = request.RequestUri!;
        if (!address.AbsolutePath.StartsWith(_restPath + "/", StringComparison.Ordinal))
            throw new HttpRequestException($"Only REST calls under {_rest} are encrypted; {address.GetLeftPart(UriPartial.Path)} isn't, and isn't sent unencrypted.");
        string target = address.PathAndQuery[_restPath!.Length..];
        string clientKey = ClientKey(request);
        (string clientId, byte[] signingKey) = Credentials(clientKey);

        List<KeyValuePair<string, string>> headers = [];
        foreach ((string name, HeaderStringValues values) in request.Headers.NonValidated)
            if (!SkippedHeaders.Contains(name)) headers.Add(new(name, values.ToString()));
        byte[] body = [];
        if (request.Content is { } content)
        {
            foreach ((string name, HeaderStringValues values) in content.Headers.NonValidated)
                if (!SkippedHeaders.Contains(name)) headers.Add(new(name, values.ToString()));
            body = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        byte[] call = HostEncryption.WriteRequest(request.Method.Method, target, headers, body);

        RestSession? stale = null;
        for (int attempt = 0; ; attempt++)
        {
            RestSession session = await SessionAsync(clientKey, clientId, stale, send, ct).ConfigureAwait(false);
            ulong sequence = await session.TakeAsync(ct).ConfigureAwait(false);
            string sequenceText = sequence.ToString(CultureInfo.InvariantCulture);
            byte[] sealedCall = HostEncryption.Seal(session.SendKey, sequence, call, HostEncryption.RequestContext(session.Id));
            HttpResponseMessage response;
            string? reason;
            bool signed;
            HttpRequestMessage? outer = null;
            try
            {
                long giveUpAt = Environment.TickCount64 + (long)HeldBackWait.TotalMilliseconds;
                while (true)
                {
                    outer = new(HttpMethod.Post, _restBase + HostEncryption.CallRoute)
                    {
                        Version = request.Version,
                        VersionPolicy = request.VersionPolicy,
                        Content = new ByteArrayContent(sealedCall)
                    };
                    outer.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    outer.Headers.TryAddWithoutValidation(HostEncryption.SessionHeader, session.Id);
                    outer.Headers.TryAddWithoutValidation(HostEncryption.SequenceHeader, sequenceText);
                    outer.Headers.TryAddWithoutValidation(HostEncryption.ClientHeader, clientId);
                    response = await send(outer, ct).ConfigureAwait(false);
                    reason = ErrorOf(response);
                    string? signature = response.Headers.TryGetValues(HostEncryption.RefusalHeader, out IEnumerable<string>? values) ? values.FirstOrDefault() : null;
                    // Signed before the body was read (bodyRead false) or after (over the body as sent)
                    signed = reason is not null
                             && (HostEncryption.RefusalSigned(signature, signingKey, (int)response.StatusCode, reason, "POST", session.Id, sequenceText, sealedCall.Length, sealedCall, bodyRead: false)
                                 || HostEncryption.RefusalSigned(signature, signingKey, (int)response.StatusCode, reason, "POST", session.Id, sequenceText, sealedCall.Length, sealedCall, bodyRead: true));
                    if (!IsHeldBack(response, reason, signed)) break;
                    // The host is still working out client IDs, or is too busy to take the call: it is sent again as it
                    // was (same session, number and bytes). If an earlier delivery of it ran (a refusal is signed the same
                    // for a copy, and an unsigned one may be anyone's), the host refuses this one as a replay, which
                    // is reported as "may have been carried out", so it never runs twice
                    TimeSpan wait = response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero ? delta : TimeSpan.FromSeconds(1);
                    if (wait > MaxRetryAfter) wait = MaxRetryAfter;
                    if (Environment.TickCount64 + (long)wait.TotalMilliseconds > giveUpAt) break;
                    response.Dispose();
                    outer.Dispose();
                    outer = null;
                    await Delay(wait, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                outer?.Dispose();
                session.Done(sequence); // answered, or it failed: the host took the number or never will in time
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                if (!signed)
                {
                    HttpStatusCode status = response.StatusCode;
                    response.Dispose();
                    if (status == HttpStatusCode.ServiceUnavailable && reason == HostEncryption.PendingError)
                    {
                        // Asked again for the whole wait: the host's answer for "still working out client IDs", which carries no
                        // signature, so it isn't taken as proof either way
                        throw new HttpRequestException($"The host at {_rest} kept answering \"{HostEncryption.PendingError}\" (it has not yet worked out this client's ID) for {HeldBackWait.TotalSeconds:0} seconds, " +
                                                       "and that answer carries no signature. The call may or may not have been carried out.", null, status);
                    }
                    throw new HttpRequestException($"The host at {_rest} answered an encrypted call with {(int)status}, unsigned: it may have been sent by something on the way, " +
                                                   "so it isn't taken as the host's answer. The call may or may not have been carried out.", null, status);
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized && reason == "session" && attempt == 0)
                {
                    response.Dispose();
                    stale = session;
                    continue;
                }
                if (reason == "replay")
                {
                    // The host already took a delivery of this very call (a copy something on the way sent first): that
                    // one may have run, and its answer didn't reach this client. Not passed on as a refusal, which would
                    // read as "not carried out", and not sent again
                    HttpStatusCode status = response.StatusCode;
                    response.Dispose();
                    throw new HttpRequestException($"The host at {_rest} had already received this encrypted call from somewhere else (a copy sent first, " +
                                                   "possibly by something on the way): the call may have been carried out, and its answer wasn't received. It isn't sent again.", null, status);
                }
                if (reason == "old")
                {
                    // Older than the host's window when it arrived. This client never runs that far ahead of a waiting
                    // call (MaxSequenceSpread), so the call was held up on the way while a copy may have gone first and
                    // run: as with "replay", not passed on as "not carried out", and not sent again
                    HttpStatusCode status = response.StatusCode;
                    response.Dispose();
                    throw new HttpRequestException($"The host at {_rest} received this encrypted call too late to tell whether a copy of it had come first " +
                                                   "(it was held up on the way): the call may have been carried out, and its answer wasn't received. It isn't sent again.", null, status);
                }
                if (reason is "busy" or "stopping")
                {
                    // Refused before the host opened the call or took its number, so the signature is the same for a copy
                    // of the call as for the call: it shows the host refused this delivery, not that no other one ran.
                    // A "busy" is asked again as it was (above); one that lasts, and a "stopping", are not passed on as
                    // "not carried out"
                    HttpStatusCode status = response.StatusCode;
                    response.Dispose();
                    throw new HttpRequestException(reason == "busy"
                        ? $"The host at {_rest} stayed too busy to take this encrypted call for {HeldBackWait.TotalSeconds:0} seconds. A copy of the call sent first by something on the way " +
                          "may have been carried out (the host's refusal reads the same for a copy), so the call may or may not have been carried out."
                        : $"The host at {_rest} is stopping and refused this encrypted call. A copy of the call sent first by something on the way may have been carried out " +
                          "(the host's refusal reads the same for a copy), so the call may or may not have been carried out.", null, status);
                }
                // A signed refusal: the host didn't carry out this delivery of the call, and says why
                return response;
            }
            using (response)
            {
                byte[] sealedReply = await ReadCappedAsync(response.Content, MaxSealedReplyBytes, ct).ConfigureAwait(false)
                                     ?? throw new HttpRequestException($"The encrypted reply from {_rest} is larger than the {MaxSealedReplyBytes} bytes read: it isn't taken.");
                byte[]? plain = HostEncryption.Open(session.ReceiveKey, sequence, sealedReply, HostEncryption.ResponseContext(session.Id));
                HostEncryption.Envelope? reply = plain is null ? null : HostEncryption.ReadResponse(plain);
                if (reply is null)
                    throw new HttpRequestException($"The encrypted reply from {_rest} didn't decrypt: it was changed on the way or isn't from the host.");
                return Unwrap(reply, request, response.Version);
            }
        }
    }

    private static HttpResponseMessage Unwrap(HostEncryption.Envelope reply, HttpRequestMessage request, Version version)
    {
        HttpResponseMessage result = new((HttpStatusCode)reply.Status)
        {
            RequestMessage = request,
            Version = version,
            Content = new ByteArrayContent(reply.Body.ToArray())
        };
        foreach ((string name, string value) in reply.Headers)
        {
            if (!result.Headers.TryAddWithoutValidation(name, value)) result.Content.Headers.TryAddWithoutValidation(name, value);
        }
        return result;
    }

    /// <summary>
    /// Reads a body of at most <paramref name="max"/> bytes, counting what is read (after any decompression) as it
    /// arrives, so a body without a length, or with a false one, can't be read past the cap. Null when it is larger.
    /// </summary>
    internal static async Task<byte[]?> ReadCappedAsync(HttpContent content, int max, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long declared && declared > max) return null;
        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string? ErrorOf(HttpResponseMessage response)
        => response.Headers.TryGetValues(HostEncryption.ErrorHeader, out IEnumerable<string>? values) ? values.FirstOrDefault() : null;

    /// <summary>The client key from the call's "Bot ..." Authorization header. It never leaves this machine unencrypted.</summary>
    private string ClientKey(HttpRequestMessage request)
    {
        string? auth = request.Headers.NonValidated.TryGetValues("Authorization", out HeaderStringValues values) ? values.ToString() : null;
        if (auth is null || !auth.StartsWith("Bot ", StringComparison.Ordinal) || auth.Length <= 4)
            throw new HttpRequestException($"An encrypted call to {_rest} needs the client key in a \"Bot ...\" Authorization header.");
        return auth[4..].Trim();
    }

    /// <summary>The client's session, agreeing a new one when there is none, it is due, or the host no longer knows it (<paramref name="stale"/>).</summary>
    private async Task<RestSession> SessionAsync(string clientKey, string clientId, RestSession? stale, Sender send, CancellationToken ct)
    {
        if (_sessions.TryGetValue(clientId, out RestSession? known) && known != stale && !known.Due) return known;
        SemaphoreSlim handshake = _handshakes.GetOrAdd(clientId, static _ => new SemaphoreSlim(1, 1));
        await handshake.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another call may have agreed one while this waited
            if (_sessions.TryGetValue(clientId, out known) && known != stale && !known.Due) return known;
            RestSession session = await HandshakeAsync(clientKey, send, ct).ConfigureAwait(false);
            _sessions[clientId] = session;
            return session;
        }
        finally
        {
            handshake.Release();
        }
    }

    private async Task<RestSession> HandshakeAsync(string clientKey, Sender send, CancellationToken ct)
    {
        (string id, byte[] signingKey) = Credentials(clientKey); // kept: not cleared here
        long giveUpAt = Environment.TickCount64 + (long)PendingWait.TotalMilliseconds;
        try
        {
          while (true)
          {
            using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
            byte[] publicKey = own.PublicKey.ExportSubjectPublicKeyInfo();
            string nonce = HostEncryption.NewNonce();
            using HttpRequestMessage hello = new(HttpMethod.Post, _restBase + HostEncryption.HelloRoute)
            {
                Content = new ByteArrayContent(HostEncryption.WriteHello(HostEncryption.Rest, id, publicKey, HostEncryption.NowMs(), nonce, signingKey))
            };
            hello.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using HttpResponseMessage response = await send(hello, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable && Environment.TickCount64 < giveUpAt
                && response.Headers.TryGetValues(HostEncryption.ErrorHeader, out IEnumerable<string>? errors) && errors.Contains(HostEncryption.PendingError))
            {
                // The host is still working out client IDs: wait as it says (1 s if it doesn't, at most MaxRetryAfter) and
                // ask again, unless the wait would end after the time given for it (the answer is then refused below)
                TimeSpan wait = response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero ? delta : TimeSpan.FromSeconds(1);
                if (wait > MaxRetryAfter) wait = MaxRetryAfter;
                if (Environment.TickCount64 + (long)wait.TotalMilliseconds <= giveUpAt)
                {
                    await Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }
            }
            byte[]? replyBytes = response.StatusCode == HttpStatusCode.OK
                ? await ReadCappedAsync(response.Content, MaxReplyBytes, ct).ConfigureAwait(false)
                : null;
            HostEncryption.HelloReply? reply = replyBytes is not null ? HostEncryption.ReadReply(replyBytes) : null;
            if (reply is null || !HostEncryption.ReplySigned(reply, HostEncryption.Rest, publicKey, nonce, signingKey) || reply.LifetimeSeconds < 1)
            {
                throw new HttpRequestException(response.StatusCode == HttpStatusCode.OK
                    ? replyBytes is null
                        ? $"The encryption handshake with {_rest} failed: the answer is larger than the {MaxReplyBytes} bytes a handshake answer may be, so it isn't from the host."
                        : $"The encryption handshake with {_rest} failed: the answer isn't signed with the client key, so it isn't from the host."
                    : $"The host at {_rest} refused the encryption handshake ({(int)response.StatusCode}): it doesn't offer this library's encryption, or doesn't know this client key. Nothing was sent unencrypted.",
                    null, response.StatusCode);
            }
            (byte[] toHost, byte[] toClient) = HostEncryption.DeriveKeys(own, reply.PublicKey, publicKey, reply.PublicKey, signingKey, reply.Session);
            // Agreed again a little before the host ends it, so calls don't run into the end
            long renewAt = Environment.TickCount64 + reply.LifetimeSeconds * 900L;
            return new RestSession(reply.Session, toHost, toClient, renewAt);
          }
        }
        catch (CryptographicException ex)
        {
            throw new HttpRequestException($"The encryption handshake with {_rest} failed: the host's key isn't a P-256 public key.", ex);
        }
    }

    /// <summary>Encrypts each call to the custom http:// REST address; every other call goes on as it is.</summary>
    private sealed class EncryptingHandler(HostEncryptionClient encryption, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri is { } address && encryption.AppliesToRest(address)
                ? encryption.SendAsync(request, base.SendAsync, cancellationToken)
                : base.SendAsync(request, cancellationToken);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { } address && encryption.AppliesToRest(address))
                throw new NotSupportedException("Encrypted calls are sent with SendAsync only.");
            return base.Send(request, cancellationToken);
        }
    }

    // ----- Gateway -----

    /// <summary>
    /// The handshake on a just-opened gateway connection: sends the hello as one binary message and checks the host's
    /// signed answer. Returns the encrypting socket. Throws <see cref="HostEncryptionRefusedException"/> when the host
    /// closes (4004: it refused the client key), answers unencrypted (it doesn't offer the encryption: nothing is sent to
    /// it), or its answer isn't signed with the client key; the caller disposes the connection.
    /// </summary>
    public async Task<WebSocket> SecureGatewayAsync(WebSocket connection, ProtectedToken token, CancellationToken ct)
    {
        (string id, byte[] signingKey) = Credentials(token.Reveal()); // kept: not cleared here
        try
        {
            using ECDiffieHellman own = ClusterCrypto.NewKeyPair();
            byte[] publicKey = own.PublicKey.ExportSubjectPublicKeyInfo();
            string nonce = HostEncryption.NewNonce();
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(HostEncryption.HandshakeTimeout);
            await connection.SendAsync(HostEncryption.WriteHello(HostEncryption.Gateway, id, publicKey, HostEncryption.NowMs(), nonce, signingKey),
                WebSocketMessageType.Binary, true, limit.Token).ConfigureAwait(false);

            byte[] buffer = new byte[HostEncryption.MaxHelloBytes];
            int length = 0;
            while (true)
            {
                if (length == buffer.Length) throw new HostEncryptionRefusedException($"The gateway at {_gateway} sent a handshake answer that is too large.");
                ValueWebSocketReceiveResult part = await connection.ReceiveAsync(buffer.AsMemory(length), limit.Token).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    int code = (int)(connection.CloseStatus ?? WebSocketCloseStatus.Empty);
                    throw new HostEncryptionRefusedException($"The gateway at {_gateway} refused the encryption handshake (close {code}: {connection.CloseStatusDescription}).", code);
                }
                if (part.MessageType != WebSocketMessageType.Binary)
                    throw new HostEncryptionRefusedException($"The gateway at {_gateway} doesn't offer this library's encryption: it answered unencrypted. Nothing was sent to it.");
                length += part.Count;
                if (part.EndOfMessage) break;
            }
            HostEncryption.HelloReply? reply = HostEncryption.ReadReply(buffer.AsSpan(0, length));
            if (reply is null || !HostEncryption.ReplySigned(reply, HostEncryption.Gateway, publicKey, nonce, signingKey))
                throw new HostEncryptionRefusedException($"The encryption handshake with the gateway at {_gateway} failed: the answer isn't signed with the client key, so it isn't from the host.");
            (byte[] toHost, byte[] toClient) = HostEncryption.DeriveKeys(own, reply.PublicKey, publicKey, reply.PublicKey, signingKey, reply.Session);
            return new EncryptedWebSocket(connection, toHost, toClient, MaxGatewayMessageBytes);
        }
        catch (CryptographicException ex)
        {
            throw new HostEncryptionRefusedException($"The encryption handshake with the gateway at {_gateway} failed: {ex.Message}");
        }
    }
}
