using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Models.Requests;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Sharding.Models;
using SimpleDiscordNet.Serialization;
using SimpleDiscordNet.Statistics;
using SimpleDiscordNet.Web;

// Exercises the library under Native AOT, where reflection-based JSON isn't available. Nothing talks to Discord:
// everything that needs a server runs against one on loopback in this process. Each check prints PASS or FAIL, and
// the exit code is non-zero if any failed.

int failures = 0;

void Check(string name, Func<bool> check)
{
    try
    {
        bool passed = check();
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");
        if (!passed) failures++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        failures++;
    }
}

// A check that returns null when it passed, or what went wrong. A check that takes more than 60 seconds fails and the run
// goes on: its steps take no cancellation token, so it can't be stopped, only left behind (it runs on pool threads, which
// don't hold the process open once the last check is done)
async Task CheckAsync(string name, Func<Task<string?>> check)
{
    try
    {
        string? problem = await check().WaitAsync(TimeSpan.FromSeconds(60));
        Console.WriteLine(problem is null ? $"PASS {name}" : $"FAIL {name}: {problem}");
        if (problem is not null) failures++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        failures++;
    }
}

const string UserJson = """{"id":"80351110224678912","username":"Nelly","discriminator":"0","global_name":"Nell","avatar":"abc","bot":true}""";
const string RoleJson = """{"id":"41771983423143936","name":"Mods","color":3447003,"position":1,"permissions":"66321471"}""";
const string MemberJson = "{\"user\":" + UserJson + ",\"nick\":\"Nick\",\"roles\":[\"41771983423143936\"],\"joined_at\":\"2015-04-26T06:26:56+00:00\",\"permissions\":\"8\"}";
const string GuildJson = "{\"id\":\"1\",\"name\":\"g\",\"owner_id\":\"2\",\"member_count\":3,\"features\":[],\"roles\":[" + RoleJson + "],\"emojis\":[{\"id\":null,\"name\":\"x\"}]}";
const string ChannelJson = """{"id":"1","guild_id":"2","name":"general","type":0,"parent_id":"3","permission_overwrites":[{"id":"4","type":0,"allow":"1024","deny":"0"}]}""";
const string MessageJson = "{\"id\":\"1\",\"channel_id\":\"2\",\"author\":" + UserJson + ",\"content\":\"hi\",\"attachments\":[],\"embeds\":[],\"reactions\":[{\"count\":1,\"me\":false,\"emoji\":{\"id\":null,\"name\":\"x\"}}],\"components\":[{\"type\":1,\"components\":[]}]}";

JsonSerializerOptions json = new DiscordBotOptions().JsonOptions;

Check("reflection-based JSON is disabled", () => !JsonSerializer.IsReflectionEnabledByDefault);
Check("builder creates a bot", () =>
{
    using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
    return bot is not null;
});
Check("gateway bot reply", () =>
{
    GatewayBotResponse info = SmokeJson.From<GatewayBotResponse>("""{"url":"wss://gateway.discord.gg","shards":3,"session_start_limit":{"total":1000,"remaining":990,"reset_after":5000,"max_concurrency":1}}""", json)!;
    return info.Shards == 3 && info.SessionStartLimit!.Remaining == 990;
});
Check("all shards, raw mode and custom addresses build", () =>
{
    using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithShards().WithRawMode()
        .WithApiBaseUrl("https://proxy.example/api/v10").WithGatewayUrl("wss://proxy.example/gw").Build();
    return bot.Shards.Count == 0;
});
Check("generated commands are registered", () =>
    GeneratedRegistry.Providers.Select(p => p.CreateManifest()).Any(m => m.Ungrouped.ContainsKey("hello") && m.Components.Count > 0));

Check("user", () => SmokeJson.From<DiscordUser>(UserJson, json)!.Global_Name == "Nell");
Check("member", () => SmokeJson.From<DiscordMember>(MemberJson, json)!.Roles.Length == 1);
Check("role", () => SmokeJson.From<DiscordRole>(RoleJson, json)!.Color == 3447003);
Check("guild", () => SmokeJson.From<DiscordGuild>(GuildJson, json)!.Roles!.Length == 1);
Check("channel", () => SmokeJson.From<DiscordChannel>(ChannelJson, json)!.Permission_Overwrites!.Length == 1);
Check("message", () => SmokeJson.From<DiscordMessage>(MessageJson, json)!.Reactions!.Length == 1);
Check("ban", () => SmokeJson.From<DiscordBan>("{\"user\":" + UserJson + "}", json)!.user.Id != 0);
Check("audit log", () => SmokeJson.From<DiscordAuditLog>("""{"audit_log_entries":[{"id":"1","action_type":72,"options":{"count":"5"}}]}""", json)!.audit_log_entries[0].options!.count == 5);

// RestClient serializes payloads through an object parameter, which is the riskiest path under AOT
RecordingHandler handler = new();
using RestClient rest = new(new HttpClient(handler), "token", json, new NativeLogger(), new RateLimiter());

async Task CheckPayloadAsync(string name, Func<Task> send, string expected)
{
    try
    {
        handler.Clear();
        await send();
        bool passed = handler.LastBody?.Contains(expected) == true;
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}: {handler.LastBody}");
        if (!passed) failures++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        failures++;
    }
}

CancellationToken ct = CancellationToken.None;

await CheckPayloadAsync("message with embed and button", () => rest.PostAsync("/channels/1/messages", new CreateMessageRequest
{
    content = "x",
    embeds = [new EmbedBuilder().WithTitle("t").Build()],
    components = [new ActionRow(new Button("label", "id", 1))]
}, ct), "\"custom_id\":\"id\"");
await CheckPayloadAsync("command sync", () => rest.PutGuildCommandsAsync("1", "2", [new ApplicationCommandDefinition { name = "n", type = 1, description = "d" }], ct), "\"name\":\"n\"");
await CheckPayloadAsync("interaction response", () => rest.PostInteractionCallbackAsync("1", "t", new InteractionResponse { type = 4, data = new InteractionResponseData { content = "hi" } }, ct), "\"content\":\"hi\"");
await CheckPayloadAsync("channel with overwrites", () => rest.PostAsync("/x", new CreateGuildChannelRequest { name = "n", permission_overwrites = [new ChannelPermissionOverwrite { Id = 1, Type = 0, Allow = 2, Deny = 3 }] }, ct), "\"allow\":\"2\"");
await CheckPayloadAsync("disconnect from voice", () => rest.PatchAsync("/x", new DisconnectVoiceRequest(), ct), "\"channel_id\":null");
await CheckPayloadAsync("clear timeout", () => rest.PatchAsync("/x", new ClearTimeoutRequest(), ct), "\"communication_disabled_until\":null");

