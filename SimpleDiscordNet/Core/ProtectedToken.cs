using System.Security.Cryptography;
using System.Text;

namespace SimpleDiscordNet;

/// <summary>
/// The bot token, kept encrypted in memory with a random key made at start. Its ToString never shows the token.
/// <para>
/// What this does and doesn't cover: the long-lived copy is encrypted, but each use makes a plain string that .NET
/// can't wipe and that stays in memory until the garbage collector reuses it. Those uses are every REST call's
/// "Bot ..." Authorization header (made per request and held by the request until it is sent), each gateway login
/// and resume (the token is in the payload), each encryption handshake with a host on a plain address
/// (WithEncryptedPlainConnections), the cluster secret worked out once from the token, and a distributed
/// coordinator's shard-count lookup (the header is on that one request, which holds it until it is sent).
/// The string the app passed to the builder or options is the app's own and stays until collected too.
/// So this keeps the token out of the bot's long-lived objects and makes a memory dump less likely to hold it, but
/// it can't stop someone who can read the process's memory: the key is in the same process.
/// </para>
/// </summary>
internal sealed class ProtectedToken
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _sealed;
    private readonly int _length;

    public ProtectedToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        byte[] plain = Encoding.UTF8.GetBytes(token);
        try
        {
            _length = plain.Length;
            _sealed = new byte[NonceSize + plain.Length + TagSize];
            RandomNumberGenerator.Fill(_sealed.AsSpan(0, NonceSize));
            using AesGcm aes = new(_key, TagSize);
            aes.Encrypt(_sealed.AsSpan(0, NonceSize), plain, _sealed.AsSpan(NonceSize, plain.Length), _sealed.AsSpan(NonceSize + plain.Length));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>The token as a string, for the moment it is needed. Don't keep it.</summary>
    public string Reveal() => RevealWithPrefix(string.Empty);

    /// <summary>
    /// The value for an Authorization header, "Bot " and the token. Built as one string straight from the decrypted
    /// bytes, so no second plain copy of the token is made on the way.
    /// </summary>
    public string AuthorizationHeader() => RevealWithPrefix("Bot ");

    private string RevealWithPrefix(string prefix)
    {
        byte[] plain = new byte[_length];
        try
        {
            using AesGcm aes = new(_key, TagSize);
            aes.Decrypt(_sealed.AsSpan(0, NonceSize), _sealed.AsSpan(NonceSize, _length), _sealed.AsSpan(NonceSize + _length), plain);
            return string.Create(prefix.Length + Encoding.UTF8.GetCharCount(plain), (prefix, plain), static (chars, state) =>
            {
                state.prefix.CopyTo(chars);
                Encoding.UTF8.GetChars(state.plain, chars[state.prefix.Length..]);
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public override string ToString() => "***";

    /// <summary>Wraps a token string. The caller's string still exists until the GC collects it.</summary>
    public static implicit operator ProtectedToken(string token) => new(token);
}
