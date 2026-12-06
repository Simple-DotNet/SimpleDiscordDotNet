using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Round-2 fixes to the host, the web server and the client side of the host's encryption.</summary>
public sealed class Stage2HostingFixTests
{
    private static JsonElement Click(ulong interaction, ulong message, string customId)
        => Json.Parse($$$"""
            {"id":"{{{interaction}}}","type":3,"guild_id":"10","channel_id":"100","token":"t{{{interaction}}}","application_id":"900",
             "data":{"custom_id":"{{{customId}}}","component_type":2},
             "message":{"id":"{{{message}}}","channel_id":"100"}}
            """);

    // ----- One client per server (owner decision, closes S1-F2) -----

    [Fact]
    public async Task A_second_client_for_a_server_is_refused_and_one_added_after_the_first_is_removed_logs_in()
    {
        await using HostRig rig = await HostRig.StartAsync();
        string second = ServerHosting.NewClientKey();

        ArgumentException refused = Assert.Throws<ArgumentException>(() => rig.Host.AddClient(second, HostRig.Guild, "Second", emojis: new HostedClientEmojis("c9")));
        Assert.Equal("guildId", refused.ParamName);
        // The refused client took nothing: its key and emoji prefix are still free
        rig.Host.AddClient(ServerHosting.NewClientKey(), 11, "Elsewhere", emojis: new HostedClientEmojis("c9"));
        Assert.Single(rig.Host.Clients, c => c.GuildId == HostRig.Guild);

        Assert.True(rig.Host.RemoveClient(rig.Key));
        rig.Host.AddClient(second, HostRig.Guild, "Second");
        using ClientWebSocket socket = await rig.ConnectAsync();
        await HostRig.SendAsync(socket, $$$"""{"op":2,"d":{"token":"{{{second}}}","intents":1,"properties":{} }}""");
        JsonElement ready = await HostRig.ReceiveOpAsync(socket, 0);
        Assert.Equal("READY", ready.GetProperty("t").GetString());
        Assert.Equal("Second", Assert.Single(rig.Host.Clients, c => c.GuildId == HostRig.Guild).Name);
    }

    // ----- A-1: a login slower than the identify limit isn't cut -----

    [Fact]
    public async Task A1_a_login_whose_READY_takes_longer_than_the_identify_limit_still_gets_READY()
    {
        // The login's limit runs by a clock the test moves: the login is held, the clock passes the limit (the timer fires
        // inside Advance, before it returns), and only then is the login let go
        GatewayTestClock clock = new();
        await using HostRig rig = await HostRig.StartAsync(o => o with { IdentifyTimeout = TimeSpan.FromSeconds(1) }, gatewayTime: clock);
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = async call =>
        {
            if (call != "GET /guilds/10?with_counts=true") return;
            held.TrySetResult();
            await release.Task;
        };
        using ClientWebSocket socket = await rig.ConnectAsync();
        try
        {
            await rig.IdentifyAsync(socket);
            await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
            clock.Advance(TimeSpan.FromSeconds(5));
            release.SetResult();

            (JsonElement? payload, WebSocketCloseStatus? close) = await HostRig.NextAsync(socket);
            Assert.Null(close);
            Assert.Equal("READY", payload!.Value.GetProperty("t").GetString());
        }
        finally
        {
            release.TrySetResult(); // on a failure before the release above, the parked backend call is let go before the host stops
        }
    }

