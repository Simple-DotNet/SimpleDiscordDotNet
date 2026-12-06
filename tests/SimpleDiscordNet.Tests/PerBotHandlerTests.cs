using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Sharding;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A service whose name says which bot's services it came from.</summary>
public sealed class PerBotGreeting(string name)
{
    public string Name { get; } = name;
}

public sealed class PerBotServices(PerBotGreeting greeting) : IServiceProvider
{
    public object? GetService(Type serviceType) => serviceType == typeof(PerBotGreeting) ? greeting : null;
}

/// <summary>Takes a service and the bot, so generated code has to build it from the calling bot.</summary>
public sealed class PerBotInjectedHandlers
{
    /// <summary>Every instance created, with what it was built from.</summary>
    public static readonly ConcurrentQueue<PerBotInjectedHandlers> Created = new();

    /// <summary>Each button click, by interaction ID, with the instance that handled it.</summary>
    public static readonly ConcurrentDictionary<string, PerBotInjectedHandlers> Calls = new();

    public PerBotInjectedHandlers(PerBotGreeting greeting, DiscordBot bot)
    {
        Greeting = greeting;
        Bot = bot;
        // A slow constructor, so calls that arrive together overlap while it runs
        Thread.Sleep(50);
        Created.Enqueue(this);
    }

    public PerBotGreeting Greeting { get; }

    public DiscordBot Bot { get; }

    [SlashCommand("perbot-who", "Says whose services built the handler")]
    public string Who() => Greeting.Name;

    [ButtonHandler("perbot-touch")]
    public void Touch(InteractionContext ctx) => Calls[ctx.InteractionId] = this;
}

/// <summary>Has only a parameterless constructor, and a handler of every kind that reaches an instance.</summary>
public sealed class PerBotPlainHandlers
{
    /// <summary>Each call, by a key the test chose, with the instance that handled it.</summary>
    public static readonly ConcurrentDictionary<string, PerBotPlainHandlers> Calls = new();

    [ButtonHandler("perbot-plain")]
    public void Click(InteractionContext ctx) => Calls[ctx.InteractionId] = this;

    [SlashCommand("perbot-search", "Searches")]
    public void Search([CommandOption("q", "Query", Autocomplete = true)] string q) { }

    [Autocomplete("perbot-search", "q")]
    public IEnumerable<CommandChoice> Suggest(InteractionContext ctx)
    {
        Calls[ctx.InteractionId] = this;
        return [];
    }

    [OnEvent(nameof(DiscordEvents.WebhooksUpdated))]
    public void WebhooksChanged(WebhooksUpdateEvent e) => Calls[$"event:{e.ChannelId}"] = this;

    [OnShardConnected]
    public void ShardUp(DiscordBot bot, ShardConnectionEvent e) => Calls[$"shard:{e.ShardId}"] = this;
}

/// <summary>Holds its bot, as a handler class with the bot injected does. Nothing else keeps it.</summary>
public sealed class PerBotReleaseHandlers(DiscordBot bot, PerBotGreeting greeting)
{
    [ButtonHandler("perbot-release")]
    public string Release() => $"{bot.BotUser?.Username}{greeting.Name}";
}

