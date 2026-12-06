namespace SimpleDiscordNet.Commands;

/// <summary>
/// The two kinds of right-click menu command. Discord keeps command names per kind, so a user menu, a message menu
/// and a slash command can share a name; each is its own command with its own handler.
/// </summary>
public enum MenuCommandType
{
    /// <summary>A command in a user's right-click menu (Apps). Discord's command type 2.</summary>
    User = 2,

    /// <summary>A command in a message's right-click menu (Apps). Discord's command type 3.</summary>
    Message = 3
}
