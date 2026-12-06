using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A clock a test sets, for certificates made and renewed at a chosen time.</summary>
internal sealed class CertificateClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A folder in the temp folder; disposing deletes only the files the test named, then the folders, never recursively.</summary>
internal sealed class CertificateFolder : IDisposable
{
    private readonly List<string> _files = [];
    private readonly List<string> _folders = [];

    public CertificateFolder()
    {
        Root = Path.Combine(Path.GetTempPath(), "sdn-cert-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        _folders.Add(Root);
    }

    public string Root { get; }

    /// <summary>A file path in the folder (or in a subfolder, which is removed too), remembered for deletion.</summary>
    public string File(string name, string? subfolder = null)
    {
        string folder = Root;
        if (subfolder is not null)
        {
            folder = Path.Combine(Root, subfolder);
            if (!_folders.Contains(folder)) _folders.Add(folder);
        }
        string path = Path.Combine(folder, name);
        _files.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (string file in _files)
        {
            if (System.IO.File.Exists(file)) System.IO.File.Delete(file);
        }
        for (int i = _folders.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(_folders[i])) Directory.Delete(_folders[i]);
            }
            catch (IOException)
            {
                // Not empty: something the test didn't name is in it, so it is left for a person to look at
            }
        }
    }
}

/// <summary>A host serving https on a loopback port with a self-signed certificate it made itself.</summary>
internal sealed class SelfSignedHost : IAsyncDisposable
{
    public const ulong Guild = 10;
    public FakeHostBackend Backend { get; } = new();
    public string Key { get; } = ServerHosting.NewClientKey();
    public ConcurrentQueue<LogMessage> Logs { get; } = new();
    public ServerHosting Host { get; private set; } = null!;

    public static string FreeHttpsAddress() => Cluster.FreeUrl().Replace("http://localhost", "https://127.0.0.1", StringComparison.Ordinal) + "/";

    public static ServerHostingOptions Options(string pfx, string? password = null, string? listen = null)
        => new() { ListenAddress = listen ?? FreeHttpsAddress(), SelfSignedCertificatePath = pfx, CertificatePassword = password };

    public static async Task<SelfSignedHost> StartAsync(ServerHostingOptions options, TimeProvider? time = null)
    {
        SelfSignedHost rig = new();
        rig.Backend.Replies["GET /users/@me"] = (200, """{"id":"500","username":"bot","discriminator":"0","bot":true}""");
        rig.Backend.Replies["GET /guilds/10?with_counts=true"] = (200, """{"id":"10","name":"Mine","owner_id":"1","roles":[],"approximate_member_count":3}""");
        rig.Backend.Replies["GET /guilds/10/channels"] = (200, """[{"id":"100","type":0,"guild_id":"10","name":"general"}]""");
        rig.Backend.Replies["GET /guilds/10/threads/active"] = (200, """{"threads":[],"members":[]}""");
        rig.Backend.Replies["GET /guilds/10/members/500"] = (200, """{"user":{"id":"500"},"roles":[],"joined_at":"2024-01-01T00:00:00Z"}""");
        for (int attempt = 1; ; attempt++)
        {
            ServerHosting host = new(options, rig.Backend, new NativeLogger(LogLevel.Information, rig.Logs.Enqueue)) { CertificateTime = time ?? TimeProvider.System };
            host.AddClient(rig.Key, Guild, "Customer");
            try
            {
                await host.StartAsync(CancellationToken.None);
                rig.Host = host;
                return rig;
            }
            catch (Exception ex)
            {
                await host.DisposeAsync();
                // A free loopback port taken between picking and binding is tried again on another; the certificate's
                // names don't include the port, so nothing else changes
                if (attempt >= 5 || !Cluster.PortTaken(ex) || !options.ListenAddress.StartsWith("https://127.0.0.1:", StringComparison.Ordinal)) throw;
                options = options with { ListenAddress = FreeHttpsAddress() };
            }
        }
    }

    public bool Logged(LogLevel level, string text) => Logs.Any(l => l.Level == level && l.Message.Contains(text, StringComparison.Ordinal));

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}

/// <summary>The host making, keeping, reusing and replacing its own self-signed certificate.</summary>
public sealed class SelfSignedHostCertificateTests
{
    private static X509Certificate2 Saved(string pfx, string? password = null) => X509CertificateLoader.LoadPkcs12FromFile(pfx, password, X509KeyStorageFlags.EphemeralKeySet);