await CheckPayloadAsync("poll", () => rest.PostAsync("/x", new CreateMessageRequest { poll = new MessageBuilder().WithPoll("Q", "A").Build().poll }, ct), "\"poll_media\"");
await CheckPayloadAsync("layout components", () => rest.PostAsync("/x", new CreateMessageRequest
{
    components = new MessageBuilder().WithContainer(new TextDisplay("x"), new Button("b", "c")).WithSection("s", new Thumbnail("u")).WithGallery("u").WithSeparator().Build().components
}, ct), "\"accessory\"");
await CheckPayloadAsync("attribute modal", () => new InteractionContext(rest, new InteractionCreateEvent { Id = "1", Token = "t", ApplicationId = "2", Type = InteractionType.MessageComponent }).OpenModalAsync<SmokeForm>(ct: ct), "\"custom_id\":\"Name\"");
await CheckPayloadAsync("forum post", () => rest.PostAsync("/x", new CreateForumPostRequest { name = "n", message = new ForumThreadMessage { content = "c" } }, ct), "\"message\":{");
await CheckPayloadAsync("bulk ban", () => rest.PostAsync("/x", new BulkBanRequest { user_ids = ["1"] }, ct), "\"user_ids\"");
await CheckPayloadAsync("command attributes", () => rest.PutGuildCommandsAsync("1", "2", [new ApplicationCommandDefinition { name = "n", description = "d", name_localizations = new() { ["de"] = "x" } }], ct), "\"name_localizations\"");

Check("permission names", () => $"{PermissionFlags.BanMembers | PermissionFlags.KickMembers}".Contains("BanMembers"));
Check("command choices", () => SmokeJson.To(CommandChoice.Create("Low", "low"), json).Contains("\"value\":\"low\"") && SmokeJson.To(CommandChoice.Create("One", 1), json).Contains("\"value\":1"));
Check("owner lookup", () => SmokeJson.From<ApplicationInfo>("""{"id":"1","owner":{"id":"2"},"team":{"owner_user_id":"3","members":[{"role":"admin","user":{"id":"4"}}]}}""", json)!.Team!.Members[0].User.Id == 4);
Check("component templates", () => new ComponentIdTemplate("vote:{id}").Match("vote:7")!["id"] == "7");
Check("pin page", () => SmokeJson.From<ChannelPinsResponse>("""{"items":[],"has_more":false}""", json)!.has_more == false);
Check("message search page", () => SmokeJson.From<MessageSearchResponse>("""{"messages":[]}""", json)!.messages!.Length == 0);
Check("poll on a message", () => SmokeJson.From<DiscordPoll>("""{"question":{"text":"Q"},"answers":[{"answer_id":1,"poll_media":{"text":"A"}}]}""", json)!.Answers[0].Answer_Id == 1);
Check("heartbeat", () => SmokeJson.To(new Heartbeat { d = null }, json) == """{"op":1,"d":null}""");
Check("identify", () => SmokeJson.To(new Identify { d = new IdentifyPayload { token = "T", intents = 1 } }, json).Contains("\"intents\":1"));
Check("identify member codec", () => SmokeJson.To(new Identify
{
    d = new IdentifyPayload { token = "T", intents = 1, sdn = new IdentifySdn { memberCodec = ColumnarJson.MemberCodecColumnar } }
}, json).Contains("\"memberCodec\":1"));
Check("member chunk codec", () =>
{
    using JsonDocument document = JsonDocument.Parse("""[{"user":{"id":"1","username":"u"},"roles":[],"joined_at":"2024-01-01T00:00:00.000000+00:00"}]""");
    byte[] block = ColumnarJson.Encode(document.RootElement);
    DiscordMember[]? members = MemberChunkCodec.TryDecode(block, new DiscordGuild { Id = 1, Name = "g" });
    return members is { Length: 1 } && members[0].User.Id == 1 && members[0].User.Username == "u";
});
Check("hosted guild store", () =>
{
    using JsonDocument guild = JsonDocument.Parse("""{"id":"10","name":"g","member_count":1,"members":[{"user":{"id":"1","username":"u"},"roles":[],"joined_at":"2024-01-01T00:00:00.000000+00:00"}]}""");
    HostedGuildStore store = new(10);
    if (!store.Build(guild.RootElement)) return false;
    GuildSnapshot snapshot = store.Snapshot();
    return snapshot.MembersComplete && snapshot.Members.Length == 1 && snapshot.Members[0].Count == 1 && store.TryGetMember(1, out _);
});
Check("presence", () => SmokeJson.To(new UpdatePresence { d = new UpdatePresencePayload { activities = [BotActivity.Game("x")] } }, json).Contains("\"name\":\"x\""));
Check("gateway frame", () => SmokeJson.From<GatewayPayload>("""{"op":10,"d":{"heartbeat_interval":41250},"s":null,"t":null}""", json)!.op == 10);

// ----- A bot on a gateway and REST API on loopback: owner events, raw events, mapped and generated handlers -----

