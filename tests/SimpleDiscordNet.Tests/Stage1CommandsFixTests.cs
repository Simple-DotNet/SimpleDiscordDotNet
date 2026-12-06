using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Primitives;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A command only the owner may use, with suggestions for its option.</summary>
public static class Stage1AutocompleteCommands
{
    [RequireOwner]
    [Cooldown(30)]
    [SlashCommand("stage1-secret", "Owner only, with suggestions")]
    public static void Secret([CommandOption("query", "Search", Autocomplete = true)] string query) { }

    [Autocomplete("stage1-secret", "query")]
    public static IEnumerable<CommandChoice> SecretSuggestions() => [CommandChoice.Create("Hidden", "hidden")];
}

/// <summary>Suggestions for a subcommand, given in its group class with the names as written in the code.</summary>
[SlashCommandGroup("stage1grp", "Group")]
public static class Stage1GroupAutocomplete
{
    [SlashCommand("Pick", "Pick one")]
    public static void Pick([CommandOption("Item", "Item", Autocomplete = true)] string item) { }

    [Autocomplete("Pick", "Item")]
    public static IEnumerable<CommandChoice> Items() => [CommandChoice.Create("A", "a")];
}

/// <summary>Text the generator must write into code as it is: a backslash at the end, quotes and a line separator.</summary>
public static class Stage1EscapedText
{
    public const string Description = "Ends in \"quotes\" and a backslash \\";
    public const string OptionDescription = "Line\u2028separator";