    [Fact]
    public async Task A1_a_connection_that_never_logs_in_is_still_closed_with_4003()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { IdentifyTimeout = TimeSpan.FromMilliseconds(500) });
        using ClientWebSocket socket = await rig.ConnectAsync();

        Assert.Equal((WebSocketCloseStatus)4003, await HostRig.ReceiveCloseAsync(socket));
    }

    // ----- A-2: a request head that arrives a byte at a time is checked for bare LF once, not once per read -----

    /// <summary>Hands out one byte per read, then the end of the stream; what is written is dropped.</summary>
    private sealed class TrickleStream(byte[] data) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_at == data.Length || buffer.IsEmpty) return 0;
            buffer[0] = data[_at++];
            return 1;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A2_a_64_KiB_head_read_a_byte_at_a_time_is_read_in_linear_time()
    {
        // The work is counted, not timed: the connection adds up the bytes it hands to its two scans (the end of the head
        // and a bare LF) on every read. Read a byte at a time, a scan that starts over on each read (as the old bare-LF
        // check did) hands over about half of head length squared bytes: 2 billion for a 64 KiB head. Each byte is handed
        // over a few times at most (the end-of-head scan looks 3 bytes back, so 4 bytes per read, and the bare-LF scan 1)
        (long small, int smallLength) = await ReadHeadAsync(16 * 1024);
        (long large, int largeLength) = await ReadHeadAsync(64 * 1024);

        Assert.InRange(small, 1, 6L * smallLength);
        Assert.InRange(large, 1, 6L * largeLength);
        // And four times the head takes about four times the work (not sixteen)
        Assert.True(large < 5 * small, $"A {smallLength} byte head took {small} bytes of scanning, a {largeLength} byte head {large}.");
    }

    /// <summary>Reads one head of about <paramref name="size"/> bytes a byte at a time, checks it was accepted, and returns the bytes its scans were handed and the head's length.</summary>
    private static async Task<(long Scanned, int Length)> ReadHeadAsync(int size)
    {
        StringBuilder text = new("GET / HTTP/1.1\r\nHost: x\r\n");
        while (text.Length < size - 1024) text.Append("X:a\r\n"); // an LF every 5 bytes: the old check walked every one of them on every read
        text.Append("\r\n");
        byte[] head = Encoding.ASCII.GetBytes(text.ToString());
        WebServerLimits limits = new() { MaxHeaderBytes = 64 * 1024, MaxHeaderCount = 20_000 };
        int answered = 0;
        // Not started: only its limits are used by the connection below, which reads from the trickle instead of a socket
        await using WebServer server = new("http://127.0.0.1:0/", null, (request, _) => request.RespondAsync(200, ReadOnlyMemory<byte>.Empty, null), null, limits);
        using Socket unused = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using WebConnection connection = new(server, unused, new TrickleStream(head), null);

        await connection.RunAsync((request, _) =>
        {
            Interlocked.Increment(ref answered);
            return request.RespondAsync(200, ReadOnlyMemory<byte>.Empty, null);
        }).WaitAsync(TimeSpan.FromSeconds(120));

        Assert.Equal(1, answered); // read whole and accepted: no CR and LF pair split between reads was taken for a bare LF
        return (connection.HeadBytesScanned, head.Length);
    }
    [Fact]
    public async Task A2_a_bare_LF_split_across_reads_is_still_refused()
    {
        await using WebServer server = new("http://127.0.0.1:0/", null, (request, _) => request.RespondAsync(200, ReadOnlyMemory<byte>.Empty, null), null);
        using Socket unused = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        MemoryStream written = new();
        byte[] head = "GET / HTTP/1.1\r\nHost: x\nX: y\r\n\r\n"u8.ToArray();
        using WebConnection connection = new(server, unused, new RecordingTrickle(head, written), null);

        await connection.RunAsync((request, _) => request.RespondAsync(200, ReadOnlyMemory<byte>.Empty, null)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.StartsWith("HTTP/1.1 400", Encoding.ASCII.GetString(written.ToArray()), StringComparison.Ordinal);
    }

    private sealed class RecordingTrickle(byte[] data, MemoryStream written) : Stream
    {
        private readonly TrickleStream _in = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _in.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _in.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => written.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            written.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    // ----- A-3 = S1-F3: a client's edit or crosspost of a message that isn't its own doesn't make it the client's -----

    // An edit of the bot's message is refused outright now (see Stage3 PatchOfTheBotsMessage); a crosspost still goes
    [Theory]
    [InlineData("PATCH", "", HttpStatusCode.Forbidden)]
    [InlineData("POST", "/crosspost", HttpStatusCode.OK)]
    public async Task A3_a_client_edit_or_crosspost_of_the_bots_message_leaves_its_buttons_with_the_bot(string method, string suffix, HttpStatusCode expected)
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.OwnerComponents.Add("bot-id");
        ulong botMessage = Stage1.IdAt(Stage1.NowMs + 100_000);
        rig.Backend.Replies[$"{method} /channels/100/messages/{botMessage}{suffix}"] = (200, $$"""{"id":"{{botMessage}}","channel_id":"100","content":"x"}""");
        using HttpClient http = Stage1.Http(rig.Key);

        using HttpRequestMessage call = new(new HttpMethod(method), $"{rig.Host.RestAddress}/channels/100/messages/{botMessage}{suffix}")
        {
            Content = method == "PATCH" ? Stage1.JsonBody("""{"content":"x"}""") : null,
        };
        using HttpResponseMessage reply = await http.SendAsync(call);
        Assert.Equal(expected, reply.StatusCode);
        // The edit is refused before it reaches Discord, so nothing can make it the client's: this is the check of the
        // PATCH row that fails if the refusal goes. The crosspost goes through, and is checked by what follows
        if (method == "PATCH") Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "PATCH");
        else Assert.Contains(rig.Backend.Calls, c => c.Method == "POST" && c.Route.EndsWith("/crosspost", StringComparison.Ordinal));

        ulong click = Stage1.IdAt(Stage1.NowMs + 120_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(click, botMessage, "bot-id"));
        Assert.False(rig.Host.IsClientInteraction(HostRig.Guild, click.ToString(), 3, 0, "bot-id"));
    }

    [Fact]
    public async Task A3_a_message_the_client_creates_is_still_its_own()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.OwnerComponents.Add("bot-id");
        ulong made = Stage1.IdAt(Stage1.NowMs + 100_000);
        rig.Backend.Replies["POST /channels/100/messages"] = (200, $$"""{"id":"{{made}}","channel_id":"100","content":"x"}""");
        using HttpClient http = Stage1.Http(rig.Key);
        using HttpResponseMessage reply = await http.PostAsync($"{rig.Host.RestAddress}/channels/100/messages", Stage1.JsonBody("""{"content":"x"}"""));
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);

        ulong click = Stage1.IdAt(Stage1.NowMs + 120_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(click, made, "bot-id"));
        Assert.True(rig.Host.IsClientInteraction(HostRig.Guild, click.ToString(), 3, 0, "bot-id"));
    }

    // ----- A-4: a voice join that never reached Discord doesn't hand the client the bot's voice credentials -----

    private static ConcurrentDictionary<ulong, byte> ClientVoice(ServerHosting host)
        => (ConcurrentDictionary<ulong, byte>)typeof(ServerHosting).GetField("_clientVoice", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;

    [Fact]
    public async Task A4_a_failed_voice_join_doesnt_send_the_bots_voice_credentials()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.GatewayFailure = new InvalidOperationException("The shard isn't connected.");
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);

        await HostRig.SendAsync(socket, """{"op":4,"d":{"guild_id":"10","channel_id":"100","self_mute":false,"self_deaf":false}}""");
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Any(s => s.Op == 4));
        await HostRig.WaitUntil(() => !ClientVoice(rig.Host).ContainsKey(HostRig.Guild));
        rig.Host.OnDispatch("VOICE_SERVER_UPDATE", Json.Parse("""{"guild_id":"10","token":"voice-secret","endpoint":"e"}"""));
        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"marker"}"""));

        Assert.Equal("MESSAGE_CREATE", (await HostRig.ReceiveOpAsync(socket, 0)).GetProperty("t").GetString());
    }

    [Fact]
    public async Task A4_a_failed_second_join_keeps_the_voice_connection_the_client_already_held()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.SendAsync(socket, """{"op":4,"d":{"guild_id":"10","channel_id":"100","self_mute":false,"self_deaf":false}}""");
        await HostRig.WaitUntil(() => ClientVoice(rig.Host).ContainsKey(HostRig.Guild));

        rig.Backend.GatewayFailure = new InvalidOperationException("The shard isn't connected.");
        await HostRig.SendAsync(socket, """{"op":4,"d":{"guild_id":"10","channel_id":"101","self_mute":false,"self_deaf":false}}""");
        // The fake's send fails at once, so the forward (its clean-up included) ends before the host reads the next
        // message: the heartbeat's ACK shows the failed join was fully handled, with no fixed wait
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
        await HostRig.ReceiveOpAsync(socket, 11);

        Assert.Equal(2, rig.Backend.GatewaySends.Count(s => s.Op == 4));
        Assert.True(ClientVoice(rig.Host).ContainsKey(HostRig.Guild));
    }

    // ----- A-5: the reply to the last request a connection serves says it closes -----

    [Fact]
    public async Task A5_the_last_request_a_connection_may_serve_is_answered_with_Connection_close()
    {
        await using WebServer server = new("http://127.0.0.1:0/", null,
            (request, _) => request.RespondAsync(200, "ok"u8.ToArray(), "text/plain"), null, new WebServerLimits { MaxRequestsPerConnection = 2 });
        server.Start();

        string text = await Stage1.RawAsync(server.Port, "GET /a HTTP/1.1\r\nHost: x\r\n\r\nGET /b HTTP/1.1\r\nHost: x\r\n\r\nGET /c HTTP/1.1\r\nHost: x\r\n\r\n");

        string[] replies = text.Split("HTTP/1.1 200", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, replies.Length);
        Assert.DoesNotContain("Connection: close", replies[0], StringComparison.Ordinal);
        Assert.Contains("Connection: close", replies[1], StringComparison.Ordinal);
    }

    // ----- A-6: MaxRequestBytes has an upper bound, so the encrypted call's limit can't overflow -----

    [Fact]
    public void A6_MaxRequestBytes_over_1_GiB_is_refused()
    {
        ServerHostingOptions Options(int bytes) => new() { ListenAddress = "http://127.0.0.1:9443/", MaxRequestBytes = bytes };

        Options(1024 * 1024 * 1024).Validate();
        Assert.Equal(nameof(ServerHostingOptions.MaxRequestBytes),
            Assert.Throws<ArgumentOutOfRangeException>(() => Options(int.MaxValue - 1000).Validate()).ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => Options(1024 * 1024 * 1024 + 1).Validate());
    }

    // ----- S1-F1: the invalid-request limit counts calls still waiting for Discord -----

    [Fact]
    public async Task S1F1_calls_sent_at_once_cant_pass_the_invalid_request_limit_together()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { ClientInvalidRequestLimit = 3 });
        rig.Backend.Replies["GET /guilds/10/bans"] = (403, """{"message":"Missing Permissions","code":50013}""");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int held = 0;
        rig.Backend.BeforeReply = async call =>
        {
            if (call != "GET /guilds/10/bans") return;
            Interlocked.Increment(ref held);
            await release.Task;
        };
        string bans = rig.Host.RestAddress + "/guilds/10/bans";
        List<HttpClient> clients = [];
        List<Task<HttpResponseMessage>> calls = [];
        HttpResponseMessage[] replies = [];
        try
        {
            for (int i = 0; i < 40; i++)
            {
                HttpClient http = Stage1.Http(rig.Key);
                clients.Add(http);
                calls.Add(http.GetAsync(bans));
            }

            // Every call that isn't held in the fake Discord is answered at once
            await HostRig.WaitUntil(() => calls.Count(c => c.IsCompleted) + Volatile.Read(ref held) == 40);
            release.SetResult();
            replies = await Task.WhenAll(calls);

            Assert.Equal(3, rig.Backend.Calls.Count(c => c.Route == "/guilds/10/bans"));
            Assert.Equal(3, replies.Count(r => r.StatusCode == HttpStatusCode.Forbidden));
            Assert.Equal(37, replies.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        }
        finally
        {
            // The held calls end even when an assertion failed, and nothing is left undisposed
            release.TrySetResult();
            foreach (HttpResponseMessage reply in replies) reply.Dispose();
            foreach (HttpClient http in clients) http.Dispose();
        }
    }

    [Fact]
    public async Task S1F1_calls_Discord_answers_give_their_place_back()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { ClientInvalidRequestLimit = 2 });
        using HttpClient http = Stage1.Http(rig.Key);

        for (int i = 0; i < 6; i++)
        {
            using HttpResponseMessage reply = await http.GetAsync(rig.Host.RestAddress + "/guilds/10/roles");
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        }
    }

    // ----- S1-F4: payload_json goes on as plain application/json -----

    [Fact]
    public async Task S1F4_the_payload_json_part_is_passed_on_as_plain_application_json()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using HttpClient http = Stage1.Http(rig.Key);
        const string boundary = "b0undary";
        string form =
            "--" + boundary + "\r\n" +
            "Content-Disposition: form-data; name=\"payload_json\"\r\n" +
            "Content-Type: application/json; charset=utf-7\r\n\r\n" +
            """{"content":"hi"}""" + "\r\n" +
            "--" + boundary + "\r\n" +
            "Content-Disposition: form-data; name=\"files[0]\"; filename=\"a.txt\"\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n\r\n" +
            "data\r\n" +
            "--" + boundary + "--\r\n";
        using ByteArrayContent content = new(Encoding.ASCII.GetBytes(form));
        content.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=" + boundary);

        using HttpResponseMessage reply = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", content);

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        string forwarded = Encoding.ASCII.GetString(Assert.Single(rig.Backend.Bodies, b => b.Route == "/channels/100/messages").Body);
        Assert.Contains("name=\"payload_json\"\r\nContent-Type: application/json\r\n\r\n{\"content\":\"hi\"}", forwarded, StringComparison.Ordinal);
        Assert.DoesNotContain("utf-7", forwarded, StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/plain; charset=utf-8", forwarded, StringComparison.Ordinal); // a file's own type is kept
    }

    // ----- S1-F5: IPv6 per /64, the unauthenticated hello, chunked bodies' first room -----

    [Fact]
    public void S1F5_IPv6_clients_count_by_their_64_network_and_IPv4_alone()
    {
        IPAddress? Counted(string address) => WebServer.AddressOf(new IPEndPoint(IPAddress.Parse(address), 1));

        Assert.Equal(IPAddress.Parse("2001:db8:1:2::"), Counted("2001:db8:1:2::1"));
        Assert.Equal(Counted("2001:db8:1:2::1"), Counted("2001:db8:1:2:ffff:ffff:ffff:ffff"));
        Assert.NotEqual(Counted("2001:db8:1:2::1"), Counted("2001:db8:1:3::1"));
        Assert.Equal(IPAddress.Parse("203.0.113.7"), Counted("203.0.113.7"));
        Assert.Equal(IPAddress.Parse("203.0.113.7"), Counted("::ffff:203.0.113.7"));
    }

    [Fact]
    public async Task S1F5_a_chunked_hello_is_refused_before_its_body_is_read()
    {
        await using HostRig rig = await HostRig.StartAsync();

        // The body is never read, so the host has to close: a connection left open (null) would be read as the next request
        string? reply = await Stage1.RawUntilClosedAsync(Stage1.Port(rig.Host),
            $"POST /api/v10{HostEncryption.HelloRoute} HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n", TimeSpan.FromSeconds(30));

        Assert.NotNull(reply);
        Assert.StartsWith("HTTP/1.1 411", reply, StringComparison.Ordinal);
        Assert.Contains("Connection: close", reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S1F5_a_chunked_body_with_a_small_limit_takes_little_room_before_its_data_arrives()
    {
        TaskCompletionSource<WebServerRequest> reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WebServer server = new("http://127.0.0.1:0/", null, async (request, _) =>
        {
            reading.TrySetResult(request);
            byte[]? body = await request.ReadBodyAsync(100);
            await request.RespondAsync(body is null ? 413 : 200, ReadOnlyMemory<byte>.Empty, null);
        }, null);
        server.Start();
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
        await tcp.GetStream().WriteAsync("POST /x HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nab"u8.ToArray());

        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await HostRig.WaitUntil(() => server.BodyBytesInFlight > 0);

        Assert.True(server.BodyBytesInFlight <= 128, $"{server.BodyBytesInFlight} bytes taken for a body of at most 100");
    }

    [Fact]
    public async Task S1F5_the_host_gives_connections_without_a_key_a_short_idle_limit()
    {
        await using HostRig rig = await HostRig.StartAsync();
        object server = typeof(ServerHosting).GetField("_server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Host)!;
        WebServerLimits limits = (WebServerLimits)server.GetType().GetProperty("Limits")!.GetValue(server)!;
        PropertyInfo? unauthenticated = typeof(WebServerLimits).GetProperty("UnauthenticatedIdleTimeout");

        Assert.NotNull(unauthenticated);
        Assert.Equal(TimeSpan.FromSeconds(10), (TimeSpan?)unauthenticated.GetValue(limits));
        Assert.True(limits.IdleTimeout > TimeSpan.FromSeconds(10));
    }

    // ----- S1-F6: a host name listens on every address (documented; host names are relied on, so not refused) -----

    [Fact]
    public void S1F6_a_listen_address_with_a_host_name_listens_on_every_address()
    {
        ListenAddress named = ListenAddress.Parse("http://bots.example.com:9080/");

        Assert.Equal(new[] { Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any }, named.Addresses);
    }

    // ----- S1 N1: a signed replay refusal reaches the caller as "may have run", not as a refusal -----

    /// <summary>Sends each encrypted call twice: a copy first (as something on the way could), then the call itself.</summary>
    private sealed class CopyFirst() : DelegatingHandler(LoopbackClients.Handler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(HostEncryption.CallRoute, StringComparison.Ordinal))
            {
                byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                using HttpRequestMessage copy = new(request.Method, request.RequestUri) { Content = new ByteArrayContent(body) };
                copy.Content.Headers.ContentType = request.Content.Headers.ContentType;
                foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
                using HttpResponseMessage first = await base.SendAsync(copy, cancellationToken);
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task N1_a_replayed_call_is_reported_as_possibly_carried_out()
    {
        await using PlainHost host = await PlainHost.StartAsync();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, host.Host.RestAddress, null)!;
        using HttpClient http = new(HostEncryptionClient.Handler(encryption, new CopyFirst()));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + host.Key);

        HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(host.Host.RestAddress + "/guilds/10/roles"));

        Assert.Contains("may have been carried out", failure.Message, StringComparison.Ordinal);
        Assert.Single(host.Backend.Calls, c => c.Route == "/guilds/10/roles"); // the copy ran, once
    }

    // ----- S1 N4: moving a webhook to another server's channel is refused -----

    [Theory]
    [InlineData("""{"channel_id":"200"}""", true)]
    [InlineData("""{"channel_id":"999"}""", true)]
    [InlineData("""{"channel_id":"100"}""", false)]
    [InlineData("""{"channel_id":null,"name":"n"}""", false)]
    [InlineData("""{"name":"n"}""", false)]
    public async Task N4_a_webhook_can_only_be_moved_to_a_channel_in_the_clients_server(string body, bool refused)
    {
        GuardOutcome expected = refused ? GuardOutcome.Deny : GuardOutcome.Forward;
        HostRouteGuard guard = new(
            () => 900,
            (_, channel, _) => ValueTask.FromResult<ulong?>(channel switch { 100 => 10, 200 => 20, _ => null }),
            (_, webhook, _, _) => ValueTask.FromResult<ulong?>(webhook == 300 ? 10UL : 20UL),
            (_, _, _) => ValueTask.FromResult<ulong?>(null),
            _ => null);

        GuardResult result = await guard.CheckAsync(10, "PATCH", "/webhooks/300", Encoding.UTF8.GetBytes(body), "application/json", CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
    }

    // ----- C-2 (hosted part): a client's gateway request over 4096 bytes never reaches the shard -----

    [Fact]
    public async Task C2_a_client_gateway_request_over_4096_bytes_closes_its_connection_and_isnt_sent()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);

        await HostRig.SendAsync(socket, $$$"""{"op":8,"d":{"guild_id":"10","query":"{{{new string('x', 5000)}}}","limit":0}}""");

        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
        Assert.DoesNotContain(rig.Backend.GatewaySends, s => s.Op == 8);
    }

    [Fact]
    public async Task C2_a_client_gateway_request_that_grows_past_4096_bytes_when_written_again_isnt_sent()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);

        // 900 bytes as sent; each '<' is written again as six characters (a backslash, u and 003C), so over 4096 bytes on the shard's connection
        string message = $$$"""{"op":8,"d":{"guild_id":"10","query":"{{{new string('<', 900)}}}","limit":0}}""";
        Assert.True(Encoding.UTF8.GetByteCount(message) < 4096);
        await HostRig.SendAsync(socket, message);

        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
        Assert.DoesNotContain(rig.Backend.GatewaySends, s => s.Op == 8);
    }

    [Fact]
    public async Task C2_a_client_gateway_request_under_the_limit_still_goes()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);

        await HostRig.SendAsync(socket, $$$"""{"op":8,"d":{"guild_id":"10","query":"{{{new string('x', 3000)}}}","limit":0}}""");

        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Any(s => s.Op == 8));
    }

    [Fact]
    public async Task C2_a_gateway_request_the_shard_refuses_as_too_large_is_refused_to_the_client()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);
        rig.Backend.GatewayFailure = new ArgumentException("The message is over 4096 bytes.", "data");

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"x","limit":0}}""");

        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
    }

    // ----- S3-1 (hosting part): the client reads the host's answers with a size cap, length or not -----

    /// <summary>Gives out zeros up to its length without saying how long it is; counts what was read.</summary>
    private sealed class EndlessZeros(long length) : Stream
    {
        private long _read;
        public long BytesRead => Interlocked.Read(ref _read);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int n = (int)Math.Min(buffer.Length, length - _read);
            buffer[..n].Clear();
            Interlocked.Add(ref _read, n);
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Read(buffer, offset, count));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class AnswerWith(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    [Fact]
    public async Task S3_1_a_handshake_answer_without_a_length_is_read_only_up_to_the_cap()
    {
        EndlessZeros body = new(32L * 1024 * 1024);
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, "http://127.0.0.1:9/api/v10", null)!;
        using HttpClient http = new(HostEncryptionClient.Handler(encryption, new AnswerWith(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) })));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + ServerHosting.NewClientKey());

        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://127.0.0.1:9/api/v10/users/@me"));

        Assert.True(body.BytesRead <= 128 * 1024, $"{body.BytesRead} bytes of a handshake answer were read");
    }

    /// <summary>Passes everything to the host, but answers the first encrypted call with an endless body of its own.</summary>
    private sealed class HugeCallReply(EndlessZeros body) : DelegatingHandler(LoopbackClients.Handler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (!request.RequestUri!.AbsolutePath.EndsWith(HostEncryption.CallRoute, StringComparison.Ordinal) || response.StatusCode != HttpStatusCode.OK) return response;
            response.Content.Dispose();
            response.Content = new StreamContent(body);
            return response;
        }
    }

    [Fact]
    public async Task S3_1_a_sealed_answer_without_a_length_is_read_only_up_to_the_cap()
    {
        await using PlainHost host = await PlainHost.StartAsync();
        EndlessZeros body = new(48L * 1024 * 1024);
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, host.Host.RestAddress, null)!;
        using HttpClient http = new(HostEncryptionClient.Handler(encryption, new HugeCallReply(body)));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + host.Key);

        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(host.Host.RestAddress + "/guilds/10/roles"));

        const long cap = 16L * 1024 * 1024 + 64 * 1024;
        Assert.True(body.BytesRead <= cap + 64 * 1024, $"{body.BytesRead} bytes of a sealed answer were read");
    }

    // ----- S2-2 support: a handler closes its connection after the reply -----

    [Fact]
    public async Task A_handler_that_sets_KeepAlive_false_closes_the_connection_after_its_reply()
    {
        await using WebServer server = new("http://127.0.0.1:0/", null, (request, _) =>
        {
            request.KeepAlive = false;
            return request.RespondAsync(401, ReadOnlyMemory<byte>.Empty, null);
        }, null);
        server.Start();

        string text = await Stage1.RawAsync(server.Port, "GET /a HTTP/1.1\r\nHost: x\r\n\r\nGET /b HTTP/1.1\r\nHost: x\r\n\r\n");

        Assert.Equal(1, text.Split("HTTP/1.1 401").Length - 1);
        Assert.Contains("Connection: close", text, StringComparison.Ordinal);
    }
}

