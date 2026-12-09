using System.Collections.Concurrent;
using System.Globalization;
using SimpleDiscordNet.Collections;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Sharding;

namespace SimpleDiscordNet.Core;

/// <summary>
/// Thread-safe in-memory cache of Discord entities known to the bot.
/// Supports both snapshot-based access (backward compatible) and live observable collections for UI binding.
/// </summary>
internal sealed class EntityCache
{
    private const int MaxUsers = 100000;

    /// <summary>The most DM channels kept; the oldest goes first when a new one would pass it.</summary>
    internal const int MaxDmChannels = 10000;

    private readonly ConcurrentDictionary<ulong, byte> _dmChannelIds = new();
    private readonly ConcurrentQueue<ulong> _dmInsertOrder = new();

    /// <summary>
    /// The operations of the bot that owns this cache. Every guild, channel, member and user stored here is bound to
    /// them, so its helpers act through that bot. Null for a cache no bot owns (tests).
    /// </summary>
    public Context.DiscordContextOperations? Operations { get; set; }

    private readonly ObservableConcurrentDictionary<ulong, DiscordGuild> _guilds;
    private readonly ConcurrentDictionary<ulong, ObservableConcurrentList<DiscordChannel>> _channelsByGuild = new();
    private readonly ConcurrentDictionary<ulong, ObservableConcurrentList<DiscordMember>> _membersByGuild = new();
    private readonly ConcurrentDictionary<ulong, ConcurrentDictionary<ulong, DiscordMember>> _memberIndexByGuild = new();
    private readonly ConcurrentDictionary<ulong, DiscordUser> _users = new();
    private readonly ConcurrentQueue<ulong> _userInsertOrder = new();
    private readonly ConcurrentDictionary<ulong, DiscordChannel> _channelsById = new();
    private readonly ConcurrentDictionary<ulong, DiscordRole> _rolesById = new();
    private SynchronizationContext? _synchronizationContext;

    /// <summary>
    /// True in raw mode: nothing is stored, every write is ignored and every lookup finds nothing.
    /// Set once, before the bot starts.
    /// </summary>
    public bool Disabled { get; set; }

    public EntityCache()
    {
        _guilds = new ObservableConcurrentDictionary<ulong, DiscordGuild>();
    }

    /// <summary>
    /// Sets the synchronization context for marshaling collection change notifications to the UI thread.
    /// Must be called before the bot connects if UI thread marshaling is desired.
    /// </summary>
    public void SetSynchronizationContext(SynchronizationContext? synchronizationContext)
    {
        _synchronizationContext = synchronizationContext;
    }

    /// <summary>
    /// Gets the live observable dictionary of guilds. Can be used for UI binding.
    /// Changes to this collection automatically raise change notifications.
    /// </summary>
    public ObservableConcurrentDictionary<ulong, DiscordGuild> LiveGuilds => _guilds;

    /// <summary>
    /// Gets all live channel collections flattened into a single enumerable.
    /// Note: For UI binding to a specific guild's channels, use GetLiveChannels(guildId).
    /// </summary>
    public IEnumerable<DiscordChannel> LiveChannels
    {
        get
        {
            foreach (var kvp in _channelsByGuild)
            {
                foreach (var channel in kvp.Value.ToArray())
                {
                    yield return channel;
                }
            }
        }
    }

    /// <summary>
    /// Gets all live member collections flattened into a single enumerable.
    /// Note: For UI binding to a specific guild's members, use GetLiveMembers(guildId).
    /// </summary>
    public IEnumerable<DiscordMember> LiveMembers
    {
        get
        {
            foreach (var kvp in _membersByGuild)
            {
                foreach (var member in kvp.Value.ToArray())
                {
                    yield return member;
                }
            }
        }
    }

    /// <summary>
    /// Gets the live observable list of channels for a specific guild.
    /// Can be used for UI binding. Returns null if guild has no channels cached.
    /// </summary>
    public ObservableConcurrentList<DiscordChannel>? GetLiveChannels(ulong guildId)
    {
        return _channelsByGuild.TryGetValue(guildId, out var list) ? list : null;
    }

    /// <summary>
    /// Gets the live observable list of members for a specific guild.
    /// Can be used for UI binding. Returns null if guild has no members cached.
    /// </summary>
    public ObservableConcurrentList<DiscordMember>? GetLiveMembers(ulong guildId)
    {
        return _membersByGuild.TryGetValue(guildId, out var list) ? list : null;
    }

