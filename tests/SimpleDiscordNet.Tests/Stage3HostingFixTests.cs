using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Round-3 fixes to the web server: the accept loop, replies without a body, chunked bodies, HTTP/1.0 and stopping.</summary>
public sealed class Stage3WebServerFixTests
{
    private static Task Ok(WebServerRequest request) => request.RespondAsync(200, "ok"u8.ToArray(), "text/plain");

    // ----- H-1: connections reset before they are accepted don't hold up the accept loop -----

    // Windows only: its accept reports a connection reset while it waited as a SocketException. Linux's doesn't, so there
    // the test passes with the fix taken out too (checked by running it on Linux with IsConnectionError always false)
    [WindowsFact]
    public async Task H1_connections_reset_before_they_are_accepted_dont_hold_up_the_next_one()
    {
        ConcurrentQueue<LogMessage> logs = new();
        await using WebServer server = new("http://127.0.0.1:0/", null, (request, _) => Ok(request), new NativeLogger(LogLevel.Debug, logs.Enqueue));
        server.Start();
        IPEndPoint end = new(IPAddress.Loopback, server.Port);

        // Each is reset (linger 0) while it waits in the listen queue; Windows reports each from the accept. The old loop
        // paused about 50 ms after each, so 150 of them held up the next connection for over 7 seconds (150 also stays
        // under the 200 connections Windows queues, so none of them is refused)
        for (int i = 0; i < 150; i++)
        {
            using Socket reset = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            reset.Connect(end);
            reset.LingerState = new LingerOption(true, 0);
            reset.Close();
        }
        // Accepted in order, so its answer means every reset before it was taken. Its first byte must come within 5
        // seconds: the old loop's pauses alone took longer
        string reply = await Stage1.RawAsync(server.Port, "GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n", TimeSpan.FromSeconds(5));

        Assert.StartsWith("HTTP/1.1 200", reply, StringComparison.Ordinal);
        // A reset is one connection's error, not the listener's: no pause, so nothing is logged for it
        Assert.DoesNotContain(logs, l => l.Message.StartsWith("Accepting a connection failed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset, true)]
    [InlineData(SocketError.ConnectionAborted, true)]
    [InlineData(SocketError.TooManyOpenSockets, false)]
    [InlineData(SocketError.NoBufferSpaceAvailable, false)]
    public void H1_only_one_connections_errors_skip_the_pause(SocketError error, bool connection)
        => Assert.Equal(connection, WebServer.IsConnectionError(error));

    // ----- H-8: a reply without a body carries no Content-Length -----

    [Theory]
    [InlineData(204)]
    [InlineData(304)]
    public async Task H8_a_reply_that_may_not_have_a_body_has_no_Content_Length_and_no_body(int status)
    {
        await using WebServer server = new("http://127.0.0.1:0/", null, (request, _) => request.RespondAsync(status, "body"u8.ToArray(), "text/plain"), null);
        server.Start();

        string reply = await Stage1.RawAsync(server.Port, "GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

        Assert.StartsWith($"HTTP/1.1 {status}", reply, StringComparison.Ordinal);
        Assert.DoesNotContain("Content-Length", reply, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Content-Type", reply, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("\r\n\r\n", reply, StringComparison.Ordinal); // the head only
    }

    // ----- H-9 and the chunk-size whitespace: chunked bodies -----

    private static async Task<string?> ChunkedAsync(string chunks, bool closeAsked = true)
    {
        await using WebServer server = new("http://127.0.0.1:0/", null, async (request, _) =>
        {
            byte[]? body = await request.ReadBodyAsync(1024);
            await request.RespondAsync(200, body ?? [], "text/plain");
        }, null);
        server.Start();
        // Without "Connection: close" a connection that stayed open (null) is told apart from one the server closed
        if (!closeAsked) return await Stage1.RawUntilClosedAsync(server.Port, $"POST /x HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n{chunks}", TimeSpan.FromSeconds(30));
        return await Stage1.RawAsync(server.Port, $"POST /x HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n{chunks}");
    }

    [Fact]
    public async Task H9_a_bare_CR_in_a_chunk_extension_is_refused()
    {
        string? reply = await ChunkedAsync("5;a\rb\r\nhello\r\n0\r\n\r\n", closeAsked: false);

        Assert.NotNull(reply); // refused, and then closed by the server
        Assert.StartsWith("HTTP/1.1 400", reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Whitespace_before_a_chunk_extension_is_taken_as_RFC_9112_allows()
    {
        string? reply = await ChunkedAsync("5 \t;name=value\r\nhello\r\n0\r\n\r\n");

        Assert.NotNull(reply);
        Assert.StartsWith("HTTP/1.1 200", reply, StringComparison.Ordinal);
        Assert.EndsWith("hello", reply, StringComparison.Ordinal);
    }

    // ----- HTTP/1.0 keep-alive -----

    [Fact]
    public async Task An_HTTP_1_0_keep_alive_request_is_told_the_connection_stays_open()
    {
        await using WebServer server = new("http://127.0.0.1:0/", null, (request, _) => Ok(request), null);
        server.Start();

        // The second request (HTTP/1.0 without keep-alive) is answered on the same connection, which then closes
        string reply = await Stage1.RawAsync(server.Port, "GET /a HTTP/1.0\r\nHost: x\r\nConnection: keep-alive\r\n\r\nGET /b HTTP/1.0\r\nHost: x\r\n\r\n");
        string[] answers = reply.Split("\r\n\r\nok", StringSplitOptions.None);

        Assert.Equal(3, answers.Length); // two replies
        Assert.Contains("Connection: keep-alive", answers[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Connection: keep-alive", answers[1], StringComparison.OrdinalIgnoreCase);
    }

    // ----- NOTES "Web server": stopping waits for requests being handled -----

    [Fact]
    public async Task Stopping_waits_for_requests_still_being_handled()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int finished = 0;
        await using WebServer server = new("http://127.0.0.1:0/", null, async (request, stopping) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, stopping); }
            catch (OperationCanceledException) { }
            await Task.Delay(300); // clean-up still running after the stop began
            Interlocked.Exchange(ref finished, 1);
        }, null);
        server.Start();
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
        await tcp.GetStream().WriteAsync("GET / HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await server.DisposeAsync(); // the stop under test; the await using above stops it again only if an assertion before this fails

        Assert.Equal(1, Volatile.Read(ref finished));
    }
}

/// <summary>Round-3 fixes to the host: counting refusals, start and stop, gateway requests, removal and routing.</summary>
public sealed class Stage3HostingFixTests
{
    // ----- H-2: Discord's refusals of the calls the host makes to answer a client itself count too -----

    [Fact]
    public async Task H2_refusals_of_calls_the_host_makes_to_answer_a_client_count_toward_the_limit()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { ClientInvalidRequestLimit = 3 });
        // The bot is no longer in the client's server: Discord refuses GET /guilds/10, which /users/@me/guilds is answered from
        rig.Backend.Replies["GET /guilds/10"] = (403, """{"message":"Missing Access","code":50001}""");
        using HttpClient http = rig.Http();
        int limited = 0;
        for (int i = 0; i < 6; i++)
        {
            using HttpResponseMessage reply = await http.GetAsync(rig.Host.RestAddress + "/users/@me/guilds");
            if (reply.StatusCode == HttpStatusCode.TooManyRequests) limited++;
        }

        Assert.Equal(3, rig.Backend.Calls.Count(c => c.Method == "GET" && c.Route == "/guilds/10")); // held back after the third refusal
        Assert.Equal(3, limited);
    }

    [Fact]
    public async Task H2_refusals_of_a_command_call_count_toward_the_limit()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { ClientInvalidRequestLimit = 2 });
        rig.Backend.Replies["GET /applications/900/guilds/10/commands"] = (403, """{"message":"Missing Access","code":50001}""");
        using HttpClient http = rig.Http();
        for (int i = 0; i < 2; i++)
        {
            using HttpResponseMessage refused = await http.GetAsync(rig.Host.RestAddress + "/applications/900/guilds/10/commands");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, refused.StatusCode);
        }
        using HttpResponseMessage held = await http.GetAsync(rig.Host.RestAddress + "/applications/900/guilds/10/commands");

        Assert.Equal(HttpStatusCode.TooManyRequests, held.StatusCode);
        Assert.Equal(2, rig.Backend.Calls.Count(c => c.Route == "/applications/900/guilds/10/commands"));
    }

    // ----- M1: a host stopped before or while it starts leaves nothing listening -----

    /// <summary>The fake backend, with the application ID answered only when the test says.</summary>
    private sealed class GatedBackend(FakeHostBackend inner, Task<string> applicationId) : IHostBackend
    {
        public Task<RawRestResponse> RestAsync(ulong guildId, HttpMethod method, string route, ReadOnlyMemory<byte> body, string? contentType, string? reason, CancellationToken ct)
            => inner.RestAsync(guildId, method, route, body, contentType, reason, ct);
        public Task GatewayAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct) => inner.GatewayAsync(guildId, opcode, data, ct);
        public Task<string> ApplicationIdAsync(CancellationToken ct) => applicationId.WaitAsync(ct);
        public GuildCommandRegistry Commands => inner.Commands;
        public bool OwnerHandlesComponent(ulong guildId, string customId) => inner.OwnerHandlesComponent(guildId, customId);
    }

