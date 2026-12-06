using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Attribute code added while running (Quasar's plugins), a bot for one named server, and handlers in raw mode.
/// Runs alone: it adds to the process-wide GeneratedRegistry, and interactions raise the static DiscordEvents.
/// </summary>
[Collection(nameof(StaticEventsCollection))]
public class RuntimeCommandLoadingTests
{
    private sealed class LateProvider(string name) : IGeneratedManifestProvider
    {
        public IGeneratedManifest CreateManifest() => Manifest(name, new CommandHandler(false, false, false, static (_, _) => ValueTask.CompletedTask));
    }

    private static RuntimeManifest Manifest(string name, CommandHandler handler) => new()
    {
        Ungrouped = new Dictionary<string, CommandHandler> { [name] = handler },
        Grouped = new Dictionary<string, IReadOnlyDictionary<string, CommandHandler>>(),
        SubGrouped = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>>>(),
        Components = [],
        AutocompleteHandlers = new Dictionary<string, AutocompleteHandler>(),
        Definitions = [new ApplicationCommandDefinition { name = name, type = 1, description = "d" }],
        HelpIndex = new Dictionary<string, string>(),
    };

    [Fact]
    public void Attribute_code_that_registers_after_the_bot_is_built_is_picked_up()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithCommandRegistration(CommandRegistration.PerServer).Build();
        LateProvider late = new("late-plugin-command");
        try
        {
            GeneratedRegistry.Register(late);

            Assert.Contains(bot.GeneratedForGuild(10), c => c.name == "late-plugin-command");
        }
        finally
        {
            GeneratedRegistry.Unregister(late);
        }
    }

    [Fact]
    public void A_bot_for_one_server_registers_its_commands_only_there()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").ForServer(10).Build();
        bot.RegisterGeneratedHandlers(Manifest("quasar-status", new CommandHandler(false, false, false, static (_, _) => ValueTask.CompletedTask)));

        Assert.Contains(bot.GeneratedForGuild(10), c => c.name == "quasar-status");
        Assert.Empty(bot.GeneratedForGuild(20));
        Assert.Empty(bot.GlobalDefinitions()); // ForServer: nothing global, whatever the setting or [Global]
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.NewBuilder().ForServer(0));
    }

    [Fact]
    public void Commands_with_a_server_list_go_only_to_those_servers_even_in_global_mode()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
        RuntimeManifest manifest = Manifest("admin-only", new CommandHandler(false, false, false, static (_, _) => ValueTask.CompletedTask));
        manifest.Definitions[0].ServerLists = ["admins"];
        bot.RegisterGeneratedHandlers(manifest);
        bot.SetServerList("admins", [5]);

        Assert.DoesNotContain(bot.GlobalDefinitions(), c => c.name == "admin-only");

        Assert.Contains(bot.GeneratedForGuild(5), c => c.name == "admin-only");
        Assert.DoesNotContain(bot.GeneratedForGuild(6), c => c.name == "admin-only");
    }

    [Fact]
    public void A_bot_for_one_server_sends_its_list_again_after_a_fresh_login()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").ForServer(10).Build();
        GuildCommandRegistry registry = (GuildCommandRegistry)typeof(DiscordBot).GetField("_commandRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bot)!;
        var queued = (System.Collections.Concurrent.ConcurrentDictionary<ulong, byte>)typeof(GuildCommandRegistry)
            .GetField("_queued", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registry)!;
        MethodInfo dispatch = typeof(DiscordBot).GetMethod("OnRawDispatch", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using JsonDocument ready = JsonDocument.Parse("{}");

        dispatch.Invoke(bot, [0, "READY", ready.RootElement, null]);
        Assert.False(queued.ContainsKey(10)); // the first login: start already sends it

        dispatch.Invoke(bot, [0, "READY", ready.RootElement, null]);
        Assert.True(queued.ContainsKey(10));  // a later fresh login: the host may have restarted
    }

    [Fact]
    public void Removing_a_manifest_takes_only_its_own_handlers()
    {
        SlashCommandService service = new(new NativeLogger(LogLevel.Warning));
        CommandHandler first = new(false, false, false, static (_, _) => ValueTask.CompletedTask);
        CommandHandler second = new(false, false, false, static (_, _) => ValueTask.CompletedTask);
        RuntimeManifest old = Manifest("shared", first);
        service.RegisterGeneratedManifest(old);
        service.RegisterGeneratedManifest(Manifest("shared", second)); // a newer load replaced it

        service.UnregisterGeneratedManifest(old);                       // removing the old one leaves the newer

        Assert.True(service.HasUngrouped("shared"));
        service.UnregisterGeneratedManifest(Manifest("shared", second));
        Assert.False(service.HasUngrouped("shared"));
    }

    [Fact]
    public async Task Handlers_can_be_mapped_in_raw_mode_and_run_from_the_gateway()
    {
        // Raw mode runs handlers too (decided 2026-12-05)
        using RestFixture rest = new();
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithRawMode().Build();
        CoreReflection.UseStubRest(bot, rest);
        TaskCompletionSource<string> commandRan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string> buttonRan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable command = bot.MapCommand("ping", (ctx, _) =>
        {
            commandRan.TrySetResult(ctx.InteractionId);
            return ValueTask.CompletedTask;
        }, autoDefer: false);
        using IDisposable button = bot.MapComponent("vote:", (ctx, _) =>
        {
            buttonRan.TrySetResult(ctx.InteractionId);
            return ValueTask.CompletedTask;
        }, autoDefer: false);

        // Interactions arrive as Discord sends them, through the raw-mode gateway the bot made
        Gateway.GatewayClient gateway = Assert.IsType<Gateway.GatewayClient>(CoreReflection.Field(bot, "_gateway"));
        Assert.True(gateway.RawMode);
        gateway.HandleDispatch("INTERACTION_CREATE", Json.Parse(
            $$$"""{"id":"11","token":"t","application_id":"900","type":2,"guild_id":"3","channel_id":"4","member":{{{Json.Member}}},"data":{"id":"55","name":"ping","type":1}}"""));
        gateway.HandleDispatch("INTERACTION_CREATE", Json.Parse(
            $$$"""{"id":"12","token":"t","application_id":"900","type":3,"guild_id":"3","channel_id":"4","member":{{{Json.Member}}},"data":{"custom_id":"vote:1","component_type":2}}"""));

        Assert.Equal("11", await commandRan.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("12", await buttonRan.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
