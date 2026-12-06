using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>The strict request reader: what it accepts and every kind of request it refuses.</summary>
public class HttpRequestHeadTests
{
    private static HttpRequestHead Parse(string head)
    {
        Assert.True(HttpRequestHead.TryParse(Encoding.Latin1.GetBytes(head), 100, out HttpRequestHead? parsed, out _, out string? error), error);
        return parsed!;
    }

    private static int Refused(string head, int maxHeaders = 100)
    {
        Assert.False(HttpRequestHead.TryParse(Encoding.Latin1.GetBytes(head), maxHeaders, out _, out int status, out _));
        return status;
    }

    [Fact]
    public void A_normal_request_is_read()
    {
        HttpRequestHead head = Parse("POST /api/v10/channels/1/messages?limit=5 HTTP/1.1\r\nHost: x\r\nContent-Length: 12\r\nAuthorization: Bot abc\r\nX-Note:  spaced value \t");

        Assert.Equal("POST", head.Method);
        Assert.Equal("/api/v10/channels/1/messages", head.Path);
        Assert.Equal("?limit=5", head.Query);
        Assert.Equal("/api/v10/channels/1/messages?limit=5", head.Target);
        Assert.Equal(12, head.ContentLength);
        Assert.Equal("Bot abc", head["authorization"]);
        Assert.Equal("spaced value", head["X-Note"]);
        Assert.False(head.Close);
        Assert.True(head.HasBody);
    }

    [Fact]
    public void Chunked_close_and_expect_are_understood()
    {
        HttpRequestHead head = Parse("PUT / HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\nExpect: 100-continue");

        Assert.True(head.Chunked);
        Assert.Null(head.ContentLength);
        Assert.True(head.Close);
        Assert.True(head.ExpectsContinue);
    }

    [Fact]
    public void Http10_closes_unless_kept_alive_and_needs_no_host()
    {
        Assert.True(Parse("GET / HTTP/1.0").Close);
        Assert.False(Parse("GET / HTTP/1.0\r\nConnection: keep-alive").Close);
    }

