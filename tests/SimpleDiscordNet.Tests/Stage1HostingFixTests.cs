using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Serialization;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Shared steps for the stage 1 hosting fixes.</summary>
internal static class Stage1
{
    /// <summary>A Discord ID (snowflake) made at a time, in Unix milliseconds.</summary>
    public static ulong IdAt(long unixMs) => (ulong)(unixMs - 1_420_070_400_000) << 22;

    public static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static int Port(ServerHosting host) => new Uri(host.RestAddress).Port;

    public static HttpClient Http(string key)
    {
        HttpClient http = LoopbackClients.Http();
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + key);
        return http;
    }

    public static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    /// <summary>How long the raw helpers wait to connect and to write before the test fails instead of hanging.</summary>
    private static readonly TimeSpan RawLimit = TimeSpan.FromSeconds(30);

    /// <summary>Sends raw bytes and reads what comes back until the server closes or goes quiet.</summary>
    public static async Task<string> RawAsync(int port, string request, TimeSpan? quiet = null)
    {
        using TcpClient tcp = new();
        using CancellationTokenSource limit = new(RawLimit); // a hang detector: the connect and the write can't wait for ever
        await tcp.ConnectAsync(IPAddress.Loopback, port, limit.Token);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.Latin1.GetBytes(request), limit.Token);
        return await ReadAllAsync(stream, quiet ?? TimeSpan.FromSeconds(3));
    }

    public static async Task<string> ReadAllAsync(Stream stream, TimeSpan quiet)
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

    /// <summary>
    /// What arrives until the other end closes the connection (or resets it); null if it is still open after
    /// <paramref name="limit"/>, so a test can tell a close from a quiet connection.
    /// </summary>
    public static async Task<string?> ReadUntilClosedAsync(Stream stream, TimeSpan limit)
    {
        StringBuilder text = new();
        byte[] buffer = new byte[8192];
        using CancellationTokenSource wait = new(limit);
        while (true)
        {
            int read;
            try { read = await stream.ReadAsync(buffer, wait.Token); }
            catch (OperationCanceledException) { return null; }
            catch (IOException) when (!wait.IsCancellationRequested) { return text.ToString(); } // reset: closed too
            catch (IOException) { return null; }
            if (read == 0) return text.ToString();
            text.Append(Encoding.Latin1.GetString(buffer, 0, read));
        }
    }

    /// <summary>
    /// Sends raw bytes and reads until the server closes the connection; null if it is still open after
    /// <paramref name="limit"/> (a hang detector, not a measurement), so a test can tell a close from a quiet connection.
    /// </summary>
    public static async Task<string?> RawUntilClosedAsync(int port, string request, TimeSpan limit)
    {
        using TcpClient tcp = new();
        using CancellationTokenSource connecting = new(RawLimit); // a hang detector: the connect and the write can't wait for ever
        await tcp.ConnectAsync(IPAddress.Loopback, port, connecting.Token);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.Latin1.GetBytes(request), connecting.Token);
        return await ReadUntilClosedAsync(stream, limit);
    }

    /// <summary>Waits until the host has worked out its clients' encryption IDs.</summary>
    public static Task CredentialsReadyAsync(ServerHosting host)
    {
        FieldInfo pending = typeof(ServerHosting).GetField("_pendingCredentials", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return HostRig.WaitUntil(() => (int)pending.GetValue(host)! == 0);
    }
}

// ----- S1-1, A-1, S1-3: the guard checks the route Discord gets, whatever the escapes or case -----

public sealed class Stage1RouteGuardTests
{
    private const ulong Own = 10, Other = 20;

    private static readonly HostRouteGuard Guard = new(
        () => 900,
        (_, channel, _) => ValueTask.FromResult<ulong?>(channel switch { 100 => Own, 200 => Other, _ => null }),
        (_, webhook, _, _) => ValueTask.FromResult<ulong?>(webhook == 300 ? Own : Other),
        (_, code, _) => ValueTask.FromResult<ulong?>(code == "mine" ? Own : Other),
        token => token == "own-token" ? Own : token == "other-token" ? Other : null);

