using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A pretend bot behind the host: answers REST from a table and records gateway sends.</summary>
internal sealed class FakeHostBackend : IHostBackend
{
    private sealed class NoScope : IDisposable { public void Dispose() { } }

    public FakeHostBackend()
    {
        Commands = new GuildCommandRegistry(_ => Owner, () => Global, _ => Hosted, (g, m, route, body, ct) => RestAsync(g, m, route, body, "application/json", null, ct),
            _ => Task.FromResult("900"), () => new NoScope(), new NativeLogger(LogLevel.Warning));
    }

    /// <summary>The bot's own commands in every server.</summary>
    public ApplicationCommandDefinition[] Owner { get; set; } = [];
    /// <summary>The bot's global commands.</summary>
    public ApplicationCommandDefinition[] Global { get; set; } = [];
    public bool Hosted { get; set; } = true;
    public HashSet<string> OwnerComponents { get; } = [];
    public GuildCommandRegistry Commands { get; }
    public bool OwnerHandlesComponent(ulong guildId, string customId) => OwnerComponents.Contains(customId);

    /// <summary>Discord's command IDs as the fake hands them out: "name/type" to ID, the same each time.</summary>
    public ConcurrentDictionary<string, ulong> CommandIds { get; } = new();
    public string LastCommandList { get; private set; } = "[]";
    private long _nextId = 7000;

    public ConcurrentQueue<(ulong Guild, string Method, string Route, string? ContentType)> Calls { get; } = new();
    /// <summary>Every body sent to Discord, with its route and type.</summary>
    public ConcurrentQueue<(string Route, byte[] Body, string? ContentType)> Bodies { get; } = new();
    public ConcurrentQueue<(ulong Guild, int Op, string Data)> GatewaySends { get; } = new();
    /// <summary>Every audit log reason sent to Discord, with its route.</summary>
    public ConcurrentQueue<(string Route, string Reason)> Reasons { get; } = new();
    public Dictionary<string, (int Status, string Body)> Replies { get; } = new(StringComparer.Ordinal);
    /// <summary>"METHOD route" to an exception the call throws, as the REST client would.</summary>
    public Dictionary<string, Exception> Throws { get; } = new(StringComparer.Ordinal);
    /// <summary>Runs before each reply with "METHOD route", so a test can hold a call back.</summary>
    public Func<string, Task>? BeforeReply { get; set; }
    /// <summary>An exception the call throws, by the server it is made for and "METHOD route" (null for none), as the REST client would for that server's budget.</summary>
    public Func<ulong, string, Exception?>? ThrowsFor { get; set; }

    private RawRestResponse CommandList(ulong guildId, HttpMethod method, ReadOnlyMemory<byte> body)
    {
        if (method == HttpMethod.Put)
        {
            // Like Discord: the whole list back, each with an ID that stays the same for the same name and type
            using JsonDocument sent = JsonDocument.Parse(body);
            List<string> items = [];
            foreach (JsonElement item in sent.RootElement.EnumerateArray())
            {
                string name = item.GetProperty("name").GetString()!;
                int type = item.TryGetProperty("type", out JsonElement t) ? t.GetInt32() : 1;
                ulong id = CommandIds.GetOrAdd($"{name}/{type}", _ => (ulong)Interlocked.Increment(ref _nextId));
                items.Add($"{{\"id\":\"{id}\",\"application_id\":\"900\",\"guild_id\":\"{guildId}\",\"version\":\"1\",\"type\":{type},\"name\":\"{name}\",\"description\":\"d\"}}");
            }
            LastCommandList = "[" + string.Join(",", items) + "]";
        }
        return new RawRestResponse { StatusCode = 200, Body = Encoding.UTF8.GetBytes(LastCommandList), ContentType = "application/json" };
    }