    private static object? ServerOf(ServerHosting host) => typeof(ServerHosting).GetField("_server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host);

    [Fact]
    public async Task M1_a_host_disposed_before_it_starts_does_not_start()
    {
        ServerHosting host = new(new ServerHostingOptions { ListenAddress = "http://127.0.0.1:0/" }, new FakeHostBackend(), new NativeLogger(LogLevel.Warning));
        await host.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.StartAsync(CancellationToken.None));
        Assert.Null(ServerOf(host));
    }

    [Fact]
    public async Task M1_a_host_disposed_while_it_starts_does_not_start_listening()
    {
        TaskCompletionSource<string> applicationId = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ServerHosting host = new(new ServerHostingOptions { ListenAddress = "http://127.0.0.1:0/" }, new GatedBackend(new FakeHostBackend(), applicationId.Task),
            new NativeLogger(LogLevel.Warning));
        Task starting = host.StartAsync(CancellationToken.None); // waits for the application ID

        await host.DisposeAsync(); // finds nothing listening yet
        applicationId.SetResult("900");

        await Assert.ThrowsAsync<ObjectDisposedException>(() => starting);
        Assert.Null(ServerOf(host));
    }

    // ----- M4: a gateway request whose server ID is a JSON number is passed on -----

    [Theory]
    [InlineData(4, """{"op":4,"d":{"guild_id":10,"channel_id":100,"self_mute":false,"self_deaf":false}}""")]
    [InlineData(8, """{"op":8,"d":{"guild_id":10,"query":"","limit":0}}""")]
    [InlineData(31, """{"op":31,"d":{"guild_ids":[10]}}""")]
    public async Task M4_a_gateway_request_naming_the_server_with_a_number_is_passed_on(int op, string request)
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);

        await HostRig.SendAsync(socket, request);

        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Any(s => s.Op == op));
        (ulong guild, _, string data) = rig.Backend.GatewaySends.First(s => s.Op == op);
        Assert.Equal(HostRig.Guild, guild);
        Assert.Contains("\"10\"", data, StringComparison.Ordinal); // written for Discord as the string it documents
        if (op == 4) Assert.True(ClientVoice(rig.Host).ContainsKey(HostRig.Guild)); // a number channel ID is a join
    }

    [Fact]
    public async Task M4_a_number_naming_another_server_is_still_refused()
    {
        await using HostRig rig = await HostRig.StartAsync();
        // A request sent before the login ends is queued and passed on after it (HostGatewaySession), so the check below
        // would run before the request was dealt with: it is sent once the session is attached
        TaskCompletionSource attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Host.ClientConnected += (_, _) => attached.TrySetResult();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);
        await attached.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":20,"query":"","limit":0}}""");
        // Handled in order: the heartbeat's ACK comes after the request was dealt with
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
        await HostRig.ReceiveOpAsync(socket, 11);

        Assert.DoesNotContain(rig.Backend.GatewaySends, s => s.Op == 8);
    }

    private static ConcurrentDictionary<ulong, byte> ClientVoice(ServerHosting host)
        => (ConcurrentDictionary<ulong, byte>)typeof(ServerHosting).GetField("_clientVoice", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;

    // ----- H-3: a removed client's gateway requests don't go out or hold the bot's voice connection -----

    [Fact]
    public async Task H3_a_removed_clients_voice_join_is_not_sent_and_holds_nothing()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        HostSession session = rig.Host.FindClient(rig.Key)!.Sessions.Values.Single();

        Assert.True(rig.Host.RemoveClient(rig.Key));
        // As a request read just before the removal would arrive: after it
        using JsonDocument join = JsonDocument.Parse("""{"guild_id":"10","channel_id":"100","self_mute":false,"self_deaf":false}""");
        await rig.Host.ForwardGatewayRequestAsync(session, 4, join.RootElement, CancellationToken.None);

        Assert.DoesNotContain(rig.Backend.GatewaySends, s => s.Op == 4);
        Assert.False(ClientVoice(rig.Host).ContainsKey(HostRig.Guild));
    }

    // ----- H-4: a client that stops heartbeating is closed with 4009 -----

    [Fact]
    public async Task H4_a_client_that_stops_heartbeating_is_closed_with_4009()
    {
        GatewayTestClock clock = new();
        await using HostRig rig = await HostRig.StartAsync(o => o with { HeartbeatInterval = TimeSpan.FromSeconds(1) }, gatewayTime: clock);
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0); // READY: the connection is reading, and its silence timer has been running since it began

        // No heartbeat is sent: after 1.5 intervals and 5 seconds' grace (6.5 s on the clock the test moves) the host closes with a close frame
        clock.Advance(TimeSpan.FromSeconds(7));
        WebSocketCloseStatus? close = null;
        while (close is null) close = (await HostRig.NextAsync(socket)).Close;

        Assert.Equal((WebSocketCloseStatus)4009, close);
    }

    [Fact]
    public async Task H4_a_client_that_keeps_heartbeating_stays_connected_past_the_silence_limit()
    {
        GatewayTestClock clock = new();
        await using HostRig rig = await HostRig.StartAsync(o => o with { HeartbeatInterval = TimeSpan.FromSeconds(1) }, gatewayTime: clock);
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);

        // 9 heartbeats a second apart on the clock the test moves: past the 6.5 seconds a silent client gets, so each one
        // must have moved the limit. The host moves it before it answers, so the answer is in hand when the clock moves on
        for (int i = 0; i < 9; i++)
        {
            await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
            await HostRig.ReceiveOpAsync(socket, 11); // fails on a close
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");

        Assert.Equal(11, (await HostRig.ReceiveOpAsync(socket, 11)).GetProperty("op").GetInt32());
    }

    // ----- L8: the heartbeat is answered while a login is being built -----

    [Fact]
    public async Task L8_a_heartbeat_is_answered_while_the_login_waits_for_Discord()
    {
        await using HostRig rig = await HostRig.StartAsync();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = async call =>
        {
            if (call != "GET /guilds/10?with_counts=true") return;
            held.TrySetResult();
            await release.Task;
        };
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(15)); // the login is building its READY

        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
        JsonElement ack = await HostRig.ReceiveOpAsync(socket, 11);
        release.SetResult();
        JsonElement ready = await HostRig.ReceiveOpAsync(socket, 0);

        Assert.Equal(11, ack.GetProperty("op").GetInt32());
        Assert.Equal("READY", ready.GetProperty("t").GetString());
    }

    // ----- Removing a client drops what the host kept for it in its server -----

    [Fact]
    public async Task A_client_added_after_a_removal_cant_use_the_removed_clients_interaction_tokens()
    {
        await using HostRig rig = await HostRig.StartAsync();
        ulong interaction = Stage1.IdAt(Stage1.NowMs);
        ulong oldMessage = Stage1.IdAt(Stage1.NowMs - 3_600_000); // before the host started: the client's button decides
        rig.Host.OnDispatch("INTERACTION_CREATE", Json.Parse($$$"""
            {"id":"{{{interaction}}}","type":3,"guild_id":"10","channel_id":"100","token":"removed-token","application_id":"900",
             "data":{"custom_id":"client-button","component_type":2},"message":{"id":"{{{oldMessage}}}","channel_id":"100"}}
            """));
        string callback = $"{rig.Host.RestAddress}/interactions/{interaction}/removed-token/callback";
        using (HttpClient first = rig.Http())
        using (HttpResponseMessage answered = await first.PostAsync(callback, Stage1.JsonBody("""{"type":6}""")))
            Assert.Equal(HttpStatusCode.OK, answered.StatusCode); // the token was the client's

        Assert.True(rig.Host.RemoveClient(rig.Key));
        string next = ServerHosting.NewClientKey();
        rig.Host.AddClient(next, HostRig.Guild, "Next");
        using HttpClient http = Stage1.Http(next);
        using HttpResponseMessage reused = await http.PostAsync(callback, Stage1.JsonBody("""{"type":6}"""));

        Assert.Equal(HttpStatusCode.Forbidden, reused.StatusCode);
        Assert.Single(rig.Backend.Calls, c => c.Route.Contains("removed-token", StringComparison.Ordinal));
    }

    // ----- NOTES "Host behaviour": the bot's voice session in a GUILD_CREATE -----

    [Fact]
    public async Task A_GUILD_CREATE_reaches_a_client_without_the_bots_voice_session_unless_it_holds_voice()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);

        // The bot is user 500 (its READY told the host)
        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse("""
            {"id":"10","name":"Mine","voice_states":[{"user_id":"500","channel_id":"100","session_id":"bot-voice-session"},
                                                     {"user_id":"7","channel_id":"100","session_id":"member-session"}]}
            """));
        JsonElement created = await HostRig.ReceiveOpAsync(socket, 0);

        Assert.Equal("GUILD_CREATE", created.GetProperty("t").GetString());
        string text = created.GetRawText();
        Assert.DoesNotContain("bot-voice-session", text, StringComparison.Ordinal);
        Assert.Contains("member-session", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_GUILD_CREATE_reaches_a_client_that_holds_voice_with_the_bots_voice_session()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);
        // The client joins voice (op 4 with a channel): the host then holds the bot's voice for it
        await HostRig.SendAsync(socket, """{"op":4,"d":{"guild_id":"10","channel_id":"100","self_mute":false,"self_deaf":false}}""");
        await HostRig.WaitUntil(() => ClientVoice(rig.Host).ContainsKey(HostRig.Guild));

        rig.Host.OnDispatch("GUILD_CREATE", Json.Parse("""
            {"id":"10","name":"Mine","voice_states":[{"user_id":"500","channel_id":"100","session_id":"bot-voice-session"},
                                                     {"user_id":"7","channel_id":"100","session_id":"member-session"}]}
            """));
        JsonElement created = await HostRig.ReceiveOpAsync(socket, 0);

        Assert.Equal("GUILD_CREATE", created.GetProperty("t").GetString());
        string text = created.GetRawText();
        Assert.Contains("bot-voice-session", text, StringComparison.Ordinal);
        Assert.Contains("member-session", text, StringComparison.Ordinal);
    }

    // ----- NOTES "Host behaviour": a client may not edit the bot's messages -----

    [Fact]
    public async Task PatchOfTheBotsMessage_is_refused_but_the_clients_own_message_can_be_edited()
    {
        await using HostRig rig = await HostRig.StartAsync();
        ulong botMessage = Stage1.IdAt(Stage1.NowMs + 100_000); // after the host started and not the client's: the bot's
        ulong clientMessage = Stage1.IdAt(Stage1.NowMs + 110_000);
        rig.Backend.Replies["POST /channels/100/messages"] = (200, $$"""{"id":"{{clientMessage}}","channel_id":"100","content":"x"}""");
        using HttpClient http = rig.Http();
        using (HttpResponseMessage made = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody("""{"content":"x"}""")))
            Assert.Equal(HttpStatusCode.OK, made.StatusCode);

        using HttpResponseMessage bots = await http.PatchAsync($"{rig.Host.RestAddress}/channels/100/messages/{botMessage}", Stage1.JsonBody("""{"content":"changed"}"""));
        using HttpResponseMessage own = await http.PatchAsync($"{rig.Host.RestAddress}/channels/100/messages/{clientMessage}", Stage1.JsonBody("""{"content":"changed"}"""));

        Assert.Equal(HttpStatusCode.Forbidden, bots.StatusCode);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "PATCH" && c.Route.EndsWith(botMessage.ToString(), StringComparison.Ordinal));
    }

    // ----- L10: only the routes that make a message record it as the client's -----

    [Fact]
    public async Task L10_ending_a_poll_does_not_make_the_message_the_clients()
    {
        await using HostRig rig = await HostRig.StartAsync();
        ulong botMessage = Stage1.IdAt(Stage1.NowMs + 100_000);
        rig.Backend.Replies[$"POST /channels/100/polls/{botMessage}/expire"] = (200, $$"""{"id":"{{botMessage}}","channel_id":"100","content":""}""");
        using HttpClient http = rig.Http();
        using (HttpResponseMessage ended = await http.PostAsync($"{rig.Host.RestAddress}/channels/100/polls/{botMessage}/expire", null))
            Assert.Equal(HttpStatusCode.OK, ended.StatusCode);

        ulong click = Stage1.IdAt(Stage1.NowMs + 120_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Json.Parse($$$"""
            {"id":"{{{click}}}","type":3,"guild_id":"10","channel_id":"100","token":"t{{{click}}}","application_id":"900",
             "data":{"custom_id":"raw-button","component_type":2},"message":{"id":"{{{botMessage}}}","channel_id":"100"}}
            """));

        Assert.False(rig.Host.IsClientInteraction(HostRig.Guild, click.ToString(), 3, 0, "raw-button"));
    }

    // ----- "://" in a query: the client's mistake, answered 400 -----

    [Fact]
    public async Task A_route_the_REST_client_refuses_is_answered_400_not_500()
    {
        await using HostRig rig = await HostRig.StartAsync();
        // As RestClient.SendRawAsync refuses a route with "://" in it
        rig.Backend.Throws["GET /channels/100/messages?around=http://x"] = new ArgumentException("The route can't hold \"://\".", "route");
        using HttpClient http = rig.Http();

        using HttpResponseMessage reply = await http.GetAsync(rig.Host.RestAddress + "/channels/100/messages?around=http://x");

        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
    }

    // ----- PublicAddress with a path: a proxy that passes calls on as they came -----

    [Fact]
    public async Task A_PublicAddress_with_a_path_is_served_under_that_path()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { PublicAddress = o.ListenAddress.TrimEnd('/') + "/proxy" });
        Assert.EndsWith("/proxy/api/v10", rig.Host.RestAddress, StringComparison.Ordinal);
        using HttpClient http = rig.Http();

        using HttpResponseMessage me = await http.GetAsync(rig.Host.RestAddress + "/users/@me");
        using ClientWebSocket socket = await rig.ConnectAsync(); // HELLO through /proxy/gateway

        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    // ----- Webhook routes with a token: the lookup needs no permission, and a failed one isn't kept -----

    [Fact]
    public async Task A_webhook_with_its_token_is_looked_up_with_the_token_and_a_wrong_token_isnt_kept()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.Replies["GET /webhooks/300/wrong-token"] = (401, """{"message":"Invalid Webhook Token","code":50027}""");
        rig.Backend.Replies["GET /webhooks/300/right-token"] = (200, """{"id":"300","type":1,"guild_id":"10","channel_id":"100"}""");
        using HttpClient http = rig.Http();

        using HttpResponseMessage wrong = await http.PostAsync(rig.Host.RestAddress + "/webhooks/300/wrong-token", Stage1.JsonBody("""{"content":"x"}"""));
        using HttpResponseMessage right = await http.PostAsync(rig.Host.RestAddress + "/webhooks/300/right-token", Stage1.JsonBody("""{"content":"x"}"""));

        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route == "/webhooks/300"); // never the lookup that needs Manage Webhooks
        Assert.Contains(rig.Backend.Calls, c => c is { Method: "POST", Route: "/webhooks/300/right-token" });
    }
}