/// <summary>Each bot has its own instance of each handler class, built from that bot and its own services.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class PerBotHandlerTests : IDisposable
{
    private static int s_nextId;
    private readonly RestFixture _rest = new();

    private static IGeneratedManifest Manifest { get; } = GeneratedRegistry.Providers
        .Select(p => p.CreateManifest())
        .Single(m => m.Ungrouped.ContainsKey("perbot-who"));

    public void Dispose() => _rest.Dispose();

    // Interaction IDs are snowflakes: the REST client refuses anything else in a route
    private static string NewId() => (880_000_000_000_000_000UL + (ulong)Interlocked.Increment(ref s_nextId)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static DiscordBot NewBot(PerBotGreeting? greeting = null, bool trusted = false)
    {
        DiscordBot.Builder builder = DiscordBot.NewBuilder().WithToken("x");
        if (greeting is not null) builder.WithServices(new PerBotServices(greeting));
        if (trusted) builder.TrustAssembly(typeof(PerBotHandlerTests).Assembly);
        return builder.Build();
    }

    private static InteractionCreateEvent Command(string name, string id, InteractionType type = InteractionType.ApplicationCommand) => new()
    {
        Id = id,
        Token = "t",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = type,
        Author = new Author { Id = 55, Username = "sam" },
        Data = new ApplicationCommandData { Name = name }
    };

    private static InteractionCreateEvent Click(string customId, string id) => new()
    {
        Id = id,
        Token = "t",
        ApplicationId = "2",
        ChannelId = "4",
        Type = InteractionType.MessageComponent,
        Author = new Author { Id = 55, Username = "sam" },
        Component = new MessageComponentData { CustomId = customId, ComponentType = 2 }
    };

    private static ComponentHandler Button(string id) => Manifest.Components.Single(c => c.Id == id);

    /// <summary>Runs a slash command as the bot does: the bot hands the interaction on with itself attached.</summary>
    private async Task<string?> RunCommandAsync(DiscordBot bot, string name)
    {
        SlashCommandService service = new(_rest.Logger);
        service.RegisterGeneratedManifest(Manifest);
        await service.HandleAsync(bot.WithShardLookup(Command(name, NewId())), _rest.Rest, CancellationToken.None);

        JsonElement body = Json.Parse(_rest.Handler.LastBody!);
        JsonElement message = body.TryGetProperty("data", out JsonElement data) ? data : body;
        return message.GetProperty("content").GetString();
    }

    private async Task<PerBotPlainHandlers> ClickPlainAsync(DiscordBot bot)
    {
        string id = NewId();
        await Button("perbot-plain").Invoke(new InteractionContext(_rest.Rest, bot.WithShardLookup(Click("perbot-plain", id))), CancellationToken.None);
        return PerBotPlainHandlers.Calls[id];
    }

    private static async Task<PerBotPlainHandlers> WaitForPlainCallAsync(string key)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!PerBotPlainHandlers.Calls.ContainsKey(key) && DateTime.UtcNow < until) await Task.Delay(10);
        return PerBotPlainHandlers.Calls[key];
    }

    [Fact]
    public async Task Two_bots_each_build_their_own_instance_from_their_own_services_and_bot()
    {
        PerBotGreeting a = new("from bot A");
        PerBotGreeting b = new("from bot B");
        using DiscordBot botA = NewBot(a);
        using DiscordBot botB = NewBot(b); // built last: one shared instance would use this bot's services for both

        Assert.Equal("from bot A", await RunCommandAsync(botA, "perbot-who"));
        Assert.Equal("from bot B", await RunCommandAsync(botB, "perbot-who"));
        Assert.Equal("from bot A", await RunCommandAsync(botA, "perbot-who"));

        PerBotInjectedHandlers forA = Assert.Single(PerBotInjectedHandlers.Created, i => i.Greeting == a);
        PerBotInjectedHandlers forB = Assert.Single(PerBotInjectedHandlers.Created, i => i.Greeting == b);
        Assert.Same(botA, forA.Bot);
        Assert.Same(botB, forB.Bot);
    }

    [Fact]
    public void One_instance_per_bot_per_class_when_first_calls_arrive_together()
    {
        PerBotGreeting a = new("together A");
        PerBotGreeting b = new("together B");
        using DiscordBot botA = NewBot(a);
        using DiscordBot botB = NewBot(b);
        ComponentHandler touch = Button("perbot-touch");
        Dictionary<string, DiscordBot> callers = [];
        ConcurrentQueue<Exception> failures = new();
        List<Thread> threads = [];
        using ManualResetEventSlim go = new();

        for (int i = 0; i < 32; i++)
        {
            DiscordBot bot = i % 2 == 0 ? botA : botB;
            string id = NewId();
            callers[id] = bot;
            InteractionContext ctx = new(_rest.Rest, bot.WithShardLookup(Click("perbot-touch", id)));
            Thread thread = new(() =>
            {
                go.Wait();
                try
                {
                    touch.Invoke(ctx, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                }
            }) { IsBackground = true };
            thread.Start();
            threads.Add(thread);
        }

        go.Set();
        foreach (Thread thread in threads) Assert.True(thread.Join(TimeSpan.FromSeconds(30)));

        Assert.Empty(failures);
        PerBotInjectedHandlers forA = Assert.Single(PerBotInjectedHandlers.Created, i => i.Greeting == a);
        PerBotInjectedHandlers forB = Assert.Single(PerBotInjectedHandlers.Created, i => i.Greeting == b);
        foreach ((string id, DiscordBot bot) in callers)
        {
            Assert.Same(bot == botA ? forA : forB, PerBotInjectedHandlers.Calls[id]);
        }
    }

    [Fact]
    public async Task A_handler_class_with_a_parameterless_constructor_is_per_bot_too()
    {
        using DiscordBot botA = NewBot();
        using DiscordBot botB = NewBot();

        PerBotPlainHandlers firstA = await ClickPlainAsync(botA);
        PerBotPlainHandlers secondA = await ClickPlainAsync(botA);
        PerBotPlainHandlers firstB = await ClickPlainAsync(botB);

        Assert.Same(firstA, secondA);
        Assert.NotSame(firstA, firstB);
        Assert.Same(firstB, await ClickPlainAsync(botB));
    }

    [Fact]
    public async Task Autocomplete_events_and_owner_events_use_the_calling_bots_instance()
    {
        using DiscordBot botA = NewBot(trusted: true);
        using DiscordBot botB = NewBot(trusted: true);
        PerBotPlainHandlers forA = await ClickPlainAsync(botA);
        PerBotPlainHandlers forB = await ClickPlainAsync(botB);
        Assert.NotSame(forA, forB);

        // Autocomplete
        AutocompleteHandler suggest = Manifest.AutocompleteHandlers["perbot-search:q"];
        foreach ((DiscordBot bot, PerBotPlainHandlers expected) in new[] { (botA, forA), (botB, forB) })
        {
            string id = NewId();
            await suggest.Invoke(new InteractionContext(_rest.Rest, bot.WithShardLookup(Command("perbot-search", id, InteractionType.ApplicationCommandAutocomplete))), CancellationToken.None);
            Assert.Same(expected, PerBotPlainHandlers.Calls[id]);
        }

        // A DiscordEvents event: its sender is the bot that raised it
        DiscordEvents.RaiseWebhooksUpdated(botA, new WebhooksUpdateEvent { GuildId = 1, ChannelId = 9101 });
        DiscordEvents.RaiseWebhooksUpdated(botB, new WebhooksUpdateEvent { GuildId = 1, ChannelId = 9102 });
        Assert.Same(forA, await WaitForPlainCallAsync("event:9101"));
        Assert.Same(forB, await WaitForPlainCallAsync("event:9102"));

        // An owner-only event
        botA.RaiseShardConnected(9201);
        botB.RaiseShardConnected(9202);
        Assert.Same(forA, await WaitForPlainCallAsync("shard:9201"));
        Assert.Same(forB, await WaitForPlainCallAsync("shard:9202"));
    }

    [Fact]
    public void A_disposed_bot_is_not_kept_alive_by_its_handler_class_instances()
    {
        WeakReference bot = UseAndDisposeBot();

        // No clock is involved: the bot is unreachable once UseAndDisposeBot (not inlined, so no local of this method
        // holds it) returns. The passes only give the finalizer queue and the runtime's own caches a few more chances to
        // let go of it, so a pass or two more never changes what is being proved: that nothing in the library holds it
        for (int i = 0; i < 50 && bot.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(bot.IsAlive);
    }

    /// <summary>Builds a bot, has it create a handler class instance that holds the bot, then disposes it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference UseAndDisposeBot()
    {
        DiscordBot bot = NewBot(new PerBotGreeting("released"));
        Button("perbot-release")
            .Invoke(new InteractionContext(_rest.Rest, bot.WithShardLookup(Click("perbot-release", NewId()))), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        Assert.Contains("released", _rest.Handler.LastBody);
        bot.Dispose();
        return new WeakReference(bot);
    }
}