    [SlashCommand("stage1-escape", Description)]
    public static void Escape([CommandOption("text", OptionDescription)] string text) { }
}

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage1CommandsFixTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Put = "PUT /applications/900/guilds/10/commands";
    private readonly ManualClock _time = new();

    private static IGeneratedManifest Manifest => GeneratedRegistry.Providers
        .Where(p => p.GetType().Assembly == typeof(Stage1CommandsFixTests).Assembly)
        .Select(p => p.CreateManifest())
        .Single();

    public Stage1CommandsFixTests()
    {
        CommandChecks.ResetForTests();
        CommandChecks.Time = _time;
    }

    public void Dispose()
    {
        CommandChecks.Time = TimeProvider.System;
        CommandChecks.ResetForTests();
    }

    private static InteractionCreateEvent Event(string name, ulong user = 55, string application = "2", params InteractionOption[] options) => new()
    {
        Id = "1",
        Token = "t",
        ApplicationId = application,
        GuildId = "3",
        ChannelId = "4",
        Type = InteractionType.ApplicationCommand,
        Author = new Author { Id = user, Username = "sam" },
        Data = new ApplicationCommandData { Name = name, Options = options }
    };

    private static InteractionCreateEvent Typing(string name, string option, ulong user) => Event(name, user, "2",
        new InteractionOption { Name = option, String = "h", Focused = true }) with { Type = InteractionType.ApplicationCommandAutocomplete };

    private static InteractionCreateEvent Click(string customId) => new()
    {
        Id = "9",
        Token = "click",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = InteractionType.MessageComponent,
        Author = new Author { Id = 55, Username = "sam" },
        Component = new MessageComponentData { CustomId = customId, ComponentType = 2 }
    };

    private static RestFixture Owner(ulong owner)
    {
        RestFixture rest = new();
        rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"2\",\"owner\":{\"id\":\"" + owner.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"}}") };
        return rest;
    }

    private static string[] Choices(RestFixture rest)
        => [.. Json.Parse(rest.Handler.LastBody!).GetProperty("data").GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("name").GetString()!)];

    private static ApplicationCommandDefinition Command(string name) => new() { name = name, type = 1, description = "d" };

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static string ClientList(int count)
        => "[" + string.Join(",", Enumerable.Range(0, count).Select(i => $"{{\"name\":\"c{i}\",\"type\":1,\"description\":\"d\"}}")) + "]";

    private static JsonElement LastPut(FakeHostBackend backend)
        => Json.Parse(Encoding.UTF8.GetString(backend.Bodies.Last(b => b.Route.EndsWith("/commands", StringComparison.Ordinal)).Body));

    private static string[] Names(JsonElement list) => [.. list.EnumerateArray().Select(c => c.GetProperty("name").GetString()!)];

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>The generated [On...] handlers subscribed to one of DiscordEvents' events.</summary>
    private static int GeneratedHandlers(string eventName)
    {
        Delegate? subscribed = (Delegate?)typeof(DiscordEvents).GetField(eventName, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
        return subscribed?.GetInvocationList().Count(d => d.Method.DeclaringType?.FullName?.StartsWith("SimpleDiscordNet.Generated.", StringComparison.Ordinal) == true
            && d.Method.DeclaringType.Assembly == typeof(Stage1CommandsFixTests).Assembly) ?? 0;
    }

    /// <summary>The registered [OnCommandError] handlers (one per assembly now), or null when there are none.</summary>
    private static object? ErrorHandler()
        => typeof(CommandErrorHandlers).GetField("s_registrations", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null) is Array { Length: > 0 } registrations
            ? registrations
            : null;

    // ----- E-1 -----

    [Fact]
    public void RemoveCommands_takes_off_the_assemblys_event_handlers_modal_forms_and_error_handler()
    {
        Assembly tests = typeof(Stage1CommandsFixTests).Assembly;
        int removedHandlers = GeneratedHandlers(nameof(DiscordEvents.GuildRemoved));
        int joinedHandlers = GeneratedHandlers(nameof(DiscordEvents.MemberJoined));
        Assert.True(removedHandlers > 0);
        Assert.True(joinedHandlers > 0);
        Assert.NotNull(ModalFormRegistry.Get(typeof(FeedbackForm)));
        Assert.NotNull(ErrorHandler());
        // The registries other tests read: this assembly's command provider and its owner-only handlers
        int Providers() => GeneratedRegistry.Providers.Count(p => p.GetType().Assembly == tests);
        int OwnerHandlers() => OwnerEventRegistry.Handlers.Count(h => h.Assembly == tests);
        int providers = Providers();
        int ownerHandlers = OwnerHandlers();
        Assert.Equal(1, providers);
        Assert.True(ownerHandlers > 0);
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();

        // This class is in the StaticEventsCollection, which xunit runs alone (DisableParallelization), so no other test
        // class can see the registries while they are empty here
        Exception? restoreFailure = null;
        try
        {
            bot.RemoveCommands(tests);

            Assert.Equal(0, GeneratedHandlers(nameof(DiscordEvents.GuildRemoved)));
            Assert.Equal(0, GeneratedHandlers(nameof(DiscordEvents.MemberJoined)));
            Assert.Throws<InvalidOperationException>(() => ModalFormRegistry.Get(typeof(FeedbackForm)));
            Assert.Null(ErrorHandler());
            Assert.Equal(0, Providers());
            Assert.Equal(0, OwnerHandlers());
        }
        finally
        {
            // What a new load of the assembly does. A failure here is kept and asserted below, so it can't replace the
            // failure of the checks above
            try
            {
                SimpleDiscordNet.Generated.__GeneratedModuleInitializer.Init();
            }
            catch (Exception ex)
            {
                restoreFailure = ex;
            }
        }

        Assert.Null(restoreFailure);
        // Back once each, not twice, so the tests after this one see the assembly as it was
        Assert.Equal(removedHandlers, GeneratedHandlers(nameof(DiscordEvents.GuildRemoved)));
        Assert.Equal(joinedHandlers, GeneratedHandlers(nameof(DiscordEvents.MemberJoined)));
        Assert.NotNull(ModalFormRegistry.Get(typeof(FeedbackForm)));
        Assert.NotNull(ErrorHandler());
        Assert.Equal(providers, Providers());
        Assert.Equal(ownerHandlers, OwnerHandlers());
    }

    // ----- E-2 -----

    [Fact]
    public async Task A_client_command_Discord_refuses_is_not_sent_again_with_later_lists()
    {
        FakeHostBackend backend = new() { Owner = [Command("own")] };
        backend.Replies[Put] = (400, "{\"message\":\"Invalid Form Body\",\"code\":50035}");

        RawRestResponse refused = await backend.Commands.ClientCallAsync(10, "POST", "", Utf8("{\"name\":\"BAD NAME\",\"type\":1,\"description\":\"d\"}"), Ct);
        Assert.Equal(400, refused.StatusCode);

        backend.Replies.Remove(Put);
        await backend.Commands.SyncAsync(10, force: true, Ct);

        string[] sent = Names(LastPut(backend));
        Assert.Contains("own", sent);
        Assert.DoesNotContain("BAD NAME", sent);
    }

    [Fact]
    public async Task A_refused_SetGuildCommands_list_is_not_kept()
    {
        FakeHostBackend backend = new() { Owner = [Command("own")], Hosted = false };
        backend.Replies[Put] = (400, "{\"message\":\"Invalid Form Body\",\"code\":50035}");

        await Assert.ThrowsAsync<HttpRequestException>(() => backend.Commands.SetCustomAsync(10, [Command("bad")], includeGenerated: true, Ct));

        backend.Replies.Remove(Put);
        await backend.Commands.SyncAsync(10, force: true, Ct);
        Assert.Equal(["own"], Names(LastPut(backend)));
    }

    // ----- S4-F7 -----

    [Fact]
    public async Task A_client_list_past_Discords_limit_with_the_bots_is_refused_before_sending()
    {
        FakeHostBackend backend = new() { Owner = [Command("own")] };

        RawRestResponse refused = await backend.Commands.ClientCallAsync(10, "PUT", "", Utf8(ClientList(100)), Ct);

        Assert.Equal(400, refused.StatusCode);
        Assert.Contains("30032", Encoding.UTF8.GetString(refused.Body));
        Assert.DoesNotContain(backend.Calls, c => c.Method == "PUT");

        // One fewer fits with the bot's own
        RawRestResponse accepted = await backend.Commands.ClientCallAsync(10, "PUT", "", Utf8(ClientList(99)), Ct);
        Assert.Equal(200, accepted.StatusCode);
        string[] sent = Names(LastPut(backend));
        Assert.Equal(100, sent.Length);
        Assert.Equal("own", sent[0]);
    }

    [Fact]
    public async Task When_the_bots_own_list_grows_past_the_limit_the_clients_extra_commands_are_left_out()
    {
        FakeHostBackend backend = new() { Owner = [Command("own")] };
        Assert.Equal(200, (await backend.Commands.ClientCallAsync(10, "PUT", "", Utf8(ClientList(99)), Ct)).StatusCode);

        backend.Owner = [Command("own"), Command("own2")];
        RawRestResponse reply = await backend.Commands.SyncAsync(10, force: true, Ct);

        Assert.Equal(200, reply.StatusCode);
        string[] sent = Names(LastPut(backend));
        Assert.Equal(100, sent.Length);
        Assert.Contains("own", sent);
        Assert.Contains("own2", sent);
    }

    // ----- E-5 -----

    [Fact]
    public async Task A_server_forgotten_while_queued_is_skipped()
    {
        FakeHostBackend backend = new() { Owner = [Command("own")], Hosted = false };
        backend.Commands.Enqueue(11);
        backend.Commands.Forget(11);
        backend.Commands.Enqueue(12);

        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(30));
        Task run = backend.Commands.RunAsync(stop.Token);
        await WaitForAsync(() => backend.Calls.Any(c => c.Guild == 12));
        await stop.CancelAsync();
        await run;

        Assert.DoesNotContain(backend.Calls, c => c.Guild == 11);
    }

    // ----- S4-F1 -----

    [Fact]
    public async Task Generated_suggestions_go_only_to_users_who_pass_the_commands_checks()
    {
        AutocompleteService service = new(new SimpleDiscordNet.Logging.NativeLogger());
        service.RegisterGenerated(Manifest);

        using (RestFixture other = Owner(1))
        {
            await service.HandleAsync(Typing("stage1-secret", "query", user: 55), other.Rest, Ct);
            Assert.Empty(Choices(other));
            Assert.Equal(8, Json.Parse(other.Handler.LastBody!).GetProperty("type").GetInt32()); // quietly: no message
        }

        using RestFixture owner = Owner(55);
        await service.HandleAsync(Typing("stage1-secret", "query", user: 55), owner.Rest, Ct);
        Assert.Equal(["Hidden"], Choices(owner));
        await service.HandleAsync(Typing("stage1-secret", "query", user: 55), owner.Rest, Ct);
        Assert.Equal(["Hidden"], Choices(owner)); // typing again isn't held back by the command's cooldown

        // The command's cooldown is left out, so typing doesn't use it up
        AutocompleteHandler handler = Manifest.AutocompleteHandlers["stage1-secret:query"];
        Assert.NotNull(handler.Checks);
        Assert.Single(handler.Checks!);
        Assert.DoesNotContain(handler.Checks!, CommandChecks.IsCooldown);
    }

    [Fact]
    public async Task Suggestions_mapped_while_running_check_their_mapped_command_except_its_cooldown()
    {
        RuntimeCommands runtime = new();
        CommandCheck cooldown = CommandChecks.Cooldown("stage1-rt", 30, CooldownScope.User);
        using IDisposable command = runtime.MapCommand(0, "stage1-rt", new CommandHandler(true, false, false, (_, _) => ValueTask.CompletedTask, [CommandChecks.RequireOwner(), cooldown]));
        using IDisposable suggestions = runtime.MapAutocomplete(0, "stage1-rt", "q",
            new AutocompleteHandler((_, _) => ValueTask.FromResult<IEnumerable<CommandChoice>>([CommandChoice.Create("A", "a")])));
        AutocompleteService service = new(new SimpleDiscordNet.Logging.NativeLogger(), runtime);

        using (RestFixture other = Owner(1))
        {
            await service.HandleAsync(Typing("stage1-rt", "q", user: 55), other.Rest, Ct);
            Assert.Empty(Choices(other));
        }

        using RestFixture owner = Owner(55);
        await service.HandleAsync(Typing("stage1-rt", "q", user: 55), owner.Rest, Ct);
        await service.HandleAsync(Typing("stage1-rt", "q", user: 55), owner.Rest, Ct);
        Assert.Equal(["A"], Choices(owner));
        Assert.Null(await cooldown(new InteractionContext(owner.Rest, Event("stage1-rt")), Ct)); // not used up by typing
    }

    // ----- E-8 -----

    [Fact]
    public void Suggestions_in_a_group_class_use_the_key_of_the_registered_subcommand()
    {
        ApplicationCommandDefinition group = Manifest.Definitions.Single(d => d.name == "stage1grp");
        ApplicationCommandDefinition pick = Assert.Single(group.options!);
        Assert.Equal("pick", pick.name);
        Assert.Equal("item", Assert.Single(pick.options!).name);

        Assert.True(Manifest.AutocompleteHandlers.ContainsKey("stage1grp:pick:item"));
    }

    // ----- S4-F4 -----

    [Fact]
    public async Task Two_bots_with_the_same_application_ID_each_read_their_own_owners()
    {
        using RestFixture first = Owner(55);
        using RestFixture second = Owner(1);
        CommandCheck owner = CommandChecks.RequireOwner();

        Assert.Null(await owner(new InteractionContext(first.Rest, Event("x")), Ct));
        Assert.NotNull(await owner(new InteractionContext(second.Rest, Event("x")), Ct));
    }

    // ----- S4-F5 -----

    [Fact]
    public async Task A_bot_only_answers_buttons_of_sessions_it_opened()
    {
        using RestFixture opener = new();
        using RestFixture other = new();
        opener.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json.Message) };
        other.Handler.Respond = opener.Handler.Respond;

        // Cancelled in the finally, so a failed assert doesn't leave the question waiting for its 20 seconds
        using CancellationTokenSource session = new();
        Task<bool> answer = new InteractionContext(opener.Rest, Event("x")).ConfirmAsync("Sure?", TimeSpan.FromSeconds(20), ct: session.Token);
        try
        {
            await WaitForAsync(() => opener.Handler.Requests.Count >= 1);
            string yes = Json.Parse(opener.Handler.LastBody!).GetProperty("data").GetProperty("components")[0].GetProperty("components")[0].GetProperty("custom_id").GetString()!;

            ComponentService otherComponents = new(other.Logger);
            Assert.False(otherComponents.Handles("3", yes, other.Rest));
            await otherComponents.HandleAsync(Click(yes), other.Rest, Ct);
            Assert.Contains("expired", Json.Parse(other.Handler.LastBody!).GetProperty("data").GetProperty("content").GetString());
            Assert.False(answer.IsCompleted);

            ComponentService openerComponents = new(opener.Logger);
            Assert.True(openerComponents.Handles("3", yes, opener.Rest));
            await openerComponents.HandleAsync(Click(yes), opener.Rest, Ct);
            Assert.True(await answer.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await session.CancelAsync();
            try { await answer.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception) { /* cleanup only: a failure here must not hide the test's own */ }
        }
    }

    // ----- S4-F6 -----

    [Fact]
    public async Task Cooldowns_are_kept_per_application()
    {
        using RestFixture rest = new();
        CommandCheck cooldown = CommandChecks.Cooldown("stage1-shared", 30, CooldownScope.User);

        Assert.Null(await cooldown(new InteractionContext(rest.Rest, Event("x", application: "2")), Ct));
        Assert.Null(await cooldown(new InteractionContext(rest.Rest, Event("x", application: "7")), Ct)); // another bot, same user
        Assert.NotNull(await cooldown(new InteractionContext(rest.Rest, Event("x", application: "2")), Ct));
    }

    [Fact]
    public async Task Expired_cooldowns_are_removed_once_the_store_has_doubled_from_what_was_left()
    {
        using RestFixture rest = new();
        CommandCheck cooldown = CommandChecks.Cooldown("stage1-many", 30, CooldownScope.User);
        for (ulong user = 1; user <= 10_000; user++)
            Assert.Null(await cooldown(new InteractionContext(rest.Rest, Event("x", user)), Ct));

        // A full store of running cooldowns: nothing to remove, so the next removal waits until 20 000
        Assert.Null(await cooldown(new InteractionContext(rest.Rest, Event("x", 10_001)), Ct));
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(await cooldown(new InteractionContext(rest.Rest, Event("x", 10_002)), Ct));
        Assert.Equal(10_002, CommandChecks.CooldownCount);

        for (ulong user = 10_003; user <= 20_000; user++)
            Assert.Null(await cooldown(new InteractionContext(rest.Rest, Event("x", user)), Ct));
        Assert.Equal(20_000, CommandChecks.CooldownCount);

        // The next use finds 20 000: the 10 001 expired ones go, the 9 999 made after they expired stay, and this use adds one more
        Assert.Null(await cooldown(new InteractionContext(rest.Rest, Event("x", 20_001)), Ct));
        Assert.Equal(10_000, CommandChecks.CooldownCount);
    }

    // ----- S4-F8 -----

    [Fact]
    public void Generated_text_keeps_quotes_backslashes_and_line_separators()
    {
        ApplicationCommandDefinition command = Manifest.Definitions.Single(d => d.name == "stage1-escape");

        Assert.Equal(Stage1EscapedText.Description, command.description);
        Assert.Equal(Stage1EscapedText.OptionDescription, Assert.Single(command.options!).description);
        Assert.Equal(Stage1EscapedText.Description, Manifest.HelpIndex["/stage1-escape"]);
    }

    // ----- S5-N2 -----

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void A_choice_number_JSON_cant_hold_is_refused(double value)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => CommandChoice.Create("x", value));
        Assert.Equal("value", error.ParamName);
    }
}