    /// <summary>
    /// Replaces the cached channels of a guild. Discord's "Get Guild Channels" reply does not include threads, so by
    /// default the threads already cached for the guild (channel types 10, 11 and 12) are kept; a list that holds a
    /// thread with the same id replaces the cached one. Pass <paramref name="keepThreads"/> as false when the caller
    /// is about to store the guild's threads itself (GUILD_CREATE does), so threads that ended while the bot was away
    /// are not kept. Stores nothing for a server that isn't cached (one the bot left, or one this process doesn't run):
    /// a server's GUILD_CREATE always comes before its channels.
    /// </summary>
    public void SetChannels(ulong guildId, IEnumerable<DiscordChannel> channels, bool keepThreads = true)
    {
        if (Disabled) return;
        // Materialize first: the caller may pass this guild's live list, which is about to be replaced.
        DiscordChannel[] channelArray = channels.ToArray();
        // Bound even when the server isn't cached: the caller hands these channels to the app
        Operations?.Bind(channelArray);
        if (!_guilds.ContainsKey(guildId)) return;

        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            Bump(changes);
            StoreChannels(guildId, channelArray, keepThreads);
        }
    }

    /// <summary>
    /// Replaces the cached channels of a server with a list read from Discord's REST API, unless an event changed the
    /// server's channels, roles or members (or removed the server) since <paramref name="stamp"/> was read with
    /// <see cref="ChangeStamp"/>: the list is then older than the event, and it isn't stored. The channels are bound
    /// either way, since the caller hands them to the app. True when the list was stored.
    /// </summary>
    public bool SetChannelsFromRest(ulong guildId, IEnumerable<DiscordChannel> channels, long stamp)
    {
        if (Disabled) return false;
        DiscordChannel[] channelArray = channels.ToArray();
        Operations?.Bind(channelArray);
        if (!_guilds.ContainsKey(guildId)) return false;

        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            if (stamp != changes.Stamp) return false;
            return StoreChannels(guildId, channelArray, keepThreads: true);
        }
    }

    // Caller holds the server's change lock, which is also held by the removal of the server: the check and the write can't be split by it
    private bool StoreChannels(ulong guildId, DiscordChannel[] channelArray, bool keepThreads)
    {
        if (!_guilds.TryGetValue(guildId, out DiscordGuild? guild)) return false;

        foreach (DiscordChannel channel in channelArray)
        {
            channel.Guild = guild;
        }

        // Use GetOrAdd to preserve the existing list object for UI bindings
        ObservableConcurrentList<DiscordChannel> list = _channelsByGuild.GetOrAdd(guildId, _ => new ObservableConcurrentList<DiscordChannel>(_synchronizationContext));

        DiscordChannel[] previousChannels = list.ToArray();
        if (keepThreads)
        {
            HashSet<ulong> incoming = new(channelArray.Length);
            foreach (DiscordChannel channel in channelArray)
            {
                incoming.Add(channel.Id);
            }

            List<DiscordChannel>? merged = null;
            foreach (DiscordChannel previous in previousChannels)
            {
                if (previous.IsThread && !incoming.Contains(previous.Id))
                {
                    merged ??= new List<DiscordChannel>(channelArray);
                    merged.Add(previous);
                }
            }

            if (merged is not null)
            {
                channelArray = merged.ToArray();
            }
        }

        foreach (DiscordChannel previous in previousChannels)
        {
            _channelsById.TryRemove(previous.Id, out _);
        }

        list.ReplaceAll(channelArray);

        foreach (DiscordChannel channel in channelArray)
        {
            _channelsById[channel.Id] = channel;
        }
        return true;
    }

    /// <summary>
    /// Caches a DM channel. DM channels have no guild, so they are only reachable by channel id. At most
    /// <see cref="MaxDmChannels"/> are kept: past that the oldest is forgotten (a later message or lookup brings it back).
    /// </summary>
    public void UpsertDmChannel(DiscordChannel channel)
    {
        if (Disabled) return;
        Operations?.Bind(channel);
        _channelsById[channel.Id] = channel;
        if (!_dmChannelIds.TryAdd(channel.Id, 0)) return;

        _dmInsertOrder.Enqueue(channel.Id);
        while (_dmChannelIds.Count > MaxDmChannels && _dmInsertOrder.TryDequeue(out ulong oldest))
        {
            if (_dmChannelIds.TryRemove(oldest, out _)) _channelsById.TryRemove(oldest, out _);
        }
    }

    /// <summary>For tests: the number of DM channels kept.</summary>
    internal int DmChannelCount => _dmChannelIds.Count;

    /// <summary>
    /// Replaces the cached members of a server. Stores nothing for a server that isn't cached (one the bot left, or one
    /// this process doesn't run): a server's GUILD_CREATE always comes before its members.
    /// </summary>
    public void SetMembers(ulong guildId, IEnumerable<DiscordMember> members)
    {
        if (Disabled) return;
        DiscordMember[] memberArray = members.ToArray();
        Operations?.Bind(memberArray);
        if (!_guilds.ContainsKey(guildId)) return;

        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            Bump(changes);
            if (!_guilds.TryGetValue(guildId, out DiscordGuild? guild)) return;
            foreach (DiscordMember member in memberArray)
            {
                member.Guild = guild;
            }

            ConcurrentDictionary<ulong, DiscordMember> index = GetMemberIndex(guildId);
            index.Clear();
            foreach (DiscordMember member in memberArray)
            {
                index[member.User.Id] = member;
            }

            // Use GetOrAdd to preserve the existing list object for UI bindings
            ObservableConcurrentList<DiscordMember> list = _membersByGuild.GetOrAdd(guildId, _ => new ObservableConcurrentList<DiscordMember>(_synchronizationContext));
            list.ReplaceAll(memberArray);
        }
    }

    // Members removed (a gateway event) from a server whose members are being read page by page, by server
    private readonly ConcurrentDictionary<ulong, ConcurrentDictionary<ulong, byte>> _removedWhileLoading = new();

    /// <summary>
    /// Starts noting the members removed from the server, until <see cref="EndMemberLoad"/>, for a read of its members
    /// that takes a while (see <see cref="MergeMembers"/>).
    /// </summary>
    public void BeginMemberLoad(ulong guildId)
    {
        if (Disabled) return;
        _removedWhileLoading[guildId] = new ConcurrentDictionary<ulong, byte>();
    }

    /// <summary>Stops noting removed members for the server; harmless when it wasn't started.</summary>
    public void EndMemberLoad(ulong guildId) => _removedWhileLoading.TryRemove(guildId, out _);

    /// <summary>
    /// Adds the members of an older snapshot (pages read one after the other) that the cache doesn't have, without
    /// replacing what it has: a member a gateway event added or updated since stays as it is, and one removed since
    /// <see cref="BeginMemberLoad"/> isn't added back. Ends the noting of removals. Adds nothing for a server that isn't
    /// cached (one the bot left while the pages were read), so its members don't come back.
    /// </summary>
    public void MergeMembers(ulong guildId, IEnumerable<DiscordMember> members)
    {
        if (Disabled) return;
        if (!_guilds.ContainsKey(guildId))
        {
            EndMemberLoad(guildId);
            return;
        }
        // Under the server's change lock, so the check of what the cache has and the write are one step. It isn't a change
        // that stamps (the members are an older snapshot that only fills gaps), so a channel or role read in flight stays good.
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            ConcurrentDictionary<ulong, DiscordMember> index = GetMemberIndex(guildId);
            _removedWhileLoading.TryGetValue(guildId, out ConcurrentDictionary<ulong, byte>? removed);
            List<DiscordMember> missing = [];
            foreach (DiscordMember member in members)
            {
                if (!index.ContainsKey(member.User.Id) && removed?.ContainsKey(member.User.Id) != true) missing.Add(member);
            }
            StoreMembers(guildId, missing);
        }
        EndMemberLoad(guildId);
    }

    private ConcurrentDictionary<ulong, DiscordMember> GetMemberIndex(ulong guildId)
        => _memberIndexByGuild.GetOrAdd(guildId, static _ => new ConcurrentDictionary<ulong, DiscordMember>());

    /// <summary>
    /// Adds or updates the members of a large server's GUILD_CREATE (Discord lists only some of them) without removing
    /// the ones it doesn't list: a member who left comes from GUILD_MEMBER_REMOVE, not from a list Discord trimmed. A
    /// member read in flight (<see cref="BeginMemberLoad"/>) keeps its record of removals: this ends nothing.
    /// </summary>
    internal void MergeCreateMembers(ulong guildId, IReadOnlyList<DiscordMember> members)
    {
        if (Disabled || members.Count == 0) return;
        if (!_guilds.ContainsKey(guildId)) return;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            _removedWhileLoading.TryGetValue(guildId, out ConcurrentDictionary<ulong, byte>? removed);
            List<DiscordMember> listed = new(members.Count);
            foreach (DiscordMember member in members)
            {
                if (removed?.ContainsKey(member.User.Id) != true) listed.Add(member);
            }
            StoreMembers(guildId, listed);
        }
    }

    public IReadOnlyList<DiscordGuild> SnapshotGuilds() => _guilds.Values.OrderBy(g => g.Id).ToArray();

    public IReadOnlyList<DiscordChannel> SnapshotChannels()
    {
        List<DiscordChannel> list = new(1024);
        foreach ((ulong gid, DiscordGuild guild) in _guilds)
        {
            if (!_channelsByGuild.TryGetValue(gid, out ObservableConcurrentList<DiscordChannel>? chs)) continue;
            var snapshot = chs.ToArray();
            list.EnsureCapacity(list.Count + snapshot.Length);
            for (int index = snapshot.Length - 1; index >= 0; index--)
            {
                list.Add(snapshot[index]);
            }
        }
        return list;
    }

    public IReadOnlyList<DiscordMember> SnapshotMembers()
    {
        List<DiscordMember> list = new(2048);
        foreach ((ulong gid, DiscordGuild guild) in _guilds)
        {
            if (!_membersByGuild.TryGetValue(gid, out ObservableConcurrentList<DiscordMember>? members)) continue;
            var snapshot = members.ToArray();
            list.EnsureCapacity(list.Count + snapshot.Length);
            for (int index = snapshot.Length - 1; index >= 0; index--)
            {
                list.Add(snapshot[index]);
            }
        }
        return list;
    }

    public IReadOnlyList<DiscordUser> SnapshotUsers()
    {
        Dictionary<ulong, DiscordUser> distinctUsers = new();
        Dictionary<ulong, List<DiscordGuild>> userGuilds = new();

        foreach ((ulong gid, DiscordGuild guild) in _guilds)
        {
            if (!_membersByGuild.TryGetValue(gid, out ObservableConcurrentList<DiscordMember>? members)) continue;
            var memberSnapshot = members.ToArray();
            foreach (DiscordMember member in memberSnapshot)
            {
                if (!distinctUsers.ContainsKey(member.User.Id))
                {
                    distinctUsers[member.User.Id] = member.User;
                }
                if (!userGuilds.TryGetValue(member.User.Id, out List<DiscordGuild>? guilds))
                {
                    guilds = new List<DiscordGuild>();
                    userGuilds[member.User.Id] = guilds;
                }
                guilds.Add(guild);
            }
        }

        // Update each user's Guilds array
        foreach ((ulong userId, List<DiscordGuild> guilds) in userGuilds)
        {
            if (distinctUsers.TryGetValue(userId, out DiscordUser? user))
            {
                user.Guilds = guilds.ToArray();
            }
        }

        // Add users from the standalone user cache that aren't already present
        foreach (var kvp in _users)
        {
            if (!distinctUsers.ContainsKey(kvp.Key))
            {
                // Ensure Guilds array is set (empty array for users not in any guild)
                kvp.Value.Guilds ??= [];
                distinctUsers[kvp.Key] = kvp.Value;
            }
        }

        return distinctUsers.Values.ToArray();
    }

    public IReadOnlyList<DiscordRole> SnapshotRoles()
    {
        List<DiscordRole> list = new(1024);
        foreach ((ulong gid, DiscordGuild guild) in _guilds)
        {
            DiscordRole[]? roles;
            lock (guild)
                roles = guild.Roles;
            if (roles == null) continue;
            list.EnsureCapacity(list.Count + roles.Length);
            foreach (var role in roles)
            {
                list.Add(role);
            }
        }
        return list;
    }

    // --- Shard-aware snapshot methods ---

    /// <summary>
    /// Returns guilds that belong to a specific shard.
    /// Example: var guilds = cache.SnapshotGuildsForShard(0, 4);
    /// </summary>
    public IReadOnlyList<DiscordGuild> SnapshotGuildsForShard(int shardId, int totalShards)
    {
        return _guilds.Values
            .Where(g => ShardCalculator.CalculateShardId(g.Id, totalShards) == shardId)
            .OrderBy(g => g.Id)
            .ToArray();
    }

    /// <summary>
    /// Returns channels that belong to guilds in a specific shard.
    /// Example: var channels = cache.SnapshotChannelsForShard(0, 4);
    /// </summary>
    public IReadOnlyList<DiscordChannel> SnapshotChannelsForShard(int shardId, int totalShards)
    {
        List<DiscordChannel> list = new(1024);
        foreach ((ulong gid, DiscordGuild guild) in _guilds)
        {
            if (ShardCalculator.CalculateShardId(gid, totalShards) != shardId)
                continue;

            if (!_channelsByGuild.TryGetValue(gid, out ObservableConcurrentList<DiscordChannel>? chs)) continue;
            var snapshot = chs.ToArray();
            list.EnsureCapacity(list.Count + snapshot.Length);
            foreach (DiscordChannel c in snapshot)
            {
                list.Add(c);
            }
        }
        return list;
    }

    /// <summary>
    /// Returns members that belong to guilds in a specific shard.
    /// Example: var members = cache.SnapshotMembersForShard(0, 4);
    /// </summary>
    public IReadOnlyList<DiscordMember> SnapshotMembersForShard(int shardId, int totalShards)
    {
        List<DiscordMember> list = new(2048);
        foreach ((ulong gid, DiscordGuild guild) in _guilds)
        {
            if (ShardCalculator.CalculateShardId(gid, totalShards) != shardId)
                continue;

            if (!_membersByGuild.TryGetValue(gid, out ObservableConcurrentList<DiscordMember>? members)) continue;
            var snapshot = members.ToArray();
            list.EnsureCapacity(list.Count + snapshot.Length);
            foreach (DiscordMember member in snapshot)
            {
                list.Add(member);
            }
        }
        return list;
    }

    /// <summary>
    /// Returns roles that belong to guilds in a specific shard.
    /// Example: var roles = cache.SnapshotRolesForShard(0, 4);
    /// </summary>
    public IReadOnlyList<DiscordRole> SnapshotRolesForShard(int shardId, int totalShards)
    {
        List<DiscordRole> list = new(1024);
        foreach ((ulong gid, DiscordGuild guild) in _guilds)
        {
            if (ShardCalculator.CalculateShardId(gid, totalShards) != shardId)
                continue;

            DiscordRole[]? roles;
            lock (guild)
                roles = guild.Roles;
            if (roles == null) continue;
            list.EnsureCapacity(list.Count + roles.Length);
            foreach (DiscordRole role in roles)
            {
                list.Add(role);
            }
        }
        return list;
    }

    // --- Incremental mutation helpers for gateway events ---

    public void ResetAll()
    {
        lock (_removalGate)
        {
            // Every server listed or read before now counts as removed (see TryAddGuild)
            _resetAt = Interlocked.Increment(ref _guildRemovals);
            Interlocked.Increment(ref _changeCount);
            // Every server's stamp moves, so a read of its channels, roles or members that is still on the way isn't stored
            // into the cache that is emptied below (a write that holds the server's lock finishes first)
            foreach (ServerChanges changes in _changes.Values)
            {
                lock (changes) Bump(changes);
            }
            _guilds.Clear();
        }
        _channelsByGuild.Clear();
        _membersByGuild.Clear();
        _memberIndexByGuild.Clear();
        _users.Clear();
        _channelsById.Clear();
        _rolesById.Clear();
        while (_userInsertOrder.TryDequeue(out _)) { }
        _dmChannelIds.Clear();
        while (_dmInsertOrder.TryDequeue(out _)) { }
    }

    /// <summary>
    /// Removes the guilds that belong to one shard, with their channels, members and roles.
    /// Used when that shard's session resets, so the other shards keep their cached data.
    /// Users stay, because they can also be members of guilds on other shards.
    /// Example: cache.RemoveGuildsForShard(2, 4);
    /// </summary>
    public void RemoveGuildsForShard(int shardId, int totalShards)
    {
        if (Disabled) return;
        foreach (ulong guildId in _guilds.Keys.ToArray())
        {
            if (ShardCalculator.CalculateShardId(guildId, totalShards) == shardId)
                RemoveGuild(guildId);
        }
    }

    /// <summary>
    /// Adds a guild or merges it into the cached instance, keeping references held by channels,
    /// members and roles valid. Returns the instance that is now in the cache.
    /// </summary>
    public DiscordGuild UpsertGuild(DiscordGuild guild)
    {
        if (Disabled) return guild;
        // A gateway event (GUILD_CREATE, GUILD_UPDATE) carries the server's roles, so it changes what a REST read of them
        // that is still on the way must not overwrite
        ServerChanges changes = ChangesOf(guild.Id);
        lock (changes)
        {
            Bump(changes);
            return StoreGuild(guild);
        }
    }

    private DiscordGuild StoreGuild(DiscordGuild guild)
    {
        DiscordGuild cached = guild;
        if (_guilds.TryGetValue(guild.Id, out DiscordGuild? existing) && !ReferenceEquals(existing, guild))
        {
            lock (existing)
            {
                if (guild.Roles is not null && existing.Roles is not null)
                {
                    foreach (DiscordRole role in existing.Roles)
                    {
                        _rolesById.TryRemove(role.Id, out _);
                    }
                }
                existing.CopyFrom(guild);
            }
            cached = existing;
        }

        DiscordRole[]? roles;
        lock (cached)
            roles = cached.Roles;
        if (roles is not null)
        {
            foreach (DiscordRole role in roles)
            {
                role.Guild = cached;
                _rolesById[role.Id] = role;
            }
        }

        Operations?.Bind(cached);
        _guilds[cached.Id] = cached;
        return cached;
    }

    /// <summary>Counts the servers removed from the cache (<see cref="RemoveGuild"/>, <see cref="ResetAll"/>), so a read that took a long time can tell that one went meanwhile.</summary>
    private long _guildRemovals;
    private readonly Lock _removalGate = new();

    /// <summary>The value <see cref="_guildRemovals"/> took at the last <see cref="ResetAll"/>. Read and written under <see cref="_removalGate"/>.</summary>
    private long _resetAt;

    /// <summary>
    /// A figure that changes whenever a server is removed from the cache. Read it before a REST call, and hand it to
    /// <see cref="UpsertRestGuild"/> or <see cref="TryAddGuild"/> afterwards: a server removed while the call ran
    /// (GUILD_DELETE, a stopped shard) is not brought back by the answer.
    /// </summary>
    public long RemovalStamp => Volatile.Read(ref _guildRemovals);

    /// <summary>
    /// True when the server was removed from the cache (<see cref="RemoveGuild"/>) or the whole cache was emptied
    /// (<see cref="ResetAll"/>) since <paramref name="stamp"/> was read with <see cref="RemovalStamp"/>.
    /// </summary>
    public bool WasRemovedSince(ulong guildId, long stamp)
    {
        lock (_removalGate) return RemovedSince(guildId, stamp);
    }

    // Caller holds _removalGate
    private bool RemovedSince(ulong guildId, long stamp)
        => _resetAt > stamp || (_changes.TryGetValue(guildId, out ServerChanges? changes) && changes.RemovedAt > stamp);

    /// <summary>
    /// Stores a server that was read from Discord's REST API, and returns the instance the caller should use. Nothing is
    /// stored when a server was removed from the cache since <paramref name="removalStamp"/> was read (the server may be the
    /// one that was removed), nor when an event changed this server since <paramref name="changeStamp"/> was read with
    /// <see cref="ChangeStamp"/> (a GUILD_UPDATE or a role event: the answer is older than the cached server, whose fields
    /// and roles it would put back). Then the cached server is returned when there is one, and otherwise the server as
    /// read, uncached and bound (see <see cref="BindUnstored"/>).
    /// </summary>
    public DiscordGuild UpsertRestGuild(DiscordGuild guild, long removalStamp, long changeStamp)
    {
        if (Disabled) return guild;
        lock (_removalGate)
        {
            if (removalStamp != _guildRemovals) return BindUnstored(guild);
            ServerChanges changes = ChangesOf(guild.Id);
            // Not a change that stamps: it is a read, and it doesn't make a channel or role read still on the way stale
            lock (changes)
            {
                if (changeStamp != changes.Stamp)
                    return _guilds.TryGetValue(guild.Id, out DiscordGuild? cached) ? cached : BindUnstored(guild);
                return StoreGuild(guild);
            }
        }
    }

    /// <summary>
    /// Binds a server this cache doesn't keep (one read from Discord for a server this process doesn't run, or an answer
    /// that was not stored) to the bot, and sets the server as the <see cref="DiscordRole.Guild"/> of each of its roles, as
    /// a stored server does. A raw-mode cache gives no entity a server, so the roles keep none there. Returns the server.
    /// </summary>
    public DiscordGuild BindUnstored(DiscordGuild guild)
    {
        Operations?.Bind(guild);
        if (Disabled || guild.Roles is not { } roles) return guild;
        foreach (DiscordRole role in roles)
        {
            role.Guild = guild;
        }
        return guild;
    }

    /// <summary>
    /// Stores a partial server (one of the bot's server list) only when the cache has no such server: a GUILD_CREATE that
    /// came first holds the full object, which a partial one must not overwrite. Nothing is stored when this server was
    /// removed (or the cache emptied) since <paramref name="stamp"/> was read with <see cref="RemovalStamp"/>; the removal
    /// of another server doesn't matter (see <see cref="WasRemovedSince"/>). True when it was stored.
    /// </summary>
    public bool TryAddGuild(DiscordGuild guild, long stamp)
    {
        if (Disabled) return false;
        lock (_removalGate)
        {
            if (RemovedSince(guild.Id, stamp)) return false;
            lock (ChangesOf(guild.Id))
            {
                if (_guilds.ContainsKey(guild.Id)) return false;
                StoreGuild(guild);
                return true;
            }
        }
    }

    public void RemoveGuild(ulong guildId)
    {
        if (Disabled) return;
        lock (_removalGate)
        {
            long removedAt = Interlocked.Increment(ref _guildRemovals);
            ServerChanges changes = ChangesOf(guildId);
            lock (changes)
            {
                Bump(changes);
                changes.RemovedAt = removedAt;
                RemoveGuildCore(guildId);
            }
        }
    }

    /// <summary>
    /// What changed in one server's cached channels, roles and members. The stamp moves with every event write or removal
    /// of them, and with the server's own GUILD_CREATE, GUILD_UPDATE and removal. It is written, and a REST snapshot
    /// checked against it, only while holding the object's lock, which the removal of the server also holds.
    /// </summary>
    private sealed class ServerChanges
    {
        public long Stamp;

        /// <summary>The value of the cache's removal count when the server was last removed; 0 when it never was. Written under the removal gate.</summary>
        public long RemovedAt;
    }

    /// <summary>Counts every move of every server's stamp, so a read that doesn't know its server yet can tell that nothing changed anywhere.</summary>
    private long _changeCount;

    // Caller holds the server's change lock
    private void Bump(ServerChanges changes)
    {
        changes.Stamp++;
        Interlocked.Increment(ref _changeCount);
    }

    // One small object per server that was ever cached, kept for the life of the cache: if it were dropped with the server, a stamp
    // read before the server's removal could equal a fresh one after it
    private readonly ConcurrentDictionary<ulong, ServerChanges> _changes = new();

    private ServerChanges ChangesOf(ulong guildId) => _changes.GetOrAdd(guildId, static _ => new ServerChanges());

    /// <summary>
    /// A figure that changes whenever an event writes or removes a channel, role or member of the server, or the server
    /// itself is created, updated or removed. Read it before a REST call that reads the server's channels, roles or one
    /// member, and hand it to the matching write (<see cref="SetChannelsFromRest"/>, <see cref="UpsertRestChannel"/>,
    /// <see cref="UpsertRestMember"/>, <see cref="UpsertRestRole"/>, <see cref="UpsertRestGuild"/>) afterwards: an answer
    /// older than an event that arrived during the call isn't stored. Reads don't change it.
    /// </summary>
    public long ChangeStamp(ulong guildId)
    {
        // Not under the lock: an event that is being written has already moved the stamp, and a read that starts now is newer than it
        return _changes.TryGetValue(guildId, out ServerChanges? changes) ? Volatile.Read(ref changes.Stamp) : 0;
    }

    /// <summary>
    /// A figure that changes whenever any server's <see cref="ChangeStamp"/> moves (and when the cache is emptied). For a
    /// read whose server isn't known before the call (a channel the cache doesn't hold): hand it to
    /// <see cref="UpsertRestChannelUnlessChanged"/> afterwards.
    /// </summary>
    public long AnyChangeStamp => Volatile.Read(ref _changeCount);

    private void RemoveGuildCore(ulong guildId)
    {
        _guilds.TryRemove(guildId, out var guild);
        _channelsByGuild.TryRemove(guildId, out var oldChannels);
        _membersByGuild.TryRemove(guildId, out _);
        _memberIndexByGuild.TryRemove(guildId, out _);

        if (oldChannels != null)
        {
            foreach (var ch in oldChannels.ToArray())
            {
                _channelsById.TryRemove(ch.Id, out _);
            }
        }
        DiscordRole[]? roles;
        if (guild != null)
        {
            lock (guild)
                roles = guild.Roles;
            if (roles != null)
            {
                foreach (var role in roles)
                {
                    _rolesById.TryRemove(role.Id, out _);
                }
            }
        }
    }

    /// <summary>
    /// Adds or updates a server's channel. Stores nothing for a server that isn't cached (one the bot left, or one this
    /// process doesn't run); a DM channel isn't a server's and is kept with <see cref="UpsertDmChannel"/>.
    /// </summary>
    public void UpsertChannel(ulong guildId, DiscordChannel channel)
    {
        if (Disabled) return;
        // Bound even when the server isn't cached: the caller hands the channel to the app
        Operations?.Bind(channel);
        if (!_guilds.ContainsKey(guildId)) return;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            Bump(changes);
            StoreChannel(guildId, channel);
        }
    }

    /// <summary>
    /// Adds or updates a channel that was read from Discord's REST API, unless an event changed the server's channels,
    /// roles or members (or removed the server) since <paramref name="stamp"/> was read with <see cref="ChangeStamp"/>:
    /// the channel may be one that event deleted. The channel is bound either way. True when it was stored.
    /// </summary>
    public bool UpsertRestChannel(ulong guildId, DiscordChannel channel, long stamp)
    {
        if (Disabled) return false;
        Operations?.Bind(channel);
        if (!_guilds.ContainsKey(guildId)) return false;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            return stamp == changes.Stamp && StoreChannel(guildId, channel);
        }
    }

    /// <summary>
    /// Adds or updates a channel that was read from Discord's REST API without knowing its server before the call, unless
    /// anything in the cache changed (any server's stamp moved) since <paramref name="anyChange"/> was read with
    /// <see cref="AnyChangeStamp"/>: the channel may be one that an event deleted meanwhile. The channel is bound either way.
    /// True when it was stored.
    /// </summary>
    public bool UpsertRestChannelUnlessChanged(ulong guildId, DiscordChannel channel, long anyChange)
    {
        if (Disabled) return false;
        Operations?.Bind(channel);
        if (!_guilds.ContainsKey(guildId)) return false;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            // Every write of this server holds its lock, so no event of it can come between the check and the store
            return anyChange == Volatile.Read(ref _changeCount) && StoreChannel(guildId, channel);
        }
    }

    // Caller holds the server's change lock
    private bool StoreChannel(ulong guildId, DiscordChannel channel)
    {
        if (!_guilds.TryGetValue(guildId, out DiscordGuild? guild)) return false;
        // Ensure channel has Guild property set
        if (channel.Guild?.Id != guildId)
        {
            channel.Guild = guild;
        }

        ObservableConcurrentList<DiscordChannel> list = _channelsByGuild.GetOrAdd(guildId, _ => new ObservableConcurrentList<DiscordChannel>(_synchronizationContext));

        // Atomic add-or-update under a single write lock
        list.AddOrUpdate(c => c.Id == channel.Id, channel);

        _channelsById[channel.Id] = channel;
        return true;
    }

    public void RemoveChannel(ulong guildId, ulong channelId)
    {
        if (Disabled) return;
        // A server that isn't cached has no channels list to change and nothing waiting to be stamped
        if (!_guilds.ContainsKey(guildId))
        {
            RemoveChannelCore(guildId, channelId);
            return;
        }
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            Bump(changes);
            RemoveChannelCore(guildId, channelId);
        }
    }

    private void RemoveChannelCore(ulong guildId, ulong channelId)
    {
        if (_channelsByGuild.TryGetValue(guildId, out ObservableConcurrentList<DiscordChannel>? list))
        {
            list.Remove(c => c.Id == channelId);
        }
        _channelsById.TryRemove(channelId, out _);
    }

    /// <summary>
    /// Adds or updates a member. Stores nothing for a server that isn't cached (one the bot left, or one this process
    /// doesn't run).
    /// </summary>
    public void UpsertMember(ulong guildId, DiscordMember member)
    {
        if (Disabled) return;
        // Bound even when the server isn't cached: the caller hands the member to the app
        Operations?.Bind(member);
        if (!_guilds.ContainsKey(guildId)) return;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            Bump(changes);
            StoreMember(guildId, member);
        }
    }

    /// <summary>
    /// Adds or updates a member that was read from Discord's REST API, unless an event changed the server's channels,
    /// roles or members (or removed the server) since <paramref name="stamp"/> was read with <see cref="ChangeStamp"/>:
    /// the member may be one that event removed. The member is bound either way. True when it was stored.
    /// </summary>
    public bool UpsertRestMember(ulong guildId, DiscordMember member, long stamp)
    {
        if (Disabled) return false;
        Operations?.Bind(member);
        if (!_guilds.ContainsKey(guildId)) return false;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            return stamp == changes.Stamp && StoreMember(guildId, member);
        }
    }

    // Caller holds the server's change lock
    private bool StoreMember(ulong guildId, DiscordMember member)
    {
        if (!_guilds.TryGetValue(guildId, out DiscordGuild? guild)) return false;
        member.Guild = guild;

        StoreUser(member.User);

        ConcurrentDictionary<ulong, DiscordMember> index = GetMemberIndex(guildId);
        bool exists = index.ContainsKey(member.User.Id);
        index[member.User.Id] = member;

        ObservableConcurrentList<DiscordMember> list = _membersByGuild.GetOrAdd(guildId, _ => new ObservableConcurrentList<DiscordMember>(_synchronizationContext));

        // A member the index hasn't seen can't be in the list, so only updates need a scan
        if (exists)
        {
            list.AddOrUpdate(m => m.User.Id == member.User.Id, member);
        }
        else
        {
            list.Add(member);
        }
        return true;
    }

    /// <summary>
    /// Adds or updates a batch of members, such as a GUILD_MEMBERS_CHUNK. New members are appended
    /// directly, so loading a large guild stays linear instead of scanning the list per member. Adds nothing for a server
    /// that isn't cached (a chunk that comes after the bot left it); a server's GUILD_CREATE always comes before its chunks.
    /// </summary>
    public void UpsertMembers(ulong guildId, IReadOnlyList<DiscordMember> members)
    {
        if (Disabled) return;
        if (members.Count == 0) return;
        if (!_guilds.ContainsKey(guildId)) return;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            Bump(changes);
            StoreMembers(guildId, members);
        }
    }

    // Caller holds the server's change lock
    private void StoreMembers(ulong guildId, IReadOnlyList<DiscordMember> members)
    {
        if (members.Count == 0) return;
        if (!_guilds.TryGetValue(guildId, out DiscordGuild? guild)) return;
        ConcurrentDictionary<ulong, DiscordMember> index = GetMemberIndex(guildId);
        ObservableConcurrentList<DiscordMember> list = _membersByGuild.GetOrAdd(guildId, _ => new ObservableConcurrentList<DiscordMember>(_synchronizationContext));

        List<DiscordMember> added = new(members.Count);
        Dictionary<ulong, DiscordMember>? updated = null;

        foreach (DiscordMember member in members)
        {
            Operations?.Bind(member);
            member.Guild = guild;

            StoreUser(member.User);

            if (index.ContainsKey(member.User.Id))
            {
                (updated ??= new Dictionary<ulong, DiscordMember>())[member.User.Id] = member;
            }
            else
            {
                added.Add(member);
            }
            index[member.User.Id] = member;
        }

        if (added.Count > 0)
        {
            list.AddRange(added);
        }

        if (updated is not null)
        {
            list.ReplaceEach(m => updated.TryGetValue(m.User.Id, out DiscordMember? replacement) ? replacement : m);
        }
    }

    public void RemoveMember(ulong guildId, ulong userId)
    {
        if (Disabled) return;
        if (!_guilds.ContainsKey(guildId))
        {
            RemoveMemberCore(guildId, userId);
            return;
        }
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            Bump(changes);
            RemoveMemberCore(guildId, userId);
        }
    }

    private void RemoveMemberCore(ulong guildId, ulong userId)
    {
        if (_removedWhileLoading.TryGetValue(guildId, out ConcurrentDictionary<ulong, byte>? loading)) loading[userId] = 0;
        if (_memberIndexByGuild.TryGetValue(guildId, out ConcurrentDictionary<ulong, DiscordMember>? index))
        {
            index.TryRemove(userId, out _);
        }

        if (!_membersByGuild.TryGetValue(guildId, out ObservableConcurrentList<DiscordMember>? list)) return;
        list.Remove(m => m.User.Id == userId);
    }

    public void UpsertRole(ulong guildId, DiscordRole role)
    {
        if (Disabled) return;
        if (!_guilds.ContainsKey(guildId)) return;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            Bump(changes);
            StoreRole(guildId, role);
        }
    }

    /// <summary>
    /// Adds or updates a role that was read from Discord's REST API (or is the answer to a role call), unless an event
    /// changed the server's channels, roles or members (or removed the server) since <paramref name="stamp"/> was read
    /// with <see cref="ChangeStamp"/>: the role may be one that event deleted. True when it was stored.
    /// </summary>
    public bool UpsertRestRole(ulong guildId, DiscordRole role, long stamp)
    {
        if (Disabled) return false;
        if (!_guilds.ContainsKey(guildId)) return false;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            return stamp == changes.Stamp && StoreRole(guildId, role);
        }
    }

    // Caller holds the server's change lock
    private bool StoreRole(ulong guildId, DiscordRole role)
    {
        if (!_guilds.TryGetValue(guildId, out DiscordGuild? guild)) return false;

        DiscordRole roleWithGuild = role;
        roleWithGuild.Guild = guild;

        lock (guild)
        {
            DiscordRole[] currentRoles = guild.Roles ?? [];
            int idx = Array.FindIndex(currentRoles, r => r.Id == roleWithGuild.Id);

            DiscordRole[] newRoles;
            if (idx >= 0)
            {
                // Update existing role
                newRoles = new DiscordRole[currentRoles.Length];
                currentRoles.AsSpan().CopyTo(newRoles.AsSpan());
                newRoles[idx] = roleWithGuild;
            }
            else
            {
                // Add new role
                newRoles = new DiscordRole[currentRoles.Length + 1];
                currentRoles.AsSpan().CopyTo(newRoles.AsSpan());
                newRoles[^1] = roleWithGuild;
            }

            // Update guild with new roles array
            guild.Roles = newRoles;
        }

        _rolesById[roleWithGuild.Id] = roleWithGuild;
        return true;
    }

    public void UpsertUser(DiscordUser user)
    {
        if (Disabled) return;
        // Preserve Bot field if it was already set and the new user doesn't have it
        if (_users.TryGetValue(user.Id, out DiscordUser? existing))
        {
            // If existing user has Bot field set, preserve it when new user doesn't
            if (existing.Bot.HasValue && !user.Bot.HasValue)
            {
                user.Bot = existing.Bot;
            }
        }
        StoreUser(user);
    }

    public void RemoveRole(ulong guildId, ulong roleId)
    {
        if (Disabled) return;
        if (!_guilds.ContainsKey(guildId)) return;
        ServerChanges changes = ChangesOf(guildId);
        lock (changes)
        {
            // Stamped even when the cache doesn't hold the role: a read that is still on the way may list it
            Bump(changes);
            RemoveRoleCore(guildId, roleId);
        }
    }

    private void RemoveRoleCore(ulong guildId, ulong roleId)
    {
        if (!_guilds.TryGetValue(guildId, out DiscordGuild? guild)) return;

        lock (guild)
        {
            if (guild.Roles is null) return;
            DiscordRole[] currentRoles = guild.Roles;
            int idx = Array.FindIndex(currentRoles, r => r.Id == roleId);

            if (idx < 0) return;
            DiscordRole[] newRoles = new DiscordRole[currentRoles.Length - 1];
            if (idx > 0)
                currentRoles.AsSpan(0, idx).CopyTo(newRoles.AsSpan());
            if (idx < currentRoles.Length - 1)
                currentRoles.AsSpan(idx + 1).CopyTo(newRoles.AsSpan(idx));

            guild.Roles = newRoles;
        }

        _rolesById.TryRemove(roleId, out _);
    }

    public void SetEmojis(ulong guildId, DiscordEmoji[] emojis)
    {
        if (Disabled) return;
        if (_guilds.TryGetValue(guildId, out DiscordGuild guild))
        {
            guild.Emojis = emojis;
        }
    }

    public bool TryGetGuild(ulong guildId, out DiscordGuild guild) => _guilds.TryGetValue(guildId, out guild!);
    public bool TryGetUser(ulong userId, out DiscordUser user)
    {
        if (_users.TryGetValue(userId, out user!))
        {
            return true;
        }

        foreach (ConcurrentDictionary<ulong, DiscordMember> index in _memberIndexByGuild.Values)
        {
            if (!index.TryGetValue(userId, out DiscordMember? member)) continue;
            user = member.User;
            // Store in users cache for future lookups
            StoreUser(user);
            return true;
        }
        user = null!;
        return false;
    }

    public bool TryGetMember(ulong guildId, ulong userId, out DiscordMember member)
    {
        if (_memberIndexByGuild.TryGetValue(guildId, out ConcurrentDictionary<ulong, DiscordMember>? index) &&
            index.TryGetValue(userId, out DiscordMember? found))
        {
            member = found;
            return true;
        }
        member = null!;
        return false;
    }

    public bool TryGetChannel(ulong channelId, out DiscordChannel channel)
    {
        if (_channelsById.TryGetValue(channelId, out var ch))
        {
            channel = ch;
            return true;
        }
        channel = null!;
        return false;
    }

    public bool TryGetRole(ulong roleId, out DiscordRole role)
    {
        if (_rolesById.TryGetValue(roleId, out var r))
        {
            role = r;
            return true;
        }
        role = null!;
        return false;
    }

    // --- First-in, first-out eviction for the user cache ---

    /// <summary>
    /// Stores a user. Only new users join the eviction queue, which keeps the queue the same
    /// size as the cache no matter how often existing users are refreshed.
    /// </summary>
    private void StoreUser(DiscordUser user)
    {
        Operations?.Bind(user);
        bool isNew = !_users.ContainsKey(user.Id);
        _users[user.Id] = user;

        if (isNew)
        {
            _userInsertOrder.Enqueue(user.Id);
            TrimUsersIfNeeded();
        }
    }

    private void TrimUsersIfNeeded()
    {
        while (_users.Count > MaxUsers && _userInsertOrder.TryDequeue(out ulong userId))
        {
            _users.TryRemove(userId, out _);
        }
    }
}
