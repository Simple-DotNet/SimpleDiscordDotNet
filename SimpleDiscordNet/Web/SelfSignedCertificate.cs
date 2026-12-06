using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SimpleDiscordNet.Logging;

namespace SimpleDiscordNet.Web;

/// <summary>
/// A self-signed certificate the host makes for itself and keeps in a PFX file, so it can serve https without a
/// certificate authority. Clients trust it by its SHA-256 fingerprint or by the certificate itself (see
/// DiscordBot.Builder.WithHostCertificatePin and WithHostCertificateFile).
/// <list type="bullet">
/// <item>Key: ECDSA P-256 with SHA-256. As strong as RSA 3072 (128-bit security), with a much faster key creation and
/// handshake and a smaller certificate, and supported by TLS on Windows and Linux.</item>
/// <item>Valid for <see cref="Validity"/> (2 years) and replaced <see cref="RenewBefore"/> (30 days) before it ends. A new
/// certificate has a new fingerprint, which every client must be given, so it is kept long; the month's margin
/// replaces it well before clients that trust it by file start refusing it.</item>
/// <item>The file is replaced when it is missing or can't be read (damaged, or a different password), when it is due
/// for renewal, or when it doesn't name every address the host is reached at. Otherwise it is reused, so the
/// fingerprint stays the same across restarts.</item>
/// <item>The PFX is encrypted with AES-256 (PBES2, SHA-256) under <c>CertificatePassword</c>, or an empty password when
/// that isn't set. On Linux and macOS the file is created readable and writable by its owner only (0600); on Windows it
/// takes the permissions of its folder. It is written to a temporary file first and then moved over the old one, so
/// an interrupted write can't leave a damaged certificate behind.</item>
/// </list>
/// </summary>
internal sealed class SelfSignedCertificate
{
    /// <summary>How long a new certificate is valid.</summary>
    public static readonly TimeSpan Validity = TimeSpan.FromDays(730);

    /// <summary>How long before it ends a certificate is replaced.</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    // A new certificate starts an hour back, so a client whose clock is a little behind doesn't see it as not yet valid
    private static readonly TimeSpan Backdate = TimeSpan.FromHours(1);
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private const string SubjectAlternativeNameOid = "2.5.29.17";
    private const int MaxCommonNameLength = 64;

    private readonly string? _password;
    private readonly TimeProvider _time;