    private static GuardResult Check(string method, string path, string body = "", string? type = null)
        => Guard.CheckAsync(Own, method, path, Encoding.UTF8.GetBytes(body), type, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    [Theory]
    [InlineData("POST", "/channels/100/fo%6Clowers")] // followers, escaped
    [InlineData("POST", "/channels/100/FOLLOWERS")]
    [InlineData("DELETE", "/guilds/10/%2e")] // /guilds/10 once the dot segment goes: deleting the server
    [InlineData("DELETE", "/guilds/10/%2E")]
    [InlineData("GET", "/guilds/10/%2e%2e/20")] // another server
    [InlineData("GET", "/guilds/10/members%2f..%2f..%2f20")]
    [InlineData("GET", "/guilds/10/members%5c20")]
    [InlineData("GET", "/guilds/10/members%00")]
    [InlineData("GET", "/guilds/10/%zz")]
    [InlineData("GET", "/guilds/10/a?b")]
    [InlineData("GET", "/guilds/10//members")]
    public void Escaped_or_odd_routes_that_change_what_Discord_reads_are_refused(string method, string path)
        => Assert.Equal(GuardOutcome.Deny, Check(method, path).Outcome);

    [Fact]
    public void An_escaped_messages_route_gets_its_body_checked()
    {
        const string reply = """{"content":"hi","message_reference":{"channel_id":"200","message_id":"1"}}""";
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/%6Dessages", reply, "application/json").Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/MESSAGES", reply, "application/json").Outcome);
    }

    [Fact]
    public void An_escaped_soundboard_route_gets_its_source_checked()
        => Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/send-soundboard-soun%64", """{"sound_id":"1","source_guild_id":"20"}""", "application/json").Outcome);

    [Fact]
    public void A_route_that_goes_on_is_the_canonical_one_that_was_checked()
    {
        GuardResult result = Check("GET", "/guilds/10/%6Dembers");
        Assert.Equal(GuardOutcome.Forward, result.Outcome);
        Assert.Equal("/guilds/10/members", result.Route);
    }

    // ----- S1-7: tokens in a route are hidden in logs, with or without /api/v10 -----

    [Theory]
    [InlineData("/api/v10/webhooks/900/tok-secret-1/messages/@original")]
    [InlineData("/webhooks/900/tok-secret-1")]
    [InlineData("/API/V10/interactions/5/tok-secret-1/callback")]
    [InlineData("/interactions/5/tok-secret-1/callback")]
    public void Logged_routes_hide_webhook_and_interaction_tokens(string path)
        => Assert.DoesNotContain("tok-secret-1", HostRouteGuard.ForLog(path), StringComparison.Ordinal);

    // ----- A-6 and S1 Minor: multipart part headers are written from what was read; name*0 is refused -----

    private static string Form(string disposition, string extraHeaders = "")
        => "--b\r\n" + disposition + "\r\n" + extraHeaders + "Content-Type: image/png\r\n\r\nPNG\r\n" +
           "--b\r\nContent-Disposition: form-data; name=\"payload_json\"\r\n\r\n{\"content\":\"hi\"}\r\n--b--\r\n";

    [Fact]
    public void A_file_part_is_written_again_with_only_the_headers_the_host_read()
    {
        string body = Form("Content-Disposition:   form-data ;name=\"files[0]\";filename=\"a.png\"; size=\"5\"", "X-Extra: yes\r\n");
        Assert.True(HostMultipart.TryRead(Encoding.Latin1.GetBytes(body), "multipart/form-data; boundary=b", out HostMultipart? form, out string? problem), problem);
        string written = Encoding.Latin1.GetString(form!.Write(null).Body);

        Assert.Contains("Content-Disposition: form-data; name=\"files[0]\"; filename=\"a.png\"\r\n", written, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Extra", written, StringComparison.Ordinal);
        Assert.DoesNotContain("size", written, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Content-Disposition: form-data; name=\"files[0]\"; name*0=\"payload_json\"; filename=\"a.png\"")]
    [InlineData("Content-Disposition: form-data; name=\"files[0]\"; filename*0*=UTF-8''a.png")]
    public void Name_continuations_are_refused(string disposition)
        => Assert.False(HostMultipart.TryRead(Encoding.Latin1.GetBytes(Form(disposition)), "multipart/form-data; boundary=b", out _, out _));
}

// ----- Hosting end to end: routes, bodies, sessions and logins -----

public sealed class Stage1HostingFixTests
{
    // ----- A-1, S1-3: the owner's scoped server is checked on the canonical route too -----

    [Fact]
    public async Task A_scoped_server_can_not_reach_another_server_with_escaped_dots()
    {
        await using HostRig rig = await HostRig.StartAsync();
        HostedServer server = rig.Host.Server(HostRig.Guild);

        RawRestResponse up = await server.SendAsync(HttpMethod.Get, "/guilds/10/%2e%2e/20");
        RawRestResponse delete = await server.SendAsync(HttpMethod.Delete, "/guilds/10/%2e");

        Assert.Equal(403, up.StatusCode);
        Assert.Equal(403, delete.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route.Contains("%2e", StringComparison.OrdinalIgnoreCase) || c.Method == "DELETE");
    }

    [Fact]
    public async Task A_network_client_sending_an_escaped_messages_route_gets_its_body_checked()
    {
        await using HostRig rig = await HostRig.StartAsync();
        const string body = """{"content":"hi","message_reference":{"channel_id":"200","message_id":"1"}}""";
        string reply = await Stage1.RawAsync(Stage1.Port(rig.Host),
            $"POST /api/v10/channels/100/%6Dessages HTTP/1.1\r\nHost: x\r\nAuthorization: Bot {rig.Key}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");

        Assert.StartsWith("HTTP/1.1 403", reply, StringComparison.Ordinal);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "POST");
    }

    // ----- A-9: a malformed chunked body is the client's error -----

    [Fact]
    public async Task A_malformed_chunked_body_gets_400()
    {
        await using HostRig rig = await HostRig.StartAsync();
        // No "Connection: close" asked for: the reply and the close are the host's own, and a connection that stayed open
        // (null) is told apart from one that closed
        string? reply = await Stage1.RawUntilClosedAsync(Stage1.Port(rig.Host),
            $"POST /api/v10/channels/100/messages HTTP/1.1\r\nHost: x\r\nAuthorization: Bot {rig.Key}\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\n{{}}\r\n0\r\n\r\n", TimeSpan.FromSeconds(30));

        Assert.NotNull(reply);
        Assert.StartsWith("HTTP/1.1 400", reply, StringComparison.Ordinal);
    }

    // ----- A-2: a login's READY and GUILD_CREATE go whatever their size -----

    [Fact]
    public void A_login_larger_than_the_waiting_limit_is_sent_without_closing()
    {
        using WebSocket socket = WebSocket.CreateFromStream(new MemoryStream(), new WebSocketCreationOptions { IsServer = true });
        using HostConnection connection = new(socket, 64 * 1024, 64 * 1024 * 1024, CancellationToken.None);
        HostSession session = new(new HostedClient("c", "h", 10), "s", 256 * 1024, 64 * 1024);
        byte[] ready = Encoding.UTF8.GetBytes($$"""{"v":10,"pad":"{{new string('r', 50 * 1024)}}"}""");
        byte[] guild = Encoding.UTF8.GetBytes($$"""{"id":"10","pad":"{{new string('g', 50 * 1024)}}"}""");

        // Nothing is read from the connection, so both wait together: over the limit
        Assert.True(session.Start(connection, ready, guild));

        object? closing = typeof(HostConnection).GetField("_closeWith", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(connection);
        Assert.Null(closing);
        Assert.False(connection.Token.IsCancellationRequested);
    }

    // ----- A-10: ResumeBufferBytes = 0 turns resuming off -----

    [Fact]
    public async Task With_no_resume_buffer_a_resume_is_refused()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { ResumeBufferBytes = 0 });
        string sessionId;
        long seq;
        using (ClientWebSocket socket = await rig.ConnectAsync())
        {
            await rig.IdentifyAsync(socket);
            JsonElement ready = await HostRig.ReceiveOpAsync(socket, 0);
            sessionId = ready.GetProperty("d").GetProperty("session_id").GetString()!;
            seq = (await HostRig.ReceiveOpAsync(socket, 0)).GetProperty("s").GetInt64(); // GUILD_CREATE, the newest
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", limit.Token);
        }
        await HostRig.WaitUntil(() => rig.Host.Clients.Single(c => c.GuildId == HostRig.Guild).ConnectedSessions == 0);

        using ClientWebSocket again = await rig.ConnectAsync();
        await HostRig.SendAsync(again, $$$"""{"op":6,"d":{"token":"{{{rig.Key}}}","session_id":"{{{sessionId}}}","seq":{{{seq}}}}}""");
        JsonElement invalid = await HostRig.ReceiveOpAsync(again, 9);
        Assert.False(invalid.GetProperty("d").GetBoolean());
    }

    // ----- A-7: a resume on a new connection doesn't report the client as gone -----

    [Fact]
    public async Task A_resume_that_replaces_a_connection_raises_no_disconnect()
    {
        await using HostRig rig = await HostRig.StartAsync();
        int disconnects = 0;
        rig.Host.ClientDisconnected += (_, _) => Interlocked.Increment(ref disconnects);

        using ClientWebSocket first = await rig.ConnectAsync();
        await rig.IdentifyAsync(first);
        JsonElement ready = await HostRig.ReceiveOpAsync(first, 0);
        string sessionId = ready.GetProperty("d").GetProperty("session_id").GetString()!;
        long seq = (await HostRig.ReceiveOpAsync(first, 0)).GetProperty("s").GetInt64();

        using ClientWebSocket second = await rig.ConnectAsync();
        await HostRig.SendAsync(second, $$$"""{"op":6,"d":{"token":"{{{rig.Key}}}","session_id":"{{{sessionId}}}","seq":{{{seq}}}}}""");
        await HostRig.ReceiveOpAsync(second, 0); // RESUMED
        Assert.NotNull(await HostRig.ReceiveCloseAsync(first)); // replaced
        // The first connection's end has run: the host stops tracking a connection last, after it decided on the event
        ICollection tracked = (ICollection)typeof(ServerHosting).GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Host)!;
        await HostRig.WaitUntil(() => tracked.Count == 1);

        Assert.Equal(0, Volatile.Read(ref disconnects));
        Assert.Equal(1, rig.Host.Clients.Single(c => c.GuildId == HostRig.Guild).ConnectedSessions);
    }

    // ----- S1-5, A-4: a connection that doesn't log in is closed -----

    [Fact]
    public async Task A_connection_that_only_heartbeats_without_logging_in_is_closed_with_4003()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { IdentifyTimeout = TimeSpan.FromSeconds(1) });
        using ClientWebSocket socket = await rig.ConnectAsync();
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");

        Assert.Equal((WebSocketCloseStatus)4003, await HostRig.ReceiveCloseAsync(socket));
    }

    // ----- S1 Minor: at most MaxSessionsPerClient sessions per client -----

    [Fact]
    public async Task A_client_keeps_at_most_eight_sessions_and_the_oldest_ends_first()
    {
        await using HostRig rig = await HostRig.StartAsync();
        HostedClient client = rig.Host.FindClient(rig.Key)!;
        List<HostSession> made = [];
        for (int i = 0; i < 9; i++) made.Add(rig.Host.NewSession(client)!);

        Assert.Equal(ServerHosting.MaxSessionsPerClient, client.Sessions.Count);
        Assert.False(client.Sessions.ContainsKey(made[0].Id));
        Assert.All(made.Skip(1), s => Assert.True(client.Sessions.ContainsKey(s.Id)));
    }

    // ----- S1-8: a server whose calls Discord keeps refusing is held back -----

    [Fact]
    public async Task Calls_from_a_server_with_too_many_refused_calls_are_held_back()
    {
        await using HostRig rig = await HostRig.StartAsync(o => o with { ClientInvalidRequestLimit = 3 });
        rig.Backend.Replies["GET /guilds/10/bans"] = (403, """{"message":"Missing Permissions","code":50013}""");
        using HttpClient http = Stage1.Http(rig.Key);
        string bans = rig.Host.RestAddress + "/guilds/10/bans";

        for (int i = 0; i < 3; i++)
        {
            using HttpResponseMessage refused = await http.GetAsync(bans);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        using HttpResponseMessage held = await http.GetAsync(bans);

        Assert.Equal(HttpStatusCode.TooManyRequests, held.StatusCode);
        Assert.Equal(3, rig.Backend.Calls.Count(c => c.Route == "/guilds/10/bans"));
    }

    // ----- S1-10: the bot's voice credentials reach a client only while it holds the voice connection -----

    [Fact]
    public async Task The_bots_voice_credentials_go_to_a_client_only_after_it_joins_voice()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0); // READY (the bot is user 500)
        await HostRig.ReceiveOpAsync(socket, 0); // GUILD_CREATE

        rig.Host.OnDispatch("VOICE_SERVER_UPDATE", Json.Parse("""{"guild_id":"10","token":"voice-secret","endpoint":"e"}"""));
        rig.Host.OnDispatch("VOICE_STATE_UPDATE", Json.Parse("""{"guild_id":"10","user_id":"500","channel_id":"100","session_id":"bot-voice-session"}"""));
        rig.Host.OnDispatch("VOICE_STATE_UPDATE", Json.Parse("""{"guild_id":"10","user_id":"77","channel_id":"100","session_id":"member"}"""));
        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"marker"}"""));
        JsonElement first = await HostRig.ReceiveOpAsync(socket, 0);
        JsonElement second = await HostRig.ReceiveOpAsync(socket, 0);
        Assert.Equal("77", first.GetProperty("d").GetProperty("user_id").GetString()); // another member's state still goes
        Assert.Equal("MESSAGE_CREATE", second.GetProperty("t").GetString());

        // The client joins voice: the connection is now its own
        await HostRig.SendAsync(socket, """{"op":4,"d":{"guild_id":"10","channel_id":"100","self_mute":false,"self_deaf":false}}""");
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Any(s => s.Op == 4));
        rig.Host.OnDispatch("VOICE_SERVER_UPDATE", Json.Parse("""{"guild_id":"10","token":"voice-secret","endpoint":"e"}"""));
        Assert.Equal("VOICE_SERVER_UPDATE", (await HostRig.ReceiveOpAsync(socket, 0)).GetProperty("t").GetString());
    }

    // ----- A-8: a certificate on an http address is refused before anything is written -----

    [Fact]
    public void Certificate_settings_on_an_http_address_are_refused_by_the_options()
    {
        // A path in the temp folder, so a wrong result would write there and not in the test's working folder
        string neverWritten = Path.Combine(Path.GetTempPath(), $"never-written-{Guid.NewGuid():N}.pfx");
        Assert.Throws<ArgumentException>(() => new ServerHosting(
            new ServerHostingOptions { ListenAddress = "http://127.0.0.1:9/", SelfSignedCertificatePath = neverWritten }, new FakeHostBackend(), new NativeLogger(LogLevel.Warning)));
        Assert.Throws<ArgumentException>(() => new ServerHosting(
            new ServerHostingOptions { ListenAddress = "http://127.0.0.1:9/", CertificatePath = "never-read.pem" }, new FakeHostBackend(), new NativeLogger(LogLevel.Warning)));
        Assert.False(File.Exists(neverWritten));
    }
}