    private static string FingerprintOf(X509Certificate2 certificate) => Convert.ToHexString(SHA256.HashData(certificate.RawData));

    private static string Plain(string fingerprint) => fingerprint.Replace(":", "", StringComparison.Ordinal);

    [Fact]
    public async Task The_host_makes_a_certificate_saves_it_and_logs_and_exposes_its_fingerprint()
    {
        using CertificateFolder folder = new();
        string pfx = folder.File("host.pfx", "keys"); // the folder doesn't exist yet
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(pfx));

        Assert.True(File.Exists(pfx));
        using X509Certificate2 saved = Saved(pfx);
        string fingerprint = rig.Host.CertificateFingerprint!;
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", fingerprint);
        Assert.Equal(FingerprintOf(saved), Plain(fingerprint));
        Assert.True(rig.Logged(LogLevel.Information, fingerprint), "the fingerprint is logged at start");
        Assert.True(rig.Logged(LogLevel.Information, "Made a self-signed certificate"));

        // The exported PEM is the public certificate alone, the same one
        string pem = rig.Host.ExportCertificatePem();
        Assert.DoesNotContain("PRIVATE KEY", pem);
        using X509Certificate2 exported = X509Certificate2.CreateFromPem(pem);
        Assert.Equal(FingerprintOf(saved), FingerprintOf(exported));
        Assert.False(exported.HasPrivateKey);

