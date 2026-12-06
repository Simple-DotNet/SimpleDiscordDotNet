using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Rest;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A check attribute on a base class, for the commands of the classes below.</summary>
[RequireUserId(7)]
public abstract class Stage6Base;

/// <summary>A class between the base class and its commands: its own check is the nearest one.</summary>
[RequireUserId(9)]
public abstract class Stage6Middle : Stage6Base;

/// <summary>Owner-only on a base class.</summary>
[RequireOwner]
public abstract class Stage6OwnerBase;

/// <summary>A server list on a base class.</summary>
[ServerList("stage6-list")]
public abstract class Stage6ListBase;

/// <summary>Commands whose class derives from the classes above, run through the real source generator.</summary>
public sealed class Stage6Derived : Stage6Base
{
    [SlashCommand("stage6-inherits", "Takes the base class's check")]
    public static void Run() { }

    [SlashCommand("stage6-own", "Its own check replaces the base class's")]
    [RequireUserId(8)]
    public static void Own() { }
}

public sealed class Stage6FromMiddle : Stage6Middle
{
    [SlashCommand("stage6-nearest", "The nearest class's check counts")]
    public static void Run() { }
}

public sealed class Stage6OwnerDerived : Stage6OwnerBase
{
    [SlashCommand("stage6-owner-derived", "Owner only through its base class")]
    public static void Run() { }
}

public sealed class Stage6ListDerived : Stage6ListBase
{
    [SlashCommand("stage6-listed", "Limited by its base class's server list")]
    public static void Run() { }
}