// ----- S1-2, S2-F2, S1-5, S2-F3: bodies and connections can't be used to fill the server -----

// Alone (that collection runs nothing beside it), so the process-wide allocation count isn't other tests' work
// IAsyncLifetime, not IAsyncDisposable: xunit 2 calls only IAsyncLifetime.DisposeAsync (and Dispose) on a test class
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage1WebServerFixTests : IAsyncLifetime
{
    private WebServer? _server;

    private int Start(WebServerLimits limits, int maxBody = 32 * 1024 * 1024, NativeLogger? logger = null)
    {
        _server = new WebServer("http://127.0.0.1:0/", null, async (request, _) =>
        {
            byte[]? body = await request.ReadBodyAsync(maxBody);
            await request.RespondAsync(body is null ? 413 : 200, Encoding.UTF8.GetBytes((body?.Length ?? -1).ToString()), "text/plain");
        }, logger, limits);
        _server.Start();
        return _server.Port;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
    }

    [Fact]
    public async Task A_declared_length_is_not_allocated_before_the_data_arrives()
    {
        int port = Start(new WebServerLimits());
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = tcp.GetStream();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await stream.WriteAsync(Encoding.Latin1.GetBytes("POST /x HTTP/1.1\r\nHost: x\r\nContent-Length: 25000000\r\n\r\n0123456789"));
        await HostRig.WaitUntil(() => _server!.BodyBytesInFlight > 0);
        await Task.Delay(200);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.True(allocated < 8 * 1024 * 1024, $"{allocated} bytes allocated for 10 bytes of a 25 MB body");
        Assert.True(_server!.BodyBytesInFlight <= 64 * 1024);
    }

    [Fact]
    public async Task A_body_that_arrives_too_slowly_is_cut_off()
    {
        ConcurrentQueue<LogMessage> logs = new();
        int port = Start(new WebServerLimits { BodyGrace = TimeSpan.FromMilliseconds(300), MinBodyBytesPerSecond = 1000 }, logger: new NativeLogger(LogLevel.Debug, logs.Enqueue));
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.Latin1.GetBytes("POST /x HTTP/1.1\r\nHost: x\r\nContent-Length: 100000\r\n\r\n"));
        DateTime started = DateTime.UtcNow;
        bool closed = false;
        // A byte every 100 ms: 10 bytes a second, far under the minimum
        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(10))
        {
            try
            {
                await stream.WriteAsync("x"u8.ToArray());
            }
            catch (IOException)
            {
                closed = true;
                break;
            }
            if (tcp.Client.Poll(0, SelectMode.SelectRead) && tcp.Available == 0) { closed = true; break; }
            await Task.Delay(100);
        }

        // No upper bound on the time: the 10 s of the loop is only a hang detector. The only limit that can cut this body inside
        // 10 s is the rate rule (a transfer limit is 30 s), so a close at all shows it, however slowly the machine ran
        Assert.True(closed);
        // And the server says it was the rate rule that ended the body (a close for another reason would log something else)
        await HostRig.WaitUntil(() => logs.Any(l => l.Message.Contains("arrived too slowly", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Bodies_over_the_servers_budget_get_503()
    {
        int port = Start(new WebServerLimits { MaxBodyBytesInFlight = 64 * 1024 });
        string body = new('x', 200_000);
        string reply = await Stage1.RawAsync(port, $"POST /x HTTP/1.1\r\nHost: x\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");

        Assert.StartsWith("HTTP/1.1 503", reply, StringComparison.Ordinal);
        await HostRig.WaitUntil(() => _server!.BodyBytesInFlight == 0);
    }

    [Fact]
    public async Task Connections_over_the_per_address_limit_are_closed()
    {
        int port = Start(new WebServerLimits { MaxConnectionsPerAddress = 2 });
        using TcpClient first = new(), second = new(), third = new();
        await first.ConnectAsync(IPAddress.Loopback, port);
        await second.ConnectAsync(IPAddress.Loopback, port);
        await HostRig.WaitUntil(() => _server!.ConnectionsFrom(IPAddress.Loopback) == 2);
        await third.ConnectAsync(IPAddress.Loopback, port);

        // Closed by the server, not just quiet: null would mean it is still open
        string? refused = await Stage1.ReadUntilClosedAsync(third.GetStream(), TimeSpan.FromSeconds(30));
        Assert.Equal(2, _server!.ConnectionsFrom(IPAddress.Loopback));

        // One leaves, and another may come
        first.Dispose();
        await HostRig.WaitUntil(() => _server!.ConnectionsFrom(IPAddress.Loopback) == 1);
        string answered = await Stage1.RawAsync(port, "GET /x HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.Equal("", refused);
        Assert.StartsWith("HTTP/1.1 200", answered, StringComparison.Ordinal);
    }
}

// ----- S1-4 and S1 Minor: the encrypted client trusts only what the host signed -----

public sealed class Stage1EncryptionFixTests
{
    /// <summary>Changes what the client gets back from the call route, as something on the way could.</summary>
    private sealed class Forger(Func<HttpResponseMessage, HttpResponseMessage?> forge, bool send) : DelegatingHandler(LoopbackClients.Handler())
    {
        public int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith(HostEncryption.CallRoute, StringComparison.Ordinal))
                return await base.SendAsync(request, cancellationToken);
            int call = Interlocked.Increment(ref Calls);
            HttpResponseMessage real = send || call > 1 ? await base.SendAsync(request, cancellationToken) : new HttpResponseMessage(HttpStatusCode.OK);
            if (call > 1) return real;
            HttpResponseMessage? forged = forge(real);
            if (forged is null) return real;
            real.Dispose();
            return forged;
        }
    }

    private static HttpClient Client(PlainHost rig, DelegatingHandler inner)
    {
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rig.Host.RestAddress, null)!;
        HttpClient http = new(HostEncryptionClient.Handler(encryption, inner));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + rig.Key);
        return http;
    }

    [Fact]
    public async Task An_unsigned_success_status_on_the_call_route_is_not_taken_as_the_answer()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        await Stage1.CredentialsReadyAsync(rig.Host);
        Forger forger = new(_ => new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"id":"1"}""") }, send: false);
        using HttpClient http = Client(rig, forger);

        await Assert.ThrowsAsync<HttpRequestException>(() => http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody("""{"content":"hi"}""")));
    }

    [Fact]
    public async Task An_unsigned_session_refusal_does_not_send_the_call_again()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        await Stage1.CredentialsReadyAsync(rig.Host);
        Forger forger = new(_ =>
        {
            HttpResponseMessage refusal = new(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
            refusal.Headers.TryAddWithoutValidation(HostEncryption.ErrorHeader, "session");
            return refusal;
        }, send: true); // the call reached the host and ran; the answer is replaced on the way back
        using HttpClient http = Client(rig, forger);

        await Assert.ThrowsAsync<HttpRequestException>(() => http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody("""{"content":"hi"}""")));
        Assert.Single(rig.Backend.Calls, c => c.Method == "POST" && c.Route == "/channels/100/messages");
    }

    [Fact]
    public async Task A_signed_session_refusal_from_the_host_still_renews_and_sends_once_more()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        await Stage1.CredentialsReadyAsync(rig.Host);
        Forger forger = new(_ => null, send: true);
        using HttpClient http = Client(rig, forger);
        using (HttpResponseMessage first = await http.GetAsync(rig.Host.RestAddress + "/channels/100"))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        rig.Host.Encryption.Clear(); // as a restart does: the host refuses the session, signed
        using HttpResponseMessage reply = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody("""{"content":"hi"}"""));

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Single(rig.Backend.Calls, c => c.Method == "POST" && c.Route == "/channels/100/messages");
    }

    /// <summary>A socket that keeps handing out parts of one message that never ends.</summary>
    private sealed class FloodWebSocket : WebSocket
    {
        public long Delivered;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (Delivered > 64L * 1024 * 1024) return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "done"));
            int count = Math.Min(buffer.Count, 64 * 1024);
            buffer.AsSpan(0, count).Fill(0x41);
            Delivered += count;
            return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Binary, false));
        }
    }

    /// <summary>Hands out the given messages, as much of each as the reader's buffer takes.</summary>
    private sealed class QueueWebSocket(IEnumerable<byte[]> messages) : WebSocket
    {
        private readonly Queue<byte[]> _messages = new(messages);
        private int _offset;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!_messages.TryPeek(out byte[]? next)) return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "done"));
            int count = Math.Min(buffer.Count, next.Length - _offset);
            next.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            bool end = _offset == next.Length;
            if (end)
            {
                _messages.Dequeue();
                _offset = 0;
            }
            return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Binary, end));
        }
    }

    [Fact]
    public async Task A_large_message_goes_in_chunks_and_arrives_whole()
    {
        byte[] key1 = RandomNumberGenerator.GetBytes(32), key2 = RandomNumberGenerator.GetBytes(32);
        ScriptedWebSocket wire = new();
        using EncryptedWebSocket sender = new(wire, (byte[])key1.Clone(), (byte[])key2.Clone(), 1024 * 1024);
        byte[] message = RandomNumberGenerator.GetBytes(200 * 1024);
        await sender.SendAsync(message, WebSocketMessageType.Text, true, CancellationToken.None);

        Assert.True(wire.Sent.Count >= 4);
        Assert.All(wire.Sent, frame => Assert.True(frame.Data.Length <= 64 * 1024 + 64));

        using EncryptedWebSocket receiver = new(new QueueWebSocket(wire.Sent.Select(f => f.Data)), (byte[])key2.Clone(), (byte[])key1.Clone(), 1024 * 1024);
        using MemoryStream received = new();
        byte[] buffer = new byte[10_000];
        ValueWebSocketReceiveResult part;
        do
        {
            part = await receiver.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
            Assert.Equal(WebSocketMessageType.Text, part.MessageType);
            received.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        Assert.Equal(message, received.ToArray());
    }

    [Fact]
    public async Task An_endless_unchecked_frame_is_refused_after_one_chunk()
    {
        FloodWebSocket flood = new();
        using EncryptedWebSocket receiver = new(flood, RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), 128 * 1024 * 1024);

        await Assert.ThrowsAsync<WebSocketException>(() => receiver.ReceiveAsync(new byte[1024].AsMemory(), CancellationToken.None).AsTask());
        Assert.True(flood.Delivered <= 256 * 1024, $"{flood.Delivered} bytes read before the frame was refused");
    }
}

// ----- S4-F2, S1-6: clicks go by who made the message; the bot's IDs can't be sent by a client -----

public sealed class Stage1ClickRoutingTests
{
    private static string Buttons(string customId)
        => $$"""{"content":"hi","components":[{"type":1,"components":[{"type":2,"style":1,"label":"go","custom_id":"{{customId}}"}]}]}""";

    private static JsonElement Click(ulong interaction, ulong message, string customId, ulong answered = 0)
    {
        string metadata = answered == 0 ? "" : $$$""","interaction_metadata":{"id":"{{{answered}}}","type":2}""";
        return Json.Parse($$$"""
            {"id":"{{{interaction}}}","type":3,"guild_id":"10","channel_id":"100","token":"t{{{interaction}}}","application_id":"900",
             "data":{"custom_id":"{{{customId}}}","component_type":2},
             "message":{"id":"{{{message}}}","channel_id":"100"{{{metadata}}}}}
            """);
    }

    [Fact]
    public async Task A_client_can_not_send_a_button_ID_the_bot_handles()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.OwnerComponents.Add("bot-button");
        using HttpClient http = Stage1.Http(rig.Key);
        string messages = rig.Host.RestAddress + "/channels/100/messages";

        using HttpResponseMessage json = await http.PostAsync(messages, Stage1.JsonBody(Buttons("bot-button")));
        using MultipartFormDataContent form = new("b");
        form.Add(new StringContent(Buttons("bot-button"), Encoding.UTF8), "payload_json");
        using HttpResponseMessage multipart = await http.PostAsync(messages, form);
        using HttpResponseMessage modal = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages",
            Stage1.JsonBody("""{"content":"x","components":[{"type":1,"components":[{"type":3,"custom_id":"bot-button","options":[]}]}]}"""));
        using HttpResponseMessage own = await http.PostAsync(messages, Stage1.JsonBody(Buttons("client-button")));

        Assert.Equal(HttpStatusCode.Forbidden, json.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, multipart.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, modal.StatusCode);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Single(rig.Backend.Calls, c => c.Method == "POST");

        // The owner's own code for the server may use the bot's IDs
        RawRestResponse scoped = await rig.Host.Server(HostRig.Guild).SendAsync(HttpMethod.Post, "/channels/100/messages", Encoding.UTF8.GetBytes(Buttons("bot-button")));
        Assert.Equal(200, scoped.StatusCode);
    }

    [Fact]
    public async Task A_click_on_a_message_the_client_made_goes_to_the_client_even_if_the_bot_handles_the_ID()
    {
        await using HostRig rig = await HostRig.StartAsync();
        ulong message = Stage1.IdAt(Stage1.NowMs + 120_000);
        rig.Backend.Replies["POST /channels/100/messages"] = (200, $$"""{"id":"{{message}}","channel_id":"100","content":"hi"}""");
        using HttpClient http = Stage1.Http(rig.Key);
        using (HttpResponseMessage made = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody(Buttons("shared-id"))))
            Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        rig.Backend.OwnerComponents.Add("shared-id"); // the bot handles the ID too (added later)

        ulong click = Stage1.IdAt(Stage1.NowMs + 130_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(click, message, "shared-id"));

        Assert.True(rig.Host.IsClientInteraction(HostRig.Guild, click.ToString(), 3, 0, "shared-id"));
    }

    [Fact]
    public async Task A_click_on_the_bots_own_message_goes_to_the_bot_even_if_the_bot_has_no_handler_for_the_ID()
    {
        await using HostRig rig = await HostRig.StartAsync();
        // Made after the host started and not by a client: the bot's own (the record covers it)
        ulong message = Stage1.IdAt(Stage1.NowMs + 120_000);
        ulong click = Stage1.IdAt(Stage1.NowMs + 130_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(click, message, "raw-event-button"));

        Assert.False(rig.Host.IsClientInteraction(HostRig.Guild, click.ToString(), 3, 0, "raw-event-button"));
    }

    [Fact]
    public async Task A_click_on_a_reply_to_a_clients_interaction_goes_to_the_client()
    {
        await using HostRig rig = await HostRig.StartAsync();
        ulong clientMessage = Stage1.IdAt(Stage1.NowMs + 100_000);
        rig.Backend.Replies["POST /channels/100/messages"] = (200, $$"""{"id":"{{clientMessage}}","channel_id":"100"}""");
        using HttpClient http = Stage1.Http(rig.Key);
        using (await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody(Buttons("first")))) { }
        rig.Backend.OwnerComponents.Add("bot-id");

        // A click passed to the client: its interaction is the client's
        ulong first = Stage1.IdAt(Stage1.NowMs + 110_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(first, clientMessage, "first"));
        Assert.True(rig.Host.IsClientInteraction(HostRig.Guild, first.ToString(), 3, 0, "first"));

        // The client's reply to it, seen as an event, then a click on that reply
        ulong reply = Stage1.IdAt(Stage1.NowMs + 120_000);
        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse($$$"""{"id":"{{{reply}}}","guild_id":"10","channel_id":"100","interaction_metadata":{"id":"{{{first}}}","type":3}}"""));
        ulong second = Stage1.IdAt(Stage1.NowMs + 130_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(second, reply, "bot-id"));
        Assert.True(rig.Host.IsClientInteraction(HostRig.Guild, second.ToString(), 3, 0, "bot-id"));

        // And straight from the click's message.interaction_metadata, for a reply the host didn't see
        ulong unseen = Stage1.IdAt(Stage1.NowMs + 140_000);
        ulong third = Stage1.IdAt(Stage1.NowMs + 150_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(third, unseen, "bot-id", answered: first));
        Assert.True(rig.Host.IsClientInteraction(HostRig.Guild, third.ToString(), 3, 0, "bot-id"));
    }

    [Fact]
    public async Task A_click_on_a_message_from_before_the_host_started_goes_by_its_ID()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.OwnerComponents.Add("bot-id");
        ulong old = Stage1.IdAt(Stage1.NowMs - 3_600_000);
        ulong botClick = Stage1.IdAt(Stage1.NowMs + 100_000), clientClick = Stage1.IdAt(Stage1.NowMs + 110_000);

        rig.Host.OnDispatch("INTERACTION_CREATE", Click(botClick, old, "bot-id"));
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(clientClick, old, "anything-else"));

        Assert.False(rig.Host.IsClientInteraction(HostRig.Guild, botClick.ToString(), 3, 0, "bot-id"));
        Assert.True(rig.Host.IsClientInteraction(HostRig.Guild, clientClick.ToString(), 3, 0, "anything-else"));
    }

    [Fact]
    public async Task The_bot_and_the_host_agree_on_a_click_the_host_routed()
    {
        await using HostRig rig = await HostRig.StartAsync();
        ulong message = Stage1.IdAt(Stage1.NowMs + 120_000);
        ulong click = Stage1.IdAt(Stage1.NowMs + 130_000);
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);

        rig.Host.OnDispatch("INTERACTION_CREATE", Click(click, message, "raw-event-button"));
        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"marker"}"""));

        // The ID alone says client (the bot has no handler for it); the host decided bot, and the bot asks by ID
        Assert.True(rig.Host.IsClientInteraction(HostRig.Guild, 3, 0, "raw-event-button"));
        Assert.False(rig.Host.IsClientInteraction(HostRig.Guild, click.ToString(), 3, 0, "raw-event-button"));
        Assert.Equal("MESSAGE_CREATE", (await HostRig.ReceiveOpAsync(socket, 0)).GetProperty("t").GetString()); // the click wasn't passed on
    }
}