        // ECDSA P-256, for server authentication, two years, naming the loopback addresses the host listens on
        Assert.True(saved.HasPrivateKey);
        using ECDsa? key = saved.GetECDsaPublicKey();
        Assert.NotNull(key);
        Assert.Equal(256, key.KeySize);
        Assert.InRange((saved.NotAfter - saved.NotBefore).TotalDays, 730, 731);
        X509SubjectAlternativeNameExtension names = Assert.Single(saved.Extensions.OfType<X509SubjectAlternativeNameExtension>());
        Assert.Contains("localhost", names.EnumerateDnsNames());
        Assert.Contains(IPAddress.Loopback, names.EnumerateIPAddresses());
        Assert.Contains(IPAddress.IPv6Loopback, names.EnumerateIPAddresses());
        Assert.Contains(saved.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>(), o => o.Value == "1.3.6.1.5.5.7.3.1");
        Assert.False(saved.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority);
    }

    [Fact]
    public async Task The_fingerprint_and_PEM_are_not_there_before_start()
    {
        using CertificateFolder folder = new();
        ServerHosting host = new(SelfSignedHost.Options(folder.File("host.pfx")), new FakeHostBackend(), new NativeLogger(LogLevel.Warning));
        try
        {
            Assert.Null(host.CertificateFingerprint);
            Assert.Throws<InvalidOperationException>(() => host.ExportCertificatePem());
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_host_reuses_its_certificate_across_restarts()
    {
        using CertificateFolder folder = new();
        string pfx = folder.File("host.pfx");
        string first;
        await using (SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(pfx, "secret")))
        {
            first = rig.Host.CertificateFingerprint!;
        }
        byte[] fileBefore = await File.ReadAllBytesAsync(pfx);

        await using SelfSignedHost again = await SelfSignedHost.StartAsync(SelfSignedHost.Options(pfx, "secret"));

        Assert.Equal(first, again.Host.CertificateFingerprint);
        Assert.Equal(fileBefore, await File.ReadAllBytesAsync(pfx));
        Assert.True(again.Logged(LogLevel.Information, "Using the self-signed certificate"));
        Assert.False(again.Logged(LogLevel.Warning, "a new one was made"));
    }

    [Theory]
    [InlineData(800, "has expired")]          // made 800 days ago: ended 70 days ago
    [InlineData(729, "ends within 30 days")]  // made 729 days ago: ends tomorrow
    [InlineData(710, "ends within 30 days")]  // ends in 20 days
    public async Task The_host_replaces_an_expired_or_nearly_expired_certificate_at_start(int madeDaysAgo, string reason)
    {
        using CertificateFolder folder = new();
        string pfx = folder.File("host.pfx");
        ServerHostingOptions options = SelfSignedHost.Options(pfx);
        (IReadOnlyList<string> dns, IReadOnlyList<IPAddress> ips) = options.SelfSignedNames();
        // The same names the host wants, so only the dates make it replace the certificate
        using (X509Certificate2 old = new SelfSignedCertificate(pfx, null, dns, ips, new CertificateClock(DateTimeOffset.UtcNow.AddDays(-madeDaysAgo))).Create()) { }
        using X509Certificate2 before = Saved(pfx);

        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(options);

        using X509Certificate2 after = Saved(pfx);
        Assert.NotEqual(FingerprintOf(before), FingerprintOf(after));
        Assert.Equal(FingerprintOf(after), Plain(rig.Host.CertificateFingerprint!));
        Assert.True(after.NotAfter > DateTime.Now.AddDays(700));
        Assert.True(rig.Logged(LogLevel.Warning, reason), $"logged why: {reason}");
        Assert.True(rig.Logged(LogLevel.Warning, rig.Host.CertificateFingerprint!), "the new fingerprint is in the warning");
    }

    [Fact]
    public async Task A_certificate_with_more_than_30_days_left_is_kept()
    {
        using CertificateFolder folder = new();
        string pfx = folder.File("host.pfx");
        ServerHostingOptions options = SelfSignedHost.Options(pfx);
        (IReadOnlyList<string> dns, IReadOnlyList<IPAddress> ips) = options.SelfSignedNames();
        using (X509Certificate2 old = new SelfSignedCertificate(pfx, null, dns, ips, new CertificateClock(DateTimeOffset.UtcNow.AddDays(-690))).Create()) { } // 40 days left
        using X509Certificate2 before = Saved(pfx);

        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(options);

        Assert.Equal(FingerprintOf(before), Plain(rig.Host.CertificateFingerprint!));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("empty")]
    [InlineData("other password")]
    public async Task The_host_replaces_a_missing_or_unreadable_certificate_file(string damage)
    {
        using CertificateFolder folder = new();
        string pfx = folder.File("host.pfx");
        string first;
        await using (SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(pfx, "one")))
        {
            first = rig.Host.CertificateFingerprint!;
        }
        switch (damage)
        {
            case "missing": File.Delete(pfx); break;
            case "corrupt": await File.WriteAllBytesAsync(pfx, RandomNumberGenerator.GetBytes(700)); break;
            case "empty": await File.WriteAllBytesAsync(pfx, []); break;
        }
        string password = damage == "other password" ? "two" : "one";

        await using SelfSignedHost again = await SelfSignedHost.StartAsync(SelfSignedHost.Options(pfx, password));

        Assert.NotEqual(first, again.Host.CertificateFingerprint);
        using X509Certificate2 saved = Saved(pfx, password);
        Assert.Equal(FingerprintOf(saved), Plain(again.Host.CertificateFingerprint!));
        if (damage == "missing") Assert.True(again.Logged(LogLevel.Information, "Made a self-signed certificate"));
        else Assert.True(again.Logged(LogLevel.Warning, "couldn't be read"));
    }

    [Fact]
    public async Task The_host_replaces_a_certificate_that_does_not_name_its_address()
    {
        using CertificateFolder folder = new();
        string pfx = folder.File("host.pfx");
        using (X509Certificate2 old = new SelfSignedCertificate(pfx, null, ["elsewhere.example"], [], TimeProvider.System).Create()) { }
        using X509Certificate2 before = Saved(pfx);

        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(pfx));

        Assert.NotEqual(FingerprintOf(before), Plain(rig.Host.CertificateFingerprint!));
        Assert.True(rig.Logged(LogLevel.Warning, "doesn't name every address"));
    }

    [Fact]
    public async Task A_running_host_replaces_its_certificate_when_it_becomes_due_and_serves_the_new_one()
    {
        using CertificateFolder folder = new();
        string pfx = folder.File("host.pfx");
        CertificateClock clock = new(DateTimeOffset.UtcNow);
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(pfx), clock);
        string first = rig.Host.CertificateFingerprint!;

        rig.Host.ServingCertificate!.RenewIfDue();
        Assert.Equal(first, rig.Host.CertificateFingerprint); // not due yet

        clock.Now = clock.Now.AddDays(701); // 29 days left
        rig.Host.ServingCertificate!.RenewIfDue();

        string second = rig.Host.CertificateFingerprint!;
        Assert.NotEqual(first, second);
        using (X509Certificate2 saved = Saved(pfx)) Assert.Equal(FingerprintOf(saved), Plain(second));
        Assert.True(rig.Logged(LogLevel.Warning, second), "the new fingerprint is logged");

        // A new connection gets the new certificate (made on the test's clock, so only its bytes are compared here)
        string? served = null;
        using HttpClient http = new(new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    served = certificate is null ? null : Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
                    return served == Plain(second);
                }
            }
        });
        using HttpResponseMessage reply = await http.GetAsync($"{rig.Host.RestAddress}/users/@me");
        Assert.Equal(Plain(second), served);
    }

    [Fact]
    public async Task A_stopped_host_makes_no_new_certificate_and_keeps_showing_the_last_fingerprint()
    {
        using CertificateFolder folder = new();
        string pfx = folder.File("host.pfx");
        CertificateClock clock = new(DateTimeOffset.UtcNow);
        SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(pfx), clock);
        string fingerprint, pem;
        byte[] file;
        try
        {
            fingerprint = rig.Host.CertificateFingerprint!;
            pem = rig.Host.ExportCertificatePem();
            file = await File.ReadAllBytesAsync(pfx);
        }
        finally
        {
            await rig.DisposeAsync();
        }

        clock.Now = clock.Now.AddDays(800);
        rig.Host.ServingCertificate!.RenewIfDue();

        Assert.Equal(fingerprint, rig.Host.CertificateFingerprint);
        Assert.Equal(pem, rig.Host.ExportCertificatePem());
        Assert.Equal(file, await File.ReadAllBytesAsync(pfx));
    }

    [Fact]
    public async Task The_key_file_is_encrypted_with_the_password()
    {
        using CertificateFolder folder = new();
        string pfx = folder.File("host.pfx");
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(pfx, "right"));

        Assert.ThrowsAny<CryptographicException>(() => Saved(pfx, "wrong"));
        Assert.ThrowsAny<CryptographicException>(() => Saved(pfx));
        using X509Certificate2 opened = Saved(pfx, "right");
        Assert.True(opened.HasPrivateKey);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(pfx));
    }

    [Fact]
    public void Options_take_one_certificate_source_and_no_key_file_for_a_self_signed_one()
    {
        new ServerHostingOptions { ListenAddress = "https://+:9443/", PublicAddress = "https://bots.example.com:9443", SelfSignedCertificatePath = "host.pfx" }.Validate();
        Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "https://localhost:9443/", SelfSignedCertificatePath = "host.pfx", CertificatePath = "cert.pem" }.Validate());
        using X509Certificate2 certificate = WebServerTestCertificates.SelfSigned();
        Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "https://localhost:9443/", SelfSignedCertificatePath = "host.pfx", Certificate = certificate }.Validate());
        Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "https://localhost:9443/", SelfSignedCertificatePath = "host.pfx", CertificateKeyPath = "key.pem" }.Validate());
        Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "https://localhost:9443/", SelfSignedCertificatePath = " " }.Validate());
    }

    [Fact]
    public void The_certificate_names_the_public_address_and_loopback_when_listened_on()
    {
        (IReadOnlyList<string> dns, IReadOnlyList<IPAddress> ips) = new ServerHostingOptions { ListenAddress = "https://+:9443/", PublicAddress = "https://Bots.Example.com:9443" }.SelfSignedNames();
        Assert.Equal(new[] { "bots.example.com", "localhost" }, dns);
        Assert.Equal(new[] { IPAddress.Loopback, IPAddress.IPv6Loopback }, ips);

        (dns, ips) = new ServerHostingOptions { ListenAddress = "https://10.0.0.5:9443/" }.SelfSignedNames();
        Assert.Empty(dns);
        Assert.Equal(new[] { IPAddress.Parse("10.0.0.5") }, ips);

        (dns, ips) = new ServerHostingOptions { ListenAddress = "https://10.0.0.5:9443/", PublicAddress = "https://203.0.113.7:9443" }.SelfSignedNames();
        Assert.Empty(dns);
        Assert.Equal(new[] { IPAddress.Parse("203.0.113.7"), IPAddress.Parse("10.0.0.5") }, ips);
    }
}

