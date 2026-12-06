using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Round-4 fixes for commands and the generator, each checked without waiting on real time.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage4CommandsFixTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public Stage4CommandsFixTests() => CommandChecks.ResetForTests();

    public void Dispose() => CommandChecks.ResetForTests();

    private static InteractionCreateEvent Event(InteractionType type, ApplicationCommandData data, ulong user = 55) => new()
    {
        Id = "1",
        Token = "t",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = type,
        Author = new Author { Id = user, Username = "sam" },
        Data = data
    };

    // ----- Team members who haven't accepted the invitation don't own the app -----

    private static async Task<string?> OwnerCheckAsync(string applicationJson, ulong user)
    {
        using Stage3Rest rest = new();
        rest.Handler.Respond = (_, _) => Task.FromResult(Stage3Http.Ok(applicationJson));
        return await CommandChecks.RequireOwner()(new InteractionContext(rest.Rest, Event(InteractionType.ApplicationCommand, new ApplicationCommandData { Name = "x" }, user)), Ct);
    }

    [Fact]
    public async Task A_team_member_who_was_only_invited_is_not_an_owner()
    {
        // Discord's Team Member Object: membership_state INVITED = 1, ACCEPTED = 2
        const string team = """{"id":"2","owner":{"id":"1"},"team":{"owner_user_id":"70","members":[{"membership_state":1,"role":"admin","user":{"id":"57"}},{"membership_state":2,"role":"admin","user":{"id":"58"}}]}}""";

        Assert.NotNull(await OwnerCheckAsync(team, 57));
        Assert.Null(await OwnerCheckAsync(team, 58));
        Assert.Null(await OwnerCheckAsync(team, 70)); // the team's owner
    }

    [Fact]
    public async Task A_team_member_without_a_membership_state_is_not_trusted()
    {
        const string team = """{"id":"2","owner":{"id":"1"},"team":{"owner_user_id":"70","members":[{"role":"admin","user":{"id":"57"}}]}}""";

        Assert.NotNull(await OwnerCheckAsync(team, 57));
    }

    // ----- An autocomplete method's own cooldown isn't used up by typing -----

    [Fact]
    public async Task A_cooldown_among_the_autocomplete_handlers_own_checks_isnt_used_up_by_typing()
    {
        RuntimeCommands runtime = new();
        int calls = 0;
        using IDisposable command = runtime.MapCommand(0, "stage4-ac", new CommandHandler(true, false, false, (_, _) => ValueTask.CompletedTask));
        using IDisposable suggestions = runtime.MapAutocomplete(0, "stage4-ac", "q", new AutocompleteHandler(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult<IEnumerable<CommandChoice>>([CommandChoice.Create("A", "a")]);
            },
            [CommandChecks.Cooldown("stage4-ac-key", 60, CooldownScope.User)]));
        NativeLogger logger = new(LogLevel.Critical);
        AutocompleteService service = new(logger, runtime, new SlashCommandService(logger, runtime: runtime));
        using Stage3Rest rest = new();
        ApplicationCommandData data = new()
        {
            Name = "stage4-ac",
            Type = 1,
            Options = [new InteractionOption { Name = "q", String = "h", Focused = true }]
        };

        for (int i = 0; i < 3; i++) await service.HandleAsync(Event(InteractionType.ApplicationCommandAutocomplete, data), rest.Rest, Ct);

        Assert.Equal(3, calls);
    }

    // ----- Generated code for names that are C# keywords, and for types whose names sanitize alike -----

    [Fact]
    public async Task Keyword_names_and_look_alike_type_names_generate_code_that_compiles()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync("""
            using System;
            using System.Threading.Tasks;
            using SimpleDiscordNet.Commands;

            // "Probe.A.B_C.E" and "Probe.A_B.C.E" are two types that sanitize to the same identifier
            namespace Probe.A.B_C
            {
                public class E
                {
                    [SlashCommand("s4-two", "d")] public Task TwoAsync(InteractionContext ctx) => Task.CompletedTask;
                }
            }

            namespace Probe.A_B.C
            {
                public class E
                {
                    [SlashCommand("s4-three", "d")] public Task ThreeAsync(InteractionContext ctx) => Task.CompletedTask;
                }
            }

            namespace Probe.Keywords
            {
                public enum Kind { @default, @event, Plain }

                [Modal("Keyword form")]
                public partial class KeywordForm
                {
                    [ModalText("Class")] public string @class { get; set; } = "";
                    [ModalCheckbox("Event")] public bool @event { get; set; }
                }

                public class Handlers
                {
                    [SlashCommand("s4-kind", "d")] public Task KindAsync(InteractionContext ctx, Kind kind = Kind.Plain) => Task.CompletedTask;
                }
            }
            """);

        Assert.True(!output.Any(static l => l.Contains(": error", StringComparison.Ordinal)), string.Join(Environment.NewLine, output.Where(static l => l.Contains(": error", StringComparison.Ordinal))));
    }
}