// ----- The owner a client is told of, and the application emojis a client sees -----

public sealed class Stage1OwnerAndEmojiTests
{
    private const string Application = """{"id":"900","name":"App","flags":0,"verify_key":"k","owner":{"id":"1","username":"real-owner"},"team":{"id":"77","owner_user_id":"1","members":[]}}""";

    private static async Task<JsonElement> ApplicationAsync(HostRig rig, string key, string route = "/applications/@me")
    {
        using HttpClient http = Stage1.Http(key);
        using HttpResponseMessage reply = await http.GetAsync(rig.Host.RestAddress + route);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return Json.Parse(await reply.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Without_an_owner_set_the_application_has_no_owner_and_no_team()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.Replies["GET /applications/@me"] = (200, Application);

        JsonElement app = await ApplicationAsync(rig, rig.Key);
        JsonElement oauth = await ApplicationAsync(rig, rig.Key, "/oauth2/applications/@me");

        Assert.False(app.TryGetProperty("owner", out _));
        Assert.False(app.TryGetProperty("team", out _));
        Assert.False(oauth.TryGetProperty("owner", out _));
        Assert.DoesNotContain("real-owner", app.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("900", app.GetProperty("id").GetString());
    }

    [Fact]
    public async Task With_an_owner_set_the_client_is_told_of_that_user()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.Replies["GET /applications/@me"] = (200, Application);
        rig.Backend.Replies["GET /users/42"] = (200, """{"id":"42","username":"customer","discriminator":"0"}""");
        string key = ServerHosting.NewClientKey();
        Assert.True(rig.Host.RemoveClient(rig.Key)); // one client per server
        rig.Host.AddClient(key, HostRig.Guild, "Owned", new HostedClientOwner(42));

        JsonElement app = await ApplicationAsync(rig, key);
        await ApplicationAsync(rig, key, "/oauth2/applications/@me");

        Assert.Equal("42", app.GetProperty("owner").GetProperty("id").GetString());
        Assert.Equal("customer", app.GetProperty("owner").GetProperty("username").GetString());
        Assert.False(app.TryGetProperty("team", out _));
        Assert.Single(rig.Backend.Calls, c => c.Route == "/users/42"); // looked up once
        ApplicationInfo read = JsonSerializer.Deserialize(app.GetRawText(), DiscordJsonContext.Default.ApplicationInfo)!;
        Assert.Equal(42UL, read.Owner!.Id);
    }

    [Fact]
    public async Task With_team_members_set_the_client_reads_them_as_a_team()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Backend.Replies["GET /applications/@me"] = (200, Application);
        rig.Backend.Replies["GET /users/42"] = (200, """{"id":"42","username":"customer"}""");
        rig.Backend.Replies["GET /users/43"] = (404, """{"message":"Unknown User","code":10013}""");
        string key = ServerHosting.NewClientKey();
        Assert.True(rig.Host.RemoveClient(rig.Key)); // one client per server
        rig.Host.AddClient(key, HostRig.Guild, "Team", new HostedClientOwner(42, [43, 44]));

        JsonElement app = await ApplicationAsync(rig, key);

        JsonElement team = app.GetProperty("team");
        Assert.Equal("42", team.GetProperty("owner_user_id").GetString());
        Assert.Equal(["42", "43", "44"], team.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("user").GetProperty("id").GetString()!).ToArray());
        Assert.Equal("{\"id\":\"43\"}", team.GetProperty("members")[1].GetProperty("user").GetRawText()); // a failed lookup: just the ID
        Assert.DoesNotContain("real-owner", app.GetRawText(), StringComparison.Ordinal);