/// <summary>A bot of this library connecting to a host with a self-signed certificate, trusted by pin or by file.</summary>
public sealed class HostCertificateTrustTests
{
    private static DiscordBot Client(SelfSignedHost rig, Func<DiscordBot.Builder, DiscordBot.Builder>? trust = null)
    {
        DiscordBot.Builder builder = DiscordBot.NewBuilder().WithToken(rig.Key).WithRawMode()
            .WithApiBaseUrl(rig.Host.RestAddress).WithGatewayUrl(rig.Host.GatewayAddress).WithProxy(false);
        return (trust is null ? builder : trust(builder)).Build();
    }

    /// <summary>A REST call and a gateway login through the bot, both over TLS to the host.</summary>
    private static async Task ConnectsAsync(SelfSignedHost rig, DiscordBot bot)
    {
        RawRestResponse me = await bot.SendRawRestAsync(HttpMethod.Get, "/users/@me");
        Assert.Equal(200, me.StatusCode);
        Assert.Contains("\"500\"", System.Text.Encoding.UTF8.GetString(me.Body));

        await bot.StartAsync();
        await HostRig.WaitUntil(() => rig.Host.Clients.Any(c => c.ConnectedSessions == 1));
    }

    /// <summary>Both the REST call and the gateway connection fail on the certificate, and the host sees no login.</summary>
    private static async Task RefusedAsync(SelfSignedHost rig, DiscordBot bot)
    {
        HttpRequestException rest = await Assert.ThrowsAsync<HttpRequestException>(() => bot.SendRawRestAsync(HttpMethod.Get, "/users/@me"));
        AssertTlsRefused(rest);
        Exception gateway = await Assert.ThrowsAnyAsync<Exception>(() => bot.StartAsync());
        AssertTlsRefused(gateway);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route == "/users/@me");
        Assert.All(rig.Host.Clients, c => Assert.Equal(0, c.ConnectedSessions));
    }

    internal static void AssertTlsRefused(Exception failure)
    {
        for (Exception? e = failure; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException) return;
        }
        Assert.Fail($"Expected a TLS certificate refusal, got: {failure}");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_bot_reaches_a_self_signed_host_over_REST_and_the_gateway_with_a_pin(bool colons, bool upperCase)
    {
        using CertificateFolder folder = new();
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(folder.File("host.pfx")));
        string pin = rig.Host.CertificateFingerprint!;
        if (!colons) pin = pin.Replace(":", "", StringComparison.Ordinal);
        if (!upperCase) pin = pin.ToLowerInvariant();
        await using DiscordBot bot = Client(rig, b => b.WithHostCertificatePin(pin));

        await ConnectsAsync(rig, bot);
    }

    [Theory]
    [InlineData("host.crt", false)]
    [InlineData("host.cer", true)]
    public async Task A_bot_reaches_a_self_signed_host_over_REST_and_the_gateway_with_its_certificate_file(string name, bool der)
    {
        using CertificateFolder folder = new();
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(folder.File("host.pfx")));
        string file = folder.File(name);
        string pem = rig.Host.ExportCertificatePem();
        if (der)
        {
            using X509Certificate2 certificate = X509Certificate2.CreateFromPem(pem);
            await File.WriteAllBytesAsync(file, certificate.RawData);
        }
        else
        {
            await File.WriteAllTextAsync(file, pem);
        }
        await using DiscordBot bot = Client(rig, b => b.WithHostCertificateFile(file));

        await ConnectsAsync(rig, bot);
    }

    [Fact]
    public async Task The_options_take_the_pin()
    {
        using CertificateFolder folder = new();
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(folder.File("host.pfx")));
        await using DiscordBot bot = DiscordBot.FromOptions(new DiscordBotOptions
        {
            Token = rig.Key, RawMode = true, UseProxy = false, ApiBaseUrl = rig.Host.RestAddress, GatewayUrl = rig.Host.GatewayAddress,
            HostCertificatePin = rig.Host.CertificateFingerprint,
        });

        await ConnectsAsync(rig, bot);
    }

    [Fact]
    public async Task The_options_take_the_certificate_file()
    {
        using CertificateFolder folder = new();
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(folder.File("host.pfx")));
        string file = folder.File("host.crt");
        await File.WriteAllTextAsync(file, rig.Host.ExportCertificatePem());
        await using DiscordBot bot = DiscordBot.FromOptions(new DiscordBotOptions
        {
            Token = rig.Key, RawMode = true, UseProxy = false, ApiBaseUrl = rig.Host.RestAddress, GatewayUrl = rig.Host.GatewayAddress,
            HostCertificateFile = file,
        });

        await ConnectsAsync(rig, bot);
    }

    [Fact]
    public async Task A_wrong_pin_is_refused()
    {
        using CertificateFolder folder = new();
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(folder.File("host.pfx")));
        using X509Certificate2 other = WebServerTestCertificates.SelfSigned();
        await using DiscordBot bot = Client(rig, b => b.WithHostCertificatePin(Convert.ToHexString(SHA256.HashData(other.RawData))));

        await RefusedAsync(rig, bot);
    }

    [Fact]
    public async Task A_wrong_certificate_file_is_refused()
    {
        using CertificateFolder folder = new();
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(folder.File("host.pfx")));
        string file = folder.File("other.crt");
        using (X509Certificate2 other = WebServerTestCertificates.SelfSigned()) await File.WriteAllTextAsync(file, other.ExportCertificatePem());
        await using DiscordBot bot = Client(rig, b => b.WithHostCertificateFile(file));

        await RefusedAsync(rig, bot);
    }

    [Fact]
    public async Task Without_a_pin_or_file_the_system_validation_refuses_the_self_signed_host()
    {
        using CertificateFolder folder = new();
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(folder.File("host.pfx")));
        await using DiscordBot bot = Client(rig);

        await RefusedAsync(rig, bot);
    }

    [Fact]
    public async Task The_trust_covers_only_the_custom_address_s_host_and_port()
    {
        using CertificateFolder folder = new();
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(folder.File("host.pfx")));
        // A second server with the very same certificate, on another port
        await using SelfSignedHost twin = await SelfSignedHost.StartAsync(SelfSignedHost.Options(rig.Host.Options.SelfSignedCertificatePath!));
        Assert.Equal(rig.Host.CertificateFingerprint, twin.Host.CertificateFingerprint);
        DiscordAddresses addresses = DiscordAddresses.Resolve(rig.Host.RestAddress, rig.Host.GatewayAddress, certificatePin: rig.Host.CertificateFingerprint);
        HostCertificateTrust trust = addresses.Trust!;
        int port = new Uri(rig.Host.RestAddress).Port;
        int twinPort = new Uri(twin.Host.RestAddress).Port;

        using HttpClient http = new(HostCertificateTrust.Handler(trust, () => LoopbackClients.Handler()));
        using (HttpResponseMessage reached = await http.GetAsync($"https://127.0.0.1:{port}/api/v10/users/@me"))
            Assert.Equal(HttpStatusCode.Unauthorized, reached.StatusCode); // reached: TLS passed
        TestsRefuse(await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://127.0.0.1:{twinPort}/api/v10/users/@me")));
        TestsRefuse(await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://localhost:{port}/api/v10/users/@me"))); // same server, other host name

        using GatewayClient gateway = new(rig.Key, DiscordIntents.Guilds, Json.Options, gatewayUri: new Uri($"wss://127.0.0.1:{twinPort}/gateway/?v=10&encoding=json"), followResumeUrl: false, useProxy: false, hostTrust: trust);
        TestsRefuse(await Assert.ThrowsAnyAsync<Exception>(() => gateway.ConnectAsync(CancellationToken.None)));

        Assert.True(trust.AppliesTo(new Uri($"https://127.0.0.1:{port}/api/v10/x")));
        Assert.True(trust.AppliesTo(new Uri($"wss://127.0.0.1:{port}/gateway")));
        Assert.False(trust.AppliesTo(new Uri($"http://127.0.0.1:{port}/api/v10/x")));
        Assert.False(trust.AppliesTo(new Uri("https://discord.com/api/v10/x")));
        Assert.False(trust.AppliesTo(new Uri("wss://gateway.discord.gg/")));
    }

    private static void TestsRefuse(Exception failure) => AssertTlsRefused(failure);

    [Fact]
    public void Discord_s_own_addresses_are_never_covered()
    {
        const string Pin = "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF";
        Assert.Throws<ArgumentException>(() => DiscordAddresses.Resolve(null, null, certificatePin: Pin));
        Assert.Throws<ArgumentException>(() => DiscordAddresses.Resolve("https://discord.com/api/v10", null, certificatePin: Pin));
        Assert.Throws<ArgumentException>(() => DiscordAddresses.Resolve(null, "wss://gateway.discord.gg", certificatePin: Pin));
        Assert.Throws<ArgumentException>(() => DiscordAddresses.Resolve("http://127.0.0.1:1/api/v10", "ws://127.0.0.1:1/gateway", certificatePin: Pin)); // no TLS to trust
        Assert.Throws<ArgumentException>(() => DiscordBot.NewBuilder().WithToken("x").WithHostCertificatePin(Pin).Build());

        // A custom REST address with Discord's gateway: only the custom one is covered
        HostCertificateTrust trust = DiscordAddresses.Resolve("https://bots.example.com:9443/api/v10", "wss://gateway.discord.gg", certificatePin: Pin).Trust!;
        Assert.True(trust.AppliesTo(new Uri("https://bots.example.com:9443/api/v10/users/@me")));
        Assert.False(trust.AppliesTo(new Uri("wss://gateway.discord.gg/?v=10&encoding=json")));
        Assert.False(trust.AppliesTo(new Uri("https://bots.example.com/api/v10/users/@me"))); // port 443, not 9443
        Assert.Null(DiscordAddresses.Resolve("https://bots.example.com:9443/api/v10", null).Trust);
    }

    [Fact]
    public void A_pin_or_file_that_can_not_be_used_is_refused_when_the_bot_is_built()
    {
        using CertificateFolder folder = new();
        const string Rest = "https://127.0.0.1:9443/api/v10";
        string good = new('a', 64);
        Assert.Equal(32, HostCertificateTrust.ParsePin("AA:bb:" + new string('C', 60)).Length);
        foreach (string bad in (string[])["", "zz" + new string('a', 62), new('a', 62), new('a', 66), "AA-BB" + new string('a', 60)])
            Assert.Throws<ArgumentException>(() => DiscordAddresses.Resolve(Rest, null, certificatePin: bad));

        string missing = folder.File("missing.crt");
        string keyOnly = folder.File("key.pem");
        string junk = folder.File("junk.cer");
        using (ECDsa key = ECDsa.Create()) File.WriteAllText(keyOnly, key.ExportPkcs8PrivateKeyPem());
        File.WriteAllBytes(junk, RandomNumberGenerator.GetBytes(300));
        foreach (string file in (string[])[missing, keyOnly, junk, " "])
            Assert.Throws<ArgumentException>(() => DiscordAddresses.Resolve(Rest, null, certificateFile: file));

        string crt = folder.File("host.crt");
        using (X509Certificate2 certificate = WebServerTestCertificates.SelfSigned()) File.WriteAllText(crt, certificate.ExportCertificatePem());
        Assert.Throws<ArgumentException>(() => DiscordAddresses.Resolve(Rest, null, certificatePin: good, certificateFile: crt)); // one or the other
        Assert.Throws<ArgumentException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", ApiBaseUrl = Rest, HostCertificatePin = "nope" }));
        Assert.NotNull(DiscordAddresses.Resolve(Rest, null, certificateFile: crt).Trust);
        Assert.NotNull(DiscordAddresses.Resolve(Rest, null, certificatePin: good).Trust);
    }
}