    public async Task<RawRestResponse> RestAsync(ulong guildId, HttpMethod method, string route, ReadOnlyMemory<byte> body, string? contentType, string? reason, CancellationToken ct)
    {
        string call = $"{method.Method} {route}";
        Calls.Enqueue((guildId, method.Method, route, contentType));
        if (!body.IsEmpty) Bodies.Enqueue((route, body.ToArray(), contentType));
        if (reason is not null) Reasons.Enqueue((route, reason));
        if (BeforeReply is { } hold) await hold(call);
        if (Throws.TryGetValue(call, out Exception? failure)) throw failure;
        if (ThrowsFor?.Invoke(guildId, call) is { } failureFor) throw failureFor;
        if (route.EndsWith("/commands", StringComparison.Ordinal) && !Replies.ContainsKey(call))
            return CommandList(guildId, method, body);
        (int status, string reply) = Replies.TryGetValue(call, out var r) ? r : (200, "{}");
        return new RawRestResponse { StatusCode = status, Body = Encoding.UTF8.GetBytes(reply), ContentType = "application/json" };
    }

    /// <summary>When set, every gateway send is recorded and then fails with it, as the bot's send would.</summary>
    public Exception? GatewayFailure { get; set; }

    /// <summary>When set, every gateway send is recorded and then waits for this task (or its cancellation), as a send waiting for its turn would.</summary>
    public Task? GatewayWait { get; set; }

    public Task GatewayAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        GatewaySends.Enqueue((guildId, opcode, Encoding.UTF8.GetString(data.Span)));
        if (GatewayWait is { } wait) return wait.WaitAsync(ct);
        return GatewayFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    public Task<string> ApplicationIdAsync(CancellationToken ct) => Task.FromResult("900");
}