/// <summary>Round-3 fixes that need no running host: options, names, numbers and command replies.</summary>
public sealed class Stage3HostingUnitTests
{
    private static System.Security.Cryptography.X509Certificates.X509Certificate2 Certificate()
        => WebServerTestCertificates.SelfSigned();

    [Fact]
    public void H6_a_loaded_certificate_with_a_key_file_or_password_is_refused()
    {
        using System.Security.Cryptography.X509Certificates.X509Certificate2 certificate = Certificate();
        ServerHostingOptions withKey = new() { ListenAddress = "https://127.0.0.1:9443/", Certificate = certificate, CertificateKeyPath = "key.pem" };
        ServerHostingOptions withPassword = new() { ListenAddress = "https://127.0.0.1:9443/", Certificate = certificate, CertificatePassword = "secret" };

        Assert.Equal("CertificateKeyPath", Assert.Throws<ArgumentException>(withKey.Validate).ParamName);
        Assert.Equal("CertificatePassword", Assert.Throws<ArgumentException>(withPassword.Validate).ParamName);
    }

    // Linux only: on Windows, SslStreamCertificateContext.Create with chain certificates imports them into the user's
    // certificate store (CurrentUser\CA), and tests must not write to a certificate store
    [LinuxFact]
    public void H7_a_PEM_certificates_chain_is_disposed_with_it()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using System.Security.Cryptography.ECDsa caKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        System.Security.Cryptography.X509Certificates.CertificateRequest caRequest = new("CN=Test CA", caKey, System.Security.Cryptography.HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        using System.Security.Cryptography.X509Certificates.X509Certificate2 ca = caRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        using System.Security.Cryptography.ECDsa leafKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        System.Security.Cryptography.X509Certificates.CertificateRequest leafRequest = new("CN=localhost", leafKey, System.Security.Cryptography.HashAlgorithmName.SHA256);
        using System.Security.Cryptography.X509Certificates.X509Certificate2 leaf = leafRequest.Create(ca, now.AddMinutes(-1), now.AddHours(12), [1, 2, 3, 4, 5, 6, 7, 8]);
        using CertificateFolder folder = new();
        string chainPath = folder.File("fullchain.pem"), keyPath = folder.File("privkey.pem");
        File.WriteAllText(chainPath, leaf.ExportCertificatePem() + "\n" + ca.ExportCertificatePem() + "\n");
        File.WriteAllText(keyPath, leafKey.ExportPkcs8PrivateKeyPem());

        ServerCertificate certificate = ServerCertificate.FromFiles(chainPath, keyPath, null, null);
        System.Security.Cryptography.X509Certificates.X509Certificate2 chained;
        try
        {
            chained = Assert.Single(certificate.Chain!);
            Assert.Equal(ca.Thumbprint, chained.Thumbprint);
        }
        finally
        {
            certificate.Dispose(); // also when an assertion above fails
        }

        Assert.Equal(IntPtr.Zero, chained.Handle); // disposed with the certificate it came with
    }

