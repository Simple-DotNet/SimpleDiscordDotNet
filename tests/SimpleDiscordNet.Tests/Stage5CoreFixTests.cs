using System.Globalization;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Round-5 fixes in the REST client, the image fields and the bot's REST methods.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage5CoreFixTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private DiscordBot Bot(DiscordBot.Builder? builder = null)
    {
        DiscordBot bot = (builder ?? DiscordBot.NewBuilder().WithToken("x")).Build();
        CoreReflection.UseStubRest(bot, _rest);
        return bot;
    }

    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    private void RespondWith(string json)
        => _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string MemberOf(string userId) => Json.Member.Replace("80351110224678912", userId, StringComparison.Ordinal);

    // ---- D1: a reaction emoji that is empty, "." or ".." never reaches the route ----

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("")]
    public async Task A_reaction_emoji_that_is_empty_or_a_dot_segment_is_refused_before_anything_is_sent(string emoji)
    {
        using DiscordBot bot = Bot();

        await Assert.ThrowsAsync<ArgumentException>(() => bot.AddReactionAsync("1", "2", emoji));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.RemoveOwnReactionAsync("1", "2", emoji));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.RemoveUserReactionAsync("1", "2", emoji, "3"));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.GetReactionsAsync("1", "2", emoji));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.RemoveAllReactionsForEmojiAsync("1", "2", emoji));

        Assert.Empty(_rest.Handler.Requests);
    }

    [Fact]
    public async Task A_real_emoji_is_still_sent_escaped()
    {
        using DiscordBot bot = Bot();
        RespondWith("{}");

        await bot.AddReactionAsync("1", "2", "\U0001F44D");

        HttpRequestMessage sent = Assert.Single(_rest.Handler.Requests);
        Assert.Equal("/api/v10/channels/1/messages/2/reactions/%F0%9F%91%8D/@me", sent.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task A_typed_route_with_a_dot_segment_is_refused_whatever_wrote_it()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _rest.Rest.GetAsync<DiscordUser>("/users/../1", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => _rest.Rest.GetAsync<DiscordUser>("/users/%2e%2E/1", CancellationToken.None));
        Assert.Empty(_rest.Handler.Requests);
        // Dots inside a segment, and a query that has dots, are ordinary
        Assert.False(RestClient.HasDotSegment("/users/a..b?x=../y"));
    }

    // ---- D2: 0 is a valid cursor ----

    [Fact]
    public async Task A_zero_cursor_is_accepted_where_Discord_documents_it_and_junk_is_still_refused()
    {
        using DiscordBot bot = Bot();
        RespondWith("[]");

        await bot.ListGuildMembersAsync("1", 10, after: "0");
        await bot.GetMessagesAsync(5UL, 10, after: 0UL);

        Assert.Equal(2, _rest.Handler.Requests.Count);
        Assert.Contains("after=0", _rest.Handler.Requests[0].RequestUri!.Query, StringComparison.Ordinal);
        Assert.Contains("after=0", _rest.Handler.Requests[1].RequestUri!.Query, StringComparison.Ordinal);

        foreach (string junk in new[] { "abc", "-1", "1/2", "1&x=2", "", " 1", "1.5" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => bot.ListGuildMembersAsync("1", 10, after: junk));
            await Assert.ThrowsAsync<ArgumentException>(() => bot.GetMessagesAsync("5", 10, before: junk));
        }
        Assert.Equal(2, _rest.Handler.Requests.Count);
    }

    // ---- D3: a members page isn't lost to the guild read, and raw mode doesn't make it ----

    [Fact]
    public async Task A_members_page_comes_back_when_the_read_of_its_server_fails()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = request => request.RequestUri!.AbsolutePath.EndsWith("/members", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[" + MemberOf("11") + "]", Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };

        DiscordMember[] page = [.. await bot.ListGuildMembersAsync("1", 10)];

        Assert.Single(page);
        Assert.Null(page[0].Guild is { Name.Length: > 0 } ? page[0].Guild : null);
        Assert.Equal(2, _rest.Handler.Requests.Count); // the members, and the server it tried to read
    }

    [Fact]
    public async Task In_raw_mode_a_members_page_costs_one_call_not_a_guild_read_each()
    {
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithRawMode());
        RespondWith("[" + MemberOf("11") + "]");

        DiscordMember[] page = [.. await bot.ListGuildMembersAsync("1", 10)];

        Assert.Single(page);
        HttpRequestMessage sent = Assert.Single(_rest.Handler.Requests);
        Assert.EndsWith("/guilds/1/members", sent.RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    // ---- D4: a timeout counts from the bot's clock and has to fit Discord's limit ----

    [Fact]
    public async Task A_timeout_ends_at_the_bots_clock_plus_the_duration()
    {
        CommandsTestClock clock = new();
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithTimeProvider(clock));
        RespondWith(Json.Member);

        await bot.TimeoutMemberAsync("1", "2", TimeSpan.FromHours(1));

        JsonElement body = Json.Parse(_rest.Handler.LastBody!);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.Zero), body.GetProperty("communication_disabled_until").GetDateTimeOffset());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3600)]
    [InlineData(28 * 86400 + 1)]
    public async Task A_timeout_of_no_time_or_over_28_days_is_refused(int seconds)
    {
        using DiscordBot bot = Bot();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => bot.TimeoutMemberAsync("1", "2", TimeSpan.FromSeconds(seconds)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => bot.TimeoutMemberAsync(1UL, 2UL, TimeSpan.FromSeconds(seconds)));
        Assert.Empty(_rest.Handler.Requests);
    }

    [Fact]
    public async Task A_timeout_of_exactly_28_days_is_sent_and_the_biggest_duration_is_refused_not_overflowed()
    {
        using DiscordBot bot = Bot();
        RespondWith(Json.Member);

        await bot.TimeoutMemberAsync("1", "2", TimeSpan.FromDays(28));
        Assert.Single(_rest.Handler.Requests);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => bot.TimeoutMemberAsync("1", "2", TimeSpan.MaxValue));
    }

    // ---- D5: a send this process can't make isn't counted ----

    [Fact]
    public async Task A_gateway_send_for_a_shard_this_process_does_not_run_is_not_counted()
    {
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithShards(2));
        CoreReflection.SetField(bot, "_runningTotal", 2); // the count the shards run with once started; no shard runs here

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => bot.SendRawAsync(5UL, 3, new byte[] { (byte)'{', (byte)'}' }));

        Assert.Contains("doesn't run shard", refused.Message, StringComparison.Ordinal);
        Assert.Null(bot.GetServerStatistics(5));
    }

    // ---- D6: images ----

    private const string PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    private static byte[] Avif() => [0, 0, 0, 0x1C, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'a', (byte)'v', (byte)'i', (byte)'f', 0, 0, 0, 0, (byte)'m', (byte)'i', (byte)'f', (byte)'1'];

    private static byte[] WebP() => [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 1, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P', (byte)'V', (byte)'P', (byte)'8', (byte)' '];

    [Fact]
    public void White_space_inside_base64_is_dropped_from_the_data_URI()
    {
        string spaced = " " + PngBase64[..20] + "\r\n  " + PngBase64[20..40] + "\t" + PngBase64[40..] + "\n";

        Assert.Equal("data:image/png;base64," + PngBase64, ImageData.ToDataUri(spaced, "image"));
    }

    [Fact]
    public void Emoji_images_also_take_WebP_and_AVIF_and_avatars_take_PNG_JPEG_and_GIF_only()
    {
        string avif = Convert.ToBase64String(Avif());
        string webp = Convert.ToBase64String(WebP());

        Assert.Equal("data:image/avif;base64," + avif, ImageData.ToDataUri(avif, "image", emoji: true));
        Assert.Equal("data:image/webp;base64," + webp, ImageData.ToDataUri(webp, "image", emoji: true));
        Assert.Equal("data:image/png;base64," + PngBase64, ImageData.ToDataUri(PngBase64, "image", emoji: true));

        ArgumentException refused = Assert.Throws<ArgumentException>(() => ImageData.ToDataUri(webp, "avatarImage"));
        Assert.Equal("avatarImage", refused.ParamName);
        Assert.Contains("PNG, JPEG or GIF", refused.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => ImageData.ToDataUri(avif, "avatarImage"));
        // A data URI with its type is sent as it is, for either
        Assert.Equal("data:image/webp;base64,AAAA", ImageData.ToDataUri("data:image/webp;base64,AAAA", "avatarImage"));
    }

    [Fact]
    public async Task The_emoji_methods_take_AVIF_and_the_avatar_methods_refuse_it()
    {
        using DiscordBot bot = Bot();
        RespondWith("""{"id":"7","name":"party"}""");
        string avif = Convert.ToBase64String(Avif());

        await bot.CreateApplicationEmojiAsync("party", avif);
        Assert.Contains("data:image/avif;base64,", _rest.Handler.LastBody, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(() => bot.ModifyCurrentUserAsync(avatarBase64: avif));
    }

    [Fact]
    public void A_URL_and_text_that_is_not_base64_are_refused_with_their_own_reasons()
    {
        ArgumentException url = Assert.Throws<ArgumentException>(() => ImageData.ToDataUri("https://cdn.example.com/avatar.png", "avatarImage"));
        ArgumentException text = Assert.Throws<ArgumentException>(() => ImageData.ToDataUri("not base64 !", "avatarImage"));

        Assert.Contains("not a URL", url.Message, StringComparison.Ordinal);
        Assert.Contains("isn't base64", text.Message, StringComparison.Ordinal);
        Assert.Equal("avatarImage", url.ParamName);
    }

    // ---- A1: the resolved entities of a modal get the cached guild ----

    [Fact]
    public void The_resolved_entities_of_a_modal_submit_get_the_cached_guild()
    {
        using DiscordBot bot = Bot();
        DiscordGuild cached = new() { Id = 3, Name = "Three" };
        Field<EntityCache>(bot, "_cache").UpsertGuild(cached);
        InteractionCreateEvent? seen = null;
        EventHandler<InteractionCreateEvent> handler = (_, e) => seen = e;
        DiscordEvents.InteractionCreated += handler;
        try
        {
            string data = "{\"custom_id\":\"form\",\"components\":[],\"resolved\":{\"roles\":{\"41771983423143936\":" + Json.Role + "}}}";
            Field<GatewayClient>(bot, "_gateway").HandleDispatch("INTERACTION_CREATE", Json.Parse(
                "{\"id\":\"1\",\"token\":\"t\",\"application_id\":\"2\",\"type\":5,\"guild_id\":\"3\",\"channel_id\":\"4\",\"member\":" + Json.Member + ",\"data\":" + data + "}"));
        }
        finally
        {
            DiscordEvents.InteractionCreated -= handler;
        }

        Assert.NotNull(seen?.Modal?.Resolved?.Roles);
        DiscordRole role = Assert.Single(seen!.Modal!.Resolved!.Roles!.Values);
        Assert.Same(cached, role.Guild);
        Assert.Same(cached, seen.Member!.Guild);
    }

    // ---- A2: a user who isn't in the server doesn't have the role ----

    [Fact]
    public async Task A_user_who_is_not_a_member_does_not_have_the_role_and_other_failures_still_throw()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"code":10007,"message":"Unknown Member"}""") };
        Assert.False(await bot.MemberHasRoleAsync("1", "2", "3"));

        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };
        HttpRequestException refused = await Assert.ThrowsAsync<HttpRequestException>(() => bot.MemberHasRoleAsync("1", "2", "3"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    // ---- A3, A5: a server that fails doesn't stop the preload of the servers after it, and the log line stays one line ----

    private static Task Preload(DiscordBot bot) => (Task)typeof(DiscordBot).GetMethod("PreloadAsync", Private)!.Invoke(bot, [CancellationToken.None])!;

    [Fact]
    public async Task One_server_that_fails_in_the_channel_preload_does_not_stop_the_next()
    {
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithPreloadOnStart(guilds: true, channels: true, members: false));
        List<string> logs = [];
        Field<SimpleDiscordNet.Logging.NativeLogger>(bot, "_logger").Logged += (_, m) => { lock (logs) logs.Add(m.Message); };
        _rest.Handler.Respond = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/users/@me/guilds", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"id":"1","name":"a"},{"id":"2","name":"b"}]""", Encoding.UTF8, "application/json") };
            if (path.EndsWith("/guilds/1/channels", StringComparison.Ordinal))
                throw new HttpRequestException("first line\nFAKE LOG LINE: server one refused");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[" + Json.Channel + "]", Encoding.UTF8, "application/json") };
        };

        await Preload(bot);

        Assert.Single(Field<EntityCache>(bot, "_cache").GetLiveChannels(2)!);
        string failure = Assert.Single(logs, l => l.Contains("channels of server 1", StringComparison.Ordinal));
        Assert.DoesNotContain('\n', failure);
    }

    // ---- A9: a members preload doesn't replace what events changed while it ran ----

    [Fact]
    public async Task The_members_preload_keeps_who_joined_and_does_not_bring_back_who_left_while_it_ran()
    {
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithPreloadOnStart(guilds: true, channels: false, members: true));
        EntityCache cache = Field<EntityCache>(bot, "_cache");
        DiscordMember Parse(string userId) => JsonSerializer.Deserialize<DiscordMember>(MemberOf(userId), Json.Options)!;
        // A member is kept only for a cached server, so the server is cached first (the preload doesn't replace it)
        cache.UpsertGuild(new DiscordGuild { Id = 1, Name = "a" });
        cache.UpsertMember(1, Parse("21")); // will leave while the pages are read
        Assert.True(cache.TryGetMember(1, 21, out _), "The member that leaves meanwhile has to be in the cache first.");
        _rest.Handler.Respond = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/users/@me/guilds", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"id":"1","name":"a"}]""", Encoding.UTF8, "application/json") };
            // Gateway events arrive while the page is on its way
            cache.RemoveMember(1, 21);
            cache.UpsertMember(1, Parse("23"));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[" + MemberOf("21") + "," + MemberOf("22") + "]", Encoding.UTF8, "application/json") };
        };

        await Preload(bot);

        Assert.True(cache.TryGetMember(1, 22, out _), "The member read from the page is cached.");
        Assert.True(cache.TryGetMember(1, 23, out _), "The member who joined meanwhile was dropped.");
        Assert.False(cache.TryGetMember(1, 21, out _), "The member who left meanwhile was brought back.");
        Assert.Equal(2, cache.GetLiveMembers(1)!.Count);
    }

    [Fact]
    public void Merging_members_adds_only_the_missing_ones_and_stops_noting_removals()
    {
        EntityCache cache = new();
        DiscordMember Parse(string userId) => JsonSerializer.Deserialize<DiscordMember>(MemberOf(userId), Json.Options)!;
        DiscordMember kept = Parse("31");
        cache.UpsertGuild(new DiscordGuild { Id = 5, Name = "g" }); // members are merged only for a server that is cached
        cache.UpsertMember(5, kept);

        cache.BeginMemberLoad(5);
        cache.RemoveMember(5, 32);
        cache.MergeMembers(5, [Parse("31"), Parse("32"), Parse("33")]);

        Assert.True(cache.TryGetMember(5, 31, out DiscordMember still));
        Assert.Same(kept, still); // not replaced by the older copy
        Assert.False(cache.TryGetMember(5, 32, out _));
        Assert.True(cache.TryGetMember(5, 33, out _));

        // The noting ended with the merge: a later member 32 is an ordinary add
        cache.MergeMembers(5, [Parse("32")]);
        Assert.True(cache.TryGetMember(5, 32, out _));
    }

    // ---- A4 ----

    [Fact]
    public void Options_with_a_negative_minimum_cluster_size_are_refused_by_FromOptions()
    {
        ArgumentOutOfRangeException refused = Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", MinimumClusterSize = -1 }));
        Assert.Equal("options", refused.ParamName);
        using DiscordBot ok = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", MinimumClusterSize = 0 });
    }

    // ---- A6: the bodies of the auto moderation and scheduled event methods are JSON the library can write ----

    [Fact]
    public async Task The_auto_moderation_and_scheduled_event_methods_send_the_JSON_body_they_are_given()
    {
        using DiscordBot bot = Bot();
        RespondWith(Json.Member); // the reply isn't what is checked
        using JsonDocument body = JsonDocument.Parse("""{"name":"No spam","event_type":1}""");

        foreach (Func<Task> call in new Func<Task>[]
        {
            () => bot.CreateAutoModerationRuleAsync("1", body.RootElement),
            () => bot.ModifyAutoModerationRuleAsync("1", "2", body.RootElement),
            () => bot.CreateScheduledEventAsync("1", body.RootElement),
            () => bot.ModifyScheduledEventAsync("1", "2", body.RootElement),
        })
        {
            // The reply is a member, not a rule or an event; a parse failure of it is not what is checked here
            await Record.ExceptionAsync(call);
            Assert.Equal("""{"name":"No spam","event_type":1}""", _rest.Handler.LastBody);
        }
        Assert.Equal(4, _rest.Handler.Requests.Count);
    }

    [Theory]
    [InlineData(nameof(DiscordBot.CreateAutoModerationRuleAsync))]
    [InlineData(nameof(DiscordBot.ModifyAutoModerationRuleAsync))]
    [InlineData(nameof(DiscordBot.CreateScheduledEventAsync))]
    [InlineData(nameof(DiscordBot.ModifyScheduledEventAsync))]
    public void The_body_parameter_is_a_JsonElement_because_an_anonymous_type_or_a_dictionary_cannot_be_written(string method)
    {
        MethodInfo info = typeof(DiscordBot).GetMethod(method)!;

        Assert.Equal(typeof(JsonElement), info.GetParameters()[^2].ParameterType);
    }

    // ---- A7: a stale chunk timeout doesn't end a newer wait ----

    [Fact]
    public void An_old_member_chunk_timeout_does_not_end_the_wait_of_a_later_request()
    {
        CommandsTestClock clock = new();
        using DiscordBot bot = Bot(DiscordBot.NewBuilder().WithToken("x").WithTimeProvider(clock));
        Field<EntityCache>(bot, "_cache").UpsertGuild(new DiscordGuild { Id = 9, Name = "Nine" });
        int ready = 0;
        EventHandler<GuildEvent> handler = (_, _) => Interlocked.Increment(ref ready);
        DiscordEvents.GuildReady += handler;
        try
        {
            int first = bot.AwaitMemberChunks(9);
            bot.StartMemberChunkTimeout(9, first);
            Assert.True(CoreWait(() => clock.ActiveTimers == 1)); // the timeout's delay is running on the clock
            Field<System.Collections.Concurrent.ConcurrentDictionary<ulong, int>>(bot, "_pendingMemberChunks").TryRemove(9, out _); // its chunks arrived
            int second = bot.AwaitMemberChunks(9); // a new GUILD_CREATE for the same server
            Assert.NotEqual(first, second);

            clock.Advance(TimeSpan.FromSeconds(31)); // the first request's timeout comes due

            Assert.True(CoreWait(() => Field<System.Collections.Concurrent.ConcurrentDictionary<Task, byte>>(bot, "_fireAndForgetTasks").IsEmpty));
            Assert.True(Field<System.Collections.Concurrent.ConcurrentDictionary<ulong, int>>(bot, "_pendingMemberChunks").ContainsKey(9), "The old timeout ended the newer wait.");
            Assert.Equal(0, Volatile.Read(ref ready));

            // The newer request's own timeout does end it
            bot.StartMemberChunkTimeout(9, second);
            Assert.True(CoreWait(() => clock.ActiveTimers == 1));
            clock.Advance(TimeSpan.FromSeconds(31));
            Assert.True(CoreWait(() => Volatile.Read(ref ready) == 1));
        }
        finally
        {
            DiscordEvents.GuildReady -= handler;
        }
    }

    private static bool CoreWait(Func<bool> condition)
    {
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(10);
        return condition();
    }

    // ---- A8: removing an assembly's commands while its provider is being added leaves nothing behind ----

    private sealed class CallbackManifest(Action onFirstRead) : IGeneratedManifest
    {
        private int _reads;
        public CommandHandler Handler { get; } = new(false, false, false, static (_, _) => ValueTask.CompletedTask);

        public IReadOnlyDictionary<string, CommandHandler> Ungrouped
        {
            get
            {
                if (Interlocked.Increment(ref _reads) == 1) onFirstRead();
                return new Dictionary<string, CommandHandler> { ["raced"] = Handler };
            }
        }

        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>> Grouped { get; } = new Dictionary<string, IReadOnlyDictionary<string, CommandHandler>>();
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>>> SubGrouped { get; } = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>>>();
        public IReadOnlyDictionary<(MenuCommandType Type, string Name), CommandHandler> Menus { get; } = new Dictionary<(MenuCommandType Type, string Name), CommandHandler>();
        public IReadOnlyList<ComponentHandler> Components { get; } = [];
        public IReadOnlyDictionary<string, AutocompleteHandler> AutocompleteHandlers { get; } = new Dictionary<string, AutocompleteHandler>();
        public ApplicationCommandDefinition[] Definitions { get; } = [new ApplicationCommandDefinition { name = "raced", description = "d", type = 1 }];
        public IReadOnlyDictionary<string, string> HelpIndex { get; } = new Dictionary<string, string>();
    }

    [Fact]
    public void A_provider_removed_while_it_is_being_added_leaves_no_handlers_on_the_bot()
    {
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Stage5Plugin" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.RunAndCollect);
        ModuleBuilder module = assembly.DefineDynamicModule("Plugin");
        TypeBuilder type = module.DefineType("Commands", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        MethodInfo member = typeof(IGeneratedManifestProvider).GetMethod(nameof(IGeneratedManifestProvider.CreateManifest))!;
        type.AddInterfaceImplementation(typeof(IGeneratedManifestProvider));
        FieldBuilder field = type.DefineField("Value", typeof(IGeneratedManifest), FieldAttributes.Public | FieldAttributes.Static);
        MethodBuilder method = type.DefineMethod(member.Name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot, typeof(IGeneratedManifest), Type.EmptyTypes);
        ILGenerator il = method.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(method, member);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        Type created = type.CreateType();
        Assembly plugin = created.Assembly;

        using DiscordBot bot = Bot();
        CallbackManifest manifest = new(() => bot.RemoveCommands(plugin));
        created.GetField("Value")!.SetValue(null, manifest);
        IGeneratedManifestProvider provider = (IGeneratedManifestProvider)Activator.CreateInstance(created)!;
        try
        {
            // The remove runs while the add is registering the handlers: the provider is in the bot's table, nothing else yet
            Assert.False(CoreReflection.Call(bot, "AddProvider", provider, false) is true);

            SlashCommandService slash = Field<SlashCommandService>(bot, "_slashCommands");
            Assert.False(slash.HasUngrouped("raced"), "A command of the removed provider is still registered.");
            Assert.DoesNotContain(bot.GeneratedForGuild(5), c => c.name == "raced");
        }
        finally
        {
            GeneratedRegistry.Forget(plugin);
        }
    }

    // ---- A10: a DM stand-in isn't cached as if it were the channel ----

    [Fact]
    public async Task A_DM_message_does_not_put_a_recipientless_stand_in_in_the_cache()
    {
        using DiscordBot bot = Bot();
        string dm = """{"id":"555","type":1,"recipients":[{"id":"80351110224678912","username":"Nelly","discriminator":"0"}]}""";
        RespondWith(dm);
        string message = "{\"id\":\"334385199974967042\",\"channel_id\":\"555\",\"author\":" + Json.User + ",\"content\":\"hi\",\"timestamp\":\"2017-07-11T17:27:07.299000+00:00\",\"edited_timestamp\":null,\"tts\":false,\"mention_everyone\":false,\"mentions\":[],\"mention_roles\":[],\"attachments\":[],\"embeds\":[],\"pinned\":false,\"type\":0}";

        Field<GatewayClient>(bot, "_gateway").HandleDispatch("MESSAGE_CREATE", Json.Parse(message));
        Assert.Equal(0, Field<EntityCache>(bot, "_cache").DmChannelCount); // no stand-in was cached

        DiscordChannel? read = await bot.GetChannelAsync(555UL);
        HttpRequestMessage sent = Assert.Single(_rest.Handler.Requests); // the channel was read from Discord, not taken from a stand-in
        Assert.EndsWith("/channels/555", sent.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        Assert.NotNull(read);
        Assert.Equal(1, Field<EntityCache>(bot, "_cache").DmChannelCount); // the real one is cached by the read
    }
}

/// <summary>A shard's session reset empties the server index of its servers, in typed and raw mode.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage5ShardResetFixTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private async Task<int> IndexedAfterOneShardResetsAsync(bool raw)
    {
        using FakeGateway server = new();
        _rest.Handler.Respond = request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/gateway/bot", StringComparison.Ordinal)
                ? """{"url":"wss://gateway.discord.gg","shards":2,"session_start_limit":{"total":1000,"remaining":1000,"reset_after":60000,"max_concurrency":16}}"""
                : "[]"),
        };
        DiscordBot.Builder builder = DiscordBot.NewBuilder().WithToken("x").WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false);
        if (raw) builder = builder.WithRawMode();
        DiscordBot bot = builder.Build();
        CoreReflection.UseStubRest(bot, _rest);
        try
        {
            await bot.StartAsync();
            _ = await server.NextConnectionAsync();
            _ = await server.NextConnectionAsync();
            CoreReflection.Dispatch(bot, "GUILD_CREATE", Json.Parse("""{"id":"5","name":"five"}"""));
            Assert.Equal(1, bot.IndexedServerCount);

            // Shard 0's session ends (close 4007/4009 or a session that can't be resumed): the next login is fresh
            ShardManager manager = (ShardManager)typeof(DiscordBot).GetField("_shardManager", Private)!.GetValue(bot)!;
            GatewayClient gateway = manager.GetShard(0)!.Gateway;
            typeof(GatewayClient).GetMethod("EndSession", Private)!.Invoke(gateway, null);

            return bot.IndexedServerCount;
        }
        finally
        {
            Exception? stopFailure = await Record.ExceptionAsync(() => bot.StopAsync());
            _ = stopFailure; // stopping has its own tests; a failure here must not replace this test's result
        }
    }

    [Fact]
    public async Task A_shards_session_reset_empties_the_server_index_of_a_sharded_bot()
        => Assert.Equal(0, await IndexedAfterOneShardResetsAsync(raw: false));

    [Fact]
    public async Task A_shards_session_reset_empties_the_server_index_of_a_sharded_raw_mode_bot()
        => Assert.Equal(0, await IndexedAfterOneShardResetsAsync(raw: true));
}