    public SelfSignedCertificate(string path, string? password, IReadOnlyList<string> dnsNames, IReadOnlyList<IPAddress> ipAddresses, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
        _password = password;
        DnsNames = dnsNames;
        IpAddresses = ipAddresses;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The PFX file, as a full path.</summary>
    public string Path { get; }

    /// <summary>The host names the certificate is for.</summary>
    public IReadOnlyList<string> DnsNames { get; }

    /// <summary>The IP addresses the certificate is for.</summary>
    public IReadOnlyList<IPAddress> IpAddresses { get; }

    /// <summary>
    /// The saved certificate when it can still be used; otherwise a new one, saved over the file first. The result has
    /// its private key and can serve TLS on this system. A file that is damaged or made with another password is
    /// replaced; one that can't be opened (locked by another program, or no permission) throws instead, so a passing
    /// problem doesn't change the certificate clients trust.
    /// </summary>
    /// <exception cref="IOException">The file exists but couldn't be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The file exists but this process may not read it.</exception>
    public X509Certificate2 LoadOrCreate(NativeLogger? logger)
    {
        string? problem = null;
        if (File.Exists(Path))
        {
            // Read first, so a file that can't be opened throws here rather than being taken for a damaged one
            byte[] saved;
            try
            {
                saved = File.ReadAllBytes(Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.Log(LogLevel.Error, $"The self-signed certificate in {Path} couldn't be read, so it was left as it is: {ex.Message}");
                throw;
            }
            try
            {
                X509Certificate2 loaded = X509CertificateLoader.LoadPkcs12(saved, _password, ServerCertificate.KeyFlags);
                problem = Unusable(loaded, _time.GetUtcNow());
                if (problem is null)
                {
                    logger?.Log(LogLevel.Information, $"Using the self-signed certificate in {Path}.");
                    return loaded;
                }
                loaded.Dispose();
            }
            catch (CryptographicException ex)
            {
                problem = $"couldn't be read ({ex.Message})";
            }
            finally
            {
                CryptographicOperations.ZeroMemory(saved);
            }
        }

        X509Certificate2 made = Create();
        string fingerprint = ServerCertificate.Fingerprint(made.RawDataMemory.Span);
        if (problem is null)
            logger?.Log(LogLevel.Information, $"Made a self-signed certificate in {Path} for {NameList()}. Its SHA-256 fingerprint is {fingerprint}.");
        else
            logger?.Log(LogLevel.Warning, $"The self-signed certificate in {Path} {problem}, so a new one was made. Its SHA-256 fingerprint is {fingerprint}: clients that trust the old certificate must be given the new fingerprint or certificate.");
        return made;
    }

    /// <summary>True when the certificate ends within <see cref="RenewBefore"/>, or has ended.</summary>
    public bool DueForRenewal(X509Certificate2 certificate) => _time.GetUtcNow() >= new DateTimeOffset(certificate.NotAfter) - RenewBefore;

    /// <summary>Makes a new certificate, saves it over the file and returns it, loaded so it can serve TLS on this system.</summary>
    public X509Certificate2 Create()
    {
        DateTimeOffset now = _time.GetUtcNow();
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        X500DistinguishedNameBuilder subject = new();
        subject.AddCommonName(CommonName());
        CertificateRequest request = new(subject.Build(), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(ServerAuthentication) }, critical: false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));
        SubjectAlternativeNameBuilder names = new();
        foreach (string name in DnsNames) names.AddDnsName(name);
        foreach (IPAddress ip in IpAddresses) names.AddIpAddress(ip);
        request.CertificateExtensions.Add(names.Build());

        byte[] pfx;
        using (X509Certificate2 made = request.CreateSelfSigned(now - Backdate, now + Validity))
        {
            pfx = made.ExportPkcs12(Pkcs12ExportPbeParameters.Pbes2Aes256Sha256, _password);
        }
        try
        {
            Save(pfx);
            // Loaded from the PFX, as Windows' TLS needs a key that isn't only in memory
            return X509CertificateLoader.LoadPkcs12(pfx, _password, ServerCertificate.KeyFlags);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    /// <summary>Why the saved certificate can't be used now, or null when it can.</summary>
    private string? Unusable(X509Certificate2 certificate, DateTimeOffset now)
    {
        if (!certificate.HasPrivateKey) return "has no private key";
        if (now < new DateTimeOffset(certificate.NotBefore)) return "isn't valid yet";
        if (now >= new DateTimeOffset(certificate.NotAfter)) return "has expired";
        if (DueForRenewal(certificate)) return $"ends within {RenewBefore.TotalDays:0} days";
        if (!NamesEveryAddress(certificate)) return "doesn't name every address the host is reached at";
        return null;
    }

    private bool NamesEveryAddress(X509Certificate2 certificate)
    {
        X509Extension? extension = null;
        foreach (X509Extension candidate in certificate.Extensions)
        {
            if (candidate.Oid?.Value == SubjectAlternativeNameOid) extension = candidate;
        }
        if (extension is null) return DnsNames.Count == 0 && IpAddresses.Count == 0;

        X509SubjectAlternativeNameExtension alternatives = new(extension.RawData, extension.Critical);
        HashSet<string> dns = new(alternatives.EnumerateDnsNames(), StringComparer.OrdinalIgnoreCase);
        HashSet<IPAddress> ips = [.. alternatives.EnumerateIPAddresses()];
        return DnsNames.All(dns.Contains) && IpAddresses.All(ips.Contains);
    }

    /// <summary>The first host name that fits a common name (the public one comes first), else the first IP address.</summary>
    private string CommonName()
    {
        foreach (string name in DnsNames)
        {
            if (name.Length <= MaxCommonNameLength) return name;
        }
        return IpAddresses.Count > 0 ? IpAddresses[0].ToString() : "SimpleDiscordNet host";
    }

    private string NameList() => string.Join(", ", DnsNames.Concat(IpAddresses.Select(static ip => ip.ToString())));

    /// <summary>Writes the file through a temporary file in the same folder, owner-only outside Windows.</summary>
    private void Save(byte[] pfx)
    {
        string? folder = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        string temporary = $"{Path}.{Guid.NewGuid():N}.tmp";
        FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (FileStream file = new(temporary, options))
            {
                file.Write(pfx);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path, overwrite: true);
        }
        catch
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            throw;
        }
    }
}
