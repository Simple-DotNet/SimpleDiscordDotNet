using System.Globalization;
using SimpleDiscordNet.Collections;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;

namespace SimpleDiscordNet.Context;

/// <summary>
/// Ambient access to cached Discord data for the currently running bot instance.
/// Consumers can read Guilds/Channels/Members/Users anywhere in their application.
/// Supports both snapshot-based access (backward compatible) and live observable collections for UI binding.
/// </summary>
public static class DiscordContext
{
    private static IDiscordContextOperations? s_operations;
    private static DiscordUser? s_botUser;
    private static Func<IReadOnlyList<DiscordGuild>>? s_guildsProvider;
    private static Func<IReadOnlyList<DiscordChannel>>? s_channelsProvider;
    private static Func<IReadOnlyList<DiscordMember>>? s_membersProvider;
    private static Func<IReadOnlyList<DiscordUser>>? s_usersProvider;
    private static Func<IReadOnlyList<DiscordRole>>? s_rolesProvider;

    // Keyed lookups, so finding one entity doesn't copy the whole cache
    private static EntityCache? s_cache;

    // Live observable collections
    private static ObservableConcurrentDictionary<ulong, DiscordGuild>? s_liveGuilds;
    private static Func<IEnumerable<DiscordChannel>>? s_liveChannelsProvider;
    private static Func<IEnumerable<DiscordMember>>? s_liveMembersProvider;
    private static Func<ulong, ObservableConcurrentList<DiscordChannel>?>? s_liveChannelsForGuildProvider;
    private static Func<ulong, ObservableConcurrentList<DiscordMember>?>? s_liveMembersForGuildProvider;

    private static readonly DiscordGuild[] s_emptyGuilds = [];
    private static readonly DiscordChannel[] s_emptyChannels = [];
    private static readonly DiscordMember[] s_emptyMembers = [];
    private static readonly DiscordUser[] s_emptyUsers = [];
    private static readonly DiscordRole[] s_emptyRoles = [];

    /// <summary>
    /// The registered bot's operations: messaging, reading, and the moderation and channel changes the entity helpers
    /// make (ban, kick, bulk ban, delete, bulk delete, roles, permissions). No lifecycle or configuration methods.
    /// The registered bot is the running one started last (when it stops, the one started before it that still runs);
    /// entities a bot produced act through their own bot, not this.
    /// </summary>
    public static IDiscordContextOperations Operations => s_operations ?? throw new InvalidOperationException("DiscordContext has not been initialized. Ensure DiscordBot has been started.");

    /// <summary>
    /// The bot's own user object. Use this to check if a user/member is the bot itself.
    /// Example: if (user.Id == DiscordContext.BotUser?.Id) return; // Ignore bot's own messages
    /// </summary>
    public static DiscordUser? BotUser => s_botUser;

    /// <summary>All guilds known to the bot</summary>
    public static IReadOnlyList<DiscordGuild> Guilds => s_guildsProvider?.Invoke() ?? s_emptyGuilds;

    /// <summary>All channels known to the bot (each channel has guild context via the Guild property)</summary>
    public static IReadOnlyList<DiscordChannel> Channels => s_channelsProvider?.Invoke() ?? s_emptyChannels;

    /// <summary>All members known to the bot (each member has guild context via the Guild property)</summary>
    public static IReadOnlyList<DiscordMember> Members => s_membersProvider?.Invoke() ?? s_emptyMembers;

    /// <summary>All distinct users known to the bot (each user has Guilds[] property with all mutual guilds)</summary>
    public static IReadOnlyList<DiscordUser> Users => s_usersProvider?.Invoke() ?? s_emptyUsers;

    /// <summary>All roles known to the bot (each role has guild context via the Guild property)</summary>
    public static IReadOnlyList<DiscordRole> Roles => s_rolesProvider?.Invoke() ?? s_emptyRoles;

    // --- Live Observable Collections for UI Binding ---

    /// <summary>
    /// Gets the live observable dictionary of guilds. Changes to this collection automatically
    /// raise INotifyCollectionChanged events, making it suitable for UI binding.
    /// Example: myListView.ItemsSource = DiscordContext.LiveGuilds.Values;
    /// </summary>
    public static ObservableConcurrentDictionary<ulong, DiscordGuild>? LiveGuilds => s_liveGuilds;

    /// <summary>
    /// Gets all live channels flattened into a single enumerable. For UI binding to a specific guild's channels,
    /// use GetLiveChannelsForGuild(guildId) instead for better performance and automatic updates.
    /// Example: var channels = DiscordContext.LiveChannels;
    /// </summary>
    public static IEnumerable<DiscordChannel> LiveChannels => s_liveChannelsProvider?.Invoke() ?? Enumerable.Empty<DiscordChannel>();