/// <summary>Trust checks against a plain https server with a chosen certificate: dates, and names under an authority.</summary>
public sealed class HostCertificateChecksTests
{
    private static async Task<int> ServeAsync(List<IAsyncDisposable> servers, X509Certificate2 certificate)
    {
        WebServer server = new("https://127.0.0.1:0/", ServerCertificate.FromCertificate(certificate), (r, _) => r.RespondAsync(200, "{}"u8.ToArray(), "application/json"), null);
        servers.Add(server);
        server.Start();
        await Task.Yield();
        return server.Port;
    }

    private static X509Certificate2 SelfSigned(DateTimeOffset from, DateTimeOffset until)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256);
        SubjectAlternativeNameBuilder names = new();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(from, until);
    }

    private static async Task<HttpResponseMessage> GetAsync(int port, string? pin = null, string? file = null)
    {
        DiscordAddresses addresses = DiscordAddresses.Resolve($"https://127.0.0.1:{port}/api/v10", null, certificatePin: pin, certificateFile: file);
        using HttpClient http = new(HostCertificateTrust.Handler(addresses.Trust, () => LoopbackClients.Handler()));
        return await http.GetAsync($"https://127.0.0.1:{port}/api/v10/users/@me");
    }

    [Fact]
    public async Task An_expired_or_not_yet_valid_certificate_is_refused_by_file_and_by_pin()
    {
        using CertificateFolder folder = new();
        List<IAsyncDisposable> servers = [];
        try
        {
            foreach ((DateTimeOffset from, DateTimeOffset until) in ((DateTimeOffset, DateTimeOffset)[])[(DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(-1)), (DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddDays(10))])
            {
                using X509Certificate2 certificate = SelfSigned(from, until);
                int port = await ServeAsync(servers, certificate);
                string file = folder.File($"c{port}.crt");
                await File.WriteAllTextAsync(file, certificate.ExportCertificatePem());

                HostCertificateTrustTests.AssertTlsRefused(await Assert.ThrowsAsync<HttpRequestException>(() => GetAsync(port, file: file)));
                HostCertificateTrustTests.AssertTlsRefused(await Assert.ThrowsAsync<HttpRequestException>(() => GetAsync(port, pin: Convert.ToHexString(SHA256.HashData(certificate.RawData)))));
            }

            // The same kind of certificate in date passes both ways
            using X509Certificate2 current = SelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10));
            int good = await ServeAsync(servers, current);
            string currentFile = folder.File("current.crt");
            await File.WriteAllTextAsync(currentFile, current.ExportCertificatePem());
            using HttpResponseMessage byFile = await GetAsync(good, file: currentFile);
            using HttpResponseMessage byPin = await GetAsync(good, pin: Convert.ToHexString(SHA256.HashData(current.RawData)));
            Assert.Equal(HttpStatusCode.OK, byFile.StatusCode);
            Assert.Equal(HttpStatusCode.OK, byPin.StatusCode);
        }
        finally
        {
            foreach (IAsyncDisposable server in servers) await server.DisposeAsync();
            // On Windows a handshake that failed over an expired certificate leaves the server's private key held by the
            // TLS credential until that is collected, and the key file Windows made for it (in the user's key folder)
            // stays if the test run ends first. Collected here so the run leaves no key file behind
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    [Fact]
    public async Task A_file_with_an_authority_trusts_certificates_it_issued_for_the_address_only()
    {
        using CertificateFolder folder = new();
        using ECDsa rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest rootRequest = new("CN=Test Root", rootKey, HashAlgorithmName.SHA256);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using X509Certificate2 root = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        string rootFile = folder.File("root.crt");
        await File.WriteAllTextAsync(rootFile, root.ExportCertificatePem());

        X509Certificate2 Issue(string? dns, IPAddress? ip)
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            CertificateRequest request = new("CN=leaf", key, HashAlgorithmName.SHA256);
            SubjectAlternativeNameBuilder names = new();
            if (dns is not null) names.AddDnsName(dns);
            if (ip is not null) names.AddIpAddress(ip);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            using X509Certificate2 issued = request.Create(root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(10), RandomNumberGenerator.GetBytes(16));
            return issued.CopyWithPrivateKey(key);
        }

        List<IAsyncDisposable> servers = [];
        try
        {
            using X509Certificate2 named = Issue(null, IPAddress.Loopback);
            using X509Certificate2 misnamed = Issue("other.example", null);
            int namedPort = await ServeAsync(servers, named);
            int misnamedPort = await ServeAsync(servers, misnamed);

            using HttpResponseMessage issued = await GetAsync(namedPort, file: rootFile);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            HostCertificateTrustTests.AssertTlsRefused(await Assert.ThrowsAsync<HttpRequestException>(() => GetAsync(misnamedPort, file: rootFile)));
        }
        finally
        {
            foreach (IAsyncDisposable server in servers) await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_self_signed_certificate_in_the_file_is_trusted_as_it_is_without_a_name_check()
    {
        using CertificateFolder folder = new();
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=other.example", key, HashAlgorithmName.SHA256);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("other.example");
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 misnamed = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(10));
        string file = folder.File("leaf.crt");
        await File.WriteAllTextAsync(file, misnamed.ExportCertificatePem());
        List<IAsyncDisposable> servers = [];
        try
        {
            int port = await ServeAsync(servers, misnamed);

            using HttpResponseMessage trusted = await GetAsync(port, file: file);
            Assert.Equal(HttpStatusCode.OK, trusted.StatusCode);
        }
        finally
        {
            foreach (IAsyncDisposable server in servers) await server.DisposeAsync();
        }
    }
}
