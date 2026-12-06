using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Messaging;
using SimpleDiscordNet.Sharding;
using Xunit;

namespace SimpleDiscordNet.Tests;

internal static class CoreReflection
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static object? Field(DiscordBot bot, string name) => typeof(DiscordBot).GetField(name, Instance)!.GetValue(bot);

    public static void SetField(DiscordBot bot, string name, object? value) => typeof(DiscordBot).GetField(name, Instance)!.SetValue(bot, value);

    public static object? Call(DiscordBot bot, string name, params object?[] args) => typeof(DiscordBot).GetMethod(name, Instance)!.Invoke(bot, args);

    /// <summary>Hands the bot a gateway event as a connection's receive loop does.</summary>
    public static void Dispatch(DiscordBot bot, string name, JsonElement data) => Call(bot, "OnRawDispatch", 0, name, data, null);

    /// <summary>Points the bot's REST calls at a stub, with a known application ID so nothing asks Discord for it.</summary>
    public static void UseStubRest(DiscordBot bot, RestFixture rest)
    {
        // The bot's own client is replaced, so it is disposed here (its rate limiter's timers stop); the bot disposes the stub's
        bot.UseRestForTests(rest.Rest, "900");
    }

    /// <summary>Waits until the condition holds; fails with a timeout, rather than going on, when it doesn't within the time.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, double seconds = 10)
    {
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed.TotalSeconds >= seconds) throw new TimeoutException($"The condition didn't hold within {seconds} s.");
            await Task.Delay(10);
        }
    }
}

/// <summary>Text from outside is scrubbed of tokens before it is cut, and a logger survives its own handlers.</summary>
public class CoreLoggingTests
{
    // 24 + 1 + 6 + 1 + 31 characters: the shape of a bot token
    private const string Token = "MTA5ODc2NTQzMjEwOTg3NjU0.GaBcDe.abcdefghijklmnopqrstuvwxyz0123";

    /// <summary>No run of six characters of the token is in the text: neither the token nor a piece of it.</summary>
    private static void AssertNoPieceOfTheToken(string logged)
    {
        for (int i = 0; i + 6 <= Token.Length; i++) Assert.DoesNotContain(Token.Substring(i, 6), logged);
    }

    [Fact]
    public void A_token_that_crosses_the_cut_is_hidden_whole()
    {
        // Cut first, this left the first 40 characters, too short to look like a token, in the log
        string logged = LogText.Body(new string(' ', 960) + Token + new string(' ', 600));

        AssertNoPieceOfTheToken(logged);
        Assert.Equal(1, logged.Split("***").Length - 1);
        Assert.StartsWith(new string(' ', 960) + "***", logged);
        Assert.Contains("more characters", logged);
    }

    [Fact]
    public void A_token_at_the_edge_of_the_scrubbed_part_is_not_left_in_pieces()
    {
        // Ten tokens shrink to *** and pull text from past the scrubbed part's first edge into view; the token
        // crossing that edge must still be hidden, not scrubbed as a piece too short to match
        string start = string.Concat(Enumerable.Repeat(Token + " ", 10));
        int edge = LogText.MaxBodyLength + LogText.ScrubMargin;
        string body = start + new string(' ', edge - 30 - start.Length) + Token + new string(' ', 100);

        string logged = LogText.Body(body);

        AssertNoPieceOfTheToken(logged);
        Assert.Equal(11, logged.Split("***").Length - 1);
    }

    [Fact]
    public void A_throwing_log_handler_does_not_stop_the_others_or_the_caller()
    {
        LogMessage? sunk = null;
        int second = 0;
        NativeLogger logger = new(LogLevel.Trace, m => sunk = m);
        logger.Logged += (_, _) => throw new InvalidOperationException("broken handler");
        logger.Logged += (_, _) => second++;

        logger.Log(LogLevel.Information, "hello");

        Assert.Equal(1, second);
        Assert.Equal("hello", sunk?.Message);
    }