    /// <summary>
    /// Gets all live members flattened into a single enumerable. For UI binding to a specific guild's members,
    /// use GetLiveMembersForGuild(guildId) instead for better performance and automatic updates.
    /// Example: var members = DiscordContext.LiveMembers;
    /// </summary>
    public static IEnumerable<DiscordMember> LiveMembers => s_liveMembersProvider?.Invoke() ?? Enumerable.Empty<DiscordMember>();

    /// <summary>
    /// Gets the live observable list of channels for a specific guild. This list automatically
    /// updates when channels are added, removed, or modified, raising INotifyCollectionChanged events.
    /// Returns null if the guild has no cached channels.
    /// Example: myChannelList.ItemsSource = DiscordContext.GetLiveChannelsForGuild(guildId);
    /// </summary>
    public static ObservableConcurrentList<DiscordChannel>? GetLiveChannelsForGuild(ulong guildId)
        => s_liveChannelsForGuildProvider?.Invoke(guildId);

    /// <summary>
    /// Gets the live observable list of members for a specific guild. This list automatically
    /// updates when members join, leave, or are modified, raising INotifyCollectionChanged events.
    /// Returns null if the guild has no cached members.
    /// Example: myMemberList.ItemsSource = DiscordContext.GetLiveMembersForGuild(guildId);
    /// </summary>
    public static ObservableConcurrentList<DiscordMember>? GetLiveMembersForGuild(ulong guildId)
        => s_liveMembersForGuildProvider?.Invoke(guildId);

    /// <summary>All category channels</summary>
    public static IReadOnlyList<DiscordChannel> Categories => Channels.Where(c => c.IsCategory).ToArray();

    /// <summary>All text channels (excludes categories, threads, and voice)</summary>
    public static IReadOnlyList<DiscordChannel> TextChannels => Channels.Where(c => c.IsTextChannel).ToArray();

    /// <summary>All voice channels</summary>
    public static IReadOnlyList<DiscordChannel> VoiceChannels => Channels.Where(c => c.IsVoiceChannel).ToArray();

    /// <summary>All thread channels</summary>
    public static IReadOnlyList<DiscordChannel> Threads => Channels.Where(c => c.IsThread).ToArray();

    /// <summary>Get all channels in a specific guild. Example: var channels = DiscordContext.GetChannelsInGuild(guildId);</summary>
    public static IReadOnlyList<DiscordChannel> GetChannelsInGuild(ulong guildId)
        => GetLiveChannelsForGuild(guildId)?.ToArray() ?? s_emptyChannels;

    /// <summary>Get all category channels in a specific guild</summary>
    public static IReadOnlyList<DiscordChannel> GetCategoriesInGuild(ulong guildId)
        => GetChannelsInGuild(guildId).Where(c => c.IsCategory).ToArray();

    /// <summary>Get all channels within a specific category</summary>
    public static IReadOnlyList<DiscordChannel> GetChannelsInCategory(ulong categoryId)
        => Channels.Where(c => c.Parent_Id == categoryId).ToArray();

    /// <summary>Get all members in a specific guild. Example: var members = DiscordContext.GetMembersInGuild(guildId);</summary>
    public static IReadOnlyList<DiscordMember> GetMembersInGuild(ulong guildId)
        => GetLiveMembersForGuild(guildId)?.ToArray() ?? s_emptyMembers;

    /// <summary>Get all roles in a specific guild. Example: var roles = DiscordContext.GetRolesInGuild(guildId);</summary>
    public static IReadOnlyList<DiscordRole> GetRolesInGuild(ulong guildId)
        => Roles.Where(r => r.Guild.Id == guildId).ToArray();

    /// <summary>
    /// If the bot is in exactly one guild, returns that guild. Otherwise returns null.
    /// Useful for single-guild bots to avoid passing guild IDs everywhere.
    /// </summary>
    public static DiscordGuild? Guild => Guilds.Count == 1 ? Guilds[0] : null;

    /// <summary>Find a specific guild by ID (string - parses to ulong). Example: var guild = DiscordContext.GetGuild("123456789012345678");</summary>
    public static DiscordGuild? GetGuild(string guildId)
        => ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? GetGuild(id) : null;

    /// <summary>Find a specific guild by ID (ulong). Example: var guild = DiscordContext.GetGuild(123456789012345678UL);</summary>
    public static DiscordGuild? GetGuild(ulong guildId)
        => s_cache is { } cache && cache.TryGetGuild(guildId, out DiscordGuild guild) ? guild : null;

    /// <summary>Find a specific guild by ID (ReadOnlySpan&lt;char&gt; - parses to ulong)</summary>
    public static DiscordGuild? GetGuild(ReadOnlySpan<char> guildId)
        => ulong.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? GetGuild(id) : null;

