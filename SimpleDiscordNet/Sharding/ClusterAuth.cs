using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Signs traffic between coordinators and workers. Every node already holds the bot token, so the
/// key is derived from it and needs no extra configuration. It is a one-way hash, so nothing on the
/// wire reveals the token.
/// Each request is signed over its method, path, time, a one-off number, its session and a hash of its body.
/// Bodies are encrypted with a session key (see <see cref="ClusterCrypto"/>); the signature covers the encrypted body.
/// A receiver refuses requests more than 30 seconds from its own clock, and any one-off number it has
/// already seen, so a captured request can't be sent again. Each response is signed over its status,
/// time, body and the request's one-off number, so it can't be forged or swapped for another one.
/// The machines' clocks must agree to within 30 seconds.
/// </summary>
internal static class ClusterAuth
{
    public const string TimeHeader = "X-Cluster-Time";
    public const string NonceHeader = "X-Cluster-Nonce";
    public const string SignatureHeader = "X-Cluster-Signature";

    /// <summary>The largest difference allowed between a message's time and the receiver's clock.</summary>
    public static readonly TimeSpan MaxClockDifference = TimeSpan.FromSeconds(30);

    private static ReadOnlySpan<byte> Label => "SimpleDiscordNet.ClusterAuth.v1"u8; // the key derivation; unchanged
    private const string MessageVersion = "v2"; // v2 adds the session to what is signed

    /// <summary>
    /// The cluster key for a bot token, as hex. The same token always gives the same key.
    /// </summary>
    public static string DeriveSecret(string token)
        => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Label));

    public static byte[] KeyFromSecret(string secret) => Convert.FromHexString(secret);

    public static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static string SignRequest(byte[] key, string method, string path, long timeMs, string nonce, ReadOnlySpan<byte> body, string? session = null)
        => Sign(key, "request", method.ToUpperInvariant(), path, timeMs, nonce, session ?? string.Empty, body);

    public static string SignResponse(byte[] key, int status, string requestNonce, long timeMs, ReadOnlySpan<byte> body)
        => Sign(key, "response", status.ToString(CultureInfo.InvariantCulture), string.Empty, timeMs, requestNonce, string.Empty, body);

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

    private static string Sign(byte[] key, string kind, string first, string second, long timeMs, string nonce, string session, ReadOnlySpan<byte> body)
    {
        string bodyHash = Convert.ToHexString(SHA256.HashData(body));
        string message = string.Join('\n', MessageVersion, kind, first, second, timeMs.ToString(CultureInfo.InvariantCulture), nonce, session, bodyHash);
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(message)));
    }
}

/// <summary>
/// Remembers the one-off numbers of recent requests, so each request is accepted once. Entries are
/// kept a little longer than a request stays fresh, so every replay inside that window is caught.
/// </summary>
internal sealed class NonceCache
{
    private static readonly long KeepMs = (long)(ClusterAuth.MaxClockDifference.TotalMilliseconds * 2) + 5000;
    private const int PruneEvery = 256;

    private readonly ConcurrentDictionary<string, long> _seen = new(StringComparer.Ordinal);
    private int _adds;

    /// <summary>
    /// Records the number. False if it was already used.
    /// </summary>
    public bool TryUse(string nonce)
    {
        long now = Environment.TickCount64;
        if (!_seen.TryAdd(nonce, now + KeepMs)) return false;

        if (Interlocked.Increment(ref _adds) % PruneEvery == 0)
        {
            foreach ((string key, long expires) in _seen)
            {
                if (expires < now) _seen.TryRemove(key, out _);
            }
        }
        return true;
    }
}
