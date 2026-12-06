using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Messaging;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

public static class OwnerEventHandlers
{
    public static readonly ConcurrentQueue<(DiscordBot Bot, string What)> Seen = new();

    [OnShardConnected]
    public static void Connected(DiscordBot bot, ShardConnectionEvent e) => Seen.Enqueue((bot, $"connected:{e.ShardId}"));

    [OnRawEvent("MESSAGE_CREATE")]
    public static Task MessageAsync(DiscordBot bot, RawGatewayEvent e)
    {
        Seen.Enqueue((bot, "raw:" + e.Name));
        return Task.CompletedTask;
    }
}

/// <summary>Owner-only attributes run only for the app's own or trusted assemblies, on the bot's own events.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class OwnerEventTests
{
    private static RawGatewayEvent Raw(string name) => new() { Name = name, Data = Json.Parse("{}"), ShardId = 0 };

    [Fact]
    public async Task Handlers_from_an_assembly_that_is_not_the_apps_own_are_never_connected()
    {
        Assembly tests = typeof(OwnerEventTests).Assembly;
        // The registry does hold this assembly's handlers, so a bot that doesn't connect them is refusing them
        Assert.Contains(OwnerEventRegistry.Handlers, h => h.Assembly == tests && h.Kind == OwnerEventKind.ShardConnected);
        Assert.Contains(OwnerEventRegistry.Handlers, h => h.Assembly == tests && h.Kind == OwnerEventKind.RawEvent && h.Filter == "MESSAGE_CREATE");

        // Under the test runner the entry assembly is the runner, so this test assembly isn't the owner
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        using DiscordBot trusted = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(tests).Build();

        Assert.False(bot.IsOwnerAssembly(tests));
        Assert.Null(bot.ShardConnectedHandlers);
        Assert.False(bot.WantsOwnerRaw("MESSAGE_CREATE"));
        Assert.True(trusted.WantsOwnerRaw("MESSAGE_CREATE")); // the same handlers, connected where trusted

        // Raised the same way on both, only the trusted bot's handler runs
        bot.RaiseShardConnected(41);
        await bot.RunOwnerRawAsync(Raw("MESSAGE_CREATE"));
        trusted.RaiseShardConnected(42);
        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!OwnerEventHandlers.Seen.Contains((trusted, "connected:42")) && DateTime.UtcNow < until) await Task.Delay(10);

        Assert.Contains((trusted, "connected:42"), OwnerEventHandlers.Seen);
        Assert.DoesNotContain(OwnerEventHandlers.Seen, s => s.Bot == bot);
    }

    [Fact]
    public async Task A_trusted_assembly_gets_its_bots_shard_events()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(typeof(OwnerEventTests).Assembly).Build();

        bot.RaiseShardConnected(3);

        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!OwnerEventHandlers.Seen.Contains((bot, "connected:3")) && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.Contains((bot, "connected:3"), OwnerEventHandlers.Seen);
    }

    [Fact]
    public async Task Raw_handlers_run_only_for_their_event_name()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(typeof(OwnerEventTests).Assembly).Build();

        Assert.True(bot.WantsOwnerRaw("MESSAGE_CREATE"));
        Assert.False(bot.WantsOwnerRaw("GUILD_CREATE")); // no copy is made for events nobody handles

        await bot.RunOwnerRawAsync(Raw("GUILD_CREATE"));
        await bot.RunOwnerRawAsync(Raw("MESSAGE_CREATE"));

        Assert.Equal(["raw:MESSAGE_CREATE"], OwnerEventHandlers.Seen.Where(s => s.Bot == bot).Select(s => s.What));
    }
}

