namespace SimpleDiscordNet.Commands;

/// <summary>
/// Registers a command (or every command in a class) as a Discord global command, whatever the bot's startup setting
/// (builder.WithCommandRegistration). Global commands work in every server the bot is in; Discord can take up to an
/// hour to show a change. Commands can't be used in DMs unless <see cref="AllowDMs"/> is set; DMs only work for global
/// commands. A command limited by [ServerList] can't also be global. A bot for one server (ForServer) and a client of
/// a host register everything in their own server, so this has no effect there.
/// On a class it counts for the commands of the classes derived from it too (the nearest class that has it counts, so
/// a derived class's own [Global] replaces its base class's); a command's own attribute replaces its class's.
/// Example: [Global] or [Global(AllowDMs = true)]
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class GlobalAttribute : Attribute
{
    /// <summary>Lets the command be used in DMs with the bot as well as in servers. Off by default.</summary>
    public bool AllowDMs { get; set; }
}

/// <summary>
/// Lets people install the command to their own account and use it anywhere, including servers
/// the bot isn't in and private DMs. Enable User Install for your app in the Developer Portal too.
/// Applies to global commands. Use on a method, or on a command group class; on a class it counts for the classes
/// derived from it too (the nearest class that has it counts).
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class UserInstallableAttribute : Attribute;

/// <summary>
/// Translates a command, command group or option for one language. Repeat it for each language.
/// Example: [Localized("de", "hallo", "Sag hallo")]
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Parameter, AllowMultiple = true)]
public sealed class LocalizedAttribute : Attribute
{
    /// <summary>A Discord locale code, such as "de", "fr" or "es-ES".</summary>
    public string Locale { get; }

    /// <summary>The translated name. Slash command and option names must be lowercase with no spaces.</summary>
    public string Name { get; }

    /// <summary>The translated description. Context menu commands don't have one.</summary>
    public string? Description { get; }

    public LocalizedAttribute(string locale, string name, string? description = null)
    {
        Locale = locale;
        Name = name;
        Description = description;
    }
}