/// <summary>A check on a class reaches the commands of the classes nested in it too.</summary>
[RequireUserId(7)]
public static class Stage6Outer
{
    public static class Inner
    {
        [SlashCommand("stage6-nested", "Nested in a class with a check")]
        public static void Run() { }
    }
}

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage6CommandsFixTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static IGeneratedManifest Manifest => GeneratedRegistry.Providers
        .Where(p => p.GetType().Assembly == typeof(Stage6CommandsFixTests).Assembly)
        .Select(p => p.CreateManifest())
        .Single();

    public Stage6CommandsFixTests()
    {
        CommandChecks.ResetForTests();
    }

    public void Dispose()
    {
        CommandChecks.ResetForTests();
        InteractionContext.InteractiveTime = TimeProvider.System;
    }

    private static DiscordMember Member(ulong user, params ulong[] roles) => new()
    {
        User = new DiscordUser { Id = user, Username = "sam" },
        Roles = roles
    };

    private static InteractionCreateEvent Event(DiscordMember? member, DiscordGuild? guild = null, string id = "1", ulong user = 55, ResolvedData? resolved = null, string guildId = "3") => new()
    {
        Id = id,
        Token = "t" + id,
        ApplicationId = "2",
        GuildId = guildId,
        ChannelId = "4",
        Type = InteractionType.ApplicationCommand,
        Author = new Author { Id = user, Username = "sam" },
        Member = member,
        Guild = guild,
        Data = new ApplicationCommandData { Name = "x", Resolved = resolved }
    };

    private static DiscordGuild GuildWith(params DiscordRole[] roles) => new() { Id = 3, Name = "g", Roles = roles };

    // ----- E5-1: a role name that more than one role has -----

    [Fact]
    public async Task A_role_name_that_two_roles_share_matches_nobody_and_is_warned_about_once()
    {
        using RestFixture rest = new();
        List<string> warnings = [];
        NativeLogger logger = new(LogLevel.Warning, m => { lock (warnings) warnings.Add(m.Message); });
        CommandCheck check = CommandChecks.RequireRole(["Admin"]);
        DiscordGuild guild = GuildWith(new DiscordRole { Id = 10, Name = "Admin" }, new DiscordRole { Id = 20, Name = "admin" });

        // The member holds only the second role of that name, the one a member who can create roles could have made
        InteractionContext ctx = new(rest.Rest, Event(Member(55, 20), guild)) { Logger = logger };
        Assert.NotNull(await check(ctx, Ct));
        Assert.NotNull(await check(ctx, Ct));
        InteractionContext holder = new(rest.Rest, Event(Member(56, 10), guild)) { Logger = logger };
        Assert.NotNull(await check(holder, Ct));

        string warning = Assert.Single(warnings);
        Assert.Contains("Admin", warning, StringComparison.Ordinal);
        Assert.Contains("ID", warning, StringComparison.Ordinal);

        // IDs stay exact, so they pass for the member who holds that very role
        Assert.Null(await CommandChecks.RequireRole(["20"])(ctx, Ct));
        Assert.NotNull(await CommandChecks.RequireRole(["10"])(ctx, Ct));
    }

    [Fact]
    public async Task A_role_name_that_one_role_has_still_matches_by_name()
    {
        using RestFixture rest = new();
        List<string> warnings = [];
        NativeLogger logger = new(LogLevel.Warning, m => { lock (warnings) warnings.Add(m.Message); });
        CommandCheck check = CommandChecks.RequireRole(["Admin"]);
        DiscordGuild guild = GuildWith(new DiscordRole { Id = 10, Name = "Admin" }, new DiscordRole { Id = 20, Name = "Mods" });

        Assert.Null(await check(new InteractionContext(rest.Rest, Event(Member(55, 10), guild)) { Logger = logger }, Ct));
        Assert.NotNull(await check(new InteractionContext(rest.Rest, Event(Member(55, 20), guild)) { Logger = logger }, Ct));

        // A role picked in an option never counts for a name, even with the same ID as a cached role: the interaction
        // carries role 10 as "Helpers", yet only the cached name "Admin" is looked up
        ResolvedData resolved = new() { Roles = new() { ["10"] = new DiscordRole { Id = 10, Name = "Helpers" } } };
        Assert.Null(await check(new InteractionContext(rest.Rest, Event(Member(55, 10), guild, resolved: resolved)) { Logger = logger }, Ct));
        Assert.NotNull(await CommandChecks.RequireRole(["Helpers"])(new InteractionContext(rest.Rest, Event(Member(55, 10), guild, resolved: resolved)) { Logger = logger }, Ct));
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task A_role_the_caller_picks_in_an_option_never_counts_for_a_name()
    {
        using RestFixture rest = new();
        CommandCheck check = CommandChecks.RequireRole(["Admin"]);
        // A lookalike the caller made and picked in a role option, with the real role in the cached server
        ResolvedData resolved = new() { Roles = new() { ["30"] = new DiscordRole { Id = 30, Name = "Admin" } } };
        DiscordGuild guild = GuildWith(new DiscordRole { Id = 10, Name = "Admin" });

        Assert.NotNull(await check(new InteractionContext(rest.Rest, Event(Member(55, 30), guild, resolved: resolved)), Ct));
        // The pick doesn't make the name ambiguous either: the member of the real role still passes
        Assert.Null(await check(new InteractionContext(rest.Rest, Event(Member(56, 10), guild, resolved: resolved)), Ct));
    }

    // ----- E5-2: a [ServerList] with no usable name is a compile error -----

    [Fact]
    public async Task A_ServerList_with_no_name_that_isnt_blank_is_a_compile_error()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync("""
            using System.Threading.Tasks;
            using SimpleDiscordNet.Commands;
            using SimpleDiscordNet.Models;
            namespace Probe;

            public static class Lists
            {
                [SlashCommand("blank", "x")] [ServerList("")] public static void Blank() { }
                [SlashCommand("empty", "x")] [ServerList] public static void Empty() { }
                [ButtonHandler("blank-button")] [ServerList("  ")] public static void Button() { }
                [SlashCommand("named", "x")] [ServerList("premium")] public static void Named() { }
                [SlashCommand("mixed", "x")] [ServerList("", "premium")] public static void Mixed() { }
            }

            [ServerList("")]
            public static class OnClass
            {
                [SlashCommand("onclass", "x")] public static void Run() { }
            }

            [ServerList(" ")]
            public abstract class BlankBase;

            public sealed class FromBlankBase : BlankBase
            {
                [SlashCommand("frombase", "x")] public static void Run() { }
            }
            """);

        foreach (string shown in new[] { "Lists.Blank", "Lists.Empty", "Lists.Button", "OnClass.Run", "FromBlankBase.Run" })
            Assert.True(output.Any(l => l.Contains("error SDN033", StringComparison.Ordinal) && l.Contains($"'{shown}'", StringComparison.Ordinal)), shown + "\n" + string.Join("\n", output));
        Assert.DoesNotContain(output, static l => l.Contains("SDN033", StringComparison.Ordinal) && (l.Contains("'Lists.Named'", StringComparison.Ordinal) || l.Contains("'Lists.Mixed'", StringComparison.Ordinal)));
    }

    // ----- E5-3: check attributes on a base class -----

    private static async Task<string?> RunCheckAsync(string command, ulong user)
    {
        using RestFixture rest = new();
        IReadOnlyList<CommandCheck> checks = Manifest.Ungrouped[command].Checks!;
        CommandCheck check = Assert.Single(checks);
        return await check(new InteractionContext(rest.Rest, Event(null, id: "1", user: user)), Ct);
    }

    [Fact]
    public async Task A_check_on_a_base_class_applies_to_the_commands_of_a_derived_class()
    {
        Assert.NotNull(await RunCheckAsync("stage6-inherits", 55));
        Assert.Null(await RunCheckAsync("stage6-inherits", 7));
    }

    [Fact]
    public async Task A_methods_own_check_replaces_the_base_classs_and_the_nearest_class_wins()
    {
        Assert.Null(await RunCheckAsync("stage6-own", 8));
        Assert.NotNull(await RunCheckAsync("stage6-own", 7));

        Assert.Null(await RunCheckAsync("stage6-nearest", 9));
        Assert.NotNull(await RunCheckAsync("stage6-nearest", 7));
    }

    [Fact]
    public async Task A_class_nested_in_a_class_with_a_check_gets_it()
    {
        Assert.NotNull(await RunCheckAsync("stage6-nested", 55));
        Assert.Null(await RunCheckAsync("stage6-nested", 7));
    }

    [Fact]
    public void A_server_list_on_a_base_class_limits_the_derived_commands_too()
    {
        ApplicationCommandDefinition definition = Manifest.Definitions.Single(d => d.name == "stage6-listed");

        Assert.Equal(["stage6-list"], definition.ServerLists!);
        Assert.NotNull(Manifest.Ungrouped["stage6-listed"].Checks);
    }

    [Fact]
    public async Task A_command_owner_only_through_its_base_class_is_left_out_of_the_help_list()
    {
        using RestFixture rest = new();
        SlashCommandService service = new(rest.Logger);
        service.RegisterGeneratedManifest(Manifest);

        await service.HandleAsync(Event(null) with { Data = new ApplicationCommandData { Name = "commands" } }, rest.Rest, Ct);

        string text = Json.Parse(rest.Handler.LastBody!).GetProperty("embeds")[0].GetProperty("description").GetString()!;
        Assert.Contains("/stage6-inherits", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/stage6-owner-derived", text, StringComparison.Ordinal);
        Assert.Single(Manifest.Ungrouped["stage6-owner-derived"].Checks!);
    }

    // ----- E5-4 and E5-5: the waits of PaginateAsync and ChooseAsync -----

    private static async Task WaitForAsync(Func<bool> condition)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < Bound) await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>
    /// Waits for the wait's own timer on the fake clock: it is created once the question is sent, so moving the clock
    /// earlier would start it after the jump and it would never fire.
    /// </summary>
    private static async Task WaitForTimerAsync(CommandsTestClock clock)
    {
        await WaitForAsync(() => clock.ActiveTimers >= 1);
    }

    private static bool Reached(RestFixture rest, string interaction)
        => rest.Handler.Requests.Any(r => r.RequestUri!.AbsolutePath.Contains($"/interactions/{interaction}/", StringComparison.Ordinal));

    private static InteractionCreateEvent ClickOf(string customId, string id, ulong user) => Event(null, id: id, user: user)
        with { Type = InteractionType.MessageComponent, Data = null, Component = new MessageComponentData { CustomId = customId, ComponentType = 2 } };

    private static string ButtonId(RestFixture rest, int index)
        => Json.Parse(rest.Handler.LastBody!).GetProperty("data").GetProperty("components")[0].GetProperty("components")[index].GetProperty("custom_id").GetString()!;

    [Fact]
    public async Task A_strangers_refused_clicks_do_not_restart_the_pages_timeout()
    {
        using RestFixture rest = new();
        CommandsTestClock clock = new();
        InteractionContext.InteractiveTime = clock;
        InteractionContext ctx = new(rest.Rest, Event(null, id: "1"));
        using CancellationTokenSource session = new();

        // A failed wait must not leave the paging task suspended on the fake clock
        try
        {
            Task paging = ctx.PaginateAsync(["One", "Two"], TimeSpan.FromMinutes(1), session.Token);
            await WaitForTimerAsync(clock);
            string next = ButtonId(rest, 2);

            // Forty seconds in, two strangers click. A click is refused by the paging loop itself, one after the other, so
            // once the second refusal is on its way the first was fully handled, including what the loop does next
            clock.Advance(TimeSpan.FromSeconds(40));
            ComponentService service = new(new NativeLogger(LogLevel.Critical));
            await service.HandleAsync(ClickOf(next, "77", 99), rest.Rest, Ct);
            await service.HandleAsync(ClickOf(next, "78", 98), rest.Rest, Ct);
            await WaitForAsync(() => Reached(rest, "77") && Reached(rest, "78"));
            Assert.False(paging.IsCompleted);

            // The minute counted from the start runs out thirty seconds later, though strangers clicked in between
            clock.Advance(TimeSpan.FromSeconds(30));
            await paging.WaitAsync(Bound);
        }
        finally
        {
            await session.CancelAsync();
        }
    }

    [Fact]
    public async Task An_answer_to_the_askers_click_that_fails_with_a_cancel_is_not_a_timeout()
    {
        using RestFixture rest = new();
        rest.Handler.Respond = static request => request.RequestUri!.AbsolutePath.Contains("/interactions/88/", StringComparison.Ordinal)
            ? throw new TaskCanceledException("The HTTP client gave up on the call.")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json.Message) };
        InteractionContext.InteractiveTime = new CommandsTestClock();
        InteractionContext ctx = new(rest.Rest, Event(null, id: "1"));
        using CancellationTokenSource session = new();

        try
        {
            Task<string?> answer = ctx.ChooseAsync("Pick", ["A", "B"], TimeSpan.FromMinutes(1), session.Token);
            await WaitForAsync(() => rest.Handler.Requests.Count >= 1);
            string first = ButtonId(rest, 0);

            ComponentService service = new(new NativeLogger(LogLevel.Critical));
            await service.HandleAsync(ClickOf(first, "88", 55), rest.Rest, Ct);

            // The asker did answer: the failure belongs to the caller, who is not told "nobody answered"
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer.WaitAsync(Bound));
        }
        finally
        {
            await session.CancelAsync();
        }
    }

    [Fact]
    public async Task A_failed_answer_to_the_askers_click_on_the_pages_reaches_the_caller()
    {
        using RestFixture rest = new();
        rest.Handler.Respond = static request => request.RequestUri!.AbsolutePath.Contains("/interactions/88/", StringComparison.Ordinal)
            ? throw new TaskCanceledException("The HTTP client gave up on the call.")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json.Message) };
        InteractionContext.InteractiveTime = new CommandsTestClock();
        InteractionContext ctx = new(rest.Rest, Event(null, id: "1"));
        using CancellationTokenSource session = new();

        try
        {
            Task paging = ctx.PaginateAsync(["One", "Two"], TimeSpan.FromMinutes(1), session.Token);
            await WaitForAsync(() => rest.Handler.Requests.Count >= 1);
            string next = ButtonId(rest, 2);

            ComponentService service = new(new NativeLogger(LogLevel.Critical));
            await service.HandleAsync(ClickOf(next, "88", 55), rest.Rest, Ct);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => paging.WaitAsync(Bound));
        }
        finally
        {
            await session.CancelAsync();
        }
    }

    [Fact]
    public async Task The_wait_running_out_still_ends_the_question_with_no_answer()
    {
        using RestFixture rest = new();
        CommandsTestClock clock = new();
        InteractionContext.InteractiveTime = clock;
        InteractionContext ctx = new(rest.Rest, Event(null, id: "1"));
        using CancellationTokenSource session = new();

        try
        {
            Task<string?> answer = ctx.ChooseAsync("Pick", ["A", "B"], TimeSpan.FromMinutes(1), session.Token);
            await WaitForTimerAsync(clock);

            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Null(await answer.WaitAsync(Bound));
        }
        finally
        {
            await session.CancelAsync();
        }
    }
}
