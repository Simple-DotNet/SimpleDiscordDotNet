using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SimpleDiscordNet.Logging;

namespace SimpleDiscordNet.Web;

/// <summary>
/// The certificate a <see cref="WebServer"/> serves https with: one given directly, one read from files (PEM or
/// PFX), or a self-signed one the server makes and keeps itself (<see cref="SelfSignedCertificate"/>). File
/// certificates are checked for changes at most once a minute and loaded again when they change, so a renewed
/// certificate (Let's Encrypt and the like) is picked up without a restart. A failed reload keeps the old one. A
/// self-signed certificate is checked as often and replaced when it is due for renewal.
/// </summary>
internal sealed class ServerCertificate : IDisposable
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    private readonly string? _path;
    private readonly string? _keyPath;
    private readonly string? _password;
    private readonly SelfSignedCertificate? _selfSigned;
    private readonly NativeLogger? _logger;
    private readonly Lock _gate = new();
    private SslStreamCertificateContext _context;
    private X509Certificate2 _certificate;
    // The chain sent with it (read from the same file), always made by this class; null when there is none
    private X509Certificate2Collection? _chain;
    private ServedCertificate _served;
    private bool _owned;
    private bool _disposed;
    private DateTime _written;
    private long _checkedAt;
    private int _checking;

    private ServerCertificate(X509Certificate2 certificate, bool owned, SslStreamCertificateContext context, string? path, string? keyPath, string? password, NativeLogger? logger,
        SelfSignedCertificate? selfSigned = null, X509Certificate2Collection? chain = null)
    {
        _certificate = certificate;
        _chain = chain;
        _owned = owned;
        _context = context;
        _served = ServedCertificate.Of(certificate);
        _path = path;
        _keyPath = keyPath;
        _password = password;
        _selfSigned = selfSigned;
        _logger = logger;
        _written = LastWrite();
        _checkedAt = Environment.TickCount64;
    }

    /// <summary>Uses a certificate the app loaded itself. It must have its private key.</summary>
    public static ServerCertificate FromCertificate(X509Certificate2 certificate)
        => FromCertificate(certificate, static usable => SslStreamCertificateContext.Create(usable, null, offline: true));

    /// <summary>
    /// <see cref="FromCertificate(X509Certificate2)"/> with the TLS context made by <paramref name="createContext"/> (for
    /// tests, which make it fail). When anything after the certificate was reloaded for this system throws, the reloaded
    /// copy is disposed before the exception goes on; the app's own certificate never is.
    /// </summary>
    internal static ServerCertificate FromCertificate(X509Certificate2 certificate, Func<X509Certificate2, SslStreamCertificateContext> createContext)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (!certificate.HasPrivateKey) throw new ArgumentException("The certificate has no private key, so it can't serve https.", nameof(certificate));
        X509Certificate2 usable = UsableOnThisSystem(certificate, owned: false);
        try
        {
            return new ServerCertificate(usable, owned: !ReferenceEquals(usable, certificate), createContext(usable), null, null, null, null);
        }
        catch
        {
            if (!ReferenceEquals(usable, certificate)) usable.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Uses the self-signed certificate saved in <paramref name="source"/>'s file, or makes one when it is missing,
    /// can't be read, is due for renewal or doesn't name every address. While serving, it is replaced when it becomes
    /// due for renewal.
    /// </summary>
    public static ServerCertificate SelfSigned(SelfSignedCertificate source, NativeLogger? logger)
    {
        ArgumentNullException.ThrowIfNull(source);
        X509Certificate2 certificate = source.LoadOrCreate(logger);
        SslStreamCertificateContext context;
        try
        {
            context = SslStreamCertificateContext.Create(certificate, null, offline: true);
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
        return new ServerCertificate(certificate, owned: true, context, null, null, null, logger, source);
    }

    /// <summary>
    /// Reads a certificate from a file: .pfx or .p12 (with its password, if any), or PEM. For PEM, the private key is in
    /// <paramref name="keyPath"/>, or in the same file when that is null; <paramref name="password"/> opens an encrypted
    /// key. Further certificates in the file (the chain, as in Let's Encrypt's fullchain.pem or a PFX exported with its
    /// chain) are sent with it; in a PFX the one with the private key is served.
    /// </summary>
    public static ServerCertificate FromFiles(string path, string? keyPath, string? password, NativeLogger? logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        (X509Certificate2 certificate, X509Certificate2Collection? chain, SslStreamCertificateContext context) = Load(path, keyPath, password);
        try
        {
            return new ServerCertificate(certificate, owned: true, context, path, keyPath, password, logger, chain: chain);
        }
        catch
        {
            certificate.Dispose();
            DisposeAll(chain);
            throw;
        }
    }

    /// <summary>
    /// The certificate to send now. When it is time to check the files (or the self-signed certificate's renewal), the
    /// check is started in the background and the current certificate is returned, so no TLS handshake waits for file
    /// reads or a new key.
    /// </summary>
    public SslStreamCertificateContext Context
    {
        get
        {
            CheckIfDue();
            return Volatile.Read(ref _context);
        }
    }

    /// <summary>The fingerprint, public certificate and dates of the certificate sent now; starts a due check like <see cref="Context"/>.</summary>
    public ServedCertificate Served
    {
        get
        {
            CheckIfDue();
            return Volatile.Read(ref _served);
        }
    }

    private void CheckIfDue()
    {
        if ((_path is null && _selfSigned is null) || Environment.TickCount64 - Volatile.Read(ref _checkedAt) < (long)CheckEvery.TotalMilliseconds) return;
        // One check at a time, off the caller's thread
        if (Interlocked.CompareExchange(ref _checking, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                Check();
            }
            catch (Exception ex)
            {
                // Check catches what loading and renewing throw; logged in case anything else does, so the check runs again
                _logger?.Log(LogLevel.Warning, $"Checking the certificate failed, so the current one stays: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _checking, 0);
            }
        });
    }

    /// <summary>Reloads or renews now if a minute has passed since the last check. The background check calls this; tests call it directly.</summary>
    internal void Check()
    {
        lock (_gate)
        {
            // After Dispose nothing is loaded or made again; the last fingerprint and PEM stay readable
            if (_disposed || Environment.TickCount64 - _checkedAt < (long)CheckEvery.TotalMilliseconds) return;
            _checkedAt = Environment.TickCount64;
            DisposeRetiredLocked(all: false);
            if (_selfSigned is not null) RenewLocked();
            else ReloadLocked();
        }
    }

    /// <summary>Replaces the self-signed certificate now if it is due for renewal. The once-a-minute check calls this too.</summary>
    internal void RenewIfDue()
    {
        lock (_gate)
        {
            if (!_disposed) RenewLocked();
        }
    }

    private void RenewLocked()
    {
        if (_selfSigned is null || !_selfSigned.DueForRenewal(_certificate)) return;
        try
        {
            X509Certificate2 certificate = _selfSigned.Create();
            SslStreamCertificateContext context;
            try
            {
                context = SslStreamCertificateContext.Create(certificate, null, offline: true);
            }
            catch
            {
                certificate.Dispose();
                throw;
            }
            Use(certificate, null, context);
            _logger?.Log(LogLevel.Warning, $"The self-signed certificate in {_selfSigned.Path} was due for renewal and was replaced (valid until {certificate.NotAfter.ToUniversalTime():u}). " +
                                           $"Its SHA-256 fingerprint is now {_served.Fingerprint}: clients that trust the old certificate must be given the new fingerprint or certificate.");
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _logger?.Log(LogLevel.Warning, $"The self-signed certificate in {_selfSigned.Path} is due for renewal but a new one couldn't be made, so the old one stays for now: {ex.Message}");
        }
    }

    private void ReloadLocked()
    {
        DateTime written;
        try
        {
            written = LastWrite();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // The file's time can't be read now (no permission, a disk error): the old certificate stays, and the next check tries again
            _logger?.Log(LogLevel.Warning, $"The certificate file couldn't be checked for changes, so the current certificate stays: {ex.Message}");
            return;
        }
        if (written == _written) return;
        try
        {
            (X509Certificate2 certificate, X509Certificate2Collection? chain, SslStreamCertificateContext context) = Load(_path!, _keyPath, _password);
            Use(certificate, chain, context);
            _written = written;
            _logger?.Log(LogLevel.Information, $"Loaded the renewed certificate (valid until {certificate.NotAfter:u}).");
        }
        catch (Exception ex)
        {
            _logger?.Log(LogLevel.Warning, $"The certificate file changed but couldn't be loaded, so the old one stays: {ex.Message}");
        }
    }

    private void Use(X509Certificate2 certificate, X509Certificate2Collection? chain, SslStreamCertificateContext context)
    {
        // The old certificate isn't disposed at once: a handshake under way may still be using it. It is kept with its
        // chain for RetireAfter, then disposed at a later check, so reloads don't pile up key handles
        DisposeRetiredLocked(all: false);
        if (_owned || _chain is not null) _retired.Add((_owned ? _certificate : null, _chain, Environment.TickCount64));
        _certificate = certificate;
        _chain = chain;
        _owned = true;
        Volatile.Write(ref _served, ServedCertificate.Of(certificate));
        Volatile.Write(ref _context, context);
    }

    /// <summary>How long a replaced certificate is kept before it is disposed: longer than a TLS handshake takes.</summary>
    internal static readonly TimeSpan RetireAfter = TimeSpan.FromMinutes(1);

    // Replaced certificates (null when the app owns it) and their chains, with when; under _gate
    private readonly List<(X509Certificate2? Certificate, X509Certificate2Collection? Chain, long RetiredAt)> _retired = [];

    /// <summary>The number of replaced certificates not disposed yet.</summary>
    internal int RetiredCount
    {
        get
        {
            lock (_gate) return _retired.Count;
        }
    }

    private void DisposeRetiredLocked(bool all)
    {
        long now = Environment.TickCount64;
        _retired.RemoveAll(old =>
        {
            if (!all && now - old.RetiredAt < (long)RetireAfter.TotalMilliseconds) return false;
            old.Certificate?.Dispose();
            DisposeAll(old.Chain);
            return true;
        });
    }

    private static void DisposeAll(X509Certificate2Collection? certificates)
    {
        if (certificates is null) return;
        foreach (X509Certificate2 one in certificates) one.Dispose();
    }

    /// <summary>
    /// The SHA-256 of a certificate's DER bytes as upper-case hex pairs joined by colons, as in
    /// <c>openssl x509 -fingerprint -sha256</c>. Clients pin it with WithHostCertificatePin.
    /// </summary>
    internal static string Fingerprint(ReadOnlySpan<byte> der)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(der, hash);
        string hex = Convert.ToHexString(hash);
        return string.Create(hex.Length + hash.Length - 1, hex, static (text, pairs) =>
        {
            int at = 0;
            for (int i = 0; i < pairs.Length; i += 2)
            {
                if (i > 0) text[at++] = ':';
                text[at++] = pairs[i];
                text[at++] = pairs[i + 1];
            }
        });
    }

    private DateTime LastWrite()
    {
        if (_path is null) return default;
        DateTime written = File.GetLastWriteTimeUtc(_path);
        if (_keyPath is not null)
        {
            DateTime key = File.GetLastWriteTimeUtc(_keyPath);
            if (key > written) written = key;
        }
        return written;
    }

    /// <summary>
    /// Reads a certificate file: the certificate to serve, the chain sent with it (null when there is none) and the
    /// context made of them. Everything it made is disposed again when it throws.
    /// </summary>
    private static (X509Certificate2, X509Certificate2Collection?, SslStreamCertificateContext) Load(string path, string? keyPath, string? password)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".pfx" or ".p12")
        {
            // The one with the private key is served; the others in the file (the chain) are sent with it
            X509Certificate2Collection inPfx = X509CertificateLoader.LoadPkcs12CollectionFromFile(path, password, KeyFlags);
            X509Certificate2? leaf = null;
            X509Certificate2Collection pfxChain = [];
            foreach (X509Certificate2 one in inPfx)
            {
                if (leaf is null && one.HasPrivateKey) leaf = one;
                else pfxChain.Add(one);
            }
            if (leaf is null)
            {
                DisposeAll(inPfx);
                throw new ArgumentException($"'{path}' has no private key.", nameof(path));
            }
            try
            {
                return (leaf, pfxChain.Count > 0 ? pfxChain : null, SslStreamCertificateContext.Create(leaf, pfxChain, offline: true));
            }
            catch
            {
                DisposeAll(inPfx);
                throw;
            }
        }

        X509Certificate2 pem = password is null
            ? X509Certificate2.CreateFromPemFile(path, keyPath)
            : X509Certificate2.CreateFromEncryptedPemFile(path, password, keyPath);
        X509Certificate2 certificate = UsableOnThisSystem(pem, owned: true);
        X509Certificate2Collection all = [];
        X509Certificate2Collection chain = [];
        try
        {
            all.ImportFromPemFile(path);
            foreach (X509Certificate2 extra in all)
            {
                // The file's own copy of the served certificate isn't sent twice, and isn't kept
                if (extra.Thumbprint != certificate.Thumbprint) chain.Add(extra);
                else extra.Dispose();
            }
            return (certificate, chain.Count > 0 ? chain : null, SslStreamCertificateContext.Create(certificate, chain, offline: true));
        }
        catch
        {
            certificate.Dispose();
            DisposeAll(all);
            throw;
        }
    }

    internal static X509KeyStorageFlags KeyFlags =>OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;

    /// <summary>
    /// Windows' TLS can't use a key that lives only in memory (as PEM and self-made certificates have), so there the
    /// certificate is passed through PFX once. Elsewhere it is used as it is.
    /// </summary>
    private static X509Certificate2 UsableOnThisSystem(X509Certificate2 certificate, bool owned)
    {
        if (!OperatingSystem.IsWindows()) return certificate;
        try
        {
            X509Certificate2 reloaded = X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.DefaultKeySet);
            if (owned) certificate.Dispose();
            return reloaded;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return certificate; // a key that can't be exported is already stored by Windows
        }
    }

    /// <summary>
    /// Disposes the certificate, and the ones it replaced, if this class made them, with their chains; one the app
    /// passed in is left to the app.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeRetiredLocked(all: true);
            if (_owned) _certificate.Dispose();
            DisposeAll(_chain);
        }
    }

    /// <summary>For tests: the chain certificates sent now, or none.</summary>
    internal X509Certificate2Collection? Chain
    {
        get
        {
            lock (_gate) return _chain;
        }
    }
}

/// <summary>What clients may be told about the certificate a server sends: no key, and readable after the server stopped.</summary>
/// <param name="Fingerprint">SHA-256 of the certificate's DER bytes; see <see cref="ServerCertificate.Fingerprint"/>.</param>
/// <param name="Pem">The certificate alone (no key) as PEM.</param>
/// <param name="Subject">Its subject, such as CN=bots.example.com.</param>
/// <param name="NotAfter">When it ends, in UTC.</param>
internal sealed record ServedCertificate(string Fingerprint, string Pem, string Subject, DateTime NotAfter)
{
    public static ServedCertificate Of(X509Certificate2 certificate)
        => new(ServerCertificate.Fingerprint(certificate.RawDataMemory.Span), certificate.ExportCertificatePem(), certificate.Subject, certificate.NotAfter.ToUniversalTime());
}
