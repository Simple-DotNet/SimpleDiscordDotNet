using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Reads every frame the client sends on one fake connection, in the background, so a test can check what
/// arrived (or that nothing did) without cancelling a receive, which would abort the socket.
/// </summary>
internal sealed class GatewayFrameLog
{
    private readonly Channel<(int Op, JsonElement Payload)> _frames = Channel.CreateUnbounded<(int, JsonElement)>();
    private readonly List<int> _seen = [];
    private readonly TaskCompletionSource<WebSocketCloseStatus?> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private GatewayFrameLog(FakeConnection connection) => _ = ReadAsync(connection.Socket);

    public static GatewayFrameLog Start(FakeConnection connection) => new(connection);

    /// <summary>The close status the client sent, or null when the socket broke without a close frame.</summary>
    public Task<WebSocketCloseStatus?> Closed => _closed.Task;

    /// <summary>Opcodes received so far, heartbeats (1) left out.</summary>
    public int[] SeenOps()
    {
        lock (_seen) return _seen.Where(op => op != 1).ToArray();
    }

    private async Task ReadAsync(WebSocket socket)
    {
        byte[] buffer = new byte[16384];
        using MemoryStream message = new();
        try
        {
            while (true)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _closed.TrySetResult(result.CloseStatus);
                    return;
                }
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                // The element is cloned, so the document it came from can go back to the pool
                using JsonDocument document = JsonDocument.Parse(message.ToArray());
                JsonElement root = document.RootElement.Clone();
                message.SetLength(0);
                int op = root.GetProperty("op").GetInt32();
                lock (_seen) _seen.Add(op);
                _frames.Writer.TryWrite((op, root));
            }
        }
        catch (Exception)
        {
            _closed.TrySetResult(null);
        }
        finally
        {
            _frames.Writer.TryComplete();
        }
    }

    /// <summary>Waits for the next frame with this opcode, skipping others.</summary>
    public async Task<JsonElement> NextOpAsync(int op, int timeoutMs = 10000)
    {
        using CancellationTokenSource timeout = new(timeoutMs);
        while (true)
        {
            (int received, JsonElement payload) = await _frames.Reader.ReadAsync(timeout.Token);
            if (received == op) return payload;
        }
    }
}

/// <summary>Fixes from the 2026-12-05 review of the gateway connection: sends before login, raw opcodes, close, counters, latency.</summary>
public class GatewayReviewFixTests : IDisposable
{
    private static readonly byte[] Presence = Encoding.UTF8.GetBytes("""{"since":null,"activities":[],"status":"idle","afk":false}""");

    private readonly FakeGateway _server = new();
    private readonly GatewayClient _gateway;

    public GatewayReviewFixTests()
    {
        _gateway = new GatewayClient("token", DiscordIntents.Guilds, Json.Options, gatewayUri: _server.Uri, useProxy: false);
        // The client's own first heartbeat waits the whole interval, so no beat of its own can land inside a test and
        // satisfy a heartbeat barrier before the client answered the request
        _gateway.FirstHeartbeatFraction = static () => 1.0;
    }

    public void Dispose()
    {
        _gateway.Dispose();
        _server.Dispose();
    }

    private async Task<(FakeConnection Connection, GatewayFrameLog Log)> ConnectUntilIdentifyAsync()
    {
        await _gateway.ConnectAsync(CancellationToken.None);
        FakeConnection connection = await _server.NextConnectionAsync();
        GatewayFrameLog log = GatewayFrameLog.Start(connection);
        // The longest interval the client accepts, and its first heartbeat waits all of it (see the constructor)
        await connection.HelloAsync(GatewayClient.MaxHeartbeatIntervalMs);
        await log.NextOpAsync(2);
        return (connection, log);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    /// <summary>
    /// Asks for a heartbeat (op 1) and waits for it: the client's frames arrive in order, so everything it wrote
    /// before answering is in the log by then. Used instead of a fixed wait before checking what wasn't sent.
    /// </summary>
    private static async Task HeartbeatBarrierAsync(FakeConnection connection, GatewayFrameLog log)
    {
        await connection.SendAsync("""{"op":1,"d":null,"s":null,"t":null}""");
        await log.NextOpAsync(1);
    }

    // ----- H1: nothing is sent before Discord accepts the login or resume -----

    [Fact]
    public async Task Sends_wait_until_Discord_accepts_the_login()
    {
        (FakeConnection connection, GatewayFrameLog log) = await ConnectUntilIdentifyAsync();

        Task raw = _gateway.SendRawAsync(3, Presence);
        Task presence = _gateway.UpdatePresenceAsync("idle", null);
        Task members = _gateway.RequestGuildMembersAsync("5");
        // All three have their room and are past it: a client that doesn't wait would write them now
        await WaitForAsync(() => _gateway.GetSendWindow().Used == 3);
        await HeartbeatBarrierAsync(connection, log);
        Assert.False(raw.IsCompleted);
        Assert.Equal(new[] { 2 }, log.SeenOps());

        await connection.ReadyAsync("session-1", _server.ResumeUrl);

        await Task.WhenAll(raw, presence, members).WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForAsync(() => log.SeenOps().Length == 4);
        Assert.Equal(new[] { 2, 3, 3, 8 }, log.SeenOps().Order().ToArray());
    }

    [Fact]
    public async Task A_send_fails_when_the_session_is_not_ready_in_time()
    {
        _gateway.ReadyWaitLimit = TimeSpan.FromMilliseconds(200);
        (_, GatewayFrameLog log) = await ConnectUntilIdentifyAsync();

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _gateway.SendRawAsync(3, Presence));

        Assert.Contains("wasn't ready", ex.Message);
        Assert.Equal(new[] { 2 }, log.SeenOps());
    }

