using System.Net;
using System.Net.Sockets;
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

    // ClientWebSocket reads the system proxy once per process, so only the opt-out can be observed here.
    [Fact]
    public async Task Gateway_skips_the_system_proxy_when_turned_off()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using TcpListener proxy = Listen();
        using TcpListener origin = Listen();
        IWebProxy previous = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{Port(proxy)}");
        try
        {
            using GatewayClient gateway = new("x", DiscordIntents.Guilds, Json.Options,
                gatewayUri: new Uri($"ws://127.0.0.1:{Port(origin)}/?v=10&encoding=json"), useProxy: false);
            Task<string> request = FirstRequestLineAsync(origin, timeout.Token);

            _ = gateway.ConnectAsync(timeout.Token).ContinueWith(_ => { }, TaskScheduler.Default);

            Assert.StartsWith("GET /?v=10", await request);
            Assert.False(proxy.Pending());
        }
        finally
        {
            HttpClient.DefaultProxy = previous;
        }
    }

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
