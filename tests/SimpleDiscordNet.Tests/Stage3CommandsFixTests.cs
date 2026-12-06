using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Rest;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Commands these tests run through the real source generator.</summary>
public static class Stage3Commands
{
    public static object? Last { get; set; }

    // E-2: names keep their letters; only the case changes
    [SlashCommand("Größe", "Sets a size")]
    [Localized("ja", "サイズ")]
    [Localized("ru", "Размер")]
    public static void Size([CommandOption("Höhe", "The height")] string height) => Last = height;

    // E-3 / L26: an int option takes only int values
    [SlashCommand("stage3-int", "An int option")]
    public static void Int(int count) => Last = count;

    // E-4: an ID option refuses text that isn't one
    [SlashCommand("stage3-id", "An ID option")]
    public static void Id(ulong target) => Last = target;

    // E-20: a required member who isn't one gets an answer, not an exception
    [SlashCommand("stage3-member", "A member option")]
    public static void Member(DiscordMember member) => Last = member;

    // P17 "several component attributes on one method": each one routes, each for its own kind
    [ButtonHandler("stage3-multi-button")]
    [SelectMenuHandler("stage3-multi-select")]
    public static void Multi(InteractionContext ctx) => Last = ctx.CustomId;
}

/// <summary>Thrown by these tests' handlers.</summary>
public sealed class Stage3Failure : Exception;

/// <summary>An HTTP handler that answers asynchronously, so a test can hold a call open until something else happened.</summary>
internal sealed class Stage3Http : HttpMessageHandler
{
    private readonly List<(HttpMethod Method, string Path, string? Body)> _sent = [];

    public Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> Respond { get; set; } = static (_, _) => Task.FromResult(Ok("{}"));

    public IReadOnlyList<(HttpMethod Method, string Path, string? Body)> Sent
    {
        get { lock (_sent) return _sent.ToArray(); }
    }

    public static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_sent) _sent.Add((request.Method, request.RequestUri!.AbsolutePath, body));
        return await Respond(request, body);
    }
}

internal sealed class Stage3Rest : IDisposable
{
    private readonly HttpClient _http;

    public Stage3Rest()
    {
        _http = new HttpClient(Handler);
        Rest = new RestClient(_http, "test-token", Json.Options, new NativeLogger(LogLevel.Critical), new RateLimiter());
    }

    public Stage3Http Handler { get; } = new();
    public RestClient Rest { get; }