    [Fact]
    public void The_token_header_and_the_token_come_from_the_encrypted_copy()
    {
        ProtectedToken token = new("abc.def.ghi");

        Assert.Equal("Bot abc.def.ghi", token.AuthorizationHeader());
        Assert.Equal("abc.def.ghi", token.Reveal());
        Assert.Equal("***", token.ToString());

        // What it keeps is encrypted: no field holds the token as text or as its UTF-8 bytes
        byte[] plain = System.Text.Encoding.UTF8.GetBytes("abc.def.ghi");
        FieldInfo[] fields = typeof(ProtectedToken).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.Contains(fields, f => f.FieldType == typeof(byte[])); // the sealed copy is there to be checked
        foreach (FieldInfo field in fields)
        {
            object? value = field.GetValue(token);
            Assert.False(value is string text && text.Contains("abc.def.ghi", StringComparison.Ordinal), field.Name);
            Assert.False(value is byte[] bytes && bytes.AsSpan().IndexOf(plain) >= 0, field.Name);
        }
    }
}

/// <summary>The server index forgets the servers of a shard that left this process.</summary>
public class CoreServerIndexTests
{
    private static JsonElement Guild(ulong id, string name) => Json.Parse($$"""{"id":"{{id}}","name":"{{name}}"}""");

    [Fact]
    public void A_shard_that_left_takes_its_servers_out_but_labels_stay()
    {
        ulong onShard0 = 2UL << 22, onShard1 = 3UL << 22, labelledOnShard1 = 5UL << 22;
        ServerIndex index = new();
        index.OnDispatch("GUILD_CREATE", Guild(onShard0, "A"));
        index.OnDispatch("GUILD_CREATE", Guild(onShard1, "B"));
        index.OnDispatch("GUILD_CREATE", Guild(labelledOnShard1, "C"));
        index.SetLabel(labelledOnShard1, "client-1");
        int ShardOf(ulong id) => ShardCalculator.CalculateShardId(id, 2);

        index.ForgetShard(1, 2);

        Assert.Equal("A", index.Get(onShard0, ShardOf)?.Name);
        Assert.Null(index.Get(onShard1, ShardOf));
        IndexedServer labelled = index.FindByLabel("client-1", ShardOf)!;
        Assert.Equal(labelledOnShard1, labelled.GuildId);
        Assert.Equal(string.Empty, labelled.Name); // stale until Discord sends it again
        Assert.Equal(2, index.Count);
    }
}

/// <summary>Settings given as options are checked like the builder's.</summary>
public class CoreOptionsTests
{
    [Fact]
    public void Options_refuse_what_the_builder_refuses()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", RunAllShards = true, TotalShards = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", TotalShards = -2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", ShardId = 2, TotalShards = 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", ShardId = -1, TotalShards = 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", Server = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", MessageQueue = new MessageQueueSettings { MaxLines = 0 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", CommandRegistration = (CommandRegistration)7 }));

        // With RunAllShards the shard ID isn't used, so it isn't checked
        using DiscordBot all = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x", RunAllShards = true, ShardId = 9, TotalShards = 2 });
    }

    [Fact]
    public void Options_and_the_builder_preload_nothing_by_default()
    {
        DiscordBotOptions options = new();

        Assert.False(options.PreloadGuilds);
        Assert.False(options.PreloadChannels);
        Assert.False(options.PreloadMembers);

        // The builder's default, read from the bot it builds and from a bot built from the default options
        using DiscordBot built = DiscordBot.NewBuilder().WithToken("x").Build();
        using DiscordBot fromOptions = DiscordBot.FromOptions(new DiscordBotOptions { Token = "x" });
        foreach (DiscordBot bot in new[] { built, fromOptions })
        {
            Assert.False((bool)CoreReflection.Field(bot, "_preloadGuilds")!);
            Assert.False((bool)CoreReflection.Field(bot, "_preloadChannels")!);
            Assert.False((bool)CoreReflection.Field(bot, "_preloadMembers")!);
        }
    }
}