        // Read as this library's owner check reads it: the team's owner and every member that isn't read-only
        ApplicationInfo read = JsonSerializer.Deserialize(app.GetRawText(), DiscordJsonContext.Default.ApplicationInfo)!;
        Assert.Equal(42UL, read.Team!.Owner_User_Id);
        Assert.Equal([42UL, 43UL, 44UL], read.Team.Members.Where(m => m.Role != "read_only").Select(m => m.User.Id).ToArray());
    }

    // ----- Application emojis -----

    private const string Emojis = """
        {"items":[
          {"id":"1001","name":"general","animated":false},
          {"id":"1002","name":"assigned","animated":false},
          {"id":"1003","name":"c1_party","animated":false},
          {"id":"1004","name":"c2_cake","animated":false},
          {"id":"1005","name":"owners_secret","animated":false}]}
        """;

    private static async Task<(HostRig Rig, string A, string B)> EmojiRigAsync(int maxUploadsA = 10)
    {
        HostRig rig = await HostRig.StartAsync(o => o with { SharedEmojiIds = [1001] });
        try
        {
            rig.Backend.Replies["GET /applications/900/emojis"] = (200, Emojis);
            rig.Backend.Replies["POST /applications/900/emojis"] = (201, """{"id":"1006","name":"made"}""");
            string a = ServerHosting.NewClientKey(), b = ServerHosting.NewClientKey();
            // One client per server: A and B each have their own (application emojis aren't tied to a server)
            rig.Host.AddClient(a, HostRig.Guild + 1, "A", emojis: new HostedClientEmojis("c1", [1002], maxUploadsA));
            rig.Host.AddClient(b, HostRig.Guild + 2, "B", emojis: new HostedClientEmojis("c2"));
            return (rig, a, b);
        }
        catch
        {
            await rig.DisposeAsync(); // the caller never gets it to stop
            throw;
        }
    }

    private static async Task<string[]> ListAsync(HostRig rig, string key)
    {
        using HttpClient http = Stage1.Http(key);
        string text = await http.GetStringAsync(rig.Host.RestAddress + "/applications/900/emojis");
        return Json.Parse(text).GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
    }

    [Fact]
    public async Task A_client_sees_the_shared_emojis_its_assigned_ones_and_its_own_uploads()
    {
        (HostRig rig, string a, string b) = await EmojiRigAsync();
        await using (rig)
        {
            Assert.Equal(["1001", "1002", "1003"], await ListAsync(rig, a));
            Assert.Equal(["1001", "1004"], await ListAsync(rig, b));
            Assert.Equal(["1001"], await ListAsync(rig, rig.Key)); // no prefix, nothing assigned

            using HttpClient http = Stage1.Http(a);
            using HttpResponseMessage own = await http.GetAsync(rig.Host.RestAddress + "/applications/900/emojis/1003");
            using HttpResponseMessage owners = await http.GetAsync(rig.Host.RestAddress + "/applications/900/emojis/1005");
            using HttpResponseMessage others = await http.GetAsync(rig.Host.RestAddress + "/applications/900/emojis/1004");
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, owners.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, others.StatusCode);
            Assert.Single(rig.Backend.Calls, c => c.Route == "/applications/900/emojis"); // one copy for every client
        }
    }

    [Fact]
    public async Task An_upload_is_named_with_the_clients_prefix_and_a_name_that_does_not_fit_is_refused()
    {
        (HostRig rig, _, string b) = await EmojiRigAsync();
        await using (rig)
        {
            using HttpClient http = Stage1.Http(b);
            string route = rig.Host.RestAddress + "/applications/900/emojis";
            using HttpClient withoutPrefix = Stage1.Http(rig.Key);
            using HttpResponseMessage made = await http.PostAsync(route, Stage1.JsonBody("""{"name":"wave","image":"data:image/png;base64,AAAA","roles":["1"]}"""));
            using HttpResponseMessage tooLong = await http.PostAsync(route, Stage1.JsonBody($$"""{"name":"{{new string('a', 30)}}","image":"data:image/png;base64,AAAA"}"""));
            using HttpResponseMessage badName = await http.PostAsync(route, Stage1.JsonBody("""{"name":"wa-ve","image":"data:image/png;base64,AAAA"}"""));
            using HttpResponseMessage noPrefix = await withoutPrefix.PostAsync(route, Stage1.JsonBody("""{"name":"wave","image":"data:image/png;base64,AAAA"}"""));

            Assert.Equal(HttpStatusCode.Created, made.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, badName.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, noPrefix.StatusCode);
            (string _, byte[] body, string? _) = Assert.Single(rig.Backend.Bodies, x => x.Route == "/applications/900/emojis");
            Assert.Equal("""{"name":"c2_wave","image":"data:image/png;base64,AAAA"}""", Encoding.UTF8.GetString(body));
        }
    }

    [Fact]
    public async Task Uploads_stop_at_the_clients_cap()
    {
        (HostRig rig, string a, _) = await EmojiRigAsync(maxUploadsA: 1); // A already has c1_party
        await using (rig)
        {
            using HttpClient http = Stage1.Http(a);
            using HttpResponseMessage reply = await http.PostAsync(rig.Host.RestAddress + "/applications/900/emojis", Stage1.JsonBody("""{"name":"more","image":"data:image/png;base64,AAAA"}"""));

            Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
            Assert.Equal(30008, Json.Parse(await reply.Content.ReadAsStringAsync()).GetProperty("code").GetInt32());
            Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "POST");
        }
    }

    [Fact]
    public async Task A_client_changes_and_deletes_only_its_own_uploads()
    {
        (HostRig rig, string a, _) = await EmojiRigAsync();
        await using (rig)
        {
            using HttpClient http = Stage1.Http(a);
            string route = rig.Host.RestAddress + "/applications/900/emojis/";
            using HttpResponseMessage others = await http.PatchAsync(route + "1004", Stage1.JsonBody("""{"name":"mine"}"""));
            using HttpResponseMessage assigned = await http.PatchAsync(route + "1002", Stage1.JsonBody("""{"name":"mine"}"""));
            using HttpResponseMessage shared = await http.DeleteAsync(route + "1001");
            using HttpResponseMessage othersDelete = await http.DeleteAsync(route + "1004");
            using HttpResponseMessage rename = await http.PatchAsync(route + "1003", Stage1.JsonBody("""{"name":"fiesta"}"""));
            using HttpResponseMessage delete = await http.DeleteAsync(route + "1003");

            Assert.Equal(HttpStatusCode.NotFound, others.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, assigned.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, shared.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, othersDelete.StatusCode);
            Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
            Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
            Assert.Equal(["PATCH /applications/900/emojis/1003", "DELETE /applications/900/emojis/1003"],
                rig.Backend.Calls.Where(c => c.Method is "PATCH" or "DELETE").Select(c => $"{c.Method} {c.Route}").ToArray());
            (string _, byte[] body, string? _) = Assert.Single(rig.Backend.Bodies, x => x.Route == "/applications/900/emojis/1003");
            Assert.Equal("""{"name":"c1_fiesta"}""", Encoding.UTF8.GetString(body));
        }
    }

    [Fact]
    public async Task Two_clients_can_not_share_an_emoji_prefix()
    {
        await using HostRig rig = await HostRig.StartAsync();
        rig.Host.AddClient(ServerHosting.NewClientKey(), HostRig.Guild + 1, "A", emojis: new HostedClientEmojis("c1"));

        // In another server, so it is the prefix that is refused (one client per server)
        Assert.Equal("emojis", Assert.Throws<ArgumentException>(() => rig.Host.AddClient(ServerHosting.NewClientKey(), HostRig.Guild + 2, "B", emojis: new HostedClientEmojis("C1"))).ParamName);
        Assert.Throws<ArgumentException>(() => new HostedClientEmojis("c_1").Validate());
        Assert.Throws<ArgumentException>(() => new HostedClientEmojis("toolong7").Validate());
    }
}

