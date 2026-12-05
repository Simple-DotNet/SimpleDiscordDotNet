using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class RuntimeCommandTests : IDisposable
{
    private readonly RestFixture _rest = new();
    private readonly RuntimeCommands _runtime = new();

    public void Dispose() => _rest.Dispose();

    private static InteractionCreateEvent Command(string? guildId, string name, string? sub = null, string? group = null, string? targetId = null) => new()
    {
        Id = "1",
        Token = "t",
        ApplicationId = "2",
        GuildId = guildId,
        ChannelId = "4",
        Type = InteractionType.ApplicationCommand,
        Author = new Author { Id = 55, Username = "sam" },
        Data = new ApplicationCommandData { Name = name, Subcommand = sub, SubcommandGroup = group, TargetId = targetId }
    };

    private static CommandHandler Handler(List<string> calls, string label)
        => new(true, false, false, (_, _) => { calls.Add(label); return ValueTask.CompletedTask; });

    private Task RunAsync(InteractionCreateEvent e)
        => new SlashCommandService(_rest.Logger, runtime: _runtime).HandleAsync(e, _rest.Rest, CancellationToken.None);

    [Fact]
    public async Task A_servers_own_handler_wins_over_one_for_every_server()
    {
        List<string> calls = [];
        _runtime.MapCommand(0, "ping", Handler(calls, "any"));
        _runtime.MapCommand(7, "ping", Handler(calls, "own"));

        await RunAsync(Command("7", "ping"));
        await RunAsync(Command("8", "ping"));
        await RunAsync(Command(null, "ping"));

        Assert.Equal(["own", "any", "any"], calls);
    }

    [Fact]
    public async Task Subcommands_and_groups_are_found_by_their_path()
    {
        List<string> calls = [];
        _runtime.MapCommand(0, "mod  ban", Handler(calls, "sub"));
        _runtime.MapCommand(0, "mod user ban", Handler(calls, "group"));

        await RunAsync(Command("7", "mod", sub: "ban"));
        await RunAsync(Command("7", "mod", sub: "ban", group: "user"));

        Assert.Equal(["sub", "group"], calls);
        Assert.Throws<ArgumentException>(() => _runtime.MapCommand(0, "a b c d", Handler(calls, "x")));
    }

    [Fact]
    public async Task Menu_commands_are_kept_apart_from_slash_commands_with_the_same_name()
    {
        List<string> calls = [];
        _runtime.MapCommand(0, "Report", Handler(calls, "slash"));
        _runtime.MapMenu(0, "Report", Handler(calls, "menu"));

        await RunAsync(Command("7", "Report", targetId: "99"));

        Assert.Equal(["menu"], calls);
    }

    [Fact]
    public async Task Disposing_a_mapping_removes_it_but_not_a_newer_replacement()
    {
        List<string> calls = [];
        IDisposable first = _runtime.MapCommand(7, "ping", Handler(calls, "first"));
        _runtime.MapCommand(7, "ping", Handler(calls, "second"));

        first.Dispose();
        await RunAsync(Command("7", "ping"));

        Assert.Equal(["second"], calls);
    }

    [Fact]
    public async Task Removing_a_server_keeps_handlers_for_every_server()
    {
        List<string> calls = [];
        _runtime.MapCommand(0, "ping", Handler(calls, "any"));
        _runtime.MapCommand(7, "ping", Handler(calls, "own"));
        _runtime.MapComponent(7, "vote:", new ComponentHandler("vote:", true, true, false, false, (_, _) => ValueTask.CompletedTask));

        Assert.Equal(2, _runtime.RemoveServer(7));
        await RunAsync(Command("7", "ping"));

        Assert.Equal(["any"], calls);
    }

    [Fact]
    public async Task A_mapped_handler_runs_before_an_attribute_handler_of_the_same_name()
    {
        List<string> calls = [];
        SlashCommandService service = new(_rest.Logger, runtime: _runtime);
        service.RegisterGenerated(null, "ping", Handler(calls, "generated"));
        _runtime.MapCommand(0, "ping", Handler(calls, "mapped"));

        await service.HandleAsync(Command("7", "ping"), _rest.Rest, CancellationToken.None);

        Assert.Equal(["mapped"], calls);
    }

    [Fact]
    public async Task Components_match_the_longest_prefix_and_the_servers_own_first()
    {
        List<string> calls = [];
        ComponentHandler Make(string prefix, string label) => new(prefix, true, true, false, false, (_, _) => { calls.Add(label); return ValueTask.CompletedTask; });
        _runtime.MapComponent(0, "vote:", Make("vote:", "any"));
        _runtime.MapComponent(0, "vote:yes", Make("vote:yes", "any-long"));
        _runtime.MapComponent(7, "vote:", Make("vote:", "own"));
        ComponentService service = new(_rest.Logger, _runtime);

        async Task Click(string guild, string id) => await service.HandleAsync(new InteractionCreateEvent
        {
            Id = "9", Token = "click", ApplicationId = "2", GuildId = guild, ChannelId = "4",
            Type = InteractionType.MessageComponent,
            Author = new Author { Id = 55, Username = "x" },
            Component = new MessageComponentData { CustomId = id, ComponentType = 2 }
        }, _rest.Rest, CancellationToken.None);

        await Click("8", "vote:yes:1");
        await Click("8", "vote:no");
        await Click("7", "vote:yes:1");

        Assert.Equal(["any-long", "any", "own"], calls);
    }

    [Fact]
    public void Autocomplete_uses_the_same_key_as_generated_handlers()
    {
        AutocompleteHandler handler = new((_, _) => ValueTask.FromResult<IEnumerable<CommandChoice>>([]));
        _runtime.MapAutocomplete(7, "mod user ban", "reason", handler);

        Assert.True(_runtime.TryGetAutocomplete("7", "mod:user:ban:reason", out AutocompleteHandler found));
        Assert.Same(handler, found);
        Assert.False(_runtime.TryGetAutocomplete("8", "mod:user:ban:reason", out _));
    }
}

