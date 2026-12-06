using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Primitives;
using Xunit;

namespace SimpleDiscordNet.Tests;

// HttpClient.DefaultProxy is process-wide, so nothing else may run while these tests change it.
[CollectionDefinition("System proxy", DisableParallelization = true)]
public sealed class SystemProxyCollection;

[Collection("System proxy")]
public sealed class ProxyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rest_follows_the_proxy_setting(bool useProxy)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using TcpListener proxy = Listen();
        using TcpListener origin = Listen();
        IWebProxy previous = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{Port(proxy)}");
        try
        {
            await using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x")
                .WithApiBaseUrl($"http://127.0.0.1:{Port(origin)}/api/v10")
                .WithProxy(useProxy)
                .Build();
            Task<string> request = FirstRequestLineAsync(useProxy ? proxy : origin, timeout.Token);

            _ = bot.GetUserAsync(1, timeout.Token, useCache: false).AsTask().ContinueWith(_ => { }, TaskScheduler.Default);

            string line = await request;
            Assert.EndsWith("/api/v10/users/1 HTTP/1.1", line);
            Assert.False((useProxy ? origin : proxy).Pending());
        }
        finally
        {
            HttpClient.DefaultProxy = previous;
        }
    }

    // Where the request goes can't prove the opt-out: after an earlier ClientWebSocket with default options ran in the
    // same process, a socket without the opt-out was seen to reach the origin too (.NET reuses a handler across such
    // sockets). So the options of the socket the gateway built are checked themselves.
    [Fact]
    public async Task Gateway_skips_the_system_proxy_when_turned_off()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using TcpListener proxy = Listen();
        using FakeGateway origin = new();
        IWebProxy previous = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{Port(proxy)}");
        try
        {
            using GatewayClient gateway = new("x", DiscordIntents.Guilds, Json.Options, gatewayUri: origin.Uri, useProxy: false);

            await gateway.ConnectAsync(timeout.Token);
            await origin.NextConnectionAsync();

            ClientWebSocket socket = Assert.IsType<ClientWebSocket>(SocketOf(gateway));
            Assert.Null(socket.Options.Proxy);
            Assert.False(proxy.Pending());
        }
        finally
        {
            HttpClient.DefaultProxy = previous;
        }
    }

    // The counterpart, so the check above tells the two settings apart: a socket left to the system proxy has one set
    [Fact]
    public async Task Gateway_leaves_the_system_proxy_on_by_default()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using FakeGateway origin = new();
        // A proxy that is set but passes loopback by: a machine's own proxy settings (HTTP_PROXY and the like) would
        // otherwise carry this test's loopback connection to the proxy
        IWebProxy previous = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9", BypassOnLocal: true);
        try
        {
            using GatewayClient gateway = new("x", DiscordIntents.Guilds, Json.Options, gatewayUri: origin.Uri);

            await gateway.ConnectAsync(timeout.Token);
            await origin.NextConnectionAsync();

            ClientWebSocket socket = Assert.IsType<ClientWebSocket>(SocketOf(gateway));
            Assert.NotNull(socket.Options.Proxy);
        }
        finally
        {
            HttpClient.DefaultProxy = previous;
        }
    }

    // The gateway's current socket. Private, so read by name; a rename makes these tests fail, never pass.
    private static object? SocketOf(GatewayClient gateway)
        => typeof(GatewayClient).GetField("_ws", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(gateway);

    private static TcpListener Listen()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static async Task<string> FirstRequestLineAsync(TcpListener listener, CancellationToken ct)
    {
        using TcpClient connection = await listener.AcceptTcpClientAsync(ct);
        await using NetworkStream stream = connection.GetStream();
        using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);
        string? line = await reader.ReadLineAsync(ct);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { }
        await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
        return line ?? string.Empty;
    }
}
