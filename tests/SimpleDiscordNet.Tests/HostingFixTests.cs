using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Rest;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A host on a free loopback port with a fake bot behind it, and a raw WebSocket client.</summary>
internal sealed class HostRig : IAsyncDisposable
{
    public const ulong Guild = 10;
    public FakeHostBackend Backend { get; } = new();
    public string Key { get; } = ServerHosting.NewClientKey();
    public ServerHosting Host { get; private set; } = null!;

    /// <param name="gatewayTime">The clock the host's gateway time limits run by; a test that moves it needs no real waiting.</param>
    public static async Task<HostRig> StartAsync(Func<ServerHostingOptions, ServerHostingOptions>? options = null, NativeLogger? logger = null, TimeProvider? gatewayTime = null)
    {
        HostRig rig = new();
        rig.Backend.Replies["GET /users/@me"] = (200, """{"id":"500","username":"bot","discriminator":"0","bot":true}""");
        rig.Backend.Replies["GET /guilds/10?with_counts=true"] = (200, """{"id":"10","name":"Mine","owner_id":"1","roles":[],"approximate_member_count":3}""");
        rig.Backend.Replies["GET /guilds/10/channels"] = (200, """[{"id":"100","type":0,"guild_id":"10","name":"general"}]""");
        rig.Backend.Replies["GET /guilds/10/threads/active"] = (200, """{"threads":[],"members":[]}""");
        rig.Backend.Replies["GET /guilds/10/members/500"] = (200, """{"user":{"id":"500"},"roles":[],"joined_at":"2024-01-01T00:00:00Z"}""");
        rig.Backend.Replies["GET /channels/100"] = (200, """{"id":"100","guild_id":"10"}""");
        rig.Backend.Replies["GET /channels/200"] = (200, """{"id":"200","guild_id":"20"}""");
        // A port taken between picking it and binding it is tried again on another
        (rig.Host, _) = await Cluster.StartOnFreePortAsync(url =>
        {
            ServerHostingOptions settings = new() { ListenAddress = url + "/" };
            ServerHosting host = new(options is null ? settings : options(settings), rig.Backend, logger ?? new NativeLogger(LogLevel.Warning)) { GatewayTime = gatewayTime ?? TimeProvider.System };
            host.AddClient(rig.Key, Guild, "Customer");
            return host;
        }, host => host.StartAsync(CancellationToken.None), host => host.DisposeAsync());
        return rig;
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();

    public HttpClient Http()
    {
        HttpClient http = LoopbackClients.Http();
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + Key);
        return http;
    }

    public async Task<ClientWebSocket> ConnectAsync()
    {
        ClientWebSocket socket = LoopbackClients.Socket();
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new Uri(Host.GatewayAddress + "?v=10&encoding=json"), limit.Token);
        Assert.Equal(10, (await NextAsync(socket)).Payload!.Value.GetProperty("op").GetInt32());
        return socket;
    }

    public Task IdentifyAsync(ClientWebSocket socket) => SendAsync(socket, $$$"""{"op":2,"d":{"token":"{{{Key}}}","intents":1,"properties":{} }}""");

    public static Task SendAsync(ClientWebSocket socket, string json)
        => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>The next message, or the close status when the host closed.</summary>
    public static async Task<(JsonElement? Payload, WebSocketCloseStatus? Close)> NextAsync(ClientWebSocket socket)
    {
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(15));
        byte[] buffer = new byte[512 * 1024];
        int length = 0;
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), limit.Token);
            length += result.Count;
        } while (!result.EndOfMessage);
        if (result.MessageType == WebSocketMessageType.Close) return (null, result.CloseStatus);
        return (Json.Parse(Encoding.UTF8.GetString(buffer, 0, length)), null);
    }

    /// <summary>Messages until one with the opcode; fails on a close.</summary>
    public static async Task<JsonElement> ReceiveOpAsync(ClientWebSocket socket, int op)
    {
        while (true)
        {
            (JsonElement? payload, WebSocketCloseStatus? close) = await NextAsync(socket);
            Assert.Null(close);
            if (payload!.Value.GetProperty("op").GetInt32() == op) return payload.Value;
        }
    }

    /// <summary>Messages until a close, returning its status.</summary>
    public static async Task<WebSocketCloseStatus?> ReceiveCloseAsync(ClientWebSocket socket)
    {
        while (true)
        {
            (_, WebSocketCloseStatus? close) = await NextAsync(socket);
            if (close is not null) return close;
        }
    }

    /// <summary>Waits up to 10 seconds for the condition, which is evaluated once a round (it may have side effects).</summary>
    public static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail("The condition wasn't met within 10 seconds.");
    }
}

public sealed class HostingFixTests
{
    // ----- B1: what the guard checked is what Discord gets -----

    [Fact]
    public async Task An_upload_replying_in_another_server_is_refused_over_http_and_one_in_the_server_goes_as_written_again()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using HttpClient http = rig.Http();