    /// <summary>Find a specific channel by ID (ulong), including DM channels. Example: var channel = DiscordContext.GetChannel(channelId);</summary>
    public static DiscordChannel? GetChannel(ulong channelId)
        => s_cache is { } cache && cache.TryGetChannel(channelId, out DiscordChannel channel) ? channel : null;

    /// <summary>Find a specific member by guild ID and user ID. Example: var member = DiscordContext.GetMember(guildId, userId);</summary>
    public static DiscordMember? GetMember(ulong guildId, ulong userId)
        => s_cache is { } cache && cache.TryGetMember(guildId, userId, out DiscordMember member) ? member : null;

    /// <summary>Find a specific role by ID. Example: var role = DiscordContext.GetRole(roleId);</summary>
    public static DiscordRole? GetRole(ulong roleId)
        => s_cache is { } cache && cache.TryGetRole(roleId, out DiscordRole role) ? role : null;

    // Every bot that registered and hasn't stopped, in the order they registered; the last one is the one the static
    // members read. Each keeps its own bot user, so falling back to an earlier bot restores that bot's.
    private static readonly List<Registration> s_registered = [];
    private static readonly object s_gate = new();

    private sealed class Registration(IDiscordBot bot, DiscordUser? botUser, EntityCache cache)
    {
        public IDiscordBot Bot { get; } = bot;
        public DiscordUser? BotUser { get; set; } = botUser;
        public EntityCache Cache { get; } = cache;
    }

    /// <summary>
    /// Makes a bot the one the static members read (a bot registered before stays registered, as the one to go back
    /// to). Entities a bot produces act through that bot whatever is registered here; this is the fallback for
    /// entities the app builds itself.
    /// </summary>
    internal static void SetProvider(IDiscordBot bot, DiscordUser? botUser, EntityCache cache)
    {
        lock (s_gate)
        {
            s_registered.RemoveAll(r => ReferenceEquals(r.Bot, bot));
            s_registered.Add(new Registration(bot, botUser, cache));
            SetProviderLocked(bot, botUser, cache);
        }
    }

    private static void SetProviderLocked(IDiscordBot bot, DiscordUser? botUser, EntityCache cache)
    {
        s_operations = (bot as DiscordBot)?.ContextOperations ?? new DiscordContextOperations(bot, cache);
        s_botUser = botUser;
        s_cache = cache;
        s_guildsProvider = cache.SnapshotGuilds;
        s_channelsProvider = cache.SnapshotChannels;
        s_membersProvider = cache.SnapshotMembers;
        s_usersProvider = cache.SnapshotUsers;
        s_rolesProvider = cache.SnapshotRoles;

        // Set live collection providers
        s_liveGuilds = cache.LiveGuilds;
        s_liveChannelsProvider = () => cache.LiveChannels;
        s_liveMembersProvider = () => cache.LiveMembers;
        s_liveChannelsForGuildProvider = cache.GetLiveChannels;
        s_liveMembersForGuildProvider = cache.GetLiveMembers;
    }

    /// <summary>
    /// Records <paramref name="bot"/>'s new user; BotUser changes when that bot is the one the static members read.
    /// An unregistered bot's update changes nothing.
    /// </summary>
    internal static void UpdateBotUser(IDiscordBot bot, DiscordUser botUser)
    {
        lock (s_gate)
        {
            Registration? registration = s_registered.Find(r => ReferenceEquals(r.Bot, bot));
            if (registration is null) return;
            registration.BotUser = botUser;
            if (ReferenceEquals(s_registered[^1], registration)) s_botUser = botUser;
        }
    }

    /// <summary>
    /// Takes <paramref name="bot"/> out of the context. When it was the one the static members read, they go back to
    /// the bot registered before it that is still running (with that bot's user and cache), or are cleared when there
    /// is none. Returns true when the bot was the one they read.
    /// </summary>
    internal static bool ClearProvider(IDiscordBot bot)
    {
        lock (s_gate)
        {
            int index = s_registered.FindIndex(r => ReferenceEquals(r.Bot, bot));
            if (index < 0) return false;
            bool current = index == s_registered.Count - 1;
            s_registered.RemoveAt(index);
            if (!current) return false;
            if (s_registered.Count > 0)
            {
                Registration previous = s_registered[^1];
                SetProviderLocked(previous.Bot, previous.BotUser, previous.Cache);
            }
            else
            {
                ClearProviderLocked();
            }
            return true;
        }
    }

    private static void ClearProviderLocked()
    {
        s_operations = null;
        s_botUser = null;
        s_cache = null;
        s_guildsProvider = null;
        s_channelsProvider = null;
        s_membersProvider = null;
        s_usersProvider = null;
        s_rolesProvider = null;

        // Clear live collection providers
        s_liveGuilds = null;
        s_liveChannelsProvider = null;
        s_liveMembersProvider = null;
        s_liveChannelsForGuildProvider = null;
        s_liveMembersForGuildProvider = null;
    }
}
