namespace SimpleDiscordNet.Commands;

/// <summary>
/// Where the bot registers its attribute commands (builder.WithCommandRegistration). A command marked [Global] or
/// [UserInstallable] is always global, and one limited by [ServerList] is always registered in those servers only.
/// A bot for one server (ForServer), such as a client of a host, registers everything in that server.
/// </summary>
public enum CommandRegistration
{
    /// <summary>
    /// One list for every server the bot is in (the default), sent as one global call at start; Discord can take up
    /// to an hour to show a change. Each server still gets its own list as it arrives at every start, while the bot
    /// has attribute commands: its server-only commands ([ServerList]), or an empty list when it has none, which
    /// removes server commands left from an earlier version or setting. So it also costs one low-priority call per
    /// server at start. Within a run, a server's list is sent again only when it changes.
    /// </summary>
    Global,

    /// <summary>
    /// Each server gets its own list with the bot's attribute commands for that server, sent as the server arrives at every
    /// start. Changes show at once; costs one low-priority call per server at start, the same as Global's server
    /// lists. Commands marked [Global] or [UserInstallable] still go in the global list.
    /// </summary>
    PerServer
}