    [Fact]
    public void Repeated_identical_content_lengths_are_allowed()
    {
        Assert.Equal(3, Parse("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\nContent-Length: 3").ContentLength);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: x\r\n folded")]                                  // obs-fold
    [InlineData("GET / HTTP/1.1\nHost: x")]                                                // bare LF
    [InlineData("GET / HTTP/1.1\r\nHost: x\rY: z")]                                        // bare CR
    [InlineData("GET / HTTP/1.1\r\nHost : x")]                                             // space before the colon
    [InlineData("GET / HTTP/1.1")]                                                          // no Host
    [InlineData("GET / HTTP/1.1\r\nHost: x\r\nHost: y")]                                   // two Hosts
    [InlineData("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\nTransfer-Encoding: chunked")]
    [InlineData("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\nContent-Length: 4")]
    [InlineData("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 3, 3")]
    [InlineData("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: -1")]
    [InlineData("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: +3")]
    [InlineData("GET /a/../b HTTP/1.1\r\nHost: x")]
    [InlineData("GET /a/%2e%2E/b HTTP/1.1\r\nHost: x")]
    [InlineData("GET /a/./b HTTP/1.1\r\nHost: x")]
    [InlineData("GET /a%2fb HTTP/1.1\r\nHost: x")]
    [InlineData("GET /a%5Cb HTTP/1.1\r\nHost: x")]
    [InlineData("GET /a\\b HTTP/1.1\r\nHost: x")]
    [InlineData("GET /a%zz HTTP/1.1\r\nHost: x")]
    [InlineData("GET /a#b HTTP/1.1\r\nHost: x")]
    [InlineData("GET http://x/ HTTP/1.1\r\nHost: x")]                                       // absolute form
    [InlineData("GET  / HTTP/1.1\r\nHost: x")]                                              // double space
    [InlineData("G(T / HTTP/1.1\r\nHost: x")]
    [InlineData("GET / HTTP/1.1\r\nHost: x\r\nX: a\u0001b")]
    [InlineData("GET / HTTP/1.1\r\nHost: x\r\nAuthorization: a\r\nAuthorization: b")]
    [InlineData("GET / HTTP/1.0\r\nTransfer-Encoding: chunked")]
    public void Ambiguous_or_broken_requests_get_400(string head)
    {
        Assert.Equal(400, Refused(head));
    }

    [Fact]
    public void Other_refusals_have_their_own_status()
    {
        Assert.Equal(505, Refused("GET / HTTP/2.0\r\nHost: x"));
        Assert.Equal(501, Refused("POST / HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: gzip, chunked"));
        Assert.Equal(417, Refused("POST / HTTP/1.1\r\nHost: x\r\nExpect: something"));
        Assert.Equal(431, Refused("GET / HTTP/1.1\r\nHost: x\r\nA: 1\r\nB: 2", maxHeaders: 2));
        Assert.Equal(414, Refused("GET /" + new string('a', 9000) + " HTTP/1.1\r\nHost: x"));
    }
}

public class ListenAddressTests
{
    [Fact]
    public void Addresses_are_read_with_their_bind_addresses()
    {
        ListenAddress all = ListenAddress.Parse("https://+:9443/");
        ListenAddress local = ListenAddress.Parse("http://localhost:8080");
        ListenAddress one = ListenAddress.Parse("http://127.0.0.1:81/");
        ListenAddress v6 = ListenAddress.Parse("http://[::1]:82/");
        // Every address is one dual-mode IPv6 socket where the system has IPv6; localhost is both loopbacks
        IPAddress every = Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
        IPAddress[] loopbacks = Socket.OSSupportsIPv6 ? [IPAddress.Loopback, IPAddress.IPv6Loopback] : [IPAddress.Loopback];

        Assert.True(all.Secure);
        Assert.Equal(9443, all.Port);
        Assert.Equal([every], all.Addresses);
        Assert.Equal([every], ListenAddress.Parse("http://*:80/").Addresses);
        Assert.Equal([every], ListenAddress.Parse("http://0.0.0.0:80/").Addresses);
        Assert.Equal([every], ListenAddress.Parse("http://[::]:80/").Addresses);
        Assert.Equal(loopbacks, local.Addresses);
        Assert.Equal(8080, local.Port);
        Assert.False(local.Secure);
        Assert.Equal([IPAddress.Loopback], one.Addresses);
        Assert.Equal([IPAddress.IPv6Loopback], v6.Addresses);
        Assert.Equal(443, ListenAddress.Parse("https://*").Port);
    }

    [Theory]
    [InlineData("ftp://+:21/")]
    [InlineData("+:80")]
    [InlineData("http://+:80/api/")]
    [InlineData("http://+:80/?x=1")]
    [InlineData("http://user@127.0.0.1:80/")]
    public void Other_addresses_are_refused(string address)
    {
        Assert.Throws<ArgumentException>(() => ListenAddress.Parse(address));
    }
}

/// <summary>The server over real sockets: keep-alive, bodies, limits, TLS and WebSockets.</summary>
/// <remarks>IAsyncLifetime, not IAsyncDisposable: xunit 2 calls only IAsyncLifetime.DisposeAsync (and Dispose) on a test class.</remarks>
public sealed class WebServerTests : IAsyncLifetime
{
    private WebServer? _server;
    private Func<WebServerRequest, Task> _handler = Echo;
    // Ends a hung client call, so a failure shows as a failure instead of a run that never ends
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(30));

    private static async Task Echo(WebServerRequest request)
    {
        byte[]? body = await request.ReadBodyAsync(1024);
        if (body is null)
        {
            await request.RespondAsync(413, ReadOnlyMemory<byte>.Empty, null);
            return;
        }
        byte[] reply = Encoding.UTF8.GetBytes($"{request.Method} {request.Target} {body.Length} {Encoding.UTF8.GetString(body)}");
        await request.RespondAsync(200, reply, "text/plain", [new("X-Seen", "yes")]);
    }

