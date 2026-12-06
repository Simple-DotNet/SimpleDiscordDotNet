using System.Diagnostics;
using System.Net;
using System.Reflection;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>[Global] with DMs, on a base class.</summary>
[Global(AllowDMs = true)]
public abstract class Stage7GlobalBase;

/// <summary>[UserInstallable] on a class between the base class and its commands: the two attributes both reach the commands.</summary>
[UserInstallable]
public abstract class Stage7InstallMiddle : Stage7GlobalBase;

public sealed class Stage7GlobalDerived : Stage7GlobalBase
{
    [SlashCommand("stage7-global-derived", "Global through its base class")]
    public static void Run() { }
}

public sealed class Stage7InstallDerived : Stage7InstallMiddle
{
    [SlashCommand("stage7-install-derived", "Both attributes, from two base classes")]
    public static void Run() { }
}

/// <summary>Its own [Global] replaces the base class's, so no DMs.</summary>
[Global]
public sealed class Stage7GlobalOwn : Stage7GlobalBase
{
    [SlashCommand("stage7-global-own", "Its own [Global]")]
    public static void Run() { }
}

/// <summary>Checks on the classes a command is nested in: the nearest of a kind counts, the others of other kinds add.</summary>
[RequireUserId(7)]
[Cooldown(30)]
public static class Stage7Outer
{
    [RequireUserId(9)]
    public static class Middle
    {
        public static class Inner
        {
            [SlashCommand("stage7-deep", "Nested two classes deep")]
            public static void Run() { }
        }
    }
}