    [Fact]
    public void A_heartbeat_interval_over_an_hour_is_refused()
    {
        ServerHostingOptions hour = new() { ListenAddress = "http://127.0.0.1:9080/", HeartbeatInterval = TimeSpan.FromHours(1) };
        ServerHostingOptions longer = new() { ListenAddress = "http://127.0.0.1:9080/", HeartbeatInterval = TimeSpan.FromDays(9) };

        hour.Validate();
        Assert.Throws<ArgumentOutOfRangeException>(longer.Validate);
    }

    [Theory]
    [InlineData("https://bots.example.com:9443/?a=b")]
    [InlineData("https://bots.example.com:9443/#part")]
    [InlineData("https://user@bots.example.com:9443/")]
    public void A_PublicAddress_with_a_query_fragment_or_user_is_refused(string address)
    {
        ServerHostingOptions options = new() { ListenAddress = "http://127.0.0.1:9080/", PublicAddress = address };

        Assert.Equal("PublicAddress", Assert.Throws<ArgumentException>(options.Validate).ParamName);
    }

    [Theory]
    [InlineData("c4_", null)]
    [InlineData("party", "c4_party")]
    [InlineData("c4_party", "c4_party")]
    public void L7_an_emoji_name_of_the_prefix_alone_is_refused(string given, string? expected)
        => Assert.Equal(expected, HostEmojis.Prefixed("c4", given));