/// <summary>Sending command lists now: each server gets only its own commands, and the global list only global ones.</summary>
public sealed class CoreCommandSyncTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private string[] SentNames()
    {
        using JsonDocument doc = JsonDocument.Parse(_rest.Handler.LastBody!);
        return [.. doc.RootElement.EnumerateArray().Select(static c => c.GetProperty("name").GetString()!)];
    }

    [Fact]
    public async Task Each_server_is_sent_only_the_commands_for_it()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build(); // Global, the default
        CoreReflection.UseStubRest(bot, _rest);
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        bot.SetServerList("music", [5]);

        await bot.SyncSlashCommandsAsync(["5"]);
        string[] inFive = SentNames();
        Assert.EndsWith("/applications/900/guilds/5/commands", _rest.Handler.Requests[^1].RequestUri!.AbsolutePath);
        Assert.Contains("paid-play", inFive);   // [ServerList("music")], and 5 is in music
        Assert.DoesNotContain("paid-stats", inFive);
        Assert.DoesNotContain("numbers", inFive); // global in Global mode: never in a server's list

        await bot.SyncSlashCommandsAsync(["6"]);
        Assert.Empty(SentNames()); // nothing for 6: the empty list clears server commands left there earlier

        Assert.Equal(2, _rest.Handler.Requests.Count); // no other call, such as an unused application lookup
        Assert.All(_rest.Handler.Requests, r => Assert.Equal(HttpMethod.Put, r.Method));
    }
}

