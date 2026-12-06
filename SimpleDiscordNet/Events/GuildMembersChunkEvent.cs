using SimpleDiscordNet.Entities;

namespace SimpleDiscordNet.Events;

/// <summary>
/// Gateway payload for GUILD_MEMBERS_CHUNK dispatch.
/// Contains a chunk of members from REQUEST_GUILD_MEMBERS.
/// </summary>
public sealed record GuildMembersChunkEvent
{
    public required ulong GuildId { get; init; }
    public required DiscordMember[] Members { get; init; }
    public int ChunkIndex { get; init; }
    public int ChunkCount { get; init; }

    /// <summary>
    /// The nonce of the member request this chunk answers, or null when the request had none (or Discord ignored it).
    /// The library's own request for a server's full member list carries one, and only a chunk with it ends the wait for
    /// that list; a request your app sends with SendRawAsync can carry any nonce of its own (up to 32 bytes).
    /// </summary>
    public string? Nonce { get; init; }

    private DiscordGuild? _guild;

    /// <summary>
    /// The server this chunk is for. The bot that received the chunk sets it to its own cached server (an empty stand-in
    /// bound to that bot when the server isn't cached), so it is that bot's, also with several bots in one process; the
    /// members in the chunk have it as their Guild. When nothing set it, it is read from <see cref="Context.DiscordContext"/>
    /// (null if that bot has no such cached server).
    /// </summary>
    public DiscordGuild? Guild
    {
        get => _guild ?? Context.DiscordContext.GetGuild(GuildId);
        init => _guild = value;
    }
}