        using MultipartFormDataContent bad = new("b1");
        bad.Add(new StringContent("""{"message_reference":{"channel_id":"200","message_id":"1"}}""", Encoding.UTF8), "payload_json");
        bad.Add(new ByteArrayContent("data"u8.ToArray()), "files[0]", "a.txt");
        using HttpResponseMessage refused = await http.PostAsync($"{rig.Host.RestAddress}/channels/100/messages", bad);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        using MultipartFormDataContent good = new("b2");
        good.Add(new StringContent("""{"content":"x","message_reference":{"channel_id":"100","message_id":"1"}}""", Encoding.UTF8), "payload_json");
        good.Add(new ByteArrayContent("data"u8.ToArray()), "files[0]", "a.txt");
        using HttpResponseMessage sent = await http.PostAsync($"{rig.Host.RestAddress}/channels/100/messages", good);
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);

        (string route, byte[] body, string? type) = Assert.Single(rig.Backend.Bodies);
        Assert.Equal("/channels/100/messages", route);
        Assert.StartsWith("multipart/form-data; boundary=host-", type);
        string text = Encoding.UTF8.GetString(body);
        Assert.DoesNotContain("--b2", text);
        Assert.Contains("""{"content":"x","message_reference":{"channel_id":"100","message_id":"1"}}""", text);
        Assert.Contains("\r\n\r\ndata\r\n", text);
    }

    [Fact]
    public async Task A_json_message_goes_to_Discord_as_the_guard_wrote_it()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using HttpClient http = rig.Http();

        using StringContent hi = new("""{ "content" : "hi" }""", Encoding.UTF8, "application/json");
        using StringContent cut = new("""{"content":""", Encoding.UTF8, "application/json");
        using HttpResponseMessage sent = await http.PostAsync($"{rig.Host.RestAddress}/channels/100/messages", hi);
        using HttpResponseMessage broken = await http.PostAsync($"{rig.Host.RestAddress}/channels/100/messages", cut);

        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, broken.StatusCode);
        (_, byte[] body, string? type) = Assert.Single(rig.Backend.Bodies);
        Assert.Equal("""{"content":"hi"}""", Encoding.UTF8.GetString(body));
        Assert.Equal("application/json", type);
    }

    // ----- %2F: the server refuses it before the guard sees the path -----

    [Fact]
    public async Task An_encoded_slash_in_the_path_is_refused_over_real_http()
    {
        await using HostRig rig = await HostRig.StartAsync();
        int port = new Uri(rig.Host.RestAddress).Port;
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /api/v10/guilds/10%2F..%2F20/roles HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bot {rig.Key}\r\nConnection: close\r\n\r\n"));
        using StreamReader reader = new(stream, Encoding.ASCII);
        string? status = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.StartsWith("HTTP/1.1 400", status);
        Assert.Empty(rig.Backend.Calls);
    }

    // ----- H2 and M1: READY's fields, and nothing before READY and GUILD_CREATE -----

    [Fact]
    public async Task READY_comes_first_with_the_lists_libraries_expect_and_events_from_the_login_follow_GUILD_CREATE()
    {
        await using HostRig rig = await HostRig.StartAsync();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = async call =>
        {
            if (call != "GET /guilds/10?with_counts=true") return;
            reached.TrySetResult();
            await release.Task;
        };

        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"early"}"""));
        release.SetResult();

        JsonElement ready = await HostRig.ReceiveOpAsync(socket, 0);
        JsonElement guildCreate = await HostRig.ReceiveOpAsync(socket, 0);
        JsonElement early = await HostRig.ReceiveOpAsync(socket, 0);
        Assert.Equal(("READY", 1), (ready.GetProperty("t").GetString(), ready.GetProperty("s").GetInt32()));
        Assert.Equal(("GUILD_CREATE", 2), (guildCreate.GetProperty("t").GetString(), guildCreate.GetProperty("s").GetInt32()));
        Assert.Equal(("MESSAGE_CREATE", 3), (early.GetProperty("t").GetString(), early.GetProperty("s").GetInt32()));
        foreach (string list in (string[])["private_channels", "relationships", "presences", "guild_join_requests"])
            Assert.Equal(JsonValueKind.Array, ready.GetProperty("d").GetProperty(list).ValueKind);
    }

    // ----- M2: adding and removing clients stays cheap at 10,000 -----

    [Fact]
    public async Task Ten_thousand_clients_are_added_and_removed_quickly()
    {
        // Compared with a fifth as many, in the same run, so a slow or busy machine slows both: linear work takes about
        // 5 times as long, work that walks every client on each add or remove about 25 times. Nothing in the host counts
        // that work, so it is timed; a pause that hits one measurement is not taken for a slow host: the ratio has to
        // be over the limit in each of three rounds to fail, and work that walks every client is over it every time
        await using HostRig rig = await HostRig.StartAsync();
        AddAndRemove(rig, 500, 100_000); // warm-up, not measured
        List<string> rounds = [];
        bool quick = false;
        for (int round = 0; round < 3 && !quick; round++)
        {
            TimeSpan small = AddAndRemove(rig, 2_000, 200_000);
            TimeSpan large = AddAndRemove(rig, 10_000, 1_000);
            double ratio = large.TotalMilliseconds / Math.Max(1, small.TotalMilliseconds);
            rounds.Add($"2,000 clients took {small}, 10,000 took {large}: {ratio:F1} times as long.");
            quick = ratio < 15;
        }

        Assert.True(rig.Host.HasClients(HostRig.Guild));
        Assert.True(quick, string.Join(" ", rounds));
    }

    /// <summary>Adds <paramref name="count"/> clients, one a server from <paramref name="firstGuild"/>, removes them all, and returns how long it took.</summary>
    private static TimeSpan AddAndRemove(HostRig rig, int count, ulong firstGuild)
    {
        string[] keys = Enumerable.Range(0, count).Select(_ => ServerHosting.NewClientKey()).ToArray();
        ulong last = firstGuild + (ulong)count - 1;

        Stopwatch watch = Stopwatch.StartNew();
        for (int i = 0; i < keys.Length; i++) rig.Host.AddClient(keys[i], firstGuild + (ulong)i); // one client a server
        Assert.True(rig.Host.HasClients(firstGuild) && rig.Host.HasClients(last));
        for (int i = 0; i < keys.Length; i += 2) Assert.True(rig.Host.RemoveClient(keys[i]));
        Assert.False(rig.Host.HasClients(firstGuild));
        Assert.True(rig.Host.HasClients(firstGuild + 1)); // the other servers' clients are still there
        for (int i = 1; i < keys.Length; i += 2) Assert.True(rig.Host.RemoveClient(keys[i]));
        watch.Stop();

        Assert.False(rig.Host.HasClients(firstGuild + 1));
        return watch.Elapsed;
    }

    // ----- M4: a dropped or rate-limited call is a 429 to the client -----

    [Theory]
    [InlineData("dropped", 12.5, 13)]
    [InlineData("rate limited", 2.25, 3)]
    [InlineData("unknown", 5.0, 5)]
    public async Task A_dropped_or_rate_limited_call_is_a_429_with_the_real_retry_after(string kind, double seconds, int header)
    {
        await using HostRig rig = await HostRig.StartAsync();
        TimeSpan wait = TimeSpan.FromSeconds(seconds);
        rig.Backend.Throws["GET /guilds/10/roles"] = kind switch
        {
            "dropped" => new RestCallDroppedException("The server's cap of 5 calls a minute was reached (/guilds/10/roles).", wait),
            "rate limited" => new RestRateLimitedException("Rate limit retry exhausted for /guilds/10/roles after 3 attempts", wait), // as RestClient throws it
            _ => new RestCallDroppedException("The server's cap of 5 calls a minute was reached (/guilds/10/roles)."), // no wait known: 5 s
        };
        using HttpClient http = rig.Http();

        using HttpResponseMessage reply = await http.GetAsync($"{rig.Host.RestAddress}/guilds/10/roles");

        Assert.Equal(HttpStatusCode.TooManyRequests, reply.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(header), reply.Headers.RetryAfter?.Delta); // whole seconds, rounded up
        using JsonDocument body = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        Assert.Equal(seconds, body.RootElement.GetProperty("retry_after").GetDouble());
        Assert.False(body.RootElement.GetProperty("global").GetBoolean());
    }

    // ----- M5 and op 31: a client's own gateway request budget -----

    [Fact]
    public async Task A_client_over_its_gateway_request_budget_is_closed_with_4008()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { ClientGatewayRequestsPerMinute = 2 });
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);

        for (int i = 0; i < 3; i++) await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0}}""");

        Assert.Equal((WebSocketCloseStatus)4008, await HostRig.ReceiveCloseAsync(socket));
        Assert.Equal(2, rig.Backend.GatewaySends.Count);
    }

    [Fact]
    public async Task A_soundboard_request_is_passed_on_for_the_clients_server_only()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);

        await HostRig.SendAsync(socket, """{"op":31,"d":{"guild_ids":["10","20"]}}""");
        await HostRig.SendAsync(socket, """{"op":31,"d":{"guild_ids":["20"]}}""");
        await HostRig.SendAsync(socket, """{"op":31,"d":{"guild_ids":["10"]}}""");
        await HostRig.WaitUntil(() => !rig.Backend.GatewaySends.IsEmpty);
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
        await HostRig.ReceiveOpAsync(socket, 11); // still connected

        (ulong guild, int op, string data) = Assert.Single(rig.Backend.GatewaySends);
        Assert.Equal((HostRig.Guild, 31, """{"guild_ids":["10"]}"""), (guild, op, data));
    }

    // ----- L2: one large event doesn't disconnect the client -----

    [Fact]
    public async Task An_event_larger_than_the_waiting_limit_is_still_sent_and_kept_for_resuming()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { MaxWaitingBytes = 64 * 1024, ResumeBufferBytes = 16 * 1024 });
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        JsonElement ready = await HostRig.ReceiveOpAsync(socket, 0);
        long seq = (await HostRig.ReceiveOpAsync(socket, 0)).GetProperty("s").GetInt64(); // GUILD_CREATE
        string big = new('x', 100 * 1024);

        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse($$"""{"guild_id":"10","channel_id":"100","content":"{{big}}"}"""));
        JsonElement received = await HostRig.ReceiveOpAsync(socket, 0);
        Assert.Equal(big.Length, received.GetProperty("d").GetProperty("content").GetString()!.Length);

        // The resume buffer kept it although it alone is over the buffer's size
        using (CancellationTokenSource limit = new(TimeSpan.FromSeconds(10)))
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", limit.Token);
        await HostRig.WaitUntil(() => rig.Host.Clients.Single(c => c.GuildId == HostRig.Guild).ConnectedSessions == 0);
        using ClientWebSocket again = await rig.ConnectAsync();
        string sessionId = ready.GetProperty("d").GetProperty("session_id").GetString()!;
        await HostRig.SendAsync(again, $$$"""{"op":6,"d":{"token":"{{{rig.Key}}}","session_id":"{{{sessionId}}}","seq":{{{seq}}}}}""");
        Assert.Equal(seq + 1, (await HostRig.ReceiveOpAsync(again, 0)).GetProperty("s").GetInt64());
    }

    // ----- L3: one login per client every 5 seconds -----

    [Fact]
    public async Task A_second_login_within_five_seconds_gets_invalid_session()
    {
        // The interval is 5 s by default (asserted here); the host runs with a long one so a slow machine can't let it pass between the two logins
        Assert.Equal(TimeSpan.FromSeconds(5), new ServerHostingOptions { ListenAddress = "http://127.0.0.1:9080/" }.ClientLoginInterval);
        await using HostRig rig = await HostRig.StartAsync(o => o with { ClientLoginInterval = TimeSpan.FromMinutes(5) });
        using ClientWebSocket first = await rig.ConnectAsync();
        await rig.IdentifyAsync(first);
        await HostRig.ReceiveOpAsync(first, 0);

        using ClientWebSocket second = await rig.ConnectAsync();
        await rig.IdentifyAsync(second);
        JsonElement invalid = await HostRig.ReceiveOpAsync(second, 9);

        Assert.False(invalid.GetProperty("d").GetBoolean());
        Assert.Single(rig.Backend.Calls, c => c.Route == "/guilds/10?with_counts=true");
    }

    // ----- L4: lookups are counted for the asking server and shared -----

    [Fact]
    public async Task Concurrent_lookups_of_one_channel_share_one_call_counted_for_the_asking_server()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.Replies["GET /channels/555"] = (200, """{"id":"555","guild_id":"10"}""");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = call => call == "GET /channels/555" ? release.Task : Task.CompletedTask;

        Task<Entities.RawRestResponse>[] calls = Enumerable.Range(0, 5)
            .Select(_ => rig.Host.CallAsync(HostRig.Guild, "POST", "/channels/555/messages", "", """{"content":"x"}"""u8.ToArray(), "application/json", null, CancellationToken.None))
            .ToArray();
        await HostRig.WaitUntil(() => rig.Backend.Calls.Any(c => c.Route == "/channels/555"));
        release.SetResult();
        await Task.WhenAll(calls);

        (ulong guild, _, _, _) = Assert.Single(rig.Backend.Calls, c => c.Route == "/channels/555");
        Assert.Equal(HostRig.Guild, guild);
        Assert.All(calls, c => Assert.Equal(200, c.Result.StatusCode));
    }

    // ----- L5: wrong JSON kinds are a decode error, not a crash -----

    [Fact]
    public async Task An_opcode_of_the_wrong_kind_closes_with_4002()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await HostRig.SendAsync(socket, """{"op":"2","d":{}}""");
        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task A_resume_with_values_of_the_wrong_kind_is_an_invalid_session()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await HostRig.SendAsync(socket, $$$"""{"op":6,"d":{"token":"{{{rig.Key}}}","session_id":"x","seq":"5"}}""");
        Assert.False((await HostRig.ReceiveOpAsync(socket, 9)).GetProperty("d").GetBoolean());
    }

    [Fact]
    public async Task A_member_request_naming_another_server_by_number_is_dropped_without_closing_and_its_own_goes()
    {
        // A number names a server as a string does (round 3, M4): another server's is dropped, the client's own goes out
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":[20],"query":"","limit":0}}""");
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
        await HostRig.ReceiveOpAsync(socket, 11);
        Assert.Empty(rig.Backend.GatewaySends);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":[10],"query":"","limit":0}}""");
        await HostRig.WaitUntil(() => !rig.Backend.GatewaySends.IsEmpty);
        Assert.Equal((HostRig.Guild, 8), rig.Backend.GatewaySends.Select(s => (s.Guild, s.Op)).Single());
    }

    // ----- L7: stopping sends a close frame -----

    [Fact]
    public async Task Stopping_the_host_sends_clients_a_close_frame()
    {
        // Under using too, so a failed assert before the stop still stops the host (stopping twice does nothing more)
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);

        Task stopping = rig.DisposeAsync().AsTask();
        Assert.Equal(WebSocketCloseStatus.EndpointUnavailable, await HostRig.ReceiveCloseAsync(socket));
        await stopping.WaitAsync(TimeSpan.FromSeconds(15));
    }

    // ----- Minor: the application as a client sees it -----

    [Fact]
    public async Task The_application_reaches_a_client_without_the_owners_details()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.Replies["GET /applications/@me"] = (200, """
            {"id":"900","name":"Bot","icon":null,"description":"d","bot_public":true,"bot_require_code_grant":false,"verify_key":"k","flags":8,
             "owner":{"id":"1","username":"owner"},"team":{"id":"7","members":[]},"approximate_guild_count":10000,
             "redirect_uris":["https://example.com"],"interactions_endpoint_url":"https://example.com/i","install_params":{}}
            """);
        using HttpClient http = rig.Http();

        using JsonDocument app = JsonDocument.Parse(await http.GetStringAsync($"{rig.Host.RestAddress}/applications/@me"));
        using JsonDocument oauth = JsonDocument.Parse(await http.GetStringAsync($"{rig.Host.RestAddress}/oauth2/applications/@me"));

        // No owner: the host's own owner and team are never passed on, and this client was added without one
        Assert.Equal(["id", "name", "icon", "description", "bot_public", "bot_require_code_grant", "verify_key", "flags"],
            app.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(app.RootElement.GetRawText(), oauth.RootElement.GetRawText());
        Assert.Single(rig.Backend.Calls, c => c.Route == "/applications/@me"); // kept
    }
}

