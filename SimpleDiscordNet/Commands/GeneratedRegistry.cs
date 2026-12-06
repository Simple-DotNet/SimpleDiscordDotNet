using SimpleDiscordNet.Models;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Manifest produced by the source generator and consumed by the runtime to register handlers and definitions.
/// </summary>
public interface IGeneratedManifest
{
    /// <summary>Slash commands (Discord's command type 1) without a group, by name.</summary>
    IReadOnlyDictionary<string, CommandHandler> Ungrouped { get; }
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>> Grouped { get; }
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>>> SubGrouped { get; }

    /// <summary>
    /// User-menu and message-menu commands, by their kind and name: Discord keeps names per command type, so a menu can
    /// share its name with a slash command or with a menu of the other kind.
    /// </summary>
    IReadOnlyDictionary<(MenuCommandType Type, string Name), CommandHandler> Menus { get; }
    IReadOnlyList<ComponentHandler> Components { get; }
    IReadOnlyDictionary<string, AutocompleteHandler> AutocompleteHandlers { get; }
    ApplicationCommandDefinition[] Definitions { get; }
    IReadOnlyDictionary<string, string> HelpIndex { get; }
}

/// <summary>
/// Factory for manifests. Implemented by generated code in the consumer assembly.
/// </summary>
public interface IGeneratedManifestProvider
{
    IGeneratedManifest CreateManifest();
}

/// <summary>
/// Default runtime manifest implementation for convenience. Generators can populate this.
/// </summary>
public sealed class RuntimeManifest : IGeneratedManifest
{
    public required IReadOnlyDictionary<string, CommandHandler> Ungrouped { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>> Grouped { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>>> SubGrouped { get; init; }

    /// <summary>User-menu and message-menu commands by kind and name. Empty unless set.</summary>
    public IReadOnlyDictionary<(MenuCommandType Type, string Name), CommandHandler> Menus { get; init; } = new Dictionary<(MenuCommandType Type, string Name), CommandHandler>();
    public required IReadOnlyList<ComponentHandler> Components { get; init; }
    public required IReadOnlyDictionary<string, AutocompleteHandler> AutocompleteHandlers { get; init; }
    public required ApplicationCommandDefinition[] Definitions { get; init; }
    public required IReadOnlyDictionary<string, string> HelpIndex { get; init; }
}

/// <summary>
/// Global registry where generated providers self-register via a ModuleInitializer in the consumer assemblies.
/// </summary>
public static class GeneratedRegistry
{
    private static readonly object Gate = new();
    private static readonly List<IGeneratedManifestProvider> ProvidersList = new();

    public static IReadOnlyList<IGeneratedManifestProvider> Providers
    {
        get { lock (Gate) return ProvidersList.ToArray(); }
    }

    public static void Register(IGeneratedManifestProvider? provider)
    {
        if (provider is null) return;
        lock (Gate)
        {
            ProvidersList.Add(provider);
        }
        // Code loaded while the app runs (a plugin, for example) reaches bots that are already built. Each bot's
        // handler runs on its own: one that throws neither keeps the other bots from the provider nor fails the
        // registering assembly's module initializer
        Action<IGeneratedManifestProvider>? added = ProviderAdded;
        if (added is null) return;
        foreach (Delegate handler in added.GetInvocationList())
        {
            try
            {
                ((Action<IGeneratedManifestProvider>)handler)(provider);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"A bot failed to take the generated commands of {provider.GetType().FullName}: {ex.Message}");
            }
        }
    }

    /// <summary>Raised when attribute code registers after start. Bots subscribe to pick up its commands.</summary>
    internal static event Action<IGeneratedManifestProvider>? ProviderAdded;

    /// <summary>Drops one provider.</summary>
    internal static void Unregister(IGeneratedManifestProvider provider)
    {
        lock (Gate) ProvidersList.Remove(provider);
    }

    /// <summary>Drops an assembly's providers, so an unloaded plugin isn't kept alive by them.</summary>
    internal static void Forget(System.Reflection.Assembly assembly)
    {
        lock (Gate) ProvidersList.RemoveAll(p => p.GetType().Assembly == assembly);
    }
}
