using System.Security.Cryptography;
using System.Text;

namespace SimpleDiscordNet;

/// <summary>
/// The bot token, kept encrypted in memory with a random key made at start, and decrypted only for the moment it is
/// used (a REST call's header, a gateway login). This keeps the token out of a casual memory dump or a search of
/// one for "Bot ...". It can't stop someone who controls the machine: the key is in the same process.
/// Its ToString never shows the token.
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
    public string Reveal()
    {
        byte[] plain = new byte[_length];
        try
        {
            using AesGcm aes = new(_key, TagSize);
            aes.Decrypt(_sealed.AsSpan(0, NonceSize), _sealed.AsSpan(NonceSize, _length), _sealed.AsSpan(NonceSize + _length), plain);
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>The value for an Authorization header.</summary>
    public string AuthorizationHeader() => "Bot " + Reveal();

    public override string ToString() => "***";

    /// <summary>Wraps a token string. The caller's string still exists until the GC collects it.</summary>
    public static implicit operator ProtectedToken(string token) => new(token);
}