/// <summary>Sessions, connections and scoped servers on their own.</summary>
public sealed class HostingSessionTests : IDisposable
{
    private readonly List<WebSocket> _sockets = [];

    // The sockets the connections wrap are kept here and disposed with the test (a connection doesn't dispose its socket)
    private HostConnection NewConnection(Stream? stream = null)
    {
        WebSocket socket = WebSocket.CreateFromStream(stream ?? new MemoryStream(), new WebSocketCreationOptions { IsServer = true });
        _sockets.Add(socket);
        return new(socket, 1024 * 1024, 64 * 1024 * 1024, CancellationToken.None);
    }

    [Fact]
    public async Task An_answer_can_wait_past_the_ordinary_limit_and_member_events_follow_it()
    {
        using ScriptedWebSocket wire = new();
        using CancellationTokenSource stopping = new();
        using HostConnection connection = new(wire, 64 * 1024, 256 * 1024, stopping.Token);
        HostSession session = new(new HostedClient("c", "h", 10), "s", 256 * 1024, 64 * 1024);
        Assert.True(session.Start(connection, Encoding.UTF8.GetBytes("{}"), null));

        static byte[] Answer(int size) => Encoding.UTF8.GetBytes($$"""{"pad":"{{new string('x', size)}}"}""");
        Assert.True(session.TryBeginMemberAnswer());
        HostConnection answerConnection = session.AnswerConnection!;
        Assert.NotNull(answerConnection);
        Assert.True(session.DispatchAnswer(answerConnection, "GUILD_MEMBERS_CHUNK", Answer(100 * 1024)));
        Assert.True(session.DispatchAnswer(answerConnection, "GUILD_MEMBERS_CHUNK", Answer(100 * 1024)));
        session.Dispatch("MESSAGE_CREATE", Encoding.UTF8.GetBytes("""{"id":"2","channel_id":"1","content":"hi"}"""));
        session.Dispatch("INTERACTION_CREATE", Encoding.UTF8.GetBytes("""{"id":"1","type":2,"token":"t"}"""));
        session.Dispatch("GUILD_MEMBER_REMOVE", Encoding.UTF8.GetBytes("""{"guild_id":"10","user":{"id":"2"}}"""));
        session.EndMemberAnswer();
        Assert.Null(connection.CloseRequested); // 200 KiB is over MaxWaitingBytes but under the answer budget

        Task sender = connection.RunSenderAsync();
        for (int attempt = 0; attempt < 200 && wire.Sent.Count < 6; attempt++)
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System);
        await stopping.CancelAsync();
        await sender;

