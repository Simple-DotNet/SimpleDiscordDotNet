namespace SimpleDiscordNet.Commands;

/// <summary>
/// Suggests values for a command's option while the user types. Names are matched the way Discord sends them:
/// lowercase, as the generator registers them.
/// In a [SlashCommandGroup] class (and [SlashCommandSubGroup]), a single name is a subcommand of that group. A name with
/// spaces is the command's full path, such as "mod user ban", wherever the method is.
/// The method runs only for users who pass the command's checks ([RequireOwner] and the rest, but not [Cooldown]).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AutocompleteAttribute : Attribute
{
    public string CommandName { get; }
    public string OptionName { get; }
    public AutocompleteAttribute(string commandName, string optionName)
    {
        CommandName = commandName;
        OptionName = optionName;
    }
}
