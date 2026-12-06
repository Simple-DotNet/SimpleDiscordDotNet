using System.Globalization;
using System.Text.Json;

namespace SimpleDiscordNet.Models;

/// <summary>
/// A Discord application command as it is registered, globally or in a server, and each of its options, which use the
/// same shape (subcommands and groups nest their options). Build one with <see cref="Commands.CommandBuilder"/>.
/// </summary>
public sealed class ApplicationCommandDefinition
{
    public required string name { get; set; }

    // On a command: 1 = CHAT_INPUT (slash), 2 = USER menu, 3 = MESSAGE menu.
    // On an option: 1 = SUB_COMMAND, 2 = SUB_COMMAND_GROUP, 3 = STRING, 4 = INTEGER, 5 = BOOLEAN, 6 = USER, 7 = CHANNEL, 8 = ROLE, 9 = MENTIONABLE, 10 = NUMBER, 11 = ATTACHMENT
    public int type { get; set; }
    public required string description { get; set; }
    public ApplicationCommandDefinition[]? options { get; set; } // For subcommands or parameters
    public bool? required { get; set; } // For command options

    // String constraints
    public int? min_length { get; set; }
    public int? max_length { get; set; }

    // Numeric constraints (INTEGER and NUMBER types)
    public double? min_value { get; set; }
    public double? max_value { get; set; }

    // Channel type restrictions (CHANNEL type only)
    public int[]? channel_types { get; set; }

    // Choices (STRING, INTEGER, NUMBER)
    public CommandChoice[]? choices { get; set; }

    // Autocomplete flag (cannot be used with choices)
    public bool? autocomplete { get; set; }

    // Permission restrictions (sets default member permissions as a bitset string)
    // Example: "2048" for KickMembers, "0" to restrict to admins only
    // Reference: https://discord.com/developers/docs/topics/permissions
    public string? default_member_permissions { get; set; }

    // Where a global command can be installed: 0 = server, 1 = user
    public int[]? integration_types { get; set; }

    // Where a global command can be used: 0 = server, 1 = bot DM, 2 = private channel
    public int[]? contexts { get; set; }

    // Translations, keyed by Discord locale
    public Dictionary<string, string>? name_localizations { get; set; }
    public Dictionary<string, string>? description_localizations { get; set; }

    /// <summary>
    /// True if the command is registered globally whatever the bot's startup setting ([Global] or [UserInstallable]).
    /// Set by the source generator for attribute commands, and used only for them: a list given to
    /// SetGuildCommandsAsync is sent to that one server as it is, so this is ignored there. Not sent to Discord.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Global { get; set; }

    /// <summary>
    /// Named server lists (bot.AddToServerList) the command is limited to: it is registered only in the servers in
    /// them. Null for no limit. Set by the source generator from [ServerList], and used only for attribute commands:
    /// a list given to SetGuildCommandsAsync is sent to that one server as it is, so this is ignored there.
    /// Not sent to Discord.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string[]? ServerLists { get; set; }

    /// <summary>True if the command is limited to named server lists.</summary>
    internal bool IsLimited => ServerLists is { Length: > 0 };

    /// <summary>
    /// True if the command belongs in this server: it has no limit, or the server is in one of its named lists.
    /// A command limited only to lists that hold no servers belongs nowhere.
    /// </summary>
    internal bool IsFor(ulong guildId, Commands.NamedIdLists? lists)
        => !IsLimited || (lists is not null && lists.ContainsAny(ServerLists!, guildId));

    /// <summary>Returns a copy for server registration. Install and usage contexts only apply to global commands.</summary>
    internal ApplicationCommandDefinition ForGuild()
    {
        ApplicationCommandDefinition copy = (ApplicationCommandDefinition)MemberwiseClone();
        copy.integration_types = null;
        copy.contexts = null;
        return copy;
    }
}

public sealed class CommandChoice
{
    public required string name { get; set; }
    public JsonElement? value { get; set; }

    /// <summary>Creates a choice with a text value.</summary>
    public static CommandChoice Create(string name, string value)
        => new() { name = name, value = ParseValue($"\"{JsonEncodedText.Encode(value)}\"") };

    /// <summary>Creates a choice with a number value.</summary>
    /// <exception cref="ArgumentException">The value is NaN or infinite, which JSON can't hold.</exception>
    public static CommandChoice Create(string name, double value)
    {
        if (!double.IsFinite(value))
            throw new ArgumentException("A choice's number must be finite: JSON has no NaN or infinity.", nameof(value));
        return new() { name = name, value = ParseValue(value.ToString("R", CultureInfo.InvariantCulture)) };
    }

    private static JsonElement ParseValue(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
