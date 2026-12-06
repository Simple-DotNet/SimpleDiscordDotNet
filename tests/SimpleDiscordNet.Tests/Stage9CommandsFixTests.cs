using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage9CommandsFixTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private const string ProbeUsings = """
        using System;
        using System.Threading.Tasks;
        using SimpleDiscordNet;
        using SimpleDiscordNet.Commands;
        using SimpleDiscordNet.Models;
        namespace Probe;

        """;

    public Stage9CommandsFixTests()
    {
        CommandChecks.ResetForTests();
    }

    public void Dispose()
    {
        CommandChecks.ResetForTests();
    }

    private static InteractionCreateEvent Event(string name = "x") => new()
    {
        Id = "1",
        Token = "t",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = InteractionType.ApplicationCommand,
        Author = new Author { Id = 55, Username = "sam" },
        Data = new ApplicationCommandData { Name = name, Type = 1 }
    };

    private static void AssertReported(string[] output, string id, string text)
        => Assert.True(output.Any(l => l.Contains($"error {id}", StringComparison.Ordinal) && l.Contains(text, StringComparison.Ordinal)),
            $"No {id} with \"{text}\" in:\n{string.Join("\n", output)}");

    // ----- E-1: a modal property the generated code can't set (or read) is SDN006 -----

    [Fact]
    public async Task A_modal_property_with_a_setter_or_getter_the_generated_code_cannot_call_is_SDN006_and_the_others_compile()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            [Modal("Private set")]
            public sealed class PrivateSetForm { [ModalText("Name")] public string Name { get; private set; } = ""; }

            [Modal("Protected set")]
            public class ProtectedSetForm { [ModalText("Name")] public string Name { get; protected set; } = ""; }

            [Modal("Private protected set")]
            public class PrivateProtectedSetForm { [ModalText("Name")] public string Name { get; private protected set; } = ""; }

            [Modal("Private property")]
            public sealed class PrivatePropertyForm { [ModalText("Name")] private string Name { get; set; } = ""; }

            [Modal("No getter")]
            public sealed class SetOnlyTextForm { [ModalText("Name")] public string Name { set { } } }

            [Modal("Private getter on text")]
            public sealed class PrivateGetTextForm { [ModalText("Name")] public string Name { private get; set; } = ""; }

            [Modal("Private getter on a checkbox")]
            public sealed class PrivateGetCheckboxForm { [ModalCheckbox("Ok")] public bool Ok { private get; set; } }

            [Modal("Public")]
            public sealed class PublicSetForm { [ModalText("Name")] public string Name { get; set; } = ""; }

            [Modal("Internal set")]
            public sealed class InternalSetForm { [ModalText("Name")] public string Name { get; internal set; } = ""; }

            [Modal("Protected internal set")]
            public class ProtectedInternalSetForm { [ModalText("Name")] public string Name { get; protected internal set; } = ""; }

            [Modal("Init only")]
            public sealed class InitOnlyForm { [ModalText("Name")] public string Name { get; init; } = ""; }

            [Modal("Private getter on a select, which is not read")]
            public sealed class PrivateGetSelectForm { [ModalSelect("Area", "A:a", "B:b")] public string Area { private get; set; } = ""; }
            """);

        foreach (string bad in new[] { "PrivateSetForm", "ProtectedSetForm", "PrivateProtectedSetForm", "PrivatePropertyForm", "SetOnlyTextForm", "PrivateGetTextForm", "PrivateGetCheckboxForm" })
            AssertReported(output, "SDN006", $"'{bad}'");
        Assert.Equal(7, output.Count(static l => l.Contains("SDN006", StringComparison.Ordinal)));

        // The forms with a reachable setter (and getter where it is read) give no error, and nothing in the generated file breaks
        Assert.DoesNotContain(output, static l => l.Contains(": error", StringComparison.Ordinal) && !l.Contains("SDN006", StringComparison.Ordinal));
    }

    // ----- E-2: a [Cooldown] that never limits -----

    [Fact]
    public async Task A_negative_cooldown_is_a_compile_error_and_zero_is_not()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            public static class Cool
            {
                [SlashCommand("probe-neg1", "x")] [Cooldown(-1)] public static void MinusOne() { }
                [SlashCommand("probe-neghalf", "x")] [Cooldown(-0.5)] public static void MinusHalf() { }
                [SlashCommand("probe-zero", "x")] [Cooldown(0)] public static void Zero() { }
                [SlashCommand("probe-ok", "x")] [Cooldown(30)] public static void Fine() { }
            }

            [Cooldown(-2)]
            public static class CoolClass
            {
                [SlashCommand("probe-cls", "x")] public static void Run() { }
            }
            """);

        foreach (string shown in new[] { "Cool.MinusOne", "Cool.MinusHalf", "CoolClass.Run" })
            AssertReported(output, "SDN034", $"'{shown}'");
        Assert.Equal(3, output.Count(static l => l.Contains("SDN034", StringComparison.Ordinal)));
        Assert.DoesNotContain(output, static l => l.Contains(": error", StringComparison.Ordinal) && !l.Contains("SDN034", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-1d)]
    [InlineData(-0.5d)]
    [InlineData(-1e-9d)]
    public void A_cooldown_made_in_code_refuses_negative_seconds(double seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CommandChecks.Cooldown("stage9-negative", seconds, CooldownScope.User));
    }

    [Fact]
    public async Task A_cooldown_of_zero_seconds_is_accepted_and_does_not_limit()
    {
        using RestFixture rest = new();
        CommandCheck check = CommandChecks.Cooldown("stage9-zero", 0, CooldownScope.User);

        Assert.Null(await check(new InteractionContext(rest.Rest, Event()), Ct));
        Assert.Null(await check(new InteractionContext(rest.Rest, Event()), Ct));
    }

    // ----- E-3: text from outside is scrubbed before it is logged -----

    private const string Forged = "vote:\r\n[Critical] forged line\u202E\u2028end";

    private static void AssertOneCleanLine(List<string> logs, string expectedFragment)
    {
        string[] lines = [.. logs.Where(l => l.Contains("vote:", StringComparison.Ordinal))];
        string line = Assert.Single(lines);
        Assert.Contains(expectedFragment, line, StringComparison.Ordinal);
        Assert.DoesNotContain(line, static c => c is '\r' or '\n' or '\u202E' or '\u2028');
    }

    private static InteractionCreateEvent Click() => Event() with
    {
        Type = InteractionType.MessageComponent,
        Data = null,
        Component = new MessageComponentData { CustomId = Forged, ComponentType = 2 }
    };

    [Fact]
    public async Task A_custom_ID_with_line_breaks_is_logged_on_one_line_when_no_handler_is_found()
    {
        using RestFixture rest = new();
        List<string> logs = [];
        NativeLogger logger = new(LogLevel.Trace);
        logger.Logged += (_, message) => logs.Add(message.Message);

        await new ComponentService(logger).HandleAsync(Click(), rest.Rest, Ct);

        AssertOneCleanLine(logs, "No generated component handler found for custom_id 'vote:");
    }

    [Fact]
    public async Task A_custom_ID_with_line_breaks_is_logged_on_one_line_when_its_handler_fails()
    {
        using RestFixture rest = new();
        List<string> logs = [];
        NativeLogger logger = new(LogLevel.Trace);
        logger.Logged += (_, message) => logs.Add(message.Message);
        ComponentService service = new(logger);
        // A prefix handler takes any ID that starts with its text, so the rest of the ID is the caller's choice
        service.RegisterGenerated(new ComponentHandler("vote:", true, true, false, false, static (_, _) => throw new InvalidOperationException("boom")));

        await service.HandleAsync(Click(), rest.Rest, Ct);

        AssertOneCleanLine(logs, "Error executing component handler for 'vote:");
    }

    [Fact]
    public async Task A_command_name_with_line_breaks_is_logged_on_one_line_when_no_handler_is_found()
    {
        using RestFixture rest = new();
        List<string> logs = [];
        NativeLogger logger = new(LogLevel.Trace);
        logger.Logged += (_, message) => logs.Add(message.Message);

        await new SlashCommandService(logger).HandleAsync(Event(Forged), rest.Rest, Ct);

        AssertOneCleanLine(logs, "No generated handler found for command 'vote:");
    }

    [Fact]
    public async Task An_autocomplete_key_with_line_breaks_is_logged_on_one_line_when_no_handler_is_found()
    {
        using RestFixture rest = new();
        List<string> logs = [];
        NativeLogger logger = new(LogLevel.Trace);
        logger.Logged += (_, message) => logs.Add(message.Message);
        AutocompleteService service = new(logger, null, new SlashCommandService(logger));
        InteractionCreateEvent typing = Event(Forged) with
        {
            Type = InteractionType.ApplicationCommandAutocomplete,
            Data = new ApplicationCommandData
            {
                Name = Forged,
                Type = 1,
                Options = [new InteractionOption { Name = "q", String = "h", Focused = true }]
            }
        };

        await service.HandleAsync(typing, rest.Rest, Ct);

        AssertOneCleanLine(logs, "No autocomplete handler found for 'vote:");
    }
}
