using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Rest;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A modal form for the handler below.</summary>
[Modal("Stage5 form")]
public sealed class Stage5Form
{
    [ModalText("Name")]
    public string Name { get; set; } = "";
}

/// <summary>Handlers with [RequirePermissions] that are not slash or menu commands, run through the real source generator.</summary>
public static class Stage5Commands
{
    public static string? Last { get; set; }

    [NoDefer]
    [ButtonHandler("stage5-ban-button")]
    [RequirePermissions(PermissionFlags.BanMembers)]
    public static void Ban() => Last = "button";

    [NoDefer]
    [SelectMenuHandler("stage5-kick-select")]
    [RequirePermissions(PermissionFlags.KickMembers)]
    public static void Kick() => Last = "select";

    [NoDefer]
    [ModalHandler]
    [RequirePermissions(PermissionFlags.ManageGuild)]
    public static void Form(Stage5Form form) => Last = "modal:" + form.Name;

    [SlashCommand("stage5-find", "Finds things")]
    public static void Find([CommandOption("query", "What to find", Autocomplete = true)] string query) { }

    [Autocomplete("stage5-find", "query")]
    [RequirePermissions(PermissionFlags.ManageMessages)]
    public static IEnumerable<CommandChoice> Suggest() => [CommandChoice.Create("Found", "found")];
}

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage5CommandsFixTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static IGeneratedManifest Manifest => GeneratedRegistry.Providers
        .Where(p => p.GetType().Assembly == typeof(Stage5CommandsFixTests).Assembly)
        .Select(p => p.CreateManifest())
        .Single();

    public Stage5CommandsFixTests()
    {
        CommandChecks.ResetForTests();
        Stage5Commands.Last = null;
    }

    public void Dispose()
    {
        CommandChecks.ResetForTests();
        InteractionContext.InteractiveTime = TimeProvider.System;
    }

    private static DiscordMember Member(ulong permissions) => new()
    {
        User = new DiscordUser { Id = 55, Username = "sam" },
        Permissions = permissions
    };

    private static InteractionCreateEvent Event(InteractionType type, DiscordMember? member, string id = "9", ulong user = 55) => new()
    {
        Id = id,
        Token = "t" + id,
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = type,
        Author = new Author { Id = user, Username = "sam" },
        Member = member
    };

    private static InteractionCreateEvent Click(string customId, int componentType, DiscordMember? member)
        => Event(InteractionType.MessageComponent, member) with { Component = new MessageComponentData { CustomId = customId, ComponentType = componentType } };

    private static InteractionCreateEvent Submit(string customId, DiscordMember? member)
        => Event(InteractionType.ModalSubmit, member) with { Modal = new ModalSubmitData { CustomId = customId } };

    private static ComponentService ComponentsOfThisAssembly()
    {
        ComponentService service = new(new NativeLogger(LogLevel.Critical));
        foreach (ComponentHandler handler in Manifest.Components.Where(static h => h.Id.StartsWith("stage5", StringComparison.OrdinalIgnoreCase)))
            service.RegisterGenerated(handler);
        return service;
    }

    private static string Content(RestFixture rest)
        => Json.Parse(rest.Handler.LastBody!).GetProperty("data").GetProperty("content").GetString()!;

    // ----- E4-1: [RequirePermissions] on component, modal and autocomplete handlers -----

    [Fact]
    public async Task A_button_with_RequirePermissions_runs_only_for_a_member_who_has_them()
    {
        ComponentService service = ComponentsOfThisAssembly();
        using RestFixture refused = new();

        await service.HandleAsync(Click("stage5-ban-button", 2, Member((ulong)PermissionFlags.KickMembers)), refused.Rest, Ct);
        Assert.Null(Stage5Commands.Last);
        Assert.Contains("BanMembers", Content(refused), StringComparison.Ordinal);

        using RestFixture allowed = new();
        await service.HandleAsync(Click("stage5-ban-button", 2, Member((ulong)PermissionFlags.BanMembers)), allowed.Rest, Ct);
        Assert.Equal("button", Stage5Commands.Last);

        Stage5Commands.Last = null;
        await service.HandleAsync(Click("stage5-ban-button", 2, Member((ulong)PermissionFlags.Administrator)), allowed.Rest, Ct);
        Assert.Equal("button", Stage5Commands.Last);
    }

    [Fact]
    public async Task A_member_whose_permissions_werent_sent_is_refused_by_a_button_in_a_server()
    {
        ComponentService service = ComponentsOfThisAssembly();
        using RestFixture rest = new();

        await service.HandleAsync(Click("stage5-ban-button", 2, member: null), rest.Rest, Ct);

        Assert.Null(Stage5Commands.Last);
    }

    [Fact]
    public async Task A_select_menu_with_RequirePermissions_is_checked_too()
    {
        ComponentService service = ComponentsOfThisAssembly();
        using RestFixture rest = new();

        await service.HandleAsync(Click("stage5-kick-select", 3, Member((ulong)PermissionFlags.BanMembers)), rest.Rest, Ct);
        Assert.Null(Stage5Commands.Last);

        await service.HandleAsync(Click("stage5-kick-select", 3, Member((ulong)PermissionFlags.KickMembers)), rest.Rest, Ct);
        Assert.Equal("select", Stage5Commands.Last);
    }

    [Fact]
    public async Task A_modal_handler_with_RequirePermissions_is_checked_too()
    {
        ComponentService service = ComponentsOfThisAssembly();
        using RestFixture rest = new();

        await service.HandleAsync(Submit("Stage5Form", Member((ulong)PermissionFlags.BanMembers)), rest.Rest, Ct);
        Assert.Null(Stage5Commands.Last);

        await service.HandleAsync(Submit("Stage5Form", Member((ulong)PermissionFlags.ManageGuild)), rest.Rest, Ct);
        Assert.StartsWith("modal:", Stage5Commands.Last, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Suggestions_with_RequirePermissions_go_only_to_a_member_who_has_them()
    {
        SlashCommandService commands = new(new NativeLogger(LogLevel.Critical));
        commands.RegisterGeneratedManifest(Manifest);
        AutocompleteService service = new(new NativeLogger(LogLevel.Critical), commands: commands);
        service.RegisterGenerated(Manifest);
        InteractionCreateEvent Typing(DiscordMember member) => Event(InteractionType.ApplicationCommandAutocomplete, member) with
        {
            Data = new ApplicationCommandData
            {
                Name = "stage5-find",
                Type = 1,
                Options = [new InteractionOption { Name = "query", String = "f", Focused = true }]
            }
        };
        static string[] Names(RestFixture rest)
            => [.. Json.Parse(rest.Handler.LastBody!).GetProperty("data").GetProperty("choices").EnumerateArray().Select(static c => c.GetProperty("name").GetString()!)];

        using RestFixture refused = new();
        await service.HandleAsync(Typing(Member((ulong)PermissionFlags.KickMembers)), refused.Rest, Ct);
        Assert.Empty(Names(refused));

        using RestFixture allowed = new();
        await service.HandleAsync(Typing(Member((ulong)PermissionFlags.ManageMessages)), allowed.Rest, Ct);
        Assert.Equal(["Found"], Names(allowed));
    }

    [Fact]
    public async Task RequirePermissions_on_a_method_no_interaction_reaches_is_a_compile_error_and_on_handlers_it_is_not()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync("""
            using System.Threading.Tasks;
            using SimpleDiscordNet;
            using SimpleDiscordNet.Commands;
            using SimpleDiscordNet.Models;
            namespace Probe;

            public static class Mix
            {
                [OnMessageCreated]
                [RequirePermissions(PermissionFlags.BanMembers)]
                public static void OnMessage(MessageCreateEvent e) { }

                [ButtonHandler("probe-ok")]
                [RequirePermissions(PermissionFlags.BanMembers)]
                public static Task Fine(InteractionContext ctx) => Task.CompletedTask;
            }
            """);

        Assert.True(output.Any(static l => l.Contains("error SDN032", StringComparison.Ordinal) && l.Contains("Mix.OnMessage", StringComparison.Ordinal)), string.Join("\n", output));
        Assert.DoesNotContain(output, static l => l.Contains("SDN032", StringComparison.Ordinal) && l.Contains("Mix.Fine", StringComparison.Ordinal));
        Assert.DoesNotContain(output, static l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));
    }

    // ----- F3-1: a generator that didn't run is not a clean compile -----

    [Fact]
    public void A_generator_that_threw_or_made_no_source_fails_the_compile_check()
    {
        string failed = "Probe.cs: warning CS8785: Generator 'SlashAndComponentGenerator' failed to generate source. It will not contribute to the output and compilation errors may occur as a result. Exception was of type 'InvalidOperationException' with message 'x'";
        Assert.ThrowsAny<Exception>(() => Stage2CommandsFixTests.AssertGeneratorRan([failed], generatedSources: 3));
        Assert.ThrowsAny<Exception>(() => Stage2CommandsFixTests.AssertGeneratorRan(["Probe.cs: warning CS8784: Generator 'X' failed to initialize."], generatedSources: 3));
        Assert.ThrowsAny<Exception>(() => Stage2CommandsFixTests.AssertGeneratorRan([], generatedSources: 0));

        Stage2CommandsFixTests.AssertGeneratorRan(["Probe.cs(3,5): warning CS0168: The variable 'x' is declared but never used"], generatedSources: 1);
    }

    // ----- E4-2: a failed refusal to a stranger's click doesn't end the owner's question -----

    private static InteractionCreateEvent StrangerClick(string customId) => Event(InteractionType.MessageComponent, null, id: "77", user: 99)
        with { Component = new MessageComponentData { CustomId = customId, ComponentType = 2 } };

    private static InteractionCreateEvent OwnerClick(string customId) => Event(InteractionType.MessageComponent, null, id: "88")
        with { Component = new MessageComponentData { CustomId = customId, ComponentType = 2 } };

    private static async Task WaitForAsync(Func<bool> condition)
    {
        // Bounded by time, not by a count of rounds: a delay of 10 ms can last far longer on a starved machine
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(10);
        Assert.True(condition());
    }

    private static string ButtonId(RestFixture rest, int index)
        => Json.Parse(rest.Handler.LastBody!).GetProperty("data").GetProperty("components")[0].GetProperty("components")[index].GetProperty("custom_id").GetString()!;

    private static HttpResponseMessage StrangerFails(HttpRequestMessage request)
        => request.RequestUri!.AbsolutePath.Contains("/interactions/77/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"message\":\"Unknown interaction\",\"code\":10062}") }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json.Message) };

    [Fact]
    public async Task A_failed_refusal_to_a_stranger_leaves_the_owners_Choose_waiting()
    {
        using RestFixture rest = new();
        rest.Handler.Respond = StrangerFails;
        // The wait runs on a clock that only moves when told to, so it can't run out while the test clicks
        InteractionContext.InteractiveTime = new CommandsTestClock();
        InteractionContext ctx = new(rest.Rest, Event(InteractionType.ApplicationCommand, null, id: "1") with { Data = new ApplicationCommandData { Name = "x" } });

        Task<string?> answer = ctx.ChooseAsync("Pick", ["A", "B"], TimeSpan.FromMinutes(1), Ct);
        await WaitForAsync(() => rest.Handler.Requests.Count >= 1);
        string first = ButtonId(rest, 0);

        ComponentService service = new(new NativeLogger(LogLevel.Critical));
        await service.HandleAsync(StrangerClick(first), rest.Rest, Ct);
        await WaitForAsync(() => rest.Handler.Requests.Any(static r => r.RequestUri!.AbsolutePath.Contains("/interactions/77/", StringComparison.Ordinal)));
        // The refusal failed with a 404; the question must not have
        await Task.Yield();
        Assert.False(answer.IsCompleted, $"The question ended: {answer.Status} {answer.Exception?.GetBaseException().Message}");

        await service.HandleAsync(OwnerClick(first), rest.Rest, Ct);
        Assert.Equal("A", await answer.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task A_failed_refusal_to_a_stranger_leaves_the_owners_Paginate_waiting()
    {
        using RestFixture rest = new();
        rest.Handler.Respond = StrangerFails;
        CommandsTestClock clock = new();
        InteractionContext.InteractiveTime = clock;
        InteractionContext ctx = new(rest.Rest, Event(InteractionType.ApplicationCommand, null, id: "1") with { Data = new ApplicationCommandData { Name = "x" } });

        Task paging = ctx.PaginateAsync(["One", "Two"], TimeSpan.FromMinutes(1), Ct);
        await WaitForAsync(() => rest.Handler.Requests.Count >= 1);
        string next = ButtonId(rest, 2);

        ComponentService service = new(new NativeLogger(LogLevel.Critical));
        await service.HandleAsync(StrangerClick(next), rest.Rest, Ct);
        await WaitForAsync(() => rest.Handler.Requests.Any(static r => r.RequestUri!.AbsolutePath.Contains("/interactions/77/", StringComparison.Ordinal)));
        await Task.Yield();
        Assert.False(paging.IsCompleted, $"The pages ended: {paging.Status} {paging.Exception?.GetBaseException().Message}");

        // The owner can still turn the page
        await service.HandleAsync(OwnerClick(next), rest.Rest, Ct);
        await WaitForAsync(() => rest.Handler.Requests.Any(static r => r.RequestUri!.AbsolutePath.Contains("/interactions/88/", StringComparison.Ordinal)));
        Assert.False(paging.IsCompleted);

        // Then the wait runs out and the session ends normally
        Stopwatch watch = Stopwatch.StartNew();
        while (!paging.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(10);
        }
        await paging.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>A handler that holds the refusal to a stranger open until its request is cancelled.</summary>
    private sealed class HoldingRefusal : HttpMessageHandler
    {
        private readonly List<string> _paths = [];
        private readonly TaskCompletionSource _refusalSent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RefusalSent => _refusalSent.Task;

        public int Count
        {
            get { lock (_paths) return _paths.Count; }
        }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_paths) _paths.Add(path);
            if (!path.Contains("/interactions/77/", StringComparison.Ordinal))
            {
                LastBody = body;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json.Message) };
            }
            _refusalSent.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("not reached");
        }
    }

    [Fact]
    public async Task The_askers_own_cancel_during_a_refusal_still_ends_the_question()
    {
        HoldingRefusal handler = new();
        using HttpClient http = new(handler);
        using RestClient restClient = new(http, "test-token", Json.Options, new NativeLogger(LogLevel.Critical), new RateLimiter());
        InteractionContext.InteractiveTime = new CommandsTestClock();
        InteractionContext ctx = new(restClient, Event(InteractionType.ApplicationCommand, null, id: "1") with { Data = new ApplicationCommandData { Name = "x" } });
        using CancellationTokenSource cancel = new();

        Task<string?> answer = ctx.ChooseAsync("Pick", ["A", "B"], TimeSpan.FromMinutes(1), cancel.Token);
        await WaitForAsync(() => handler.Count >= 1);
        string first = Json.Parse(handler.LastBody!).GetProperty("data").GetProperty("components")[0].GetProperty("components")[0].GetProperty("custom_id").GetString()!;

        ComponentService service = new(new NativeLogger(LogLevel.Critical));
        await service.HandleAsync(StrangerClick(first), restClient, Ct);
        await handler.RefusalSent.WaitAsync(TimeSpan.FromSeconds(30));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer.WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