await using (FakeDiscord discord = new())
{
    SmokeService mainService = new("smoke-service");
    using DiscordBot bot = DiscordBot.NewBuilder().WithToken("smoke-token").WithRawMode().WithProxy(false)
        .WithApiBaseUrl(discord.Rest).WithGatewayUrl(discord.Gateway)
        .WithServices(new SmokeServices(mainService)).WithLogger(new NativeLogger(LogLevel.Error)).Build();
    ConcurrentQueue<RawGatewayEvent> rawEvents = new();
    bot.RawEventReceived += (_, e) => rawEvents.Enqueue(e);
    ConcurrentQueue<string> listedRuns = new();
    using IDisposable listed = bot.MapCommand("smoke-listed", (ctx, _) =>
    {
        listedRuns.Enqueue(ctx.GuildId ?? "none");
        return ValueTask.CompletedTask;
    }, autoDefer: false, checks: [CommandChecks.InServerList(["smoke-list"], "smoke: not in the list")]);
    bot.AddToServerList("smoke-list", 3);
    bool connected = false;
    try
    {
        // Bounded: a start that never ends fails this check, not the whole run at the CI job's time limit
        await bot.StartAsync().WaitAsync(TimeSpan.FromSeconds(60));
        await discord.Identified.Task.WaitAsync(TimeSpan.FromSeconds(15));
        connected = true;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAIL bot connects to the loopback gateway: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        failures++;
    }

    if (connected)
    {
        await CheckAsync("owner events", async () =>
        {
            if (!bot.IsOwnerAssembly(typeof(SmokeOwnerEvents).Assembly)) return "the app's own assembly isn't the owner";
            // READY on the gateway raises ShardConnected for shard 0; a direct raise for shard 7
            if (!await Smoke.EventuallyAsync(() => SmokeOwnerEvents.Seen.Contains("connected:0"))) return "no ShardConnected from READY";
            bot.RaiseShardConnected(7);
            if (!await Smoke.EventuallyAsync(() => SmokeOwnerEvents.Seen.Contains("connected:7"))) return "no ShardConnected for shard 7";
            return SmokeOwnerEvents.Bots.All(b => ReferenceEquals(b, bot)) ? null : "a handler got another bot";
        });

        await CheckAsync("raw event path", async () =>
        {
            await discord.DispatchAsync("SMOKE_EVENT", """{"value":"raw-1"}""");
            if (!await Smoke.EventuallyAsync(() => rawEvents.Any(e => e.Name == "SMOKE_EVENT"))) return "RawEventReceived didn't get it";
            RawGatewayEvent received = rawEvents.First(e => e.Name == "SMOKE_EVENT");
            if (received.Data.GetProperty("value").GetString() != "raw-1") return "the data changed";
            if (!await Smoke.EventuallyAsync(() => SmokeOwnerEvents.Seen.Contains("raw:SMOKE_EVENT:raw-1"))) return "the [OnRawEvent] handler didn't get it";
            return rawEvents.Any(e => e.Name == "READY") ? null : "READY wasn't passed on raw";
        });

        await CheckAsync("MapCommand lists", async () =>
        {
            await discord.DispatchAsync("INTERACTION_CREATE", FakeDiscord.Command("201", 3, "smoke-listed"));
            if (!await Smoke.EventuallyAsync(() => listedRuns.Contains("3"))) return "the mapped command didn't run in a listed server";
            await discord.DispatchAsync("INTERACTION_CREATE", FakeDiscord.Command("202", 4, "smoke-listed"));
            if (!await Smoke.EventuallyAsync(() => discord.Sent("smoke: not in the list"))) return "a server outside the list wasn't refused";
            return listedRuns.SequenceEqual(["3"]) ? null : $"ran for: {string.Join(",", listedRuns)}";
        });

        await CheckAsync("ShardContext", async () =>
        {
            await discord.DispatchAsync("INTERACTION_CREATE", FakeDiscord.Command("301", 3, "smoke-shard"));
            if (!await Smoke.EventuallyAsync(() => discord.Sent("smoke-shard none"))) return "a server without sharing got shard data or no reply";
            bot.ShareShardData(3, ShardSharePermission.Id);
            await discord.DispatchAsync("INTERACTION_CREATE", FakeDiscord.Command("302", 3, "smoke-shard"));
            return await Smoke.EventuallyAsync(() => discord.Sent("smoke-shard 0 of 1")) ? null : "the shared ID didn't reach the handler";
        });

        await CheckAsync("generated handlers with HandlerServices and HandlerInstances", async () =>
        {
            await discord.DispatchAsync("INTERACTION_CREATE", FakeDiscord.Command("401", 3, "injected"));
            await discord.DispatchAsync("INTERACTION_CREATE", FakeDiscord.Command("402", 3, "injected"));
            if (!await Smoke.EventuallyAsync(() => discord.Count("service:smoke-service") >= 2)) return "the injected service didn't reach both calls";
            SmokeInjected[] mine = SmokeInjected.Created.Where(i => ReferenceEquals(i.Bot, bot)).ToArray();
            if (mine.Length != 1) return $"{mine.Length} instances for one bot";

            // HandlerInstances directly: one instance per bot, each from its own services
            using DiscordBot a = DiscordBot.NewBuilder().WithToken("x").WithServices(new SmokeServices(new SmokeService("a"))).Build();
            using DiscordBot b = DiscordBot.NewBuilder().WithToken("x").WithServices(new SmokeServices(new SmokeService("b"))).Build();
            HandlerInstances<SmokeInjected> instances = new(services => new SmokeInjected(services.Get<SmokeService>(), services.Get<DiscordBot>()));
            SmokeInjected a1 = instances.For(a), a2 = instances.For(a), b1 = instances.For(b);
            if (!ReferenceEquals(a1, a2) || ReferenceEquals(a1, b1)) return "instances aren't one per bot";
            if (a1.Service.Name != "a" || b1.Service.Name != "b" || !ReferenceEquals(a1.Bot, a)) return "an instance was built from another bot's services";
            HandlerInstances<SmokeNeedsMissing> missing = new(services => new SmokeNeedsMissing(services.Get<SmokeMissingService>()));
            try
            {
                missing.For(a);
                return "a missing service didn't fail";
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        });

        await CheckAsync("global command list with [Global(AllowDMs = true)]", async () =>
        {
            // Sent at start with the default registration (Global): every unlimited command, the marked one with DMs
            if (!await Smoke.EventuallyAsync(() => discord.LastBody("PUT", "/applications/900/commands") is not null)) return "no global list was sent";
            using JsonDocument list = JsonDocument.Parse(discord.LastBody("PUT", "/applications/900/commands")!);
            JsonElement[] commands = list.RootElement.EnumerateArray().ToArray();
            if (!commands.Any(c => c.GetProperty("name").GetString() == "hello")) return "the global list lacks an unmarked command";
            JsonElement marked = commands.FirstOrDefault(c => c.GetProperty("name").GetString() == "smoke-global");
            if (marked.ValueKind != JsonValueKind.Object) return "the global list lacks the [Global] command";
            return marked.TryGetProperty("contexts", out JsonElement contexts) && contexts.EnumerateArray().Select(c => c.GetInt32()).SequenceEqual([0, 1])
                ? null
                : $"the [Global] command doesn't allow DMs: {marked}";
        });

        await CheckAsync("application flags", async () =>
        {
            ApplicationInfo? info = await bot.GetApplicationInfoAsync();
            const ApplicationFlags expected = ApplicationFlags.GatewayGuildMembersLimited | ApplicationFlags.GatewayMessageContentLimited;
            return info?.Flags == expected ? null : $"read {info?.Flags}";
        });

        await CheckAsync("bulk delete", async () =>
        {
            // Two recent messages (one given twice) and one from 2015, which is too old to bulk delete
            ulong now = (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1_420_070_400_000) << 22;
            string first = (now + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), second = (now + 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
            BulkDeleteResult result = await bot.BulkDeleteMessagesAsync("4", [first, second, first, "1"]);
            if (!result.Deleted.SequenceEqual([now + 1, now + 2]) || !result.TooOld.SequenceEqual([1UL])) return $"deleted [{string.Join(",", result.Deleted)}], too old [{string.Join(",", result.TooOld)}]";
            string? body = discord.LastBody("POST", "/channels/4/messages/bulk-delete");
            return body is not null && body.Contains($"\"{first}\"", StringComparison.Ordinal) && body.Contains($"\"{second}\"", StringComparison.Ordinal) && !body.Contains("\"1\"", StringComparison.Ordinal)
                ? null
                : $"sent {body ?? "nothing"}";
        });

        await CheckAsync("channel positions", async () =>
        {
            await bot.ModifyChannelPositionsAsync(3, [new ChannelPosition(5, Position: 1), new ChannelPosition(6, Position: 0, LockPermissions: true, ParentId: 7)]);
            string? body = discord.LastBody("PATCH", "/guilds/3/channels");
            return body is not null && body.Contains("\"id\":\"5\"", StringComparison.Ordinal) && body.Contains("\"parent_id\":\"7\"", StringComparison.Ordinal) && body.Contains("\"lock_permissions\":true", StringComparison.Ordinal)
                ? null
                : $"sent {body ?? "nothing"}";
        });

        await CheckAsync("poll voters", async () =>
        {
            DiscordUser[] voters = (await bot.GetPollVotersAsync(4UL, 9UL, 1)).ToArray();
            return voters is [{ Id: 56, Username: "voter" }] ? null : $"got {voters.Length} voters";
        });

        await CheckAsync("threads", async () =>
        {
            DiscordChannel? made = await bot.CreateThreadAsync(4UL, "smoke-thread");
            if (made is not { Id: 77, Parent_Id: 4, Thread_Metadata: not null }) return $"made {made?.Id}";
            if (discord.LastBody("POST", "/channels/4/threads") is not { } sent || !sent.Contains("\"name\":\"smoke-thread\"", StringComparison.Ordinal)) return "the thread request wasn't sent as built";
            DiscordChannel[] active = (await bot.GetActiveThreadsAsync(3UL)).ToArray();
            DiscordChannel[] archived = (await bot.GetArchivedThreadsAsync(4UL)).ToArray();
            return active is [{ Id: 77 }] && archived is [{ Id: 77 }] ? null : $"{active.Length} active, {archived.Length} archived";
        });

        await CheckAsync("statistics", () =>
        {
            BotStatistics stats = bot.GetStatistics();
            return Task.FromResult(stats.RestCalls > 0 && stats.Timestamp != default ? null : $"{stats.RestCalls} REST calls counted");
        });
    }

    try
    {
        await bot.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAIL bot stops: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        failures++;
    }
}

// ----- The cluster's encryption and signing, and a signed round trip on loopback -----

await CheckAsync("ClusterCrypto and ClusterAuth round trip", async () =>
{
    ClusterCrypto.ThrowIfUnsupported();
    using ECDiffieHellman client = ClusterCrypto.NewKeyPair();
    using ECDiffieHellman server = ClusterCrypto.NewKeyPair();
    byte[] clientKey = client.PublicKey.ExportSubjectPublicKeyInfo(), serverKey = server.PublicKey.ExportSubjectPublicKeyInfo();
    string session = ClusterCrypto.NewSessionId();
    (byte[] toServer, byte[] toClient) = ClusterCrypto.DeriveKeys(client, serverKey, clientKey, serverKey, session);
    (byte[] serverToServer, byte[] serverToClient) = ClusterCrypto.DeriveKeys(server, clientKey, clientKey, serverKey, session);
    if (!toServer.AsSpan().SequenceEqual(serverToServer) || !toClient.AsSpan().SequenceEqual(serverToClient)) return "the two sides derived different keys";

    long now = ClusterAuth.NowMs();
    string nonce = ClusterAuth.NewNonce();
    byte[] context = ClusterCrypto.RequestContext("POST", "/echo", now, nonce);
    byte[] sealedBody = ClusterCrypto.Encrypt(toServer, "smoke body"u8, context);
    if (ClusterCrypto.Decrypt(serverToServer, sealedBody, context) is not { } opened || Encoding.UTF8.GetString(opened) != "smoke body") return "the body didn't decrypt";
    if (ClusterCrypto.Decrypt(serverToServer, sealedBody, ClusterCrypto.RequestContext("POST", "/other", now, nonce)) is not null) return "a body moved to another path decrypted";

    string secret = ClusterAuth.DeriveSecret("smoke-token");
    byte[] signing = ClusterAuth.KeyFromSecret(secret);
    string signature = ClusterAuth.SignRequest(signing, "POST", "/echo", now, nonce, "body"u8, session);
    if (!ClusterAuth.SignatureMatches(signature, ClusterAuth.SignRequest(signing, "POST", "/echo", now, nonce, "body"u8, session))) return "a signature didn't match itself";
    if (ClusterAuth.SignatureMatches(signature, ClusterAuth.SignRequest(signing, "POST", "/echo", now, nonce, "changed"u8, session))) return "a changed body matched";

    // A real exchange: session agreed, the request encrypted and signed, the answer checked
    using ShardHttpServer http = new("http://127.0.0.1:0", secret);
    http.Map("POST", "/echo", r => http.RespondAsync(r, 200, http.ReadJson<UnregisterRequest>(r)));
    http.Start();
    string url = $"http://127.0.0.1:{http.Port}/echo";
    using ShardHttpClient member = new(secret);
    UnregisterRequest? echo = await member.PostAsync<UnregisterRequest, UnregisterRequest>(url, new UnregisterRequest("smoke-worker"));
    if (echo?.ProcessId != "smoke-worker") return "the echo didn't come back";
    using ShardHttpClient outsider = new(ClusterAuth.DeriveSecret("another-token"));
    try
    {
        await outsider.PostAsync<UnregisterRequest, UnregisterRequest>(url, new UnregisterRequest("outsider"));
        return "a caller with another key was answered";
    }
    catch (ClusterHttpException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
    {
        // The host refuses a request it can't verify with an unsigned 401
        return null;
    }
    catch (ClusterHttpException ex)
    {
        return $"a caller with another key was refused with {(int)ex.StatusCode}, not 401: {ex.Message}";
    }
});

// ----- The host on loopback, over https with its own certificate and over plain http with encryption -----

await CheckAsync("hosting over https with a self-signed certificate and pin trust", async () =>
{
    string folder = Path.Combine(Path.GetTempPath(), "sdn-aot-smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    string pfx = Path.Combine(folder, "host.pfx");
    string key = ServerHosting.NewClientKey();
    try
    {
        await using ServerHosting host = await Smoke.StartHostAsync(port => new ServerHostingOptions { ListenAddress = $"https://127.0.0.1:{port}/", SelfSignedCertificatePath = pfx }, key);
        if (host.CertificateFingerprint is not { } fingerprint) return "the host has no certificate";
        using DiscordBot pinned = DiscordBot.NewBuilder().WithToken(key).WithRawMode().WithProxy(false)
            .WithApiBaseUrl(host.RestAddress).WithGatewayUrl(host.GatewayAddress).WithHostCertificatePin(fingerprint).Build();
        RawRestResponse me = await pinned.SendRawRestAsync(HttpMethod.Get, "/users/@me");
        if (me.StatusCode != 200 || !Encoding.UTF8.GetString(me.Body).Contains("smoke-host-bot", StringComparison.Ordinal)) return $"the pinned call got {me.StatusCode}";
        // The gateway over wss with the same pin: the bot logs in through the host
        await pinned.StartAsync();
        bool loggedIn = await Smoke.EventuallyAsync(() => host.Clients.Any(c => c.ConnectedSessions == 1));
        await pinned.StopAsync();
        if (!loggedIn) return "the pinned gateway login didn't reach the host";

        using DiscordBot unpinned = DiscordBot.NewBuilder().WithToken(key).WithRawMode().WithProxy(false)
            .WithApiBaseUrl(host.RestAddress).WithGatewayUrl(host.GatewayAddress).Build();
        try
        {
            RawRestResponse refused = await unpinned.SendRawRestAsync(HttpMethod.Get, "/users/@me");
            return $"a call without the pin got {refused.StatusCode}";
        }
        catch (HttpRequestException ex)
        {
            // The self-signed certificate isn't trusted without the pin
            for (Exception? e = ex; e is not null; e = e.InnerException)
            {
                if (e is System.Security.Authentication.AuthenticationException) return null;
            }
            return $"refused for another reason: {ex.Message}";
        }
    }
    finally
    {
        // Only what this check made: the certificate file the host wrote, then the empty folder. A failure here is
        // reported but never replaces the check's own result
        try
        {
            if (File.Exists(pfx)) File.Delete(pfx);
            Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Left a folder with files in it: {folder} ({ex.GetType().Name})");
        }
    }
});

await CheckAsync("hosting over plain http with EncryptPlainConnections and RequireEncryption", async () =>
{
    string key = ServerHosting.NewClientKey();
    await using ServerHosting host = await Smoke.StartHostAsync(port => new ServerHostingOptions { ListenAddress = $"http://127.0.0.1:{port}/", RequireEncryption = true }, key);

    using HttpClient plain = new(new SocketsHttpHandler { UseProxy = false });
    plain.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + key);
    using (HttpResponseMessage refused = await plain.GetAsync($"{host.RestAddress}/users/@me"))
    {
        if (refused.StatusCode != HttpStatusCode.Unauthorized || !refused.Headers.TryGetValues(HostEncryption.ErrorHeader, out IEnumerable<string>? why) || !why.Contains("required"))
            return $"a plain call got {(int)refused.StatusCode}";
    }

    using DiscordBot encrypted = DiscordBot.NewBuilder().WithToken(key).WithRawMode().WithProxy(false)
        .WithApiBaseUrl(host.RestAddress).WithGatewayUrl(host.GatewayAddress).WithEncryptedPlainConnections().Build();
    RawRestResponse me = await encrypted.SendRawRestAsync(HttpMethod.Get, "/users/@me");
    if (me.StatusCode != 200 || !Encoding.UTF8.GetString(me.Body).Contains("smoke-host-bot", StringComparison.Ordinal)) return $"the encrypted call got {me.StatusCode}";

    // The gateway too: an encrypted login gets READY
    using GatewayClient gateway = new(key, DiscordIntents.Guilds, json, gatewayUri: GatewayClient.CreateGatewayUri(host.GatewayAddress), followResumeUrl: false,
        useProxy: false, hostEncryption: HostEncryptionClient.Create(true, null, new Uri(host.GatewayAddress)));
    TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    gateway.Connected += (_, _) => ready.TrySetResult();
    await gateway.ConnectAsync(CancellationToken.None);
    await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
    bool counted = await Smoke.EventuallyAsync(() => host.Clients.Any(c => c.ConnectedSessions == 1));
    await gateway.DisconnectAsync();
    return counted ? null : "the host didn't count the encrypted session";
});

// ----- A connection's gateway send budget -----

await CheckAsync("gateway send budget", async () =>
{
    // A clock the check moves by hand: a stall of the machine between two steps can't end the window early
    SmokeClock clock = new();
    TimeSpan window = TimeSpan.FromMilliseconds(500);
    using GatewaySendBudget budget = new(limit: 2, window: window, maxWaitingPerServer: 1, time: clock);
    ConcurrentQueue<GatewayTicket> granted = new();
    budget.Granted = granted.Enqueue;
    GatewayTicket client = new(5, GatewayPriority.Client);

    if (!budget.WaitAsync(client, ct).IsCompletedSuccessfully || !budget.WaitAsync(client, ct).IsCompletedSuccessfully) return "sends within the limit waited";
    Task waiting = budget.WaitAsync(client, ct).AsTask(); // over the limit: waits for room
    ValueTask oneTooMany = budget.WaitAsync(client, ct);   // the server's queue is full
    if (!oneTooMany.IsFaulted || oneTooMany.AsTask().Exception?.InnerException is not GatewaySendDroppedException) return "a send past the server's queue wasn't refused";
    Task own = budget.WaitAsync(GatewayTicket.Own(), ct).AsTask(); // the bot's own send, queued after the client's
    if (waiting.IsCompleted || budget.Waiting != 2) return "sends over the limit didn't wait";

    clock.Advance(window); // the window passes: the two sends waiting for room are granted
    await Task.WhenAll(waiting, own).WaitAsync(TimeSpan.FromSeconds(10));
    GatewayTicket[] order = granted.ToArray();
    if (order.Length != 2 || order[0] != GatewayTicket.Own() || order[1] != client) return $"granted in the wrong order: {string.Join(", ", order)}";
    budget.Dispose();
    ValueTask afterDispose = budget.WaitAsync(client, ct);
    return afterDispose.IsFaulted && afterDispose.AsTask().Exception?.InnerException is ObjectDisposedException ? null : "a send after Dispose wasn't refused";
});

// ----- A distributed cluster on loopback: an original coordinator and one worker -----

await CheckAsync("coordinator and worker: heartbeats, their replies and the cluster state", async () =>
{
    string secret = ClusterAuth.DeriveSecret("smoke-token");
    NativeLogger quiet = new(LogLevel.Error);
    // Fast timings that pass the same checks as the defaults
    ClusterTimings timings = new()
    {
        HeartbeatInterval = TimeSpan.FromMilliseconds(50),
        RequestTimeout = TimeSpan.FromMilliseconds(500),
        SearchAfter = TimeSpan.FromMilliseconds(400),
        SearchInterval = TimeSpan.FromMilliseconds(100),
        QuorumWindow = TimeSpan.FromMilliseconds(500),
        Lease = TimeSpan.FromMilliseconds(1000),
        DropAfter = TimeSpan.FromMilliseconds(2500),
        StartupGrace = TimeSpan.FromMilliseconds(2200),
        OriginalProbeInterval = TimeSpan.FromMilliseconds(100),
        BalanceInterval = TimeSpan.FromHours(1),
        BalanceCooldown = TimeSpan.FromHours(1),
        StepDownLinger = TimeSpan.FromMilliseconds(500),
        IdentifySpacing = TimeSpan.Zero
    };
    (ShardCoordinator coordinator, string coordinatorUrl) = await Smoke.OnFreePortAsync(url => new ShardCoordinator(new CoordinatorSetup
    {
        Server = new ShardHttpServer(url, secret, quiet),
        OwnsServer = true,
        Client = new ShardHttpClient(secret),
        OwnsClient = true,
        Id = ShardCoordinator.OriginalCoordinatorId,
        Url = url,
        Logger = quiet,
        TotalShards = 2,
        Timings = timings
    }), c => c.StartAsync(), c => c.Dispose());
    SmokeShardHost host = new();
    DistributedWorker? worker = null;
    using ShardHttpClient member = new(secret);
    try
    {
        // Hand-built heartbeats: the first reply carries a token and no lease (the coordinator and this process are 2
        // members, and a process counts only once it echoes a token); the next, echoing it, gets a lease. So the reply's
        // token and the heartbeat's echo both go through the JSON. The echo also names the coordinator and term that sent
        // the token (this same coordinator, so its startup wait isn't started again), which puts those fields through too.
        WorkerHeartbeat beat = new("smoke-echo", "http://127.0.0.1:9", 0, null, [], 2, [], new WorkerMetrics(0, 0, []), "0123456789ABCDEF0123456789ABCDEF", 1, StartedAt: ClusterAuth.NowMs());
        HeartbeatReply? first = await member.PostAsync<WorkerHeartbeat, HeartbeatReply>(coordinatorUrl + "/heartbeat", beat);
        if (first is not { LeaseGranted: false, Token: not null }) return $"the first heartbeat's reply: lease {first?.LeaseGranted}, token {first?.Token}";
        HeartbeatReply? echoed = await member.PostAsync<WorkerHeartbeat, HeartbeatReply>(coordinatorUrl + "/heartbeat", beat with { Sequence = 2, Echo = first.Token, EchoCoordinator = first.CoordinatorId, EchoTerm = first.Term });
        if (echoed is not { LeaseGranted: true, Token: not null }) return $"the heartbeat echoing its token got: lease {echoed?.LeaseGranted}, token {echoed?.Token}";

        (worker, _) = await Smoke.OnFreePortAsync(url => new DistributedWorker(secret, quiet, "smoke-worker", url, coordinatorUrl, host, ownsHost: false, timings),
            w => w.StartAsync(), w => w.Dispose());
        // The worker's heartbeats (each echoing the latest token) get replies that grant it both shards
        if (!await Smoke.EventuallyAsync(() => host.GetShardIds().Length == 2)) return $"the worker runs [{string.Join(",", host.GetShardIds())}], not both shards";

        // A later heartbeat reports them running; the coordinator's state shows it
        DateTime until = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            ClusterState? state = await member.GetAsync<ClusterState>(coordinatorUrl + "/cluster");
            if (state is { TotalShards: 2, HealthyShards: 2, CoordinatorId: ShardCoordinator.OriginalCoordinatorId }
                && state.Nodes.Any(n => n.ProcessId == "smoke-worker" && n.RunningShards.Order().SequenceEqual([0, 1])))
                return null;
            if (DateTime.UtcNow > until) return $"the cluster state never showed both shards running: {state?.HealthyShards} healthy";
            await Task.Delay(50);
        }
    }
    finally
    {
        // Each step on its own: one that throws neither skips the rest nor replaces the check's result
        if (worker is not null)
        {
            await Smoke.CleanUpAsync("stop the worker", () => worker.StopAsync());
            await Smoke.CleanUpAsync("dispose the worker", () => { worker.Dispose(); return Task.CompletedTask; });
        }
        await Smoke.CleanUpAsync("stop the coordinator", () => coordinator.StopAsync());
        await Smoke.CleanUpAsync("dispose the coordinator", () => { coordinator.Dispose(); return Task.CompletedTask; });
    }
});

// ----- Where attribute commands are registered -----

Check("[Global] and WithCommandRegistration", () =>
{
    using DiscordBot global = DiscordBot.NewBuilder().WithToken("x").Build();
    using DiscordBot perServer = DiscordBot.NewBuilder().WithToken("x").WithCommandRegistration(CommandRegistration.PerServer).Build();
    string[] everything = global.GlobalDefinitions().Select(d => d.name).ToArray();
    string[] marked = perServer.GlobalDefinitions().Select(d => d.name).ToArray();
    // Global (the default) lists every unlimited command; PerServer lists only the [Global] one
    return everything.Contains("hello") && everything.Contains("smoke-global") && marked.SequenceEqual(["smoke-global"]);
});

// Last: RemoveCommands makes the library's registries forget this program's assembly for the whole process
Check("RemoveCommands takes an assembly's commands and handlers off", () =>
{
    System.Reflection.Assembly own = typeof(SmokeCommands).Assembly;
    using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
    if (bot.GlobalDefinitions().Length == 0) return false;
    int removed = bot.RemoveCommands(own);
    return removed > 0 && bot.GlobalDefinitions().Length == 0 && !GeneratedRegistry.Providers.Any(p => p.GetType().Assembly == own);
});

Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;

/// <summary>A clock that only moves when <see cref="Advance"/> is called, and fires the timers that fall due.</summary>
internal sealed class SmokeClock : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<SmokeTimer> _timers = [];
    private long _ticks = TimeSpan.TicksPerDay;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_lock) return _ticks;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock) return DateTimeOffset.UnixEpoch.AddTicks(_ticks);
    }

    public void Advance(TimeSpan by)
    {
        List<SmokeTimer> due;
        lock (_lock)
        {
            _ticks += by.Ticks;
            due = _timers.Where(t => t.Due <= _ticks).OrderBy(t => t.Due).ToList();
            foreach (SmokeTimer timer in due) _timers.Remove(timer);
        }
        foreach (SmokeTimer timer in due) timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        SmokeTimer timer = new(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class SmokeTimer(SmokeClock clock, TimerCallback callback, object? state) : ITimer
    {
        public long Due { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._lock)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = clock._ticks + dueTime.Ticks;
                clock._timers.Add(this);
            }
            return true;
        }

        public void Dispose()
        {
            lock (clock._lock) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>JSON through the library's options, which carry its source-generated metadata.</summary>
internal static class SmokeJson
{
    private const string Why = "The options carry the library's source-generated resolver and reflection-based JSON is off (the first check proves it), so each type is read from generated metadata; a type without any fails its check, which is what the smoke test is for.";

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = Why)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = Why)]
    public static T? From<T>(string text, JsonSerializerOptions options) => JsonSerializer.Deserialize<T>(text, options);

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = Why)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = Why)]
    public static string To<T>(T value, JsonSerializerOptions options) => JsonSerializer.Serialize(value, options);
}