/// <summary>The rate-limit events: a handler that throws is reported through DiscordEvents.Error.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage5RateLimitEventFixTests
{
    [Fact]
    public void A_rate_limit_handler_that_throws_is_reported_through_the_Error_event_and_the_next_handler_still_runs()
    {
        InvalidOperationException failure = new("stage5 faulty rate limit handler");
        List<Exception> reported = [];
        int second = 0;
        EventHandler<RateLimitHitEvent> throwing = (_, e) => { if (e.Route == "/stage5/route") throw failure; };
        EventHandler<RateLimitHitEvent> counting = (_, e) => { if (e.Route == "/stage5/route") Interlocked.Increment(ref second); };
        EventHandler<Exception> errors = (_, ex) => { if (ReferenceEquals(ex, failure)) reported.Add(ex); };
        RateLimitEventManager.RateLimitHit += throwing;
        RateLimitEventManager.RateLimitHit += counting;
        DiscordEvents.Error += errors;
        try
        {
            RateLimitEventManager.RaiseHit(new RateLimitHitEvent
            {
                BucketId = "b", Route = "/stage5/route", Limit = 1, ResetAt = DateTimeOffset.UnixEpoch, RetryAfter = TimeSpan.Zero,
                IsGlobal = false, Total429Count = 1, Timestamp = DateTimeOffset.UnixEpoch,
            });
        }
        finally
        {
            RateLimitEventManager.RateLimitHit -= throwing;
            RateLimitEventManager.RateLimitHit -= counting;
            DiscordEvents.Error -= errors;
        }

        Assert.Equal(1, Volatile.Read(ref second));
        Assert.Single(reported);
    }

    [Fact]
    public void The_search_wait_is_kept_between_one_second_and_the_longest_REST_wait()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), DiscordBot.SearchRetryDelay(0.2));
        Assert.Equal(TimeSpan.FromSeconds(5), DiscordBot.SearchRetryDelay(5));
        Assert.Equal(TimeSpan.FromSeconds(RateLimitBucket.MaxWaitSeconds), DiscordBot.SearchRetryDelay(1e300));
    }
}