    private int Start(WebServerLimits? limits = null, ServerCertificate? certificate = null)
    {
        _server = new WebServer(certificate is null ? "http://127.0.0.1:0/" : "https://127.0.0.1:0/", certificate, (r, _) => _handler(r), null, limits);
        _server.Start();
        return _server.Port;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        _limit.Dispose();
    }

    /// <summary>Sends raw bytes and reads everything the server sends until it closes or goes quiet.</summary>
    private static async Task<string> RawAsync(int port, string request, TimeSpan? quiet = null)
    {
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.Latin1.GetBytes(request));
        return await ReadAllAsync(stream, quiet ?? TimeSpan.FromSeconds(3));
    }

    private static async Task<string> ReadAllAsync(Stream stream, TimeSpan quiet)
    {
        StringBuilder text = new();
        byte[] buffer = new byte[8192];
        while (true)
        {
            using CancellationTokenSource wait = new(quiet);
            int read;
            try { read = await stream.ReadAsync(buffer, wait.Token); }
            catch (OperationCanceledException) { break; }
            catch (IOException) { break; }
            if (read == 0) break;
            text.Append(Encoding.Latin1.GetString(buffer, 0, read));
        }
        return text.ToString();
    }

    private static int Count(string text, string part)
    {
        int count = 0;
        for (int at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + 1, StringComparison.Ordinal)) count++;
        return count;
    }

    [Fact]
    public async Task HttpClient_requests_are_answered_and_the_connection_is_reused()
    {
        int port = Start();
        using HttpClient client = LoopbackClients.Http();

        for (int i = 0; i < 3; i++)
        {
            using StringContent hello = new("hello");
            using HttpResponseMessage response = await client.PostAsync($"http://127.0.0.1:{port}/echo?n={i}", hello);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal($"POST /echo?n={i} 5 hello", await response.Content.ReadAsStringAsync());
            Assert.Equal("yes", response.Headers.GetValues("X-Seen").Single());
        }
        Assert.Equal(1, _server!.OpenConnections);
    }

    [IPv6LoopbackFact]
    public async Task IPv6_addresses_are_served()
    {
        await using WebServer server = new("http://[::1]:0/", null, (r, _) => Echo(r), null);
        server.Start();
        using HttpClient client = LoopbackClients.Http();

        using HttpResponseMessage response = await client.GetAsync($"http://[::1]:{server.Port}/six");

        Assert.Equal("GET /six 0 ", await response.Content.ReadAsStringAsync());
    }

    [IPv6LoopbackFact]
    public async Task Localhost_is_served_on_both_IPv4_and_IPv6_loopback()
    {
        // The server takes a free port on 127.0.0.1 and then the same number on ::1, which can be held by another
        // process or test on that address alone (it is then skipped, and only IPv4 is served). A try on another port
        // is made up to five times; if every one is served on IPv4 only, the server does not bind ::1 and the test fails
        WebServer? server = null;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                server = new WebServer("http://localhost:0/", null, (r, _) => Echo(r), null);
                server.Start();
                if (await ListensOnAsync(IPAddress.IPv6Loopback, server.Port) || attempt == 5) break;
                await server.DisposeAsync();
                server = null;
            }
            using HttpClient client = LoopbackClients.Http();

            using HttpResponseMessage four = await client.GetAsync($"http://127.0.0.1:{server.Port}/four");
            using HttpResponseMessage six = await client.GetAsync($"http://[::1]:{server.Port}/six");

            Assert.Equal("GET /four 0 ", await four.Content.ReadAsStringAsync());
            Assert.Equal("GET /six 0 ", await six.Content.ReadAsStringAsync());
        }
        finally
        {
            if (server is not null) await server.DisposeAsync();
        }
    }

    private static async Task<bool> ListensOnAsync(IPAddress address, int port)
    {
        using Socket probe = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await probe.ConnectAsync(new IPEndPoint(address, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Pipelined_requests_are_answered_in_order()
    {
        int port = Start();

        string reply = await RawAsync(port,
            "POST /a HTTP/1.1\r\nHost: x\r\nContent-Length: 2\r\n\r\nhiGET /b HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

        Assert.Equal(2, Count(reply, "HTTP/1.1 200 OK"));
        Assert.True(reply.IndexOf("POST /a 2 hi", StringComparison.Ordinal) < reply.IndexOf("GET /b 0", StringComparison.Ordinal));
        Assert.Contains("Connection: close", reply);
    }

    [Fact]
    public async Task A_chunked_body_with_trailers_is_read()
    {
        int port = Start();

        string reply = await RawAsync(port,
            "POST /c HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n3;ext=1\r\nabc\r\n2\r\nde\r\n0\r\nX-Trailer: 1\r\n\r\n");

        Assert.Contains("POST /c 5 abcde", reply);
    }

    [Theory]
    [InlineData("3\r\nabcX\r\n0\r\n\r\n")]   // no CRLF after the data
    [InlineData("zz\r\nab\r\n0\r\n\r\n")]    // not hex
    [InlineData("3\nabc\r\n0\r\n\r\n")]      // bare LF
    public async Task A_broken_chunked_body_gets_400_and_the_connection_closes(string chunks)
    {
        int port = Start();

        // RawAsync can't tell a closed connection from a quiet one that stayed open: null here is a connection still open
        string? reply = await Stage1.RawUntilClosedAsync(port, "POST / HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n" + chunks + "GET / HTTP/1.1\r\nHost: x\r\n\r\n", TimeSpan.FromSeconds(30));

        Assert.NotNull(reply);
        Assert.StartsWith("HTTP/1.1 400 ", reply);
        Assert.Equal(1, Count(reply, "HTTP/1.1 "));
    }

    [Fact]
    public async Task Expect_continue_gets_100_before_the_body_is_read()
    {
        int port = Start();
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n"u8.ToArray());

        byte[] buffer = new byte[64];
        int read = await stream.ReadAsync(buffer, _limit.Token);
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\n", Encoding.ASCII.GetString(buffer, 0, read));
        await stream.WriteAsync("abc"u8.ToArray());
        Assert.Contains("POST / 3 abc", await ReadAllAsync(stream, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task A_refused_body_is_not_read_but_the_reply_still_arrives()
    {
        int port = Start();
        _handler = r => r.RespondAsync(401, ReadOnlyMemory<byte>.Empty, null);
        using HttpClient client = LoopbackClients.Http();

        using ByteArrayContent body = new(new byte[2 * 1024 * 1024]);
        using HttpResponseMessage response = await client.PostAsync($"http://127.0.0.1:{port}/", body);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_body_over_the_handlers_limit_gets_413()
    {
        int port = Start();
        using HttpClient client = LoopbackClients.Http();

        using ByteArrayContent body = new(new byte[5000]);
        using HttpResponseMessage response = await client.PostAsync($"http://127.0.0.1:{port}/", body);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Bad_requests_get_400_and_large_headers_431()
    {
        int port = Start(new WebServerLimits { MaxHeaderBytes = 1024 });

        Assert.StartsWith("HTTP/1.1 400 ", await RawAsync(port, "GET / HTTP/1.1\r\nHost: x\r\nA : b\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 400 ", await RawAsync(port, "GET / HTTP/1.1\nHost: x\n\n"));
        Assert.StartsWith("HTTP/1.1 431 ", await RawAsync(port, "GET / HTTP/1.1\r\nHost: x\r\nA: " + new string('a', 2000) + "\r\n\r\n"));
    }

    [Fact]
    public async Task A_slow_client_is_closed_after_the_header_time()
    {
        int port = Start(new WebServerLimits { HeaderTimeout = TimeSpan.FromMilliseconds(300) });
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync("GET / HTTP/1.1\r\nHo"u8.ToArray());

        byte[] buffer = new byte[16];
        using CancellationTokenSource wait = new(TimeSpan.FromSeconds(5));
        int read;
        try { read = await stream.ReadAsync(buffer, wait.Token); }
        catch (IOException) { read = 0; }

        Assert.Equal(0, read); // closed by the server, well before the 5 seconds
        Assert.False(wait.IsCancellationRequested);
    }

    [Fact]
    public async Task Connections_over_the_limit_are_closed()
    {
        int port = Start(new WebServerLimits { MaxConnections = 1 });
        using TcpClient first = new();
        await first.ConnectAsync(IPAddress.Loopback, port);
        await first.GetStream().WriteAsync("GET / HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
        byte[] buffer = new byte[256];
        Assert.True(await first.GetStream().ReadAsync(buffer, _limit.Token) > 0); // the first is open and served

        using TcpClient second = new();
        await second.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = second.GetStream();
        using CancellationTokenSource wait = new(TimeSpan.FromSeconds(10));
        int read;
        try
        {
            await stream.WriteAsync("GET / HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray(), wait.Token);
            read = await stream.ReadAsync(buffer, wait.Token);
        }
        catch (IOException)
        {
            read = 0; // reset by the server
        }

        // Closed by the server without a reply: not a connection held open in silence until the wait ran out
        Assert.False(wait.IsCancellationRequested);
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task A_handler_that_throws_gives_500_and_the_server_keeps_serving()
    {
        int port = Start();
        _handler = r => r.Path == "/boom" ? throw new InvalidOperationException("boom") : Echo(r);
        using HttpClient client = LoopbackClients.Http();

        using HttpResponseMessage failed = await client.GetAsync($"http://127.0.0.1:{port}/boom");
        using HttpResponseMessage fine = await client.GetAsync($"http://127.0.0.1:{port}/fine");

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, fine.StatusCode);
    }

    [Fact]
    public async Task Reply_headers_that_could_split_the_reply_are_dropped()
    {
        int port = Start();
        _handler = r => r.RespondAsync(200, "x"u8.ToArray(), "text/plain\r\nX-Evil: 1", [new("X-Bad", "a\r\nX-Evil: 2"), new("X-Good", "ok")]);

        string reply = await RawAsync(port, "GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

        Assert.DoesNotContain("X-Evil", reply);
        Assert.Contains("X-Good: ok", reply);
    }

    [Fact]
    public async Task WebSockets_connect_and_echo()
    {
        int port = Start();
        _handler = async r =>
        {
            using WebSocket? socket = await r.AcceptWebSocketAsync();
            byte[] buffer = new byte[1024];
            ValueWebSocketReceiveResult received = await socket!.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
            await socket.SendAsync(buffer.AsMemory(0, received.Count), WebSocketMessageType.Text, true, CancellationToken.None);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        };
        using ClientWebSocket client = LoopbackClients.Socket();

        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/gateway"), _limit.Token);
        await client.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, true, _limit.Token);
        byte[] buffer = new byte[64];
        WebSocketReceiveResult result = await client.ReceiveAsync(buffer, _limit.Token);

        Assert.Equal("ping", Encoding.UTF8.GetString(buffer, 0, result.Count));
    }

    [Theory]
    [InlineData("GET /gateway HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n\r\n")]                                   // no key
    [InlineData("GET /gateway HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: c2hvcnQ=\r\nSec-WebSocket-Version: 13\r\n\r\n")]     // key not 16 bytes
    [InlineData("GET /gateway HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 8\r\n\r\n")]
    [InlineData("GET /gateway HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\nearly")] // data before the 101
    public async Task Broken_WebSocket_handshakes_get_400(string request)
    {
        int port = Start();
        _handler = async r => Assert.Null(await r.AcceptWebSocketAsync());

        string reply = await RawAsync(port, request);

        Assert.StartsWith("HTTP/1.1 400 ", reply);
        Assert.DoesNotContain("101", reply);
    }

    [Fact]
    public async Task A_WebSocket_handshake_gets_the_right_accept_value()
    {
        int port = Start();
        _handler = async r => { using WebSocket? s = await r.AcceptWebSocketAsync(); };

        // The example from RFC 6455, section 1.3
        string reply = await RawAsync(port, "GET /gateway HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n", TimeSpan.FromSeconds(1));

        Assert.StartsWith("HTTP/1.1 101 Switching Protocols\r\n", reply);
        Assert.Contains("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n", reply);
    }

    private static X509Certificate2 SelfSigned(string name = "localhost")
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static HttpClient TrustingClient(X509Certificate2 expected, List<string>? seen = null) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate is null) return false;
                seen?.Add(certificate.Subject);
                return certificate.GetCertHashString() == expected.GetCertHashString();
            }
        }
    });

    [Fact]
    public async Task Https_works_with_a_certificate_the_app_loaded()
    {
        using X509Certificate2 certificate = SelfSigned();
        int port = Start(certificate: ServerCertificate.FromCertificate(certificate));
        using HttpClient client = TrustingClient(certificate);

        using StringContent tls = new("tls");
        using HttpResponseMessage response = await client.PostAsync($"https://127.0.0.1:{port}/secure", tls);

        Assert.Equal("POST /secure 3 tls", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Https_works_with_PEM_and_PFX_files()
    {
        string folder = Path.Combine(Path.GetTempPath(), "sdn-web-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string pem = Path.Combine(folder, "cert.pem");
        string keyFile = Path.Combine(folder, "key.pem");
        string pfx = Path.Combine(folder, "cert.pfx");
        try
        {
            using X509Certificate2 certificate = SelfSigned();
            await File.WriteAllTextAsync(pem, certificate.ExportCertificatePem());
            using (RSA privateKey = certificate.GetRSAPrivateKey()!)
                await File.WriteAllTextAsync(keyFile, privateKey.ExportPkcs8PrivateKeyPem());
            await File.WriteAllBytesAsync(pfx, certificate.Export(X509ContentType.Pkcs12, "pw"));

            // Each loaded only when its server is made: the server owns it and disposes it with itself, so a failure
            // with the first leaves no second one undisposed
            Func<ServerCertificate>[] sources = [() => ServerCertificate.FromFiles(pem, keyFile, null, null), () => ServerCertificate.FromFiles(pfx, null, "pw", null)];
            foreach (Func<ServerCertificate> source in sources)
            {
                await using WebServer server = new("https://127.0.0.1:0/", source(), (r, _) => Echo(r), null);
                server.Start();
                using HttpClient client = TrustingClient(certificate);
                using HttpResponseMessage response = await client.GetAsync($"https://127.0.0.1:{server.Port}/f");
                Assert.Equal("GET /f 0 ", await response.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            // Each by its exact path, and a failure to delete one (a file still held) must not replace the test's own result
            foreach (string file in (string[])[pem, keyFile, pfx])
            {
                try
                {
                    File.Delete(file); // no error when the file isn't there
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            try
            {
                Directory.Delete(folder); // not recursive: a file left in it is not ours to delete
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file the test didn't make, or one still held: it must not replace the test's own result
            }
        }
    }

    [Fact]
    public async Task Plain_http_to_an_https_port_fails_the_handshake_without_harming_the_server()
    {
        using X509Certificate2 certificate = SelfSigned();
        int port = Start(certificate: ServerCertificate.FromCertificate(certificate));

        await RawAsync(port, "GET / HTTP/1.1\r\nHost: x\r\n\r\n", TimeSpan.FromSeconds(2));
        using HttpClient client = TrustingClient(certificate);
        using HttpResponseMessage response = await client.GetAsync($"https://127.0.0.1:{port}/after");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Https_needs_a_certificate_and_http_refuses_one()
    {
        using X509Certificate2 certificate = SelfSigned();
        Assert.Throws<ArgumentException>(() => new WebServer("https://127.0.0.1:0/", null, (_, _) => Task.CompletedTask, null));
        // The server refuses it, so it never owns it: disposed here
        using ServerCertificate refused = ServerCertificate.FromCertificate(certificate);
        Assert.Throws<ArgumentException>(() => new WebServer("http://127.0.0.1:0/", refused, (_, _) => Task.CompletedTask, null));
        using X509Certificate2 publicOnly = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
        Assert.Throws<ArgumentException>(() => ServerCertificate.FromCertificate(publicOnly));
    }

    [Fact]
    public async Task Stopping_the_server_closes_open_WebSockets()
    {
        int port = Start();
        TaskCompletionSource accepted = new();
        _handler = async r =>
        {
            using WebSocket? socket = await r.AcceptWebSocketAsync();
            accepted.SetResult();
            await socket!.ReceiveAsync(new byte[16].AsMemory(), CancellationToken.None);
        };
        using ClientWebSocket client = LoopbackClients.Socket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), _limit.Token);
        await accepted.Task.WaitAsync(_limit.Token);

        await _server!.DisposeAsync();
        _server = null;

        // The server cut the connection (or closed it): the client's receive ends at once, not when its own wait runs out.
        // A timeout here throws OperationCanceledException, which fails the test.
        using CancellationTokenSource wait = new(TimeSpan.FromSeconds(10));
        bool ended;
        try
        {
            WebSocketReceiveResult result = await client.ReceiveAsync(new byte[16], wait.Token);
            ended = result.MessageType == WebSocketMessageType.Close;
        }
        catch (WebSocketException)
        {
            ended = true;
        }
        Assert.True(ended);
        Assert.False(wait.IsCancellationRequested);
    }
}

/// <summary>The host serving https itself with a certificate from its options: REST and the gateway over TLS.</summary>
public sealed class HostingHttpsTests : IAsyncLifetime
{
    private readonly FakeHostBackend _backend = new();
    private readonly string _key = SimpleDiscordNet.Hosting.ServerHosting.NewClientKey();
    private readonly X509Certificate2 _certificate = WebServerTestCertificates.SelfSigned();
    private SimpleDiscordNet.Hosting.ServerHosting _host = null!;

    public async Task InitializeAsync()
    {
        _backend.Replies["GET /users/@me"] = (200, """{"id":"500","username":"bot","discriminator":"0","bot":true}""");
        // A port taken between picking it and binding it is tried again on another
        (_host, _) = await Cluster.StartOnFreePortAsync(url =>
        {
            string address = url.Replace("http://localhost", "https://127.0.0.1", StringComparison.Ordinal) + "/";
            SimpleDiscordNet.Hosting.ServerHosting host = new(new SimpleDiscordNet.Hosting.ServerHostingOptions { ListenAddress = address, Certificate = _certificate },
                _backend, new SimpleDiscordNet.Logging.NativeLogger(SimpleDiscordNet.Logging.LogLevel.Warning));
            host.AddClient(_key, 10, "Customer");
            return host;
        }, host => host.StartAsync(CancellationToken.None), host => host.DisposeAsync());
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        _certificate.Dispose(); // the app's own certificate: the host left it alone
    }

    private bool Trusted(X509Certificate? certificate) => certificate is not null && certificate.GetCertHashString() == _certificate.GetCertHashString();

    [Fact]
    public async Task REST_works_over_https()
    {
        using HttpClient http = new(new SocketsHttpHandler { UseProxy = false, SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, c, _, _) => Trusted(c) } });
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + _key);

        using HttpResponseMessage response = await http.GetAsync($"{_host.RestAddress}/users/@me");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"500\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_gateway_works_over_wss()
    {
        using ClientWebSocket socket = LoopbackClients.Socket();
        socket.Options.RemoteCertificateValidationCallback = (_, c, _, _) => Trusted(c);

        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new Uri(_host.GatewayAddress + "/?v=10&encoding=json"), limit.Token);
        byte[] buffer = new byte[4096];
        WebSocketReceiveResult hello = await socket.ReceiveAsync(buffer, limit.Token);

        Assert.StartsWith("wss://", _host.GatewayAddress);
        Assert.Contains("\"op\":10", Encoding.UTF8.GetString(buffer, 0, hello.Count));
    }
}

internal static class WebServerTestCertificates
{
    public static X509Certificate2 SelfSigned()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    }
}