/// <summary>Starting, stopping, disposing and the raw event queue. Runs alone: it raises DiscordEvents.Error and changes the process-wide registries.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class CoreLifecycleTests
{
    [Fact]
    public async Task Raw_events_keep_flowing_when_a_handler_and_the_log_handler_both_throw()
    {
        NativeLogger logger = new();
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithLogger(logger).Build();
        logger.Logged += (_, _) => throw new InvalidOperationException("broken log handler");
        ConcurrentQueue<string> seen = new();
        bot.RawEventReceived += (_, _) => throw new InvalidOperationException("broken raw handler");
        bot.RawEventReceived += (_, e) => seen.Enqueue(e.Name);
        using CancellationTokenSource stop = new();
        Task pump = (Task)CoreReflection.Call(bot, "PumpRawEventsAsync", stop.Token)!;

        CoreReflection.Dispatch(bot, "FIRST", Json.Parse("{}"));
        CoreReflection.Dispatch(bot, "SECOND", Json.Parse("{}"));
        await CoreReflection.WaitUntilAsync(() => seen.Count == 2);

        Assert.Equal(["FIRST", "SECOND"], seen);
        Assert.False(pump.IsCompleted); // the loop is still there for the next event
        await stop.CancelAsync();
        await pump.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Raw_events_past_the_cap_are_dropped_counted_and_logged_once()
    {
        NativeLogger logger = new();
        ConcurrentQueue<string> warnings = new();
        logger.Logged += (_, m) => { if (m.Level == LogLevel.Warning) warnings.Enqueue(m.Message); };
        await using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithLogger(logger).Build();
        bot.RawEventReceived += (_, _) => { };
        JsonElement data = Json.Parse("{}");

        // Not started, so nothing reads the queue: it fills
        for (int i = 0; i < DiscordBot.RawEventQueueCapacity + 5; i++) CoreReflection.Dispatch(bot, "X", data);

        Assert.Equal(5, bot.RawEventsDropped);
        Assert.Single(warnings, w => w.Contains("raw event queue is full", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disposing_without_StopAsync_sends_queued_messages_then_refuses_new_ones()
    {
        using RestFixture rest = new();
        rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json.Message) };
        DiscordBot bot = DiscordBot.NewBuilder().WithToken("x")
            .WithMessageQueueDefaults(new MessageQueueSettings { FlushAfter = TimeSpan.FromMinutes(5) }).Build();
        CoreReflection.UseStubRest(bot, rest);
        Assert.True(bot.EnqueueMessage(77, "hello"));

        await bot.DisposeAsync();

        HttpRequestMessage sent = Assert.Single(rest.Handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.EndsWith("/channels/77/messages", sent.RequestUri!.AbsolutePath);
        Assert.Contains("hello", rest.Handler.LastBody);
        Assert.False(bot.EnqueueMessage(77, "too late"));
        await bot.StopAsync(); // a second stop waits for the first and does nothing more
        Assert.Single(rest.Handler.Requests);
    }

    [Fact]
    public async Task A_start_that_failed_can_be_tried_again()
    {
        using FakeGateway server = new();
        using RestFixture rest = new();
        rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false).Build();
        CoreReflection.UseStubRest(bot, rest);
        try
        {
            using CancellationTokenSource cancelled = new();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => bot.StartAsync(cancelled.Token));

            await bot.StartAsync(); // before the fix this returned at once and connected nothing

            FakeConnection connection = await server.NextConnectionAsync();
            Assert.Equal("/", connection.Path);
        }
        finally
        {
            await bot.StopAsync();
        }
        await Assert.ThrowsAsync<ObjectDisposedException>(() => bot.StartAsync());
    }

    [Fact]
    public async Task A_shard_that_fails_to_start_does_not_stop_the_others_and_a_retry_starts_only_the_missing_ones()
    {
        using FakeGateway server = new();
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithShards().WithGatewayUrl(server.Uri.GetLeftPart(UriPartial.Path)).WithProxy(false).Build();
        ShardManager manager = (ShardManager)CoreReflection.Field(bot, "_shardManager")!;
        Task StartShards() => (Task)CoreReflection.Call(bot, "StartShardsAsync", manager, 2, CancellationToken.None)!;
        // Shard 0 already runs with another count, so starting shard 0 of 2 fails
        await manager.StartShardAsync(0, 3);

        AggregateException failed = await Assert.ThrowsAsync<AggregateException>(StartShards);

        Assert.Single(failed.InnerExceptions);
        Assert.Equal(2, manager.GetShard(1)?.Total); // started even though shard 0 failed before it

        await manager.StopShardAsync(0);
        await StartShards(); // only shard 0 is started; shard 1 already runs with this count
        Assert.Equal(2, manager.GetShard(0)?.Total);
        Assert.Equal(2, manager.ShardCount);
    }

    [Fact]
    public void An_owner_handler_that_arrives_twice_is_attached_once()
    {
        Assembly tests = typeof(OwnerEventHandlers).Assembly;
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(tests).Build();
        OwnerEventHandler[] connected = [.. OwnerEventRegistry.Handlers.Where(h => h.Assembly == tests && h.Kind == OwnerEventKind.ShardConnected)];
        Assert.NotEmpty(connected);
        Assert.Equal(connected.Length, bot.ShardConnectedHandlers!.GetInvocationList().Length);

        // As if the registry's Added event delivered one that wiring also read from the registry
        CoreReflection.Call(bot, "AttachOwnerHandler", connected[0]);

        Assert.Equal(connected.Length, bot.ShardConnectedHandlers!.GetInvocationList().Length);
    }

    /// <summary>
    /// A plugin made for one test: a new assembly with a commands provider (one server command) and an owner-only
    /// provider (a shard-connected and a MESSAGE_CREATE raw handler), registered the way its generated code would.
    /// Removing it touches only its own entries in the process-wide registries, never this test assembly's, which the
    /// other tests use.
    /// </summary>
    private static (Assembly Plugin, IGeneratedManifestProvider Commands, IOwnerEventProvider Owner) EmitPlugin(string command)
    {
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("CoreTestPlugin" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.RunAndCollect);
        ModuleBuilder module = assembly.DefineDynamicModule("Plugin");
        Type commands = EmitReturning(module, "Commands", typeof(IGeneratedManifestProvider).GetMethod(nameof(IGeneratedManifestProvider.CreateManifest))!);
        Type owner = EmitReturning(module, "OwnerEvents", typeof(IOwnerEventProvider).GetProperty(nameof(IOwnerEventProvider.OwnerEvents))!.GetMethod!);

        commands.GetField("Value")!.SetValue(null, new RuntimeManifest
        {
            Ungrouped = new Dictionary<string, CommandHandler>(),
            Grouped = new Dictionary<string, IReadOnlyDictionary<string, CommandHandler>>(),
            SubGrouped = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>>>(),
            Components = [],
            AutocompleteHandlers = new Dictionary<string, AutocompleteHandler>(),
            Definitions = [new SimpleDiscordNet.Models.ApplicationCommandDefinition { name = command, description = "A plugin's command", type = 1 }],
            HelpIndex = new Dictionary<string, string>(),
        });
        owner.GetField("Value")!.SetValue(null, (IReadOnlyList<OwnerEventDefinition>)
        [
            new OwnerEventDefinition(OwnerEventKind.ShardConnected, null, static (_, _) => ValueTask.CompletedTask),
            new OwnerEventDefinition(OwnerEventKind.RawEvent, "MESSAGE_CREATE", static (_, _) => ValueTask.CompletedTask),
        ]);
        return (commands.Assembly, (IGeneratedManifestProvider)Activator.CreateInstance(commands)!, (IOwnerEventProvider)Activator.CreateInstance(owner)!);
    }

    /// <summary>A public class that implements the interface member by returning its static field Value.</summary>
    private static Type EmitReturning(ModuleBuilder module, string name, MethodInfo member)
    {
        TypeBuilder type = module.DefineType(name, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        type.AddInterfaceImplementation(member.DeclaringType!);
        FieldBuilder field = type.DefineField("Value", member.ReturnType, FieldAttributes.Public | FieldAttributes.Static);
        MethodBuilder method = type.DefineMethod(member.Name,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            member.ReturnType, Type.EmptyTypes);
        ILGenerator il = method.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(method, member);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        return type.CreateType();
    }

    [Fact]
    public void RemoveCommands_takes_an_assemblys_handlers_off_the_bot_and_a_new_registration_brings_them_back()
    {
        const string command = "plugin-only-command";
        (Assembly plugin, IGeneratedManifestProvider commands, IOwnerEventProvider owner) = EmitPlugin(command);
        Assembly tests = typeof(CoreLifecycleTests).Assembly;
        int testProviders = GeneratedRegistry.Providers.Count(p => p.GetType().Assembly == tests);
        int testOwnerHandlers = OwnerEventRegistry.Handlers.Count(h => h.Assembly == tests);
        GeneratedRegistry.Register(commands);
        OwnerEventRegistry.Register(owner);
        try
        {
            using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithCommandRegistration(CommandRegistration.PerServer).TrustAssembly(plugin).Build();
            Assert.Contains(bot.GeneratedForGuild(5), c => c.name == command);
            Assert.NotNull(bot.ShardConnectedHandlers);
            Assert.True(bot.WantsOwnerRaw("MESSAGE_CREATE"));
            Assert.Equal(0, bot.AddCommands(plugin)); // already added when the bot was built
            Assert.Throws<ArgumentNullException>(() => bot.AddCommands(null!));

            Assert.Equal(1, bot.RemoveCommands(plugin));

            Assert.DoesNotContain(bot.GeneratedForGuild(5), c => c.name == command);
            Assert.Contains(bot.GeneratedForGuild(5), c => c.name == "numbers"); // this assembly's commands stay
            Assert.Null(bot.ShardConnectedHandlers);
            Assert.False(bot.WantsOwnerRaw("MESSAGE_CREATE"));
            Assert.False(bot.IsOwnerAssembly(plugin)); // the bot holds nothing from it, so it could unload
            Assert.DoesNotContain(GeneratedRegistry.Providers, p => p.GetType().Assembly == plugin);
            Assert.DoesNotContain(OwnerEventRegistry.Handlers, h => h.Assembly == plugin);
            Assert.Equal(0, bot.RemoveCommands(plugin));

            // A new registration, as a new load of the plugin would make
            GeneratedRegistry.Register(commands);
            OwnerEventRegistry.Register(owner);

            Assert.Contains(bot.GeneratedForGuild(5), c => c.name == command); // picked up again as it registered
            Assert.Null(bot.ShardConnectedHandlers); // no longer trusted: its owner-only handlers stay off
            Assert.False(bot.WantsOwnerRaw("MESSAGE_CREATE"));
        }
        finally
        {
            GeneratedRegistry.Forget(plugin);
            OwnerEventRegistry.Forget(plugin);
        }

        // The registries hold this test assembly's entries as before
        Assert.Equal(testProviders, GeneratedRegistry.Providers.Count(p => p.GetType().Assembly == tests));
        Assert.Equal(testOwnerHandlers, OwnerEventRegistry.Handlers.Count(h => h.Assembly == tests));
    }
}