public class HostRouteGuardTests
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
    [InlineData("GET", "/guilds/10/channels")]
    [InlineData("PATCH", "/guilds/10/members/@me")]
    [InlineData("POST", "/channels/100/messages")]
    [InlineData("DELETE", "/channels/100/messages/5")]
    [InlineData("POST", "/interactions/1/own-token/callback")]
    [InlineData("PATCH", "/webhooks/900/own-token/messages/@original")]
    [InlineData("POST", "/webhooks/300/abc")]
    [InlineData("GET", "/users/@me")]
    [InlineData("GET", "/users/55")]
    [InlineData("GET", "/invites/anything")]
    [InlineData("DELETE", "/invites/mine")]
    public void Calls_about_the_clients_own_server_go_through(string method, string path)
        => Assert.Equal(GuardOutcome.Forward, Check(method, path).Outcome);

    [Theory]
    [InlineData("GET", "/guilds/20/channels")]
    [InlineData("DELETE", "/guilds/10")]
    [InlineData("POST", "/channels/200/messages")]
    [InlineData("POST", "/channels/999/messages")]
    [InlineData("POST", "/channels/100/followers")]
    [InlineData("POST", "/interactions/1/other-token/callback")]
    [InlineData("POST", "/interactions/1/unknown/callback")]
    [InlineData("PATCH", "/webhooks/900/other-token/messages/@original")]
    [InlineData("POST", "/webhooks/301/abc")]
    [InlineData("PATCH", "/users/@me")]
    [InlineData("POST", "/users/@me/channels")]
    [InlineData("DELETE", "/users/@me/guilds/10")]
    [InlineData("DELETE", "/invites/theirs")]
    [InlineData("PUT", "/applications/900/guilds/20/commands")]
    [InlineData("PUT", "/applications/901/commands")]
    [InlineData("PATCH", "/applications/@me")]
    [InlineData("GET", "/applications/900/entitlements")]
    [InlineData("GET", "/something/new")]
    [InlineData("GET", "/guilds/10/../20")]
    public void Anything_else_is_refused(string method, string path)
        => Assert.Equal(GuardOutcome.Deny, Check(method, path).Outcome);

    [Fact]
    public void The_clients_commands_are_handled_by_the_host_for_its_server()
    {
        GuardResult put = Check("PUT", "/applications/900/commands");
        Assert.Equal((GuardOutcome.Local, HostRouteGuard.LocalCommands, "/"), (put.Outcome, put.LocalKind, put.Route));
        Assert.Equal("/77", Check("PATCH", "/applications/900/commands/77").Route);
        Assert.Equal("/", Check("GET", "/applications/900/guilds/10/commands").Route);
        Assert.Equal(GuardOutcome.Deny, Check("GET", "/applications/900/guilds/20/commands").Outcome);
    }

    [Fact]
    public void A_reply_or_forward_must_stay_in_the_server()
    {
        Assert.Equal(GuardOutcome.Forward, Check("POST", "/channels/100/messages", """{"content":"hi","message_reference":{"channel_id":"100","message_id":"1"}}""").Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", """{"message_reference":{"channel_id":"200","message_id":"1"}}""").Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", """{"message_reference":{"guild_id":"20","channel_id":"100","message_id":"1"}}""").Outcome);
        // The same in an upload's payload_json: a well-formed form, so only the reference decides
        const string Upload = "multipart/form-data; boundary=b";
        string Uploading(string payload) => Form("b",
            ("Content-Disposition: form-data; name=\"payload_json\"", payload),
            ("Content-Disposition: form-data; name=\"files[0]\"; filename=\"a.txt\"\r\nContent-Type: text/plain", "file"));
        Assert.Equal(GuardOutcome.Forward, Check("POST", "/channels/100/messages", Uploading("""{"content":"hi","message_reference":{"channel_id":"100","message_id":"1"}}"""), Upload).Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", Uploading("""{"content":"hi","message_reference":{"channel_id":"200","message_id":"1"}}"""), Upload).Outcome);
    }

    [Fact]
    public void The_gateway_lookups_are_answered_by_the_host()
    {
        Assert.Equal(GuardOutcome.Local, Check("GET", "/gateway/bot").Outcome);
        Assert.Equal(GuardOutcome.Local, Check("GET", "/users/@me/guilds").Outcome);
    }

    private const string JsonType = "application/json";

    // message_reference with its underscore written as a JSON escape (backslash, u, 005f), so only a real JSON read
    // finds the key. Built from pieces so the backslash is kept as written.
    private const string EscapedKeyBody = "{\"message" + "\\" + "u005freference\":{\"channel_id\":\"200\",\"message_id\":\"1\"}}";

    [Fact]
    public void The_escaped_key_body_holds_a_real_json_escape()
    {
        Assert.DoesNotContain("message_reference", EscapedKeyBody);
        Assert.Equal("message_reference", Json.Parse(EscapedKeyBody).EnumerateObject().Single().Name);
    }

    [Theory]
    [InlineData("{not json")] // unreadable: refused, not passed on for Discord to read its own way
    [InlineData("""{"message_reference":{"channel_id":"100","message_id":"1"},"message_reference":{"channel_id":"200","message_id":"1"}}""")] // a repeated key
    [InlineData(EscapedKeyBody)] // an escaped key
    [InlineData("""{"message_reference":"200"}""")]
    [InlineData("""[{"message_reference":{"channel_id":"200"}}]""")]
    public void A_message_body_that_could_be_read_two_ways_is_refused(string body)
        => Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", body, JsonType).Outcome);

    [Fact]
    public void A_message_body_is_passed_on_as_the_guard_wrote_it()
    {
        GuardResult result = Check("POST", "/channels/100/messages", """{ "content" : "hi", "message_reference": {"channel_id":"100","message_id":"1"} }""", "application/json; charset=utf-8");

        Assert.Equal(GuardOutcome.Forward, result.Outcome);
        Assert.Equal("""{"content":"hi","message_reference":{"channel_id":"100","message_id":"1"}}""", Encoding.UTF8.GetString(result.Body!));
        Assert.Equal(JsonType, result.ContentType);
    }

    [Fact]
    public void A_message_body_of_another_type_is_refused()
        => Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", """{"content":"hi"}""", "text/plain").Outcome);

    private static string Form(string boundary, params (string Headers, string Data)[] parts)
        => string.Concat(parts.Select(p => $"--{boundary}\r\n{p.Headers}\r\n\r\n{p.Data}\r\n")) + $"--{boundary}--\r\n";

    [Fact]
    public void An_uploads_payload_json_is_read_properly_even_with_an_escaped_key()
    {
        string body = Form("b",
            ("Content-Disposition: form-data; name=\"payload_json\"", EscapedKeyBody),
            ("Content-Disposition: form-data; name=\"files[0]\"; filename=\"a.txt\"\r\nContent-Type: text/plain", "file"));

        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", body, "multipart/form-data; boundary=b").Outcome);
    }

    [Fact]
    public void An_upload_that_replies_in_the_server_is_written_again_with_a_new_boundary()
    {
        string body = Form("b",
            ("Content-Disposition: form-data; name=\"payload_json\"\r\nContent-Length: 70", """{"content":"x","message_reference":{"channel_id":"100","message_id":"1"}}"""),
            ("Content-Disposition: form-data; name=\"files[0]\"; filename=\"é.txt\"\r\nContent-Type: text/plain", "file bytes"));

        GuardResult result = Check("POST", "/channels/100/messages", body, "multipart/form-data; boundary=\"b\"");

        Assert.Equal(GuardOutcome.Forward, result.Outcome);
        string boundary = result.ContentType!["multipart/form-data; boundary=".Length..];
        Assert.NotEqual("b", boundary);
        string expected = Form(boundary,
            ("Content-Disposition: form-data; name=\"payload_json\"", """{"content":"x","message_reference":{"channel_id":"100","message_id":"1"}}"""),
            ("Content-Disposition: form-data; name=\"files[0]\"; filename=\"é.txt\"\r\nContent-Type: text/plain", "file bytes"));
        Assert.Equal(expected, Encoding.UTF8.GetString(result.Body!));
    }

    [Theory]
    [InlineData("Content-Disposition: form-data; name=\"message_reference\"", """{"channel_id":"200"}""")] // the reference as its own field
    [InlineData("Content-Disposition: form-data; name*=UTF-8''payload_json", "{}")]
    [InlineData("Content-Disposition: form-data; name=\"payload_json\"; name=\"x\"", "{}")]
    [InlineData("Content-Disposition: form-data; name=\"payload_json\"\r\nContent-Disposition: form-data; name=\"x\"", "{}")]
    [InlineData("Content-Disposition: form-data; name=\"payload_json\"", "{broken")]
    public void An_upload_with_an_unusual_part_is_refused(string headers, string data)
        => Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", Form("b", (headers, data)), "multipart/form-data; boundary=b").Outcome);

    [Fact]
    public void An_upload_with_a_preamble_or_two_payloads_is_refused()
    {
        string payload = "Content-Disposition: form-data; name=\"payload_json\"";
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", "preamble\r\n" + Form("b", (payload, "{}")), "multipart/form-data; boundary=b").Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", Form("b", (payload, "{}"), (payload, "{}")), "multipart/form-data; boundary=b").Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/messages", Form("b", (payload, "{}")), "multipart/form-data").Outcome);
    }

    [Fact]
    public void A_stage_must_start_in_the_clients_server_and_its_body_is_read_strictly()
    {
        Assert.Equal(GuardOutcome.Forward, Check("POST", "/stage-instances", """{"channel_id":"100","topic":"t"}""", JsonType).Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/stage-instances", """{"channel_id":"200","topic":"t"}""", JsonType).Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/stage-instances", """{"channel_id":"100","channel_id":"200"}""", JsonType).Outcome);
    }

    [Fact]
    public void A_soundboard_sound_must_come_from_the_clients_server()
    {
        Assert.Equal(GuardOutcome.Forward, Check("POST", "/channels/100/send-soundboard-sound", """{"sound_id":"5"}""", JsonType).Outcome);
        Assert.Equal(GuardOutcome.Forward, Check("POST", "/channels/100/send-soundboard-sound", """{"sound_id":"5","source_guild_id":"10"}""", JsonType).Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/100/send-soundboard-sound", """{"sound_id":"5","source_guild_id":"20"}""", JsonType).Outcome);
        Assert.Equal(GuardOutcome.Deny, Check("POST", "/channels/200/send-soundboard-sound", """{"sound_id":"5"}""", JsonType).Outcome);
    }

    [Fact]
    public void The_application_is_answered_by_the_host()
    {
        Assert.Equal((GuardOutcome.Local, HostRouteGuard.LocalApplication), (Check("GET", "/applications/@me").Outcome, Check("GET", "/applications/@me").LocalKind));
        Assert.Equal((GuardOutcome.Local, HostRouteGuard.LocalApplication), (Check("GET", "/oauth2/applications/@me").Outcome, Check("GET", "/oauth2/applications/@me").LocalKind));
    }
}

public sealed class HostingEndToEndTests : IAsyncLifetime
{
    private const ulong Guild = 10;
    private readonly FakeHostBackend _backend = new();
    private readonly string _key = ServerHosting.NewClientKey();
    private ServerHosting _host = null!;

    public async Task InitializeAsync()
    {
        _backend.Replies["GET /users/@me"] = (200, """{"id":"500","username":"bot","discriminator":"0","bot":true}""");
        _backend.Replies["GET /guilds/10?with_counts=true"] = (200, """{"id":"10","name":"Mine","owner_id":"1","roles":[],"approximate_member_count":3}""");
        _backend.Replies["GET /guilds/10"] = (200, """{"id":"10","name":"Mine","owner_id":"1","roles":[{"id":"10","permissions":"1024"}]}""");
        _backend.Replies["GET /guilds/10/channels"] = (200, """[{"id":"100","type":0,"guild_id":"10","name":"general"}]""");
        _backend.Replies["GET /guilds/10/threads/active"] = (200, """{"threads":[],"members":[]}""");
        _backend.Replies["GET /guilds/10/members/500"] = (200, """{"user":{"id":"500"},"roles":[],"joined_at":"2024-01-01T00:00:00Z"}""");
        (_host, _) = await Cluster.StartOnFreePortAsync(url =>
        {
            ServerHosting host = new(new ServerHostingOptions { ListenAddress = url + "/" }, _backend, new NativeLogger(LogLevel.Warning));
            host.AddClient(_key, Guild, "Customer");
            return host;
        }, host => host.StartAsync(CancellationToken.None), host => host.DisposeAsync());
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task A_client_logs_in_sees_only_its_server_and_gets_only_its_events()
    {
        using GatewayClient client = new(_key, DiscordIntents.Guilds | DiscordIntents.GuildMessages, Json.Options, gatewayUri: new Uri(_host.GatewayAddress + "/?v=10&encoding=json"), followResumeUrl: false, useProxy: false);
        TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string> events = new();
        client.Connected += (_, _) => connected.TrySetResult();
        client.RawDispatch += (name, data, _) => events.Enqueue(name + ":" + (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("content", out JsonElement c) ? c.GetString() : ""));

        await client.ConnectAsync(CancellationToken.None);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntil(() => events.Contains("GUILD_CREATE:"));
        Assert.Equal([Guild], client.GetGuildIds());

        _host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"20","channel_id":"200","content":"theirs"}"""));
        _host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"channel_id":"7","content":"a dm"}"""));
        _host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"mine"}"""));

        await WaitUntil(() => events.Contains("MESSAGE_CREATE:mine"));
        Assert.DoesNotContain("MESSAGE_CREATE:theirs", events);
        Assert.DoesNotContain("MESSAGE_CREATE:a dm", events);
        Assert.Single(_host.Clients, c => c.ConnectedSessions == 1);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task REST_needs_the_client_key_and_is_checked_and_counted_for_the_server()
    {
        using HttpClient http = LoopbackClients.Http();
        using HttpResponseMessage noKey = await http.GetAsync($"{_host.RestAddress}/guilds/10");
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + _key);
        using HttpResponseMessage own = await http.GetAsync($"{_host.RestAddress}/guilds/10/roles?limit=5");
        using HttpResponseMessage other = await http.GetAsync($"{_host.RestAddress}/guilds/20/roles");
        using StringContent empty = new("[]", Encoding.UTF8, "application/json");
        using HttpResponseMessage commands = await http.PutAsync($"{_host.RestAddress}/applications/900/commands", empty);
        using HttpResponseMessage myGuilds = await http.GetAsync($"{_host.RestAddress}/users/@me/guilds");

        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        Assert.Equal(HttpStatusCode.OK, commands.StatusCode);
        Assert.Contains(_backend.Calls, c => c is { Guild: Guild, Method: "GET", Route: "/guilds/10/roles?limit=5" });
        Assert.Contains(_backend.Calls, c => c is { Guild: Guild, Method: "PUT", Route: "/applications/900/guilds/10/commands" });
        Assert.DoesNotContain(_backend.Calls, c => c.Route.StartsWith("/guilds/20", StringComparison.Ordinal));
        using JsonDocument guilds = JsonDocument.Parse(await myGuilds.Content.ReadAsStringAsync());
        JsonElement mine = Assert.Single(guilds.RootElement.EnumerateArray());
        Assert.Equal("10", mine.GetProperty("id").GetString());
        Assert.Equal("1024", mine.GetProperty("permissions").GetString());
    }

    [Fact]
    public async Task A_removed_client_can_no_longer_log_in_or_call()
    {
        Assert.True(_host.RemoveClient(_key));
        using HttpClient http = LoopbackClients.Http();
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + _key);

        using HttpResponseMessage refused = await http.GetAsync($"{_host.RestAddress}/guilds/10");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.False(_host.RemoveClient(_key));
    }

    [Fact]
    public void Keys_must_be_long_and_unique_and_https_needs_a_certificate()
    {
        Assert.Throws<ArgumentException>(() => _host.AddClient("short", Guild));
        Assert.Throws<InvalidOperationException>(() => _host.AddClient(_key, Guild));
        Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "http://+:9443/" }.Validate()); // every address needs PublicAddress
        Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "ftp://localhost:9443/" }.Validate());
        Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "http://+:9443/", PublicAddress = "ftp://bots.example.com:9443" }.Validate());
        new ServerHostingOptions { ListenAddress = "http://+:9443/", PublicAddress = "http://bots.example.com:9443" }.Validate(); // plain http on any address
        new ServerHostingOptions { ListenAddress = "http://192.0.2.1:9443/" }.Validate();
        Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "https://+:9443/", PublicAddress = "https://bots.example.com:9443" }.Validate()); // https needs a certificate
        new ServerHostingOptions { ListenAddress = "https://+:9443/", PublicAddress = "https://bots.example.com:9443", CertificatePath = "cert.pem" }.Validate();
    }

    [Theory]
    [InlineData("https://+:9443/")]
    [InlineData("https://*:9443/")]
    [InlineData("https://0.0.0.0:9443/")]
    [InlineData("https://[::]:9443/")]
    public void Listening_on_every_address_needs_a_public_address(string listen)
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = listen, CertificatePath = "cert.pem" }.Validate());
        Assert.Equal(nameof(ServerHostingOptions.PublicAddress), refused.ParamName);

        ServerHostingOptions named = new() { ListenAddress = listen, PublicAddress = "https://bots.example.com:9443/", CertificatePath = "cert.pem" };
        named.Validate();
        Assert.Equal("https://bots.example.com:9443", named.BaseAddress());
    }

    [Fact]
    public void A_listen_address_that_names_the_host_is_used_as_it_is_and_one_with_a_path_is_refused()
    {
        ServerHostingOptions named = new() { ListenAddress = "https://bots.example.com:9443/", CertificatePath = "cert.pem" };
        named.Validate();
        Assert.Equal("https://bots.example.com:9443", named.BaseAddress());

        ArgumentException path = Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "https://bots.example.com:9443/bots/", CertificatePath = "cert.pem" }.Validate());
        Assert.Equal(nameof(ServerHostingOptions.ListenAddress), path.ParamName);
    }

    [Fact]
    public async Task A_member_request_for_another_server_is_dropped()
    {
        HostedClient client = _host.FindClient(_key)!;
        HostSession session = _host.NewSession(client)!;

        await _host.ForwardGatewayRequestAsync(session, 8, Json.Parse("""{"guild_id":"20","query":"","limit":0}"""), CancellationToken.None);
        await _host.ForwardGatewayRequestAsync(session, 8, Json.Parse("""{"guild_id":["10"],"query":"","limit":0}"""), CancellationToken.None);

        (ulong guild, int op, string data) = Assert.Single(_backend.GatewaySends);
        Assert.Equal((Guild, 8), (guild, op));
        Assert.Contains("\"guild_id\":\"10\"", data);
    }

    [Fact]
    public async Task A_resumed_session_gets_the_events_it_missed_then_RESUMED()
    {
        ConcurrentQueue<string> connects = new();
        _host.ClientConnected += (_, e) => connects.Enqueue(e.Name);

        using ClientWebSocket first = await ConnectAsync();
        await SendAsync(first, $$$"""{"op":2,"d":{"token":"{{{_key}}}","intents":1,"properties":{} }}""");
        JsonElement ready = await ReceiveDispatchAsync(first, "READY");
        string sessionId = ready.GetProperty("d").GetProperty("session_id").GetString()!;
        long seq = (await ReceiveDispatchAsync(first, "GUILD_CREATE")).GetProperty("s").GetInt64();
        using (CancellationTokenSource limit = new(TimeSpan.FromSeconds(10)))
            await first.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", limit.Token);
        await WaitUntil(() => _host.Clients.Single().ConnectedSessions == 0);

        _host.OnDispatch("MESSAGE_CREATE", Json.Parse("""{"guild_id":"10","channel_id":"100","content":"missed"}"""));

        using ClientWebSocket second = await ConnectAsync();
        await SendAsync(second, $$$"""{"op":6,"d":{"token":"{{{_key}}}","session_id":"{{{sessionId}}}","seq":{{{seq}}}}}""");
        JsonElement missed = await ReceiveDispatchAsync(second, "MESSAGE_CREATE");
        JsonElement resumed = await ReceiveDispatchAsync(second, "RESUMED");

        Assert.Equal(seq + 1, missed.GetProperty("s").GetInt64());
        Assert.Equal("missed", missed.GetProperty("d").GetProperty("content").GetString());
        Assert.Equal(seq + 2, resumed.GetProperty("s").GetInt64());
        // ClientConnected for the resume may be raised just after RESUMED is sent
        await WaitUntil(() => connects.Count >= 2);
        Assert.Equal(["Customer", "Customer"], connects.ToArray());
    }

    [Fact]
    public async Task A_resume_with_a_wrong_key_or_session_is_invalid()
    {
        using ClientWebSocket socket = await ConnectAsync();
        await SendAsync(socket, $$$"""{"op":6,"d":{"token":"{{{_key}}}","session_id":"nope","seq":0}}""");
        JsonElement reply = await ReceiveAsync(socket, op: 9);
        Assert.False(reply.GetProperty("d").GetBoolean());
    }

    private async Task<ClientWebSocket> ConnectAsync()
    {
        ClientWebSocket socket = LoopbackClients.Socket();
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new Uri(_host.GatewayAddress + "?v=10&encoding=json"), limit.Token);
        await ReceiveAsync(socket, op: 10);
        return socket;
    }

    private static Task SendAsync(ClientWebSocket socket, string json)
        => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> ReceiveDispatchAsync(ClientWebSocket socket, string name)
    {
        while (true)
        {
            JsonElement payload = await ReceiveAsync(socket, op: 0);
            if (payload.GetProperty("t").GetString() == name) return payload;
        }
    }

    private static async Task<JsonElement> ReceiveAsync(ClientWebSocket socket, int op)
    {
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        byte[] buffer = new byte[256 * 1024];
        while (true)
        {
            int length = 0;
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), limit.Token);
                length += result.Count;
            } while (!result.EndOfMessage);
            Assert.NotEqual(WebSocketMessageType.Close, result.MessageType);
            JsonElement payload = Json.Parse(Encoding.UTF8.GetString(buffer, 0, length));
            if (payload.GetProperty("op").GetInt32() == op) return payload;
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }
}
