using Xunit;

namespace SimpleDiscordNet.Tests;

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage10CommandsFixTests
{
    private const string ProbeUsings = """
        using System;
        using System.Threading.Tasks;
        using SimpleDiscordNet;
        using SimpleDiscordNet.Commands;
        using SimpleDiscordNet.Models;
        using SimpleDiscordNet.Entities;
        namespace Probe;

        """;

    private static bool IsError(string line, string id) => line.Contains($"error {id}", StringComparison.Ordinal);

    private static string[] Errors(string[] output) => [.. output.Where(static l => l.Contains(": error", StringComparison.Ordinal))];

    private static void AssertOnly(string[] output, string id, string form)
    {
        string[] errors = Errors(output);
        Assert.True(errors.Length == 1 && IsError(errors[0], id) && errors[0].Contains($"'{form}'", StringComparison.Ordinal),
            $"Expected exactly one {id} for '{form}', got:\n{string.Join("\n", output)}");
        // Nothing from the compiler about the generated file
        Assert.DoesNotContain(output, static l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));
    }

    // ----- E-1: SDN006 for a getter is decided by the field kind, not by a search of the generated text -----

    [Fact]
    public async Task A_placeholder_that_looks_like_a_property_read_does_not_make_a_private_getter_an_error()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            [Modal("t")]
            public sealed class Ph
            {
                [ModalSelect("a", "x", "y", Placeholder = "type initial?.x here")] public string A { private get; set; } = "";
            }

            [Modal("t2")]
            public sealed class PhRadio
            {
                [ModalRadio("b", "x", "y")] public string B { private get; set; } = "";
            }
            """);

        Assert.Empty(Errors(output));
    }

    [Fact]
    public async Task A_private_getter_is_still_an_error_for_the_fields_that_read_it()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            [Modal("t")] public sealed class TextForm { [ModalText("a", Placeholder = "initial?.A")] public string A { private get; set; } = ""; }
            [Modal("t2")] public sealed class BoxForm { [ModalCheckbox("b")] public bool B { private get; set; } }
            """);

        Assert.Equal(2, Errors(output).Count(static l => IsError(l, "SDN006")));
        Assert.Contains(output, static l => IsError(l, "SDN006") && l.Contains("'TextForm'", StringComparison.Ordinal));
        Assert.Contains(output, static l => IsError(l, "SDN006") && l.Contains("'BoxForm'", StringComparison.Ordinal));
        Assert.Equal(2, Errors(output).Length);
    }

    // ----- E-2: a form class generated code can't use is SDN036 (or SDN006/SDN008), not errors in the generated file -----

    [Fact]
    public async Task A_private_nested_form_is_SDN036()
        => AssertOnly(await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            public static class Holder
            {
                [Modal("t")] private sealed class Hidden { [ModalText("a")] public string A { get; set; } = ""; }
            }
            """), "SDN036", "Hidden");

    [Fact]
    public async Task A_form_in_a_private_class_is_SDN036()
        => AssertOnly(await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            public static class Holder
            {
                private static class Inner
                {
                    [Modal("t")] public sealed class Deep { [ModalText("a")] public string A { get; set; } = ""; }
                }
            }
            """), "SDN036", "Deep");

    [Fact]
    public async Task An_abstract_form_is_SDN036()
        => AssertOnly(await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            [Modal("t")] public abstract class Abs { [ModalText("a")] public string A { get; set; } = ""; }
            """), "SDN036", "Abs");

    [Fact]
    public async Task A_generic_form_is_SDN036()
        => AssertOnly(await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            [Modal("t")] public class Gen<T> { [ModalText("a")] public string A { get; set; } = ""; }
            """), "SDN036", "Gen");

    [Fact]
    public async Task A_file_local_form_is_SDN036()
        => AssertOnly(await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            [Modal("t")] file class Fl { [ModalText("a")] public string A { get; set; } = ""; }
            """), "SDN036", "Fl");

    [Fact]
    public async Task A_form_whose_only_parameterless_constructor_is_out_of_reach_is_SDN008()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            [Modal("t")] public class ProtCtor { protected ProtCtor() { } [ModalText("a")] public string A { get; set; } = ""; }
            [Modal("t2")] public class PrivProtCtor { private protected PrivProtCtor() { } [ModalText("a")] public string A { get; set; } = ""; }
            [Modal("t3")] public class PrivCtor { private PrivCtor() { } [ModalText("a")] public string A { get; set; } = ""; }
            [Modal("t4")] public class ArgCtor { public ArgCtor(int x) { } [ModalText("a")] public string A { get; set; } = ""; }
            // These two can be created: an internal and a protected internal constructor are in reach
            [Modal("t5")] public class IntCtor { internal IntCtor() { } [ModalText("a")] public string A { get; set; } = ""; }
            [Modal("t6")] public class ProtIntCtor { protected internal ProtIntCtor() { } [ModalText("a")] public string A { get; set; } = ""; }
            """);

        string[] errors = Errors(output);
        Assert.Equal(4, errors.Length);
        foreach (string form in new[] { "ProtCtor", "PrivProtCtor", "PrivCtor", "ArgCtor" })
            Assert.Contains(errors, l => IsError(l, "SDN008") && l.Contains($"'{form}'", StringComparison.Ordinal));
        Assert.DoesNotContain(output, static l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_required_member_that_is_not_a_modal_field_is_SDN036_unless_the_constructor_sets_it()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            [Modal("t")] public class Req { [ModalText("a")] public string A { get; set; } = ""; public required string Other { get; set; } }
            [Modal("t2")] public class ReqField { [ModalText("a")] public string A { get; set; } = ""; public required string Raw; }
            public class ReqBase { public required string FromBase { get; set; } }
            [Modal("t3")] public class ReqDerived : ReqBase { [ModalText("a")] public string A { get; set; } = ""; }
            // A required member that is a modal field is set by the generated code; a constructor that sets the rest is fine
            [Modal("t4")] public class ReqField2 { [ModalText("a")] public required string A { get; set; } }
            [Modal("t5")] public class ReqSets
            {
                [System.Diagnostics.CodeAnalysis.SetsRequiredMembers] public ReqSets() { Other = ""; }
                [ModalText("a")] public string A { get; set; } = "";
                public required string Other { get; set; }
            }
            """);

        string[] errors = Errors(output);
        Assert.Equal(3, errors.Length);
        foreach (string form in new[] { "Req", "ReqField", "ReqDerived" })
            Assert.Contains(errors, l => IsError(l, "SDN036") && l.Contains($"'{form}'", StringComparison.Ordinal));
        Assert.Contains(errors, l => l.Contains("'Other'", StringComparison.Ordinal));
        Assert.DoesNotContain(output, static l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_static_property_with_a_field_attribute_is_SDN006()
        => AssertOnly(await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            [Modal("t")] public class St { [ModalText("a")] public static string A { get; set; } = ""; }
            """), "SDN006", "St");

    [Fact]
    public async Task Forms_that_generated_code_can_use_still_compile_without_a_diagnostic()
    {
        string[] output = await Stage2CommandsFixTests.CompileWithGeneratorAsync(ProbeUsings + """
            public static class Holder
            {
                [Modal("t1")] public sealed class Nested { [ModalText("a")] public string A { get; set; } = ""; }
                [Modal("t2")] internal sealed class InternalNested { [ModalText("a")] public string A { get; set; } = ""; }
                [Modal("t3")] protected internal sealed class ProtInternalNested { [ModalText("a")] public string A { get; set; } = ""; }
            }
            [Modal("t4")] internal sealed class InternalForm { [ModalText("a")] public string A { get; set; } = ""; }
            [Modal("t5")] public partial class Split { [ModalText("a")] public string A { get; set; } = ""; }
            public partial class Split { }
            """);

        Assert.Empty(Errors(output));
    }
}