        Assert.Equal(6, wire.Sent.Count); // READY, two answer chunks, the interaction, then the two held events
        Assert.Null(connection.CloseRequested);
        string[] names = wire.Sent.Select(frame =>
            JsonDocument.Parse(frame.Data).RootElement.GetProperty("t").GetString()!).ToArray();
        Assert.Equal(["READY", "GUILD_MEMBERS_CHUNK", "GUILD_MEMBERS_CHUNK", "INTERACTION_CREATE", "MESSAGE_CREATE", "GUILD_MEMBER_REMOVE"], names);
    }

    public void Dispose()
    {
        foreach (WebSocket socket in _sockets) socket.Dispose();
    }

    private static HostSession NewSession() => new(new HostedClient("c", "h", 10), "s", 64 * 1024, 64 * 1024);

    // ----- L6: an ended or expired session can't come back -----

    [Fact]
    public void An_ended_session_can_neither_start_nor_resume()
    {
        HostSession starting = NewSession();
        starting.End(WebSocketCloseStatus.NormalClosure, "gone");
        Assert.False(starting.Start(NewConnection(), "{}"u8.ToArray(), null));

        HostSession started = NewSession();
        HostConnection first = NewConnection();
        Assert.True(started.Start(first, "{}"u8.ToArray(), null));
        started.Detach(first);
        started.End((WebSocketCloseStatus)4004, "Authentication failed");
        Assert.False(started.Resume(NewConnection(), 1));
    }

    [Fact]
    public void An_expired_session_can_not_resume_and_a_connected_one_does_not_expire()
    {
        HostSession session = NewSession();
        HostConnection connection = NewConnection();
        Assert.True(session.Start(connection, "{}"u8.ToArray(), null));
        Assert.False(session.TryExpire(long.MaxValue, 0)); // connected

        session.Detach(connection);
        Assert.False(session.TryExpire(session.DisconnectedAt, 60_000));
        Assert.True(session.TryExpire(session.DisconnectedAt + 60_001, 60_000));
        Assert.False(session.Resume(NewConnection(), 1));
    }

    [Fact]
    public void A_session_that_has_not_started_can_not_be_resumed_and_keeps_its_events_for_after_READY()
    {
        HostSession session = NewSession();
        session.Dispatch("MESSAGE_CREATE", "{}"u8);
        Assert.False(session.Resume(NewConnection(), 0));
        Assert.Equal(0, session.Sequence);

        Assert.True(session.Start(NewConnection(), "{}"u8.ToArray(), "{}"u8.ToArray()));
        Assert.Equal(3, session.Sequence); // READY, GUILD_CREATE, then the event
    }

    // ----- L1 and M6: a close can't wait forever on a client that doesn't read -----

    [Fact]
    public async Task Closing_a_connection_to_a_client_that_reads_nothing_ends_within_the_close_limit()
    {
        StuckStream stream = new();
        HostConnection connection = NewConnection(stream);
        connection.Send(new byte[1024]);
        Task sender = connection.RunSenderAsync();
        await stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the write is stuck, then the close comes

        // The stream waits until it is cancelled, and only the close limit cancels it, so the sender ending at all is the
        // proof that the limit cut it. The wait is a hang detector far over that limit, not a measurement of it: the
        // limit is a real timer (a CancellationTokenSource's), and a loaded machine may run it late
        connection.Close(WebSocketCloseStatus.NormalClosure, "bye");
        await sender.WaitAsync(HostConnection.CloseLimit * 12);

        connection.Dispose();
        Assert.Throws<ObjectDisposedException>(() => connection.Token);
        connection.Close(WebSocketCloseStatus.NormalClosure, "again"); // harmless after the end
    }

    /// <summary>A network stream whose peer never reads or writes: every call waits until it is cancelled.</summary>
    private sealed class StuckStream : Stream
    {
        /// <summary>Set when the first write has begun.</summary>
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            WriteStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    // ----- L8: handlers added at once all stay -----

    [Fact]
    public async Task Handlers_added_from_many_threads_at_once_all_run()
    {
        await using HostRig rig = await HostRig.StartAsync();
        HostedServer server = rig.Host.Server(HostRig.Guild);
        int calls = 0;
        Parallel.For(0, 2000, _ => server.EventReceived += (_, _) => Interlocked.Increment(ref calls));

        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"x"}"""));

        await HostRig.WaitUntil(() => Volatile.Read(ref calls) == 2000);
    }

    // ----- L2 for scoped servers: one large event still reaches the handlers -----

    [Fact]
    public async Task A_scoped_server_gets_an_event_larger_than_the_waiting_limit()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { MaxWaitingBytes = 64 * 1024 });
        HostedServer server = rig.Host.Server(HostRig.Guild);
        TaskCompletionSource<RawGatewayEvent> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.EventReceived += (_, e) => received.TrySetResult(e);

        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse($$"""{"guild_id":"10","channel_id":"100","content":"{{new string('x', 100 * 1024)}}"}"""));

        Assert.Equal("MESSAGE_CREATE", (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).Name);
        Assert.Equal(0, server.DroppedEvents);
    }
}

/// <summary>
/// Hosted clients over real sockets: who gets which interaction, resuming, removing a client, two clients in one
/// server, encoded dot segments, and the host's limits.
/// </summary>
public sealed class HostedClientTests
{
    private const ulong Guild = HostRig.Guild;

    private static Task<SimpleDiscordNet.Entities.RawRestResponse> CallAsync(HostRig rig, string method, string path, string body = "")
        => rig.Host.CallAsync(Guild, method, path, string.Empty, Encoding.UTF8.GetBytes(body), "application/json", null, CancellationToken.None);

    private static int Count(string list, string name) => list.Split($"\"name\":\"{name}\"").Length - 1;

    /// <summary>The bot has /status; the client sends /play as its own.</summary>
    private static async Task<(ulong Status, ulong Play)> CommandsAsync(HostRig rig)
    {
        rig.Backend.Owner = [new SimpleDiscordNet.Models.ApplicationCommandDefinition { name = "status", type = 1, description = "The bot's own" }];
        SimpleDiscordNet.Entities.RawRestResponse put = await CallAsync(rig, "PUT", "/applications/900/commands", """[{"name":"play","description":"Plays"}]""");
        Assert.Equal(200, put.StatusCode);
        return (rig.Backend.CommandIds["status/1"], rig.Backend.CommandIds["play/1"]);
    }

    private static Task IdentifyAsync(ClientWebSocket socket, string key)
        => HostRig.SendAsync(socket, $$$"""{"op":2,"d":{"token":"{{{key}}}","intents":1,"properties":{} }}""");

    /// <summary>Dispatches until the named one; fails on a close.</summary>
    private static async Task<JsonElement> DispatchAsync(ClientWebSocket socket, string name)
    {
        while (true)
        {
            JsonElement payload = await HostRig.ReceiveOpAsync(socket, 0);
            if (payload.GetProperty("t").GetString() == name) return payload;
        }
    }

    /// <summary>A socket logged in with the key, past READY and GUILD_CREATE; returns the session and its last sequence.</summary>
    private static async Task<(ClientWebSocket Socket, string Session, long Seq)> LoginAsync(HostRig rig, string key)
    {
        ClientWebSocket socket = await rig.ConnectAsync();
        await IdentifyAsync(socket, key);
        string session = (await DispatchAsync(socket, "READY")).GetProperty("d").GetProperty("session_id").GetString()!;
        long seq = (await DispatchAsync(socket, "GUILD_CREATE")).GetProperty("s").GetInt64();
        return (socket, session, seq);
    }

    private static string Content(JsonElement dispatch) => dispatch.GetProperty("d").GetProperty("content").GetString()!;

    [Fact]
    public async Task The_bots_own_interaction_is_not_passed_to_the_client_and_its_token_cant_be_used_by_the_client()
    {
        await using HostRig rig = await HostRig.StartAsync();
        (ulong status, ulong play) = await CommandsAsync(rig);
        (ClientWebSocket socket, _, _) = await LoginAsync(rig, rig.Key);
        using ClientWebSocket closedAtEnd = socket;

        // The bot's own first, then the client's: a session gets its events in order
        rig.Host.OnDispatch("INTERACTION_CREATE", Json.Parse(
            $$$"""{"id":"1","token":"bot-token","application_id":"900","type":2,"guild_id":"10","channel_id":"100","data":{"id":"{{{status}}}","name":"status","type":1}}"""));
        rig.Host.OnDispatch("INTERACTION_CREATE", Json.Parse(
            $$$"""{"id":"2","token":"client-token","application_id":"900","type":2,"guild_id":"10","channel_id":"100","data":{"id":"{{{play}}}","name":"play","type":1}}"""));

        JsonElement first = await DispatchAsync(socket, "INTERACTION_CREATE");
        Assert.Equal("client-token", first.GetProperty("d").GetProperty("token").GetString());

        SimpleDiscordNet.Entities.RawRestResponse botsToken = await CallAsync(rig, "POST", "/interactions/1/bot-token/callback", """{"type":5}""");
        SimpleDiscordNet.Entities.RawRestResponse clientsToken = await CallAsync(rig, "POST", "/interactions/2/client-token/callback", """{"type":5}""");
        Assert.Equal(403, botsToken.StatusCode);
        Assert.Equal(200, clientsToken.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route.Contains("bot-token", StringComparison.Ordinal));
        Assert.Contains(rig.Backend.Calls, c => c.Route == "/interactions/2/client-token/callback");
    }

    [Fact]
    public async Task A_resume_with_another_clients_key_is_refused_and_leaves_the_session_for_its_own_client()
    {
        await using HostRig rig = await HostRig.StartAsync();
        string otherKey = ServerHosting.NewClientKey();
        rig.Host.AddClient(otherKey, 20, "Other");
        (ClientWebSocket first, string session, long seq) = await LoginAsync(rig, rig.Key);
        using (first)
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
            await first.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", limit.Token);
        }
        await HostRig.WaitUntil(() => rig.Host.Clients.Single(c => c.Name == "Customer").ConnectedSessions == 0);
        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"missed"}"""));

        using ClientWebSocket wrong = await rig.ConnectAsync();
        await HostRig.SendAsync(wrong, $$$"""{"op":6,"d":{"token":"{{{otherKey}}}","session_id":"{{{session}}}","seq":{{{seq}}}}}""");
        Assert.False((await HostRig.ReceiveOpAsync(wrong, 9)).GetProperty("d").GetBoolean());
        Assert.Equal(0, rig.Host.Clients.Single(c => c.Name == "Other").ConnectedSessions);

        using ClientWebSocket right = await rig.ConnectAsync();
        await HostRig.SendAsync(right, $$$"""{"op":6,"d":{"token":"{{{rig.Key}}}","session_id":"{{{session}}}","seq":{{{seq}}}}}""");
        JsonElement missed = await DispatchAsync(right, "MESSAGE_CREATE");
        JsonElement resumed = await DispatchAsync(right, "RESUMED");
        Assert.Equal("missed", Content(missed));
        Assert.Equal(seq + 1, missed.GetProperty("s").GetInt64());
        Assert.Equal(seq + 2, resumed.GetProperty("s").GetInt64());
    }

    [Fact]
    public async Task Removing_a_client_closes_its_gateway_with_4004_and_takes_its_commands_out_of_the_server()
    {
        await using HostRig rig = await HostRig.StartAsync();
        (_, ulong play) = await CommandsAsync(rig);
        (ClientWebSocket socket, _, _) = await LoginAsync(rig, rig.Key);
        using ClientWebSocket closedAtEnd = socket;
        Assert.True(rig.Host.IsClientInteraction(Guild, 2, play, null));

        Assert.True(rig.Host.RemoveClient(rig.Key));

        Assert.Equal((WebSocketCloseStatus)4004, await HostRig.ReceiveCloseAsync(socket));
        Assert.False(rig.Host.HasClients(Guild));
        Assert.False(rig.Host.IsClientInteraction(Guild, 2, play, null)); // the bot handles it now
        await HostRig.WaitUntil(() => !rig.Backend.Commands.IsClientCommand(Guild, play));
        await rig.Backend.Commands.SyncAsync(Guild, force: true, CancellationToken.None);
        Assert.Equal(0, Count(rig.Backend.LastCommandList, "play"));
        Assert.Equal(1, Count(rig.Backend.LastCommandList, "status"));
    }

    [Fact]
    public async Task A_second_client_in_one_server_is_refused_and_the_first_keeps_its_events_and_commands()
    {
        // One client per server (owner decision, 2026-12-05): a second client for the server is refused
        await using HostRig rig = await HostRig.StartAsync();
        string secondKey = ServerHosting.NewClientKey();
        Assert.Equal("guildId", Assert.Throws<ArgumentException>(() => rig.Host.AddClient(secondKey, Guild, "Second")).ParamName);
        (_, ulong play) = await CommandsAsync(rig);
        (ClientWebSocket first, _, _) = await LoginAsync(rig, rig.Key);
        using ClientWebSocket a = first;

        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"mine"}"""));
        Assert.Equal("mine", Content(await DispatchAsync(first, "MESSAGE_CREATE")));
        Assert.Single(rig.Host.Clients, c => c.GuildId == Guild);
        Assert.True(rig.Host.IsClientInteraction(Guild, 2, play, null)); // still the client's command
        await rig.Backend.Commands.SyncAsync(Guild, force: true, CancellationToken.None);
        Assert.True(rig.Backend.Commands.IsClientCommand(Guild, play));
        Assert.Equal(1, Count(rig.Backend.LastCommandList, "play"));
    }

    [Theory]
    [InlineData("%2e%2e")]
    [InlineData("%2E%2E")]
    [InlineData(".%2e")]
    [InlineData("%2e.")]
    [InlineData("%2e")]
    public async Task An_encoded_dot_segment_in_the_path_is_refused_over_real_http(string dots)
    {
        await using HostRig rig = await HostRig.StartAsync();
        int port = new Uri(rig.Host.RestAddress).Port;
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /api/v10/guilds/10/{dots}/{dots}/guilds/20/roles HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bot {rig.Key}\r\nConnection: close\r\n\r\n"));
        using StreamReader reader = new(stream, Encoding.ASCII);
        string? status = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.StartsWith("HTTP/1.1 400", status);
        Assert.Empty(rig.Backend.Calls);
    }

    [Fact]
    public void The_hosts_limits_are_checked_at_their_edges()
    {
        ServerHostingOptions plain = new() { ListenAddress = "http://127.0.0.1:9080/" };
        (Func<ServerHostingOptions, ServerHostingOptions> Bad, Func<ServerHostingOptions, ServerHostingOptions> Edge, string Name)[] limits =
        [
            (o => o with { ClientGatewayRequestsPerMinute = 0 }, o => o with { ClientGatewayRequestsPerMinute = 1 }, nameof(ServerHostingOptions.ClientGatewayRequestsPerMinute)),
            (o => o with { ClientLoginInterval = TimeSpan.FromMilliseconds(999) }, o => o with { ClientLoginInterval = TimeSpan.FromSeconds(1) }, nameof(ServerHostingOptions.ClientLoginInterval)),
            (o => o with { MaxConnections = 0 }, o => o with { MaxConnections = 1 }, nameof(ServerHostingOptions.MaxConnections)),
            (o => o with { ResumeWindow = TimeSpan.FromTicks(-1) }, o => o with { ResumeWindow = TimeSpan.Zero }, nameof(ServerHostingOptions.ResumeWindow)),
            (o => o with { ResumeBufferBytes = -1 }, o => o with { ResumeBufferBytes = 0 }, nameof(ServerHostingOptions.ResumeBufferBytes)),
            (o => o with { MaxWaitingBytes = 64 * 1024 - 1 }, o => o with { MaxWaitingBytes = 64 * 1024 }, nameof(ServerHostingOptions.MaxWaitingBytes)),
            (o => o with { HeartbeatInterval = TimeSpan.FromMilliseconds(999) }, o => o with { HeartbeatInterval = TimeSpan.FromSeconds(1) }, nameof(ServerHostingOptions.HeartbeatInterval)),
            (o => o with { MaxRequestBytes = 1023 }, o => o with { MaxRequestBytes = 1024 }, nameof(ServerHostingOptions.MaxRequestBytes)),
            (o => o with { ClaimWindow = TimeSpan.FromTicks(-1) }, o => o with { ClaimWindow = TimeSpan.Zero }, nameof(ServerHostingOptions.ClaimWindow)),
            (o => o with { ClaimWindow = TimeSpan.FromDays(1) + TimeSpan.FromTicks(1) }, o => o with { ClaimWindow = TimeSpan.FromDays(1) }, nameof(ServerHostingOptions.ClaimWindow)),
        ];

        plain.Validate();
        foreach ((Func<ServerHostingOptions, ServerHostingOptions> bad, Func<ServerHostingOptions, ServerHostingOptions> edge, string name) in limits)
        {
            ArgumentOutOfRangeException refused = Assert.Throws<ArgumentOutOfRangeException>(() => bad(plain).Validate());
            Assert.Equal(name, refused.ParamName);
            edge(plain).Validate(); // the edge itself is allowed
        }
    }

    [Fact]
    public async Task A_plain_call_with_a_body_over_the_limit_is_refused_with_413_and_one_under_it_goes_through()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { MaxRequestBytes = 1024 });
        using HttpClient http = rig.Http();
        using StringContent large = new($$"""{"content":"{{new string('x', 2000)}}"}""", Encoding.UTF8, "application/json");
        using StringContent small = new($$"""{"content":"{{new string('x', 900)}}"}""", Encoding.UTF8, "application/json");

        using HttpResponseMessage refused = await http.PostAsync($"{rig.Host.RestAddress}/channels/100/messages", large);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route == "/channels/100/messages");

        using HttpResponseMessage sent = await http.PostAsync($"{rig.Host.RestAddress}/channels/100/messages", small);
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Single(rig.Backend.Calls, c => c.Route == "/channels/100/messages");
    }

    [Fact]
    public async Task A_second_login_within_the_login_interval_gets_an_invalid_session()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { ClientLoginInterval = TimeSpan.FromMinutes(5) });
        (ClientWebSocket first, _, _) = await LoginAsync(rig, rig.Key);
        using ClientWebSocket closedAtEnd = first;

        using ClientWebSocket second = await rig.ConnectAsync();
        await IdentifyAsync(second, rig.Key);

        Assert.False((await HostRig.ReceiveOpAsync(second, 9)).GetProperty("d").GetBoolean());
        Assert.Equal(1, rig.Host.Clients.Single().ConnectedSessions);
    }

    [Fact]
    public async Task Connections_past_the_hosts_limit_are_closed()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { MaxConnections = 1 });
        (ClientWebSocket first, _, _) = await LoginAsync(rig, rig.Key); // the one allowed, held open
        using ClientWebSocket closedAtEnd = first;
        int port = new Uri(rig.Host.RestAddress).Port;
        // The first client's login already asked for /users/@me (to build its READY): only a new one would be wrong
        int before = rig.Backend.Calls.Count(c => c.Route == "/users/@me");

        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET /api/v10/users/@me HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bot {rig.Key}\r\n\r\n"));
        byte[] buffer = new byte[256];
        int read;
        try
        {
            read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (IOException)
        {
            read = 0; // reset rather than closed: refused either way
        }

        Assert.Equal(0, read);
        Assert.Equal(before, rig.Backend.Calls.Count(c => c.Route == "/users/@me")); // the refused connection's call never ran
    }
}