// ----- E-7: a scoped server's handler error is raised with the bot as the sender -----

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage1ErrorSenderTests
{
    private sealed class BotBackend(FakeHostBackend inner, DiscordBot bot) : IHostBackend
    {
        public Task<RawRestResponse> RestAsync(ulong guildId, HttpMethod method, string route, ReadOnlyMemory<byte> body, string? contentType, string? reason, CancellationToken ct)
            => inner.RestAsync(guildId, method, route, body, contentType, reason, ct);
        public Task GatewayAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct) => inner.GatewayAsync(guildId, opcode, data, ct);
        public Task<string> ApplicationIdAsync(CancellationToken ct) => inner.ApplicationIdAsync(ct);
        public Commands.GuildCommandRegistry Commands => inner.Commands;
        public bool OwnerHandlesComponent(ulong guildId, string customId) => inner.OwnerHandlesComponent(guildId, customId);
        public DiscordBot Bot => bot;
    }

    [Fact]
    public async Task A_scoped_handlers_error_names_the_bot_as_its_sender()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        await using ServerHosting host = new(new ServerHostingOptions { ListenAddress = "http://127.0.0.1:9/" }, new BotBackend(new FakeHostBackend(), bot), new NativeLogger(LogLevel.Warning));
        TaskCompletionSource<object?> sender = new(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<Exception> onError = (s, e) => { if (e.Message == "handler-failed-e7") sender.TrySetResult(s); };
        DiscordEvents.Error += onError;
        try
        {
            host.Server(10).EventReceived += (_, _) => throw new InvalidOperationException("handler-failed-e7");
            host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"x"}"""));

            Assert.Same(bot, await sender.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            DiscordEvents.Error -= onError;
        }
    }
}

// ----- A-3: a PFX's chain is sent; S1 Notes: a self-signed file that can't be opened isn't replaced -----

public sealed class Stage1CertificateFixTests
{
    private static X509Certificate2 Authority(string name, ECDsa key, X509Certificate2? issuer)
    {
        CertificateRequest request = new($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (issuer is null) return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        using X509Certificate2 signed = request.Create(issuer, now.AddDays(-1), now.AddDays(20), RandomNumberGenerator.GetBytes(8));
        return signed.CopyWithPrivateKey(key);
    }

    // Linux only: on Windows, SslStreamCertificateContext.Create with chain certificates imports them into the user's
    // certificate store (CurrentUser\CA), and tests must not write to a certificate store
    [LinuxFact]
    public void A_pfx_with_its_chain_sends_the_intermediate_certificate()
    {
        using ECDsa rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256), middleKey = ECDsa.Create(ECCurve.NamedCurves.nistP256), leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 root = Authority("Stage1 Test Root", rootKey, null);
        using X509Certificate2 middle = Authority("Stage1 Test Intermediate", middleKey, root);
        CertificateRequest leafRequest = new("CN=localhost", leafKey, HashAlgorithmName.SHA256);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 leafPublic = leafRequest.Create(middle, now.AddDays(-1), now.AddDays(10), RandomNumberGenerator.GetBytes(8));
        using X509Certificate2 leaf = leafPublic.CopyWithPrivateKey(leafKey);
        using X509Certificate2 middlePublic = X509CertificateLoader.LoadCertificate(middle.RawData);
        // The intermediate first, so the one with the key isn't simply the first in the file
        byte[] pfx = new X509Certificate2Collection { middlePublic, leaf }.Export(X509ContentType.Pkcs12, "pw")!;
        string path = Path.Combine(Path.GetTempPath(), $"stage1-chain-{Guid.NewGuid():N}.pfx");
        File.WriteAllBytes(path, pfx);
        try
        {
            using ServerCertificate certificate = ServerCertificate.FromFiles(path, null, "pw", null);
            SslStreamCertificateContext context = certificate.Context;

            Assert.Equal(leaf.Thumbprint, context.TargetCertificate.Thumbprint);
            Assert.Contains(context.IntermediateCertificates, c => c.Thumbprint == middle.Thumbprint);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Windows only: a sharing lock is what makes the file unreadable here
    [WindowsFact]
    public void A_self_signed_file_that_can_not_be_opened_is_left_as_it_is()
    {
        string path = Path.Combine(Path.GetTempPath(), $"stage1-selfsigned-{Guid.NewGuid():N}.pfx");
        byte[] saved = "not touched"u8.ToArray();
        File.WriteAllBytes(path, saved);
        try
        {
            SelfSignedCertificate source = new(path, null, ["localhost"], [], TimeProvider.System);
            // Others may write or replace it, but not read it: a passing problem reading the file
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Write | FileShare.Delete))
                Assert.ThrowsAny<IOException>(() => source.LoadOrCreate(null));
            Assert.Equal(saved, File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
