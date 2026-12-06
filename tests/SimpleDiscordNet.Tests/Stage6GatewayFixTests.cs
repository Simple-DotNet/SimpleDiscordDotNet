using System.Net;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Threading.Channels;
using SimpleDiscordNet.Gateway;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Fixes from the 2026-12-06 round-5 stage-1 review of the gateway, the message queues and the test harness.</summary>
public sealed class Stage6GatewayFixTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    // ----- C5-1: SendRawAsync refuses data that is not valid UTF-8 -----

    [Fact]
    public async Task SendRawAsync_refuses_a_string_that_is_not_valid_UTF8_before_anything_is_sent()
    {
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, useProxy: false);
        // {"status":"<C3 28>"}: the JSON structure is fine, the text inside the string is not UTF-8 (C3 needs a
        // continuation byte). A text frame with it is a protocol error, which drops the connection for every server on it.
        byte[] data = [.. "{\"status\":\""u8, 0xC3, 0x28, .. "\"}"u8];

        ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() => gateway.SendRawAsync(3, data));

        Assert.Equal("data", ex.ParamName);
        Assert.Contains("UTF-8", ex.Message);
    }

    [Fact]
    public async Task SendRawAsync_still_sends_valid_multi_byte_UTF8()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        FakeConnection connection = await server.NextConnectionAsync();
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2);
        await connection.ReadyAsync("session-1", server.ResumeUrl);

        await gateway.SendRawAsync(3, """{"since":null,"activities":[],"status":"idle é é 😀","afk":false}"""u8.ToArray()).WaitAsync(Limit);

        System.Text.Json.JsonElement presence = await connection.ReceiveOpAsync(3);
        Assert.Equal("idle é é 😀", presence.GetProperty("d").GetProperty("status").GetString());
    }

    // ----- F1 item 3: the test servers listen on the loopback only -----

    private static IPAddress[] ListeningOn(int port)
        => [.. IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(e => e.Port == port).Select(e => e.Address)];

    [Fact]
    public void The_fake_gateway_listens_on_the_loopback_only()
    {
        using FakeGateway server = new();

        IPAddress[] listening = ListeningOn(server.Uri.Port);

        Assert.NotEmpty(listening);
        // Before the fix, on Windows, the prefix http://localhost:port/ made http.sys listen on 0.0.0.0 and [::]
        Assert.All(listening, address => Assert.True(IPAddress.IsLoopback(address), $"The fake gateway listens on {address}, not on the loopback only."));
    }

    [Fact]
    public void A_listener_made_through_OnFreePort_listens_on_the_loopback_only()
    {
        (HttpListener listener, string url) = Cluster.OnFreePort(u =>
        {
            HttpListener made = new();
            made.Prefixes.Add(u + "/");
            return made;
        }, made => made.Start());
        using HttpListener owned = listener;

        IPAddress[] listening = ListeningOn(new Uri(url).Port);

        Assert.NotEmpty(listening);
        Assert.All(listening, address => Assert.True(IPAddress.IsLoopback(address), $"The listener listens on {address}, not on the loopback only."));
    }

    // ----- F2 Mi-4: the fake gateway's accept loop reports why it stopped, and Dispose closes what it accepted -----

    [Fact]
    public async Task A_request_the_fake_gateway_cannot_accept_ends_the_wait_for_a_connection_with_the_cause()
    {
        using FakeGateway server = new();
        using HttpClient http = new(new SocketsHttpHandler { UseProxy = false });
        using CancellationTokenSource stop = new();
        // Not a WebSocket upgrade: the accept fails
        Task<HttpResponseMessage> plain = http.GetAsync(new UriBuilder(server.Uri) { Scheme = "http" }.Uri, stop.Token);

        // Before the fix the accept loop died unseen and this waited out its time limit with a bare cancellation
        ChannelClosedException ex = await Assert.ThrowsAsync<ChannelClosedException>(() => server.NextConnectionAsync(30000));

        Assert.NotNull(ex.InnerException);
        await stop.CancelAsync();
        try { await plain; } catch (Exception) { /* answered with an error or cancelled: the request isn't the test's subject */ }
    }

    [Fact]
    public async Task Disposing_the_fake_gateway_closes_the_connections_it_accepted()
    {
        using FakeGateway server = new(); // Dispose is idempotent: the test disposes it early below, and a failed setup still frees it
        using ClientWebSocket client = new();
        client.Options.Proxy = null;
        using CancellationTokenSource connecting = new(Limit);
        await client.ConnectAsync(server.Uri, connecting.Token);
        FakeConnection accepted = await server.NextConnectionAsync();

        server.Dispose();

        // The server side of the connection is closed, not left for the garbage collector
        Assert.True(accepted.Socket.State is WebSocketState.Aborted or WebSocketState.Closed, $"The accepted socket is {accepted.Socket.State}.");
    }
}
