namespace SimpleDiscordNet.Commands;

/// <summary>
/// Where the bot registers its attribute commands (builder.WithCommandRegistration). A command marked [Global] or
/// [UserInstallable] is always global, and one limited by [ServerList] is always registered in those servers only.
/// A bot for one server (ForServer), such as a client of a host, registers everything in that server.
/// </summary>
public enum CommandRegistration
{
    /// <summary>
    /// One list for every server the bot is in (the default). One call at start, whatever the number of servers;
    /// Discord can take up to an hour to show a change.
    /// </summary>
    Global,

    /// <summary>
    /// Each server gets its own list, sent as the server arrives. Changes show at once; costs one call per server
    /// at start.
    /// </summary>
    PerServer
}
