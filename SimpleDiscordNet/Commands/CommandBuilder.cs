using System.Globalization;
using SimpleDiscordNet.Models;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Builds a command definition in code, for commands added while the bot runs.
/// Commands written with attributes don't need this; the source generator builds those.
/// <example>
/// <code>
/// ApplicationCommandDefinition hello = CommandBuilder.Slash("hello", "Says hello")
///     .AddString("name", "Who to greet", required: true)
///     .Build();
/// await bot.SetGuildCommandsAsync(guildId, [hello]);
/// </code>
/// </example>
/// </summary>
public sealed class CommandBuilder
{
    // Discord's option types
    private const int SubCommand = 1, SubCommandGroup = 2, StringType = 3, IntegerType = 4, BooleanType = 5,
        UserType = 6, ChannelType = 7, RoleType = 8, MentionableType = 9, NumberType = 10, AttachmentType = 11;

    private readonly ApplicationCommandDefinition _definition;
    private readonly List<ApplicationCommandDefinition> _options = [];
    private readonly bool _isMenu;

    private CommandBuilder(string name, int type, string description, bool isMenu = false)
    {
        _isMenu = isMenu;
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(description);
        _definition = new ApplicationCommandDefinition { name = name, type = type, description = description };
    }

    /// <summary>A slash command. Names are lowercase, 1 to 32 characters, with no spaces.</summary>
    public static CommandBuilder Slash(string name, string description) => new(name, 1, description);

    /// <summary>A command in the menu shown when right-clicking a user. The name may have spaces and capitals.</summary>
    public static CommandBuilder UserMenu(string name) => new(name, 2, string.Empty, isMenu: true);

    /// <summary>A command in the menu shown when right-clicking a message. The name may have spaces and capitals.</summary>
    public static CommandBuilder MessageMenu(string name) => new(name, 3, string.Empty, isMenu: true);

    /// <summary>Adds a text option. Give choices to offer a fixed list, or set autocomplete to suggest values as the user types.</summary>
    public CommandBuilder AddString(string name, string description, bool required = false, int? minLength = null, int? maxLength = null, bool autocomplete = false, params (string Name, string Value)[] choices)
    {
        ApplicationCommandDefinition option = Option(name, StringType, description, required, autocomplete);
        option.min_length = minLength;
        option.max_length = maxLength;
        if (choices.Length > 0)
            option.choices = choices.Select(c => CommandChoice.Create(c.Name, c.Value)).ToArray();
        return Add(option);
    }

    /// <summary>Adds a whole-number option.</summary>
    public CommandBuilder AddInteger(string name, string description, bool required = false, long? min = null, long? max = null, bool autocomplete = false, params (string Name, long Value)[] choices)
    {
        ApplicationCommandDefinition option = Option(name, IntegerType, description, required, autocomplete);
        option.min_value = min;
        option.max_value = max;
        if (choices.Length > 0)
            option.choices = choices.Select(c => CommandChoice.Create(c.Name, c.Value)).ToArray();
        return Add(option);
    }

    /// <summary>Adds a number option that allows decimals.</summary>
    public CommandBuilder AddNumber(string name, string description, bool required = false, double? min = null, double? max = null, bool autocomplete = false)
    {
        ApplicationCommandDefinition option = Option(name, NumberType, description, required, autocomplete);
        option.min_value = min;
        option.max_value = max;
        return Add(option);
    }

    /// <summary>Adds a true/false option.</summary>
    public CommandBuilder AddBoolean(string name, string description, bool required = false)
        => Add(Option(name, BooleanType, description, required, false));

    /// <summary>Adds an option where the user picks a user.</summary>
    public CommandBuilder AddUser(string name, string description, bool required = false)
        => Add(Option(name, UserType, description, required, false));

    /// <summary>Adds an option where the user picks a channel, optionally only of the given channel types.</summary>
    public CommandBuilder AddChannel(string name, string description, bool required = false, params int[] channelTypes)
    {
        ApplicationCommandDefinition option = Option(name, ChannelType, description, required, false);
        option.channel_types = channelTypes.Length > 0 ? channelTypes : null;
        return Add(option);
    }

    /// <summary>Adds an option where the user picks a role.</summary>
    public CommandBuilder AddRole(string name, string description, bool required = false)
        => Add(Option(name, RoleType, description, required, false));

    /// <summary>Adds an option where the user picks a user or a role.</summary>
    public CommandBuilder AddMentionable(string name, string description, bool required = false)
        => Add(Option(name, MentionableType, description, required, false));

    /// <summary>Adds an option where the user uploads a file.</summary>
    public CommandBuilder AddAttachment(string name, string description, bool required = false)
        => Add(Option(name, AttachmentType, description, required, false));

    /// <summary>
    /// Adds a subcommand, such as "ban" in "/mod ban". Map its handler with the path "mod ban".
    /// A command with subcommands can't have options of its own.
    /// </summary>
    public CommandBuilder AddSubcommand(string name, string description, Action<CommandBuilder>? options = null)
    {
        CommandBuilder sub = new(name, SubCommand, description);
        options?.Invoke(sub);
        return Add(sub.Build());
    }

    /// <summary>
    /// Adds a group of subcommands, such as "user" in "/mod user ban". Map a handler with the path "mod user ban".
    /// </summary>
    public CommandBuilder AddGroup(string name, string description, Action<CommandBuilder> subcommands)
    {
        ArgumentNullException.ThrowIfNull(subcommands);
        CommandBuilder group = new(name, SubCommandGroup, description);
        subcommands(group);
        return Add(group.Build());
    }

    /// <summary>
    /// Only members with these permissions see the command, until a server admin changes it.
    /// Use 0 to show it to admins only.
    /// </summary>
    public CommandBuilder WithDefaultPermissions(ulong permissions)
    {
        _definition.default_member_permissions = permissions.ToString(CultureInfo.InvariantCulture);
        return this;
    }

    /// <summary>
    /// Adds a translation of the name and, for slash commands, the description, for one Discord locale such as "de".
    /// User and message menu commands have no description, so a description for one throws ArgumentException.
    /// </summary>
    public CommandBuilder WithTranslation(string locale, string name, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locale);
        if (_isMenu && description is not null)
            throw new ArgumentException("User and message menu commands have no description to translate.", nameof(description));
        (_definition.name_localizations ??= [])[locale] = name;
        if (description is not null)
            (_definition.description_localizations ??= [])[locale] = description;
        return this;
    }

    /// <summary>Adds an option built by hand.</summary>
    public CommandBuilder AddOption(ApplicationCommandDefinition option)
    {
        ArgumentNullException.ThrowIfNull(option);
        return Add(option);
    }

    /// <summary>Returns the finished definition. Each call returns a new copy.</summary>
    public ApplicationCommandDefinition Build()
    {
        ApplicationCommandDefinition copy = _definition.ForGuild();
        copy.name_localizations = _definition.name_localizations is null ? null : new(_definition.name_localizations);
        copy.description_localizations = _definition.description_localizations is null ? null : new(_definition.description_localizations);
        copy.options = _options.Count > 0 ? _options.ToArray() : null;
        return copy;
    }

    private CommandBuilder Add(ApplicationCommandDefinition option)
    {
        if (_isMenu)
            throw new InvalidOperationException("Menu commands can't have options.");
        _options.Add(option);
        return this;
    }

    private static ApplicationCommandDefinition Option(string name, int type, string description, bool required, bool autocomplete)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(description);
        return new ApplicationCommandDefinition
        {
            name = name,
            type = type,
            description = description,
            required = required ? true : null,
            autocomplete = autocomplete ? true : null,
        };
    }
}