public class RuntimeCommandBotTests
{
    [Fact]
    public async Task Setting_a_servers_commands_sends_one_bulk_overwrite()
    {
        using BotFixture fixture = new();
        typeof(DiscordBot).GetField("_applicationId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fixture.Bot, "99");
        fixture.RespondWith("[]");

        await fixture.Bot.SetGuildCommandsAsync(7, [CommandBuilder.Slash("rules", "Shows the rules").Build()]);

        Assert.Equal(HttpMethod.Put, fixture.Handler.Requests[^1].Method);
        Assert.Equal("/applications/99/guilds/7/commands", fixture.LastRoute);
        JsonElement body = Json.Parse(fixture.Handler.LastBody!);
        Assert.Equal("rules", body[0].GetProperty("name").GetString());
        Assert.Equal(1, body[0].GetProperty("type").GetInt32());

        await fixture.Bot.ClearGuildCommandsAsync(7);
        Assert.Equal("[]", fixture.Handler.LastBody);
    }

    [Fact]
    public async Task Server_zero_is_refused()
    {
        // Raw mode runs handlers too (decided 2026-12-05); see RuntimeCommandLoadingTests.Handlers_can_be_mapped_in_raw_mode
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();

        Assert.Throws<ArgumentOutOfRangeException>(() => bot.MapGuildCommand(0, "ping", (_, _) => ValueTask.CompletedTask));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => bot.ClearGuildCommandsAsync(0));
    }
}

public class CommandBuilderTests
{
    [Fact]
    public void A_slash_command_with_options_and_subcommands_builds_Discords_shape()
    {
        ApplicationCommandDefinition command = CommandBuilder.Slash("mod", "Moderation")
            .WithDefaultPermissions(0)
            .AddSubcommand("ban", "Bans a user", s => s.AddUser("user", "Who", required: true).AddString("reason", "Why", autocomplete: true))
            .AddGroup("role", "Roles", g => g.AddSubcommand("give", "Gives a role", s => s.AddRole("role", "Which", required: true)))
            .Build();

        JsonElement json = JsonSerializer.SerializeToElement(command, Json.Options);

        Assert.Equal(1, json.GetProperty("type").GetInt32());
        Assert.Equal("0", json.GetProperty("default_member_permissions").GetString());
        JsonElement ban = json.GetProperty("options")[0];
        Assert.Equal(1, ban.GetProperty("type").GetInt32());
        Assert.Equal(6, ban.GetProperty("options")[0].GetProperty("type").GetInt32());
        Assert.True(ban.GetProperty("options")[0].GetProperty("required").GetBoolean());
        Assert.True(ban.GetProperty("options")[1].GetProperty("autocomplete").GetBoolean());
        JsonElement role = json.GetProperty("options")[1];
        Assert.Equal(2, role.GetProperty("type").GetInt32());
        Assert.Equal(8, role.GetProperty("options")[0].GetProperty("options")[0].GetProperty("type").GetInt32());
    }

    [Fact]
    public void Choices_and_limits_are_written()
    {
        ApplicationCommandDefinition command = CommandBuilder.Slash("pick", "Pick one")
            .AddString("color", "A color", choices: [("Red", "red"), ("Blue", "blue")])
            .AddInteger("count", "How many", min: 1, max: 10)
            .Build();

        JsonElement json = JsonSerializer.SerializeToElement(command, Json.Options);

        JsonElement color = json.GetProperty("options")[0];
        Assert.Equal("red", color.GetProperty("choices")[0].GetProperty("value").GetString());
        JsonElement count = json.GetProperty("options")[1];
        Assert.Equal(1, count.GetProperty("min_value").GetDouble());
        Assert.Equal(10, count.GetProperty("max_value").GetDouble());
    }

    [Fact]
    public void Menu_commands_have_no_options_and_use_types_2_and_3()
    {
        Assert.Equal(2, CommandBuilder.UserMenu("Profile").Build().type);
        Assert.Equal(3, CommandBuilder.MessageMenu("Report message").Build().type);
        Assert.Throws<InvalidOperationException>(() => CommandBuilder.UserMenu("Profile").AddString("x", "y"));
    }
}
