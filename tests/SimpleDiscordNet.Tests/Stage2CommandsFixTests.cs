using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Primitives;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A group whose subcommands ask for different permissions, with KickMembers in common.</summary>
[SlashCommandGroup("stage2mod", "Moderation")]
public static class Stage2ModGroup
{
    public static string? Ran { get; set; }

    [NoDefer]
    [RequirePermissions(PermissionFlags.ManageMessages | PermissionFlags.KickMembers)]
    [SlashCommand("tidy", "Delete messages")]
    public static void Tidy() => Ran = "tidy";

    [NoDefer]
    [RequirePermissions(PermissionFlags.BanMembers | PermissionFlags.KickMembers)]
    [SlashCommand("ban", "Ban a member")]
    public static void Ban() => Ran = "ban";
}

/// <summary>A group where one subcommand asks for nothing, so the group asks for nothing.</summary>
[SlashCommandGroup("stage2mixed", "Mixed")]
public static class Stage2MixedGroup
{
    [RequirePermissions(PermissionFlags.BanMembers)]
    [SlashCommand("strict", "Asks for BanMembers")]
    public static void Strict() { }

    [SlashCommand("open", "Asks for nothing")]
    public static void Open() { }
}

/// <summary>A slash command, a user menu and a message menu with one name; and a plain command with a permission.</summary>
public static class Stage2SameName
{
    public static string? Last { get; set; }

    [NoDefer]
    [SlashCommand("stage2-info", "Slash")]
    public static void Slash() => Last = "slash";

    [NoDefer]
    [UserContextMenu("stage2-info")]
    public static void UserMenu() => Last = "user";

    [NoDefer]
    [MessageContextMenu("stage2-info")]
    public static void MessageMenu() => Last = "message";

    [NoDefer]
    [RequirePermissions(PermissionFlags.BanMembers)]
    [SlashCommand("stage2-plainban", "Ban")]
    public static void PlainBan() => Last = "plainban";
}

/// <summary>Choices whose labels hold a comma and a colon.</summary>
public static class Stage2Choices
{
    [SlashCommand("stage2-choices", "Choices")]
    public static void Pick(
        [CommandChoice("Yes, delete it", "yes")][CommandChoice("Ratio 16:9", "wide:screen")] string answer,
        [CommandChoice("1,000", 1000)][CommandChoice("a:b", 2)] long amount) { }
}

/// <summary>An owner-only command with an option whose suggestions are mapped while running.</summary>
public static class Stage2OwnerSuggestions
{
    [RequireOwner]
    [SlashCommand("stage2-ac", "Owner only")]
    public static void Ac([CommandOption("q", "Query", Autocomplete = true)] string q) { }

    [ServerList("stage2-list")]
    [SlashCommand("stage2-listed", "Listed")]
    public static void Listed() { }
}

/// <summary>Thrown by test handlers, so only these tests' errors skip the app's [OnCommandError] handler.</summary>
public sealed class Stage2Failure : Exception;

