using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Signs traffic between coordinators and workers. Every node already holds the bot token, so the
/// key is derived from it and needs no extra configuration. It is a one-way hash, so nothing on the
/// wire reveals the token.
/// Each request is signed over its method, path, time, a one-off number, its session, its Content-Length and a hash
/// of its body. The hash travels in its own header (<see cref="BodyHashHeader"/>), so the receiver checks the signature
/// from the headers alone, before it reads or makes room for the body, and then checks the body against the hash.
/// Bodies are encrypted with a session key (see <see cref="ClusterCrypto"/>); the hash covers the encrypted body.
/// A receiver refuses requests more than 30 seconds from its own clock, and any one-off number it has
/// already seen, so a captured request can't be sent again. A captured request can still be held back and delivered
/// later inside that window, so the messages that change cluster state also carry a sender instance and a sequence
/// number, and the coordinator applies only newer ones (see the sharding models); and a heartbeat counts its sender as
/// heard from only as of the token it echoes, which the coordinator issued and timed on its own clock.
/// Replies to requests that passed the signature check are signed over their status, time, body and the request's
/// one-off number, so they can't be forged or swapped for another one. Refusals of requests that didn't pass it are
/// not signed, so a caller without the key can't get a signed reply for a one-off number it chose.
/// The machines' clocks must agree to within 30 seconds.
/// </summary>
internal static class ClusterAuth
{
    public const string TimeHeader = "X-Cluster-Time";
    public const string NonceHeader = "X-Cluster-Nonce";
    public const string SignatureHeader = "X-Cluster-Signature";

    /// <summary>The SHA-256 of the body as sent, in hex. A request with no body may leave it out.</summary>
    public const string BodyHashHeader = "X-Cluster-Body-Hash";

    /// <summary>The largest difference allowed between a message's time and the receiver's clock.</summary>
    public static readonly TimeSpan MaxClockDifference = TimeSpan.FromSeconds(30);

    private static ReadOnlySpan<byte> Label => "SimpleDiscordNet.ClusterAuth.v1"u8; // the key derivation; unchanged
    // v3 adds the Content-Length and signs the body's hash as sent in its header. v4: heartbeats echo the token of the
    // coordinator's last reply, and a worker without it never counts toward the majority, so nodes of v3 and v4 refuse
    // each other's signatures rather than form a cluster where no shard runs.
    private const string MessageVersion = "v4";

    /// <summary>The hash of an empty body, used when a request without a body leaves out <see cref="BodyHashHeader"/>.</summary>
    public static readonly string EmptyBodyHash = BodyHash([]);

    /// <summary>
    /// The cluster key for a bot token, as hex. The same token always gives the same key.
    /// </summary>
    public static string DeriveSecret(string token)
        => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Label));

    public static byte[] KeyFromSecret(string secret) => Convert.FromHexString(secret);

    public static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>The SHA-256 of a body, in hex, as sent in <see cref="BodyHashHeader"/>.</summary>
    public static string BodyHash(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body));

    /// <summary>True for a hash in the form <see cref="BodyHash"/> makes: 64 hex digits.</summary>
    public static bool IsBodyHash(string? text) => text is { Length: 64 } && !text.AsSpan().ContainsAnyExcept(HexDigits);

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789ABCDEFabcdef");

    /// <summary>Signs a request whose body is at hand: its length and hash are taken from it.</summary>
    public static string SignRequest(byte[] key, string method, string path, long timeMs, string nonce, ReadOnlySpan<byte> body, string? session = null)
        => SignRequestHead(key, method, path, timeMs, nonce, session, body.Length, BodyHash(body));

    /// <summary>
    /// Signs a request from what its headers carry: the body's length (0 when there is none) and its hash. The receiver
    /// checks this before it reads the body.
    /// </summary>
    public static string SignRequestHead(byte[] key, string method, string path, long timeMs, string nonce, string? session, long contentLength, string bodyHash)
        => Sign(key, "request", method.ToUpperInvariant(), path, timeMs, nonce, session ?? string.Empty, contentLength.ToString(CultureInfo.InvariantCulture), bodyHash.ToUpperInvariant());

    public static string SignResponse(byte[] key, int status, string requestNonce, long timeMs, ReadOnlySpan<byte> body)
        => Sign(key, "response", status.ToString(CultureInfo.InvariantCulture), string.Empty, timeMs, requestNonce, string.Empty, body.Length.ToString(CultureInfo.InvariantCulture), BodyHash(body));

    /// <summary>
    /// True when the signature matches. Compared in constant time.
    /// </summary>
    public static bool SignatureMatches(string? provided, string expected)
        => provided is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(provided), Encoding.ASCII.GetBytes(expected));

    /// <summary>True when the time is within the allowed clock difference of now.</summary>
    public static bool IsFresh(long timeMs)
        => Math.Abs(NowMs() - timeMs) <= (long)MaxClockDifference.TotalMilliseconds;

    public static bool TryParseTime(string? text, out long timeMs)
        => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out timeMs);

    private static string Sign(byte[] key, string kind, string first, string second, long timeMs, string nonce, string session, string length, string bodyHash)
    {
        string message = string.Join('\n', MessageVersion, kind, first, second, timeMs.ToString(CultureInfo.InvariantCulture), nonce, session, length, bodyHash);
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(message)));
    }
}

/// <summary>
/// Remembers the one-off numbers of recent requests, so each request is accepted once. Entries are
/// kept a little longer than a request stays fresh, so every replay inside that window is caught.
/// That keep time runs on the monotonic clock, while freshness is judged on the wall clock; a number recorded with its
/// message's time (<see cref="TryUse(string, long)"/>) is also kept for as long as that time is still fresh on the wall
/// clock (<see cref="ClusterAuth.IsFresh"/>), so a wall clock set back can't make a captured message fresh again after
/// its number was forgotten.
/// </summary>
internal sealed class NonceCache
{
    private static readonly TimeSpan DefaultKeep = TimeSpan.FromMilliseconds(ClusterAuth.MaxClockDifference.TotalMilliseconds * 2 + 5000);
    private const int PruneEvery = 256;
    private const long NoTime = long.MinValue;

    private readonly ConcurrentDictionary<string, (long ExpiresAt, long TimeMs)> _seen = new(StringComparer.Ordinal);
    private readonly long _keepMs;

    /// <summary>Keeps numbers long enough for the cluster's clock window.</summary>
    public NonceCache() : this(DefaultKeep) { }

    /// <summary>Keeps numbers for <paramref name="keep"/>: a little more than twice the clock window the caller allows.</summary>
    public NonceCache(TimeSpan keep) => _keepMs = (long)keep.TotalMilliseconds;
    private int _adds;

    /// <summary>
    /// Records the number. False if it was already used.
    /// </summary>
    public bool TryUse(string nonce) => TryUse(nonce, NoTime);

    /// <summary>
    /// Records the number of a cluster message signed at <paramref name="timeMs"/> (wall clock, Unix milliseconds). It
    /// is kept for the keep time and for as long as that time is still fresh. False if it was already used.
    /// </summary>
    public bool TryUse(string nonce, long timeMs)
    {
        long now = Environment.TickCount64;
        if (!_seen.TryAdd(nonce, (now + _keepMs, timeMs))) return false;

        if (Interlocked.Increment(ref _adds) % PruneEvery == 0)
        {
            foreach ((string key, (long expires, long time)) in _seen)
            {
                if (expires < now && (time == NoTime || !ClusterAuth.IsFresh(time))) _seen.TryRemove(key, out _);
            }
        }
        return true;
    }
}