    [Fact]
    public void A_number_older_than_the_replay_window_is_told_apart_from_a_used_one()
    {
        ReplayWindow window = new();

        Assert.Equal(ReplayWindow.Use.Accepted, window.Take(5));
        Assert.Equal(ReplayWindow.Use.Accepted, window.Take(5 + ReplayWindow.Size));
        Assert.Equal(ReplayWindow.Use.TooOld, window.Take(5));
        Assert.Equal(ReplayWindow.Use.Used, window.Take(5 + ReplayWindow.Size));
        Assert.Equal(ReplayWindow.Use.Used, window.Take(0));
        Assert.False(window.TryUse(5));
    }

    [Fact]
    public async Task The_client_never_runs_a_new_sequence_number_out_of_the_hosts_window_from_a_waiting_call()
    {
        HostEncryptionClient.RestSession session = new("s", new byte[32], new byte[32], long.MaxValue);
        ulong oldest = await session.TakeAsync(CancellationToken.None);
        for (int i = 1; i < HostEncryptionClient.MaxSequenceSpread; i++)
        {
            ulong taken = await session.TakeAsync(CancellationToken.None);
            session.Done(taken); // answered: only the oldest is still waiting
        }

        ValueTask<ulong> next = session.TakeAsync(CancellationToken.None);
        Assert.False(next.IsCompleted); // waits for the oldest call's answer

        session.Done(oldest);
        Assert.Equal((ulong)HostEncryptionClient.MaxSequenceSpread + 1, await next.AsTask().WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(HostEncryptionClient.MaxSequenceSpread < ReplayWindow.Size);
    }

    [Fact]
    public async Task A_POST_over_a_command_of_the_same_name_is_answered_200_as_Discord_does()
    {
        FakeHostBackend backend = new();
        byte[] play = Encoding.UTF8.GetBytes("""{"name":"play","description":"Plays"}""");

        RawRestResponse created = await backend.Commands.ClientCallAsync(HostRig.Guild, "POST", "", play, CancellationToken.None);
        RawRestResponse replaced = await backend.Commands.ClientCallAsync(HostRig.Guild, "POST", "", play, CancellationToken.None);
        RawRestResponse other = await backend.Commands.ClientCallAsync(HostRig.Guild, "POST", "", Encoding.UTF8.GetBytes("""{"name":"play","type":3}"""), CancellationToken.None);

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(200, replaced.StatusCode);
        Assert.Equal(201, other.StatusCode); // the same name as a message command is another command
    }

    [Fact]
    public async Task The_replies_to_a_command_call_are_told_to_the_caller()
    {
        FakeHostBackend backend = new();
        List<int> replies = [];

        await backend.Commands.ClientCallAsync(HostRig.Guild, "POST", "", Encoding.UTF8.GetBytes("""{"name":"play","description":"Plays"}"""), CancellationToken.None, replies.Add);

        Assert.Equal([200, 200], replies); // the server's list read, then sent
    }
}