[RequireOwner]
public static class Stage7OwnerOuter
{
    public static class Inner
    {
        [SlashCommand("stage7-owner-nested", "Owner only through the class it is nested in")]
        public static void Run() { }
    }
}

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage7CommandsFixTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private const string ProbeUsings = """
        using System;
        using System.Threading.Tasks;
        using SimpleDiscordNet;
        using SimpleDiscordNet.Commands;
        using SimpleDiscordNet.Models;
        using SimpleDiscordNet.Sharding;
        namespace Probe;

        """;

    private static IGeneratedManifest Manifest => GeneratedRegistry.Providers
        .Where(p => p.GetType().Assembly == typeof(Stage7CommandsFixTests).Assembly)
        .Select(p => p.CreateManifest())
        .Single();

    public Stage7CommandsFixTests()
    {
        CommandChecks.ResetForTests();
    }

    public void Dispose()
    {
        CommandChecks.ResetForTests();
    }

    private static InteractionCreateEvent Event(DiscordMember? member = null, DiscordGuild? guild = null, ulong user = 55, string guildId = "3") => new()
    {
        Id = "1",
        Token = "t",
        ApplicationId = "2",
        GuildId = guildId,
        ChannelId = "4",
        Type = InteractionType.ApplicationCommand,
        Author = new Author { Id = user, Username = "sam" },
        Member = member,
        Guild = guild,
        Data = new ApplicationCommandData { Name = "x", Type = 1 }
    };

    private static DiscordMember Member(ulong user, params ulong[] roles) => new()
    {
        User = new DiscordUser { Id = user, Username = "sam" },
        Roles = roles
    };

    private static string Route((HttpMethod Method, string Path, string? Body) request) => $"{request.Method} {request.Path}";

    // ----- E-1: only the library defines checks -----

    [Fact]
    public void CheckAttribute_can_only_be_derived_from_inside_the_library()
    {
        ConstructorInfo[] constructors = typeof(CheckAttribute).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        Assert.NotEmpty(constructors);
        Assert.All(constructors, static c => Assert.True(c.IsFamilyAndAssembly, "A constructor of CheckAttribute that another assembly could call: " + c));
    }

    [Fact]
    public async Task A_check_attribute_of_your_own_is_a_compile_error()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            public sealed class RequireStaffAttribute : CheckAttribute { }

            public static class Custom
            {
                [SlashCommand("probe-staff", "x")] [RequireStaff] public static void Staff() { }
            }
            """);

        Assert.True(output.Any(static l => l.Contains("error CS0122", StringComparison.Ordinal) && l.Contains("CheckAttribute", StringComparison.Ordinal)), string.Join("\n", output));
    }

    // ----- E-2: a role name is looked up in the cached server only -----

    [Fact]
    public async Task A_role_name_with_no_cached_server_is_refused_and_warned_about_once_per_server_and_name()
    {
        using RestFixture rest = new();
        List<string> warnings = [];
        NativeLogger logger = new(LogLevel.Warning, m => { lock (warnings) warnings.Add(m.Message); });
        CommandCheck byName = CommandChecks.RequireRole(["Moderator"]);
        ResolvedData resolved = new() { Roles = new() { ["77"] = new DiscordRole { Id = 77, Name = "Moderator" } } };

        InteractionCreateEvent e = Event(Member(55, 77)) with { Data = new ApplicationCommandData { Name = "x", Resolved = resolved } };
        InteractionContext ctx = new(rest.Rest, e) { Logger = logger };
        Assert.NotNull(await byName(ctx, Ct));
        Assert.NotNull(await byName(ctx, Ct));

        string warning = Assert.Single(warnings);
        Assert.Contains("Moderator", warning, StringComparison.Ordinal);
        Assert.Contains("ID", warning, StringComparison.Ordinal);

        // Another server, and another name, are each warned about once
        Assert.NotNull(await byName(new InteractionContext(rest.Rest, e with { GuildId = "30" }) { Logger = logger }, Ct));
        Assert.NotNull(await CommandChecks.RequireRole(["Admin"])(ctx, Ct));
        Assert.Equal(3, warnings.Count);

        // An ID needs no cache and is not warned about
        Assert.Null(await CommandChecks.RequireRole(["77"])(ctx, Ct));
        Assert.Equal(3, warnings.Count);
    }

    [Fact]
    public async Task A_cached_server_without_the_role_name_just_refuses_with_no_warning()
    {
        using RestFixture rest = new();
        List<string> warnings = [];
        NativeLogger logger = new(LogLevel.Warning, m => { lock (warnings) warnings.Add(m.Message); });
        DiscordGuild guild = new() { Id = 3, Name = "g", Roles = [new DiscordRole { Id = 10, Name = "Mods" }] };

        Assert.NotNull(await CommandChecks.RequireRole(["Admin"])(new InteractionContext(rest.Rest, Event(Member(55, 10), guild)) { Logger = logger }, Ct));
        Assert.Empty(warnings);
    }

    // ----- E-3: [Global] and [UserInstallable] on base classes -----

    [Fact]
    public void Global_and_UserInstallable_on_base_classes_apply_to_the_commands_of_derived_classes()
    {
        ApplicationCommandDefinition global = Manifest.Definitions.Single(d => d.name == "stage7-global-derived");
        Assert.True(global.Global);
        Assert.Equal([0, 1], global.contexts!);

        // [UserInstallable] on the middle class and [Global(AllowDMs)] on the base class both reach the command
        ApplicationCommandDefinition install = Manifest.Definitions.Single(d => d.name == "stage7-install-derived");
        Assert.True(install.Global);
        Assert.Equal([0, 1, 2], install.contexts!);
        Assert.Equal([0, 1], install.integration_types!);

        // The class's own [Global] replaces the base class's, which allowed DMs
        ApplicationCommandDefinition own = Manifest.Definitions.Single(d => d.name == "stage7-global-own");
        Assert.True(own.Global);
        Assert.Equal([0], own.contexts!);
    }

    // ----- E-4: a null array in a check attribute -----

    [Fact]
    public async Task A_null_array_in_a_check_attribute_does_not_stop_the_generator_and_a_null_ServerList_is_SDN033()
    {
        // The call fails if the generator threw (CS8785), which is what a null array did
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            public static class Nulls
            {
                [SlashCommand("probe-list", "x")] [ServerList(null)] public static void List() { }
                [SlashCommand("probe-role", "x")] [RequireRole(null)] public static void Role() { }
                [SlashCommand("probe-users", "x")] [RequireUserList(null)] public static void Users() { }
                [SlashCommand("probe-ids", "x")] [RequireUserId(null)] public static void Ids() { }
                [SlashCommand("probe-fine", "x")] [ServerList("premium")] public static void Fine() { }
            }
            """);

        Assert.True(output.Any(static l => l.Contains("error SDN033", StringComparison.Ordinal) && l.Contains("'Nulls.List'", StringComparison.Ordinal)), string.Join("\n", output));
        Assert.DoesNotContain(output, static l => l.Contains("SDN033", StringComparison.Ordinal) && !l.Contains("'Nulls.List'", StringComparison.Ordinal));
        Assert.DoesNotContain(output, static l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));
    }

    // ----- E-5: a [Cooldown] that can't work -----

    [Fact]
    public async Task A_cooldown_of_infinity_NaN_or_too_many_seconds_is_a_compile_error()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            public static class Cool
            {
                [SlashCommand("probe-inf", "x")] [Cooldown(double.PositiveInfinity)] public static void Infinite() { }
                [SlashCommand("probe-big", "x")] [Cooldown(1e300)] public static void Big() { }
                [SlashCommand("probe-nan", "x")] [Cooldown(double.NaN)] public static void NotANumber() { }
                [SlashCommand("probe-ok", "x")] [Cooldown(30)] public static void Fine() { }
                // The generator's limit is CommandChecks.MaxCooldownSeconds (3153600000): at it is fine, one second over is not
                [SlashCommand("probe-lim", "x")] [Cooldown(3153600000)] public static void AtLimit() { }
                [SlashCommand("probe-over", "x")] [Cooldown(3153600001)] public static void OverLimit() { }
            }

            [Cooldown(double.PositiveInfinity)]
            public static class CoolClass
            {
                [SlashCommand("probe-cls", "x")] public static void Run() { }
            }
            """);

        foreach (string shown in new[] { "Cool.Infinite", "Cool.Big", "Cool.NotANumber", "Cool.OverLimit", "CoolClass.Run" })
            Assert.True(output.Any(l => l.Contains("error SDN034", StringComparison.Ordinal) && l.Contains($"'{shown}'", StringComparison.Ordinal)), shown + "\n" + string.Join("\n", output));
        Assert.DoesNotContain(output, static l => l.Contains("SDN034", StringComparison.Ordinal) && l.Contains("'Cool.Fine'", StringComparison.Ordinal));
        Assert.DoesNotContain(output, static l => l.Contains("SDN034", StringComparison.Ordinal) && l.Contains("'Cool.AtLimit'", StringComparison.Ordinal));
        // The probes above are written with the library's limit, so the generator's own copy of it can't drift
        Assert.Equal(3153600000d, CommandChecks.MaxCooldownSeconds);
        // No broken code in the generated file (Infinity is not a name)
        Assert.DoesNotContain(output, static l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_cooldown_made_in_code_refuses_seconds_the_clock_cant_add()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CommandChecks.Cooldown("stage7-inf", double.PositiveInfinity, CooldownScope.User));
        Assert.Throws<ArgumentOutOfRangeException>(() => CommandChecks.Cooldown("stage7-nan", double.NaN, CooldownScope.User));
        Assert.Throws<ArgumentOutOfRangeException>(() => CommandChecks.Cooldown("stage7-big", 1e300, CooldownScope.User));

        // The longest allowed works
        using RestFixture rest = new();
        CommandCheck longest = CommandChecks.Cooldown("stage7-longest", CommandChecks.MaxCooldownSeconds, CooldownScope.User);
        Assert.Null(await longest(new InteractionContext(rest.Rest, Event()), Ct));
        Assert.NotNull(await longest(new InteractionContext(rest.Rest, Event()), Ct));
    }

    // ----- E-6: a check on a handler nothing checks -----

    [Fact]
    public async Task A_check_attribute_on_an_event_error_or_owner_handler_is_a_compile_error()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            public static class Handlers
            {
                [OnMessageCreated] [RequireOwner] public static void OnMessage(MessageCreateEvent e) { }
                [OnCommandError] [Cooldown(5)] public static Task OnError(InteractionContext ctx, Exception ex) => Task.CompletedTask;
                [OnShardConnected] [ServerList("a")] public static void Connected(DiscordBot bot, ShardConnectionEvent e) { }
                [OnMessageCreated] public static void Plain(MessageCreateEvent e) { }
                [ButtonHandler("probe-ok7")] [RequireOwner] public static Task Fine(InteractionContext ctx) => Task.CompletedTask;
            }

            [RequireOwner]
            public static class OwnerClass
            {
                [OnMessageCreated] public static void OnMessage2(MessageCreateEvent e) { }
                [SlashCommand("probe-cls7", "x")] public static void Run() { }
            }
            """);

        foreach (string shown in new[] { "Handlers.OnMessage", "Handlers.OnError", "Handlers.Connected" })
            Assert.True(output.Any(l => l.Contains("error SDN035", StringComparison.Ordinal) && l.Contains($"'{shown}'", StringComparison.Ordinal)), shown + "\n" + string.Join("\n", output));
        Assert.Equal(3, output.Count(static l => l.Contains("SDN035", StringComparison.Ordinal)));
    }

    // ----- E-8: the checks of the classes a command is nested in -----

    private static async Task<string?> RunCheckAsync(CommandHandler handler, int index, ulong user)
    {
        using RestFixture rest = new();
        return await handler.Checks![index](new InteractionContext(rest.Rest, Event(user: user)), Ct);
    }

    [Fact]
    public async Task A_command_nested_in_classes_with_checks_gets_them_nearest_first_and_other_kinds_add()
    {
        CommandHandler handler = Manifest.Ungrouped["stage7-deep"];

        // The middle class's [RequireUserId(9)] replaces the outer class's [RequireUserId(7)]; the outer [Cooldown] adds, last
        Assert.Equal(2, handler.Checks!.Count);
        Assert.Null(await RunCheckAsync(handler, 0, 9));
        Assert.NotNull(await RunCheckAsync(handler, 0, 7));
        Assert.True(CommandChecks.IsCooldown(handler.Checks[1]));
    }

    [Fact]
    public async Task A_command_nested_in_an_owner_only_class_is_owner_only_and_left_out_of_the_help_list()
    {
        using RestFixture rest = new();
        SlashCommandService service = new(rest.Logger);
        service.RegisterGeneratedManifest(Manifest);

        // The help list is one page today. If the test assembly's commands ever fill a second page, the call keeps waiting
        // for button clicks (3 minutes on the real clock), so it runs as a task that is cancelled in the finally and the
        // first page is read as soon as it is sent
        using CancellationTokenSource session = new();
        Task handling = service.HandleAsync(Event() with { Data = new ApplicationCommandData { Name = "commands" } }, rest.Rest, session.Token);
        try
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (!handling.IsCompleted && rest.Handler.LastBody?.Contains("\"embeds\"", StringComparison.Ordinal) != true && watch.Elapsed < TimeSpan.FromSeconds(30))
                await Task.Delay(1);
            Assert.True(rest.Handler.LastBody?.Contains("\"embeds\"", StringComparison.Ordinal) == true, "The help list was never sent.");

            string text = Json.Parse(rest.Handler.LastBody!).GetProperty("embeds")[0].GetProperty("description").GetString()!;
            // The positive control: a command that is listed is on the page, so the owner-only one is missing for its own reason
            Assert.Contains("/stage7-deep", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/stage7-owner-nested", text, StringComparison.Ordinal);
        }
        finally
        {
            await session.CancelAsync();
            try { await handling.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception) { /* cleanup only: a cancelled wait, or a failure that the asserts above would already show */ }
        }
        Assert.Single(Manifest.Ungrouped["stage7-owner-nested"].Checks!);
    }

    // ----- E-9: a deferral Discord took is kept whatever the caller's token does afterwards -----

    [Fact]
    public async Task A_deferral_started_with_a_cancelled_token_is_not_sent_and_leaves_the_interaction_open()
    {
        using Stage3Rest rest = new();
        InteractionContext ctx = new(rest.Rest, Event());
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctx.DeferAsync(ct: cancelled.Token));
        Assert.Empty(rest.Handler.Sent);

        // Nothing was sent, so the interaction is unanswered and the next answer is the callback itself
        await ctx.RespondAsync("answer", ct: Ct);
        Assert.Equal(["POST /api/v10/interactions/1/t/callback"], rest.Handler.Sent.Select(Route));
        Assert.Equal(4, Json.Parse(rest.Handler.Sent[0].Body!).GetProperty("type").GetInt32());
    }

    [Fact]
    public async Task A_message_with_a_file_that_is_cancelled_while_the_deferral_is_taken_still_leaves_the_interaction_deferred()
    {
        using Stage3Rest rest = new();
        using CancellationTokenSource cts = new();
        rest.Handler.Respond = (_, _) =>
        {
            // The caller gives up while Discord takes the deferral that goes before a message with a file
            if (rest.Handler.Sent.Count == 1) cts.Cancel();
            return Task.FromResult(Stage3Http.Ok("{}"));
        };
        InteractionContext ctx = new(rest.Rest, Event());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctx.RespondAsync("with a file", fileName: "a.txt", fileData: new byte[] { 1, 2 }, ct: cts.Token));

        // Discord has its deferral: the next answer edits the "thinking" message instead of sending a second callback
        await ctx.RespondAsync("again", ct: Ct);

        Assert.Equal(1, rest.Handler.Sent.Count(static r => r.Path.EndsWith("/callback", StringComparison.Ordinal)));
        Assert.Equal("PATCH /api/v10/webhooks/2/t/messages/@original", Route(rest.Handler.Sent[^1]));
    }
}