[Collection(nameof(StaticEventsCollection))]
public sealed class Stage2CommandsFixTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private readonly ManualClock _time = new();

    private static IGeneratedManifest Manifest => GeneratedRegistry.Providers
        .Where(p => p.GetType().Assembly == typeof(Stage2CommandsFixTests).Assembly)
        .Select(p => p.CreateManifest())
        .Single();

    public Stage2CommandsFixTests()
    {
        CommandChecks.ResetForTests();
        CommandChecks.Time = _time;
    }

    public void Dispose()
    {
        CommandChecks.Time = TimeProvider.System;
        InteractionContext.InteractiveTime = TimeProvider.System;
        CommandChecks.ResetForTests();
    }

    private static DiscordMember Member(ulong user, ulong permissions, params ulong[] roles) => new()
    {
        User = new DiscordUser { Id = user, Username = "sam" },
        Permissions = permissions,
        Roles = roles
    };

    private static InteractionCreateEvent Command(ApplicationCommandData data, DiscordMember? member = null, ulong user = 55) => new()
    {
        Id = "1",
        Token = "t",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = InteractionType.ApplicationCommand,
        Author = new Author { Id = user, Username = "sam" },
        Member = member,
        Data = data
    };

    private static RestFixture Owner(ulong owner)
    {
        RestFixture rest = new();
        rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"2\",\"owner\":{\"id\":\"" + owner.ToString(CultureInfo.InvariantCulture) + "\"}}") };
        return rest;
    }

    private static string Permissions(PermissionFlags flags) => ((ulong)flags).ToString(CultureInfo.InvariantCulture);

    /// <summary>The bodies sent to Discord, in order, with the route each went to.</summary>
    private static List<(string Path, JsonElement Body)> Sent(RestFixture rest, List<string> bodies)
        => [.. rest.Handler.Requests.Select((r, i) => (r.RequestUri!.AbsolutePath, Json.Parse(bodies[i])))];

    /// <summary>Records every request body as it is sent, since the stub keeps only the last one.</summary>
    private static List<string> RecordBodies(RestFixture rest)
    {
        List<string> bodies = [];
        rest.Handler.Respond = _ =>
        {
            bodies.Add(rest.Handler.LastBody ?? "null");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"500\",\"channel_id\":\"4\"}") };
        };
        return bodies;
    }

    // ----- E-F1 / S4-F1: a group's permissions -----

    [Fact]
    public void A_groups_top_level_asks_for_the_permissions_all_its_subcommands_share_and_options_carry_none()
    {
        ApplicationCommandDefinition mod = Manifest.Definitions.Single(d => d.name == "stage2mod");
        Assert.Equal(Permissions(PermissionFlags.KickMembers), mod.default_member_permissions);
        Assert.All(mod.options!, o => Assert.Null(o.default_member_permissions));

        ApplicationCommandDefinition mixed = Manifest.Definitions.Single(d => d.name == "stage2mixed");
        Assert.Null(mixed.default_member_permissions);
        Assert.All(mixed.options!, o => Assert.Null(o.default_member_permissions));

        // A plain command keeps its own
        Assert.Equal(Permissions(PermissionFlags.BanMembers), Manifest.Definitions.Single(d => d.name == "stage2-plainban").default_member_permissions);
    }

    [Fact]
    public async Task A_subcommand_runs_only_for_members_with_its_own_permissions()
    {
        SlashCommandService service = new(new NativeLogger(LogLevel.Warning));
        service.RegisterGeneratedManifest(Manifest);
        ApplicationCommandData ban = new() { Name = "stage2mod", Subcommand = "ban", Type = 1 };

        // Discord shows the group to this member (KickMembers), but ban asks for BanMembers too
        using (RestFixture refused = new())
        {
            Stage2ModGroup.Ran = null;
            await service.HandleAsync(Command(ban, Member(55, (ulong)(PermissionFlags.ManageMessages | PermissionFlags.KickMembers))), refused.Rest, Ct);

            Assert.Null(Stage2ModGroup.Ran);
            JsonElement reply = Json.Parse(refused.Handler.LastBody!);
            Assert.Equal(4, reply.GetProperty("type").GetInt32());
            Assert.Equal(64, reply.GetProperty("data").GetProperty("flags").GetInt32());
            Assert.Contains("BanMembers", reply.GetProperty("data").GetProperty("content").GetString());
        }

        using RestFixture allowed = new();
        await service.HandleAsync(Command(ban, Member(55, (ulong)(PermissionFlags.BanMembers | PermissionFlags.KickMembers))), allowed.Rest, Ct);
        Assert.Equal("ban", Stage2ModGroup.Ran);

        Stage2ModGroup.Ran = null;
        await service.HandleAsync(Command(ban, Member(55, (ulong)PermissionFlags.Administrator)), allowed.Rest, Ct);
        Assert.Equal("ban", Stage2ModGroup.Ran);
    }

    [Fact]
    public async Task A_plain_command_with_RequirePermissions_is_checked_when_it_runs_too()
    {
        SlashCommandService service = new(new NativeLogger(LogLevel.Warning));
        service.RegisterGeneratedManifest(Manifest);
        ApplicationCommandData plain = new() { Name = "stage2-plainban", Type = 1 };

        using RestFixture rest = new();
        Stage2SameName.Last = null;
        await service.HandleAsync(Command(plain, Member(55, (ulong)PermissionFlags.KickMembers)), rest.Rest, Ct);
        Assert.Null(Stage2SameName.Last);
        Assert.Contains("BanMembers", Json.Parse(rest.Handler.LastBody!).GetProperty("data").GetProperty("content").GetString());

        await service.HandleAsync(Command(plain, Member(55, (ulong)PermissionFlags.BanMembers)), rest.Rest, Ct);
        Assert.Equal("plainban", Stage2SameName.Last);
    }

    // ----- E-F2: slash and menu commands with one name -----

    [Fact]
    public async Task Slash_user_menu_and_message_menu_with_one_name_each_run_their_own_handler()
    {
        Assert.Equal([1, 2, 3], Manifest.Definitions.Where(d => d.name == "stage2-info").Select(d => d.type).Order());

        SlashCommandService service = new(new NativeLogger(LogLevel.Warning));
        service.RegisterGeneratedManifest(Manifest);
        using RestFixture rest = new();

        await service.HandleAsync(Command(new ApplicationCommandData { Name = "stage2-info", Type = 1 }), rest.Rest, Ct);
        Assert.Equal("slash", Stage2SameName.Last);
        await service.HandleAsync(Command(new ApplicationCommandData { Name = "stage2-info", Type = 2, TargetId = "9" }), rest.Rest, Ct);
        Assert.Equal("user", Stage2SameName.Last);
        await service.HandleAsync(Command(new ApplicationCommandData { Name = "stage2-info", Type = 3, TargetId = "9" }), rest.Rest, Ct);
        Assert.Equal("message", Stage2SameName.Last);
    }

    [Fact]
    public async Task Menus_mapped_while_running_are_kept_apart_by_kind()
    {
        RuntimeCommands runtime = new();
        List<string> calls = [];
        CommandHandler Handler(string name) => new(true, false, false, (_, _) => { calls.Add(name); return ValueTask.CompletedTask; });
        runtime.MapCommand(0, "report", Handler("slash"));
        runtime.MapMenu(0, MenuCommandType.User, "report", Handler("user"));
        using IDisposable message = runtime.MapMenu(0, MenuCommandType.Message, "report", Handler("message"));
        SlashCommandService service = new(new NativeLogger(LogLevel.Warning), runtime: runtime);
        using RestFixture rest = new();

        await service.HandleAsync(Command(new ApplicationCommandData { Name = "report", Type = 3, TargetId = "9" }), rest.Rest, Ct);
        await service.HandleAsync(Command(new ApplicationCommandData { Name = "report", Type = 2, TargetId = "9" }), rest.Rest, Ct);
        await service.HandleAsync(Command(new ApplicationCommandData { Name = "report", Type = 1 }), rest.Rest, Ct);
        Assert.Equal(["message", "user", "slash"], calls);

        message.Dispose();
        Assert.False(runtime.TryGetCommand("3", new ApplicationCommandData { Name = "report", Type = 3, TargetId = "9" }, out _));
        Assert.True(runtime.TryGetCommand("3", new ApplicationCommandData { Name = "report", Type = 2, TargetId = "9" }, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => runtime.MapMenu(0, (MenuCommandType)1, "report", Handler("x")));
    }

    // ----- E-F3, E-F9, E-F10: generator diagnostics, from a real compile with the generator -----

    private const string ProbeUsings = """
        using System;
        using System.Collections.Generic;
        using System.Threading.Tasks;
        using SimpleDiscordNet.Commands;
        using SimpleDiscordNet.Models;
        namespace Probe;

        """;

    [Fact]
    public async Task Every_repeated_command_name_is_a_compile_error_whatever_the_descriptions()
    {
        string[] output = await CompileWithGeneratorAsync(ProbeUsings + """
            public static class Plain
            {
                [SlashCommand("dup", "first")] public static void A() { }
                [SlashCommand("dup", "second")] public static void B() { }
                [SlashCommand("grp", "a plain command with a group's name")] public static void C() { }
                [SlashCommand("shared", "slash")] public static void S() { }
                [UserContextMenu("shared")] public static void U() { }
                [MessageContextMenu("shared")] public static void M() { }
                [UserContextMenu("Twice")] public static void U1() { }
                [UserContextMenu("Twice")] public static void U2() { }
            }

            [SlashCommandGroup("grp", "group")]
            public static class Grp
            {
                [SlashCommand("sub", "one")] public static void S1() { }
                [SlashCommand("sub", "two")] public static void S2() { }
            }

            [SlashCommandGroup("grp", "group")]
            [SlashCommandSubGroup("sub", "a subgroup with a subcommand's name")]
            public static class GrpSub
            {
                [SlashCommand("leaf", "one")] public static void L1() { }
                [SlashCommand("leaf", "two")] public static void L2() { }
            }
            """);

        string[] duplicates = [.. output.Where(l => l.Contains("error SDN003", StringComparison.Ordinal))];
        Assert.Contains(duplicates, l => l.Contains("'dup'", StringComparison.Ordinal));
        // "'grp'" alone would also match the subcommand lines, which name their group
        Assert.Contains(duplicates, l => l.Contains("Slash command name 'grp' is used more than once", StringComparison.Ordinal));
        Assert.Contains(duplicates, l => l.Contains("'Twice'", StringComparison.Ordinal));
        Assert.Contains(duplicates, l => l.Contains("Subcommand name 'sub'", StringComparison.Ordinal));
        Assert.Contains(duplicates, l => l.Contains("'sub' in group 'grp' is both", StringComparison.Ordinal));
        Assert.Contains(duplicates, l => l.Contains("Subcommand name 'leaf'", StringComparison.Ordinal));
        Assert.Equal(6, duplicates.Length);
        // A slash command, a user menu and a message menu may share a name
        Assert.DoesNotContain(duplicates, l => l.Contains("'shared'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unsupported_handler_shapes_and_split_forms_are_reported_without_errors_in_generated_code()
    {
        string[] output = await CompileWithGeneratorAsync(ProbeUsings + """
            public static class Shapes
            {
                [SlashCommand("shape", "s")] public static void Shape([CommandOption("q", "q", Autocomplete = true)] string q) { }
                [Autocomplete("shape", "q")] public static void NoSuggestions() { }
                [UserContextMenu("Shape Menu")] public static void Menu(InteractionContext ctx, string extra) { }
                [ButtonHandler("pair:{a}{b}")] public static void Pair(string a, string b) { }
                [ButtonHandler("plain")] public static void Plain(InteractionContext ctx, int extra) { }
            }

            [Modal("Split form")]
            public partial class SplitForm
            {
                [ModalText("Name")] public string Name { get; set; } = "";
            }

            [System.Diagnostics.DebuggerDisplay("split")]
            public partial class SplitForm
            {
            }
            """);

        Assert.Contains(output, l => l.Contains("error SDN020", StringComparison.Ordinal) && l.Contains("NoSuggestions", StringComparison.Ordinal));
        Assert.Contains(output, l => l.Contains("error SDN021", StringComparison.Ordinal) && l.Contains("'extra' of 'Shapes.Menu'", StringComparison.Ordinal));
        Assert.Contains(output, l => l.Contains("error SDN021", StringComparison.Ordinal) && l.Contains("'extra' of 'Shapes.Plain'", StringComparison.Ordinal));
        Assert.Contains(output, l => l.Contains("error SDN010", StringComparison.Ordinal) && l.Contains("pair:{a}{b}", StringComparison.Ordinal));
        // Nothing from the compiler about the generated code: no CS0101 for the form, no broken calls
        Assert.DoesNotContain(output, l => l.Contains(".g.cs", StringComparison.Ordinal) && l.Contains(": error", StringComparison.Ordinal));
        Assert.DoesNotContain(output, l => l.Contains("CS0101", StringComparison.Ordinal));
    }

    /// <summary>
    /// The dotnet host that runs these tests, and the C# compiler (csc.dll) of the SDK that builds this repository: the
    /// one `dotnet --version` names when run in the repository's folder, so a global.json there is honoured. If that
    /// SDK has no compiler on disk, the highest SDK version next to the host is used. The compiler's file time is not
    /// looked at: a stale or just-installed older SDK must not be the one the tests run against.
    /// </summary>
    internal static (string Dotnet, string Csc) Toolchain() => s_toolchain.Value;

    private static readonly Lazy<(string Dotnet, string Csc)> s_toolchain = new(FindToolchain);

    private static (string Dotnet, string Csc) FindToolchain()
    {
        string dotnetRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        string dotnet = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        string sdkFolder = Path.Combine(dotnetRoot, "sdk");
        string CompilerOf(string version) => Path.Combine(sdkFolder, version, "Roslyn", "bincore", "csc.dll");

        string? version = null;
        try
        {
            ProcessStartInfo start = new(dotnet)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                WorkingDirectory = RepositoryRoot()
            };
            start.ArgumentList.Add("--version");
            start.Environment["DOTNET_NOLOGO"] = "1";
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            using Process process = Process.Start(start)!;
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            if (process.WaitForExit(TimeSpan.FromSeconds(60)))
                version = output.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
            else
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            // Not runnable here: the highest version below is used
        }
        if (version is not null && File.Exists(CompilerOf(version))) return (dotnet, CompilerOf(version));

        string csc = Directory.GetDirectories(sdkFolder)
            .Select(static d => Path.GetFileName(d))
            .Where(d => File.Exists(CompilerOf(d)))
            .OrderBy(static d => SdkOrder(d), SdkVersionComparer.Instance)
            .Select(CompilerOf)
            .Last();
        return (dotnet, csc);
    }

    /// <summary>An SDK folder name such as 10.0.403 or 11.0.100-rc.3.26522.148, as a version and its pre-release text.</summary>
    private static (Version Version, string Pre) SdkOrder(string name)
    {
        int dash = name.IndexOf('-', StringComparison.Ordinal);
        string number = dash < 0 ? name : name[..dash];
        return (Version.TryParse(number, out Version? version) ? version : new Version(0, 0), dash < 0 ? string.Empty : name[(dash + 1)..]);
    }

    /// <summary>Orders SDK versions: by number, and a release after its own pre-releases.</summary>
    private sealed class SdkVersionComparer : IComparer<(Version Version, string Pre)>
    {
        public static readonly SdkVersionComparer Instance = new();

        public int Compare((Version Version, string Pre) x, (Version Version, string Pre) y)
        {
            int byNumber = x.Version.CompareTo(y.Version);
            if (byNumber != 0) return byNumber;
            if (x.Pre.Length == 0 || y.Pre.Length == 0) return x.Pre.Length == y.Pre.Length ? 0 : x.Pre.Length == 0 ? 1 : -1;
            return string.CompareOrdinal(x.Pre, y.Pre);
        }
    }

    /// <summary>The folder with the solution: the nearest parent of the test output that holds the generator project.</summary>
    private static string RepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SimpleDiscordNet.Generators", "SimpleDiscordNet.Generators.csproj")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    /// <summary>The framework assemblies the tests run on, and the library.</summary>
    internal static string[] ProbeReferences()
    {
        string runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        return [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => string.Equals(Path.GetDirectoryName(p)?.TrimEnd(Path.DirectorySeparatorChar), runtimeDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            .Append(typeof(DiscordBot).Assembly.Location)];
    }

    /// <summary>
    /// Compiles one file with the source generator the test project references (see <see cref="GeneratorAssembly"/>),
    /// using the compiler <see cref="Toolchain"/> picks, and returns the compiler's output. Nothing is built into the
    /// test folders: the file, its response file, the output and the generated sources go to a new temporary folder,
    /// which is deleted file by file afterwards.
    /// <paramref name="libraryReference"/> is the path of another assembly the file refers to, such as one built by
    /// <see cref="WithLibraryAsync{T}"/>.
    /// The call fails when the generator didn't run: Roslyn reports a generator that throws only as a warning (CS8784 or
    /// CS8785), and a run that produced no source would otherwise look like a clean compile, so both are checked here.
    /// </summary>
    internal static async Task<string[]> CompileWithGeneratorAsync(string code, string? libraryReference = null)
    {
        (string dotnet, string csc) = Toolchain();
        string generator = GeneratorAssembly();
        string[] references = ProbeReferences();

        string folder = Path.Combine(Path.GetTempPath(), "sdn-stage2-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(folder, "Probe.cs");
        string arguments = Path.Combine(folder, "Probe.rsp");
        string output = Path.Combine(folder, "Probe.dll");
        string generated = Path.Combine(folder, "generated");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(generated);
        try
        {
            await File.WriteAllTextAsync(source, code);
            List<string> lines = ["/nologo", "/nostdlib+", "/target:library", "/langversion:latest", "/nullable:enable",
                $"/out:\"{output}\"", $"/analyzer:\"{generator}\"", $"/generatedfilesout:\"{generated}\""];
            lines.AddRange(references.Select(r => $"/reference:\"{r}\""));
            if (libraryReference is not null) lines.Add($"/reference:\"{libraryReference}\"");
            lines.Add($"\"{source}\"");
            await File.WriteAllLinesAsync(arguments, lines);

            ProcessStartInfo start = new(dotnet)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add(csc);
            start.ArgumentList.Add("/noconfig"); // only read on the command line, not in a response file
            start.ArgumentList.Add("@" + arguments);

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
                // Waited for, so the compiler isn't still writing into the folder removed below
                process.Kill(entireProcessTree: true);
                process.WaitForExit(TimeSpan.FromSeconds(10));
                throw;
            }
            string[] result = (await stdout + "\n" + await stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            AssertGeneratorRan(result, Directory.EnumerateFiles(generated, "*.cs", SearchOption.AllDirectories).Count());
            return result;
        }
        finally
        {
            foreach (string file in new[] { source, arguments, output })
            {
                DeleteQuietly(file);
            }
            // The generated sources, each by its own path, then the folders they were in, deepest first
            foreach (string file in Directory.EnumerateFiles(generated, "*", SearchOption.AllDirectories).ToArray())
            {
                DeleteQuietly(file);
            }
            foreach (string subfolder in Directory.EnumerateDirectories(generated, "*", SearchOption.AllDirectories).OrderByDescending(static d => d.Length).ToArray())
            {
                RemoveFolder(subfolder);
            }
            RemoveFolder(generated);
            RemoveFolder(folder);
        }
    }

    /// <summary>
    /// Compiles one file as a library of its own, without the generator, into a new temporary folder, runs
    /// <paramref name="use"/> with the library's path and deletes the files afterwards (each by its own path). A compile
    /// that fails is reported with the compiler's output.
    /// </summary>
    internal static async Task<T> WithLibraryAsync<T>(string code, Func<string, Task<T>> use)
    {
        (string dotnet, string csc) = Toolchain();
        string folder = Path.Combine(Path.GetTempPath(), "sdn-stage11-lib-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(folder, "Lib.cs");
        string arguments = Path.Combine(folder, "Lib.rsp");
        string output = Path.Combine(folder, "Lib.dll");
        Directory.CreateDirectory(folder);
        try
        {
            await File.WriteAllTextAsync(source, code);
            List<string> lines = ["/nologo", "/nostdlib+", "/target:library", "/langversion:latest", "/nullable:enable", $"/out:\"{output}\""];
            lines.AddRange(ProbeReferences().Select(r => $"/reference:\"{r}\""));
            lines.Add($"\"{source}\"");
            await File.WriteAllLinesAsync(arguments, lines);

            ProcessStartInfo start = new(dotnet) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add(csc);
            start.ArgumentList.Add("/noconfig");
            start.ArgumentList.Add("@" + arguments);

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
                process.Kill(entireProcessTree: true);
                process.WaitForExit(TimeSpan.FromSeconds(10));
                throw;
            }
            string shown = await stdout + "\n" + await stderr;
            Assert.True(process.ExitCode == 0 && File.Exists(output), "The library did not compile:\n" + shown);
            return await use(output);
        }
        finally
        {
            foreach (string file in new[] { source, arguments, output })
            {
                DeleteQuietly(file);
            }
            RemoveFolder(folder);
        }
    }

    /// <summary>
    /// Fails unless the generator ran for a compile: Roslyn reports one that threw (or couldn't load) as warning CS8784 or
    /// CS8785 and carries on without it, and a run that produced no source looks like a clean compile.
    /// </summary>
    internal static void AssertGeneratorRan(IReadOnlyCollection<string> compilerOutput, int generatedSources)
    {
        string shown = string.Join("\n", compilerOutput);
        Assert.False(compilerOutput.Any(static l => l.Contains("CS8784", StringComparison.Ordinal) || l.Contains("CS8785", StringComparison.Ordinal)),
            "The generator failed, so the compile says nothing about its output:\n" + shown);
        Assert.True(generatedSources > 0, "The generator produced no source for the probe, so the compile says nothing about it:\n" + shown);
    }

    /// <summary>
    /// Deletes one file by its path. A file that is in use or already gone leaves it: clean-up must not replace the
    /// test's own result with an exception from a finally block.
    /// </summary>
    internal static void DeleteQuietly(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Removes the temporary folder after the files in it were deleted. A file the compiler left that isn't on the list
    /// leaves the folder in place: that must not replace the test's own result with an exception from a finally block.
    /// </summary>
    internal static void RemoveFolder(string folder)
    {
        try
        {
            Directory.Delete(folder);
        }
        catch (IOException)
        {
            // Not empty or in use: left for the temporary folder's own clean-up
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// The SimpleDiscordNet.Generators.dll the test project references: the generator project's own output for the same
    /// configuration and platform folders as this test assembly (tests/.../bin/Debug/net10.0 goes with
    /// SimpleDiscordNet.Generators/bin/Debug/netstandard2.0), not whichever build of it is newest on disk.
    /// </summary>
    internal static string GeneratorAssembly()
    {
        string root = RepositoryRoot();
        string testBin = Path.Combine(root, "tests", "SimpleDiscordNet.Tests", "bin");
        string[] pieces = Path.GetRelativePath(testBin, AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Assert.True(pieces.Length >= 2 && pieces[0] != "..", $"The tests run from {AppContext.BaseDirectory}, which isn't under {testBin}, so the generator they were built with can't be found.");
        string generator = Path.Combine([root, "SimpleDiscordNet.Generators", "bin", .. pieces[..^1], "netstandard2.0", "SimpleDiscordNet.Generators.dll"]);
        Assert.True(File.Exists(generator), $"The generator the test project references isn't at {generator}. Build the solution first.");
        return generator;
    }

    // ----- E-F4: choices kept as pairs -----

    [Fact]
    public void Choice_labels_and_values_keep_their_commas_and_colons()
    {
        ApplicationCommandDefinition command = Manifest.Definitions.Single(d => d.name == "stage2-choices");

        CommandChoice[] answer = command.options!.Single(o => o.name == "answer").choices!;
        Assert.Equal(["Yes, delete it", "Ratio 16:9"], answer.Select(c => c.name));
        Assert.Equal(["yes", "wide:screen"], answer.Select(c => c.value!.Value.GetString()));

        CommandChoice[] amount = command.options!.Single(o => o.name == "amount").choices!;
        Assert.Equal(["1,000", "a:b"], amount.Select(c => c.name));
        Assert.Equal([1000d, 2d], amount.Select(c => c.value!.Value.GetDouble()));
    }

    // ----- E-F5: role names without the cache -----

    [Fact]
    public async Task A_role_name_never_matches_without_a_cached_server_even_if_the_interaction_names_the_role()
    {
        CommandCheck check = CommandChecks.RequireRole(["Moderator"]);
        InteractionCreateEvent e = Command(new ApplicationCommandData
        {
            Name = "x",
            Resolved = new ResolvedData { Roles = new() { ["77"] = new DiscordRole { Id = 77, Name = "moderator" } } }
        }, Member(55, 0, 77));
        using RestFixture rest = new();

        // The role is one the caller picked in an option, so it can't stand in for the server's own roles
        Assert.NotNull(await check(new InteractionContext(rest.Rest, e), Ct));
        Assert.NotNull(await check(new InteractionContext(rest.Rest, e with { Member = Member(55, 0, 78) }), Ct));
        // The role's ID always works
        Assert.Null(await CommandChecks.RequireRole(["77"])(new InteractionContext(rest.Rest, e), Ct));
    }

    // ----- E-F6 / S4-F2: autocomplete follows the command, however it was registered -----

    private static InteractionCreateEvent Typing(string name, string option, ulong user) => Command(new ApplicationCommandData
    {
        Name = name,
        Type = 1,
        Options = [new InteractionOption { Name = option, String = "h", Focused = true }]
    }, user: user) with { Type = InteractionType.ApplicationCommandAutocomplete };

    private static string[] Choices(RestFixture rest)
        => [.. Json.Parse(rest.Handler.LastBody!).GetProperty("data").GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("name").GetString()!)];

    [Fact]
    public async Task Suggestions_mapped_while_running_follow_an_attribute_commands_checks()
    {
        RuntimeCommands runtime = new();
        using IDisposable suggestions = runtime.MapAutocomplete(0, "stage2-ac", "q",
            new AutocompleteHandler((_, _) => ValueTask.FromResult<IEnumerable<CommandChoice>>([CommandChoice.Create("A", "a")])));
        SlashCommandService commands = new(new NativeLogger(LogLevel.Warning), runtime: runtime);
        commands.RegisterGeneratedManifest(Manifest);
        AutocompleteService service = new(new NativeLogger(LogLevel.Warning), runtime, commands);

        using (RestFixture other = Owner(1))
        {
            await service.HandleAsync(Typing("stage2-ac", "q", user: 55), other.Rest, Ct);
            Assert.Empty(Choices(other));
        }

        using RestFixture owner = Owner(55);
        await service.HandleAsync(Typing("stage2-ac", "q", user: 55), owner.Rest, Ct);
        Assert.Equal(["A"], Choices(owner));
    }

    [Fact]
    public async Task Suggestions_follow_the_bots_runtime_permission_rules()
    {
        RuntimeCommands runtime = new();
        using IDisposable command = runtime.MapCommand(0, "stage2-rule", new CommandHandler(true, false, false, (_, _) => ValueTask.CompletedTask));
        using IDisposable suggestions = runtime.MapAutocomplete(0, "stage2-rule", "q",
            new AutocompleteHandler((_, _) => ValueTask.FromResult<IEnumerable<CommandChoice>>([CommandChoice.Create("A", "a")])));
        NativeLogger logger = new(LogLevel.Warning);
        CommandPermissionService rules = new(logger);
        AutocompleteService service = new(logger, runtime, new SlashCommandService(logger, rules, runtime), rules);
        using RestFixture rest = new();

        await service.HandleAsync(Typing("stage2-rule", "q", user: 55), rest.Rest, Ct);
        Assert.Equal(["A"], Choices(rest));

        rules.RegisterGuildRule("3", "stage2-rule", _ => false);
        await service.HandleAsync(Typing("stage2-rule", "q", user: 55), rest.Rest, Ct);
        Assert.Empty(Choices(rest));
    }

    // ----- E-F7: submitted modals are deferred -----

    private static InteractionCreateEvent Submit(string customId, string? fromMessage = null) => new()
    {
        Id = "1",
        Token = "t",
        ApplicationId = "2",
        GuildId = "3",
        ChannelId = "4",
        Type = InteractionType.ModalSubmit,
        Author = new Author { Id = 55, Username = "sam" },
        Modal = new ModalSubmitData { CustomId = customId, MessageId = fromMessage }
    };

    [Fact]
    public async Task A_modal_opened_from_a_button_is_deferred_like_the_button_so_UpdateMessageAsync_edits_that_message()
    {
        RuntimeCommands runtime = new();
        int sentBeforeHandler = -1;
        using RestFixture rest = new();
        List<string> bodies = [];
        rest.Handler.Respond = _ =>
        {
            bodies.Add(rest.Handler.LastBody ?? "null");
            // The edit answers with the edited message
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(bodies.Count == 2 ? Json.Message : "{}") };
        };
        runtime.MapComponent(0, "stage2-form", new ComponentHandler("stage2-form", true, true, true, false, async (ctx, ct) =>
        {
            sentBeforeHandler = rest.Handler.Requests.Count;
            await ctx.UpdateMessageAsync("Saved", ct: ct);
        }));
        ComponentService service = new(new NativeLogger(LogLevel.Warning), runtime);

        await service.HandleAsync(Submit("stage2-form:1", fromMessage: "900"), rest.Rest, Ct);

        Assert.Equal(1, sentBeforeHandler);
        Assert.Equal(2, rest.Handler.Requests.Count);
        Assert.Equal(6, Json.Parse(bodies[0]).GetProperty("type").GetInt32());
        HttpRequestMessage edit = rest.Handler.Requests[1];
        Assert.Equal(HttpMethod.Patch, edit.Method);
        Assert.EndsWith("/webhooks/2/t/messages/@original", Uri.UnescapeDataString(edit.RequestUri!.AbsolutePath), StringComparison.Ordinal);
        Assert.Equal("Saved", Json.Parse(bodies[1]).GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(true, true, "900")]
    [InlineData(false, false, null)]
    [InlineData(false, false, "900")]
    public async Task A_submitted_modal_is_deferred_unless_the_handler_says_not_to(bool autoDefer, bool ephemeral, string? fromMessage)
    {
        RuntimeCommands runtime = new();
        int sentBeforeHandler = -1;
        using RestFixture rest = new();
        runtime.MapComponent(0, "stage2-form", new ComponentHandler("stage2-form", true, true, autoDefer, ephemeral, (_, _) =>
        {
            sentBeforeHandler = rest.Handler.Requests.Count;
            return ValueTask.CompletedTask;
        }));
        ComponentService service = new(new NativeLogger(LogLevel.Warning), runtime);

        await service.HandleAsync(Submit("stage2-form:1", fromMessage), rest.Rest, Ct);

        if (!autoDefer)
        {
            Assert.Equal(0, sentBeforeHandler);
            return;
        }
        // From a command, or [Ephemeral] even from a button: a "thinking" reply (type 5)
        Assert.Equal(1, sentBeforeHandler);
        JsonElement defer = Json.Parse(rest.Handler.LastBody!);
        Assert.Equal(5, defer.GetProperty("type").GetInt32());
        JsonElement data = defer.GetProperty("data");
        if (ephemeral) Assert.Equal(64, data.GetProperty("flags").GetInt32());
        else Assert.True(!data.TryGetProperty("flags", out JsonElement flags) || flags.ValueKind == JsonValueKind.Null);
    }

    // ----- E-F8: clicks a session didn't read are answered when it ends -----

    [Fact]
    public async Task A_second_quick_click_on_a_question_is_answered_as_expired()
    {
        using RestFixture rest = new();
        List<string> bodies = [];
        bool clicked = false;
        InteractionContext Click(string id, string customId) => new(rest.Rest, new InteractionCreateEvent
        {
            Id = id,
            Token = "click" + id,
            ApplicationId = "2",
            GuildId = "3",
            Type = InteractionType.MessageComponent,
            Author = new Author { Id = 55, Username = "sam" },
            Component = new MessageComponentData { CustomId = customId, ComponentType = 2 }
        });

        rest.Handler.Respond = _ =>
        {
            string body = rest.Handler.LastBody ?? "null";
            bodies.Add(body);
            // When the question is posted, the user clicks Yes twice before it is read
            if (!clicked && body.Contains("sdn~", StringComparison.Ordinal))
            {
                clicked = true;
                string yes = Json.Parse(body).GetProperty("data").GetProperty("components")[0].GetProperty("components")[0].GetProperty("custom_id").GetString()!;
                Assert.True(InteractiveSessions.TryDeliver(rest.Rest, yes, Click("101", yes)));
                Assert.True(InteractiveSessions.TryDeliver(rest.Rest, yes, Click("102", yes)));
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        };

        // Real time, set here so a clock another test left behind can't decide how long this waits, and a limit of the
        // test's own so a lost click fails it in 30 s instead of waiting out the question's minute
        InteractionContext.InteractiveTime = TimeProvider.System;
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(30));
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "x" }));
        Assert.True(await ctx.ConfirmAsync("Sure?", TimeSpan.FromMinutes(1), ct: limit.Token));

        string[] paths = [.. rest.Handler.Requests.Select(r => r.RequestUri!.AbsolutePath)];
        int second = Array.FindIndex(paths, p => p.Contains("/interactions/102/click102/callback", StringComparison.Ordinal));
        Assert.True(second >= 0, string.Join(", ", paths));
        JsonElement expired = Json.Parse(bodies[second]);
        Assert.Equal(InteractiveSessions.ExpiredMessage, expired.GetProperty("data").GetProperty("content").GetString());
        Assert.Equal(64, expired.GetProperty("data").GetProperty("flags").GetInt32());
    }

    // ----- E-F11: an error after the handler answered goes as a followup -----

    [Fact]
    public async Task An_error_after_the_handler_answered_is_sent_as_a_followup()
    {
        // The registered [OnCommandError] handlers, newest last; the newest is used for a context without a bot
        FieldInfo field = typeof(CommandErrorHandlers).GetField("s_registrations", BindingFlags.Static | BindingFlags.NonPublic)!;
        Array registrations = (Array)field.GetValue(null)!;
        using RestFixture probe = new();
        Func<InteractionContext, Exception, ValueTask>? appHandler = CommandErrorHandlers.Find(
            new InteractionContext(probe.Rest, Command(new ApplicationCommandData { Name = "x" })), null);
        // The app's [OnCommandError] stays in place for every other error; these tests' own skip it, as with no handler
        Func<InteractionContext, Exception, ValueTask> wrapper = (ctx, ex) => ex is Stage2Failure || appHandler is null
            ? throw ex
            : appHandler(ctx, ex);
        Type registration = registrations.GetType().GetElementType()!;
        Array withWrapper = Array.CreateInstance(registration, registrations.Length + 1);
        Array.Copy(registrations, withWrapper, registrations.Length);
        withWrapper.SetValue(Activator.CreateInstance(registration, [null, wrapper]), registrations.Length);
        field.SetValue(null, withWrapper);
        try
        {
            RuntimeCommands runtime = new();
            runtime.MapCommand(0, "stage2-throws", new CommandHandler(true, false, false, async (ctx, ct) =>
            {
                await ctx.RespondAsync("Working on it", ct: ct);
                throw new Stage2Failure();
            }));
            SlashCommandService service = new(new NativeLogger(LogLevel.Critical), runtime: runtime);
            using RestFixture rest = new();
            List<string> bodies = RecordBodies(rest);

            await service.HandleAsync(Command(new ApplicationCommandData { Name = "stage2-throws", Type = 1 }), rest.Rest, Ct);

            List<(string Path, JsonElement Body)> sent = Sent(rest, bodies);
            Assert.Equal(2, sent.Count);
            Assert.EndsWith("/interactions/1/t/callback", sent[0].Path, StringComparison.Ordinal);
            Assert.EndsWith("/webhooks/2/t", sent[1].Path, StringComparison.Ordinal);
            Assert.Contains("error", sent[1].Body.GetProperty("content").GetString(), StringComparison.Ordinal);
            Assert.Equal(64, sent[1].Body.GetProperty("flags").GetInt32());
        }
        finally
        {
            field.SetValue(null, registrations);
        }
    }

    // ----- S4-F3: the owner list is read again after its lifetime -----

    [Fact]
    public async Task The_owner_list_is_read_again_after_ten_minutes_and_the_last_one_kept_if_that_fails()
    {
        using RestFixture rest = new();
        string owner = "55";
        bool fail = false;
        rest.Handler.Respond = _ => fail
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"2\",\"owner\":{\"id\":\"" + owner + "\"}}") };
        CommandCheck check = CommandChecks.RequireOwner();
        async Task<bool> Passes(ulong user) => await check(new InteractionContext(rest.Rest, Command(new ApplicationCommandData { Name = "x" }, user: user)), Ct) is null;

        Assert.True(await Passes(55));
        owner = "1";
        _time.Advance(TimeSpan.FromMinutes(9));
        Assert.True(await Passes(55)); // still the list read 9 minutes ago
        Assert.Single(rest.Handler.Requests);

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await Passes(55)); // read again: 55 is no longer an owner
        Assert.True(await Passes(1));
        Assert.Equal(2, rest.Handler.Requests.Count);

        // Discord fails: the last list read is kept, and not read again for a minute
        fail = true;
        _time.Advance(TimeSpan.FromMinutes(11));
        Assert.True(await Passes(1));
        Assert.True(await Passes(1));
        Assert.Equal(3, rest.Handler.Requests.Count);
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.True(await Passes(1));
        Assert.Equal(3, rest.Handler.Requests.Count); // 59 seconds after the failed read: not read again yet
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await Passes(1)); // the minute is over: read again, it fails again, and the list kept still holds
        Assert.False(await Passes(55));
        Assert.Equal(4, rest.Handler.Requests.Count);

        // Cleared: read at once
        fail = false;
        owner = "55";
        CommandChecks.ClearOwnerCache();
        Assert.True(await Passes(55));
        Assert.Equal(5, rest.Handler.Requests.Count);
    }

    // ----- S4-F4: the help list leaves out what the user can't use there -----

    [Fact]
    public void Help_leaves_out_owner_only_commands_and_commands_for_other_servers()
    {
        Type manifest = typeof(Stage2CommandsFixTests).Assembly.GetType("SimpleDiscordNet.Generated.__GeneratedManifest")!;
        var entries = (HelpEntry[])manifest.GetField("s_helpEntries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        Assert.True(entries.Single(e => e.Path == "/stage2-ac").OwnerOnly);
        Assert.Equal(["stage2-list"], entries.Single(e => e.Path == "/stage2-listed").ServerLists!);
        Assert.False(entries.Single(e => e.Path == "/stage2mod ban").OwnerOnly);

        NamedIdLists lists = new();
        lists.Set("stage2-list", [3]);
        InteractionCreateEvent inListedServer = Command(new ApplicationCommandData { Name = "commands" }) with { ServerLists = lists };
        using RestFixture rest = new();

        Dictionary<string, string> here = HelpFormatter.Visible(new InteractionContext(rest.Rest, inListedServer), entries);
        Assert.DoesNotContain("/stage2-ac", here.Keys);
        Assert.Contains("/stage2-listed", here.Keys);
        Assert.Contains("/stage2mod ban", here.Keys);

        Dictionary<string, string> elsewhere = HelpFormatter.Visible(new InteractionContext(rest.Rest, inListedServer with { GuildId = "8" }), entries);
        Assert.DoesNotContain("/stage2-listed", elsewhere.Keys);
        Dictionary<string, string> inDms = HelpFormatter.Visible(new InteractionContext(rest.Rest, inListedServer with { GuildId = null }), entries);
        Assert.DoesNotContain("/stage2-listed", inDms.Keys);
    }

    // ----- S4 N1: not-found replies don't repeat what the client sent -----

    [Fact]
    public async Task Not_found_replies_dont_repeat_the_command_or_custom_id()
    {
        using RestFixture rest = new();
        await new SlashCommandService(new NativeLogger(LogLevel.Critical)).HandleAsync(Command(new ApplicationCommandData { Name = "stage2-nothing-here" }), rest.Rest, Ct);
        string command = Json.Parse(rest.Handler.LastBody!).GetProperty("data").GetProperty("content").GetString()!;
        Assert.Equal(SlashCommandService.NotFoundMessage, command);
        Assert.DoesNotContain("stage2-nothing-here", command, StringComparison.Ordinal);

        InteractionCreateEvent click = Submit("`@everyone` secret-id") with { Type = InteractionType.MessageComponent, Modal = null, Component = new MessageComponentData { CustomId = "`@everyone` secret-id", ComponentType = 2 } };
        await new ComponentService(new NativeLogger(LogLevel.Critical)).HandleAsync(click, rest.Rest, Ct);
        string component = Json.Parse(rest.Handler.LastBody!).GetProperty("data").GetProperty("content").GetString()!;
        Assert.Equal(ComponentService.NotFoundMessage, component);
        Assert.DoesNotContain("secret-id", component, StringComparison.Ordinal);
    }

    // ----- Server permission rules: adding a rule while a check reads the list -----

    [Fact]
    public void A_rule_added_while_a_check_runs_doesnt_break_that_check_and_counts_from_the_next_one()
    {
        CommandPermissionService rules = new(new NativeLogger(LogLevel.Critical));
        using RestFixture rest = new();
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "stage2-rules" }));
        int added = 0;
        rules.RegisterGuildRule("3", "stage2-rules", _ =>
        {
            // The rule list changes while the check walks it, as when another thread adds a rule
            if (Interlocked.Increment(ref added) == 1)
                rules.RegisterGuildRule("3", "stage2-rules", _ => false);
            return true;
        });
        rules.RegisterGuildRule("3", "stage2-rules", _ => true);

        Assert.True(rules.CheckPermission("3", "stage2-rules", ctx));
        Assert.False(rules.CheckPermission("3", "stage2-rules", ctx));
    }

    [Fact]
    public async Task Rules_added_from_many_threads_while_checks_run_are_all_kept()
    {
        CommandPermissionService rules = new(new NativeLogger(LogLevel.Critical));
        using RestFixture rest = new();
        InteractionContext ctx = new(rest.Rest, Command(new ApplicationCommandData { Name = "stage2-many" }));
        int calls = 0;
        rules.RegisterGuildRule("3", "stage2-many", _ => true);

        // Every adder and the checker start together, each on a thread of its own, so the adds really overlap (a pool
        // thread that started early could finish all its adds before the next one began)
        const int Adders = 4;
        const int AddsEach = 500;
        using Barrier start = new(Adders + 1);
        using CancellationTokenSource stop = new();
        Task checks = Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            while (!stop.IsCancellationRequested)
            {
                Assert.True(rules.CheckPermission("3", "stage2-many", ctx));
                Thread.Yield();
            }
        }, TaskCreationOptions.LongRunning);
        Task[] adders = [.. Enumerable.Range(0, Adders).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            for (int i = 0; i < AddsEach; i++)
                rules.RegisterGuildRule("3", "stage2-many", _ => { Interlocked.Increment(ref calls); return true; });
        }, TaskCreationOptions.LongRunning))];
        try
        {
            await Task.WhenAll(adders).WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            // Also when an adder failed or the wait ran out: the checker must not keep spinning
            await stop.CancelAsync();
        }
        await checks.WaitAsync(TimeSpan.FromSeconds(60));

        Volatile.Write(ref calls, 0);
        Assert.True(rules.CheckPermission("3", "stage2-many", ctx));
        Assert.Equal(Adders * AddsEach, Volatile.Read(ref calls));
    }

    // ----- Hosting: a client removed, then a new one added to the same server -----

    [Fact]
    public async Task A_new_clients_list_sent_right_after_the_old_client_was_removed_is_kept()
    {
        const ulong server = 77;
        FakeHostBackend backend = new();
        GuildCommandRegistry registry = backend.Commands;
        static byte[] List(string name) => System.Text.Encoding.UTF8.GetBytes("[{\"name\":\"" + name + "\",\"description\":\"d\",\"type\":1}]");

        RawRestResponse first = await registry.ClientCallAsync(server, "PUT", "", List("stage2-old"), Ct);
        Assert.Equal(200, first.StatusCode);

        // Another send holds the server's gate, so the removal's background part and the new client's call both wait
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BeforeReply = async call =>
        {
            if (!call.StartsWith("PUT ", StringComparison.Ordinal) || holding.Task.IsCompleted) return;
            holding.TrySetResult();
            await held.Task;
        };
        // Every wait is bounded, so a stuck send fails the test with a message instead of hanging the run
        TimeSpan limit = TimeSpan.FromSeconds(30);
        Task<RawRestResponse> busy = registry.SyncAsync(server, force: true, Ct);
        Task removal = Task.CompletedTask;
        Task<RawRestResponse> second = Task.FromException<RawRestResponse>(new InvalidOperationException("the call was never made"));
        try
        {
            await holding.Task.WaitAsync(limit);

            removal = registry.RemoveClientAsync(server);
            second = registry.ClientCallAsync(server, "PUT", "", List("stage2-new"), Ct);
        }
        finally
        {
            // Released even when the setup above failed, so no send is left waiting on it
            held.TrySetResult();
        }
        await busy.WaitAsync(limit);
        Assert.Equal(200, (await second.WaitAsync(limit)).StatusCode);
        await removal.WaitAsync(limit);

        // Whatever order the two ran in, the new client's command is in the server and the old one is gone
        Assert.Contains("stage2-new", backend.LastCommandList, StringComparison.Ordinal);
        Assert.DoesNotContain("stage2-old", backend.LastCommandList, StringComparison.Ordinal);
        string reads = System.Text.Encoding.UTF8.GetString((await registry.ClientCallAsync(server, "GET", "", default, Ct)).Body);
        Assert.Contains("stage2-new", reads, StringComparison.Ordinal);
        Assert.DoesNotContain("stage2-old", reads, StringComparison.Ordinal);
        ulong id = backend.CommandIds["stage2-new/1"];
        Assert.True(registry.IsClientCommand(server, id));

        // The removal's queued resend sends the same list: the new command stays
        Assert.Equal(200, (await registry.SyncAsync(server, force: true, Ct)).StatusCode);
        Assert.Contains("stage2-new", backend.LastCommandList, StringComparison.Ordinal);
    }
}
