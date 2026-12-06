using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SimpleDiscordNet.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class SlashAndComponentGenerator : IIncrementalGenerator
{
    private const string SlashAttr = "SimpleDiscordNet.Commands.SlashCommandAttribute";
    private const string SlashGroupAttr = "SimpleDiscordNet.Commands.SlashCommandGroupAttribute";
    private const string SlashSubGroupAttr = "SimpleDiscordNet.Commands.SlashCommandSubGroupAttribute";
    private const string ComponentAttr = "SimpleDiscordNet.Commands.ComponentHandlerAttribute";
    private const string ButtonHandlerAttr = "SimpleDiscordNet.Commands.ButtonHandlerAttribute";
    private const string SelectMenuHandlerAttr = "SimpleDiscordNet.Commands.SelectMenuHandlerAttribute";
    private const string UserSelectHandlerAttr = "SimpleDiscordNet.Commands.UserSelectHandlerAttribute";
    private const string RoleSelectHandlerAttr = "SimpleDiscordNet.Commands.RoleSelectHandlerAttribute";
    private const string ChannelSelectHandlerAttr = "SimpleDiscordNet.Commands.ChannelSelectHandlerAttribute";
    private const string MentionableSelectHandlerAttr = "SimpleDiscordNet.Commands.MentionableSelectHandlerAttribute";
    private const string NoDeferAttr = "SimpleDiscordNet.Commands.NoDeferAttribute";
    private const string EphemeralAttr = "SimpleDiscordNet.Commands.EphemeralAttribute";
    private const string RequirePermissionsAttr = "SimpleDiscordNet.Commands.RequirePermissionsAttribute";
    private const string CommandOptionAttr = "SimpleDiscordNet.Commands.CommandOptionAttribute";
    private const string CommandChoiceAttr = "SimpleDiscordNet.Commands.CommandChoiceAttribute";
    private const string UserContextMenuAttr = "SimpleDiscordNet.Commands.UserContextMenuAttribute";
    private const string MessageContextMenuAttr = "SimpleDiscordNet.Commands.MessageContextMenuAttribute";
    private const string AutocompleteAttr = "SimpleDiscordNet.Commands.AutocompleteAttribute";
    private const string GlobalAttr = "SimpleDiscordNet.Commands.GlobalAttribute";
    private const string UserInstallableAttr = "SimpleDiscordNet.Commands.UserInstallableAttribute";
    private const string LocalizedAttr = "SimpleDiscordNet.Commands.LocalizedAttribute";
    private const string ModalAttr = "SimpleDiscordNet.Commands.ModalAttribute";
    private const string ModalHandlerAttr = "SimpleDiscordNet.Commands.ModalHandlerAttribute";
    private const string ModalAttrPrefix = "SimpleDiscordNet.Commands.Modal";
    private const string OnEventAttr = "SimpleDiscordNet.Commands.OnEventAttribute";
    private const string EventAttrBase = "SimpleDiscordNet.Commands.EventAttribute";
    private const string OnCommandErrorAttr = "SimpleDiscordNet.Commands.OnCommandErrorAttribute";
    private const string GenerateHelpAttr = "SimpleDiscordNet.Commands.GenerateHelpAttribute";
    private const string CheckAttr = "SimpleDiscordNet.Commands.CheckAttribute";
    private const string CooldownAttr = "SimpleDiscordNet.Commands.CooldownAttribute";
    private const string RequireRoleAttr = "SimpleDiscordNet.Commands.RequireRoleAttribute";
    private const string RequireBotPermissionsAttr = "SimpleDiscordNet.Commands.RequireBotPermissionsAttribute";
    private const string RequireOwnerAttr = "SimpleDiscordNet.Commands.RequireOwnerAttribute";
    private const string RequireUserIdAttr = "SimpleDiscordNet.Commands.RequireUserIdAttribute";
    private const string RequireUserListAttr = "SimpleDiscordNet.Commands.RequireUserListAttribute";
    private const string ServerListAttr = "SimpleDiscordNet.Commands.ServerListAttribute";
    private const string OwnerEventAttr = "SimpleDiscordNet.Commands.OwnerEventAttribute";
    private const string DiscordBotType = "SimpleDiscordNet.DiscordBot";

    /// <summary>For each owner-only event: the type and event whose data its handlers receive.</summary>
    private static readonly Dictionary<string, (string Type, string Event)> OwnerEventSources = new()
    {
        ["RawEvent"] = (DiscordBotType, "RawEventReceived"),
        ["ShardConnected"] = (DiscordBotType, "ShardConnected"),
        ["ShardDisconnected"] = (DiscordBotType, "ShardDisconnected"),
        ["ShardResumed"] = (DiscordBotType, "ShardResumed"),
        ["SessionStartsLow"] = (DiscordBotType, "SessionStartsLow"),
        ["StatisticsWarning"] = (DiscordBotType, "StatisticsWarning"),
        ["ServerStageChanged"] = ("SimpleDiscordNet.Rest.TrafficControl", "StageChanged"),
        ["MessageQueueStopped"] = (DiscordBotType, "MessageQueueStopped"),
    };
    private const string DiscordEventsType = "SimpleDiscordNet.Events.DiscordEvents";
    private const string Checks = "global::SimpleDiscordNet.Commands.CommandChecks";
    private const string InteractionContextType = "SimpleDiscordNet.Commands.InteractionContext";
    private const string ShardContextAttr = "SimpleDiscordNet.Sharding.ShardContextAttribute";
    private const string ShardInfoType = "SimpleDiscordNet.Sharding.ShardInfo";

    /// <summary>What generated code calls to fill a [ShardContext] parameter: only what the bot's owner shares, or null.</summary>
    private const string ShardContextCode = "global::SimpleDiscordNet.Sharding.ShardContextBinder.Get(ctx)";

    // The names of the pipeline's steps, so a test can see which steps were taken from the cache on a second run
    private const string TrackingCandidates = "SdnCandidates";
    private const string TrackingForms = "SdnModalForms";
    private const string TrackingAssembly = "SdnAssembly";
    private const string TrackingOutput = "SdnOutput";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var methodsWithAttrs = context.SyntaxProvider
            .CreateSyntaxProvider(static (node, _) => node is MethodDeclarationSyntax m && m.AttributeLists.Count > 0,
                                  static (ctx, ct) => GetCandidate(ctx))
            .Where(static c => c is not null)!
            .Select(static (c, _) => c!)
            .WithTrackingName(TrackingCandidates);

        var modalForms = context.SyntaxProvider
            .CreateSyntaxProvider(static (node, _) => node is TypeDeclarationSyntax t && t.AttributeLists.Count > 0,
                                  static (ctx, ct) => GetModalForm(ctx))
            .Where(static f => f is not null)!
            .Select(static (f, _) => f!)
            .WithTrackingName(TrackingForms);

        // Only what the output needs from the compilation, as a value: an edit elsewhere leaves it equal, so the output
        // step is skipped when the methods and forms haven't changed either
        var assembly = context.CompilationProvider.Select(static (compilation, _) => ReadAssembly(compilation))
            .WithTrackingName(TrackingAssembly);

        var assemblyAndCandidates = assembly
            .Combine(methodsWithAttrs.Collect())
            .Combine(modalForms.Collect());

        // The source and the diagnostics are made once per change of the inputs, as values
        var generated = assemblyAndCandidates.Select(static (tuple, _) =>
        {
            var ((info, items), forms) = tuple;
            var output = new GeneratorOutput();
            Emit(output, info.Name, items, forms, info.Help);
            return output.ToResult();
        }).WithTrackingName(TrackingOutput);

        context.RegisterSourceOutput(generated, static (spc, result) =>
        {
            if (result.HintName is not null) spc.AddSource(result.HintName, result.Source!);
        });

        // Diagnostics are reported at a location in the compilation's own syntax tree, so #pragma warning disable and
        // the rest of the suppression rules apply to them; this step reruns with each compilation, but does nothing
        // when there are no diagnostics
        context.RegisterSourceOutput(generated.Select(static (result, _) => result.Diagnostics).Combine(context.CompilationProvider),
            static (spc, pair) =>
            {
                foreach (DiagnosticData diagnostic in pair.Left) spc.ReportDiagnostic(diagnostic.ToDiagnostic(pair.Right));
            });
    }

    private static AssemblyInfo ReadAssembly(Compilation compilation)
    {
        var help = compilation.Assembly.GetAttributes().FirstOrDefault(a => AttributeName(a) == GenerateHelpAttr);
        return new AssemblyInfo
        {
            Name = compilation.AssemblyName ?? "Assembly",
            Help = help is null ? null : new HelpInfo
            {
                Name = help.NamedArguments.FirstOrDefault(a => a.Key == "Name").Value.Value as string,
                Title = help.NamedArguments.FirstOrDefault(a => a.Key == "Title").Value.Value as string,
                Description = help.NamedArguments.FirstOrDefault(a => a.Key == "Description").Value.Value as string
            }
        };
    }

    private static string? AttributeName(AttributeData attribute)
        => attribute.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).WithoutGlobalPrefix();

    /// <summary>
    /// Reads check attributes as generated code. The nearest attribute of a kind wins: the method's, then its class's and
    /// that class's base classes', then those of the class it is nested in and that class's base classes', and so on
    /// outwards (<see cref="ClassChain"/>). Cooldowns go last, so a user who fails another check doesn't use up their
    /// cooldown. A [Cooldown] that can't work is added to <paramref name="problems"/> (SDN034).
    /// </summary>
    private static List<string> ReadChecks(IMethodSymbol method, List<(string Id, string Title, string Message)> problems, string shownHandler)
    {
        var found = new Dictionary<string, string>();
        // The full name with namespace, so classes of the same name in two namespaces don't share a cooldown
        var cooldownKey = WithoutGlobal(method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)) + "." + method.Name;

        void Read(IEnumerable<AttributeData> attributes)
        {
            foreach (var attribute in attributes)
            {
                var name = AttributeName(attribute);
                if (name is null || found.ContainsKey(name)) continue;

                string message = NamedString(attribute, "Message");
                if (name == RequireOwnerAttr)
                {
                    found[name] = $"{Checks}.RequireOwner({message})";
                }
                else if (name == RequireRoleAttr && attribute.ConstructorArguments.Length >= 1)
                {
                    var roles = ArrayArgument(attribute.ConstructorArguments[0]).Select(Lit);
                    found[name] = $"{Checks}.RequireRole(new string[] {{ {string.Join(", ", roles)} }}, {message})";
                }
                else if (name == RequireUserIdAttr && attribute.ConstructorArguments.Length >= 1)
                {
                    found[name] = $"{Checks}.RequireUserId({ServersCode(attribute.ConstructorArguments[0]) ?? "new ulong[0]"}, {message})";
                }
                else if (name == RequireUserListAttr && attribute.ConstructorArguments.Length >= 1)
                {
                    found[name] = $"{Checks}.RequireUserList({ListsCode(ArrayArgument(attribute.ConstructorArguments[0])) ?? "new string[0]"}, {message})";
                }
                else if (name == RequireBotPermissionsAttr && attribute.ConstructorArguments.Length >= 1)
                {
                    ulong permissions = Convert.ToUInt64(attribute.ConstructorArguments[0].Value, CultureInfo.InvariantCulture);
                    found[name] = $"{Checks}.RequireBotPermissions({permissions.ToString(CultureInfo.InvariantCulture)}UL, {message})";
                }
                else if (name == CooldownAttr && attribute.ConstructorArguments.Length >= 1)
                {
                    double seconds = Convert.ToDouble(attribute.ConstructorArguments[0].Value, CultureInfo.InvariantCulture);
                    if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0 || seconds > MaxCooldownSeconds)
                    {
                        problems.Add(("SDN034", "[Cooldown] with seconds that can't work",
                            $"Method '{shownHandler}' has a [Cooldown] (its own, its class's or a base class's) of {seconds.ToString("R", CultureInfo.InvariantCulture)} seconds. A cooldown has to be a number of seconds from 0 up to {MaxCooldownSeconds.ToString("R", CultureInfo.InvariantCulture)} (100 years); a negative number would never limit anything, and infinity, NaN and larger values can't be added to the clock."));
                        continue;
                    }
                    object? scope = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Scope").Value.Value;
                    string scopeValue = Convert.ToInt32(scope ?? 0, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                    found[name] = $"{Checks}.Cooldown({Lit(cooldownKey)}, {seconds.ToString("R", CultureInfo.InvariantCulture)}, (global::SimpleDiscordNet.Commands.CooldownScope){scopeValue}, {message})";
                }
            }
        }

        // The method first, then its class and the classes it derives from, then the class it is nested in and its
        // base classes, and so on outwards: the first attribute of a kind wins, so a method's replaces its class's, a
        // derived class's its base class's and a nested class's its outer class's
        Read(method.GetAttributes());
        foreach (var type in ClassChain(method.ContainingType)) Read(type.GetAttributes());

        return found.OrderBy(static c => c.Key == CooldownAttr ? 1 : 0).Select(static c => c.Value).ToList();
    }

    /// <summary>Fully qualified, with nullable reference annotations (EventHandler&lt;Exception?&gt;), for generated fields.</summary>
    private static readonly SymbolDisplayFormat DelegateTypeFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>A fully qualified name without the leading "global::".</summary>
    private static string WithoutGlobal(string name)
        => name.StartsWith("global::", StringComparison.Ordinal) ? name.Substring("global::".Length) : name;

    /// <summary>True if the attribute class is a CheckAttribute (RequireOwner, RequireRole, Cooldown, ServerList and so on).</summary>
    private static bool IsCheckAttribute(INamedTypeSymbol? attribute)
    {
        for (var type = attribute?.BaseType; type is not null; type = type.BaseType)
        {
            if (type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).WithoutGlobalPrefix() == CheckAttr) return true;
        }
        return false;
    }

    /// <summary>True for the code of a [Cooldown] check, as <see cref="ReadChecks"/> writes it.</summary>
    private static bool IsCooldownCheck(string check) => check.StartsWith(Checks + ".Cooldown(", StringComparison.Ordinal);

    /// <summary>A permissions bitset as Discord takes it, a string of the number.</summary>
    private static string PermissionsLit(ulong permissions) => Lit(permissions.ToString(CultureInfo.InvariantCulture));

    /// <summary>True if two commands of one group are registered the same way: global or not, contexts, install types and server lists.</summary>
    private static bool SameGroupSettings(Candidate a, Candidate b)
        => a.Global == b.Global
           && a.Contexts == b.Contexts
           && a.IntegrationTypes == b.IntegrationTypes
           && a.ServerListKey == b.ServerListKey;

    private static string ChecksField(Candidate handler) => ChecksField(handler.Checks);

    private static string ChecksField(IReadOnlyCollection<string> checks)
        => checks.Count == 0
            ? string.Empty
            : $", Checks: new global::SimpleDiscordNet.Commands.CommandCheck[] {{ {string.Join(", ", checks)} }}";

    private static ITypeSymbol WithoutNullable(ITypeSymbol type)
        => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : type;

    private static List<string> EnumMembers(ITypeSymbol type)
        => type.GetMembers().OfType<IFieldSymbol>().Where(static f => f.HasConstantValue).Select(static f => f.Name).ToList();

    /// <summary>
    /// Turns a name like DarkRed into "Dark Red" for showing to users.
    /// </summary>
    private static string SpacedName(string name)
    {
        var sb = new StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1])) sb.Append(' ');
            sb.Append(name[i]);
        }
        return sb.ToString();
    }

    /// <summary>A name as C# code: with @ in front when it is a keyword, such as an enum member called "default".</summary>
    private static string Ident(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string EnumFromString(string source, ITypeSymbol enumType, string fallback, bool nullable)
    {
        string type = enumType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string cast = nullable ? $"({type}?)" : string.Empty;
        var arms = EnumMembers(enumType).Select(m => $"{Lit(m)} => {cast}{type}.{Ident(m)}");
        return $"({source} switch {{ {string.Join(", ", arms)}, _ => {fallback} }})";
    }

    /// <summary>
    /// Reads a handler's return type, so generated code can await it and send it as the reply.
    /// </summary>
    private static (ReturnShape Shape, string? Reply) ReadReturn(IMethodSymbol method)
    {
        if (method.ReturnsVoid) return (ReturnShape.Void, null);

        ITypeSymbol? value = method.ReturnType;
        bool awaitable = false;
        if (method.ReturnType is INamedTypeSymbol named && named.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks" && named.Name is "Task" or "ValueTask")
        {
            awaitable = true;
            value = named.TypeArguments.Length == 1 ? named.TypeArguments[0] : null;
        }

        if (value is null) return (ReturnShape.Awaitable, null);

        string? reply = value.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?') switch
        {
            "string" => "string",
            "global::SimpleDiscordNet.Primitives.EmbedBuilder" or "global::SimpleDiscordNet.EmbedBuilder" => "embed",
            "global::SimpleDiscordNet.MessageBuilder" => "message",
            _ => null
        };

        return (awaitable ? ReturnShape.AwaitableValue : ReturnShape.Value, reply);
    }

    private static string ReplyCode(string? reply)
    {
        return reply switch
        {
            "embed" => "if (_res is not null) await ctx.RespondAsync(embed: _res, ct: ct).ConfigureAwait(false);",
            null => string.Empty,
            _ => "if (_res is not null) await ctx.RespondAsync(_res, ct: ct).ConfigureAwait(false);"
        };
    }

    /// <summary>
    /// Writes the code that calls a handler and awaits it. With replies allowed, a returned string, embed
    /// or message is sent as the response.
    /// </summary>
    private static string CallCode(Candidate handler, string call, bool allowReply = true)
    {
        const string completed = "await global::System.Threading.Tasks.Task.CompletedTask;";
        string? reply = allowReply ? handler.ReplyKind : null;

        return handler.ReturnKind switch
        {
            ReturnShape.Awaitable => $"await {call}.ConfigureAwait(false);",
            ReturnShape.AwaitableValue when reply is null => $"_ = await {call}.ConfigureAwait(false);",
            ReturnShape.AwaitableValue => $"var _res = await {call}.ConfigureAwait(false); {ReplyCode(reply)}",
            ReturnShape.Value when reply is null => $"_ = {call}; {completed}",
            ReturnShape.Value => $"var _res = {call}; {ReplyCode(reply)}",
            _ => $"{call}; {completed}"
        };
    }

    private static string? DefaultCode(IParameterSymbol parameter, ITypeSymbol core)
    {
        if (!parameter.HasExplicitDefaultValue || parameter.ExplicitDefaultValue is null) return null;

        string literal = SymbolDisplay.FormatPrimitive(parameter.ExplicitDefaultValue, quoteStrings: true, useHexadecimalNumbers: false);
        return core.TypeKind == TypeKind.Enum
            ? $"({core.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({literal})"
            : literal;
    }

    /// <summary>
    /// Writes the code that converts a named part of a component ID, or null for an unsupported type.
    /// </summary>
    private static string? TemplateValueCode(string name, ITypeSymbol type)
    {
        const string culture = "global::System.Globalization.CultureInfo.InvariantCulture";
        string value = $"ctx.GetIdValue({Lit(name)})";

        if (type.TypeKind == TypeKind.Enum)
        {
            return EnumFromString(value, type, $"default({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})", nullable: false);
        }

        return type.SpecialType switch
        {
            SpecialType.System_String => $"{value} ?? string.Empty",
            SpecialType.System_Int32 => $"int.Parse({value}!, {culture})",
            SpecialType.System_Int64 => $"long.Parse({value}!, {culture})",
            SpecialType.System_UInt64 => $"ulong.Parse({value}!, {culture})",
            SpecialType.System_Boolean => $"bool.Parse({value}!)",
            _ => null
        };
    }

    /// <summary>Discord's longest custom ID: "1-100 characters" (components reference; modal custom_id in receiving-and-responding.mdx).</summary>
    private const int MaxCustomIdLength = 100;

    /// <summary>A modal's title: "max 45 characters" (receiving-and-responding.mdx, Modal).</summary>
    private const int MaxModalTitle = 45;

    /// <summary>A string select's options: "max 25" (components reference, String Select).</summary>
    private const int MaxSelectOptions = 25;

    /// <summary>A Label component's text: "max 45 characters" (components reference, Label).</summary>
    private const int MaxFieldLabel = 45;

    /// <summary>A Label component's description: "max 100 characters" (components reference, Label).</summary>
    private const int MaxFieldDescription = 100;

    /// <summary>The start of the custom IDs the library's own interactive buttons use (InteractiveSessions).</summary>
    private const string ReservedIdPrefix = "sdn~";

    /// <summary>The fixed text of a template ID such as "vote:{pollId}": everything outside the {name} parts.</summary>
    private static int TemplateLiteralLength(string template)
    {
        int length = template.Length;
        foreach (string name in TemplateNames(template)) length -= name.Length + 2;
        return length;
    }

    private static List<string> TemplateNames(string template)
    {
        var names = new List<string>();
        int position = 0;
        while (true)
        {
            int open = template.IndexOf('{', position);
            int close = open < 0 ? -1 : template.IndexOf('}', open);
            if (close < 0) return names;
            names.Add(template.Substring(open + 1, close - open - 1));
            position = close + 1;
        }
    }

    /// <summary>
    /// True if a template has two parts with no fixed text between them ("{a}{b}"), which no ID can be split into.
    /// </summary>
    private static bool HasAdjacentPlaceholders(string template)
    {
        int position = 0;
        bool first = true;
        while (true)
        {
            int open = template.IndexOf('{', position);
            int close = open < 0 ? -1 : template.IndexOf('}', open);
            if (close < 0) return false;
            if (!first && open == position) return true;
            first = false;
            position = close + 1;
        }
    }

    /// <summary>
    /// True if a method returns autocomplete suggestions: something that is an IEnumerable&lt;CommandChoice&gt;, or a
    /// Task or ValueTask of one.
    /// </summary>
    private static bool ReturnsChoices(IMethodSymbol method, Compilation compilation)
    {
        if (method.ReturnsVoid) return false;

        ITypeSymbol? value = method.ReturnType;
        if (value is INamedTypeSymbol named && named.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks" && named.Name is "Task" or "ValueTask")
            value = named.TypeArguments.Length == 1 ? named.TypeArguments[0] : null;
        if (value is null) return false;

        var choice = compilation.GetTypeByMetadataName("SimpleDiscordNet.Models.CommandChoice");
        if (choice is null) return true; // the library isn't referenced: nothing to compare with, and nothing to report
        var choices = compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T).Construct(choice);
        return value.IsReferenceType && compilation.HasImplicitConversion(value, choices);
    }

    /// <summary>
    /// Returns the event an attribute listens for. [OnEvent] names it, and shortcuts like [OnMemberJoined] are named after it.
    /// </summary>
    private static string? ReadEventName(AttributeData attribute)
    {
        if (attribute.AttributeClass is not { } type) return null;

        if (AttributeName(attribute) == OnEventAttr)
            return attribute.ConstructorArguments.Length >= 1 ? attribute.ConstructorArguments[0].Value as string : null;

        // Only the library defines shortcuts (their base's constructor is private protected), so the name is reliable
        if (type.BaseType?.ToDisplayString() != EventAttrBase) return null;

        // The shortcut's name is the event's name, except where the event has a longer one
        string name = ShortcutName(type.Name);
        return name == "DirectMessage" ? "DirectMessageReceived" : name;
    }

    /// <summary>
    /// The component type a handler attribute is for (Discord's numbers: 2 button, 3 string select, 5 user select,
    /// 6 role select, 7 mentionable select, 8 channel select), or null for any: each shortcut attribute sets its own,
    /// and a ComponentType named argument (set after the constructor) wins over either.
    /// </summary>
    private static int? ComponentTypeOf(AttributeData attribute, string? name)
    {
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == "ComponentType")
                return argument.Value.Value is { } value ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : null;
        }
        return name switch
        {
            ButtonHandlerAttr => 2,
            SelectMenuHandlerAttr => 3,
            UserSelectHandlerAttr => 5,
            RoleSelectHandlerAttr => 6,
            MentionableSelectHandlerAttr => 7,
            ChannelSelectHandlerAttr => 8,
            _ => null
        };
    }

    private static LocalizedText? ReadLocalized(AttributeData attribute)
    {
        if (AttributeName(attribute) != LocalizedAttr || attribute.ConstructorArguments.Length < 2) return null;
        return new LocalizedText
        {
            Locale = attribute.ConstructorArguments[0].Value as string ?? string.Empty,
            Name = attribute.ConstructorArguments[1].Value as string ?? string.Empty,
            Description = attribute.ConstructorArguments.Length >= 3 ? attribute.ConstructorArguments[2].Value as string : null
        };
    }

    /// <summary>U+2028 and U+2029: they end a line in C# source, so a literal can't hold them as they are.</summary>
    private const char LineSeparator = (char)0x2028;
    private const char ParagraphSeparator = (char)0x2029;

    /// <summary>
    /// Writes a value as a C# string literal, or null. Every string the generator puts into code goes through this.
    /// Escapes what a literal can't hold as it is: quotes, backslashes, line breaks (CR, LF, U+0085, U+2028, U+2029),
    /// other control characters and lone surrogates, so the value stays the same and nothing ends the literal early.
    /// </summary>
    private static string Lit(string? value)
    {
        if (value is null) return "null";
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                default:
                    bool pairedSurrogate = char.IsHighSurrogate(c) ? i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])
                        : char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(value[i - 1]);
                    bool lineBreak = c == LineSeparator || c == ParagraphSeparator;
                    if (char.IsControl(c) || lineBreak || (char.IsSurrogate(c) && !pairedSurrogate))
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static string OptionalInt(int value) => value > 0 ? value.ToString(CultureInfo.InvariantCulture) : "null";

    private static string NamedString(AttributeData attribute, string name)
        => attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value is string value ? Lit(value) : "null";

    private static int NamedInt(AttributeData attribute, string name)
        => attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value is int value ? value : 0;

    private static bool? NamedBool(AttributeData attribute, string name)
        => attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value is bool value ? value : null;

    /// <summary>Code for an attribute's server list, or null when it is empty (every server).</summary>
    private static string? ServersCode(TypedConstant constant)
    {
        if (constant.Kind != TypedConstantKind.Array || constant.Values.IsDefaultOrEmpty) return null;
        var ids = constant.Values.Select(static v => Convert.ToUInt64(v.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) + "UL");
        return "new ulong[] { " + string.Join(", ", ids) + " }";
    }

    /// <summary>Code for named list names (new string[] { "a" }), or null when there are none.</summary>
    private static string? ListsCode(IEnumerable<string> names)
    {
        var kept = names.Where(static n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return kept.Count == 0 ? null : "new string[] { " + string.Join(", ", kept.Select(Lit)) + " }";
    }

    /// <summary>
    /// Reads a [ServerList] attribute into the list of names. Returns false when the attribute has no name that isn't
    /// blank ([ServerList], [ServerList("")]): it would limit nothing, which is reported (SDN033).
    /// </summary>
    private static bool ReadServerList(AttributeData attribute, List<string> lists, ref string? message)
    {
        string[] names = attribute.ConstructorArguments.Length >= 1 ? ArrayArgument(attribute.ConstructorArguments[0]) : [];
        lists.AddRange(names);
        if (attribute.NamedArguments.FirstOrDefault(a => a.Key == "Message").Value.Value is string text) message = text;
        return names.Any(static n => !string.IsNullOrWhiteSpace(n));
    }

    /// <summary>
    /// The type and the types it derives from, nearest first, without object: where a check attribute on a class is
    /// looked for (CheckAttribute is inherited, as its AttributeUsage says). A class nested inside another is not
    /// derived from it, so the outer class's attributes don't reach it.
    /// </summary>
    private static IEnumerable<INamedTypeSymbol> WithBaseTypes(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            yield return current;
    }

    /// <summary>
    /// The type, then the types it derives from, then the type it is nested in and the types that one derives from, and so
    /// on outwards, nearest first, without object: where a check attribute is looked for. A class nested in another
    /// has the outer class's checks too.
    /// </summary>
    private static IEnumerable<INamedTypeSymbol> ClassChain(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? outer = type; outer is not null; outer = outer.ContainingType)
        {
            foreach (var chained in WithBaseTypes(outer)) yield return chained;
        }
    }

    /// <summary>The most seconds a [Cooldown] can have (100 years): more can't be added to the clock's time. The same limit as CommandChecks.MaxCooldownSeconds. The least is 0: a negative number never limits anything.</summary>
    private const double MaxCooldownSeconds = 100d * 365 * 24 * 60 * 60;

    /// <summary>Where a command is registered and used, as set by [Global] and [UserInstallable] on a method or a class.</summary>
    private sealed class Availability
    {
        public bool Marked;
        public bool Global;
        public bool AllowDMs;
        public bool UserInstallable;

        public void Read(AttributeData attribute, string? name)
        {
            if (name == GlobalAttr)
            {
                Marked = Global = true;
                if (NamedBool(attribute, "AllowDMs") == true) AllowDMs = true;
            }
            else if (name == UserInstallableAttr)
            {
                Marked = Global = UserInstallable = true;
            }
        }

        /// <summary>Discord's interaction contexts: 0 servers, 1 DMs with the bot, 2 private channels. Servers only by default.</summary>
        public string Contexts => UserInstallable ? "0, 1, 2" : AllowDMs ? "0, 1" : "0";

        /// <summary>Discord's installation contexts: 0 server install, 1 user install; null leaves the app's setting.</summary>
        public string? IntegrationTypes => UserInstallable ? "0, 1" : null;
    }

    private static string[] ArrayArgument(TypedConstant constant)
        => constant.Kind == TypedConstantKind.Array && !constant.Values.IsDefault
            ? constant.Values.Select(static v => v.Value as string ?? string.Empty).ToArray()
            : [];

    private static (string Label, string Value) SplitOption(string option)
    {
        int separator = option.IndexOf(':');
        return separator > 0 ? (option.Substring(0, separator), option.Substring(separator + 1)) : (option, option);
    }

    private static ModalFormCandidate? GetModalForm(GeneratorSyntaxContext ctx)
    {
        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node) is not INamedTypeSymbol type) return null;

        var modal = type.GetAttributes().FirstOrDefault(a => AttributeName(a) == ModalAttr);
        if (modal is null) return null;

        var fields = new List<ModalField>();
        var problems = new List<string>();
        var markedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            var fieldAttr = property.GetAttributes().FirstOrDefault(a => AttributeName(a)?.StartsWith(ModalAttrPrefix, StringComparison.Ordinal) == true);
            if (fieldAttr is null) continue;
            markedNames.Add(property.Name);

            ModalField? field = ReadModalField(property, fieldAttr);
            // A static property can't be set in the object initializer the generated code uses
            if (field is null || property.IsStatic || !IsReachableFromGeneratedCode(property.SetMethod) || (field.ReadsProperty && !IsReachableFromGeneratedCode(property.GetMethod)))
                problems.Add($"{property.Name} ({property.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)})");
            else
                fields.Add(field);
        }

        string id = (modal.NamedArguments.FirstOrDefault(a => a.Key == "Id").Value.Value as string) ?? type.Name;
        string title = modal.ConstructorArguments.Length >= 1 ? modal.ConstructorArguments[0].Value as string ?? type.Name : type.Name;

        // Discord's modal: "custom_id ... 1-100 characters", "title ... max 45 characters" (receiving-and-responding.mdx,
        // Modal; the number of fields is SDN007); a string select's "options ... max 25" (components reference, String
        // Select); each field's Label component: "The label text; max 45 characters" and "An optional description text
        // for the label; max 100 characters" (components reference, Label)
        var limits = new List<string>();
        foreach (var field in fields.Where(static f => TextLength(f.Label) > MaxFieldLabel))
            limits.Add($"field {field.PropertyName} has a label of {TextLength(field.Label)} characters; Discord allows {MaxFieldLabel}");
        foreach (var field in fields.Where(static f => f.Description is not null && TextLength(f.Description) > MaxFieldDescription))
            limits.Add($"field {field.PropertyName} has a description of {TextLength(field.Description!)} characters; Discord allows {MaxFieldDescription}");
        if (id.Length is 0 or > MaxCustomIdLength)
            limits.Add($"its Id \"{id}\" has {id.Length} characters; Discord takes 1 to {MaxCustomIdLength}");
        if (id.StartsWith(ReservedIdPrefix, StringComparison.Ordinal))
            limits.Add($"its Id \"{id}\" starts with \"{ReservedIdPrefix}\", which the library's own buttons use");
        if (TextLength(title) is 0 or > MaxModalTitle)
            limits.Add($"its title has {TextLength(title)} characters; Discord takes 1 to {MaxModalTitle}");
        foreach (var field in fields.Where(static f => f.OptionCount > MaxSelectOptions))
            limits.Add($"field {field.PropertyName} has {field.OptionCount} options; Discord allows {MaxSelectOptions}");

        return new ModalFormCandidate
        {
            TypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            DisplayName = type.Name,
            Location = LocationInfo.From(type.Locations.FirstOrDefault()),
            Id = id,
            Title = title,
            HasDefaultCtor = FormConstructor(type) is not null,
            TypeProblem = FormTypeProblem(type, markedNames),
            Fields = new EquatableArray<ModalField>(fields),
            Problems = new EquatableArray<string>(problems),
            Limits = new EquatableArray<string>(limits)
        };
    }

    private const string EntityNamespacePrefix = "global::SimpleDiscordNet.Entities.";

    private static readonly HashSet<string> EntityTypeSimpleNames = new(StringComparer.Ordinal) { "DiscordUser", "DiscordMember", "DiscordChannel", "DiscordRole", "Attachment" };

    /// <summary>
    /// The option type name (User, Member, Channel, Role or Attachment) if the full name (global:: form) is the library's
    /// own entity type of that name, else null.
    /// </summary>
    private static string? EntityOptionType(string fullName)
    {
        if (!fullName.StartsWith(EntityNamespacePrefix, StringComparison.Ordinal)) return null;
        return fullName.Substring(EntityNamespacePrefix.Length) switch
        {
            "DiscordUser" => "User",
            "DiscordMember" => "Member",
            "DiscordChannel" => "Channel",
            "DiscordRole" => "Role",
            "Attachment" => "Attachment",
            _ => null
        };
    }

    /// <summary>
    /// The parameterless constructor the generated code calls (<c>new Form { ... }</c>): public, internal or protected
    /// internal. A private, protected or private protected one is out of its reach. Null if there is none.
    /// </summary>
    private static IMethodSymbol? FormConstructor(INamedTypeSymbol type)
        => type.InstanceConstructors.FirstOrDefault(static c => c.Parameters.Length == 0 && IsReachable(c.DeclaredAccessibility));

    private static bool IsReachable(Accessibility accessibility)
        => accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;

    /// <summary>
    /// Why generated code in another class of the same assembly can't use a modal form class, or null if it can: the
    /// class or a class it is in is private, protected or file-local, the class is generic, abstract or static, or it
    /// has a <c>required</c> member that is not a modal field (the object initializer would have to set it) and no
    /// constructor that sets the required members. Reported as SDN036 instead of compiler errors in the generated file.
    /// </summary>
    private static string? FormTypeProblem(INamedTypeSymbol type, HashSet<string> markedNames)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            string where = ReferenceEquals(current, type) ? "is" : $"is in '{current.Name}', which is";
            if (!IsReachable(current.DeclaredAccessibility))
                return $"{where} private or protected. Make the class public or internal.";
            if (current.IsFileLocal)
                return $"{where} file-local. Generated code is in another file.";
            if (current.IsGenericType)
                return $"{where} generic. Modal forms can't have type parameters.";
        }
        if (type.IsAbstract || type.IsStatic)
            return "is abstract, static or an interface, so it can't be created. Make it a class that isn't abstract or static.";

        // The generated code sets the properties that have a field attribute and nothing else, so another required
        // member fails to compile, unless the constructor says it sets the required members
        if (FormConstructor(type)?.GetAttributes().Any(static a => a.AttributeClass?.Name == "SetsRequiredMembersAttribute") != true)
        {
            for (INamedTypeSymbol? current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            {
                foreach (var member in current.GetMembers())
                {
                    bool required = member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true };
                    if (required && !(ReferenceEquals(current, type) && markedNames.Contains(member.Name)))
                        return $"has a required member '{member.Name}' that isn't a modal field, so the generated code can't create it. Remove 'required', or give it a modal field attribute.";
                }
            }
        }
        return null;
    }

    /// <summary>
    /// True if the generated code, a class of its own in the same assembly, can call this accessor: public, internal or
    /// protected internal. A private or protected one (or private protected, which only the form's own and derived
    /// classes reach) would be a compiler error inside the generated file. An init accessor is fine: the generated
    /// code sets it in an object initializer.
    /// </summary>
    private static bool IsReachableFromGeneratedCode(IMethodSymbol? accessor)
        => accessor is not null && IsReachable(accessor.DeclaredAccessibility);

    /// <summary>True if the property's type, or its array's element type, is the library's Attachment and not another class of that name.</summary>
    private static bool IsLibraryAttachment(ITypeSymbol type)
    {
        var element = type is IArrayTypeSymbol array ? array.ElementType : type;
        return element.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?') == EntityNamespacePrefix + "Attachment";
    }

    private static ModalField? ReadModalField(IPropertySymbol property, AttributeData attribute)
    {
        string kind = AttributeName(attribute)!.Substring(ModalAttrPrefix.Length).Replace("Attribute", string.Empty);
        string id = Lit(property.Name);
        string typeName = property.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat).TrimEnd('?');
        bool isNullable = property.NullableAnnotation == NullableAnnotation.Annotated || property.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
        bool isArray = typeName.EndsWith("[]", StringComparison.Ordinal);
        string elementType = isArray ? typeName.Substring(0, typeName.Length - 2) : typeName;
        const string prims = "global::SimpleDiscordNet.Primitives";

        string label = attribute.ConstructorArguments.Length >= 1 ? attribute.ConstructorArguments[0].Value as string ?? property.Name : property.Name;
        bool required = !isNullable;
        string[] options = attribute.ConstructorArguments.Length >= 2 ? ArrayArgument(attribute.ConstructorArguments[1]) : [];
        string selectOptions = string.Join(", ", options.Select(SplitOption).Select(o => $"new {prims}.SelectOption({Lit(o.Label)}, {Lit(o.Value)})"));
        string choiceOptions = string.Join(", ", options.Select(SplitOption).Select(o => $"new {prims}.ChoiceOption({Lit(o.Label)}, {Lit(o.Value)})"));
        string requiredText = required ? "true" : "false";
        string placeholder = NamedString(attribute, "Placeholder");

        string component;
        string bind;
        switch (kind)
        {
            case "Text" when typeName == "string":
                required = NamedBool(attribute, "Required") ?? required;
                component = $"new {prims}.TextInput({id}, null, {(NamedBool(attribute, "Paragraph") == true ? "2" : "1")}, {OptionalInt(NamedInt(attribute, "MinLength"))}, {OptionalInt(NamedInt(attribute, "MaxLength"))}, {(required ? "true" : "false")}, initial?.{Ident(property.Name)}, {placeholder})";
                bind = isNullable ? $"ctx.GetModalValue({id})" : $"ctx.GetModalValue({id}) ?? string.Empty";
                break;

            case "Select" when elementType == "string" && options.Length > 0:
                component = isArray
                    ? $"new {prims}.StringSelect({id}, new {prims}.SelectOption[] {{ {selectOptions} }}, {placeholder}, {(required ? 1 : 0)}, {options.Length}) {{ required = {requiredText} }}"
                    : $"new {prims}.StringSelect({id}, new {prims}.SelectOption[] {{ {selectOptions} }}, {placeholder}) {{ required = {requiredText} }}";
                bind = isArray ? $"ctx.GetModalValues({id})" : isNullable ? $"ctx.GetModalValue({id})" : $"ctx.GetModalValue({id}) ?? string.Empty";
                break;

            case "Radio" when typeName == "string" && options.Length > 0:
                component = $"new {prims}.RadioGroup({id}, new {prims}.ChoiceOption[] {{ {choiceOptions} }}, {requiredText})";
                bind = isNullable ? $"ctx.GetModalValue({id})" : $"ctx.GetModalValue({id}) ?? string.Empty";
                break;

            case "Checkboxes" when typeName == "string[]" && options.Length > 0:
                component = $"new {prims}.CheckboxGroup({id}, new {prims}.ChoiceOption[] {{ {choiceOptions} }}, {requiredText}, {(required ? "null" : "0")})";
                bind = $"ctx.GetModalValues({id})";
                break;

            case "Checkbox" when typeName == "bool":
                component = $"new {prims}.Checkbox({id}, initial?.{Ident(property.Name)})";
                bind = $"ctx.GetModalBool({id})";
                break;

            case "UserSelect" when elementType == "ulong":
            case "RoleSelect" when elementType == "ulong":
            case "ChannelSelect" when elementType == "ulong":
                int maxValues = NamedInt(attribute, "MaxValues");
                string max = isArray ? (maxValues > 0 ? maxValues : 25).ToString(CultureInfo.InvariantCulture) : "null";
                string channelTypes = kind == "ChannelSelect" ? "null, " : string.Empty;
                component = $"new {prims}.{kind}({id}, {channelTypes}{placeholder}, null, {max}) {{ required = {requiredText} }}";
                bind = isArray ? $"ctx.GetModalIds({id})" : isNullable ? $"ctx.GetModalId({id})" : $"ctx.GetModalId({id}) ?? 0UL";
                break;

            case "File" when elementType == "Attachment" && IsLibraryAttachment(property.Type):
                int maxFiles = NamedInt(attribute, "MaxFiles");
                if (maxFiles == 0 && isArray) maxFiles = 10;
                string[] fileTypes = attribute.NamedArguments.Where(static a => a.Key == "FileTypes").Select(static a => ArrayArgument(a.Value)).FirstOrDefault() ?? [];
                string fileTypesText = fileTypes.Length > 0 ? "new string[] { " + string.Join(", ", fileTypes.Select(Lit)) + " }" : "null";
                component = $"new {prims}.FileUpload({id}, {requiredText}, null, {OptionalInt(maxFiles)}, {fileTypesText})";
                bind = isArray
                    ? $"ctx.GetModalFiles({id})"
                    : isNullable
                        ? $"global::System.Linq.Enumerable.FirstOrDefault(ctx.GetModalFiles({id}))"
                        : $"global::System.Linq.Enumerable.First(ctx.GetModalFiles({id}))";
                break;

            default:
                return null;
        }

        return new ModalField
        {
            PropertyName = property.Name,
            // Only a string select's limit is checked: "options ... max 25" (components reference, String Select)
            OptionCount = kind == "Select" ? options.Length : 0,
            Label = label,
            Description = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Description").Value.Value as string,
            ComponentCode = component,
            BindCode = bind,
            // Only a text input and a checkbox take the form's current value (initial?.Name); no other field reads the getter
            ReadsProperty = kind is "Text" or "Checkbox"
        };
    }

    private static Candidate? GetCandidate(GeneratorSyntaxContext ctx)
    {
        var methodSyntax = (MethodDeclarationSyntax)ctx.Node;
        if (ctx.SemanticModel.GetDeclaredSymbol(methodSyntax) is not IMethodSymbol ms)
            return null;

        bool isSlash = false;
        bool isComponent = false;
        bool isAutocomplete = false;
        int? contextMenuType = null;
        string? slashName = null;
        string? slashDescription = null;
        bool autoDefer = true;
        bool methodHasNoDefer = false;
        bool deferEphemeral = false;
        ulong? requiredPermissions = null;
        string? componentId = null;
        bool componentPrefix = false;
        string? autocompleteCommandName = null;
        string? autocompleteOptionName = null;
        bool isModalHandler = false;
        bool isErrorHandler = false;
        var eventNames = new List<string>();
        var ownerEvents = new List<(string Kind, string? Filter)>();
        var problems = new List<(string Id, string Title, string Message)>();
        var methodAvailability = new Availability();
        var classAvailability = new Availability();
        var localizations = new List<LocalizedText>();
        var groupLocalizations = new List<LocalizedText>();
        var methodLists = new List<string>();
        var classLists = new List<string>();
        // The message of the method's own [ServerList], and the one of the class's (or a base class's): each goes with its own list
        string? listMessage = null;
        string? classListMessage = null;
        // True when a [ServerList] that applies to this method has no list name that isn't blank (SDN033)
        bool listWithoutName = false;
        // The component handler attributes: each one's ID, whether it is a prefix, and the component type it is for
        var componentRoutes = new List<(string? Id, bool Prefix, int? Type)>();

        foreach (var ad in ms.GetAttributes())
        {
            var name = ad.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).WithoutGlobalPrefix();
            methodAvailability.Read(ad, name);
            if (ReadLocalized(ad) is { } localized) localizations.Add(localized);
            if (name == ServerListAttr && !ReadServerList(ad, methodLists, ref listMessage))
                listWithoutName = true;

            string? eventName = ReadEventName(ad);
            if (ad.AttributeClass?.BaseType?.ToDisplayString() == OwnerEventAttr)
            {
                string kind = ShortcutName(ad.AttributeClass.Name);
                string? filter = ad.ConstructorArguments.Length >= 1 ? ad.ConstructorArguments[0].Value as string : null;
                ownerEvents.Add((kind, string.IsNullOrWhiteSpace(filter) ? null : filter));
            }
            else if (eventName is not null)
            {
                eventNames.Add(eventName);
            }
            else if (name == OnCommandErrorAttr)
            {
                isErrorHandler = true;
            }
            else if (name == ModalHandlerAttr)
            {
                isModalHandler = true;
                isComponent = true;
            }
            else if (name == SlashAttr)
            {
                isSlash = true;
                if (ad.ConstructorArguments.Length >= 1)
                    slashName = ad.ConstructorArguments[0].Value as string;
                if (ad.ConstructorArguments.Length >= 2)
                    slashDescription = ad.ConstructorArguments[1].Value as string;
            }
            else if (name == ComponentAttr ||
                     name == ButtonHandlerAttr ||
                     name == SelectMenuHandlerAttr ||
                     name == UserSelectHandlerAttr ||
                     name == RoleSelectHandlerAttr ||
                     name == ChannelSelectHandlerAttr ||
                     name == MentionableSelectHandlerAttr)
            {
                // Each attribute is its own route to the method: a method may handle several IDs
                isComponent = true;
                string? routeId = ad.ConstructorArguments.Length >= 1 ? ad.ConstructorArguments[0].Value as string : null;
                bool routePrefix = ad.ConstructorArguments.Length >= 2 && ad.ConstructorArguments[1].Value is true;
                componentRoutes.Add((routeId, routePrefix, ComponentTypeOf(ad, name)));
                if (componentId is null)
                {
                    componentId = routeId;
                    componentPrefix = routePrefix;
                }
            }
            else if (name == NoDeferAttr)
            {
                methodHasNoDefer = true;
                autoDefer = false; // [NoDefer] disables auto-defer
            }
            else if (name == EphemeralAttr)
            {
                deferEphemeral = true; // [Ephemeral] makes auto-defer use ephemeral: true
            }
            else if (name == RequirePermissionsAttr)
            {
                if (ad.ConstructorArguments.Length >= 1)
                {
                    var val = ad.ConstructorArguments[0].Value;
                    if (val is ulong u)
                        requiredPermissions = u;
                    else if (val is long l)
                        requiredPermissions = (ulong)l;
                    else if (val is int i)
                        requiredPermissions = (ulong)i;
                }
            }
            else if (name == UserContextMenuAttr)
            {
                contextMenuType = 2;
                if (ad.ConstructorArguments.Length >= 1)
                    slashName = ad.ConstructorArguments[0].Value as string;
            }
            else if (name == MessageContextMenuAttr)
            {
                contextMenuType = 3;
                if (ad.ConstructorArguments.Length >= 1)
                    slashName = ad.ConstructorArguments[0].Value as string;
            }
            else if (name == AutocompleteAttr)
            {
                isAutocomplete = true;
                if (ad.ConstructorArguments.Length >= 1)
                    autocompleteCommandName = ad.ConstructorArguments[0].Value as string;
                if (ad.ConstructorArguments.Length >= 2)
                    autocompleteOptionName = ad.ConstructorArguments[1].Value as string;
            }
        }

        if (!isSlash && !isComponent && contextMenuType is null && !isAutocomplete && eventNames.Count == 0 && !isErrorHandler && ownerEvents.Count == 0) return null;

        // Group attributes on containing type
        string? groupName = null;
        string? groupDescription = null;
        string? subGroupName = null;
        string? subGroupDescription = null;
        if (ms.ContainingType is { } ct)
        {
            bool classHasServerList = false;
            bool classHasGlobal = false;
            bool classHasUserInstallable = false;
            foreach (var ad in ct.GetAttributes())
            {
                var name = ad.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).WithoutGlobalPrefix();
                classAvailability.Read(ad, name);
                if (name == GlobalAttr) classHasGlobal = true;
                else if (name == UserInstallableAttr) classHasUserInstallable = true;
                if (ReadLocalized(ad) is { } localized) groupLocalizations.Add(localized);
                if (name == ServerListAttr)
                {
                    string? classMessage = null;
                    classHasServerList = true;
                    if (!ReadServerList(ad, classLists, ref classMessage)) listWithoutName = true;
                    classListMessage ??= classMessage;
                }

                if (name == SlashGroupAttr)
                {
                    if (ad.ConstructorArguments.Length >= 1)
                        groupName = ad.ConstructorArguments[0].Value as string;
                    if (ad.ConstructorArguments.Length >= 2)
                        groupDescription = ad.ConstructorArguments[1].Value as string;
                }
                else if (name == SlashSubGroupAttr)
                {
                    if (ad.ConstructorArguments.Length >= 1)
                        subGroupName = ad.ConstructorArguments[0].Value as string;
                    if (ad.ConstructorArguments.Length >= 2)
                        subGroupDescription = ad.ConstructorArguments[1].Value as string;
                }
                // Check for [NoDefer] on the class level (only if method didn't have explicit [NoDefer])
                else if (name == NoDeferAttr && !methodHasNoDefer)
                {
                    autoDefer = false; // [NoDefer] disables auto-defer
                }
                // Check for [Ephemeral] on the class level
                else if (name == EphemeralAttr && !deferEphemeral)
                {
                    deferEphemeral = true; // Class-level [Ephemeral]
                }
            }

            // [Global] and [UserInstallable] are inherited (as their AttributeUsage says): a class takes each from its nearest
            // base class that has it, so a derived class's own replaces its base class's
            foreach (var baseType in WithBaseTypes(ct).Skip(1))
            {
                foreach (var ad in baseType.GetAttributes())
                {
                    var name = AttributeName(ad);
                    if (name == GlobalAttr && !classHasGlobal)
                    {
                        classHasGlobal = true;
                        classAvailability.Read(ad, name);
                    }
                    else if (name == UserInstallableAttr && !classHasUserInstallable)
                    {
                        classHasUserInstallable = true;
                        classAvailability.Read(ad, name);
                    }
                }
            }

            // [ServerList] is a check attribute: a class with none of its own takes the nearest one of its base classes,
            // then of the class it is nested in and that class's base classes
            if (!classHasServerList)
            {
                foreach (var baseType in ClassChain(ct).Skip(1))
                {
                    var inherited = baseType.GetAttributes().FirstOrDefault(static a => AttributeName(a) == ServerListAttr);
                    if (inherited is null) continue;

                    string? baseMessage = null;
                    if (!ReadServerList(inherited, classLists, ref baseMessage)) listWithoutName = true;
                    classListMessage ??= baseMessage;
                    break;
                }
            }
        }

        // Detect whether the first parameter is our InteractionContext type. Be tolerant to Roslyn's
        // fully-qualified formatting (global:: prefix) and nullable annotations.
        bool hasContext = false;
        int paramStartIndex = 0;
        if (ms.Parameters.Length > 0)
        {
            var p0 = ms.Parameters[0].Type;
            var p0Display = p0.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                .WithoutGlobalPrefix()
                .TrimEnd('?');
            if (p0Display == "SimpleDiscordNet.Commands.InteractionContext")
            {
                hasContext = true;
                paramStartIndex = 1; // Options start after context
            }
            else if (p0.Name == "InteractionContext")
            {
                // Fallback: rely on short name match to be resilient if formats differ
                hasContext = true;
                paramStartIndex = 1;
            }
        }

        // Event handlers take the event's data, or nothing
        bool eventTakesData = ms.Parameters.Length == 1;
        var eventDelegateTypes = new List<string>();
        if (eventNames.Count > 0)
        {
            var events = ctx.SemanticModel.Compilation.GetTypeByMetadataName(DiscordEventsType);
            foreach (string eventName in eventNames)
            {
                var symbol = events?.GetMembers(eventName).OfType<IEventSymbol>().FirstOrDefault(static e => e.DeclaredAccessibility == Accessibility.Public);
                var expected = (symbol?.Type as INamedTypeSymbol)?.TypeArguments.FirstOrDefault();
                // The handler is kept in a field of the event's own type, so it can be taken off again (RemoveCommands)
                eventDelegateTypes.Add(symbol is null
                    ? string.Empty
                    : symbol.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(DelegateTypeFormat));
                string shown = $"{ms.ContainingType.Name}.{ms.Name}";

                if (symbol is null)
                {
                    problems.Add(("SDN011", "Unknown event", $"Method '{shown}' listens for '{eventName}', which isn't an event on DiscordEvents."));
                }
                else if (ms.Parameters.Length > 1 || (eventTakesData && (expected is null || !SymbolEqualityComparer.Default.Equals(WithoutNullable(ms.Parameters[0].Type), WithoutNullable(expected)))))
                {
                    string wanted = expected?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "no";
                    problems.Add(("SDN011", "Wrong event handler parameters", $"Method '{shown}' handles '{eventName}', so it should take {wanted} parameter or none."));
                }
            }
        }

        // Owner-only handlers take the bot, the event's data, both (in that order), or nothing
        string ownerArguments = string.Empty;
        foreach (var (kind, _) in ownerEvents)
        {
            string shown = $"{ms.ContainingType.Name}.{ms.Name}";
            if (!OwnerEventSources.TryGetValue(kind, out var source))
            {
                problems.Add(("SDN016", "Unknown owner event", $"Method '{shown}' uses an owner-only event attribute this generator doesn't know ('{kind}')."));
                continue;
            }
            var container = ctx.SemanticModel.Compilation.GetTypeByMetadataName(source.Type);
            var symbol = container?.GetMembers(source.Event).OfType<IEventSymbol>().FirstOrDefault();
            var expected = (symbol?.Type as INamedTypeSymbol)?.TypeArguments.FirstOrDefault();
            var arguments = new List<string>();
            bool fits = expected is not null && ms.Parameters.Length <= 2;
            for (int i = 0; fits && i < ms.Parameters.Length; i++)
            {
                var type = WithoutNullable(ms.Parameters[i].Type);
                if (i == 0 && type.ToDisplayString() == DiscordBotType) arguments.Add("_bot");
                else if (i == ms.Parameters.Length - 1 && SymbolEqualityComparer.Default.Equals(type, WithoutNullable(expected!)))
                    arguments.Add($"({expected!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})_o");
                else fits = false;
            }
            if (!fits)
            {
                string wanted = expected?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "its event's data";
                problems.Add(("SDN016", "Wrong owner event handler parameters", $"Method '{shown}' handles '{kind}', so it should take DiscordBot, {wanted}, both in that order, or nothing."));
            }
            else
            {
                ownerArguments = string.Join(", ", arguments);
            }
        }

        if (isErrorHandler && (ms.Parameters.Length != 2
            || ms.Parameters[0].Type.ToDisplayString().TrimEnd('?') != InteractionContextType
            || ms.Parameters[1].Type.ToDisplayString().TrimEnd('?') != "System.Exception"))
        {
            problems.Add(("SDN012", "Wrong error handler parameters", $"Method '{ms.ContainingType.Name}.{ms.Name}' uses [OnCommandError], so it must take an InteractionContext and an Exception."));
        }

        // [ShardContext] fills a ShardInfo? parameter of any interaction handler with what the bot's owner shares for
        // the server, or null. It is the only way handler code sees shard data.
        bool takesShardContext = isSlash || isComponent || contextMenuType is not null || isAutocomplete;
        foreach (var parameter in ms.Parameters.Where(static p => p.GetAttributes().Any(static a => AttributeName(a) == ShardContextAttr)))
        {
            string shown = $"{ms.ContainingType.Name}.{ms.Name}";
            if (!takesShardContext || eventNames.Count > 0 || isErrorHandler)
            {
                problems.Add(("SDN013", "[ShardContext] outside an interaction handler",
                    $"Parameter '{parameter.Name}' of '{shown}' uses [ShardContext], which works on slash, menu, button, select, modal and autocomplete handlers."));
            }
            else if (WithoutNullable(parameter.Type).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).WithoutGlobalPrefix() != ShardInfoType)
            {
                problems.Add(("SDN013", "[ShardContext] needs a ShardInfo? parameter",
                    $"Parameter '{parameter.Name}' of '{shown}' uses [ShardContext], so its type must be ShardInfo?."));
            }
            else if (parameter.Type.NullableAnnotation == NullableAnnotation.NotAnnotated)
            {
                problems.Add(("SDN013", "[ShardContext] parameter must be nullable",
                    $"Parameter '{parameter.Name}' of '{shown}' uses [ShardContext], so declare it ShardInfo? : it is null unless the bot's owner shares shard data for the server."));
            }
        }

        // Parameters of a component handler bind to the named parts of its ID
        // A modal handler's form is the first parameter (after the context and any [ShardContext]) whose class is marked [Modal]
        string? modalFormType = null;
        IParameterSymbol? formParameter = null;
        if (isModalHandler)
        {
            formParameter = ms.Parameters.Skip(paramStartIndex).FirstOrDefault(static p => !p.GetAttributes().Any(static a => AttributeName(a) == ShardContextAttr));
            var modal = formParameter?.Type.GetAttributes().FirstOrDefault(a => AttributeName(a) == ModalAttr);
            if (formParameter is not null && modal is not null)
            {
                modalFormType = formParameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                componentId = (modal.NamedArguments.FirstOrDefault(a => a.Key == "Id").Value.Value as string) ?? formParameter.Type.Name;
            }
        }

        // Arguments after the context for component, modal and autocomplete handlers, in parameter order:
        // [ShardContext] values, the modal form and the parts of a templated component ID. Each route of a component
        // handler (one per attribute) has its own, since its ID may have other parts
        string shownHandler = $"{ms.ContainingType.Name}.{ms.Name}";
        void AddProblem(string id, string title, string message)
        {
            if (!problems.Contains((id, title, message))) problems.Add((id, title, message));
        }
        List<string> BindArguments(string? routeId, bool routeIsTemplate)
        {
            var arguments = new List<string>();
            ICollection<string> names = routeIsTemplate ? TemplateNames(routeId!) : new List<string>();
            foreach (var parameter in ms.Parameters.Skip(paramStartIndex))
            {
                if (parameter.GetAttributes().Any(static a => AttributeName(a) == ShardContextAttr))
                {
                    arguments.Add(ShardContextCode);
                    continue;
                }
                if (isModalHandler && SymbolEqualityComparer.Default.Equals(parameter, formParameter))
                {
                    if (modalFormType is not null) arguments.Add($"{ModalHelperName(modalFormType)}.Bind(ctx)");
                    continue;
                }
                if (!routeIsTemplate)
                {
                    // Nothing would fill it, so the generated call couldn't compile: reported instead
                    string takes = isModalHandler ? "an InteractionContext, [ShardContext] values and its form"
                        : isAutocomplete && !isComponent ? "an InteractionContext and [ShardContext] values"
                        : "an InteractionContext, [ShardContext] values and the named parts of its ID, such as {id}";
                    AddProblem("SDN021", "Unsupported handler parameter",
                        $"Parameter '{parameter.Name}' of '{shownHandler}' isn't filled by anything. This handler takes {takes}.");
                    continue;
                }

                string? code = names.Contains(parameter.Name) ? TemplateValueCode(parameter.Name, WithoutNullable(parameter.Type)) : null;
                if (code is null)
                {
                    AddProblem("SDN010", "Unsupported component ID parameter",
                        $"Parameter '{parameter.Name}' of '{shownHandler}' must match a part of \"{routeId}\" and be a string, int, long, ulong, bool or enum.");
                    continue;
                }
                arguments.Add(code);
            }
            return arguments;
        }

        // A [ModalHandler] is one route, for submitted modals only; the form's ID is its custom ID
        if (isModalHandler)
        {
            if (componentRoutes.Count > 0)
            {
                AddProblem("SDN030", "Invalid component handler",
                    $"Method '{shownHandler}' uses [ModalHandler] and a button or select handler attribute. A modal's form can't be filled from a button or menu, so use separate methods.");
            }
            componentRoutes.Clear();
            componentRoutes.Add((componentId, false, null));
        }

        var routes = new List<ComponentRoute>();
        foreach (var (routeId, routePrefix, routeType) in componentRoutes)
        {
            if (string.IsNullOrEmpty(routeId))
            {
                // A modal handler without a form is reported as SDN005
                if (!isModalHandler)
                    AddProblem("SDN030", "Invalid component handler", $"Method '{shownHandler}' has a component handler attribute with an empty ID. Discord's custom IDs are 1 to 100 characters.");
                continue;
            }
            bool routeIsTemplate = !isModalHandler && routeId!.Contains('{');
            if (routeIsTemplate && HasAdjacentPlaceholders(routeId!))
            {
                AddProblem("SDN010", "Component ID parts need text between them",
                    $"The ID \"{routeId}\" of '{shownHandler}' has two parts with nothing between them, so no ID can be split into them. Put fixed text between the parts, such as \"{{a}}:{{b}}\".");
            }
            // The ID Discord gets is at least the fixed text: a custom ID is "1-100 characters" (components reference)
            int fixedLength = routeIsTemplate ? TemplateLiteralLength(routeId!) : routeId!.Length;
            if (fixedLength > MaxCustomIdLength)
            {
                AddProblem("SDN030", "Invalid component handler",
                    $"The ID \"{routeId}\" of '{shownHandler}' is longer than Discord's {MaxCustomIdLength} characters for a custom ID, so no interaction can match it.");
            }
            if (routeId!.StartsWith(ReservedIdPrefix, StringComparison.Ordinal))
            {
                AddProblem("SDN030", "Invalid component handler",
                    $"The ID \"{routeId}\" of '{shownHandler}' starts with \"{ReservedIdPrefix}\", which the library's own buttons (ConfirmAsync, ChooseAsync, PaginateAsync) use. Use another ID.");
            }
            routes.Add(new ComponentRoute
            {
                Id = routeId!,
                Prefix = routePrefix,
                ComponentType = routeType,
                ModalOnly = isModalHandler,
                IsTemplate = routeIsTemplate,
                TemplateArguments = new EquatableArray<string>(BindArguments(routeId, routeIsTemplate))
            });
        }
        bool isTemplate = routes.Count > 0 && routes[0].IsTemplate;
        var templateArguments = routes.Count > 0 ? routes[0].TemplateArguments.ToList()
            : isComponent || isAutocomplete ? BindArguments(null, false) : new List<string>();

        // Parse command option parameters (for slash commands only)
        var options = new List<OptionParameter>();
        var unsupportedParameters = new List<string>();
        if (contextMenuType is not null)
        {
            // A menu command takes only the context and [ShardContext] values; anything else couldn't be filled, so the
            // generated call couldn't compile: reported instead
            foreach (var param in ms.Parameters.Skip(paramStartIndex).Where(static p => !p.GetAttributes().Any(static a => AttributeName(a) == ShardContextAttr)))
            {
                problems.Add(("SDN021", "Unsupported handler parameter",
                    $"Parameter '{param.Name}' of '{shownHandler}' isn't filled by anything. A user-menu or message-menu command takes an InteractionContext and [ShardContext] values; the clicked user or message is in ctx (TargetUser, TargetMember, TargetMessage)."));
            }
            foreach (var param in ms.Parameters.Skip(paramStartIndex).Where(static p => p.GetAttributes().Any(static a => AttributeName(a) == ShardContextAttr)))
            {
                options.Add(new OptionParameter
                {
                    ParameterName = param.Name,
                    OptionName = param.Name,
                    TypeName = "ShardContext",
                    ActualTypeName = "ShardInfo",
                    IsNullable = true,
                    IsShardContext = true
                });
            }
        }
        if (isSlash)
        {
            for (int i = paramStartIndex; i < ms.Parameters.Length; i++)
            {
                var param = ms.Parameters[i];

                // A [ShardContext] parameter is filled from the interaction, and isn't a Discord option
                if (param.GetAttributes().Any(static a => AttributeName(a) == ShardContextAttr))
                {
                    options.Add(new OptionParameter
                    {
                        ParameterName = param.Name,
                        OptionName = param.Name,
                        TypeName = "ShardContext",
                        ActualTypeName = "ShardInfo",
                        IsNullable = param.Type.NullableAnnotation == NullableAnnotation.Annotated,
                        IsShardContext = true
                    });
                    continue;
                }

                var optAttr = param.GetAttributes().FirstOrDefault(a =>
                {
                    var name = a.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).WithoutGlobalPrefix();
                    return name == CommandOptionAttr;
                });

                // Support parameters with or without [CommandOption] for backward compatibility
                string? optionName = null;
                string? description = null;
                bool? explicitRequired = null;
                int? minLength = null;
                int? maxLength = null;
                double? minValue = null;
                double? maxValue = null;
                string? channelTypes = null;
                // Each choice as its label and value, kept as a pair from here on, so a comma or colon in either stays
                List<(string Label, string Value)>? choices = null;
                bool autocomplete = false;

                if (optAttr is not null)
                {
                    // Parse attribute values
                    optionName = optAttr.ConstructorArguments.Length >= 1 ? optAttr.ConstructorArguments[0].Value as string : null;
                    description = optAttr.ConstructorArguments.Length >= 2 ? optAttr.ConstructorArguments[1].Value as string : null;

                    // Parse all named arguments from attribute
                    foreach (var namedArg in optAttr.NamedArguments)
                    {
                        switch (namedArg.Key)
                        {
                            case "Required" when namedArg.Value.Value is bool reqVal:
                                explicitRequired = reqVal;
                                break;
                            case "MinLength" when namedArg.Value.Value is int minLen:
                                minLength = minLen;
                                break;
                            case "MaxLength" when namedArg.Value.Value is int maxLen:
                                maxLength = maxLen;
                                break;
                            case "MinValue" when namedArg.Value.Value is double minVal:
                                minValue = minVal;
                                break;
                            case "MaxValue" when namedArg.Value.Value is double maxVal:
                                maxValue = maxVal;
                                break;
                            case "ChannelTypes" when namedArg.Value.Value is string chanTypes:
                                channelTypes = chanTypes;
                                break;
                            case "Choices" when namedArg.Value.Value is string ch:
                                // The documented text form, "Label:value,Label2:value2", is split once, here
                                choices = ChoiceParts(ch).ToList();
                                break;
                            case "Autocomplete" when namedArg.Value.Value is bool auto:
                                autocomplete = auto;
                                break;
                        }
                    }

                }

                // Parse CommandChoice attributes (takes precedence over Choices property)
                var choiceAttrs = param.GetAttributes().Where(a =>
                {
                    var name = a.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).WithoutGlobalPrefix();
                    return name == CommandChoiceAttr;
                }).ToList();

                if (choiceAttrs.Count > 0)
                {
                    // Each [CommandChoice] as its own pair, never joined into text and split again
                    var choiceList = new List<(string Label, string Value)>();
                    foreach (var choiceAttr in choiceAttrs)
                    {
                        if (choiceAttr.ConstructorArguments.Length >= 2)
                        {
                            string? displayName = choiceAttr.ConstructorArguments[0].Value as string;
                            object? value = choiceAttr.ConstructorArguments[1].Value;
                            if (!string.IsNullOrWhiteSpace(displayName) && value != null)
                            {
                                choiceList.Add((displayName!, FormatDefaultValue(value)));
                            }
                        }
                    }
                    if (choiceList.Count > 0)
                    {
                        choices = choiceList;
                    }
                }

                // Set defaults for parameters without [CommandOption] attribute
                if (string.IsNullOrWhiteSpace(optionName)) optionName = param.Name;
                if (string.IsNullOrWhiteSpace(description)) description = "option";

                var paramType = param.Type;
                bool isNullable = paramType.NullableAnnotation == NullableAnnotation.Annotated;
                string typeName = paramType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat).TrimEnd('?');
                ITypeSymbol coreType = WithoutNullable(paramType);
                bool isEnum = coreType.TypeKind == TypeKind.Enum;
                // The library's entity types are told apart by their full name: an app's own class called DiscordUser
                // or Attachment is not one, and the generated code would assign it the library's object
                string fullTypeName = coreType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?');

                // Map C# types to Discord option types - support primitives and entity types.
                // ulong is sent as a string option because Discord integers stop at 2^53, below snowflake range.
                string discordType = isEnum ? "Enum" : EntityOptionType(fullTypeName) ?? typeName switch
                {
                    "string" => "string",
                    "long" => "long",
                    "ulong" => "ulong",
                    "int" => "int",
                    "bool" => "bool",
                    "double" => "double",
                    "float" => "float",
                    _ => "unknown"
                };

                if (discordType == "unknown")
                {
                    // A type that only shares a library entity's simple name is shown with its namespace, so the message isn't a puzzle
                    unsupportedParameters.Add($"{param.Name} ({(EntityTypeSimpleNames.Contains(typeName) ? fullTypeName.WithoutGlobalPrefix() : typeName)})");
                    continue;
                }

                if (isEnum)
                {
                    const int maxChoices = 25;
                    var members = EnumMembers(coreType);
                    if (members.Count is 0 or > maxChoices)
                    {
                        problems.Add(("SDN009", "Enum doesn't fit Discord's choices",
                            $"Parameter '{param.Name}' of '{ms.ContainingType.Name}.{ms.Name}' uses enum '{coreType.Name}' with {members.Count} values. Discord allows 1 to {maxChoices} choices."));
                        continue;
                    }

                    // Choices from [CommandChoice] still take priority
                    choices ??= members.Select(static m => (SpacedName(m), m)).ToList();
                }

                // Channel types and the values of number choices are written into the generated code as numbers, so
                // anything else is reported here instead of becoming broken code
                string shownMethod = $"{ms.ContainingType.Name}.{ms.Name}";
                if (channelTypes is not null && channelTypes.Split(',').Select(static t => t.Trim()).Any(static t => t.Length > 0 && ChannelTypeNumber(t) is null))
                {
                    problems.Add(("SDN019", "Invalid option setting",
                        $"Parameter '{param.Name}' of '{shownMethod}' has ChannelTypes \"{channelTypes}\". Give channel type numbers separated by commas, such as \"0,2\"."));
                }
                if (IsNumberOption(discordType) && choices is not null && choices.Any(static c => ChoiceNumber(c.Value) is null))
                {
                    problems.Add(("SDN019", "Invalid option setting",
                        $"Parameter '{param.Name}' of '{shownMethod}' is a number, so each of its choices needs a finite number as its value."));
                }

                var optionLocalizations = param.GetAttributes().Select(ReadLocalized).Where(static l => l is not null).Select(static l => l!).ToList();
                CheckOptionLimits(param.Name, optionName!, description!, discordType, typeName, choices, autocomplete, minLength, maxLength, minValue, maxValue, optionLocalizations);

                bool isRequired = explicitRequired ?? (!isNullable && !param.HasExplicitDefaultValue);
                string? defaultValue = DefaultCode(param, coreType);
                string? enumExtraction = null;
                if (isEnum)
                {
                    string enumFallback = defaultValue ?? (isNullable ? "null" : $"default({coreType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})");
                    enumExtraction = EnumFromString($"FindOption(_opts, {Lit(NormalizeName(optionName!))})?.String", coreType, enumFallback, isNullable);
                }

                options.Add(new OptionParameter
                {
                    ParameterName = param.Name,
                    OptionName = optionName!,
                    Description = description!,
                    TypeName = discordType,
                    ActualTypeName = typeName, // Store the actual C# type (e.g., "ulong")
                    IsNullable = isNullable,
                    IsRequired = isRequired,
                    DefaultValue = defaultValue,
                    MinLength = minLength,
                    MaxLength = maxLength,
                    MinValue = minValue,
                    MaxValue = maxValue,
                    ChannelTypes = channelTypes,
                    Choices = new EquatableArray<(string Label, string Value)>(choices ?? []),
                    Autocomplete = autocomplete,
                    EnumExtraction = enumExtraction,
                    Localizations = new EquatableArray<LocalizedText>(optionLocalizations)
                });
            }

            // What Discord checks across a command's options (application-commands.mdx, Application Command Option Structure)
            var sent = options.Where(static o => !o.IsShardContext).ToList();
            if (sent.Count > MaxOptions)
            {
                AddProblem("SDN025", "Too many command options",
                    $"Slash command '{shownHandler}' has {sent.Count} options. Discord allows \"max of 25\" options per command.");
            }
            var seenOptionNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var option in sent)
            {
                string normalizedOption = NormalizeName(option.OptionName);
                if (!seenOptionNames.Add(normalizedOption))
                {
                    AddProblem("SDN027", "Duplicate option name",
                        $"Slash command '{shownHandler}' has more than one option named '{normalizedOption}'. Discord says \"name must be unique within an array of application command options\".");
                }
            }
            // Required options first: "Required options must be listed before optional options"
            bool optionalSeen = false;
            foreach (var option in sent)
            {
                if (!option.IsRequired)
                {
                    optionalSeen = true;
                }
                else if (optionalSeen)
                {
                    AddProblem("SDN023", "Required option after an optional one",
                        $"Parameter '{option.ParameterName}' of '{shownHandler}' is a required option after an optional one. Discord says \"Required options must be listed before optional options\", so move it before the optional parameters.");
                    break;
                }
            }
        }

        // The checks Discord makes on one option, with the limits from application-commands.mdx (Application Command
        // Option Structure, Option Type, Option Choice Structure)
        void CheckOptionLimits(string parameterName, string optionName, string description, string discordType, string typeName,
            List<(string Label, string Value)>? optionChoices, bool optionAutocomplete, int? minLength, int? maxLength,
            double? minValue, double? maxValue, List<LocalizedText> optionLocalizations)
        {
            string shown = $"Parameter '{parameterName}' of '{shownHandler}'";
            string normalized = NormalizeName(optionName);
            if (!IsValidName(normalized))
            {
                AddProblem("SDN022", "Invalid command name",
                    $"{shown} has the option name \"{normalized}\". {NameRule}");
            }
            if (TextLength(description) is 0 or > MaxDescriptionLength)
            {
                AddProblem("SDN024", "Text too long for Discord",
                    $"{shown} has a description of {TextLength(description)} characters. Discord takes a \"1-100 character description\".");
            }
            CheckLocalizations(shown, optionLocalizations, slashRules: true, withDescriptions: true);

            if (optionChoices is { Count: > 0 })
            {
                if (optionChoices.Count > MaxChoices)
                {
                    AddProblem("SDN025", "Too many choices",
                        $"{shown} has {optionChoices.Count} choices. Discord allows \"max 25\" choices per option.");
                }
                if (optionAutocomplete)
                {
                    AddProblem("SDN026", "Choices with autocomplete",
                        $"{shown} has choices and Autocomplete = true. Discord says \"autocomplete may not be set to true if choices are present\", so use one or the other.");
                }
                foreach (var (label, value) in optionChoices)
                {
                    if (TextLength(label) is 0 or > MaxChoiceText)
                    {
                        AddProblem("SDN024", "Text too long for Discord",
                            $"{shown} has a choice named \"{label}\". Discord takes a \"1-100 character choice name\".");
                    }
                    // A text option's value: "up to 100 characters if string"
                    if (!IsNumberOption(discordType) && TextLength(value) > MaxChoiceText)
                    {
                        AddProblem("SDN024", "Text too long for Discord",
                            $"{shown} has a choice value of {TextLength(value)} characters. Discord takes \"up to 100 characters if string\".");
                    }
                }
            }

            // min_length "(minimum of 0, maximum of 6000)", max_length "(minimum of 1, maximum of 6000)"
            if (minLength is < 0 or > MaxOptionLength || maxLength is < 1 or > MaxOptionLength || (minLength > maxLength))
            {
                AddProblem("SDN019", "Invalid option setting",
                    $"{shown} has MinLength {minLength?.ToString(CultureInfo.InvariantCulture) ?? "unset"} and MaxLength {maxLength?.ToString(CultureInfo.InvariantCulture) ?? "unset"}. Discord takes MinLength 0 to 6000 and MaxLength 1 to 6000, with MinLength no more than MaxLength.");
            }

            // INTEGER: "Any integer between -2^53+1 and 2^53-1"; NUMBER: "Any double between -2^53 and 2^53". An int
            // parameter only holds int values, so its range is int's
            if (minValue is not null || maxValue is not null)
            {
                bool integer = discordType is "long" or "int";
                double low = typeName == "int" ? int.MinValue : integer ? -MaxSafeInteger : -MaxSafeInteger - 1;
                double high = typeName == "int" ? int.MaxValue : integer ? MaxSafeInteger : MaxSafeInteger + 1;
                bool Fits(double? value) => value is not { } v
                    || (!double.IsNaN(v) && !double.IsInfinity(v) && v >= low && v <= high && (!integer || Math.Floor(v) == v));
                if (!Fits(minValue) || !Fits(maxValue) || minValue > maxValue)
                {
                    AddProblem("SDN019", "Invalid option setting",
                        $"{shown} has MinValue {FormatLimit(minValue)} and MaxValue {FormatLimit(maxValue)}. They must be {(integer ? "whole numbers" : "finite numbers")} from {low.ToString("R", CultureInfo.InvariantCulture)} to {high.ToString("R", CultureInfo.InvariantCulture)}, with MinValue no more than MaxValue.");
                }
            }
        }

        // Translations of a name and description follow "the same restrictions as name" and description
        void CheckLocalizations(string shown, IEnumerable<LocalizedText> texts, bool slashRules, bool withDescriptions)
        {
            foreach (var text in texts)
            {
                string name = slashRules ? NormalizeName(text.Name) : text.Name;
                if (slashRules ? !IsValidName(name) : TextLength(name) is 0 or > MaxNameLength)
                {
                    AddProblem("SDN022", "Invalid command name",
                        $"{shown} has the {text.Locale} translation \"{name}\". {(slashRules ? NameRule : "A menu command's name is 1 to 32 characters.")}");
                }
                if (withDescriptions && text.Description is not null && TextLength(text.Description) is 0 or > MaxDescriptionLength)
                {
                    AddProblem("SDN024", "Text too long for Discord",
                        $"{shown} has a {text.Locale} description of {TextLength(text.Description)} characters. Discord takes 1 to 100.");
                }
            }
        }

        // The command's own name, description and translations
        if (isSlash)
        {
            string normalized = NormalizeName(slashName ?? string.Empty);
            if (!IsValidName(normalized))
                AddProblem("SDN022", "Invalid command name", $"Slash command '{shownHandler}' has the name \"{normalized}\". {NameRule}");
            if (!string.IsNullOrWhiteSpace(slashDescription) && TextLength(slashDescription) > MaxDescriptionLength)
                AddProblem("SDN024", "Text too long for Discord", $"Slash command '{shownHandler}' has a description of {TextLength(slashDescription)} characters. Discord takes \"1-100 characters\".");
            CheckLocalizations($"Slash command '{shownHandler}'", localizations, slashRules: true, withDescriptions: true);

            foreach (var (what, name, text) in new[] { ("group", groupName, groupDescription), ("subcommand group", subGroupName, subGroupDescription) })
            {
                if (name is null) continue;
                string normalizedGroup = NormalizeName(name);
                if (!IsValidName(normalizedGroup))
                    AddProblem("SDN022", "Invalid command name", $"The {what} of '{shownHandler}' has the name \"{normalizedGroup}\". {NameRule}");
                if (!string.IsNullOrWhiteSpace(text) && TextLength(text) > MaxDescriptionLength)
                    AddProblem("SDN024", "Text too long for Discord", $"The {what} \"{normalizedGroup}\" of '{shownHandler}' has a description of {TextLength(text)} characters. Discord takes \"1-100 characters\".");
            }
            if (groupName is not null)
                CheckLocalizations($"The group of '{shownHandler}'", groupLocalizations, slashRules: true, withDescriptions: true);
        }
        else if (contextMenuType is not null)
        {
            // "USER and MESSAGE commands may be mixed case and can include spaces"; the name is still "1-32 characters"
            if (TextLength(slashName) is 0 or > MaxNameLength || string.IsNullOrWhiteSpace(slashName))
                AddProblem("SDN022", "Invalid command name", $"Menu command '{shownHandler}' has the name \"{slashName}\". A menu command's name is 1 to 32 characters.");
            CheckLocalizations($"Menu command '{shownHandler}'", localizations, slashRules: false, withDescriptions: false);
        }

        // Only parameterless instance or any static methods are supported
        bool isStatic = ms.IsStatic;
        bool hasDefaultCtor = false;
        var injectedTypes = new List<string>();
        // Each bot keeps one instance of a handler class; a struct has no single instance to keep, so its instance
        // methods are reported (SDN001) instead of generating code that can't compile
        bool inStruct = !isStatic && ms.ContainingType.IsValueType;
        if (!isStatic && !inStruct)
        {
            var publicCtors = ms.ContainingType.InstanceConstructors.Where(static c => c.DeclaredAccessibility == Accessibility.Public).ToList();
            hasDefaultCtor = publicCtors.Any(static c => c.Parameters.Length == 0);

            // Without a parameterless constructor, the largest one receives its arguments from the app's services
            var injected = publicCtors.OrderByDescending(static c => c.Parameters.Length).FirstOrDefault();
            if (!hasDefaultCtor && injected is not null && injected.Parameters.All(static p => p.Type.IsReferenceType))
            {
                hasDefaultCtor = true;
                injectedTypes.AddRange(injected.Parameters.Select(static p => p.Type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
            }
        }

        var (returnKind, replyKind) = ReadReturn(ms);

        // An autocomplete method's result is sent as the suggestions, so it has to be choices; anything else would be
        // generated code that can't compile, so it is reported instead
        if (isAutocomplete && !ReturnsChoices(ms, ctx.SemanticModel.Compilation))
        {
            problems.Add(("SDN020", "Wrong autocomplete return type",
                $"Method '{shownHandler}' uses [Autocomplete], so it must return the suggestions: IEnumerable<CommandChoice> (such as CommandChoice[] or List<CommandChoice>), or a Task or ValueTask of one."));
        }

        // A group is one command on Discord, so its server lists are set once, on the group class
        bool groupedSlash = isSlash && groupName is not null;
        if (groupedSlash && methodLists.Count > 0)
            problems.Add(("SDN015", "Server list on a grouped command", $"Method '{ms.ContainingType.Name}.{ms.Name}' is in a [SlashCommandGroup], so put its server list on the group class instead."));
        // A [ServerList] with no name that isn't blank would limit nothing and open the command in every server; every
        // other check with no usable value refuses everyone, so this is an error instead of a silent no-op
        if (listWithoutName && (isSlash || isComponent || contextMenuType is not null))
            problems.Add(("SDN033", "[ServerList] without a list name",
                $"Method '{shownHandler}' has a [ServerList] (its own, its class's or a base class's) with no list name that isn't blank, so it would limit nothing. Give it the name of a list, such as [ServerList(\"music\")], or remove it."));
        var usedLists = groupedSlash || methodLists.Count == 0 ? classLists : methodLists;
        // The message of the list that is used: the class's message is not shown for a method's own list
        string? usedListMessage = ReferenceEquals(usedLists, classLists) ? listMessage ?? classListMessage : listMessage;
        string? serverLists = ListsCode(usedLists);
        string? serverListKey = serverLists is null
            ? null
            : string.Join("\n", usedLists.Where(static n => !string.IsNullOrWhiteSpace(n)).Select(static n => n.ToUpperInvariant()).Distinct(StringComparer.Ordinal).OrderBy(static n => n, StringComparer.Ordinal));
        var checks = ReadChecks(ms, problems, shownHandler);
        // [RequirePermissions] is checked when the command runs too: Discord only hides a command by its top-level
        // permissions, so this is what holds a subcommand of a group to its own (and backs Discord up elsewhere). Button,
        // menu, modal and autocomplete handlers have no Discord-side permission field at all, so the check is all they
        // have: every interaction carries the member's permissions. A method no interaction reaches (an event handler,
        // an error handler) has no member to check, so the attribute there is reported (SDN032) instead of ignored
        bool takesInteraction = isSlash || isComponent || isAutocomplete || contextMenuType is not null;
        if (requiredPermissions is { } permissions)
        {
            if (takesInteraction)
                checks.Insert(0, $"{Checks}.RequirePermissions({permissions.ToString(CultureInfo.InvariantCulture)}UL, null)");
            else
                problems.Add(("SDN032", "[RequirePermissions] on a method with no member",
                    $"Method '{shownHandler}' has [RequirePermissions], but it isn't a command, menu command, component, modal or autocomplete handler, so there is no member whose permissions could be checked. Remove the attribute."));
        }
        // The same for the other checks written on the method itself: an event, owner event or error handler is called by
        // the bot, not for a member, so a check there would never run (a check on its class is for the class's commands)
        if (!takesInteraction)
        {
            foreach (var ad in ms.GetAttributes().Where(static a => IsCheckAttribute(a.AttributeClass)))
            {
                string attributeName = ad.AttributeClass!.Name;
                if (attributeName.EndsWith("Attribute", StringComparison.Ordinal)) attributeName = attributeName.Substring(0, attributeName.Length - "Attribute".Length);
                problems.Add(("SDN035", "Check on a method that isn't an interaction handler",
                    $"Method '{shownHandler}' has [{attributeName}], but it isn't a command, menu command, component, modal or autocomplete handler. An event or error handler runs for everyone and no check is made, so the attribute would only look like a limit. Remove the attribute."));
            }
        }
        if (serverLists is not null && (isSlash || isComponent || contextMenuType is not null))
            checks.Insert(0, $"{Checks}.InServerList({serverLists}, {Lit(usedListMessage)})");

        // Owner-only commands are left out of the [GenerateHelp] list
        bool ownerOnly = ms.GetAttributes().Concat(ClassChain(ms.ContainingType).SelectMany(static t => t.GetAttributes())).Any(static a => AttributeName(a) == RequireOwnerAttr);

        // Likewise [Global] and [UserInstallable]: the group class decides; elsewhere the method's own wins over its class's
        if (groupedSlash && methodAvailability.Marked)
            problems.Add(("SDN014", "Global on a grouped command", $"Method '{ms.ContainingType.Name}.{ms.Name}' is in a [SlashCommandGroup], so put [Global] or [UserInstallable] on the group class instead."));
        var availability = !groupedSlash && methodAvailability.Marked ? methodAvailability : classAvailability;
        if (availability.Global && serverLists is not null && (isSlash || contextMenuType is not null))
            problems.Add(("SDN017", "Global command with a server list", $"Method '{ms.ContainingType.Name}.{ms.Name}' is registered globally ([Global] or [UserInstallable]) and limited by [ServerList]; a global command is in every server, so use one or the other."));

        // Generated code calls the method from another class of the assembly, so what it can't reach or call is reported
        // instead of becoming compiler errors in the generated file
        if (CallProblem(ms) is { } callProblem)
            AddProblem("SDN029", "Handler can't be called from generated code", $"Method '{shownHandler}' {callProblem}");

        return new Candidate
        {
            Namespace = GetNamespace(ms.ContainingType),
            TypeName = ms.ContainingType.Name,
            ContainingType = ms.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).WithoutGlobalPrefix(),
            ContainingTypeCode = ms.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            MethodName = ms.Name,
            CallName = SyntaxFacts.GetKeywordKind(ms.Name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(ms.Name) != SyntaxKind.None ? "@" + ms.Name : ms.Name,
            IsStatic = isStatic,
            HasDefaultCtor = hasDefaultCtor,
            HasContext = hasContext,
            IsSlash = isSlash,
            IsAutocomplete = isAutocomplete,
            ContextMenuType = contextMenuType,
            SlashName = slashName,
            SlashDescription = slashDescription,
            GroupName = groupName,
            GroupDescription = groupDescription,
            Global = availability.Global,
            ServerLists = serverLists,
            SubGroupName = subGroupName,
            SubGroupDescription = subGroupDescription,
            AutoDefer = autoDefer,
            DeferEphemeral = deferEphemeral,
            RequiredPermissions = requiredPermissions,
            IsComponent = isComponent,
            ComponentId = componentId,
            ComponentPrefix = componentPrefix,
            AutocompleteCommandName = autocompleteCommandName,
            AutocompleteOptionName = autocompleteOptionName,
            Options = new EquatableArray<OptionParameter>(options),
            UnsupportedParameters = new EquatableArray<string>(unsupportedParameters),
            ReturnKind = returnKind,
            ReplyKind = replyKind,
            Location = LocationInfo.From(ms.Locations.FirstOrDefault()),
            Checks = new EquatableArray<string>(checks),
            InjectedTypes = new EquatableArray<string>(injectedTypes),
            EventNames = new EquatableArray<string>(eventNames),
            EventDelegateTypes = new EquatableArray<string>(eventDelegateTypes),
            OwnerEvents = new EquatableArray<(string Kind, string? Filter)>(ownerEvents),
            OwnerArguments = ownerArguments,
            EventTakesData = eventTakesData,
            IsErrorHandler = isErrorHandler,
            IsTemplate = isTemplate,
            TemplateArguments = new EquatableArray<string>(templateArguments),
            Routes = new EquatableArray<ComponentRoute>(routes),
            Problems = new EquatableArray<(string Id, string Title, string Message)>(problems),
            IsModalHandler = isModalHandler,
            ModalFormType = modalFormType,
            Contexts = availability.Contexts,
            IntegrationTypes = availability.IntegrationTypes,
            ServerListKey = serverListKey,
            InStruct = inStruct,
            OwnerOnly = ownerOnly,
            Localizations = new EquatableArray<LocalizedText>(localizations),
            GroupLocalizations = new EquatableArray<LocalizedText>(groupLocalizations)
        };
    }

    /// <summary>
    /// Why generated code in another class of the same assembly can't call a handler method, or null if it can:
    /// the method or a class it is in is private, protected or file-local, generic, the method takes ref or out
    /// parameters, or it is an instance method of a class that can't be created (abstract or static).
    /// </summary>
    private static string? CallProblem(IMethodSymbol method)
    {
        static bool Reachable(Accessibility accessibility)
            => accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;

        if (!Reachable(method.DeclaredAccessibility))
            return "is private or protected. Make it public or internal.";
        if (method.IsGenericMethod)
            return "is generic. Handler methods can't have type parameters.";
        if (method.Parameters.Any(static p => p.RefKind is RefKind.Ref or RefKind.Out))
            return "has a ref or out parameter. Handler parameters are passed by value.";
        for (INamedTypeSymbol? type = method.ContainingType; type is not null; type = type.ContainingType)
        {
            if (!Reachable(type.DeclaredAccessibility))
                return $"is in '{type.Name}', which is private or protected. Make the class public or internal.";
            if (type.IsFileLocal)
                return $"is in '{type.Name}', which is file-local. Generated code is in another file.";
            if (type.IsGenericType)
                return $"is in '{type.Name}', which is generic. Handler classes can't have type parameters.";
        }
        if (!method.IsStatic && (method.ContainingType.IsAbstract || method.ContainingType.IsStatic))
            return "is an instance method of an abstract class or interface, which can't be created. Make the method static, or the class non-abstract.";
        return null;
    }

    /// <summary>
    /// True if two component routes match the same interactions: the same ID, read the same way (exact, prefix or
    /// template), for kinds of interaction that meet. A [ModalHandler] takes submitted modals; a typed handler its
    /// component type; an untyped [ComponentHandler] any component and submitted modals.
    /// </summary>
    private static bool RoutesOverlap(ComponentRoute a, ComponentRoute b)
    {
        if (a.Id != b.Id || a.Prefix != b.Prefix || a.IsTemplate != b.IsTemplate) return false;
        if (a.ModalOnly || b.ModalOnly)
            return (a.ModalOnly || a.ComponentType is null) && (b.ModalOnly || b.ComponentType is null);
        return a.ComponentType is null || b.ComponentType is null || a.ComponentType == b.ComponentType;
    }

    /// <summary>The longest of a field's default text and its translations, as Discord counts it for its 8000-character limit.</summary>
    private static int Longest(string text, IEnumerable<string?> translations)
        => translations.Aggregate(TextLength(text), static (longest, t) => Math.Max(longest, TextLength(t)));

    /// <summary>
    /// What a slash command or subcommand counts toward Discord's 8000 characters: its name and description, and each
    /// option's name, description and choices (names and values), each field at its longest translation.
    /// </summary>
    private static int CommandSize(Candidate command)
    {
        string description = string.IsNullOrWhiteSpace(command.SlashDescription) ? "command" : command.SlashDescription!;
        int size = Longest(command.SlashName ?? string.Empty, command.Localizations.Select(static l => NormalizeName(l.Name)))
            + Longest(description, command.Localizations.Select(static l => l.Description));
        foreach (var option in command.Options.Where(static o => !o.IsShardContext))
        {
            size += Longest(NormalizeName(option.OptionName), option.Localizations.Select(static l => NormalizeName(l.Name)))
                + Longest(option.Description, option.Localizations.Select(static l => l.Description));
            foreach (var (label, value) in option.Choices) size += TextLength(label) + TextLength(value);
        }
        return size;
    }

    /// <summary>The problems after which a method's generated call couldn't compile, so it isn't generated at all.</summary>
    private static bool UnusableProblem(string id) => id is "SDN013" or "SDN010" or "SDN020" or "SDN021" or "SDN029";

    private static string GetNamespace(INamedTypeSymbol type)
    {
        var ns = type.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace) return string.Empty;
        return ns.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).WithoutGlobalPrefix();
    }

    private static string BuildLocalizationFields(IReadOnlyCollection<LocalizedText> localizations, bool normalizeNames, bool includeDescriptions)
    {
        if (localizations.Count == 0) return string.Empty;

        const string dictionary = "new global::System.Collections.Generic.Dictionary<string, string>";
        var sb = new StringBuilder();
        var names = localizations.Select(l => $"[{Lit(l.Locale)}] = {Lit(normalizeNames ? NormalizeName(l.Name) : l.Name)}");
        sb.Append($", name_localizations = {dictionary} {{ {string.Join(", ", names)} }}");

        var descriptions = localizations.Where(static l => l.Description is not null).ToList();
        if (includeDescriptions && descriptions.Count > 0)
        {
            var entries = descriptions.Select(static l => $"[{Lit(l.Locale)}] = {Lit(l.Description)}");
            sb.Append($", description_localizations = {dictionary} {{ {string.Join(", ", entries)} }}");
        }

        return sb.ToString();
    }

    private static string BuildAvailabilityFields(string? contexts, string? integrationTypes)
    {
        string result = string.Empty;
        if (contexts is not null) result += $", contexts = new int[] {{ {contexts} }}";
        if (integrationTypes is not null) result += $", integration_types = new int[] {{ {integrationTypes} }}";
        return result;
    }

    private static string ModalHelperName(string formType) => $"__ModalForm_{SanitizeId(formType)}";

    private static void ReportError(GeneratorOutput spc, LocationInfo? location, string id, string title, string message, params object?[] args)
        => spc.Report(id, title, message, DiagnosticSeverity.Error, location, args);

    /// <summary>
    /// What a handler method is called on: its class for a static method, else the calling bot's own instance of the
    /// class. <paramref name="lookup"/> names the bot: For(ctx) for an interaction, For(_bot) for an owner-only event,
    /// ForEvent(_s) for a DiscordEvents event, whose sender is the bot that raised it.
    /// </summary>
    private static string HandlerTarget(Candidate handler, string lookup)
        => handler.IsStatic ? handler.ContainingTypeCode : $"__InstHolder_{SanitizeId(handler.ContainingType)}.Instances.{lookup}";

    private const string EventHandlersClass = "__GeneratedEventHandlers";

    /// <summary>The handler's assembly, so its own [OnCommandError] handler may handle its errors.</summary>
    private const string OwnerField = "Owner = typeof(__GeneratedModuleInitializer).Assembly";

    /// <summary>
    /// One [On...] handler for one event: a field holding the handler (in <see cref="EventHandlersClass"/>), and the
    /// line that connects it, with the line that takes the same handler off again when the assembly is removed
    /// (bot.RemoveCommands).
    /// </summary>
    private static (string Field, string Subscribe) EventHandlerCode(Candidate handler, string eventName, string delegateType, int index)
    {
        string call = $"{HandlerTarget(handler, "ForEvent(_s)")}.{handler.CallName}({(handler.EventTakesData ? "_e" : string.Empty)})";
        const string events = "global::SimpleDiscordNet.Commands.GeneratedEvents";
        string run = eventName == "Error" ? "RunErrorHandler(" : "Run(_s, ";
        string field = $"__handler{index.ToString(CultureInfo.InvariantCulture)}";
        string declaration = $"internal static readonly {delegateType} {field} = (_s, _e) => {events}.{run}async () => {{ {CallCode(handler, call, allowReply: false)} }});";
        string target = $"global::SimpleDiscordNet.Events.DiscordEvents.{eventName}";
        string subscribe = $"{events}.Subscribe(typeof(__GeneratedModuleInitializer), static () => {target} += {EventHandlersClass}.{field}, static () => {target} -= {EventHandlersClass}.{field});";
        return (declaration, subscribe);
    }

    /// <summary>
    /// One owner-only handler, in the generated owner-event provider. The registry takes the assembly from the
    /// provider's own type, so each bot can decide whether the handler runs.
    /// </summary>
    private static string OwnerHandlerCode(Candidate handler, string kind, string? filter)
    {
        string call = $"{HandlerTarget(handler, "For(_bot)")}.{handler.CallName}({handler.OwnerArguments})";
        return $"new global::SimpleDiscordNet.Commands.OwnerEventDefinition(global::SimpleDiscordNet.Commands.OwnerEventKind.{kind}, {Lit(filter)}, static async (global::SimpleDiscordNet.DiscordBot _bot, object _o) => {{ {CallCode(handler, call, allowReply: false)} }}),";
    }

    /// <summary>
    /// The name an On... shortcut attribute is known by: its type name without "On" in front and "Attribute" at the
    /// end, where present. Never throws, whatever the type is called.
    /// </summary>
    private static string ShortcutName(string typeName)
    {
        const string suffix = "Attribute";
        string name = typeName.Length > suffix.Length && typeName.EndsWith(suffix, StringComparison.Ordinal)
            ? typeName.Substring(0, typeName.Length - suffix.Length)
            : typeName;
        return name.Length > 2 && name.StartsWith("On", StringComparison.Ordinal) ? name.Substring(2) : name;
    }

    private static string ErrorHandlerCode(Candidate handler)
    {
        string target = HandlerTarget(handler, "For(ctx)");
        return $"global::SimpleDiscordNet.Commands.CommandErrorHandlers.Register(typeof(__GeneratedModuleInitializer), async (ctx, _error) => {{ {CallCode(handler, $"{target}.{handler.CallName}(ctx, _error)", allowReply: false)} }});";
    }

    private static void EmitModalForm(StringBuilder sb, ModalFormCandidate form)
    {
        const string prims = "global::SimpleDiscordNet.Primitives";
        sb.AppendLine($"    internal static class {ModalHelperName(form.TypeName)}");
        sb.AppendLine("    {");
        sb.AppendLine($"        public static {prims}.IComponent[] Build({form.TypeName}? initial) => new {prims}.IComponent[]");
        sb.AppendLine("        {");
        foreach (var field in form.Fields)
        {
            sb.AppendLine($"            new {prims}.Label({Lit(field.Label)}, {field.ComponentCode}, {Lit(field.Description)}),");
        }
        sb.AppendLine("        };");
        sb.AppendLine();
        sb.AppendLine($"        public static {form.TypeName} Bind(global::SimpleDiscordNet.Commands.InteractionContext ctx) => new {form.TypeName}");
        sb.AppendLine("        {");
        foreach (var field in form.Fields)
        {
            sb.AppendLine($"            {Ident(field.PropertyName)} = {field.BindCode},");
        }
        sb.AppendLine("        };");
        sb.AppendLine("    }");
    }

    private static void Emit(GeneratorOutput spc, string assemblyName, IReadOnlyList<Candidate> candidates, IReadOnlyList<ModalFormCandidate> allForms, HelpInfo? help)
    {
        foreach (var candidate in candidates)
        {
            foreach (var (id, title, message) in candidate.Problems)
            {
                ReportError(spc, candidate.Location, id, title, "{0}", message);
            }
        }

        var errorHandlers = candidates.Where(static c => c.IsErrorHandler).ToList();
        foreach (var extra in errorHandlers.Skip(1))
        {
            ReportError(spc, extra.Location, "SDN012", "Too many error handlers", "An app can only have one [OnCommandError] method. '{0}.{1}' is an extra one.", extra.TypeName, extra.MethodName);
        }

        const int maxModalFields = 5;
        var forms = new List<ModalFormCandidate>();
        // A partial form class whose parts both carry attributes is read once per part: one form per class
        var seenForms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var form in allForms)
        {
            if (!seenForms.Add(form.TypeName)) continue;

            // A form class the generated code can't name or create is reported on its own, whatever else is wrong with it
            if (form.TypeProblem is not null)
            {
                ReportError(spc, form.Location, "SDN036", "Modal form can't be used from generated code",
                    "Modal form '{0}' {1}", form.DisplayName, form.TypeProblem);
            }

            if (form.Problems.Count > 0)
            {
                ReportError(spc, form.Location, "SDN006", "Unsupported modal field",
                    "Modal form '{0}' has unsupported field(s): {1}. Check that each field property is an instance property with a public or internal setter (and getter, for text and checkbox fields), and that its type suits the field attribute.",
                    form.DisplayName, string.Join(", ", form.Problems));
            }
            else if (form.Fields.Count is 0 or > maxModalFields)
            {
                ReportError(spc, form.Location, "SDN007", "Wrong number of modal fields",
                    "Modal form '{0}' has {1} field(s). A modal needs 1 to {2}.", form.DisplayName, form.Fields.Count, maxModalFields);
            }
            else if (!form.HasDefaultCtor)
            {
                // An abstract class has no constructor the generated code could call either, which SDN036 already says
                if (form.TypeProblem is null)
                {
                    ReportError(spc, form.Location, "SDN008", "Modal form needs a parameterless constructor",
                        "Modal form '{0}' needs a public or internal parameterless constructor so the generator can fill it in.", form.DisplayName);
                }
            }
            else if (form.TypeProblem is null)
            {
                // Over Discord's limits, the form still builds (its handlers call it), but the error stops the build
                if (form.Limits.Count > 0)
                {
                    ReportError(spc, form.Location, "SDN024", "Text too long for Discord",
                        "Modal form '{0}' breaks Discord's limits: {1}.", form.DisplayName, string.Join("; ", form.Limits));
                }
                forms.Add(form);
            }
        }

        foreach (var handler in candidates.Where(static c => c.IsModalHandler && c.ModalFormType is null))
        {
            ReportError(spc, handler.Location, "SDN005", "Modal handler needs a form parameter",
                "Method '{0}.{1}' uses [ModalHandler] but has no parameter of a class marked [Modal].", handler.ContainingType, handler.MethodName);
        }

        // The call that fills a handler's form is written only for a form this compilation generates a helper for. A form
        // of another assembly has none here (that assembly's own helper is internal), and a refused form has none
        // either, so such a handler is reported and not generated
        var generatedForms = new HashSet<string>(forms.Select(static f => f.TypeName), StringComparer.Ordinal);
        var formlessHandlers = new List<Candidate>();
        foreach (var handler in candidates.Where(c => c.IsModalHandler && c.ModalFormType is not null && !generatedForms.Contains(c.ModalFormType)))
        {
            formlessHandlers.Add(handler);
            ReportError(spc, handler.Location, "SDN037", "Modal handler's form can't be used",
                "The form class '{2}' of [ModalHandler] method '{0}.{1}' must be an accepted [Modal] class of this assembly. A form from another assembly, or one reported above, has no generated code to fill it in.",
                handler.ContainingType, handler.MethodName, handler.ModalFormType!.WithoutGlobalPrefix());
        }

        var eventHandlers = candidates.Where(static c => c.EventNames.Count > 0 && c.Problems.Count == 0).ToList();
        var ownerHandlers = candidates.Where(static c => c.OwnerEvents.Count > 0 && c.Problems.Count == 0).ToList();

        // A misplaced [ShardContext] (SDN013), an unusable component ID (SDN010), an autocomplete method that doesn't
        // return choices (SDN020), a parameter nothing fills (SDN021) and a method generated code can't call (SDN029)
        // are reported, and the method isn't generated, so the compiler doesn't add confusing errors about the
        // generated call. So are a method with an option type that isn't supported (SDN004: the call would lack its argument)
        // and a modal handler whose form has no generated helper (SDN037)
        var usable = candidates.Where(c => c.Problems.All(static p => !UnusableProblem(p.Id)) && c.UnsupportedParameters.Count == 0 && !formlessHandlers.Any(f => ReferenceEquals(f, c))).ToList();
        var commands = usable.Where(c => c.IsSlash && !string.IsNullOrWhiteSpace(c.SlashName)).ToList();
        var contextMenus = usable.Where(c => c.ContextMenuType.HasValue && !string.IsNullOrWhiteSpace(c.SlashName)).ToList();
        var components = usable.Where(c => c.IsComponent && c.Routes.Count > 0).ToList();
        var autocompletes = usable.Where(c => c.IsAutocomplete && !string.IsNullOrWhiteSpace(c.AutocompleteCommandName) && !string.IsNullOrWhiteSpace(c.AutocompleteOptionName)).ToList();

        foreach (var c in candidates.Where(static c => c.UnsupportedParameters.Count > 0))
        {
            ReportError(spc, c.Location, "SDN004", "Unsupported slash command parameter type",
                "Slash command method '{0}.{1}' has unsupported parameter(s): {2}. Supported types are string, long, ulong, int, bool, double, float, enums, DiscordUser, DiscordMember, DiscordChannel, DiscordRole and Attachment.",
                c.ContainingType, c.MethodName, string.Join(", ", c.UnsupportedParameters));
        }

        // Organize slash commands
        var ungrouped = new List<Candidate>();
        var grouped = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
        var subGrouped = new Dictionary<string, Dictionary<string, List<Candidate>>>(StringComparer.Ordinal);

        // The models are cached between runs, so they are never changed here: normalized names go into copies
        foreach (var command in commands)
        {
            var c = command with { SlashName = NormalizeName(command.SlashName!) };
            if (!string.IsNullOrWhiteSpace(c.SubGroupName) && string.IsNullOrWhiteSpace(c.GroupName))
            {
                ReportError(spc, c.Location, "SDN002", "Subcommand group requires a top-level command group",
                    "Type '{0}' uses SlashCommandSubGroupAttribute but does not declare a SlashCommandGroupAttribute.", c.ContainingType);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(c.GroupName))
            {
                var grp = NormalizeName(c.GroupName!);
                c = c with { GroupName = grp };
                if (!string.IsNullOrWhiteSpace(c.SubGroupName))
                {
                    var subGrp = NormalizeName(c.SubGroupName!);
                    c = c with { SubGroupName = subGrp };
                    if (!subGrouped.TryGetValue(grp, out var groupDict))
                    {
                        groupDict = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
                        subGrouped[grp] = groupDict;
                    }
                    if (!groupDict.TryGetValue(subGrp, out var list))
                    {
                        list = new List<Candidate>();
                        groupDict[subGrp] = list;
                    }
                    list.Add(c);
                }
                else
                {
                    if (!grouped.TryGetValue(grp, out var list))
                    {
                        list = new List<Candidate>();
                        grouped[grp] = list;
                    }
                    list.Add(c);
                }
            }
            else
            {
                ungrouped.Add(c);
            }
        }

        // Discord keeps command names per command type, and option names per command, group and subgroup: a name used
        // twice is refused by Discord or would leave one handler silently unused, so every repeat is an error (SDN003),
        // whatever the descriptions, and the repeat is left out of what is generated
        void ReportDuplicate(Candidate repeat, string message, params object?[] args)
            => ReportError(spc, repeat.Location, "SDN003", "Duplicate command name", message, args);

        // Slash commands: a group's name is a top-level name like a plain command's
        var topLevelOwners = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        foreach (string groupName in grouped.Keys.Concat(subGrouped.Keys))
        {
            if (!topLevelOwners.ContainsKey(groupName))
                topLevelOwners[groupName] = grouped.TryGetValue(groupName, out var g) ? g[0] : subGrouped[groupName].Values.First()[0];
        }
        var keptUngrouped = new List<Candidate>();
        foreach (var u in ungrouped)
        {
            if (topLevelOwners.TryGetValue(u.SlashName!, out var first))
            {
                ReportDuplicate(u, "Slash command name '{0}' is used more than once ('{1}.{2}' and '{3}.{4}'). Discord allows one slash command or group per name.",
                    u.SlashName, first.TypeName, first.MethodName, u.TypeName, u.MethodName);
                continue;
            }
            topLevelOwners[u.SlashName!] = u;
            keptUngrouped.Add(u);
        }
        ungrouped = keptUngrouped;

        // Subcommands: unique within their group, where subgroup names count too, and within their subgroup
        foreach (string groupName in grouped.Keys.ToList())
        {
            var names = new Dictionary<string, Candidate>(StringComparer.Ordinal);
            var kept = new List<Candidate>();
            foreach (var sc in grouped[groupName])
            {
                if (names.TryGetValue(sc.SlashName!, out var first))
                {
                    ReportDuplicate(sc, "Subcommand name '{0}' is used more than once in group '{1}' ('{2}.{3}' and '{4}.{5}').",
                        sc.SlashName, groupName, first.TypeName, first.MethodName, sc.TypeName, sc.MethodName);
                    continue;
                }
                names[sc.SlashName!] = sc;
                kept.Add(sc);
            }
            grouped[groupName] = kept;

            if (!subGrouped.TryGetValue(groupName, out var subGroupsOfGroup)) continue;
            foreach (var sg in subGroupsOfGroup)
            {
                if (names.TryGetValue(sg.Key, out var clash))
                {
                    ReportDuplicate(sg.Value[0], "Name '{0}' in group '{1}' is both a subcommand ('{2}.{3}') and a subcommand group. Each name in a group is used once.",
                        sg.Key, groupName, clash.TypeName, clash.MethodName);
                }
            }
        }
        foreach (var groupDict in subGrouped)
        {
            foreach (string subGroupName in groupDict.Value.Keys.ToList())
            {
                var names = new Dictionary<string, Candidate>(StringComparer.Ordinal);
                var kept = new List<Candidate>();
                foreach (var sc in groupDict.Value[subGroupName])
                {
                    if (names.TryGetValue(sc.SlashName!, out var first))
                    {
                        ReportDuplicate(sc, "Subcommand name '{0}' is used more than once in group '{1} {2}' ('{3}.{4}' and '{5}.{6}').",
                            sc.SlashName, groupDict.Key, subGroupName, first.TypeName, first.MethodName, sc.TypeName, sc.MethodName);
                        continue;
                    }
                    names[sc.SlashName!] = sc;
                    kept.Add(sc);
                }
                groupDict.Value[subGroupName] = kept;
            }
        }

        // Menu commands: unique per kind (a user menu and a message menu may share a name, and either may share one
        // with a slash command)
        var menuOwners = new Dictionary<(string, int), Candidate>();
        var keptMenus = new List<Candidate>();
        foreach (var cm in contextMenus)
        {
            var key = (cm.SlashName!, cm.ContextMenuType!.Value);
            if (menuOwners.TryGetValue(key, out var first))
            {
                ReportDuplicate(cm, "{0} menu command name '{1}' is used more than once ('{2}.{3}' and '{4}.{5}'). Discord allows one menu command of a kind per name.",
                    cm.ContextMenuType == 2 ? "User" : "Message", cm.SlashName, first.TypeName, first.MethodName, cm.TypeName, cm.MethodName);
                continue;
            }
            menuOwners[key] = cm;
            keptMenus.Add(cm);
        }
        contextMenus = keptMenus;

        // Discord's limits on whole commands (application-commands.mdx): "a maximum of 8000 characters for combined name,
        // description, and value properties for each command, its options (including subcommands and groups), and
        // choices", counting "only the longest localization for each field (including the default value)"
        void ReportIfTooBig(Candidate command, string name, int size)
        {
            if (size > MaxCommandCharacters)
            {
                ReportError(spc, command.Location, "SDN028", "Command too long for Discord",
                    "Slash command '{0}' has {1} characters across its names, descriptions and choices. Discord allows {2} per command.", name, size, MaxCommandCharacters);
            }
        }
        // Each top-level command with where it is registered: [Global], or its server lists, or neither
        var slashScopes = new List<(Candidate? Command, bool Global, string? Lists)>();

        // Commands of one type that are surely registered in one place together: every [Global] one, every one with
        // neither [Global] nor a server list (all global, or all in each server, as the bot is set up), or every one
        // in a given server list. More than Discord allows in one of those can't all be registered
        void CheckCounts(IEnumerable<(Candidate? Command, bool Global, string? Lists)> scopes, int limit, string kind)
        {
            var places = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (command, global, lists) in scopes)
            {
                IEnumerable<string> keys = global ? new[] { "global" } : lists is null ? new[] { "unlisted" } : lists.Split('\n').Select(static l => "list:" + l);
                foreach (string key in keys)
                {
                    places.TryGetValue(key, out int count);
                    places[key] = ++count;
                    if (count == limit + 1)
                    {
                        string where = key == "global" ? "global ([Global] or [UserInstallable])" : key == "unlisted" ? "without [Global] or a server list" : $"in server list '{key.Substring(5)}'";
                        ReportError(spc, command?.Location, "SDN025", "Too many commands",
                            "There are more than {0} {1} commands {2}. Discord allows {0} of a type in one place (globally, or in one server).", limit, kind, where);
                    }
                }
            }
        }

        // Build definitions array source
        var defsBuilder = new StringBuilder();
        defsBuilder.AppendLine("new global::SimpleDiscordNet.Models.ApplicationCommandDefinition[] {");
        var topLevelNames = new HashSet<string>(grouped.Keys, StringComparer.Ordinal);
        topLevelNames.UnionWith(subGrouped.Keys);
        foreach (var topName in topLevelNames)
        {
            grouped.TryGetValue(topName, out var direct);
            subGrouped.TryGetValue(topName, out var subGroups);

            var groupCandidate = direct?.FirstOrDefault()
                ?? subGroups?.Values.FirstOrDefault()?.FirstOrDefault();
            if (groupCandidate is null) continue;

            // A group is one command on Discord: where it is registered ([Global], [UserInstallable], [ServerList])
            // is read from one class, so classes of one group that disagree are reported rather than one silently winning
            var groupMembers = (direct ?? Enumerable.Empty<Candidate>()).Concat(subGroups?.Values.SelectMany(static s => s) ?? Enumerable.Empty<Candidate>());
            if (groupMembers.FirstOrDefault(c => !SameGroupSettings(c, groupCandidate)) is { } disagreeing)
            {
                ReportError(spc, disagreeing.Location, "SDN018", "Group classes disagree on where the group is registered",
                    "Slash command group '{0}' is split over classes that disagree on [Global], [UserInstallable] or [ServerList] ('{1}' and '{2}'). A group is one command on Discord, so give every class of the group the same ones.",
                    topName, groupCandidate.ContainingType, disagreeing.ContainingType);
            }

            // Likewise its description and translations: the classes that set them must set the same ones
            var described = groupMembers.Where(static c => !string.IsNullOrWhiteSpace(c.GroupDescription)).ToList();
            if (described.FirstOrDefault(c => c.GroupDescription != described[0].GroupDescription) is { } otherDescription)
            {
                ReportError(spc, otherDescription.Location, "SDN018", "Group classes disagree on the group's description",
                    "Slash command group '{0}' has different descriptions in '{1}' and '{2}'. A group is one command on Discord, so give it one description.",
                    topName, described[0].ContainingType, otherDescription.ContainingType);
            }
            var translated = groupMembers.Where(static c => c.GroupLocalizations.Count > 0).ToList();
            if (translated.FirstOrDefault(c => !c.GroupLocalizations.Equals(translated[0].GroupLocalizations)) is { } otherTranslation)
            {
                ReportError(spc, otherTranslation.Location, "SDN018", "Group classes disagree on the group's translations",
                    "Slash command group '{0}' has different [Localized] translations in '{1}' and '{2}'. A group is one command on Discord, so give it one set.",
                    topName, translated[0].ContainingType, otherTranslation.ContainingType);
            }
            if (subGroups is not null)
            {
                foreach (var sg in subGroups)
                {
                    var subDescribed = sg.Value.Where(static c => !string.IsNullOrWhiteSpace(c.SubGroupDescription)).ToList();
                    if (subDescribed.FirstOrDefault(c => c.SubGroupDescription != subDescribed[0].SubGroupDescription) is { } otherSub)
                    {
                        ReportError(spc, otherSub.Location, "SDN018", "Subgroup classes disagree on the subgroup's description",
                            "Subcommand group '{0} {1}' has different descriptions in '{2}' and '{3}'. Give it one description.",
                            topName, sg.Key, subDescribed[0].ContainingType, otherSub.ContainingType);
                    }
                }
            }

            // Discord: a group's subcommands and subgroups, and a subgroup's subcommands, are options, "up to 25"
            int groupEntries = (direct?.Count ?? 0) + (subGroups?.Count ?? 0);
            if (groupEntries > MaxOptions)
            {
                ReportError(spc, groupCandidate.Location, "SDN025", "Too many subcommands",
                    "Slash command group '{0}' has {1} subcommands and subgroups. Discord allows up to {2}.", topName, groupEntries, MaxOptions);
            }
            foreach (var sg in subGroups ?? new Dictionary<string, List<Candidate>>())
            {
                if (sg.Value.Count > MaxOptions)
                {
                    ReportError(spc, sg.Value[0].Location, "SDN025", "Too many subcommands",
                        "Subcommand group '{0} {1}' has {2} subcommands. Discord allows up to {3}.", topName, sg.Key, sg.Value.Count, MaxOptions);
                }
            }

            defsBuilder.AppendLine("    new global::SimpleDiscordNet.Models.ApplicationCommandDefinition { ");
            defsBuilder.AppendLine($"        name = {Lit(topName)}, ");
            defsBuilder.AppendLine("        type = 1,");
            // Read from a class that sets it, whichever class comes first
            var gdesc = described.Count > 0 ? described[0].GroupDescription! : "group";
            var groupTexts = translated.Count > 0 ? translated[0].GroupLocalizations : groupCandidate.GroupLocalizations;
            defsBuilder.AppendLine($"        description = {Lit(gdesc)},");
            if (groupCandidate.Global) defsBuilder.AppendLine("        Global = true,");
            if (groupCandidate.ServerLists is not null) defsBuilder.AppendLine($"        ServerLists = {groupCandidate.ServerLists},");

            // Discord reads default_member_permissions on the top-level command only, so the group gets what every one of
            // its subcommands asks for; each subcommand's own [RequirePermissions] is checked when it runs
            if (SharedPermissions(groupMembers.ToList()) is { } groupPerms)
            {
                defsBuilder.AppendLine($"        default_member_permissions = {PermissionsLit(groupPerms)},");
            }

            // Availability and translations belong to the top-level command, so one marked command sets them for the group
            string groupFields = BuildAvailabilityFields(groupCandidate.Contexts, groupCandidate.IntegrationTypes)
                + BuildLocalizationFields(groupTexts, normalizeNames: true, includeDescriptions: true);
            if (groupFields.Length > 0)
            {
                defsBuilder.AppendLine($"        {groupFields.TrimStart(',', ' ')},");
            }

            defsBuilder.AppendLine("        options = new global::SimpleDiscordNet.Models.ApplicationCommandDefinition[] {");

            if (direct is not null)
            {
                // Repeated names were reported (SDN003) and left out above. A subcommand is an option, which has no
                // default_member_permissions field: its permissions are checked when it runs
                foreach (var sc in direct)
                {
                    var desc = string.IsNullOrWhiteSpace(sc.SlashDescription) ? "command" : sc.SlashDescription!;
                    var optsArray = BuildOptionsArray(sc.Options);
                    var scText = BuildLocalizationFields(sc.Localizations, normalizeNames: true, includeDescriptions: true);
                    defsBuilder.AppendLine($"            new global::SimpleDiscordNet.Models.ApplicationCommandDefinition {{ name = {Lit(sc.SlashName)}, type = 1, description = {Lit(desc)}, options = {optsArray}{scText} }},");
                }
            }

            if (subGroups is not null)
            {
                foreach (var sg in subGroups)
                {
                    var sgdesc = sg.Value.FirstOrDefault(static c => !string.IsNullOrWhiteSpace(c.SubGroupDescription))?.SubGroupDescription ?? "group";

                    defsBuilder.AppendLine($"            new global::SimpleDiscordNet.Models.ApplicationCommandDefinition {{ name = {Lit(sg.Key)}, type = 2, description = {Lit(sgdesc)}, options = new global::SimpleDiscordNet.Models.ApplicationCommandDefinition[] {{");
                    foreach (var sc in sg.Value)
                    {
                        var desc = string.IsNullOrWhiteSpace(sc.SlashDescription) ? "command" : sc.SlashDescription!;
                        var optsArray = BuildOptionsArray(sc.Options);
                        var scText = BuildLocalizationFields(sc.Localizations, normalizeNames: true, includeDescriptions: true);
                        defsBuilder.AppendLine($"                new global::SimpleDiscordNet.Models.ApplicationCommandDefinition {{ name = {Lit(sc.SlashName)}, type = 1, description = {Lit(desc)}, options = {optsArray}{scText} }},");
                    }
                    defsBuilder.AppendLine("            }},");
                }
            }

            defsBuilder.AppendLine("        }");
            defsBuilder.AppendLine("    },");

            // The whole group is one command for Discord's 8000-character limit
            int groupSize = Longest(topName, groupTexts.Select(static l => NormalizeName(l.Name))) + Longest(gdesc, groupTexts.Select(static l => l.Description));
            foreach (var sc in direct ?? new List<Candidate>()) groupSize += CommandSize(sc);
            foreach (var sg in subGroups ?? new Dictionary<string, List<Candidate>>())
            {
                string sgText = sg.Value.FirstOrDefault(static c => !string.IsNullOrWhiteSpace(c.SubGroupDescription))?.SubGroupDescription ?? "group";
                groupSize += TextLength(sg.Key) + TextLength(sgText);
                foreach (var sc in sg.Value) groupSize += CommandSize(sc);
            }
            ReportIfTooBig(groupCandidate, topName, groupSize);
            slashScopes.Add((groupCandidate, groupCandidate.Global, groupCandidate.ServerListKey));
        }

        foreach (var u in ungrouped)
        {
            ReportIfTooBig(u, u.SlashName!, CommandSize(u));
            slashScopes.Add((u, u.Global, u.ServerListKey));
            var desc = string.IsNullOrWhiteSpace(u.SlashDescription) ? "command" : u.SlashDescription!;
            var optsArray = BuildOptionsArray(u.Options);
            var permsField = u.RequiredPermissions.HasValue ? $", default_member_permissions = {PermissionsLit(u.RequiredPermissions.Value)}" : "";
            var extraFields = BuildAvailabilityFields(u.Contexts, u.IntegrationTypes) + BuildLocalizationFields(u.Localizations, normalizeNames: true, includeDescriptions: true);
            var serversField = (u.Global ? ", Global = true" : "") + (u.ServerLists is null ? "" : $", ServerLists = {u.ServerLists}");
            defsBuilder.AppendLine($"    new global::SimpleDiscordNet.Models.ApplicationCommandDefinition {{ name = {Lit(u.SlashName)}, type = 1, description = {Lit(desc)}, options = {optsArray}{permsField}{extraFields}{serversField} }},");
        }

        // The command added by [assembly: GenerateHelp], unless the app already has a slash command or group with that name
        string? helpName = null;
        string helpTitle = "Commands";
        if (help is not null)
        {
            string requested = NormalizeName(help.Name ?? "help");
            if (!IsValidName(requested))
            {
                ReportError(spc, null, "SDN022", "Invalid command name", "[assembly: GenerateHelp] has the name \"{0}\". {1}", requested, NameRule);
            }
            else if (!topLevelOwners.ContainsKey(requested))
            {
                slashScopes.Add((null, false, null));
                helpName = requested;
                helpTitle = help.Title ?? helpTitle;
                string helpDescription = help.Description ?? "List the bot's commands";
                defsBuilder.AppendLine($"    new global::SimpleDiscordNet.Models.ApplicationCommandDefinition {{ name = {Lit(helpName)}, type = 1, description = {Lit(helpDescription)}, contexts = new int[] {{ 0 }} }},");
            }
        }

        // Context menu commands (type 2 = User, type 3 = Message); repeats were reported (SDN003) and left out above
        foreach (var cm in contextMenus)
        {
            if (!cm.ContextMenuType.HasValue) continue;

            // Discord requires an empty description for user and message commands
            var permsField = cm.RequiredPermissions.HasValue ? $", default_member_permissions = {PermissionsLit(cm.RequiredPermissions.Value)}" : "";
            var extraFields = BuildAvailabilityFields(cm.Contexts, cm.IntegrationTypes) + BuildLocalizationFields(cm.Localizations, normalizeNames: false, includeDescriptions: false);
            var serversField = (cm.Global ? ", Global = true" : "") + (cm.ServerLists is null ? "" : $", ServerLists = {cm.ServerLists}");
            defsBuilder.AppendLine($"    new global::SimpleDiscordNet.Models.ApplicationCommandDefinition {{ name = {Lit(cm.SlashName)}, type = {cm.ContextMenuType.Value.ToString(CultureInfo.InvariantCulture)}, description = \"\"{permsField}{extraFields}{serversField} }},");
        }
        defsBuilder.AppendLine("}");

        CheckCounts(slashScopes, MaxSlashCommands, "slash");
        CheckCounts(contextMenus.Where(static c => c.ContextMenuType == 2).Select(static c => ((Candidate?)c, c.Global, c.ServerListKey)), MaxMenuCommands, "user menu");
        CheckCounts(contextMenus.Where(static c => c.ContextMenuType == 3).Select(static c => ((Candidate?)c, c.Global, c.ServerListKey)), MaxMenuCommands, "message menu");

        // Build handler dictionaries
        string BuildHandlerFactory(Candidate c)
        {
            var targetExpr = HandlerTarget(c, "For(ctx)");

            // Generate parameter binding code for options
            var bindingCode = new StringBuilder();
            var paramList = new List<string>();

            if (c.HasContext)
            {
                paramList.Add("ctx");
            }

            if (c.Options.Count > 0)
            {
                bindingCode.Append("var _opts = ctx.Command?.Options ?? (global::System.Collections.Generic.IReadOnlyList<global::SimpleDiscordNet.Models.InteractionOption>)global::System.Array.Empty<global::SimpleDiscordNet.Models.InteractionOption>(); ");

                foreach (var opt in c.Options)
                {
                    if (opt.IsShardContext)
                    {
                        string shardVar = $"_param_{opt.ParameterName}";
                        bindingCode.Append($"var {shardVar} = {ShardContextCode}; ");
                        paramList.Add(shardVar);
                        continue;
                    }

                    string normalizedName = NormalizeName(opt.OptionName);
                    string varName = $"_param_{opt.ParameterName}";
                    string option = $"FindOption(_opts, {Lit(normalizedName)})";

                    // Discord sends entity options as an ID, with the entity itself in the interaction's resolved data
                    string? entityExtraction = opt.TypeName switch
                    {
                        "User" => $"{option}?.String is string _id_{opt.ParameterName} ? ctx.GetResolvedUser(_id_{opt.ParameterName}) : null",
                        "Member" => $"{option}?.String is string _id_{opt.ParameterName} ? ctx.GetResolvedMember(_id_{opt.ParameterName}) : null",
                        "Channel" => $"{option}?.String is string _id_{opt.ParameterName} ? ctx.GetResolvedChannel(_id_{opt.ParameterName}) : null",
                        "Role" => $"{option}?.String is string _id_{opt.ParameterName} ? ctx.GetResolvedRole(_id_{opt.ParameterName}) : null",
                        "Attachment" => $"{option}?.String is string _id_{opt.ParameterName} ? ctx.GetResolvedAttachment(_id_{opt.ParameterName}) : null",
                        _ => null
                    };

                    // An omitted option falls back to the parameter's default value, if it has one
                    string Fallback(string normal) => opt.DefaultValue ?? normal;

                    // A value the parameter can't hold gets a private answer and the handler isn't run, instead of a
                    // wrong value or the generic error: an int outside int's range (Discord's own min_value and
                    // max_value keep it in range, but a definition registered earlier may not have them), or ID text
                    // that isn't a number
                    string Refuse(string message) => $"{{ await ctx.RespondAsync({Lit(message)}, null, true, ct: ct).ConfigureAwait(false); return; }} ";
                    if (opt.ActualTypeName == "int" && opt.EnumExtraction is null)
                    {
                        bindingCode.Append($"if ({option}?.Integer is long _range_{opt.ParameterName} && (_range_{opt.ParameterName} < int.MinValue || _range_{opt.ParameterName} > int.MaxValue)) {Refuse($"❌ The value of '{normalizedName}' is out of range.")}");
                    }
                    else if (opt.ActualTypeName == "ulong" && opt.EnumExtraction is null)
                    {
                        bindingCode.Append($"if ({option}?.String is string _raw_{opt.ParameterName} && !ulong.TryParse(_raw_{opt.ParameterName}, global::System.Globalization.NumberStyles.None, global::System.Globalization.CultureInfo.InvariantCulture, out _)) {Refuse($"❌ The value of '{normalizedName}' must be a whole number of 0 or more.")}");
                    }

                    // Generate extraction code based on type and nullability
                    string extraction;

                    if (entityExtraction is not null)
                    {
                        extraction = entityExtraction;
                    }
                    else if (opt.EnumExtraction is not null)
                    {
                        extraction = opt.EnumExtraction;
                    }
                    else if (opt.IsNullable && opt.DefaultValue is not null)
                    {
                        extraction = opt.ActualTypeName switch
                        {
                            "string" => $"{option}?.String ?? {opt.DefaultValue}",
                            "long" => $"{option}?.Integer ?? {opt.DefaultValue}",
                            "ulong" => $"ulong.TryParse({option}?.String, global::System.Globalization.NumberStyles.None, global::System.Globalization.CultureInfo.InvariantCulture, out ulong _ulongVal_{opt.ParameterName}) ? _ulongVal_{opt.ParameterName} : (ulong?){opt.DefaultValue}",
                            "int" => $"{option}?.Integer is long _intVal_{opt.ParameterName} ? (int)_intVal_{opt.ParameterName} : (int?){opt.DefaultValue}",
                            "bool" => $"{option}?.Boolean ?? {opt.DefaultValue}",
                            "double" => $"{option}?.Number ?? {opt.DefaultValue}",
                            "float" => $"(float?)({option}?.Number ?? {opt.DefaultValue})",
                            _ => "null"
                        };
                    }
                    else if (opt.IsNullable)
                    {
                        // Nullable types - return nullable values
                        extraction = opt.ActualTypeName switch
                        {
                            "string" => $"{option}?.String",
                            "long" => $"{option}?.Integer",
                            "ulong" => $"ulong.TryParse({option}?.String, global::System.Globalization.NumberStyles.None, global::System.Globalization.CultureInfo.InvariantCulture, out ulong _ulongVal_{opt.ParameterName}) ? _ulongVal_{opt.ParameterName} : (ulong?)null",
                            "int" => $"{option}?.Integer is long _intVal_{opt.ParameterName} ? (int)_intVal_{opt.ParameterName} : (int?)null",
                            "bool" => $"{option}?.Boolean",
                            "double" => $"{option}?.Number",
                            "float" => $"(float?){option}?.Number",
                            _ => "null"
                        };
                    }
                    else
                    {
                        // Non-nullable types - provide defaults for value types
                        extraction = opt.ActualTypeName switch
                        {
                            "string" => $"{option}?.String",
                            "long" => $"{option}?.Integer ?? {Fallback("0L")}",
                            "ulong" => $"ulong.TryParse({option}?.String, global::System.Globalization.NumberStyles.None, global::System.Globalization.CultureInfo.InvariantCulture, out ulong _ulongVal_{opt.ParameterName}) ? _ulongVal_{opt.ParameterName} : (ulong){Fallback("0UL")}",
                            "int" => $"(int)({option}?.Integer ?? {Fallback("0L")})",
                            "bool" => $"{option}?.Boolean ?? {Fallback("false")}",
                            "double" => $"{option}?.Number ?? {Fallback("0.0")}",
                            "float" => $"(float)({option}?.Number ?? {Fallback("0.0")})",
                            _ => "null"
                        };
                    }

                    // Add parameter binding with proper nullability handling
                    if (opt.IsNullable)
                    {
                        // Nullable types - extraction already returns nullable, no operator needed
                        bindingCode.Append($"var {varName} = {extraction}; ");
                    }
                    else if (entityExtraction is not null && !opt.IsRequired)
                    {
                        // An optional option whose parameter isn't nullable (Required = false): when the user leaves it out,
                        // the handler gets null instead of being refused, as it does for a string
                        bindingCode.Append($"var {varName} = ({extraction})!; ");
                    }
                    else if (entityExtraction is not null)
                    {
                        // A required entity Discord didn't resolve, such as a chosen user who isn't a member of the
                        // server for a DiscordMember parameter, gets a private answer and the handler isn't run
                        string entityType = opt.TypeName switch
                        {
                            "User" => "global::SimpleDiscordNet.Entities.DiscordUser",
                            "Member" => "global::SimpleDiscordNet.Entities.DiscordMember",
                            "Channel" => "global::SimpleDiscordNet.Entities.DiscordChannel",
                            "Role" => "global::SimpleDiscordNet.Entities.DiscordRole",
                            _ => "global::SimpleDiscordNet.Entities.Attachment"
                        };
                        string refusal = opt.TypeName == "Member"
                            ? $"❌ '{normalizedName}' must be a member of this server."
                            : $"❌ '{normalizedName}' couldn't be found.";
                        bindingCode.Append($"if (({extraction}) is not {entityType} {varName}) {Refuse(refusal)}");
                    }
                    else if (opt.TypeName == "string" && opt.DefaultValue is not null)
                    {
                        bindingCode.Append($"var {varName} = {extraction} ?? {opt.DefaultValue}; ");
                    }
                    else if (opt.TypeName == "string" && !opt.IsRequired)
                    {
                        // An optional option whose parameter isn't nullable (Required = false, or a null default in code
                        // without nullable annotations): when the user leaves it out, the handler gets null, the parameter's
                        // own default, instead of an exception
                        bindingCode.Append($"var {varName} = {extraction}!; ");
                    }
                    else if (opt.TypeName == "string")
                    {
                        // Required reference types - throw descriptive exception if null instead of using null-forgiving
                        bindingCode.Append($"var {varName} = {extraction} ?? throw new global::System.InvalidOperationException({Lit($"Required parameter '{opt.ParameterName}' of type '{opt.TypeName}' was null.")}); ");
                    }
                    else
                    {
                        // Required value types - extraction already has default value fallback
                        bindingCode.Append($"var {varName} = {extraction}; ");
                    }

                    paramList.Add(varName);
                }
            }

            string paramStr = string.Join(", ", paramList);
            string call = $"{bindingCode}{CallCode(c, $"{targetExpr}.{c.CallName}({paramStr})")}";

            // Only use 'static' keyword if the method is actually static
            string lambdaModifier = c.IsStatic ? "static " : "";
            return $"new global::SimpleDiscordNet.Commands.CommandHandler(HasContext: {(c.HasContext ? "true" : "false")}, AutoDefer: {(c.AutoDefer ? "true" : "false")}, DeferEphemeral: {(c.DeferEphemeral ? "true" : "false")}, Invoke: {lambdaModifier}async (ctx, ct) => {{ {call} }}{ChecksField(c)}) {{ {OwnerField} }}";
        }

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("namespace SimpleDiscordNet.Generated");
        sb.AppendLine("{");

        // Each bot has its own instance of a handler class, created on the bot's first call with that bot's services.
        // The holder keeps only the code that creates one; the instances live in each bot.
        // Methods generated code can't call (SDN029) get no holder: their class may be one it can't name or create
        var callable = candidates.Where(static c => !c.IsStatic && c.Problems.All(static p => p.Id != "SDN029")).ToList();
        foreach (var typeName in callable.Select(static c => c.ContainingType).Distinct())
        {
            // Check if ANY instance method from this type has a default constructor
            var instanceMethod = callable.FirstOrDefault(c => c.ContainingType == typeName);
            if (instanceMethod == null || !instanceMethod.HasDefaultCtor) continue; // will diagnose below

            var arguments = instanceMethod.InjectedTypes.Select(static t => $"_services.Get<{t}>()");
            string typeCode = instanceMethod.ContainingTypeCode;
            string instances = $"global::SimpleDiscordNet.Commands.HandlerInstances<{typeCode}>";
            sb.AppendLine($"    internal static class __InstHolder_{SanitizeId(typeName)} {{ internal static readonly {instances} Instances = new {instances}(static _services => new {typeCode}({string.Join(", ", arguments)})); }}");
        }

        foreach (var form in forms)
        {
            EmitModalForm(sb, form);
        }

        // Generated manifest/provider
        sb.AppendLine("    internal sealed class __GeneratedManifest : global::SimpleDiscordNet.Commands.IGeneratedManifest");
        sb.AppendLine("    {");
        sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("        private static global::SimpleDiscordNet.Models.InteractionOption? FindOption(global::System.Collections.Generic.IReadOnlyList<global::SimpleDiscordNet.Models.InteractionOption> options, string name)");
        sb.AppendLine("        {");
        sb.AppendLine("            foreach (var opt in options)");
        sb.AppendLine("            {");
        sb.AppendLine("                if (opt.Name == name) return opt;");
        sb.AppendLine("            }");
        sb.AppendLine("            return null;");
        sb.AppendLine("        }");
        sb.AppendLine();
        // Ungrouped slash commands (command type 1)
        sb.AppendLine("        public global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler> Ungrouped { get; } = new global::System.Collections.Generic.Dictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>(global::System.StringComparer.Ordinal)");
        sb.AppendLine("        {");
        foreach (var u in ungrouped)
        {
            if (!u.IsStatic && !u.HasDefaultCtor) continue;
            sb.AppendLine($"            [{Lit(u.SlashName)}] = {BuildHandlerFactory(u)},");
        }
        if (helpName is not null)
        {
            sb.AppendLine($"            [{Lit(helpName)}] = new global::SimpleDiscordNet.Commands.CommandHandler(HasContext: true, AutoDefer: true, DeferEphemeral: true, Invoke: static async (ctx, ct) => await global::SimpleDiscordNet.Commands.HelpFormatter.SendAsync(ctx, s_helpEntries, {Lit(helpTitle)}, ct).ConfigureAwait(false)) {{ {OwnerField} }},");
        }
        sb.AppendLine("        };");

        // Menu commands, by kind and name: Discord keeps names per command type, so a menu may share a slash command's name
        const string menuKey = "(global::SimpleDiscordNet.Commands.MenuCommandType Type, string Name)";
        sb.AppendLine($"        public global::System.Collections.Generic.IReadOnlyDictionary<{menuKey}, global::SimpleDiscordNet.Commands.CommandHandler> Menus {{ get; }} = new global::System.Collections.Generic.Dictionary<{menuKey}, global::SimpleDiscordNet.Commands.CommandHandler>()");
        sb.AppendLine("        {");
        foreach (var cm in contextMenus)
        {
            if (!cm.IsStatic && !cm.HasDefaultCtor) continue;
            string kind = cm.ContextMenuType == 2 ? "User" : "Message";
            sb.AppendLine($"            [(global::SimpleDiscordNet.Commands.MenuCommandType.{kind}, {Lit(cm.SlashName)})] = {BuildHandlerFactory(cm)},");
        }
        sb.AppendLine("        };");

        // Grouped
        sb.AppendLine("        public global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>> Grouped { get; } = new global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>>(global::System.StringComparer.Ordinal)");
        sb.AppendLine("        {");
        foreach (var g in grouped)
        {
            sb.AppendLine($"            [{Lit(g.Key)}] = new global::System.Collections.Generic.Dictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>(global::System.StringComparer.Ordinal)");
            sb.AppendLine("            {");
            foreach (var sc in g.Value)
            {
                if (!sc.IsStatic && !sc.HasDefaultCtor) continue;
                sb.AppendLine($"                [{Lit(sc.SlashName)}] = {BuildHandlerFactory(sc)},");
            }
            sb.AppendLine("            },");
        }
        sb.AppendLine("        };");

        // SubGrouped
        sb.AppendLine("        public global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>>> SubGrouped { get; } = new global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>>>(global::System.StringComparer.Ordinal)");
        sb.AppendLine("        {");
        foreach (var g in subGrouped)
        {
            sb.AppendLine($"            [{Lit(g.Key)}] = new global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>>(global::System.StringComparer.Ordinal)");
            sb.AppendLine("            {");
            foreach (var sg in g.Value)
            {
                sb.AppendLine($"                [{Lit(sg.Key)}] = new global::System.Collections.Generic.Dictionary<string, global::SimpleDiscordNet.Commands.CommandHandler>(global::System.StringComparer.Ordinal)");
                sb.AppendLine("                {");
                foreach (var sc in sg.Value)
                {
                    if (!sc.IsStatic && !sc.HasDefaultCtor) continue;
                    sb.AppendLine($"                    [{Lit(sc.SlashName)}] = {BuildHandlerFactory(sc)},");
                }
                sb.AppendLine("                },");
            }
            sb.AppendLine("            },");
        }
        sb.AppendLine("        };");

        // Components
        sb.AppendLine("        public global::System.Collections.Generic.IReadOnlyList<global::SimpleDiscordNet.Commands.ComponentHandler> Components { get; } = new global::System.Collections.Generic.List<global::SimpleDiscordNet.Commands.ComponentHandler>");
        sb.AppendLine("        {");
        // One handler per route (attribute). Two routes that take the same interactions would leave one silently
        // unused, so a repeat is reported (SDN031) and left out
        var takenRoutes = new List<(ComponentRoute Route, Candidate Handler)>();
        foreach (var c in components)
        {
            if (!c.IsStatic && !c.HasDefaultCtor) continue;
            foreach (var route in c.Routes)
            {
                if (takenRoutes.FirstOrDefault(t => RoutesOverlap(t.Route, route)) is { Handler: { } first })
                {
                    ReportError(spc, c.Location, "SDN031", "Duplicate component handler",
                        "The component ID \"{0}\" of '{1}.{2}' is also handled by '{3}.{4}' for the same kind of interaction, so one of them would never run.",
                        route.Id, c.TypeName, c.MethodName, first.TypeName, first.MethodName);
                    continue;
                }
                takenRoutes.Add((route, c));

                var handlerArgs = new List<string>();
                if (c.HasContext) handlerArgs.Add("ctx");
                // The modal form, [ShardContext] values and ID parts, in parameter order
                handlerArgs.AddRange(route.TemplateArguments);
                string handlerTarget = HandlerTarget(c, "For(ctx)");
                string handlerModifier = c.IsStatic ? "static " : string.Empty;
                string handlerCall = $"{handlerTarget}.{c.CallName}({string.Join(", ", handlerArgs)})";
                string invoker = $"{handlerModifier}async (ctx, ct) => {{ {CallCode(c, handlerCall)} }}";
                string templateField = route.IsTemplate ? $", Template: new global::SimpleDiscordNet.Commands.ComponentIdTemplate({Lit(route.Id)})" : string.Empty;
                string typeField = route.ComponentType is { } type ? $", ComponentType: (global::SimpleDiscordNet.Primitives.ComponentType){type.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
                string modalField = route.ModalOnly ? ", ModalOnly: true" : string.Empty;
                sb.AppendLine($"            new global::SimpleDiscordNet.Commands.ComponentHandler({Lit(route.Id)}, {route.Prefix.ToString().ToLowerInvariant()}, {c.HasContext.ToString().ToLowerInvariant()}, {c.AutoDefer.ToString().ToLowerInvariant()}, {c.DeferEphemeral.ToString().ToLowerInvariant()}, {invoker}{ChecksField(c)}{templateField}{typeField}{modalField}) {{ {OwnerField} }},");
            }
        }
        sb.AppendLine("        };");

        // Autocomplete handlers
        sb.AppendLine("        public global::System.Collections.Generic.IReadOnlyDictionary<string, global::SimpleDiscordNet.Commands.AutocompleteHandler> AutocompleteHandlers { get; } = new global::System.Collections.Generic.Dictionary<string, global::SimpleDiscordNet.Commands.AutocompleteHandler>(global::System.StringComparer.Ordinal)");
        sb.AppendLine("        {");
        // Each slash command's checks by its path as an autocomplete key starts: name, or group:subcommand, or
        // group:subgroup:subcommand. Later ones win, as they do in the handler dictionaries above.
        var commandChecks = new Dictionary<string, EquatableArray<string>>(StringComparer.Ordinal);
        foreach (var u in ungrouped) commandChecks[u.SlashName!] = u.Checks;
        foreach (var g in grouped)
        {
            foreach (var sc in g.Value) commandChecks[$"{g.Key}:{sc.SlashName}"] = sc.Checks;
        }
        foreach (var g in subGrouped)
        {
            foreach (var sg in g.Value)
            {
                foreach (var sc in sg.Value) commandChecks[$"{g.Key}:{sg.Key}:{sc.SlashName}"] = sc.Checks;
            }
        }
        foreach (var a in autocompletes)
        {
            if (!a.IsStatic && !a.HasDefaultCtor) continue; // reported as SDN001 below

            // The key Discord's interaction gives: the command's path and the option, with names as registered
            string path = AutocompletePath(a);
            string key = $"{path}:{NormalizeName(a.AutocompleteOptionName!)}";

            // Suggestions only for those who may use the command: its checks and the method's own, without cooldowns,
            // so typing doesn't use one up
            var autocompleteChecks = new List<string>();
            if (commandChecks.TryGetValue(path, out var targetChecks)) autocompleteChecks.AddRange(targetChecks.Where(static c => !IsCooldownCheck(c)));
            foreach (string own in a.Checks)
            {
                if (!IsCooldownCheck(own) && !autocompleteChecks.Contains(own)) autocompleteChecks.Add(own);
            }

            string autocompleteTarget = HandlerTarget(a, "For(ctx)");
            string autocompleteCall = $"{autocompleteTarget}.{a.CallName}({string.Join(", ", (a.HasContext ? new[] { "ctx" } : System.Array.Empty<string>()).Concat(a.TemplateArguments))})";
            string getChoices = a.ReturnKind == ReturnShape.AwaitableValue
                ? $"var choices = await {autocompleteCall}.ConfigureAwait(false);"
                : $"var choices = {autocompleteCall}; await global::System.Threading.Tasks.Task.CompletedTask;";
            string invoker = $"{(a.IsStatic ? "static " : string.Empty)}async (ctx, ct) => {{ {getChoices} if (choices is not null) return choices; return global::System.Array.Empty<global::SimpleDiscordNet.Models.CommandChoice>(); }}";
            sb.AppendLine($"            [{Lit(key)}] = new global::SimpleDiscordNet.Commands.AutocompleteHandler(Invoke: {invoker}{ChecksField(autocompleteChecks)}),");
        }
        sb.AppendLine("        };");

        // Definitions
        sb.AppendLine($"        public global::SimpleDiscordNet.Models.ApplicationCommandDefinition[] Definitions {{ get; }} = {defsBuilder};");

        // Help index (basic)
        sb.AppendLine("        public global::System.Collections.Generic.IReadOnlyDictionary<string, string> HelpIndex => s_help;");
        sb.AppendLine("        private static readonly global::System.Collections.Generic.Dictionary<string, string> s_help = new global::System.Collections.Generic.Dictionary<string, string>(global::System.StringComparer.Ordinal)");
        sb.AppendLine("        {");
        foreach (var u in ungrouped)
        {
            var desc = string.IsNullOrWhiteSpace(u.SlashDescription) ? "command" : u.SlashDescription!;
            sb.AppendLine($"            [{Lit($"/{u.SlashName}")}] = {Lit(desc)},");
        }
        foreach (var g in grouped)
        {
            foreach (var sc in g.Value)
            {
                var desc = string.IsNullOrWhiteSpace(sc.SlashDescription) ? "command" : sc.SlashDescription!;
                sb.AppendLine($"            [{Lit($"/{g.Key} {sc.SlashName}")}] = {Lit(desc)},");
            }
        }
        foreach (var g in subGrouped)
        {
            foreach (var sg in g.Value)
            {
                foreach (var sc in sg.Value)
                {
                    var desc = string.IsNullOrWhiteSpace(sc.SlashDescription) ? "command" : sc.SlashDescription!;
                    sb.AppendLine($"            [{Lit($"/{g.Key} {sg.Key} {sc.SlashName}")}] = {Lit(desc)},");
                }
            }
        }
        sb.AppendLine("        };");

        // The help command's list: the same commands, with what it needs to leave out owner-only commands and commands
        // limited to server lists that don't hold the server it is used in
        static string HelpEntryCode(string path, Candidate command)
        {
            string desc = string.IsNullOrWhiteSpace(command.SlashDescription) ? "command" : command.SlashDescription!;
            return $"            new global::SimpleDiscordNet.Commands.HelpEntry({Lit(path)}, {Lit(desc)}, {(command.OwnerOnly ? "true" : "false")}, {command.ServerLists ?? "null"}),";
        }
        sb.AppendLine("        private static readonly global::SimpleDiscordNet.Commands.HelpEntry[] s_helpEntries = new global::SimpleDiscordNet.Commands.HelpEntry[]");
        sb.AppendLine("        {");
        foreach (var u in ungrouped) sb.AppendLine(HelpEntryCode($"/{u.SlashName}", u));
        foreach (var g in grouped)
        {
            foreach (var sc in g.Value) sb.AppendLine(HelpEntryCode($"/{g.Key} {sc.SlashName}", sc));
        }
        foreach (var g in subGrouped)
        {
            foreach (var sg in g.Value)
            {
                foreach (var sc in sg.Value) sb.AppendLine(HelpEntryCode($"/{g.Key} {sg.Key} {sc.SlashName}", sc));
            }
        }
        sb.AppendLine("        };");

        sb.AppendLine("    }");

        sb.AppendLine("    internal sealed class __GeneratedProvider : global::SimpleDiscordNet.Commands.IGeneratedManifestProvider");
        sb.AppendLine("    {");
        sb.AppendLine("        public global::SimpleDiscordNet.Commands.IGeneratedManifest CreateManifest() => new __GeneratedManifest();");
        sb.AppendLine("    }");

        // Owner-only handlers live in their own sealed class: the registry reads the assembly from its type, which other
        // code can't fake, and nothing else lists it
        var ownerRegistrations = ownerHandlers.Where(static c => c.IsStatic || c.HasDefaultCtor).ToList();
        if (ownerRegistrations.Count > 0)
        {
            sb.AppendLine("    internal sealed class __GeneratedOwnerEvents : global::SimpleDiscordNet.Commands.IOwnerEventProvider");
            sb.AppendLine("    {");
            sb.AppendLine("        public global::System.Collections.Generic.IReadOnlyList<global::SimpleDiscordNet.Commands.OwnerEventDefinition> OwnerEvents { get; } = new global::SimpleDiscordNet.Commands.OwnerEventDefinition[]");
            sb.AppendLine("        {");
            foreach (var handler in ownerRegistrations)
            {
                foreach (var (kind, filter) in handler.OwnerEvents)
                {
                    sb.AppendLine($"            {OwnerHandlerCode(handler, kind, filter)}");
                }
            }
            sb.AppendLine("        };");
            sb.AppendLine("    }");
        }

        // [On...] handlers, each kept in a field so the same handler can be taken off its event again
        var eventSubscriptions = new List<string>();
        var eventFields = new List<string>();
        foreach (var handler in eventHandlers.Where(static c => c.IsStatic || c.HasDefaultCtor))
        {
            for (int i = 0; i < handler.EventNames.Count; i++)
            {
                var (field, subscribe) = EventHandlerCode(handler, handler.EventNames[i], handler.EventDelegateTypes[i], eventFields.Count);
                eventFields.Add(field);
                eventSubscriptions.Add(subscribe);
            }
        }
        if (eventFields.Count > 0)
        {
            sb.AppendLine($"    internal static class {EventHandlersClass}");
            sb.AppendLine("    {");
            foreach (string field in eventFields) sb.AppendLine($"        {field}");
            sb.AppendLine("    }");
        }

        sb.AppendLine("    internal static class __GeneratedModuleInitializer");
        sb.AppendLine("    {");
        sb.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("        public static void Init()");
        sb.AppendLine("        {");
        sb.AppendLine("            global::SimpleDiscordNet.Commands.GeneratedRegistry.Register(new __GeneratedProvider());");
        foreach (var form in forms)
        {
            sb.AppendLine($"            global::SimpleDiscordNet.Commands.ModalFormRegistry.Register(new global::SimpleDiscordNet.Commands.ModalFormDefinition(typeof({form.TypeName}), {Lit(form.Id)}, {Lit(form.Title)}, static initial => {ModalHelperName(form.TypeName)}.Build(({form.TypeName}?)initial)));");
        }
        foreach (string subscribe in eventSubscriptions)
        {
            sb.AppendLine($"            {subscribe}");
        }
        if (ownerRegistrations.Count > 0)
        {
            sb.AppendLine("            global::SimpleDiscordNet.Commands.OwnerEventRegistry.Register(new __GeneratedOwnerEvents());");
        }
        if (errorHandlers.FirstOrDefault(static c => c.Problems.Count == 0 && (c.IsStatic || c.HasDefaultCtor)) is { } errorHandler)
        {
            sb.AppendLine($"            {ErrorHandlerCode(errorHandler)}");
        }
        sb.AppendLine("        }");
        sb.AppendLine("    }");

        sb.AppendLine("}");

        spc.AddSource($"{SanitizeId(assemblyName)}_SimpleDiscordNet_GeneratedManifest.g.cs", sb.ToString());

        // Report diagnostics for unsupported patterns
        foreach (var c in candidates.Where(static c => !c.IsStatic && !c.HasDefaultCtor))
        {
            if (c.InStruct)
            {
                ReportError(spc, c.Location, "SDN001", "Handler type can't be created",
                    "Type '{0}' is a struct, which can't hold a bot's handler instance. Make the method '{1}' static, or make the type a class.",
                    c.ContainingType, c.MethodName);
                continue;
            }
            ReportError(spc, c.Location, "SDN001", "Handler type can't be created",
                "Type '{0}' needs a public constructor whose parameters are services, or the method '{1}' must be static.",
                c.ContainingType, c.MethodName);
        }
    }

    /// <summary>
    /// The permissions a group's top-level command asks for: the bits every subcommand's [RequirePermissions] has. Null
    /// when a subcommand has no [RequirePermissions] or they have no bit in common; "0" (administrators only, as Discord
    /// reads it) only when every subcommand asks for 0.
    /// </summary>
    private static ulong? SharedPermissions(IReadOnlyList<Candidate> members)
    {
        if (members.Count == 0 || members.Any(static m => !m.RequiredPermissions.HasValue)) return null;
        if (members.All(static m => m.RequiredPermissions!.Value == 0)) return 0;

        ulong shared = ulong.MaxValue;
        foreach (var member in members) shared &= member.RequiredPermissions!.Value;
        return shared == 0 ? null : shared;
    }

    /// <summary>
    /// The path of the command an [Autocomplete] method serves, as names joined by ':' the way the key is built from an
    /// interaction. A name with spaces is the full path; a single name in a [SlashCommandGroup] class is a subcommand
    /// of that group (and subgroup). Names are normalized as the commands are registered.
    /// </summary>
    private static string AutocompletePath(Candidate autocomplete)
    {
        string name = autocomplete.AutocompleteCommandName!.Trim();
        if (name.IndexOf(' ') >= 0)
            return string.Join(":", name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(NormalizeName));

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(autocomplete.GroupName))
        {
            parts.Add(NormalizeName(autocomplete.GroupName!));
            if (!string.IsNullOrWhiteSpace(autocomplete.SubGroupName)) parts.Add(NormalizeName(autocomplete.SubGroupName!));
        }
        parts.Add(NormalizeName(name));
        return string.Join(":", parts);
    }

    private static string FormatDefaultValue(object? value)
    {
        if (value is null) return "null";
        return value is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture)
            : value.ToString() ?? "null";
    }

    /// <summary>
    /// A slash command, group or option name as Discord takes it: trimmed and lowercased ("If there is a lowercase
    /// variant of any letters used, you must use those", application-commands.mdx, Application Command Naming).
    /// Nothing is removed or replaced: a name that still breaks Discord's rule is reported (SDN022, <see cref="IsValidName"/>).
    /// </summary>
    private static string NormalizeName(string name) => name.Trim().ToLowerInvariant();

    /// <summary>Discord's longest command and option name: "1-32 characters" (application-commands.mdx).</summary>
    private const int MaxNameLength = 32;

    /// <summary>The rule a slash command, group or option name breaks, for SDN022's message.</summary>
    private const string NameRule = "Discord takes 1 to 32 lowercase letters, numbers, '-' and '_' (any language's letters, and Devanagari and Thai characters), with no spaces.";

    // The limits below are quoted from application-commands.mdx (Application Command Structure, Option Structure,
    // Option Type, Option Choice Structure and the command counts)

    /// <summary>"Description for CHAT_INPUT ... commands, 1-100 characters"; options: "1-100 character description".</summary>
    private const int MaxDescriptionLength = 100;

    /// <summary>Options: "max of 25"; subcommand options: "up to 25".</summary>
    private const int MaxOptions = 25;

    /// <summary>Choices: "max 25".</summary>
    private const int MaxChoices = 25;

    /// <summary>A choice: "1-100 character choice name", value "up to 100 characters if string".</summary>
    private const int MaxChoiceText = 100;

    /// <summary>min_length "(minimum of 0, maximum of 6000)", max_length "(minimum of 1, maximum of 6000)".</summary>
    private const int MaxOptionLength = 6000;

    /// <summary>2^53-1: INTEGER options take "Any integer between -2^53+1 and 2^53-1".</summary>
    private const double MaxSafeInteger = 9007199254740991d;

    /// <summary>"Slash commands can have a maximum of 8000 characters for combined name, description, and value properties".</summary>
    private const int MaxCommandCharacters = 8000;

    /// <summary>"100 global CHAT_INPUT commands", and "the same amount of guild-specific commands per guild".</summary>
    private const int MaxSlashCommands = 100;

    /// <summary>"15 global USER commands" and "15 global MESSAGE commands", and the same per guild.</summary>
    private const int MaxMenuCommands = 15;

    private static string FormatLimit(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "unset";

    /// <summary>
    /// True if a normalized slash command, group or option name matches Discord's rule,
    /// ^[-_ʼ\p{L}\p{N}\p{sc=Deva}\p{sc=Thai}]{1,32}$ with the unicode flag (application-commands.mdx, Application
    /// Command Naming): 1 to 32 code points, each a letter, a number, '-', '_', U+02BC, or a Devanagari or Thai character.
    /// </summary>
    private static bool IsValidName(string name)
    {
        int count = 0;
        for (int i = 0; i < name.Length; i++)
        {
            int codePoint;
            if (char.IsHighSurrogate(name[i]) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]))
            {
                codePoint = char.ConvertToUtf32(name[i], name[i + 1]);
                i++;
            }
            else
            {
                codePoint = name[i];
            }
            if (!IsNameCharacter(name, i, codePoint)) return false;
            count++;
        }
        return count is >= 1 and <= MaxNameLength;
    }

    /// <summary>One code point of a name: \p{L}, \p{N}, '-', '_', U+02BC, \p{sc=Deva} or \p{sc=Thai}.</summary>
    private static bool IsNameCharacter(string name, int index, int codePoint)
    {
        if (codePoint is '-' or '_' or 0x02BC) return true;
        // The script ranges of Devanagari (U+0900-097F, U+A8E0-A8FF) and Thai (U+0E01-0E3A, U+0E40-0E5B); the danda
        // signs U+0964 and U+0965 are shared with other scripts (Common), so the regex doesn't allow them by script
        if ((codePoint is >= 0x0900 and <= 0x097F && codePoint is not (0x0964 or 0x0965))
            || codePoint is >= 0xA8E0 and <= 0xA8FF
            || codePoint is >= 0x0E01 and <= 0x0E3A or >= 0x0E40 and <= 0x0E5B)
            return true;
        // \p{L} and \p{N}, read for the code point at index (the low half for a surrogate pair)
        int at = codePoint > 0xFFFF ? index - 1 : index;
        return char.IsLetter(name, at) || char.IsNumber(name, at);
    }

    /// <summary>The length of a text in code points, the way Discord counts characters.</summary>
    private static int TextLength(string? text)
    {
        if (text is null) return 0;
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            count++;
        }
        return count;
    }

    private static string SanitizeId(string id)
    {
        if (string.IsNullOrEmpty(id)) return "_";

        var sb = new StringBuilder(id.Length + 9);
        bool changed = false;
        foreach (char ch in id)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
                changed = true;
            }
        }

        // A name with a character replaced gets a short hash of the original, so "A.B" and "A_B" (two different types)
        // don't end up with the same generated name. The hash is the same on every build.
        if (changed)
        {
            uint hash = 2166136261;
            foreach (char ch in id) hash = unchecked((hash ^ ch) * 16777619);
            sb.Append('_').Append(hash.ToString("x8", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>True for the option types whose choices have number values (Discord's INTEGER and NUMBER).</summary>
    private static bool IsNumberOption(string typeName) => typeName is "long" or "int" or "double" or "float";

    private static int? ChannelTypeNumber(string text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : null;

    /// <summary>A choice's number as code, or null if the text isn't a finite number.</summary>
    private static string? ChoiceNumber(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && !double.IsNaN(number) && !double.IsInfinity(number)
            ? number.ToString("R", CultureInfo.InvariantCulture)
            : null;

    /// <summary>
    /// The choices of a [CommandOption] Choices text, "Label:value,Label2:value2"; parts without a colon are skipped.
    /// Only that text form is split; [CommandChoice] and enum choices are kept as pairs and never pass through here.
    /// </summary>
    private static IEnumerable<(string Label, string Value)> ChoiceParts(string choices)
    {
        foreach (var choice in choices.Split(','))
        {
            var parts = choice.Split(new[] { ':' }, 2);
            if (parts.Length == 2) yield return (parts[0].Trim(), parts[1].Trim());
        }
    }

    private static string BuildOptionsArray(IEnumerable<OptionParameter> allOptions)
    {
        // [ShardContext] parameters are filled by the library and never sent to Discord
        var options = allOptions.Where(static o => !o.IsShardContext).ToList();
        if (options.Count == 0) return "null";

        var sb = new StringBuilder();
        sb.Append("new global::SimpleDiscordNet.Models.ApplicationCommandDefinition[] { ");
        foreach (var opt in options)
        {
            // Discord option types: 3=STRING, 4=INTEGER, 5=BOOLEAN, 6=USER, 7=CHANNEL, 8=ROLE, 9=MENTIONABLE, 10=NUMBER, 11=ATTACHMENT
            int discordType = opt.TypeName switch
            {
                "string" => 3,
                "ulong" => 3,
                "long" => 4,
                "int" => 4,
                "bool" => 5,
                "User" => 6,
                "Member" => 6,
                "Channel" => 7,
                "Role" => 8,
                "double" => 10,
                "float" => 10,
                "Attachment" => 11,
                _ => 3 // Enums are string options, with a choice for each value
            };

            string optName = NormalizeName(opt.OptionName);
            string discordTypeLiteral = discordType.ToString(CultureInfo.InvariantCulture);

            sb.Append($"new global::SimpleDiscordNet.Models.ApplicationCommandDefinition {{ name = {Lit(optName)}, type = {discordTypeLiteral}, description = {Lit(opt.Description)}, required = {opt.IsRequired.ToString().ToLowerInvariant()}");

            // Add string constraints
            if (opt.MinLength.HasValue)
                sb.Append($", min_length = {opt.MinLength.Value.ToString(CultureInfo.InvariantCulture)}");
            if (opt.MaxLength.HasValue)
                sb.Append($", max_length = {opt.MaxLength.Value.ToString(CultureInfo.InvariantCulture)}");

            // Add numeric constraints, written so they read back exactly (a value that isn't a finite number in range was
            // reported as SDN019). An int parameter holds only int values, so Discord is told int's range when it has no
            // narrower one, and refuses anything outside it
            bool intParameter = opt.TypeName == "int";
            double? minValue = opt.MinValue ?? (intParameter ? int.MinValue : null);
            double? maxValue = opt.MaxValue ?? (intParameter ? int.MaxValue : null);
            if (minValue is { } min && !double.IsNaN(min) && !double.IsInfinity(min))
                sb.Append($", min_value = {min.ToString("R", CultureInfo.InvariantCulture)}");
            if (maxValue is { } max && !double.IsNaN(max) && !double.IsInfinity(max))
                sb.Append($", max_value = {max.ToString("R", CultureInfo.InvariantCulture)}");

            // Add channel types
            if (!string.IsNullOrWhiteSpace(opt.ChannelTypes))
            {
                var typesParts = opt.ChannelTypes!.Split(',');
                var channelTypesList = new List<string>(typesParts.Length);
                foreach (var part in typesParts)
                {
                    // Written as numbers only; anything else was reported as SDN019
                    if (ChannelTypeNumber(part.Trim()) is { } channelType)
                        channelTypesList.Add(channelType.ToString(CultureInfo.InvariantCulture));
                }
                sb.Append($", channel_types = new int[] {{ {string.Join(", ", channelTypesList)} }}");
            }

            // Add choices, each from its own label and value
            if (opt.Choices.Count > 0)
            {
                var choicesList = new List<string>();
                foreach (var (displayName, value) in opt.Choices)
                {
                    // A number option's value is written as a number (one that isn't was reported as SDN019); others as text
                    string? valueExpr = IsNumberOption(opt.TypeName) ? ChoiceNumber(value) : Lit(value);
                    if (valueExpr is null) continue;

                    choicesList.Add($"global::SimpleDiscordNet.Models.CommandChoice.Create({Lit(displayName)}, {valueExpr})");
                }
                if (choicesList.Count > 0)
                {
                    sb.Append($", choices = new global::SimpleDiscordNet.Models.CommandChoice[] {{ {string.Join(", ", choicesList)} }}");
                }
            }

            // Add autocomplete flag
            if (opt.Autocomplete)
                sb.Append($", autocomplete = true");

            sb.Append(BuildLocalizationFields(opt.Localizations, normalizeNames: true, includeDescriptions: true));

            sb.Append(" }, ");
        }
        sb.Append("}");
        return sb.ToString();
    }

    /// <summary>
    /// What the generator read from one method. A record of strings, numbers and <see cref="EquatableArray{T}"/>, with no
    /// symbols or locations, so it compares by value: when an edit doesn't change it, the generator's later steps are
    /// skipped (incremental caching).
    /// </summary>
    private sealed record Candidate
    {
        public string Namespace { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public string ContainingType { get; set; } = string.Empty;
        /// <summary>The containing type as code, with global::, so no name in the generated namespace can hide it.</summary>
        public string ContainingTypeCode { get; set; } = string.Empty;
        public string MethodName { get; set; } = string.Empty;
        /// <summary>The method's name as code: with @ in front of a keyword such as @event.</summary>
        public string CallName { get; set; } = string.Empty;
        public bool IsStatic { get; set; }
        public bool HasDefaultCtor { get; set; }
        public bool HasContext { get; set; }
        public bool IsSlash { get; set; }
        public bool IsAutocomplete { get; set; }
        public int? ContextMenuType { get; set; }
        public string? SlashName { get; set; }
        public string? SlashDescription { get; set; }
        public string? GroupName { get; set; }
        public string? GroupDescription { get; set; }
        /// <summary>True if [Global] or [UserInstallable] makes the command global whatever the bot's startup setting.</summary>
        public bool Global { get; set; }
        /// <summary>Code for the named server lists the command or handler is limited to (new string[] { ... }), or null.</summary>
        public string? ServerLists { get; set; }
        public string? SubGroupName { get; set; }
        public string? SubGroupDescription { get; set; }
        public bool AutoDefer { get; set; }
        public bool DeferEphemeral { get; set; }
        public ulong? RequiredPermissions { get; set; }
        public bool IsComponent { get; set; }
        public string? ComponentId { get; set; }
        public bool ComponentPrefix { get; set; }
        public string? AutocompleteCommandName { get; set; }
        public string? AutocompleteOptionName { get; set; }
        public EquatableArray<OptionParameter> Options { get; set; }
        public EquatableArray<string> UnsupportedParameters { get; set; }
        public ReturnShape ReturnKind { get; set; }
        public string? ReplyKind { get; set; }
        public LocationInfo? Location { get; set; }
        public EquatableArray<string> Checks { get; set; }
        public EquatableArray<string> InjectedTypes { get; set; }
        public EquatableArray<string> EventNames { get; set; }
        /// <summary>For each of <see cref="EventNames"/>, the event's delegate type as code (empty for an unknown event).</summary>
        public EquatableArray<string> EventDelegateTypes { get; set; }
        /// <summary>Owner-only events ([OnRawEvent] and the rest): the kind and, for raw events, the name filter.</summary>
        public EquatableArray<(string Kind, string? Filter)> OwnerEvents { get; set; }
        /// <summary>The call's arguments for an owner-only handler: _bot and/or the cast event data.</summary>
        public string OwnerArguments { get; set; } = string.Empty;
        public bool EventTakesData { get; set; }
        public bool IsErrorHandler { get; set; }
        public bool IsTemplate { get; set; }
        public EquatableArray<string> TemplateArguments { get; set; }
        /// <summary>A component or modal handler's routes: one per attribute, each with its own ID and arguments.</summary>
        public EquatableArray<ComponentRoute> Routes { get; set; }
        public EquatableArray<(string Id, string Title, string Message)> Problems { get; set; }
        public bool IsModalHandler { get; set; }
        public string? ModalFormType { get; set; }
        public string? Contexts { get; set; }
        public string? IntegrationTypes { get; set; }
        /// <summary>The named server lists, lowercased, sorted and joined, to compare classes of one group; null for none.</summary>
        public string? ServerListKey { get; set; }
        /// <summary>True if the method is an instance method of a struct, which can't hold handlers (SDN001).</summary>
        public bool InStruct { get; set; }
        /// <summary>True if [RequireOwner] is on the method or its class; [GenerateHelp] leaves the command out.</summary>
        public bool OwnerOnly { get; set; }
        public EquatableArray<LocalizedText> Localizations { get; set; }
        public EquatableArray<LocalizedText> GroupLocalizations { get; set; }
    }

    /// <summary>One way to reach a component or modal handler: the ID from one attribute and what it matches.</summary>
    private sealed record ComponentRoute
    {
        public string Id { get; set; } = string.Empty;
        public bool Prefix { get; set; }
        /// <summary>The component type it is for (Discord's number), or null for any.</summary>
        public int? ComponentType { get; set; }
        /// <summary>True for a [ModalHandler]: submitted modals only.</summary>
        public bool ModalOnly { get; set; }
        public bool IsTemplate { get; set; }
        /// <summary>The call's arguments after the context, for this route's ID.</summary>
        public EquatableArray<string> TemplateArguments { get; set; }
    }

    private enum ReturnShape
    {
        Void,
        Awaitable,
        AwaitableValue,
        Value
    }

    private sealed record LocalizedText
    {
        public string Locale { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
    }

    private sealed record ModalFormCandidate
    {
        public string TypeName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public LocationInfo? Location { get; set; }
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public bool HasDefaultCtor { get; set; }
        /// <summary>Why generated code can't use the form class at all (SDN036), or null.</summary>
        public string? TypeProblem { get; set; }
        public EquatableArray<ModalField> Fields { get; set; }
        public EquatableArray<string> Problems { get; set; }
        /// <summary>The Discord limits the form breaks (SDN024), each as text for the message.</summary>
        public EquatableArray<string> Limits { get; set; }
    }

    private sealed record ModalField
    {
        public string PropertyName { get; set; } = string.Empty;
        /// <summary>How many options a select, radio or checkbox field offers; 0 for other fields.</summary>
        public int OptionCount { get; set; }
        public string Label { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string ComponentCode { get; set; } = string.Empty;
        public string BindCode { get; set; } = string.Empty;
        /// <summary>True when the generated code reads the property (the form's initial value, <c>initial?.Name</c>), so its getter has to be reachable too.</summary>
        public bool ReadsProperty { get; set; }
    }

    /// <summary>What the generator reads from the compilation itself: the assembly's name and [assembly: GenerateHelp].</summary>
    private sealed record AssemblyInfo
    {
        public string Name { get; set; } = string.Empty;
        public HelpInfo? Help { get; set; }
    }

    /// <summary>The [assembly: GenerateHelp] settings, each null where the attribute leaves it unset.</summary>
    private sealed record HelpInfo
    {
        public string? Name { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
    }

    /// <summary>
    /// Where a diagnostic goes, without the syntax tree, so the models that carry it still compare by value.
    /// </summary>
    private sealed record LocationInfo
    {
        public string FilePath { get; set; } = string.Empty;
        public Microsoft.CodeAnalysis.Text.TextSpan Span { get; set; }
        public Microsoft.CodeAnalysis.Text.LinePositionSpan LineSpan { get; set; }

        public static LocationInfo? From(Location? location)
            => location?.SourceTree is null
                ? null
                : new LocationInfo { FilePath = location.SourceTree.FilePath, Span = location.SourceSpan, LineSpan = location.GetLineSpan().Span };

        /// <summary>
        /// The location in the compilation's syntax tree for the file, so suppressions apply; a location by path alone
        /// when the tree isn't there or has changed under the span.
        /// </summary>
        public Location ToLocation(Compilation compilation)
        {
            foreach (SyntaxTree tree in compilation.SyntaxTrees)
            {
                if (tree.FilePath == FilePath && Span.End <= tree.Length) return Location.Create(tree, Span);
            }
            return Location.Create(FilePath, Span, LineSpan);
        }
    }

    /// <summary>A diagnostic as a value: what it says and where, without the syntax tree.</summary>
    private sealed record DiagnosticData
    {
        public DiagnosticData(string id, string title, string message, DiagnosticSeverity severity, LocationInfo? location, EquatableArray<string> args)
            => (Id, Title, Message, Severity, Location, Args) = (id, title, message, severity, location, args);

        public string Id { get; }
        public string Title { get; }
        public string Message { get; }
        public DiagnosticSeverity Severity { get; }
        public LocationInfo? Location { get; }
        public EquatableArray<string> Args { get; }

        public Diagnostic ToDiagnostic(Compilation compilation)
            => Diagnostic.Create(new DiagnosticDescriptor(Id, Title, Message, "SimpleDiscordNet", Severity, isEnabledByDefault: true),
                Location?.ToLocation(compilation) ?? Microsoft.CodeAnalysis.Location.None, Args.Cast<object?>().ToArray());
    }

    /// <summary>What one run of the output makes: the source file (if any) and the diagnostics, compared by value.</summary>
    private sealed record GeneratedResult
    {
        public GeneratedResult(string? hintName, string? source, EquatableArray<DiagnosticData> diagnostics)
            => (HintName, Source, Diagnostics) = (hintName, source, diagnostics);

        public string? HintName { get; }
        public string? Source { get; }
        public EquatableArray<DiagnosticData> Diagnostics { get; }
    }

    /// <summary>Collects what <see cref="Emit"/> makes, for <see cref="GeneratedResult"/>.</summary>
    private sealed class GeneratorOutput
    {
        private readonly List<DiagnosticData> _diagnostics = new();
        private string? _hintName;
        private string? _source;

        public void AddSource(string hintName, string source) => (_hintName, _source) = (hintName, source);

        public void Report(string id, string title, string message, DiagnosticSeverity severity, LocationInfo? location, params object?[] args)
            => _diagnostics.Add(new DiagnosticData(id, title, message, severity, location,
                new EquatableArray<string>(args.Select(static a => Convert.ToString(a, CultureInfo.InvariantCulture) ?? string.Empty))));

        public GeneratedResult ToResult() => new(_hintName, _source, new EquatableArray<DiagnosticData>(_diagnostics));
    }

    /// <summary>
    /// A read-only array that compares by its items, so records holding one compare by value. Default is empty.
    /// </summary>
    private readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IReadOnlyList<T>
    {
        private readonly T[]? _items;

        public EquatableArray(IEnumerable<T> items) => _items = items.ToArray();

        public int Count => _items?.Length ?? 0;

        public T this[int index] => (_items ?? [])[index];

        public bool Equals(EquatableArray<T> other)
        {
            T[] mine = _items ?? [];
            T[] theirs = other._items ?? [];
            if (mine.Length != theirs.Length) return false;
            var comparer = EqualityComparer<T>.Default;
            for (int i = 0; i < mine.Length; i++)
            {
                if (!comparer.Equals(mine[i], theirs[i])) return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            var comparer = EqualityComparer<T>.Default;
            foreach (T item in _items ?? [])
            {
                hash = unchecked(hash * 31 + (item is null ? 0 : comparer.GetHashCode(item)));
            }
            return hash;
        }

        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)(_items ?? [])).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed record OptionParameter
    {
        public string ParameterName { get; set; } = string.Empty;
        public string OptionName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty; // "string", "long", "int", "bool", "double", "float", "User", "Channel", "Role"
        public string ActualTypeName { get; set; } = string.Empty; // Actual C# type: "string", "long", "ulong", "int", "bool", etc.
        public bool IsNullable { get; set; }
        public bool IsRequired { get; set; }
        public string? DefaultValue { get; set; }

        // Constraints
        public int? MinLength { get; set; }
        public int? MaxLength { get; set; }
        public double? MinValue { get; set; }
        public double? MaxValue { get; set; }
        public string? ChannelTypes { get; set; }
        /// <summary>The option's choices, each as its label and value; empty for none.</summary>
        public EquatableArray<(string Label, string Value)> Choices { get; set; }
        public bool Autocomplete { get; set; }
        public string? EnumExtraction { get; set; }
        public bool IsShardContext { get; set; }
        public EquatableArray<LocalizedText> Localizations { get; set; }
    }
}

/// <summary>String helpers for names Roslyn writes fully qualified.</summary>
internal static class GeneratorNameExtensions
{
    /// <summary>
    /// The name without its leading "global::". Only that exact prefix is removed, so a namespace such as "lobby" or
    /// "Global" keeps every letter (TrimStart with those characters would remove letters too).
    /// </summary>
    public static string WithoutGlobalPrefix(this string name)
        => name.StartsWith("global::", System.StringComparison.Ordinal) ? name.Substring("global::".Length) : name;
}