/// <summary>The web server's shorter idle limit for connections nothing authenticated (S1-F5).</summary>
public sealed class Stage2WebServerIdleTests
{
    [Fact]
    public async Task A_connection_nothing_authenticated_is_closed_after_the_short_idle_limit_and_an_authenticated_one_is_kept()
    {
        await using WebServer server = new("http://127.0.0.1:0/", null, (request, _) =>
        {
            if (request.Path == "/auth") request.MarkAuthenticated();
            return request.RespondAsync(200, "ok"u8.ToArray(), "text/plain");
        }, null, new WebServerLimits { IdleTimeout = TimeSpan.FromSeconds(30), UnauthenticatedIdleTimeout = TimeSpan.FromMilliseconds(300) });
        server.Start();

        using TcpClient anonymous = new(), known = new();
        await anonymous.ConnectAsync(IPAddress.Loopback, server.Port);
        await known.ConnectAsync(IPAddress.Loopback, server.Port);
        await anonymous.GetStream().WriteAsync("GET /x HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
        await known.GetStream().WriteAsync("GET /auth HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());

        // Read to the server's close: null would mean the connection stayed open for 20 s, which the authenticated limit (30 s) would also
        // be, so a close inside 20 s is the short limit. No upper bound on how long it took, so a slow machine can't fail it
        string? first = await Stage1.ReadUntilClosedAsync(anonymous.GetStream(), TimeSpan.FromSeconds(20));
        string second = await Stage1.ReadAllAsync(known.GetStream(), TimeSpan.FromSeconds(1)); // a full quiet second, longer than the short limit
        await known.GetStream().WriteAsync("GET /y HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
        string third = await Stage1.ReadAllAsync(known.GetStream(), TimeSpan.FromSeconds(1));

        Assert.NotNull(first);
        Assert.StartsWith("HTTP/1.1 200", first, StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 200", second, StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 200", third, StringComparison.Ordinal); // still open after more than the short limit
    }

    [Fact]
    public void Without_the_short_limit_set_the_idle_limit_applies_to_every_connection()
        => Assert.Null(new WebServerLimits().UnauthenticatedIdleTimeout);
}
