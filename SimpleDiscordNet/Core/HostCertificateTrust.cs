using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SimpleDiscordNet.Core;

/// <summary>
/// How the bot trusts the certificate of the server at its custom addresses (WithApiBaseUrl, WithGatewayUrl), such as a
/// host with a self-signed certificate, instead of the system's certificate authorities. It covers only the https://
/// and wss:// custom addresses (their host and port), never Discord's own addresses, and only REST calls and gateway
/// connections to them. Two ways, one at a time:
/// <list type="bullet">
/// <item>Pin: the SHA-256 of the certificate's DER bytes must match. The host name and the chain aren't checked (the
/// pin names the one certificate), but the certificate's dates are: one that isn't valid yet or has ended is refused.
/// A leaked key of a certificate the host has since replaced stops working when that certificate ends.</item>
/// <item>File: the certificate(s) in a PEM or DER file are the only trusted roots for these addresses (the system's
/// roots aren't used, and nothing is added to any certificate store). The server's certificate must chain to one of
/// them with every certificate in date (an ended one is refused), be allowed for server authentication, and name the
/// address's host, as .NET checks for system validation. When the server's certificate is itself in the file (a
/// self-signed one, as the built-in host makes), the host name isn't checked: that exact certificate is trusted, as
/// with a pin. Revocation isn't checked (a private authority publishes no revocation list) and nothing is downloaded.</item>
/// </list>
/// There is no option to accept any certificate.
/// </summary>
internal sealed class HostCertificateTrust
{
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private static readonly string[] DiscordDomains = ["discord.com", "discord.gg", "discordapp.com", "discordapp.net", "discord.media"];

    private readonly byte[]? _pin;
    private readonly byte[][] _roots;
    private readonly (string Host, int Port)[] _targets;

    private HostCertificateTrust(byte[]? pin, byte[][] roots, (string Host, int Port)[] targets)
    {
        _pin = pin;
        _roots = roots;
        _targets = targets;
    }

    /// <summary>
    /// The trust for the given custom addresses, or null when neither a pin nor a file is given. Throws
    /// <see cref="ArgumentException"/> when both are given, the pin isn't a SHA-256 in hex, the file holds no
    /// certificate or can't be read, or no address is a custom https:// or wss:// address outside Discord's domains.
    /// </summary>
    public static HostCertificateTrust? Create(string? pin, string? file, IEnumerable<Uri> customAddresses)
    {
        if (pin is null && file is null) return null;
        if (pin is not null && file is not null)
            throw new ArgumentException("Trust the host by its certificate's fingerprint or by its certificate file, not both.", nameof(file));

        List<(string Host, int Port)> targets = [];
        foreach (Uri address in customAddresses)
        {
            if (!IsSecure(address) || IsDiscord(address.IdnHost)) continue;
            (string, int) target = (address.IdnHost, address.Port);
            if (!targets.Contains(target)) targets.Add(target);
        }
        if (targets.Count == 0)
            throw new ArgumentException("A host certificate is trusted only for custom https:// or wss:// addresses outside Discord (WithApiBaseUrl, WithGatewayUrl), and none is set.", pin is not null ? nameof(pin) : nameof(file));

        return pin is not null
            ? new HostCertificateTrust(ParsePin(pin), [], [.. targets])
            : new HostCertificateTrust(null, ReadRoots(file!), [.. targets]);
    }

    /// <summary>A SHA-256 fingerprint as 64 hex digits, any case, with or without colons between the pairs.</summary>
    internal static byte[] ParsePin(string pin)
    {
        string hex = pin.Trim().Replace(":", "", StringComparison.Ordinal);
        if (hex.Length != SHA256.HashSizeInBytes * 2 || !hex.All(char.IsAsciiHexDigit))
            throw new ArgumentException("The host certificate pin must be a SHA-256 fingerprint: 64 hex digits, colons between the pairs allowed, such as the host's ServerHosting.CertificateFingerprint.", nameof(pin));
        return Convert.FromHexString(hex);
    }

