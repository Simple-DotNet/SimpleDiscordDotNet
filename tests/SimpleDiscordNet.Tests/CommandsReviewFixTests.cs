using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A clock that only moves when told to, with timers that fire when it passes their time.</summary>
internal sealed class CommandsTestClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _now;
    }

    /// <summary>Timers waiting to fire.</summary>
    public int ActiveTimers
    {
        get
        {
            lock (_gate) return _timers.Count(static t => t.Due is not null);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        FakeTimer timer = new(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        List<FakeTimer> due = [];
        lock (_gate)
        {
            _now += by;
            foreach (FakeTimer timer in _timers)
            {
                if (timer.Due is not { } at || at > _now) continue;
                due.Add(timer);
                timer.Due = timer.Period == Timeout.InfiniteTimeSpan || timer.Period == TimeSpan.Zero ? null : _now + timer.Period;
            }
        }
        foreach (FakeTimer timer in due) timer.Fire();
    }

    private sealed class FakeTimer(CommandsTestClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due;
        public TimeSpan Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                if (!clock._timers.Contains(this)) clock._timers.Add(this);
                Period = period;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (clock._gate)
            {
                Due = null;
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Fixes from the 2026-12-05 review of the command registry, mapped handlers and owner-only events. Runs alone: some
/// tests add to and remove from the process-wide OwnerEventRegistry, which every live bot listens to.
/// </summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class CommandsReviewFixTests
{
    private const ulong Guild = 10;

    private sealed class NoScope : IDisposable
    {
        public void Dispose() { }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting.");
            await Task.Delay(5);
        }
    }

    private static ConcurrentDictionary<ulong, byte> Queued(GuildCommandRegistry registry)
        => (ConcurrentDictionary<ulong, byte>)typeof(GuildCommandRegistry).GetField("_queued", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registry)!;

    private static int Count(string list, string name) => list.Split($"\"name\":\"{name}\"").Length - 1;

    // ----- H1: a timeout while sending is a failed send, tried again; only stopping ends the loop -----

    [Fact]
    public async Task A_timeout_while_sending_is_retried_and_the_loop_keeps_running()
    {
        CommandsTestClock clock = new();
        int puts = 0;
        TaskCompletionSource retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GuildCommandRegistry registry = new(
            _ => [new ApplicationCommandDefinition { name = "ping", type = 1, description = "d" }], () => [], _ => false,
            (_, method, _, _, _) =>
            {
                if (method != HttpMethod.Put) return Task.FromResult(new RawRestResponse { StatusCode = 200, Body = "[]"u8.ToArray() });
                if (Interlocked.Increment(ref puts) == 1)
                    return Task.FromException<RawRestResponse>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));
                retried.TrySetResult();
                return Task.FromResult(new RawRestResponse { StatusCode = 200, Body = "[]"u8.ToArray() });
            },
            _ => Task.FromResult("900"), () => new NoScope(), new NativeLogger(LogLevel.Critical), clock);
        using CancellationTokenSource stop = new();
        Task loop = registry.RunAsync(stop.Token);

        registry.Enqueue(Guild);
        await WaitUntilAsync(() => Volatile.Read(ref puts) == 1 && clock.ActiveTimers >= 2); // the claim window and the retry
        Assert.False(loop.IsCompleted);                                                      // the timeout didn't end the loop

        clock.Advance(GuildCommandRegistry.RetryDelay(1));
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, Volatile.Read(ref puts));

        stop.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(10)); // stopping ends it, without an exception
    }

    [Fact]
    public void Retries_wait_longer_each_time_up_to_ten_minutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), GuildCommandRegistry.RetryDelay(1));
        Assert.Equal(TimeSpan.FromMinutes(1), GuildCommandRegistry.RetryDelay(2));
        Assert.Equal(TimeSpan.FromMinutes(8), GuildCommandRegistry.RetryDelay(5));
        Assert.Equal(TimeSpan.FromMinutes(10), GuildCommandRegistry.RetryDelay(6));
        Assert.Equal(TimeSpan.FromMinutes(10), GuildCommandRegistry.RetryDelay(GuildCommandRegistry.MaxRetries));
    }

    // ----- H2: commands read back after a restart stay unclaimed only until the client sends them -----

    private const string BeforeRestart = """[{"id":"1","name":"status","type":1,"description":"d"},{"id":"2","name":"play","type":1,"description":"d"},{"id":"3","name":"old-bot","type":1,"description":"removed from the bot"}]""";

    private static FakeHostBackend RestartedBackend()
    {
        FakeHostBackend backend = new() { Owner = [new ApplicationCommandDefinition { name = "status", type = 1, description = "The bot's own" }] };
        backend.Replies["GET /applications/900/guilds/10/commands"] = (200, BeforeRestart);
        return backend;
    }

    [Fact]
    public async Task A_command_the_client_sends_one_by_one_after_a_restart_survives_the_claim_window()
    {
        FakeHostBackend backend = RestartedBackend();
        await backend.Commands.SyncAsync(Guild, force: true, CancellationToken.None);

        RawRestResponse created = await backend.Commands.ClientCallAsync(Guild, "POST", "", Encoding.UTF8.GetBytes("""{"name":"stop","description":"Stops"}"""), CancellationToken.None);
        RawRestResponse resent = await backend.Commands.ClientCallAsync(Guild, "POST", "", Encoding.UTF8.GetBytes("""{"name":"play","description":"Plays"}"""), CancellationToken.None);
        await backend.Commands.ExpireUnclaimedAsync(CancellationToken.None);
        await backend.Commands.SyncAsync(Guild, force: false, CancellationToken.None);

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(200, resent.StatusCode);                    // the same name and type: replaces the read-back one (200, as Discord answers)
        Assert.Equal(1, Count(backend.LastCommandList, "stop")); // created after the restart: the client's own
        Assert.Equal(1, Count(backend.LastCommandList, "play")); // sent again: claimed
        Assert.Equal(0, Count(backend.LastCommandList, "old-bot")); // nobody claimed it: removed
        Assert.Equal(1, Count(backend.LastCommandList, "status"));
    }

    [Fact]
    public async Task A_command_read_back_after_a_restart_still_goes_to_the_client_until_the_window_ends()
    {
        FakeHostBackend backend = RestartedBackend();
        await backend.Commands.SyncAsync(Guild, force: true, CancellationToken.None);

        Assert.True(backend.Commands.IsClientCommand(Guild, backend.CommandIds["old-bot/1"]));
        Assert.False(backend.Commands.IsClientCommand(Guild, backend.CommandIds["status/1"]));

        await backend.Commands.ExpireUnclaimedAsync(CancellationToken.None);
        await backend.Commands.SyncAsync(Guild, force: false, CancellationToken.None);

        Assert.False(backend.Commands.IsClientCommand(Guild, backend.CommandIds["old-bot/1"]));
    }

    // ----- M3: before a hosted server's list is read, its client's commands still go to the client -----

    [Fact]
    public void Before_the_list_is_read_a_command_that_is_not_the_bots_own_goes_to_the_client()
    {
        FakeHostBackend backend = new()
        {
            Owner = [new ApplicationCommandDefinition { name = "status", type = 1, description = "d" }],
            Global = [new ApplicationCommandDefinition { name = "help", type = 1, description = "d" }]
        };

        Assert.True(backend.Commands.IsClientCommand(Guild, 555, "play", 1));
        Assert.False(backend.Commands.IsClientCommand(Guild, 556, "status", 1));
        Assert.False(backend.Commands.IsClientCommand(Guild, 557, "help", 1));
        Assert.True(Queued(backend.Commands).ContainsKey(Guild)); // the list is read soon, then IDs decide
    }

    // ----- M4: a server that arrived while the bot had no commands gets the commands added later -----

    [Fact]
    public void A_server_that_arrived_with_nothing_to_send_is_sent_commands_added_later()
    {
        FakeHostBackend backend = new() { Hosted = false };

        backend.Commands.Arrived(40);
        Assert.False(Queued(backend.Commands).ContainsKey(40)); // nothing to send yet

        backend.Commands.EnqueueKnown();                         // commands were added
        Assert.True(Queued(backend.Commands).ContainsKey(40));
    }

    [Fact]
    public void A_hosted_server_that_arrives_is_queued_so_its_clients_commands_are_read()
    {
        FakeHostBackend backend = new() { Hosted = true };

        backend.Commands.Arrived(41);

        Assert.True(Queued(backend.Commands).ContainsKey(41));
    }

    // ----- M5, L9, M8, L12: mapped handlers -----

    private static CommandHandler Handler(Func<InteractionContext, CancellationToken, ValueTask> invoke) => new(true, false, false, invoke);

    private static ComponentHandler Component(string id) => new(id, true, true, false, false, static (_, _) => ValueTask.CompletedTask);

    private static readonly Func<InteractionContext, CancellationToken, ValueTask> Same = static (_, _) => ValueTask.CompletedTask;

    private static ApplicationCommandData Data(string name, string? sub = null) => new() { Name = name, Subcommand = sub };

    [Fact]
    public void Disposing_an_older_mapping_keeps_a_newer_one_with_an_equal_handler()
    {
        RuntimeCommands runtime = new();
        IDisposable older = runtime.MapCommand(0, "ping", Handler(Same));
        IDisposable newer = runtime.MapCommand(0, "ping", Handler(Same)); // an equal record: same code, same settings
        Assert.Equal(Handler(Same), Handler(Same));

        older.Dispose();

        Assert.True(runtime.TryGetCommand("7", Data("ping"), out _));
        newer.Dispose();
        Assert.False(runtime.TryGetCommand("7", Data("ping"), out _));
    }

    [Fact]
    public void Disposing_an_older_component_mapping_keeps_a_newer_equal_one()
    {
        RuntimeCommands runtime = new();
        IDisposable older = runtime.MapComponent(0, "vote:", Component("vote:"));
        IDisposable newer = runtime.MapComponent(0, "vote:", Component("vote:"));

        older.Dispose();

        Assert.True(runtime.TryGetComponent("7", "vote:yes", out _));
        newer.Dispose();
        Assert.False(runtime.TryGetComponent("7", "vote:yes", out _));
    }

    [Fact]
    public void IsEmpty_follows_what_is_mapped()
    {
        RuntimeCommands runtime = new();
        Assert.True(runtime.IsEmpty);

        IDisposable first = runtime.MapCommand(0, "ping", Handler(Same));
        IDisposable replaced = runtime.MapCommand(0, "ping", Handler(static (_, _) => ValueTask.CompletedTask));
        IDisposable button = runtime.MapComponent(7, "b:", Component("b:"));
        runtime.MapAutocomplete(7, "color", "name", new AutocompleteHandler(static (_, _) => ValueTask.FromResult<IEnumerable<CommandChoice>>([])));
        Assert.False(runtime.IsEmpty);

        first.Dispose();    // already replaced: removes nothing
        replaced.Dispose();
        button.Dispose();
        button.Dispose();   // twice does nothing
        Assert.False(runtime.IsEmpty); // the autocomplete is left

        Assert.Equal(1, runtime.RemoveServer(7));
        Assert.True(runtime.IsEmpty);
    }

    [Fact]
    public void Component_prefixes_find_the_longest_match_by_length_and_fall_back_when_one_is_removed()
    {
        RuntimeCommands runtime = new();
        for (int i = 0; i < 500; i++) runtime.MapComponent((ulong)(100 + i), $"other{i}:", Component("x")); // other servers
        ComponentHandler shortest = Component("a");
        ComponentHandler middle = Component("ab");
        ComponentHandler own = Component("own");
        runtime.MapComponent(0, "a", shortest);
        runtime.MapComponent(0, "ab", middle);
        IDisposable longest = runtime.MapComponent(0, "abc", Component("abc"));
        runtime.MapComponent(7, "a", own);

        Assert.True(runtime.TryGetComponent("8", "abcd", out ComponentHandler? found));
        Assert.Equal("abc", found.Id);
        Assert.True(runtime.TryGetComponent("7", "abcd", out found));
        Assert.Same(own, found);                                     // the server's own wins, even when shorter
        Assert.False(runtime.TryGetComponent("8", "zzz", out _));
        Assert.False(runtime.TryGetComponent("8", "", out _));

        longest.Dispose();
        Assert.True(runtime.TryGetComponent("8", "abcd", out found));
        Assert.Same(middle, found);
    }

    [Fact]
    public void Slash_command_paths_are_lowercase_like_Discords_names_and_menu_names_keep_their_case()
    {
        RuntimeCommands runtime = new();
        runtime.MapCommand(0, "Mod  BAN", Handler(Same));
        runtime.MapMenu(0, "Report User", Handler(Same));
        runtime.MapAutocomplete(0, "Color", "Name", new AutocompleteHandler(static (_, _) => ValueTask.FromResult<IEnumerable<CommandChoice>>([])));

        Assert.Equal("mod ban", RuntimeCommands.NormalizePath("Mod  BAN"));
        Assert.True(runtime.TryGetCommand("7", Data("mod", sub: "ban"), out _));
        Assert.True(runtime.TryGetCommand("7", new ApplicationCommandData { Name = "Report User", TargetId = "1" }, out _));
        Assert.False(runtime.TryGetCommand("7", new ApplicationCommandData { Name = "report user", TargetId = "1" }, out _));
        Assert.True(runtime.TryGetAutocomplete("7", "color:name", out _));
    }

    // ----- L11: at most 25 autocomplete choices -----

    [Fact]
    public void Autocomplete_sends_at_most_25_choices_and_reads_no_further()
    {
        int read = 0;
        IEnumerable<CommandChoice> Endless()
        {
            for (int i = 0; ; i++)
            {
                read++;
                yield return CommandChoice.Create($"c{i}", $"v{i}");
            }
        }

        CommandChoice[] sent = AutocompleteService.Limit(Endless());

        Assert.Equal(25, sent.Length);
        Assert.Equal(25, read);
        Assert.Equal(3, AutocompleteService.Limit([CommandChoice.Create("a", "a"), CommandChoice.Create("b", "b"), CommandChoice.Create("c", "c")]).Length);
    }

    // ----- M6, M7, L13: owner-only handler registration -----

    /// <summary>
    /// Provider types in a new assembly, like a plugin's: each returns its static Events field. The assembly isn't
    /// trusted by any bot, so registering them changes nothing for other tests.
    /// </summary>
    internal static (Assembly Assembly, Type[] Types) EmitProviders(int count)
    {
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("CommandsTestPlugin" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.RunAndCollect);
        ModuleBuilder module = assembly.DefineDynamicModule("Plugin");
        Type listType = typeof(IReadOnlyList<OwnerEventDefinition>);
        MethodInfo interfaceGetter = typeof(IOwnerEventProvider).GetProperty(nameof(IOwnerEventProvider.OwnerEvents))!.GetMethod!;
        Type[] types = new Type[count];
        for (int i = 0; i < count; i++)
        {
            TypeBuilder type = module.DefineType($"Provider{i}", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
            type.AddInterfaceImplementation(typeof(IOwnerEventProvider));
            FieldBuilder field = type.DefineField("Events", listType, FieldAttributes.Public | FieldAttributes.Static);
            MethodBuilder getter = type.DefineMethod("get_OwnerEvents",
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.SpecialName,
                listType, Type.EmptyTypes);
            ILGenerator il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            type.DefineProperty("OwnerEvents", PropertyAttributes.None, listType, null).SetGetMethod(getter);
            type.DefineMethodOverride(getter, interfaceGetter);
            type.DefineDefaultConstructor(MethodAttributes.Public);
            types[i] = type.CreateType();
        }
        return (types[0].Assembly, types); // the runtime assembly the types report, not the builder object
    }

    internal static IOwnerEventProvider Provider(Type type, params OwnerEventDefinition[] events)
    {
        type.GetField("Events")!.SetValue(null, events);
        return (IOwnerEventProvider)Activator.CreateInstance(type)!;
    }

    private static OwnerEventDefinition Raw(Func<DiscordBot, object, ValueTask> invoke) => new(OwnerEventKind.RawEvent, "COMMANDS_TEST_NEVER_SENT", invoke);

    [Fact]
    public void A_handlers_assembly_is_its_providers_own_and_a_provider_registers_once()
    {
        (Assembly plugin, Type[] types) = EmitProviders(1);
        try
        {
            IOwnerEventProvider provider = Provider(types[0], Raw(static (_, _) => ValueTask.CompletedTask));

            OwnerEventRegistry.Register(provider);
            OwnerEventRegistry.Register(provider); // again: nothing more

            OwnerEventHandler[] registered = Array.FindAll(OwnerEventRegistry.Handlers, h => h.Assembly == plugin);
            Assert.Single(registered);
            Assert.NotEqual(typeof(CommandsReviewFixTests).Assembly, registered[0].Assembly); // not the caller's
        }
        finally
        {
            OwnerEventRegistry.Forget(plugin);
        }
    }

    [Fact]
    public async Task Forgetting_an_assembly_stops_its_handlers_even_where_a_bot_attached_them()
    {
        (Assembly plugin, Type[] types) = EmitProviders(1);
        int runs = 0;
        int removed = 0;
        SimpleDiscordNet.Events.RawGatewayEvent raw = new() { Name = "COMMANDS_TEST_NEVER_SENT", Data = Json.Parse("{}"), ShardId = 0 };
        try
        {
            // A bot that trusts the plugin attaches its handler when it registers (a plugin loaded while the bot runs)
            using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(plugin).Build();
            OwnerEventRegistry.Register(Provider(types[0], Raw((_, _) => { Interlocked.Increment(ref runs); return ValueTask.CompletedTask; })));
            OwnerEventHandler attached = Array.Find(OwnerEventRegistry.Handlers, h => h.Assembly == plugin)!;
            Assert.True(bot.WantsOwnerRaw(raw.Name));
            await bot.RunOwnerRawAsync(raw);
            Assert.Equal(1, runs);

            removed = OwnerEventRegistry.Forget(plugin);
            await bot.RunOwnerRawAsync(raw); // the bot still holds the handler it attached, which no longer runs

            Assert.Equal(1, removed);
            Assert.Equal(1, runs);
            Assert.True(attached.Forgotten);
            Assert.DoesNotContain(OwnerEventRegistry.Handlers, h => h.Assembly == plugin);
        }
        finally
        {
            // A failure before the Forget above must not leave the handler registered for the other tests
            if (removed == 0) OwnerEventRegistry.Forget(plugin);
        }
    }

    [Fact]
    public void Subscribing_while_handlers_register_gives_each_one_exactly_once()
    {
        // Subscribe joins the Added list and reads the handlers in one step, under the registry's lock. This test holds
        // that lock (re-entrant, so this thread can still register), starts a subscriber, and registers a handler while
        // the subscriber waits for the lock: it must get that handler in its snapshot, and not again through Added. A
        // subscriber that read the handlers before taking the lock would miss it.
        (Assembly plugin, Type[] types) = EmitProviders(3);
        Lock gate = (Lock)(typeof(OwnerEventRegistry).GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingFieldException(nameof(OwnerEventRegistry), "Gate")).GetValue(null)!;
        ConcurrentQueue<OwnerEventHandler> raised = new();
        Action<OwnerEventHandler> added = h => { if (h.Assembly == plugin) raised.Enqueue(h); };
        OwnerEventHandler[]? snapshot = null;
        Thread subscriber = new(() => snapshot = OwnerEventRegistry.Subscribe(added)) { IsBackground = true };
        try
        {
            // Run once first, so the subscriber's first wait is the lock and not the method being compiled
            OwnerEventRegistry.Subscribe(added);
            OwnerEventRegistry.Unsubscribe(added);
            OwnerEventRegistry.Register(Provider(types[0], Raw(static (_, _) => ValueTask.CompletedTask))); // before: in the snapshot only
            gate.Enter();
            try
            {
                subscriber.Start();
                Assert.True(SpinWait.SpinUntil(() => (subscriber.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(10)),
                    "the subscriber never waited for the registry's lock");
                OwnerEventRegistry.Register(Provider(types[1], Raw(static (_, _) => ValueTask.CompletedTask))); // while it waits
            }
            finally
            {
                gate.Exit();
            }
            Assert.True(subscriber.Join(TimeSpan.FromSeconds(10)));
            OwnerEventRegistry.Register(Provider(types[2], Raw(static (_, _) => ValueTask.CompletedTask))); // after: through Added only

            OwnerEventHandler[] inSnapshot = Array.FindAll(snapshot!, h => h.Assembly == plugin);
            OwnerEventHandler[] all = [.. inSnapshot, .. raised];
            Assert.Equal(2, inSnapshot.Length);
            OwnerEventHandler late = Assert.Single(raised);
            Assert.DoesNotContain(late, inSnapshot);
            Assert.Equal(3, all.Distinct().Count());
        }
        finally
        {
            OwnerEventRegistry.Unsubscribe(added);
            OwnerEventRegistry.Forget(plugin);
        }
    }
}