    [Fact]
    public async Task After_a_reconnect_sends_wait_for_the_resume()
    {
        (FakeConnection first, GatewayFrameLog firstLog) = await ConnectUntilIdentifyAsync();
        await first.ReadyAsync("session-1", _server.ResumeUrl, seq: 7);
        await _gateway.SendRawAsync(3, Presence).WaitAsync(TimeSpan.FromSeconds(10));
        await firstLog.NextOpAsync(3);

        await first.CloseAsync(4000);
        FakeConnection second = await _server.NextConnectionAsync();
        GatewayFrameLog secondLog = GatewayFrameLog.Start(second);
        await second.HelloAsync(GatewayClient.MaxHeartbeatIntervalMs); // see ConnectUntilIdentifyAsync
        await secondLog.NextOpAsync(6);

        int usedBefore = _gateway.GetSendWindow().Used;
        Task send = _gateway.SendRawAsync(3, Presence);
        // It has its room and is past it: a client that doesn't wait for the resume would write it now
        await WaitForAsync(() => _gateway.GetSendWindow().Used == usedBefore + 1);
        await HeartbeatBarrierAsync(second, secondLog);
        Assert.False(send.IsCompleted);
        Assert.Equal(new[] { 6 }, secondLog.SeenOps());

        await second.SendAsync("""{"op":0,"s":8,"t":"RESUMED","d":{}}""");
        await send.WaitAsync(TimeSpan.FromSeconds(10));
        await secondLog.NextOpAsync(3);
    }