    /// <summary>The DER bytes of every certificate in a PEM file, or of the one in a DER file.</summary>
    private static byte[][] ReadRoots(string file)
    {
        if (string.IsNullOrWhiteSpace(file)) throw new ArgumentException("Give the host's certificate file (PEM or DER).", nameof(file));
        try
        {
            byte[] content = File.ReadAllBytes(file);
            X509Certificate2Collection found = [];
            try
            {
                if (content.AsSpan().IndexOf("-----BEGIN"u8) >= 0) found.ImportFromPem(Encoding.ASCII.GetString(content));
                else found.Add(X509CertificateLoader.LoadCertificate(content));
                if (found.Count == 0) throw new ArgumentException($"'{file}' holds no certificate.", nameof(file));
                return [.. found.Select(static c => c.RawData)];
            }
            finally
            {
                foreach (X509Certificate2 certificate in found) certificate.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new ArgumentException($"The host certificate file '{file}' couldn't be read as a PEM or DER certificate: {ex.Message}", nameof(file), ex);
        }
    }

    /// <summary>True for an https:// or wss:// address this trust covers: one of the custom addresses' host and port.</summary>
    public bool AppliesTo(Uri address)
    {
        if (!address.IsAbsoluteUri || !IsSecure(address)) return false;
        foreach ((string host, int port) in _targets)
        {
            if (port == address.Port && string.Equals(host, address.IdnHost, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>The TLS check for a connection to a covered address. Its shape is RemoteCertificateValidationCallback.</summary>
    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return false;
        X509Certificate2? loaded = certificate is X509Certificate2 ? null : X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        try
        {
            X509Certificate2 leaf = loaded ?? (X509Certificate2)certificate;
            return _pin is not null ? MatchesPin(leaf) : ChainsToRoot(leaf, chain, errors);
        }
        finally
        {
            loaded?.Dispose();
        }
    }

    private bool MatchesPin(X509Certificate2 leaf)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(leaf.RawDataMemory.Span, hash);
        DateTime now = DateTime.Now;
        return CryptographicOperations.FixedTimeEquals(hash, _pin) && now >= leaf.NotBefore && now <= leaf.NotAfter;
    }

    private bool ChainsToRoot(X509Certificate2 leaf, X509Chain? presented, SslPolicyErrors errors)
    {
        X509Certificate2Collection roots = [];
        using X509Chain chain = new();
        try
        {
            bool leafIsRoot = false;
            foreach (byte[] der in _roots)
            {
                roots.Add(X509CertificateLoader.LoadCertificate(der));
                if (der.AsSpan().SequenceEqual(leaf.RawDataMemory.Span)) leafIsRoot = true;
            }
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(roots);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
            // The intermediates the server sent; a root among them is not trusted, only the file's are
            if (presented is not null) chain.ChainPolicy.ExtraStore.AddRange(presented.ChainPolicy.ExtraStore);

            if (!chain.Build(leaf)) return false;
            return leafIsRoot || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0;
        }
        finally
        {
            foreach (X509ChainElement element in chain.ChainElements) element.Certificate.Dispose();
            foreach (X509Certificate2 root in roots) root.Dispose();
        }
    }

    /// <summary>
    /// The handler for REST calls: a plain one when <paramref name="trust"/> is null; otherwise one that sends calls to
    /// the covered addresses through a handler with this trust (which follows no redirects, so it never connects
    /// anywhere else) and every other call through a plain one.
    /// </summary>
    public static HttpMessageHandler Handler(HostCertificateTrust? trust, Func<SocketsHttpHandler> create)
    {
        if (trust is null) return create();
        SocketsHttpHandler trusted = create();
        trusted.AllowAutoRedirect = false;
        trusted.SslOptions.RemoteCertificateValidationCallback = trust.Validate;
        return new RoutingHandler(trust, create(), trusted);
    }

    private static bool IsSecure(Uri address)
        => string.Equals(address.Scheme, "https", StringComparison.OrdinalIgnoreCase) || string.Equals(address.Scheme, "wss", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDiscord(string host)
    {
        string name = host.TrimEnd('.');
        foreach (string domain in DiscordDomains)
        {
            if (name.Equals(domain, StringComparison.OrdinalIgnoreCase) || name.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Sends each request through the trusted handler when the trust covers its address, else the plain one.</summary>
    private sealed class RoutingHandler(HostCertificateTrust trust, HttpMessageHandler plain, HttpMessageHandler trusted) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _plain = new(plain, disposeHandler: true);
        private readonly HttpMessageInvoker _trusted = new(trusted, disposeHandler: true);

        private HttpMessageInvoker For(HttpRequestMessage request) => request.RequestUri is { } address && trust.AppliesTo(address) ? _trusted : _plain;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => For(request).SendAsync(request, cancellationToken);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => For(request).Send(request, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _plain.Dispose();
                _trusted.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