/// <summary>
/// Every owner-only event kind, handlers that register after the bot is built (a plugin loaded while running), and a
/// disposed bot letting go of the registries. Runs alone: it adds to and removes from the process-wide registries.
/// The handlers live in a new assembly, like a plugin's, that only the bots here trust.
/// </summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class OwnerEventKindTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>The delegate behind an event, read from its backing field, as the owner raises it.</summary>
    private static T? Handlers<T>(object owner, string eventName) where T : Delegate
        => (T?)(owner.GetType().GetField(eventName, Instance) ?? throw new MissingFieldException(owner.GetType().Name, eventName)).GetValue(owner);

    private static Delegate[] Listeners(Type registry, string field)
        => ((Delegate?)(registry.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(registry.Name, field)).GetValue(null))?.GetInvocationList() ?? [];

    private static Delegate BotField(DiscordBot bot, string name)
        => (Delegate)((typeof(DiscordBot).GetField(name, Instance) ?? throw new MissingFieldException(nameof(DiscordBot), name)).GetValue(bot)
                      ?? throw new InvalidOperationException($"{name} is not set"));

    [Fact]
    public async Task Every_owner_event_kind_reaches_a_trusted_handler_registered_after_the_bot_was_built()
    {
        (Assembly plugin, Type[] types) = CommandsReviewFixTests.EmitProviders(1);
        ConcurrentQueue<(OwnerEventKind Kind, DiscordBot Bot, object Event)> seen = new();
        OwnerEventKind[] kinds = Enum.GetValues<OwnerEventKind>();
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(plugin).Build();
        using DiscordBot untrusted = DiscordBot.NewBuilder().WithToken("x").Build();
        Assert.Null(bot.ShardConnectedHandlers); // nothing from the plugin yet
        try
        {
            // The plugin registers now, after both bots were built
            OwnerEventRegistry.Register(CommandsReviewFixTests.Provider(types[0], [.. kinds.Select(kind => new OwnerEventDefinition(
                kind, kind == OwnerEventKind.RawEvent ? "OWNER_KIND_TEST" : null, (b, e) =>
                {
                    seen.Enqueue((kind, b, e));
                    return ValueTask.CompletedTask;
                }))]));

            ShardConnectionEvent connected = new() { ShardId = 1 };
            ShardConnectionEvent disconnected = new() { ShardId = 2, Error = new IOException("connection lost") };
            ShardConnectionEvent resumed = new() { ShardId = 3 };
            SessionStartsLowEvent low = new() { Limit = new SessionStartLimit { Total = 1000, Remaining = 5, ResetsAt = DateTimeOffset.UnixEpoch, MaxConcurrency = 1, ReadAt = DateTimeOffset.UnixEpoch } };
            StatisticsWarning warning = new() { Message = "slow" };
            ServerStageChangedEvent stage = new() { GuildId = 5, Message = "held back" };
            MessageQueueStoppedEvent stopped = new() { ChannelId = 6, StatusCode = 403, Message = "stopped" };
            RawGatewayEvent raw = new() { Name = "OWNER_KIND_TEST", Data = Json.Parse("{}"), ShardId = 0 };
            Dictionary<OwnerEventKind, object> expected = new()
            {
                [OwnerEventKind.RawEvent] = raw,
                [OwnerEventKind.ShardConnected] = connected,
                [OwnerEventKind.ShardDisconnected] = disconnected,
                [OwnerEventKind.ShardResumed] = resumed,
                [OwnerEventKind.SessionStartsLow] = low,
                [OwnerEventKind.StatisticsWarning] = warning,
                [OwnerEventKind.ServerStageChanged] = stage,
                [OwnerEventKind.MessageQueueStopped] = stopped,
            };
            Assert.Equal(kinds.Order(), expected.Keys.Order()); // a kind added later needs a line here

            // Raised as the bot raises each one
            foreach (DiscordBot target in new[] { untrusted, bot })
            {
                target.RaiseOwnerEvent(Handlers<EventHandler<ShardConnectionEvent>>(target, "ShardConnected"), connected);
                target.RaiseOwnerEvent(Handlers<EventHandler<ShardConnectionEvent>>(target, "ShardDisconnected"), disconnected);
                target.RaiseOwnerEvent(Handlers<EventHandler<ShardConnectionEvent>>(target, "ShardResumed"), resumed);
                target.RaiseOwnerEvent(Handlers<EventHandler<SessionStartsLowEvent>>(target, "SessionStartsLow"), low);
                target.RaiseOwnerEvent(Handlers<EventHandler<StatisticsWarning>>(target, "StatisticsWarning"), warning);
                target.RaiseOwnerEvent(Handlers<EventHandler<MessageQueueStoppedEvent>>(target, "MessageQueueStopped"), stopped);
                Handlers<EventHandler<ServerStageChangedEvent>>(target.Traffic, "StageChanged")?.Invoke(target.Traffic, stage);
                await target.RunOwnerRawAsync(raw);
                await target.RunOwnerRawAsync(raw with { Name = "SOMETHING_ELSE" }); // not its filter
            }
            await CoreReflection.WaitUntilAsync(() => seen.Count >= kinds.Length);

            Assert.Equal(kinds.Length, seen.Count);
            foreach (OwnerEventKind kind in kinds)
            {
                (OwnerEventKind _, DiscordBot who, object e) = Assert.Single(seen, s => s.Kind == kind);
                Assert.Same(bot, who);
                Assert.Same(expected[kind], e);
            }
            // The bot that doesn't trust the plugin connected none of it
            Assert.Null(untrusted.ShardConnectedHandlers);
            Assert.False(untrusted.WantsOwnerRaw("OWNER_KIND_TEST"));
        }
        finally
        {
            OwnerEventRegistry.Forget(plugin);
        }
    }

    [Fact]
    public void A_disposed_bot_stops_listening_to_the_registries()
    {
        (Assembly plugin, Type[] types) = CommandsReviewFixTests.EmitProviders(1);
        DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(plugin).Build();
        using DiscordBot live = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(plugin).Build();
        Delegate ownerListener = BotField(bot, "_onOwnerHandlerAdded"), providerListener = BotField(bot, "_onProviderAdded");
        Assert.Contains(ownerListener, Listeners(typeof(OwnerEventRegistry), "s_added"));
        Assert.Contains(providerListener, Listeners(typeof(GeneratedRegistry), "ProviderAdded"));

        bot.Dispose();

        Assert.DoesNotContain(ownerListener, Listeners(typeof(OwnerEventRegistry), "s_added"));
        Assert.DoesNotContain(providerListener, Listeners(typeof(GeneratedRegistry), "ProviderAdded"));
        try
        {
            OwnerEventRegistry.Register(CommandsReviewFixTests.Provider(types[0],
                new OwnerEventDefinition(OwnerEventKind.RawEvent, "DISPOSE_TEST", static (_, _) => ValueTask.CompletedTask)));

            Assert.False(bot.WantsOwnerRaw("DISPOSE_TEST"));
            Assert.True(live.WantsOwnerRaw("DISPOSE_TEST")); // a live bot that trusts it does pick it up
        }
        finally
        {
            OwnerEventRegistry.Forget(plugin);
        }
    }
}