    public void Dispose()
    {
        Rest.Dispose();
        _http.Dispose(); // the handler too
    }
}

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage3CommandsFixTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string OwnerReply = "{\"id\":\"2\",\"owner\":{\"id\":\"55\"}}";

    private static IGeneratedManifest Manifest => GeneratedRegistry.Providers
        .Where(p => p.GetType().Assembly == typeof(Stage3CommandsFixTests).Assembly)
        .Select(p => p.CreateManifest())
        .Single();

    public Stage3CommandsFixTests()
    {
        CommandChecks.ResetForTests();
        Stage3Commands.Last = null;
    }

    public void Dispose()
    {
        CommandChecks.ResetForTests();
        InteractionContext.InteractiveTime = TimeProvider.System;
    }

    /// <summary>
    /// A bot trusts the process's entry assembly as the app's own, and these tests need a bot that doesn't trust this test
    /// assembly. That holds under the test runner (the entry assembly is the runner's, not this one); run as an
    /// executable of its own, this assembly would be the entry assembly, so the test says so here instead of failing later.
    /// </summary>
    private static void RequireRunnerAsEntryAssembly()
        => Assert.NotSame(typeof(Stage3CommandsFixTests).Assembly, Assembly.GetEntryAssembly());

    private static InteractionCreateEvent Command(ApplicationCommandData data, ulong user = 55) => new()
    {
        Id = "1",
        Token = "t",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = InteractionType.ApplicationCommand,
        Author = new Author { Id = user, Username = "sam" },
        Data = data
    };

    private static InteractionCreateEvent Click(string customId, int componentType) => new()
    {
        Id = "9",
        Token = "click",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = InteractionType.MessageComponent,
        Author = new Author { Id = 55, Username = "sam" },
        Component = new MessageComponentData { CustomId = customId, ComponentType = componentType }
    };

    private static InteractionCreateEvent ModalSubmit(string customId) => new()
    {
        Id = "8",
        Token = "modal",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = InteractionType.ModalSubmit,
        Author = new Author { Id = 55, Username = "sam" },
        Modal = new ModalSubmitData { CustomId = customId }
    };

    private static JsonElement Body((HttpMethod Method, string Path, string? Body) request) => Json.Parse(request.Body!);

    private static string Route((HttpMethod Method, string Path, string? Body) request) => $"{request.Method} {request.Path}";

    // ----- E-1: the first answer after a deferral -----

    [Fact]
    public async Task A_public_first_answer_after_a_deferral_edits_the_thinking_message_and_later_ones_are_followups()
    {
        using Stage3Rest rest = new();
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "x", Type = 1 }));

        await ctx.DeferAsync(ct: Ct);
        await ctx.RespondAsync("done", ct: Ct);
        await ctx.FollowupAsync("more", ct: Ct);

        var sent = rest.Handler.Sent;
        Assert.Equal(["POST /api/v10/interactions/1/t/callback", "PATCH /api/v10/webhooks/2/t/messages/@original", "POST /api/v10/webhooks/2/t"], sent.Select(Route));
        Assert.Equal(5, Body(sent[0]).GetProperty("type").GetInt32());
        Assert.Equal("done", Body(sent[1]).GetProperty("content").GetString());
        Assert.False(Body(sent[1]).TryGetProperty("flags", out _));
        Assert.Equal("more", Body(sent[2]).GetProperty("content").GetString());
    }

    [Fact]
    public async Task A_private_first_answer_after_a_public_deferral_deletes_the_thinking_message_and_is_sent_privately()
    {
        using Stage3Rest rest = new();
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "x", Type = 1 }));

        await ctx.DeferAsync(ct: Ct);
        await ctx.ReplyEphemeralAsync("your key is 1234", ct: Ct);

        var sent = rest.Handler.Sent;
        Assert.Equal(["POST /api/v10/interactions/1/t/callback", "DELETE /api/v10/webhooks/2/t/messages/@original", "POST /api/v10/webhooks/2/t"], sent.Select(Route));
        Assert.Equal("your key is 1234", Body(sent[2]).GetProperty("content").GetString());
        Assert.Equal(64, Body(sent[2]).GetProperty("flags").GetInt32());
    }

    [Fact]
    public async Task After_a_private_deferral_the_first_answer_edits_the_private_thinking_message()
    {
        using Stage3Rest rest = new();
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "x", Type = 1 }));

        await ctx.DeferAsync(ephemeral: true, ct: Ct);
        await ctx.RespondAsync("private", ct: Ct);

        var sent = rest.Handler.Sent;
        Assert.Equal(["POST /api/v10/interactions/1/t/callback", "PATCH /api/v10/webhooks/2/t/messages/@original"], sent.Select(Route));
        Assert.Equal(64, Body(sent[0]).GetProperty("data").GetProperty("flags").GetInt32());
    }

    [Fact]
    public async Task The_librarys_error_reply_after_a_public_auto_defer_is_private()
    {
        RuntimeCommands runtime = new();
        runtime.MapCommand(0, "stage3-throws", new CommandHandler(true, true, false, static (_, _) => throw new Stage3Failure()));
        SlashCommandService service = new(new NativeLogger(LogLevel.Critical), runtime: runtime);
        using Stage3Rest rest = new();
        // A bot that doesn't trust this test assembly, so the app's [OnCommandError] here isn't used
        RequireRunnerAsEntryAssembly();
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();

        await service.HandleAsync(bot.WithShardLookup(Command(new ApplicationCommandData { Name = "stage3-throws", Type = 1 })), rest.Rest, Ct);

        var sent = rest.Handler.Sent;
        Assert.Equal(["POST /api/v10/interactions/1/t/callback", "DELETE /api/v10/webhooks/2/t/messages/@original", "POST /api/v10/webhooks/2/t"], sent.Select(Route));
        Assert.Equal(5, Body(sent[0]).GetProperty("type").GetInt32());
        Assert.False(Body(sent[0]).GetProperty("data").TryGetProperty("flags", out _));
        Assert.Contains("error", Body(sent[2]).GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal(64, Body(sent[2]).GetProperty("flags").GetInt32());
    }

    [Fact]
    public async Task A_failed_edit_of_the_thinking_message_leaves_the_next_answer_to_try_again()
    {
        using Stage3Rest rest = new();
        bool fail = true;
        rest.Handler.Respond = (request, _) => Task.FromResult(request.Method == HttpMethod.Patch && fail
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") }
            : Stage3Http.Ok("{}"));
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "x", Type = 1 }));

        await ctx.DeferAsync(ct: Ct);
        await Assert.ThrowsAsync<HttpRequestException>(() => ctx.RespondAsync("first", ct: Ct));
        fail = false;
        await ctx.RespondAsync("second", ct: Ct);

        Assert.Equal("PATCH /api/v10/webhooks/2/t/messages/@original", Route(rest.Handler.Sent[^1]));
    }

    // ----- E-6: a deferral whose token is cancelled once it was sent -----

    [Fact]
    public async Task An_answer_after_a_deferral_whose_token_was_cancelled_is_still_sent()
    {
        using Stage3Rest rest = new();
        using CancellationTokenSource cts = new();
        rest.Handler.Respond = (_, _) =>
        {
            // The caller gives up while Discord takes the deferral
            if (rest.Handler.Sent.Count == 1) cts.Cancel();
            return Task.FromResult(Stage3Http.Ok("{}"));
        };
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "x", Type = 1 }));

        try
        {
            await ctx.DeferAsync(ct: cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Either way, the answer below must not be dropped
        }
        await ctx.RespondAsync("answer", ct: Ct);

        // The deferral was recorded (Discord took it), so the answer edits the "thinking" message instead of going out
        // as a second callback, which Discord refuses
        Assert.Equal(2, rest.Handler.Sent.Count);
        Assert.Equal("PATCH /api/v10/webhooks/2/t/messages/@original", Route(rest.Handler.Sent[1]));
        Assert.Equal("answer", Body(rest.Handler.Sent[1]).GetProperty("content").GetString());
    }

    // ----- E-15: a failed modal leaves the interaction unanswered -----

    [Fact]
    public async Task After_a_modal_that_failed_to_open_another_answer_can_be_sent()
    {
        using Stage3Rest rest = new();
        rest.Handler.Respond = (_, body) => Task.FromResult(body is not null && body.Contains("\"type\":9", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") }
            : Stage3Http.Ok("{}"));
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "x", Type = 1 }));

        await Assert.ThrowsAsync<HttpRequestException>(() => ctx.OpenModalAsync("form", "Title", Ct, new ActionRow(new TextInput("a", "A"))));
        await ctx.RespondAsync("fallback", ct: Ct);

        Assert.Equal(2, rest.Handler.Sent.Count);
        Assert.Equal(4, Body(rest.Handler.Sent[1]).GetProperty("type").GetInt32());
    }

    // ----- E-5, T-10: interactive waits on a test clock -----

    [Fact]
    public async Task A_failure_to_take_the_buttons_off_after_a_timeout_is_ignored_whatever_it_is()
    {
        using Stage3Rest rest = new();
        rest.Handler.Respond = (request, _) => request.Method == HttpMethod.Patch
            ? throw new InvalidOperationException("dropped by the traffic cap")
            : Task.FromResult(Stage3Http.Ok(Json.Message));
        CommandsTestClock clock = new();
        InteractionContext.InteractiveTime = clock;
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "x", Type = 1 }));

        // Cancelled in the finally, so a failed assert below doesn't leave the question waiting on its clock
        using CancellationTokenSource session = new();
        Task<bool> answer = ctx.ConfirmAsync("Sure?", TimeSpan.FromMinutes(1), ct: session.Token);
        try
        {
            // The wait's timer is created once the question is sent; moving the clock before that would start it after the
            // jump and it would never fire. So wait for it, then move the clock once
            Stopwatch watch = Stopwatch.StartNew();
            while (clock.ActiveTimers == 0 && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(1);
            Assert.True(clock.ActiveTimers > 0, "The question's wait never started its timer.");
            clock.Advance(TimeSpan.FromMinutes(1));

            // Bounded, so a prompt that never ends fails the test with a message instead of hanging the run
            Assert.False(await answer.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(HttpMethod.Patch, rest.Handler.Sent[^1].Method);
        }
        finally
        {
            await session.CancelAsync();
            // The question ends once it is cancelled (or already has); its own result is what the asserts above checked
            try { await answer.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception) { /* cleanup only: a failure here must not hide the test's own */ }
        }
    }

    [Fact]
    public async Task Interactive_settings_are_checked_before_anything_is_sent()
    {
        using Stage3Rest rest = new();
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "x", Type = 1 }));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ctx.ConfirmAsync("?", TimeSpan.Zero, ct: Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ctx.ConfirmAsync("?", TimeSpan.FromSeconds(-1), ct: Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ctx.ChooseAsync("?", ["a"], TimeSpan.FromDays(60), Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ctx.PaginateAsync(["a", "b"], TimeSpan.Zero, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.ConfirmAsync("?", yes: "Same", no: "Same", ct: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.ChooseAsync("?", [new string('x', 81)], ct: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.ChooseAsync("?", [""], ct: Ct));

        Assert.Empty(rest.Handler.Sent);
    }

    // ----- E-8: the shared owner read -----

    [Fact]
    public async Task A_cancelled_owner_check_doesnt_fail_the_owner_read_for_the_others()
    {
        using Stage3Rest rest = new();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rest.Handler.Respond = async (_, _) =>
        {
            reading.TrySetResult();
            await release.Task;
            return Stage3Http.Ok(OwnerReply);
        };
        CommandCheck check = CommandChecks.RequireOwner();
        using CancellationTokenSource first = new();

        Task<string?> cancelled = check(new InteractionContext(rest.Rest, Command(new ApplicationCommandData { Name = "x" })), first.Token).AsTask();
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Task<string?> waiting = check(new InteractionContext(rest.Rest, Command(new ApplicationCommandData { Name = "x" })), Ct).AsTask();
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(30)));
        release.SetResult();

        Assert.Null(await waiting.WaitAsync(TimeSpan.FromSeconds(30))); // the owner passes: the read went on
        Assert.Single(rest.Handler.Sent);
    }

    // ----- L27: a check that has to wait defers first -----

    [Fact]
    public async Task A_check_that_calls_Discord_lets_the_deferral_go_first()
    {
        using Stage3Rest rest = new();
        TaskCompletionSource deferred = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> order = [];
        rest.Handler.Respond = async (request, body) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/applications/@me", StringComparison.Ordinal))
            {
                // The owner list arrives only once the deferral was sent (or, on a failure, after 10 seconds)
                try { await deferred.Task.WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
                lock (order) order.Add("owners");
                return Stage3Http.Ok(OwnerReply);
            }
            if (body is not null && body.Contains("\"type\":5", StringComparison.Ordinal))
            {
                lock (order) order.Add("defer");
                deferred.TrySetResult();
            }
            return Stage3Http.Ok("{}");
        };
        RuntimeCommands runtime = new();
        runtime.MapCommand(0, "stage3-owner", new CommandHandler(true, true, false, static async (ctx, ct) => await ctx.RespondAsync("done", ct: ct), [CommandChecks.RequireOwner()]));
        SlashCommandService service = new(new NativeLogger(LogLevel.Critical), runtime: runtime);

        await service.HandleAsync(Command(new ApplicationCommandData { Name = "stage3-owner", Type = 1 }), rest.Rest, Ct);

        Assert.Equal(["defer", "owners"], order);
        Assert.Equal("PATCH /api/v10/webhooks/2/t/messages/@original", Route(rest.Handler.Sent[^1]));
    }

    // ----- L23: cooldowns per bot -----

    [Fact]
    public async Task Two_bots_with_one_application_id_keep_their_own_cooldowns()
    {
        using Stage3Rest first = new();
        using Stage3Rest second = new();
        CommandCheck check = CommandChecks.Cooldown("stage3-cooldown", 30, CooldownScope.User);
        InteractionContext Context(Stage3Rest rest) => new(rest.Rest, Command(new ApplicationCommandData { Name = "x" }));

        Assert.Null(await check(Context(first), Ct));
        Assert.Null(await check(Context(second), Ct)); // a hosted client of the same host: its own cooldown
        Assert.NotNull(await check(Context(first), Ct));
    }

    // ----- L24: [OnCommandError] by assembly -----

    [Fact]
    public void An_error_handler_from_a_loaded_assembly_gets_only_its_own_handlers_errors_unless_trusted()
    {
        (Assembly plugin, Type[] types) = CommandsReviewFixTests.EmitProviders(1);
        Func<InteractionContext, Exception, ValueTask> pluginHandler = static (_, _) => ValueTask.CompletedTask;
        CommandErrorHandlers.Register(types[0], pluginHandler);
        int forgotten = 0;
        try
        {
            using Stage3Rest rest = new();
            RequireRunnerAsEntryAssembly();
            using DiscordBot owner = DiscordBot.NewBuilder().WithToken("x").Build();
            using DiscordBot trusting = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(plugin).Build();
            InteractionContext ownerContext = new(rest.Rest, owner.WithShardLookup(Command(new ApplicationCommandData { Name = "x" })));
            InteractionContext trustingContext = new(rest.Rest, trusting.WithShardLookup(Command(new ApplicationCommandData { Name = "x" })));

            Assert.NotSame(pluginHandler, CommandErrorHandlers.Find(ownerContext, typeof(Stage3CommandsFixTests).Assembly));
            Assert.NotSame(pluginHandler, CommandErrorHandlers.Find(ownerContext, null));
            Assert.Same(pluginHandler, CommandErrorHandlers.Find(ownerContext, plugin)); // its own handler's error
            Assert.Same(pluginHandler, CommandErrorHandlers.Find(trustingContext, null));
        }
        finally
        {
            // Only cleans up: an assertion here would replace a failure from the body above
            forgotten = CommandErrorHandlers.Forget(plugin);
        }
        Assert.Equal(1, forgotten);
    }

    // ----- L25: component handlers match only their own kind -----

    [Fact]
    public async Task Typed_component_handlers_take_only_their_own_kind_and_a_modal_handler_only_modals()
    {
        List<string> ran = [];
        ComponentHandler Make(string label, ComponentType? type = null, bool modalOnly = false)
            => new("stage3-same", false, true, false, false, (_, _) => { ran.Add(label); return ValueTask.CompletedTask; }, ComponentType: type, ModalOnly: modalOnly);
        ComponentService service = new(new NativeLogger(LogLevel.Critical));
        service.RegisterGenerated(Make("select", ComponentType.StringSelect));
        service.RegisterGenerated(Make("modal", modalOnly: true));
        using Stage3Rest rest = new();

        await service.HandleAsync(Click("stage3-same", 2), rest.Rest, Ct);  // a button: nobody's
        await service.HandleAsync(Click("stage3-same", 3), rest.Rest, Ct);  // a string select
        await service.HandleAsync(ModalSubmit("stage3-same"), rest.Rest, Ct);

        Assert.Equal(["select", "modal"], ran);
    }

    [Fact]
    public void Each_component_attribute_on_a_method_is_a_route_of_its_own_kind()
    {
        ComponentHandler button = Manifest.Components.Single(c => c.Id == "stage3-multi-button");
        ComponentHandler select = Manifest.Components.Single(c => c.Id == "stage3-multi-select");

        Assert.Equal(ComponentType.Button, button.ComponentType);
        Assert.Equal(ComponentType.StringSelect, select.ComponentType);
        Assert.False(button.ModalOnly);
        Assert.Equal(typeof(Stage3CommandsFixTests).Assembly, button.Owner);
    }

    // ----- E-10, E-17: mapped components -----

    [Fact]
    public void A_servers_component_table_goes_once_its_last_prefix_does_and_reserved_or_long_prefixes_are_refused()
    {
        RuntimeCommands runtime = new();
        ComponentHandler handler = new("vote:", true, true, false, false, static (_, _) => ValueTask.CompletedTask);
        object tables = typeof(RuntimeCommands).GetField("_components", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime)!;
        int Tables() => ((System.Collections.ICollection)tables).Count;

        IDisposable mapping = runtime.MapComponent(7, "vote:", handler);
        Assert.True(runtime.TryGetComponent("7", "vote:1", out ComponentHandler? found));
        Assert.Same(handler, found);
        Assert.Equal(1, Tables());
        mapping.Dispose();

        Assert.Equal(0, Tables());
        Assert.False(runtime.TryGetComponent("7", "vote:1", out _));
        Assert.Throws<ArgumentException>(() => runtime.MapComponent(0, "sdn~mine", handler));
        Assert.Throws<ArgumentException>(() => runtime.MapComponent(0, new string('a', 101), handler));
        runtime.MapComponent(0, new string('a', 100), handler).Dispose();
    }

    // ----- E-14: menus have no description -----

    [Fact]
    public void A_menu_commands_translation_takes_a_name_only()
    {
        Assert.Throws<ArgumentException>(() => CommandBuilder.UserMenu("Profile").WithTranslation("de", "Profil", "Zeigt das Profil"));

        ApplicationCommandDefinition menu = CommandBuilder.MessageMenu("Report").WithTranslation("de", "Melden").Build();

        Assert.Equal("Melden", menu.name_localizations!["de"]);
        Assert.Null(menu.description_localizations);
    }

    // ----- E-19: permission rules per command type -----

    [Fact]
    public async Task A_slash_commands_rule_doesnt_apply_to_a_menu_command_of_the_same_name()
    {
        List<string> ran = [];
        RuntimeCommands runtime = new();
        runtime.MapCommand(0, "stage3-report", new CommandHandler(true, false, false, (_, _) => { ran.Add("slash"); return ValueTask.CompletedTask; }));
        runtime.MapMenu(0, MenuCommandType.User, "stage3-report", new CommandHandler(true, false, false, (_, _) => { ran.Add("user"); return ValueTask.CompletedTask; }));
        runtime.MapMenu(0, MenuCommandType.Message, "stage3-report", new CommandHandler(true, false, false, (_, _) => { ran.Add("message"); return ValueTask.CompletedTask; }));
        CommandPermissionService permissions = new(new NativeLogger(LogLevel.Critical));
        permissions.RegisterGuildRule("3", "stage3-report", static _ => false);
        permissions.RegisterGuildRule("3", MenuCommandType.Message, "stage3-report", static _ => false);
        SlashCommandService service = new(new NativeLogger(LogLevel.Critical), permissions, runtime);
        using Stage3Rest rest = new();

        await service.HandleAsync(Command(new ApplicationCommandData { Name = "stage3-report", Type = 1 }), rest.Rest, Ct);
        await service.HandleAsync(Command(new ApplicationCommandData { Name = "stage3-report", Type = 2, TargetId = "9" }), rest.Rest, Ct);
        await service.HandleAsync(Command(new ApplicationCommandData { Name = "stage3-report", Type = 3, TargetId = "9" }), rest.Rest, Ct);

        Assert.Equal(["user"], ran);
        Assert.Equal(2, rest.Handler.Sent.Count(r => Body(r).GetProperty("data").GetProperty("content").GetString()!.Contains("don't have permission", StringComparison.Ordinal)));
    }

    // ----- T-14: an [OnError] handler's failure, checked on the task that runs it -----

    [Fact]
    public async Task A_failing_error_handler_is_not_raised_through_the_error_event()
    {
        string marker = "stage3-" + Guid.NewGuid().ToString("N");
        List<Exception> raised = [];
        void OnError(object? sender, Exception ex)
        {
            if (ex.Message == marker) lock (raised) raised.Add(ex);
        }
        bool ran = false;
        DiscordEvents.Error += OnError;
        try
        {
            // The task ends once the handler and the handling of its failure are done, so nothing can be raised later
            await GeneratedEvents.RunErrorHandlerAsync(() =>
            {
                ran = true;
                throw new InvalidOperationException(marker);
            });
        }
        finally
        {
            DiscordEvents.Error -= OnError;
        }

        Assert.True(ran);
        Assert.Empty(raised);
    }

    // ----- E-2 / P17 M6: names keep their letters -----

    [Fact]
    public void Command_option_and_localized_names_keep_their_letters_in_lower_case()
    {
        ApplicationCommandDefinition size = Manifest.Definitions.Single(d => d.name == "größe");

        Assert.Equal("サイズ", size.name_localizations!["ja"]);
        Assert.Equal("размер", size.name_localizations!["ru"]);
        Assert.Equal("höhe", Assert.Single(size.options!).name);
        Assert.True(Manifest.Ungrouped.ContainsKey("größe"));
    }

    // ----- E-3 / L26, E-4, E-20: values the handler's parameter can't hold are refused -----

    private static async Task<JsonElement> InvokeAsync(string name, params InteractionOption[] options)
    {
        using Stage3Rest rest = new();
        ApplicationCommandData data = new() { Name = name, Type = 1, Options = options };
        await Manifest.Ungrouped[name].Invoke(new InteractionContext(rest.Rest, Command(data)), Ct);
        return Body(Assert.Single(rest.Handler.Sent));
    }

    [Fact]
    public async Task An_int_option_beyond_int_range_is_refused_and_the_definition_holds_ints_range()
    {
        ApplicationCommandDefinition count = Manifest.Definitions.Single(d => d.name == "stage3-int").options!.Single();
        Assert.Equal(int.MinValue, count.min_value);
        Assert.Equal(int.MaxValue, count.max_value);

        JsonElement reply = await InvokeAsync("stage3-int", new InteractionOption { Name = "count", Integer = 3_000_000_000 });

        Assert.Null(Stage3Commands.Last);
        Assert.Equal("❌ The value of 'count' is out of range.", reply.GetProperty("data").GetProperty("content").GetString());
        Assert.Equal(64, reply.GetProperty("data").GetProperty("flags").GetInt32());
    }

    [Fact]
    public async Task An_id_option_with_text_is_refused()
    {
        JsonElement reply = await InvokeAsync("stage3-id", new InteractionOption { Name = "target", String = "abc" });

        Assert.Null(Stage3Commands.Last);
        Assert.Equal("❌ The value of 'target' must be a whole number of 0 or more.", reply.GetProperty("data").GetProperty("content").GetString());
    }

    [Fact]
    public async Task A_required_member_who_isnt_one_is_refused()
    {
        JsonElement reply = await InvokeAsync("stage3-member", new InteractionOption { Name = "member", String = "77" });

        Assert.Null(Stage3Commands.Last);
        Assert.Equal("❌ 'member' must be a member of this server.", reply.GetProperty("data").GetProperty("content").GetString());
    }

    // ----- T-7, P17 M5: generator diagnostics, from real compiles with the generator -----

    private const string ProbeUsings = """
        using System;
        using System.Threading.Tasks;
        using SimpleDiscordNet.Commands;
        using SimpleDiscordNet.Entities;
        using SimpleDiscordNet.Sharding;
        namespace Probe;

        """;

    private static void AssertReported(string[] output, string id, string text)
        => Assert.True(output.Any(l => l.Contains($"error {id}", StringComparison.Ordinal) && l.Contains(text, StringComparison.Ordinal)),
            $"No {id} with \"{text}\" in:\n{string.Join("\n", output)}");

    [Fact]
    public async Task Shard_context_owner_event_option_and_group_mistakes_are_compile_errors()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            public static class Mistakes
            {
                [OnConnected] public static void Connected([ShardContext] ShardInfo? shard) { }
                [SlashCommand("p1-shard", "d")] public static void Shard([ShardContext] string note) { }
                [SlashCommand("p1-shard2", "d")] public static void Shard2([ShardContext] ShardInfo shard) { }
                [OnShardConnected] public static void Owner(string wrong) { }
                [SlashCommand("p1-channels", "d")] public static void Channels([CommandOption("where", "d", ChannelTypes = "x")] DiscordChannel where) { }
                [SlashCommand("p1-range", "d")] public static void Range([CommandOption("n", "d", MinValue = 10, MaxValue = 1)] int n) { }
                [SlashCommand("p1-length", "d")] public static void Length([CommandOption("s", "d", MinLength = 7000)] string s) { }
                [Global][ServerList("a")][SlashCommand("p1-both", "d")] public static void Both() { }
            }

            [SlashCommandGroup("p1grp", "first")]
            public static class GroupA
            {
                [Global][SlashCommand("x", "d")] public static void X() { }
                [ServerList("a")][SlashCommand("y", "d")] public static void Y() { }
            }

            [SlashCommandGroup("p1grp", "second")]
            public static class GroupB
            {
                [SlashCommand("z", "d")] public static void Z() { }
            }
            """);

        AssertReported(output, "SDN013", "'shard' of 'Mistakes.Connected'");
        AssertReported(output, "SDN013", "'note' of 'Mistakes.Shard'");
        AssertReported(output, "SDN013", "'shard' of 'Mistakes.Shard2'");
        AssertReported(output, "SDN014", "GroupA.X");
        AssertReported(output, "SDN015", "GroupA.Y");
        AssertReported(output, "SDN016", "Mistakes.Owner");
        AssertReported(output, "SDN017", "Mistakes.Both");
        AssertReported(output, "SDN018", "p1grp");
        AssertReported(output, "SDN019", "ChannelTypes \"x\"");
        AssertReported(output, "SDN019", "'n' of");
        AssertReported(output, "SDN019", "'s' of");
        Assert.DoesNotContain(output, l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Definitions_Discord_would_refuse_are_compile_errors()
    {
        string many = string.Join(", ", Enumerable.Range(1, 26).Select(static i => $"int a{i}"));
        string choices = string.Concat(Enumerable.Range(1, 26).Select(static i => $"[CommandChoice(\"c{i}\", \"v{i}\")]"));
        string longText = new('d', 101);
        // 25 options of 100-character descriptions with 25 choices of 100-character names and values: far over 8000
        string big = string.Join(", ", Enumerable.Range(1, 25).Select(i => $"[CommandOption(\"o{i}\", \"{new string('d', 100)}\")]"
            + string.Concat(Enumerable.Range(1, 25).Select(j => $"[CommandChoice(\"{new string((char)('a' + j % 26), 99)}{j % 10}\", \"{new string('v', 99)}{j % 10}\")]"))
            + $" string p{i}"));
        string commands = string.Concat(Enumerable.Range(1, 101).Select(static i => $"[SlashCommand(\"p3-c{i}\", \"d\")] public static void C{i}() {{ }}\n"));

        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + $$"""
            public static class Refused
            {
                [SlashCommand("bad name!", "d")] public static void BadName() { }
                [SlashCommand("p2-order", "d")] public static void Order(string? reason, DiscordUser user) { }
                [SlashCommand("p2-long", "{{longText}}")] public static void Long() { }
                [SlashCommand("p2-many", "d")] public static void Many({{many}}) { }
                [SlashCommand("p2-choices", "d")] public static void Choices({{choices}} string pick) { }
                [SlashCommand("p2-auto", "d")] public static void Auto([CommandOption("q", "d", Autocomplete = true)][CommandChoice("A", "a")] string q) { }
                [SlashCommand("p2-dup", "d")] public static void Dup([CommandOption("same", "d")] string a, [CommandOption("SAME", "d")] string b) { }
                [SlashCommand("p2-big", "d")] public static void Big({{big}}) { }
                [SlashCommand("p2-private", "d")] private static void Hidden() { }
                [ButtonHandler("sdn~mine")] public static void Reserved() { }
                [ButtonHandler("p2-twice")] public static void Twice1() { }
                [ButtonHandler("p2-twice")] public static void Twice2() { }
                [ButtonHandler("p2-kinds")] public static void Kind1() { }
                [SelectMenuHandler("p2-kinds")] public static void Kind2() { }
            }

            [Modal("A title that is much longer than Discord's forty-five")]
            public sealed class LongForm
            {
                [ModalText("A label that is much longer than Discord's forty-five characters")] public string Name { get; set; } = "";
            }

            public static class ManyCommands
            {
            {{commands}}
            }
            """);

        AssertReported(output, "SDN022", "\"bad name!\"");
        AssertReported(output, "SDN023", "'user' of 'Refused.Order'");
        AssertReported(output, "SDN024", "Refused.Long");
        AssertReported(output, "SDN025", "has 26 options");
        AssertReported(output, "SDN025", "has 26 choices");
        AssertReported(output, "SDN025", "more than 100 slash commands");
        AssertReported(output, "SDN026", "Autocomplete = true");
        AssertReported(output, "SDN027", "'same'");
        AssertReported(output, "SDN028", "'p2-big'");
        AssertReported(output, "SDN029", "Refused.Hidden");
        AssertReported(output, "SDN030", "sdn~mine");
        AssertReported(output, "SDN031", "p2-twice");
        AssertReported(output, "SDN024", "its title has");
        AssertReported(output, "SDN024", "field Name has a label of");
        // A button and a select menu may share an ID: they are different kinds of interaction
        Assert.DoesNotContain(output, l => l.Contains("SDN031", StringComparison.Ordinal) && l.Contains("p2-kinds", StringComparison.Ordinal));
        Assert.DoesNotContain(output, l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));
    }

    // ----- T-7: a snapshot of generated source, and the generator's caching -----

    private const string SnapshotSource = """
        using SimpleDiscordNet.Commands;
        namespace Probe;

        public static class Snap
        {
            [SlashCommand("ping", "Replies with pong")]
            public static string Ping() => "pong";
        }
        """;

    /// <summary>
    /// Runs the generator in a Roslyn driver: compiles a small program against the Roslyn of the compiler
    /// <see cref="Stage2CommandsFixTests.Toolchain"/> picks and runs it with that compiler's runtime settings. It prints
    /// the generated sources, then runs the generator again after an edit to another file and prints each tracked step's
    /// output reasons. Everything goes to a new temporary folder, deleted file by file afterwards.
    /// </summary>
    private static async Task<string> RunGeneratorDriverAsync(string code)
    {
        (string dotnet, string csc) = Stage2CommandsFixTests.Toolchain();
        string roslyn = Path.GetDirectoryName(csc)!;
        string generator = Stage2CommandsFixTests.GeneratorAssembly();
        string[] references = Stage2CommandsFixTests.ProbeReferences();

        string folder = Path.Combine(Path.GetTempPath(), "sdn-stage3-" + Guid.NewGuid().ToString("N"));
        string driverSource = Path.Combine(folder, "Driver.cs");
        string driverArguments = Path.Combine(folder, "Driver.rsp");
        string driver = Path.Combine(folder, "Driver.dll");
        string runtimeConfig = Path.Combine(folder, "Driver.runtimeconfig.json");
        string referenceList = Path.Combine(folder, "References.txt");
        string probe = Path.Combine(folder, "Probe.cs");
        Directory.CreateDirectory(folder);
        try
        {
            await File.WriteAllTextAsync(driverSource, DriverCode);
            await File.WriteAllLinesAsync(referenceList, references);
            await File.WriteAllTextAsync(probe, code);
            File.Copy(Path.Combine(roslyn, "csc.runtimeconfig.json"), runtimeConfig);
            List<string> lines = ["/nologo", "/nostdlib+", "/target:exe", "/langversion:latest", "/nullable:disable", $"/out:\"{driver}\"",
                $"/reference:\"{Path.Combine(roslyn, "Microsoft.CodeAnalysis.dll")}\"", $"/reference:\"{Path.Combine(roslyn, "Microsoft.CodeAnalysis.CSharp.dll")}\""];
            lines.AddRange(references.Select(r => $"/reference:\"{r}\""));
            lines.Add($"\"{driverSource}\"");
            await File.WriteAllLinesAsync(driverArguments, lines);

            string[] compiled = await RunAsync(dotnet, ["exec", csc, "/noconfig", "@" + driverArguments]);
            Assert.True(File.Exists(driver), "The driver didn't compile:\n" + string.Join("\n", compiled));

            // A driver that crashes ends with another exit code: its whole output goes into the failure, not only a missing line
            string[] output = await RunAsync(dotnet, ["exec", "--runtimeconfig", runtimeConfig, driver, roslyn, generator, referenceList, probe], failOnExitCode: true);
            return string.Join("\n", output);
        }
        finally
        {
            foreach (string file in new[] { driverSource, driverArguments, driver, runtimeConfig, referenceList, probe })
            {
                Stage2CommandsFixTests.DeleteQuietly(file);
            }
            Stage2CommandsFixTests.RemoveFolder(folder);
        }
    }

    private static async Task<string[]> RunAsync(string program, IEnumerable<string> arguments, bool failOnExitCode = false)
    {
        ProcessStartInfo start = new(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using CancellationTokenSource limit = new(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            // Waited for, so the process isn't still writing into the folder removed afterwards
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(10));
            throw;
        }
        string[] lines = (await stdout + "\n" + await stderr).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (failOnExitCode && process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(program)} ended with exit code {process.ExitCode}. Its output:\n{string.Join("\n", lines)}");
        return lines;
    }

    private const string DriverCode = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Linq;
        using System.Reflection;
        using System.Runtime.CompilerServices;
        using System.Runtime.Loader;
        using Microsoft.CodeAnalysis;
        using Microsoft.CodeAnalysis.CSharp;

        public static class Driver
        {
            public static int Main(string[] args)
            {
                string roslyn = args[0];
                AssemblyLoadContext.Default.Resolving += (context, name) =>
                {
                    string path = Path.Combine(roslyn, name.Name + ".dll");
                    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
                };
                return Run(args);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static int Run(string[] args)
            {
                CSharpParseOptions parse = new CSharpParseOptions(LanguageVersion.Latest);
                MetadataReference[] references = File.ReadAllLines(args[2]).Select(r => (MetadataReference)MetadataReference.CreateFromFile(r)).ToArray();
                SyntaxTree probe = CSharpSyntaxTree.ParseText(File.ReadAllText(args[3]), parse, "Probe.cs");
                SyntaxTree other = CSharpSyntaxTree.ParseText("namespace Probe; public static class Unrelated { public static int Value => 1; }", parse, "Unrelated.cs");
                CSharpCompilation compilation = CSharpCompilation.Create("Probe", new[] { probe, other }, references,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

                Assembly generatorAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(args[1]);
                IIncrementalGenerator generator = (IIncrementalGenerator)Activator.CreateInstance(generatorAssembly.GetType("SimpleDiscordNet.Generators.SlashAndComponentGenerator", true));
                GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { generator.AsSourceGenerator() }, parseOptions: parse,
                    driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

                driver = driver.RunGenerators(compilation);
                GeneratorRunResult first = driver.GetRunResult().Results[0];
                foreach (Diagnostic diagnostic in first.Diagnostics) Console.WriteLine("DIAGNOSTIC " + diagnostic);
                foreach (GeneratedSourceResult source in first.GeneratedSources.OrderBy(s => s.HintName, StringComparer.Ordinal))
                {
                    Console.WriteLine("=== SOURCE " + source.HintName);
                    Console.WriteLine(source.SourceText.ToString().Replace("\r\n", "\n"));
                    Console.WriteLine("=== END");
                }

                // An edit to another file, which has nothing to do with the handlers
                CSharpCompilation edited = compilation.ReplaceSyntaxTree(other,
                    CSharpSyntaxTree.ParseText("namespace Probe; public static class Unrelated { public static int Value => 2; }", parse, "Unrelated.cs"));
                driver = driver.RunGenerators(edited);
                GeneratorRunResult second = driver.GetRunResult().Results[0];
                foreach (KeyValuePair<string, System.Collections.Immutable.ImmutableArray<IncrementalGeneratorRunStep>> step in second.TrackedSteps.OrderBy(s => s.Key, StringComparer.Ordinal))
                {
                    foreach (IncrementalGeneratorRunStep run in step.Value)
                    {
                        foreach ((object _, IncrementalStepRunReason reason) in run.Outputs) Console.WriteLine("STEP " + step.Key + " " + reason);
                    }
                }
                return 0;
            }
        }
        """;

    [Fact]
    public async Task The_generator_reuses_its_work_after_an_unrelated_edit_and_its_source_matches_the_snapshot()
    {
        string output = await RunGeneratorDriverAsync(SnapshotSource);

        // The steps that read the handlers and build the output are cached or give an equal value: nothing is rebuilt
        string[] steps = [.. output.Split('\n').Where(static l => l.StartsWith("STEP ", StringComparison.Ordinal))];
        Assert.True(steps.Length > 0, "The driver printed no steps. Its output:\n" + output);
        Assert.Contains(steps, static s => s.StartsWith("STEP SdnCandidates ", StringComparison.Ordinal));
        Assert.Contains(steps, static s => s.StartsWith("STEP SdnOutput ", StringComparison.Ordinal));
        Assert.All(steps.Where(static s => s.StartsWith("STEP Sdn", StringComparison.Ordinal)),
            static s => Assert.True(s.EndsWith(" Cached", StringComparison.Ordinal) || s.EndsWith(" Unchanged", StringComparison.Ordinal), s));

        Assert.DoesNotContain("DIAGNOSTIC", output, StringComparison.Ordinal);
        int start = output.IndexOf("=== SOURCE ", StringComparison.Ordinal);
        int end = output.LastIndexOf("=== END", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, output);
        Assert.Equal(Snapshot.Replace("\r\n", "\n", StringComparison.Ordinal), output[start..(end + "=== END".Length)]);
    }

    /// <summary>What the generator makes of <see cref="SnapshotSource"/>. A change here is a change to every app's generated code.</summary>
    private const string Snapshot = """
=== SOURCE Probe_SimpleDiscordNet_GeneratedManifest.g.cs
// <auto-generated/>
#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
namespace SimpleDiscordNet.Generated
{
    internal sealed class __GeneratedManifest : global::SimpleDiscordNet.Commands.IGeneratedManifest
    {
        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static global::SimpleDiscordNet.Models.InteractionOption? FindOption(global::System.Collections.Generic.IReadOnlyList<global::SimpleDiscordNet.Models.InteractionOption> options, string name)
        {
            foreach (var opt in options)
            {
                if (opt.Name == name) return opt;
            }
            return null;
        }

        public global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler> Ungrouped { get; } = new global::System.Collections.Generic.Dictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>(global::System.StringComparer.Ordinal)
        {
            ["ping"] = new global::SimpleDiscordNet.Commands.CommandHandler(HasContext: false, AutoDefer: true, DeferEphemeral: false, Invoke: static async (ctx, ct) => { var _res = global::Probe.Snap.Ping(); if (_res is not null) await ctx.RespondAsync(_res, ct: ct).ConfigureAwait(false); }) { Owner = typeof(__GeneratedModuleInitializer).Assembly },
        };
        public global::System.Collections.Generic.IReadOnlyDictionary<(global::SimpleDiscordNet.Commands.MenuCommandType Type, string Name), global::SimpleDiscordNet.Commands.CommandHandler> Menus { get; } = new global::System.Collections.Generic.Dictionary<(global::SimpleDiscordNet.Commands.MenuCommandType Type, string Name), global::SimpleDiscordNet.Commands.CommandHandler>()
        {
        };
        public global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>> Grouped { get; } = new global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>>(global::System.StringComparer.Ordinal)
        {
        };
        public global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>>> SubGrouped { get; } = new global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>>>(global::System.StringComparer.Ordinal)
        {
        };
        public global::System.Collections.Generic.IReadOnlyList<global::SimpleDiscordNet.Commands.ComponentHandler> Components { get; } = new global::System.Collections.Generic.List<global::SimpleDiscordNet.Commands.ComponentHandler>
        {
        };
        public global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.AutocompleteHandler> AutocompleteHandlers { get; } = new global::System.Collections.Generic.Dictionary<string, global::SimpleDiscordNet.Commands.AutocompleteHandler>(global::System.StringComparer.Ordinal)
        {
        };
        public global::SimpleDiscordNet.Models.ApplicationCommandDefinition[] Definitions { get; } = new global::SimpleDiscordNet.Models.ApplicationCommandDefinition[] {
    new global::SimpleDiscordNet.Models.ApplicationCommandDefinition { name = "ping", type = 1, description = "Replies with pong", options = null, contexts = new int[] { 0 } },
}
;
        public global::System.Collections.Generic.IReadOnlyDictionary<string, string> HelpIndex => s_help;
        private static readonly global::System.Collections.Generic.Dictionary<string, string> s_help = new global::System.Collections.Generic.Dictionary<string, string>(global::System.StringComparer.Ordinal)
        {
            ["/ping"] = "Replies with pong",
        };
        private static readonly global::SimpleDiscordNet.Commands.HelpEntry[] s_helpEntries = new global::SimpleDiscordNet.Commands.HelpEntry[]
        {
            new global::SimpleDiscordNet.Commands.HelpEntry("/ping", "Replies with pong", false, null),
        };
    }
    internal sealed class __GeneratedProvider : global::SimpleDiscordNet.Commands.IGeneratedManifestProvider
    {
        public global::SimpleDiscordNet.Commands.IGeneratedManifest CreateManifest() => new __GeneratedManifest();
    }
    internal static class __GeneratedModuleInitializer
    {
        [global::System.Runtime.CompilerServices.ModuleInitializer]
        public static void Init()
        {
            global::SimpleDiscordNet.Commands.GeneratedRegistry.Register(new __GeneratedProvider());
        }
    }
}

=== END
""";
}