internal static class Smoke
{
    public static async Task<bool> EventuallyAsync(Func<bool> condition, double seconds = 15)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until) return false;
            await Task.Delay(20);
        }
        return true;
    }

    /// <summary>
    /// Something made for a free loopback address (http://127.0.0.1:port) and started there; if the port was taken
    /// meanwhile, it is disposed and made again on another, a few times.
    /// </summary>
    public static async Task<(T Item, string Url)> OnFreePortAsync<T>(Func<string, T> make, Func<T, Task> start, Action<T> dispose)
    {
        for (int attempt = 1; ; attempt++)
        {
            int port;
            using (TcpListener probe = new(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            string url = $"http://127.0.0.1:{port}";
            T item = make(url);
            try
            {
                await start(item);
                return (item, url);
            }
            catch (Exception ex)
            {
                // The item is disposed whether the start is tried again or not, so the last one isn't left behind
                dispose(item);
                if (attempt >= 5 || !PortTaken(ex)) throw;
            }
        }
    }

    /// <summary>True when the failure is a port that was taken between picking and binding it.</summary>
    private static bool PortTaken(Exception ex) => ex switch
    {
        SocketException socket => socket.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied,
        HttpListenerException => true,
        _ => ex.InnerException is { } inner && PortTaken(inner),
    };

    /// <summary>One cleanup step, bounded. A failure is printed and never thrown, so it can't replace a check's result.</summary>
    public static async Task CleanUpAsync(string what, Func<Task> step)
    {
        try
        {
            await step().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Cleanup failed ({what}): {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
    }

    /// <summary>A host on a free loopback port, with one client in server 10; a port taken meanwhile is tried again.</summary>
    public static async Task<ServerHosting> StartHostAsync(Func<int, ServerHostingOptions> options, string key)
    {
        for (int attempt = 1; ; attempt++)
        {
            int port;
            using (TcpListener probe = new(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            ServerHosting host = new(options(port), new SmokeHostBackend(), new NativeLogger(LogLevel.Error));
            host.AddClient(key, SmokeHostBackend.Guild, "Smoke");
            try
            {
                await host.StartAsync(CancellationToken.None);
                return host;
            }
            catch (Exception ex)
            {
                // Disposed whether the start is tried again or not, so the last host isn't left behind
                await host.DisposeAsync();
                if (attempt >= 5 || !PortTaken(ex)) throw;
            }
        }
    }
}

/// <summary>Discord's REST API and gateway, as much as the bot needs, on one loopback port.</summary>
internal sealed class FakeDiscord : IAsyncDisposable
{
    private const string Member = """{"user":{"id":"55","username":"sam","discriminator":"0"},"nick":null,"roles":[],"joined_at":"2024-01-01T00:00:00+00:00","deaf":false,"mute":false,"flags":0,"pending":false,"permissions":"8"}""";
    private readonly WebServer _server;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentQueue<(string Method, string Path, string Body)> _requests = new();
    private WebSocket? _socket;
    private int _sequence;

    public FakeDiscord()
    {
        _server = new WebServer("http://127.0.0.1:0/", null, HandleAsync, null);
        _server.Start();
    }

    public string Rest => $"http://127.0.0.1:{_server.Port}/api/v10";
    public string Gateway => $"ws://127.0.0.1:{_server.Port}/gateway";

    /// <summary>Set once the bot logged in and got READY.</summary>
    public TaskCompletionSource Identified { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>True if a REST call the bot made carried this text.</summary>
    public bool Sent(string text) => _requests.Any(r => r.Body.Contains(text, StringComparison.Ordinal));

    public int Count(string text) => _requests.Count(r => r.Body.Contains(text, StringComparison.Ordinal));

    /// <summary>The body of the last call with this method to a path ending so, or null when there was none.</summary>
    public string? LastBody(string method, string pathEnd)
        => _requests.Where(r => r.Method == method && r.Path.EndsWith(pathEnd, StringComparison.Ordinal)).Select(r => r.Body).LastOrDefault();

    // A public thread in channel 4 of server 3
    private const string Thread = """{"id":"77","type":11,"guild_id":"3","parent_id":"4","name":"smoke-thread","thread_metadata":{"archived":false,"auto_archive_duration":1440,"archive_timestamp":"2024-01-01T00:00:00+00:00","locked":false}}""";

    public static string Command(string id, ulong guildId, string name)
        => $$$"""{"id":"{{{id}}}","token":"token-{{{id}}}","application_id":"900","type":2,"guild_id":"{{{guildId}}}","channel_id":"4","member":{{{Member}}},"data":{"id":"7{{{id}}}","name":"{{{name}}}","type":1}}""";

    public Task DispatchAsync(string name, string data)
        => SendAsync($$$"""{"op":0,"s":{{{Interlocked.Increment(ref _sequence)}}},"t":"{{{name}}}","d":{{{data}}}}""");

    private async Task SendAsync(string payload)
    {
        WebSocket socket = _socket ?? throw new InvalidOperationException("The bot isn't connected.");
        await _sendLock.WaitAsync();
        try
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
            await socket.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, limit.Token);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task HandleAsync(WebServerRequest request, CancellationToken ct)
    {
        if (request.IsWebSocketRequest)
        {
            using WebSocket? socket = await request.AcceptWebSocketAsync();
            if (socket is not null) await RunGatewayAsync(socket, ct);
            return;
        }
        byte[] body = await request.ReadBodyAsync(1024 * 1024) ?? [];
        _requests.Enqueue((request.Method, request.Path, Encoding.UTF8.GetString(body)));
        string reply = request.Path switch
        {
            // The Server Members and Message Content intents, turned on for a bot in fewer than 100 servers
            _ when request.Path.EndsWith("/applications/@me", StringComparison.Ordinal) => """{"id":"900","name":"smoke","flags":557056}""",
            _ when request.Path.Contains("/polls/", StringComparison.Ordinal) => """{"users":[{"id":"56","username":"voter","discriminator":"0"}]}""",
            _ when request.Method == "POST" && request.Path.EndsWith("/channels/4/threads", StringComparison.Ordinal) => Thread,
            _ when request.Path.Contains("/threads/active", StringComparison.Ordinal) || request.Path.Contains("/threads/archived/", StringComparison.Ordinal)
                => "{\"threads\":[" + Thread + "],\"members\":[],\"has_more\":false}",
            _ when request.Path.EndsWith("/gateway/bot", StringComparison.Ordinal) => """{"url":"wss://gateway.discord.gg","shards":1,"session_start_limit":{"total":1000,"remaining":999,"reset_after":60000,"max_concurrency":1}}""",
            _ when request.Path.EndsWith("/users/@me", StringComparison.Ordinal) => """{"id":"901","username":"smoke-bot","discriminator":"0","bot":true}""",
            _ when request.Path.Contains("/commands", StringComparison.Ordinal) => "[]",
            _ => "{}",
        };
        await request.RespondAsync(200, Encoding.UTF8.GetBytes(reply), "application/json");
    }

    private async Task RunGatewayAsync(WebSocket socket, CancellationToken ct)
    {
        _socket = socket;
        byte[] buffer = new byte[256 * 1024];
        try
        {
            await SendAsync("""{"op":10,"d":{"heartbeat_interval":41250},"s":null,"t":null}""");
            while (!ct.IsCancellationRequested)
            {
                int length = 0;
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
                    length += part.Count;
                } while (!part.EndOfMessage && length < buffer.Length);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                    return;
                }
                using JsonDocument frame = JsonDocument.Parse(buffer.AsMemory(0, length));
                int op = frame.RootElement.GetProperty("op").GetInt32();
                if (op == 1)
                {
                    await SendAsync("""{"op":11,"d":null,"s":null,"t":null}""");
                }
                else if (op == 2)
                {
                    await DispatchAsync("READY", $$$"""{"v":10,"session_id":"smoke-session","resume_gateway_url":"{{{Gateway}}}","user":{"id":"901","username":"smoke-bot","discriminator":"0","bot":true},"guilds":[],"application":{"id":"900","flags":557056}}""");
                    Identified.TrySetResult();
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The bot went away or the server is stopping
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _sendLock.Dispose();
    }
}

/// <summary>What the host needs from a bot: REST answered from a table, gateway sends and commands accepted.</summary>
internal sealed class SmokeHostBackend : IHostBackend
{
    public const ulong Guild = 10;

    private sealed class NoScope : IDisposable
    {
        public void Dispose() { }
    }

    private static readonly Dictionary<string, string> Replies = new(StringComparer.Ordinal)
    {
        ["GET /users/@me"] = """{"id":"500","username":"smoke-host-bot","discriminator":"0","bot":true}""",
        ["GET /guilds/10?with_counts=true"] = """{"id":"10","name":"Smoke","owner_id":"1","roles":[],"approximate_member_count":3}""",
        ["GET /guilds/10/channels"] = """[{"id":"100","type":0,"guild_id":"10","name":"general"}]""",
        ["GET /guilds/10/threads/active"] = """{"threads":[],"members":[]}""",
        ["GET /guilds/10/members/500"] = """{"user":{"id":"500"},"roles":[],"joined_at":"2024-01-01T00:00:00Z"}""",
    };

    public SmokeHostBackend()
    {
        Commands = new GuildCommandRegistry(_ => [], () => [], _ => true, (g, m, route, body, token) => RestAsync(g, m, route, body, "application/json", null, token),
            _ => Task.FromResult("900"), () => new NoScope(), new NativeLogger(LogLevel.Error));
    }

    public GuildCommandRegistry Commands { get; }

    public bool OwnerHandlesComponent(ulong guildId, string customId) => false;

    public Task<RawRestResponse> RestAsync(ulong guildId, HttpMethod method, string route, ReadOnlyMemory<byte> body, string? contentType, string? reason, CancellationToken ct)
    {
        string reply = Replies.TryGetValue($"{method.Method} {route}", out string? known) ? known : route.EndsWith("/commands", StringComparison.Ordinal) ? "[]" : "{}";
        return Task.FromResult(new RawRestResponse { StatusCode = 200, Body = Encoding.UTF8.GetBytes(reply), ContentType = "application/json" });
    }

    public Task GatewayAsync(ulong guildId, int opcode, ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;

    public Task<string> ApplicationIdAsync(CancellationToken ct) => Task.FromResult("900");
}

/// <summary>Runs a worker's shards without connecting anywhere: it only records which it was told to run.</summary>
internal sealed class SmokeShardHost : IShardHost
{
    private readonly ConcurrentDictionary<int, byte> _running = new();

    public int[] GetShardIds() => _running.Keys.Order().ToArray();

    public ShardInfo[] GetAllShardInfos() => [];

    public Task StartAsync(int shardId, int totalShards, CancellationToken ct)
    {
        _running.TryAdd(shardId, 0);
        return Task.CompletedTask;
    }

    public Task StopShardAsync(int shardId)
    {
        _running.TryRemove(shardId, out _);
        return Task.CompletedTask;
    }

    public Task StopAllAsync()
    {
        _running.Clear();
        return Task.CompletedTask;
    }

    public void SetMaxConcurrency(int maxConcurrency) { }
}

/// <summary>A command in the global list whatever the startup setting, usable in DMs too.</summary>
[Global(AllowDMs = true)]
public static class SmokeGlobalCommands
{
    [SlashCommand("smoke-global", "Works everywhere, DMs too")]
    public static string Everywhere() => "everywhere";
}

internal sealed class RecordingHandler : HttpMessageHandler
{
    public string? LastBody { get; private set; }

    /// <summary>Forgets the last body, so a check whose call sent nothing can't pass on the one before it.</summary>
    public void Clear() => LastBody = null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
    }
}

/// <summary>Owner-only handlers: they run because this program's own assembly is the bot's owner.</summary>
public static class SmokeOwnerEvents
{
    public static readonly ConcurrentQueue<string> Seen = new();
    public static readonly ConcurrentQueue<DiscordBot> Bots = new();

    [OnShardConnected]
    public static void Connected(DiscordBot bot, ShardConnectionEvent e)
    {
        Bots.Enqueue(bot);
        Seen.Enqueue($"connected:{e.ShardId}");
    }

    [OnRawEvent("SMOKE_EVENT")]
    public static Task RawAsync(DiscordBot bot, RawGatewayEvent e)
    {
        Bots.Enqueue(bot);
        Seen.Enqueue($"raw:{e.Name}:{e.Data.GetProperty("value").GetString()}");
        return Task.CompletedTask;
    }
}

public static class SmokeShardCommands
{
    [SlashCommand("smoke-shard", "Shows the shard data shared with this server")]
    public static string Shard([ShardContext] ShardInfo? shard) => shard?.Id is int id ? $"smoke-shard {id} of {shard.Total}" : "smoke-shard none";
}

[Modal("Smoke form")]
public sealed class SmokeForm
{
    [ModalText("Name")]
    public string Name { get; set; } = "";
}

public enum SmokeColor
{
    Red,
    Green
}

public sealed class SmokeService(string name)
{
    public string Name { get; } = name;
}

public sealed class SmokeMissingService;

public sealed class SmokeServices(SmokeService service) : IServiceProvider
{
    public object? GetService(Type serviceType) => serviceType == typeof(SmokeService) ? service : null;
}

/// <summary>Built per bot by generated code, from that bot's services and the bot itself.</summary>
public sealed class SmokeInjected
{
    public static readonly ConcurrentQueue<SmokeInjected> Created = new();

    public SmokeInjected(SmokeService service, DiscordBot bot)
    {
        Service = service;
        Bot = bot;
        Created.Enqueue(this);
    }

    public SmokeService Service { get; }

    public DiscordBot Bot { get; }

    [SlashCommand("injected", "Uses a service")]
    public string Injected() => "service:" + Service.Name;
}

/// <summary>Needs a service no bot here has.</summary>
public sealed class SmokeNeedsMissing(SmokeMissingService service)
{
    public SmokeMissingService Service { get; } = service;
}

public sealed class SmokeCommands
{
    [Cooldown(5)]
    [RequireOwner]
    [SlashCommand("color", "Pick a color")]
    public string ColorAsync(SmokeColor color, int count = 2) => $"{color} {count}";

    [ButtonHandler("smoke:{id}")]
    public string TemplateAsync(ulong id) => id.ToString();

    [OnMemberJoined]
    public void Joined(SimpleDiscordNet.Events.MemberEvent e) { }

    [OnCommandError]
    public Task OnError(InteractionContext ctx, Exception ex) => ctx.RespondAsync("error");

    [ModalHandler]
    public Task SubmitAsync(InteractionContext ctx, SmokeForm form) => ctx.RespondAsync(form.Name);

    [SlashCommand("hello", "Say hello")]
    public Task HelloAsync(InteractionContext ctx, DiscordUser target, double amount) => ctx.RespondAsync($"{target.Username}: {amount}");

    [ButtonHandler("smoke_button")]
    public Task ClickAsync(InteractionContext ctx) => ctx.RespondAsync("clicked");
}
