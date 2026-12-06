using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-11 generator fixes: a [ModalHandler] whose form has no generated helper, and user types that share a simple
/// name with a library entity type. Each case compiles a source with the generator and reads the compiler's output.
/// </summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage11CommandsFixTests
{
    private const string ProbeUsings = """
        using System;
        using System.Threading.Tasks;
        using SimpleDiscordNet;
        using SimpleDiscordNet.Commands;
        using SimpleDiscordNet.Models;
        using SimpleDiscordNet.Entities;

        """;

    private static string[] Errors(string[] output) => [.. output.Where(static l => l.Contains(": error", StringComparison.Ordinal))];

    private static bool IsError(string line, string id) => line.Contains($"error {id}", StringComparison.Ordinal);

    private static void AssertNoGeneratedFileError(string[] output)
        => Assert.DoesNotContain(output, static l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));

    // ----- E-1: a handler whose form has no generated helper is an SDN error, not CS0103 in the generated file -----

    [Fact]
    public async Task A_handler_whose_form_is_in_another_assembly_is_SDN037()
    {
        string[] output = await Stage2CommandsFixTests.WithLibraryAsync(ProbeUsings + """
            namespace Lib { [Modal("t")] public sealed class Form { [ModalText("a")] public string A { get; set; } = ""; } }
            """, library => Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            namespace App { public static class H { [ModalHandler] public static Task On(InteractionContext ctx, Lib.Form form) => Task.CompletedTask; } }
            """, library));

        string[] errors = Errors(output);
        Assert.True(errors.Length == 1 && IsError(errors[0], "SDN037") && errors[0].Contains("'Lib.Form'", StringComparison.Ordinal) && errors[0].Contains("H.On", StringComparison.Ordinal),
            "Expected exactly one SDN037 for Lib.Form and H.On, got:\n" + string.Join("\n", output));
        AssertNoGeneratedFileError(output);
        Assert.DoesNotContain(output, static l => l.Contains("CS0103", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_handler_whose_form_this_assembly_refused_is_SDN037_besides_the_forms_own_error()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            namespace Probe2
            {
                [Modal("t2")] public abstract class Abs { [ModalText("a")] public string A { get; set; } = ""; }
                [Modal("t3")] public sealed class NoFields { }
                [Modal("t4")] public sealed class BadField { [ModalText("a")] public static string A { get; set; } = ""; }
                [Modal("t5")] public sealed class NoCtor { private NoCtor() { } [ModalText("a")] public string A { get; set; } = ""; }
                public static class H
                {
                    [ModalHandler] public static Task OnAbs(InteractionContext ctx, Abs form) => Task.CompletedTask;
                    [ModalHandler] public static Task OnNone(InteractionContext ctx, NoFields form) => Task.CompletedTask;
                    [ModalHandler] public static Task OnBad(InteractionContext ctx, BadField form) => Task.CompletedTask;
                    [ModalHandler] public static Task OnCtor(InteractionContext ctx, NoCtor form) => Task.CompletedTask;
                }
            }
            """);

        string[] errors = Errors(output);
        string shown = string.Join("\n", output);
        Assert.Contains(errors, static l => IsError(l, "SDN036") && l.Contains("'Abs'", StringComparison.Ordinal));
        Assert.Contains(errors, static l => IsError(l, "SDN007") && l.Contains("'NoFields'", StringComparison.Ordinal));
        Assert.Contains(errors, static l => IsError(l, "SDN006") && l.Contains("'BadField'", StringComparison.Ordinal));
        Assert.Contains(errors, static l => IsError(l, "SDN008") && l.Contains("'NoCtor'", StringComparison.Ordinal));
        foreach (string method in new[] { "H.OnAbs", "H.OnNone", "H.OnBad", "H.OnCtor" })
            Assert.True(errors.Count(l => IsError(l, "SDN037") && l.Contains($".{method}'", StringComparison.Ordinal)) == 1, $"No single SDN037 for {method}:\n{shown}");
        // The four forms' errors and the four handlers' errors, and nothing else
        Assert.True(errors.Length == 8, $"Expected 8 errors, got {errors.Length}:\n{shown}");
        AssertNoGeneratedFileError(output);
        Assert.DoesNotContain(output, static l => l.Contains("CS0103", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_handler_whose_form_is_accepted_is_not_reported()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            namespace Probe3
            {
                [Modal("t")] public sealed class Fine { [ModalText("a")] public string A { get; set; } = ""; }
                public static class Holder { [Modal("t2")] internal sealed class Nested { [ModalText("a")] public string A { get; set; } = ""; } }
                public static class H
                {
                    [ModalHandler] public static Task On(InteractionContext ctx, Fine form) => Task.CompletedTask;
                    [ModalHandler] internal static Task OnNested(InteractionContext ctx, Holder.Nested form) => Task.CompletedTask;
                }
            }
            """);

        Assert.Empty(Errors(output));
    }

    // ----- E-2: a user type with a library entity's simple name is not that entity -----

    [Fact]
    public async Task User_types_named_like_library_entities_are_unsupported_options_not_errors_in_generated_code()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            namespace Mine
            {
                public sealed class DiscordUser { }
                public sealed class DiscordMember { }
                public sealed class DiscordChannel { }
                public sealed class DiscordRole { }
                public sealed class Attachment { }
            }
            namespace Probe4
            {
                public static class C
                {
                    [SlashCommand("u", "d")] public static Task U(InteractionContext ctx, Mine.DiscordUser x) => Task.CompletedTask;
                    [SlashCommand("m", "d")] public static Task M(InteractionContext ctx, Mine.DiscordMember x) => Task.CompletedTask;
                    [SlashCommand("c", "d")] public static Task Ch(InteractionContext ctx, Mine.DiscordChannel x) => Task.CompletedTask;
                    [SlashCommand("r", "d")] public static Task R(InteractionContext ctx, Mine.DiscordRole x) => Task.CompletedTask;
                    [SlashCommand("a", "d")] public static Task A(InteractionContext ctx, Mine.Attachment? x) => Task.CompletedTask;
                }
            }
            """);

        string[] errors = Errors(output);
        string shown = string.Join("\n", output);
        foreach (string method in new[] { "C.U", "C.M", "C.Ch", "C.R", "C.A" })
            Assert.True(errors.Count(l => IsError(l, "SDN004") && l.Contains($".{method}'", StringComparison.Ordinal)) == 1, $"No single SDN004 for {method}:\n{shown}");
        // The message names the type with its namespace, so it can't be mistaken for the library's
        Assert.Contains(errors, static l => l.Contains("Mine.DiscordUser", StringComparison.Ordinal));
        Assert.Contains(errors, static l => l.Contains("Mine.Attachment", StringComparison.Ordinal));
        Assert.True(errors.Length == 5, $"Expected 5 errors, got {errors.Length}:\n{shown}");
        AssertNoGeneratedFileError(output);
    }

    [Fact]
    public async Task The_library_entity_types_are_still_supported_options()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            namespace Probe5
            {
                public static class C
                {
                    [SlashCommand("u", "d")] public static Task U(InteractionContext ctx, DiscordUser x, DiscordUser? y = null) => Task.CompletedTask;
                    [SlashCommand("m", "d")] public static Task M(InteractionContext ctx, DiscordMember x) => Task.CompletedTask;
                    [SlashCommand("c", "d")] public static Task Ch(InteractionContext ctx, DiscordChannel x) => Task.CompletedTask;
                    [SlashCommand("r", "d")] public static Task R(InteractionContext ctx, DiscordRole x) => Task.CompletedTask;
                    [SlashCommand("a", "d")] public static Task A(InteractionContext ctx, Attachment x, Attachment? y = null) => Task.CompletedTask;
                    [SlashCommand("f", "d")] public static Task F(InteractionContext ctx, SimpleDiscordNet.Entities.DiscordUser x) => Task.CompletedTask;
                }
            }
            """);

        Assert.Empty(Errors(output));
    }

    [Fact]
    public async Task A_user_attachment_type_in_a_modal_file_field_is_SDN006_and_the_library_one_still_works()
    {
        string[] bad = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            namespace Mine { public sealed class Attachment { } }
            namespace Probe6
            {
                [Modal("t")] public sealed class One { [ModalFile("f")] public Mine.Attachment? Up { get; set; } }
                [Modal("t2")] public sealed class Many { [ModalFile("f")] public Mine.Attachment[] Up { get; set; } = []; }
            }
            """);

        string[] errors = Errors(bad);
        Assert.Contains(errors, static l => IsError(l, "SDN006") && l.Contains("'One'", StringComparison.Ordinal));
        Assert.Contains(errors, static l => IsError(l, "SDN006") && l.Contains("'Many'", StringComparison.Ordinal));
        Assert.True(errors.Length == 2, $"Expected 2 errors, got {errors.Length}:\n{string.Join("\n", bad)}");
        AssertNoGeneratedFileError(bad);

        string[] good = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            namespace Probe7
            {
                [Modal("t")] public sealed class One { [ModalFile("f")] public Attachment? Up { get; set; } }
                [Modal("t2")] public sealed class Many { [ModalFile("f")] public Attachment[] Up { get; set; } = []; }
                [Modal("t3")] public sealed class Req { [ModalFile("f")] public SimpleDiscordNet.Entities.Attachment Up { get; set; } = null!; }
            }
            """);
        Assert.Empty(Errors(good));
    }
}