    // ----- L8 and the exception types of SendRawAsync -----

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(99)]
    [InlineData(-1)]
    public async Task Opcodes_a_client_may_not_send_are_refused(int opcode)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _gateway.SendRawAsync(opcode, Presence));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(31)]
    [InlineData(43)]
    public async Task Opcodes_a_client_may_send_pass_the_check_and_a_client_not_started_throws(int opcode)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _gateway.SendRawAsync(opcode, Presence));
    }

    [Fact]
    public async Task Data_that_is_not_one_json_value_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _gateway.SendRawAsync(3, Encoding.UTF8.GetBytes("{oops")));
    }

    [Fact]
    public async Task A_send_after_dispose_throws_ObjectDisposedException()
    {
        _gateway.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => _gateway.SendRawAsync(3, Presence));
    }

    // ----- L6: a clean disconnect sends close 1000 -----

    [Fact]
    public async Task A_clean_disconnect_sends_close_1000()
    {
        (FakeConnection connection, GatewayFrameLog log) = await ConnectUntilIdentifyAsync();
        await connection.ReadyAsync("session-1", _server.ResumeUrl);

        Task disconnect = _gateway.DisconnectAsync();
        WebSocketCloseStatus? status = await log.Closed.WaitAsync(TimeSpan.FromSeconds(10));
        await connection.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        await disconnect.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(WebSocketCloseStatus.NormalClosure, status);
        Assert.False(_gateway.WillReconnect);
    }

    // ----- L7: Reconnects counts connections made, not attempts -----

    [Fact]
    public async Task A_failed_reconnect_attempt_is_not_counted()
    {
        using FakeGateway server = new(); // stopped early below; the second dispose does nothing, and one is sure if the test fails first
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        int errors = 0;
        gateway.Error += (_, _) => Interlocked.Increment(ref errors);
        await gateway.ConnectAsync(CancellationToken.None);
        FakeConnection connection = await server.NextConnectionAsync();
        GatewayFrameLog log = GatewayFrameLog.Start(connection);
        await connection.HelloAsync();
        await log.NextOpAsync(2);
        await connection.ReadyAsync("session-1", server.ResumeUrl);

        await connection.CloseAsync(4000); // error 1: the close
        server.Dispose(); // nothing listens, so the next attempt fails: error 2
        await WaitForAsync(() => Volatile.Read(ref errors) >= 2);

        Assert.Equal(0, gateway.Reconnects);
    }

    [Fact]
    public async Task A_successful_reconnect_is_counted()
    {
        (FakeConnection connection, _) = await ConnectUntilIdentifyAsync();
        await connection.ReadyAsync("session-1", _server.ResumeUrl);

        await connection.CloseAsync(4000);
        await _server.NextConnectionAsync();

        await WaitForAsync(() => _gateway.Reconnects == 1);
    }

    // ----- Minor: Identifying is raised only once the login was sent -----

    [Fact]
    public async Task A_login_whose_send_fails_is_not_counted()
    {
        int identifies = 0;
        TaskCompletionSource<Exception> failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The login's own send fails, nothing cancelled, so the code after the send is what is tested
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, shardId: 0, totalShards: 1, gatewayUri: _server.Uri, useProxy: false)
        {
            WrapSocket = ws => new GatewaySocketScript(ws) { Fail = op => op == 2 }
        };
        gateway.Identifying += () => Interlocked.Increment(ref identifies);
        gateway.Error += (_, ex) =>
        {
            if (ex is WebSocketException { Message: "A scripted send failure." }) failed.TrySetResult(ex);
        };

        await gateway.ConnectAsync(CancellationToken.None);
        FakeConnection connection = await _server.NextConnectionAsync();
        GatewayFrameLog log = GatewayFrameLog.Start(connection);
        await connection.HelloAsync();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the login ran to its send and the send failed
        await log.Closed.WaitAsync(TimeSpan.FromSeconds(10)); // the connection is replaced after the failure

        Assert.Equal(0, Volatile.Read(ref identifies));
        Assert.DoesNotContain(2, log.SeenOps());
    }

    // ----- Minor: latency -----

    [Fact]
    public async Task Latency_is_measured_from_the_oldest_unanswered_heartbeat()
    {
        (FakeConnection connection, GatewayFrameLog log) = await ConnectUntilIdentifyAsync();
        await connection.SendAsync("""{"op":1,"d":null,"s":null,"t":null}""");
        await log.NextOpAsync(1);
        // The gateway times from sending the first heartbeat to receiving the ack with a Stopwatch. This Stopwatch starts
        // after the first heartbeat was received and stops before the ack is sent, so the latency is at least as long,
        // however slow the machine; one measured from the newest heartbeat would be far shorter than the wait.
        Stopwatch waited = Stopwatch.StartNew();
        await Task.Delay(150);
        await connection.SendAsync("""{"op":1,"d":null,"s":null,"t":null}""");
        await log.NextOpAsync(1);

        waited.Stop();
        await connection.SendAsync("""{"op":11,"d":null,"s":null,"t":null}""");

        await WaitForAsync(() => _gateway.LatencyMs >= 0);
        Assert.True(waited.ElapsedMilliseconds >= 1);
        Assert.True(_gateway.LatencyMs >= (int)waited.Elapsed.TotalMilliseconds, $"Latency was {_gateway.LatencyMs}ms after a wait of {waited.Elapsed.TotalMilliseconds:F1}ms");
    }

    [Fact]
    public async Task Latency_is_unknown_again_after_a_reconnect()
    {
        (FakeConnection first, GatewayFrameLog firstLog) = await ConnectUntilIdentifyAsync();
        await first.ReadyAsync("session-1", _server.ResumeUrl, seq: 3);
        await first.SendAsync("""{"op":1,"d":null,"s":null,"t":null}""");
        await firstLog.NextOpAsync(1);
        await first.SendAsync("""{"op":11,"d":null,"s":null,"t":null}""");
        await WaitForAsync(() => _gateway.LatencyMs >= 0);

        await first.CloseAsync(4000);
        FakeConnection second = await _server.NextConnectionAsync();
        GatewayFrameLog secondLog = GatewayFrameLog.Start(second);
        await second.HelloAsync();
        await secondLog.NextOpAsync(6); // sent after the new socket was set up

        Assert.Equal(-1, _gateway.LatencyMs);
    }

    // ----- M4: slow mode is read from gateway channels -----

    [Fact]
    public void Slow_mode_is_read_from_gateway_channels()
    {
        DiscordChannel? created = null;
        GuildCreateEvent? guild = null;
        _gateway.ChannelCreate += (_, channel) => created = channel;
        _gateway.GuildCreate += (_, e) => guild = e;

        _gateway.HandleDispatch("CHANNEL_CREATE", Json.Parse("""{"id":"5","guild_id":"6","type":0,"name":"a","rate_limit_per_user":30}"""));
        _gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"6","name":"g","channels":[{"id":"7","type":0,"name":"b","rate_limit_per_user":10},{"id":"8","type":4,"name":"c"}]}"""));

        Assert.Equal(30, created!.Rate_Limit_Per_User);
        Assert.Equal(10, guild!.Channels![0].Rate_Limit_Per_User);
        Assert.Null(guild.Channels[1].Rate_Limit_Per_User);
    }
}
