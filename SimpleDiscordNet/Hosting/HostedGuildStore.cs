using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using SimpleDiscordNet.Serialization;

namespace SimpleDiscordNet.Hosting;

/// <summary>
/// One server's live data, kept by the host for its client: the guild object, channels, threads, roles, emojis,
/// stickers, scheduled events, soundboard sounds and stage instances as one encoded blob each, and the members as
/// blocks of at most 1,000 encoded rows. Every gateway dispatch changes only the area it belongs to, so a member event
/// costs one block decode, one row change and one encode. Blobs are immutable and replaced, so a snapshot taken under
/// the gate can be written out without holding it.
/// </summary>
internal sealed class HostedGuildStore
{
    /// <summary>Rows in one member block: one Discord member page, and small enough for one binary chunk.</summary>
    public const int MemberBlockRows = 1000;

    private readonly Lock _gate = new();
    private byte[]? _info;
    private byte[]? _channels;
    private byte[]? _threads;
    private byte[]? _roles;
    private byte[]? _emojis;
    private byte[]? _stickers;
    private byte[]? _scheduledEvents;
    private byte[]? _soundboardSounds;
    private byte[]? _stageInstances;
    private List<MemberBlock> _members = [];
    private bool _membersComplete;
    private bool _unavailable;
    private long _generation;
    private long _memberVersion;

    // A full member read in flight: the generation it started at, and the member events that arrived meanwhile
    private bool _reading;
    private long _readGeneration;
    private readonly Dictionary<ulong, byte[]> _edited = new();
    private readonly HashSet<ulong> _removed = new();
    private List<MemberBlock>? _readBlocks;

    public HostedGuildStore(ulong guildId) => GuildId = guildId;

    /// <summary>The server this store holds.</summary>
    public ulong GuildId { get; }

    /// <summary>True once the member blocks hold every member of the server.</summary>
    public bool MembersComplete
    {
        get
        {
            lock (_gate) return _membersComplete;
        }
    }

    /// <summary>Changes each time <see cref="Build"/> replaces the store; a read from an older generation is dropped.</summary>
    public long Generation
    {
        get
        {
            lock (_gate) return _generation;
        }
    }

    /// <summary>
    /// Replaces every area from a raw bot's GUILD_CREATE, or returns false for an unavailable one (nothing is changed).
    /// The bot's own member, when present, is part of the first member block.
    /// </summary>
    public bool Build(JsonElement guild) => BuildCore(guild, onlyIfEmpty: false);

    /// <summary>
    /// Builds the store only when no GUILD_CREATE has built it yet. Used for the REST fallback at login, so a
    /// GUILD_CREATE that arrived while the REST read ran isn't replaced by the older REST snapshot.
    /// </summary>
    public bool BuildIfEmpty(JsonElement guild) => BuildCore(guild, onlyIfEmpty: true);

    private bool BuildCore(JsonElement guild, bool onlyIfEmpty)
    {
        if (guild.ValueKind != JsonValueKind.Object) return false;
        if (guild.TryGetProperty("unavailable"u8, out JsonElement unavailable) && unavailable.ValueKind == JsonValueKind.True)
            return false;

        byte[] info = EncodeInfo(guild);
        byte[] channels = EncodeArea(guild, "channels");
        byte[] threads = EncodeArea(guild, "threads");
        byte[] roles = EncodeArea(guild, "roles");
        byte[] emojis = EncodeArea(guild, "emojis");
        byte[] stickers = EncodeArea(guild, "stickers");
        byte[] scheduled = EncodeArea(guild, "guild_scheduled_events");
        byte[] soundboard = EncodeArea(guild, "soundboard_sounds");
        byte[] stages = EncodeArea(guild, "stage_instances");
        List<MemberBlock> members = BuildMemberBlocks(guild, out bool complete);

        lock (_gate)
        {
            if (onlyIfEmpty && _generation != 0) return false;
            // A GUILD_CREATE is a current snapshot: member events from before it are older and are dropped. Events that
            // arrive after it keep going to the read's overlay and are applied when the read ends or before an answer.
            if (_reading)
            {
                _edited.Clear();
                _removed.Clear();
                _readBlocks = null;
            }
            _info = info;
            _channels = channels;
            _threads = threads;
            _roles = roles;
            _emojis = emojis;
            _stickers = stickers;
            _scheduledEvents = scheduled;
            _soundboardSounds = soundboard;
            _stageInstances = stages;
            _members = members;
            _membersComplete = complete;
            _unavailable = false;
            _generation++;
            _memberVersion++;
        }
        return true;
    }

    /// <summary>
    /// Applies one dispatch to the area it belongs to. GUILD_CREATE is the host's call to <see cref="Build"/>, and
    /// GUILD_DELETE is the host's removal of the whole store; both are ignored here.
    /// </summary>
    public void Apply(string name, JsonElement data)
    {
        switch (name)
        {
            case "GUILD_MEMBER_ADD" or "GUILD_MEMBER_UPDATE":
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("user"u8, out JsonElement user))
                    MemberAddedOrUpdated(JsonIds.Read(user, "id"u8), data);
                return;
            case "GUILD_MEMBER_REMOVE":
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("user"u8, out JsonElement gone))
                    MemberRemoved(JsonIds.Read(gone, "id"u8));
                return;
        }

        // Every other dispatch (messages, presence, typing, ...) never reaches the store, so it doesn't take its lock
        if (!IsAreaEvent(name)) return;

        lock (_gate)
        {
            switch (name)
            {
                case "GUILD_UPDATE":
                    MergeInfoLocked(data);
                    if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("roles"u8, out JsonElement roles)
                        && roles.ValueKind == JsonValueKind.Array)
                        _roles = ColumnarJson.Encode(roles);
                    if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("emojis"u8, out JsonElement emojis)
                        && emojis.ValueKind == JsonValueKind.Array)
                        _emojis = ColumnarJson.Encode(emojis);
                    break;
                case "CHANNEL_CREATE" or "CHANNEL_UPDATE":
                    Upsert(ref _channels, data);
                    break;
                case "CHANNEL_DELETE":
                    Remove(ref _channels, JsonIds.Read(data, "id"u8));
                    break;
                case "THREAD_CREATE" or "THREAD_UPDATE":
                    Upsert(ref _threads, data);
                    break;
                case "THREAD_DELETE":
                    Remove(ref _threads, JsonIds.Read(data, "id"u8));
                    break;
                case "THREAD_LIST_SYNC":
                    _threads = EncodeArea(data, "threads");
                    break;
                case "GUILD_ROLE_CREATE" or "GUILD_ROLE_UPDATE":
                    if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("role"u8, out JsonElement role))
                        Upsert(ref _roles, role);
                    break;
                case "GUILD_ROLE_DELETE":
                    Remove(ref _roles, JsonIds.Read(data, "role_id"u8));
                    break;
                case "GUILD_EMOJIS_UPDATE":
                    _emojis = EncodeArea(data, "emojis");
                    break;
                case "GUILD_STICKERS_UPDATE":
                    _stickers = EncodeArea(data, "stickers");
                    break;
                case "GUILD_SCHEDULED_EVENT_CREATE" or "GUILD_SCHEDULED_EVENT_UPDATE":
                    Upsert(ref _scheduledEvents, data);
                    break;
                case "GUILD_SCHEDULED_EVENT_DELETE":
                    Remove(ref _scheduledEvents, JsonIds.Read(data, "id"u8));
                    break;
                case "STAGE_INSTANCE_CREATE" or "STAGE_INSTANCE_UPDATE":
                    Upsert(ref _stageInstances, data);
                    break;
                case "STAGE_INSTANCE_DELETE":
                    Remove(ref _stageInstances, JsonIds.Read(data, "id"u8));
                    break;
                case "SOUNDBOARD_SOUNDS_UPDATE":
                    _soundboardSounds = EncodeArea(data, "soundboard_sounds");
                    break;
            }
        }
    }

    /// <summary>A consistent view of every area and block, taken under the gate; the blobs are immutable.</summary>
    public GuildSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new GuildSnapshot(
                GuildId, _info, _channels, _threads, _roles, _emojis, _stickers,
                _scheduledEvents, _soundboardSounds, _stageInstances,
                [.. _members], _membersComplete, _unavailable, _generation);
        }
    }

    /// <summary>Marks the data stale while Discord reports the server unavailable; the next GUILD_CREATE clears it.</summary>
    public void MarkUnavailable()
    {
        lock (_gate) _unavailable = true;
    }

    /// <summary>
    /// Answers a member request under the store's gate: the member blocks are sent before any member event that arrives
    /// meanwhile is applied and forwarded, so a removal can't be followed by an older answer that brings the member back.
    /// False when the list is incomplete (a rebuild during the read); the caller then passes the request on.
    /// </summary>
    public bool TryAnswerMembers(Func<MemberBlock[], bool> answer)
    {
        lock (_gate)
        {
            if (!_membersComplete || _unavailable) return false;
            // A complete GUILD_CREATE rebuilt the store during a read and member events after it wait in the overlay:
            // they are newer than the blocks, so an answer must include them.
            if (_reading)
            {
                ApplyOverlayLocked();
                _edited.Clear();
                _removed.Clear();
                _memberVersion++;
            }
            return answer([.. _members]);
        }
    }

    /// <summary>
    /// Copies the member blocks and their version for an answer built outside the gate. False when the list is
    /// incomplete. The version changes on every member change, so a commit of an answer built from this snapshot can
    /// tell whether a newer event was applied and forwarded meanwhile.
    /// </summary>
    public bool TrySnapshotMembers(out MemberBlock[] blocks, out long version)
    {
        lock (_gate)
        {
            blocks = [];
            version = 0;
            if (!_membersComplete || _unavailable) return false;
            if (_reading)
            {
                ApplyOverlayLocked();
                _edited.Clear();
                _removed.Clear();
                _memberVersion++;
            }
            blocks = [.. _members];
            version = _memberVersion;
            return true;
        }
    }

    /// <summary>Sends an answer built from a snapshot, unless a member event changed the store meanwhile.</summary>
    public bool TryCommitMembers(long version, Func<bool> answer)
    {
        lock (_gate)
        {
            if (!_membersComplete || _unavailable || version != _memberVersion) return false;
            return answer();
        }
    }

    /// <summary>One member as a JSON object, copied out of its block, or false when the store doesn't have it.</summary>
    public bool TryGetMember(ulong userId, out byte[] member)
    {
        member = [];
        if (userId == 0) return false;
        lock (_gate)
        {
            int index = FindContaining(userId);
            if (index < 0) return false;
            ColumnTable table = DecodeBlock(_members[index]);
            int row = table.IndexOfSortedNumeric("user.id", userId);
            if (row < 0) return false;
            member = HostPayload.Write(json => ColumnarJson.WriteObject(json, table, row));
            return true;
        }
    }

    /// <summary>
    /// Starts a full member read. False when one is already running. The member events that arrive until
    /// <see cref="CompleteMemberRead"/> or <see cref="FailMemberRead"/> are applied to its answer.
    /// </summary>
    public bool TryBeginMemberRead()
    {
        lock (_gate)
        {
            if (_reading) return false;
            _reading = true;
            _readGeneration = _generation;
            _readBlocks = [];
            _edited.Clear();
            _removed.Clear();
            return true;
        }
    }

    /// <summary>The read failed: the events it was holding are applied to the blocks and the read state is cleared.</summary>
    public void FailMemberRead()
    {
        lock (_gate)
        {
            _reading = false;
            _readBlocks = null;
            ApplyOverlayLocked();
            _edited.Clear();
            _removed.Clear();
            _memberVersion++;
        }
    }

    /// <summary>
    /// Makes a full read the member blocks: a member removed meanwhile is left out, one changed meanwhile keeps the
    /// event's copy, and one that joined after its page was read is added. A rebuild during the read discards it.
    /// </summary>
    public void CompleteMemberRead(IEnumerable<(ulong Id, byte[] Member)> members)
    {
        lock (_gate)
        {
            if (!_reading) return;
            bool current = _readGeneration == _generation;
            _reading = false;
            _readBlocks = null;
            if (!current)
            {
                // A GUILD_CREATE rebuilt the store: the pages are older than that rebuild, but the member events that
                // arrived meanwhile are newer than it and belong in the new blocks
                ApplyOverlayLocked();
                _edited.Clear();
                _removed.Clear();
                _memberVersion++;
                return;
            }

            SortedDictionary<ulong, byte[]> merged = new();
            foreach ((ulong id, byte[] member) in members)
            {
                if (id == 0 || _removed.Contains(id)) continue;
                merged[id] = member;
            }
            foreach ((ulong id, byte[] member) in _edited) merged[id] = member;
            _edited.Clear();
            _removed.Clear();

            _members = BuildMemberBlocks(new List<KeyValuePair<ulong, byte[]>>(merged));
            _membersComplete = true;
            _memberVersion++;
        }
    }

    /// <summary>
    /// Adds one sorted page of a member read as an encoded block. False when a rebuild made the read stale (the page is
    /// dropped); the host stops the read then. Pages must be sorted by ID across the whole read.
    /// </summary>
    public bool AppendMemberReadPage(IReadOnlyList<(ulong Id, byte[] Member)> page)
    {
        if (page.Count == 0) return true;
        lock (_gate)
        {
            if (!_reading || _readGeneration != _generation) return false;
            List<KeyValuePair<ulong, byte[]>> rows = new(page.Count);
            foreach ((ulong id, byte[] member) in page) rows.Add(new(id, member));
            _readBlocks ??= [];
            _readBlocks.AddRange(BuildMemberBlocks(rows));
            return true;
        }
    }

    /// <summary>
    /// Makes the pages of a read the member blocks and applies the events it held. A rebuild during the read discards
    /// the pages but keeps the events that are newer than it.
    /// </summary>
    public void CompleteMemberReadPages()
    {
        lock (_gate)
        {
            if (!_reading) return;
            bool current = _readGeneration == _generation;
            _reading = false;
            List<MemberBlock>? pages = _readBlocks;
            _readBlocks = null;
            if (!current)
            {
                ApplyOverlayLocked();
                _edited.Clear();
                _removed.Clear();
                _memberVersion++;
                return;
            }

            _members = pages ?? [];
            ApplyOverlayLocked();
            _edited.Clear();
            _removed.Clear();
            _membersComplete = true;
            _memberVersion++;
        }
    }

    /// <summary>A member joined or changed. During a full read it is kept for that answer, not written to a block.</summary>
    public void MemberAddedOrUpdated(ulong userId, JsonElement member)
    {
        if (userId == 0) return;
        lock (_gate)
        {
            if (_reading)
            {
                _edited[userId] = JsonMarshal.GetRawUtf8Value(member).ToArray();
                _removed.Remove(userId);
                _memberVersion++;
                return;
            }
            UpsertMemberLocked(userId, member);
            _memberVersion++;
        }
    }

    /// <summary>A member left. During a full read it is left out of that answer.</summary>
    public void MemberRemoved(ulong userId)
    {
        if (userId == 0) return;
        lock (_gate)
        {
            if (_reading)
            {
                _removed.Add(userId);
                _edited.Remove(userId);
                _memberVersion++;
                return;
            }
            RemoveMemberLocked(userId);
            _memberVersion++;
        }
    }

    /// <summary>Applies the events a read was holding to the blocks, after the read was lost or the store was rebuilt.</summary>
    private void ApplyOverlayLocked()
    {
        foreach (ulong id in _removed) RemoveMemberLocked(id);
        foreach ((ulong id, byte[] member) in _edited)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(member);
                UpsertMemberLocked(id, document.RootElement);
            }
            catch (JsonException)
            {
                // An event that can't be read back is dropped, as a damaged store entry is
            }
        }
    }

    private void RemoveMemberLocked(ulong userId)
    {
        int index = FindContaining(userId);
        if (index < 0) return;
        ColumnTable table = DecodeBlock(_members[index]);
        int row = table.IndexOfSortedNumeric("user.id", userId);
        if (row < 0) return;
        table.RemoveRow(row);
        if (table.RowCount == 0) _members.RemoveAt(index);
        else ReplaceBlockLocked(index, table);
    }

    private void UpsertMemberLocked(ulong userId, JsonElement member)
    {
        int index = FindContaining(userId);
        if (index < 0)
        {
            int at = ~index;
            if (_members.Count == 0)
            {
                ColumnTable single = new();
                single.AddRow(member);
                _members.Add(ToBlock(single));
                return;
            }
            // Between two blocks: add to the smaller one, so a stream of new IDs doesn't grow one block forever
            int target = at == 0 ? 0 : at == _members.Count ? _members.Count - 1
                : _members[at - 1].Count <= _members[at].Count ? at - 1 : at;
            ColumnTable table = DecodeBlock(_members[target]);
            table.InsertRow(table.InsertionRowSorted("user.id", userId), member);
            ReplaceBlockLocked(target, table);
            return;
        }

        ColumnTable existing = DecodeBlock(_members[index]);
        int row = existing.IndexOfSortedNumeric("user.id", userId);
        if (row >= 0) existing.SetRow(row, member);
        else existing.InsertRow(existing.InsertionRowSorted("user.id", userId), member);
        ReplaceBlockLocked(index, existing);
    }

    private void ReplaceBlockLocked(int index, ColumnTable table)
    {
        if (table.RowCount > MemberBlockRows)
        {
            int first = table.RowCount / 2;
            ColumnTable left = table.TakeRows(0, first);
            ColumnTable right = table.TakeRows(first, table.RowCount - first);
            _members[index] = ToBlock(left);
            _members.Insert(index + 1, ToBlock(right));
            return;
        }
        _members[index] = ToBlock(table);
    }

    /// <summary>
    /// The block whose ID range holds the member, or the bitwise complement of the block index it would be inserted
    /// before. Blocks are sorted and their ranges don't overlap.
    /// </summary>
    private int FindContaining(ulong userId)
    {
        int low = 0;
        int high = _members.Count - 1;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            MemberBlock block = _members[middle];
            if (userId < block.FirstId) high = middle - 1;
            else if (userId > block.LastId) low = middle + 1;
            else return middle;
        }
        return ~low;
    }

    private static ColumnTable DecodeBlock(MemberBlock block)
        => ColumnarJson.TryDecode(block.Payload, out ColumnTable? table) ? table : new ColumnTable();

    private static MemberBlock ToBlock(ColumnTable table)
    {
        (ulong first, ulong last) = IdBounds(table);
        return new MemberBlock(first, last, table.RowCount, ColumnarJson.Encode(table));
    }

    private static (ulong First, ulong Last) IdBounds(ColumnTable table)
    {
        int column = table.IndexOf("user.id");
        if (column < 0) return (0, 0);
        ulong first = 0;
        for (int row = 0; row < table.RowCount; row++)
        {
            if (!table.IsPresent(column, row)) continue;
            if (!TryReadId(table.Kinds[column], table.Columns[column], row, out ulong id) || id == 0) continue;
            first = id;
            break;
        }
        ulong last = 0;
        for (int row = table.RowCount - 1; row >= 0; row--)
        {
            if (!table.IsPresent(column, row)) continue;
            if (!TryReadId(table.Kinds[column], table.Columns[column], row, out ulong id) || id == 0) continue;
            last = id;
            break;
        }
        return first != 0 && last != 0 ? (first, last) : (0, 0);
    }

    private static bool TryReadId(ColumnKind kind, Array column, int row, out ulong id)
    {
        id = 0;
        switch (kind)
        {
            case ColumnKind.NumericString:
                id = ((ulong[])column)[row];
                return true;
            case ColumnKind.String:
                return ulong.TryParse(((string[])column)[row], NumberStyles.None, CultureInfo.InvariantCulture, out id);
            case ColumnKind.RawJson:
            {
                byte[] raw = ((byte[]?[])column)[row]!;
                return raw.Length >= 3 && raw[0] == (byte)'"' && raw[^1] == (byte)'"'
                    && ulong.TryParse(raw.AsSpan(1, raw.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out id);
            }
            default:
                return false;
        }
    }

    private static List<MemberBlock> BuildMemberBlocks(JsonElement guild, out bool complete)
    {
        complete = false;
        if (!guild.TryGetProperty("members"u8, out JsonElement list) || list.ValueKind != JsonValueKind.Array)
            return [];
        if (guild.TryGetProperty("member_count"u8, out JsonElement count) && count.TryGetInt32(out int memberCount))
            complete = list.GetArrayLength() >= memberCount;

        List<(ulong Id, JsonElement Member)> rows = [];
        foreach (JsonElement member in list.EnumerateArray())
        {
            ulong id = member.ValueKind == JsonValueKind.Object && member.TryGetProperty("user"u8, out JsonElement user)
                ? JsonIds.Read(user, "id"u8)
                : 0;
            if (id != 0) rows.Add((id, member));
        }
        rows.Sort(static (left, right) => left.Id.CompareTo(right.Id));

        List<MemberBlock> blocks = [];
        for (int start = 0; start < rows.Count; start += MemberBlockRows)
        {
            int rowsInBlock = Math.Min(MemberBlockRows, rows.Count - start);
            byte[] payload = EncodeMembers(rows.GetRange(start, rowsInBlock));
            blocks.Add(new MemberBlock(rows[start].Id, rows[start + rowsInBlock - 1].Id, rowsInBlock, payload));
        }
        return blocks;
    }

    private static List<MemberBlock> BuildMemberBlocks(List<KeyValuePair<ulong, byte[]>> rows)
    {
        List<MemberBlock> blocks = [];
        for (int start = 0; start < rows.Count; start += MemberBlockRows)
        {
            int rowsInBlock = Math.Min(MemberBlockRows, rows.Count - start);
            byte[] payload = EncodeMembers(rows.GetRange(start, rowsInBlock));
            blocks.Add(new MemberBlock(rows[start].Key, rows[start + rowsInBlock - 1].Key, rowsInBlock, payload));
        }
        return blocks;
    }

    private static byte[] EncodeMembers(List<(ulong Id, JsonElement Member)> rows)
    {
        byte[] json = HostPayload.Write(writer =>
        {
            writer.WriteStartArray();
            foreach (var row in rows) row.Member.WriteTo(writer);
            writer.WriteEndArray();
        });
        using JsonDocument document = JsonDocument.Parse(json);
        return ColumnarJson.Encode(document.RootElement);
    }

    private static byte[] EncodeMembers(List<KeyValuePair<ulong, byte[]>> rows)
    {
        byte[] json = HostPayload.Write(writer =>
        {
            writer.WriteStartArray();
            foreach (KeyValuePair<ulong, byte[]> row in rows) writer.WriteRawValue(row.Value, true);
            writer.WriteEndArray();
        });
        using JsonDocument document = JsonDocument.Parse(json);
        return ColumnarJson.Encode(document.RootElement);
    }

    private static byte[] EncodeInfo(JsonElement guild)
    {
        byte[] json = HostPayload.Write(writer =>
        {
            writer.WriteStartArray();
            writer.WriteStartObject();
            foreach (JsonProperty property in guild.EnumerateObject())
            {
                if (IsManaged(property.Name)) continue;
                property.WriteTo(writer);
            }
            writer.WriteEndObject();
            writer.WriteEndArray();
        });
        using JsonDocument document = JsonDocument.Parse(json);
        return ColumnarJson.Encode(document.RootElement);
    }

    private void MergeInfoLocked(JsonElement update)
    {
        if (update.ValueKind != JsonValueKind.Object) return;
        byte[] filtered = HostPayload.Write(writer =>
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in update.EnumerateObject())
            {
                if (IsManaged(property.Name)) continue;
                property.WriteTo(writer);
            }
            writer.WriteEndObject();
        });

        ColumnTable table;
        if (_info is not null && ColumnarJson.TryDecode(_info, out ColumnTable? decoded)) table = decoded;
        else table = new ColumnTable();
        using JsonDocument document = JsonDocument.Parse(filtered);
        if (table.RowCount == 0) table.AddRow(document.RootElement);
        else table.MergeRow(0, document.RootElement);
        _info = ColumnarJson.Encode(table);
    }

    private static bool IsAreaEvent(string name) => name is
        "GUILD_UPDATE" or "CHANNEL_CREATE" or "CHANNEL_UPDATE" or "CHANNEL_DELETE"
        or "THREAD_CREATE" or "THREAD_UPDATE" or "THREAD_DELETE" or "THREAD_LIST_SYNC"
        or "GUILD_ROLE_CREATE" or "GUILD_ROLE_UPDATE" or "GUILD_ROLE_DELETE"
        or "GUILD_EMOJIS_UPDATE" or "GUILD_STICKERS_UPDATE"
        or "GUILD_SCHEDULED_EVENT_CREATE" or "GUILD_SCHEDULED_EVENT_UPDATE" or "GUILD_SCHEDULED_EVENT_DELETE"
        or "STAGE_INSTANCE_CREATE" or "STAGE_INSTANCE_UPDATE" or "STAGE_INSTANCE_DELETE"
        or "SOUNDBOARD_SOUNDS_UPDATE";

    private static bool IsManaged(string name) => name is
        "channels" or "threads" or "members" or "roles" or "emojis" or "stickers" or "guild_scheduled_events"
        or "soundboard_sounds" or "stage_instances" or "voice_states" or "presences" or "unavailable" or "large"
        or "joined_at";

    private static byte[] EncodeArea(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out JsonElement area) && area.ValueKind == JsonValueKind.Array
            ? ColumnarJson.Encode(area)
            : ColumnarJson.Encode(new ColumnTable());

    private static void Upsert(ref byte[]? area, JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return;
        ulong id = JsonIds.Read(item, "id"u8);
        if (id == 0) return;
        ColumnTable table;
        if (area is null || !ColumnarJson.TryDecode(area, out ColumnTable? decoded)) table = new ColumnTable();
        else table = decoded;
        int row = table.IndexOfNumeric("id", id);
        if (row >= 0) table.SetRow(row, item);
        else table.AddRow(item);
        area = ColumnarJson.Encode(table);
    }

    private static void Remove(ref byte[]? area, ulong id)
    {
        if (id == 0 || area is null || !ColumnarJson.TryDecode(area, out ColumnTable? table)) return;
        int row = table.IndexOfNumeric("id", id);
        if (row < 0) return;
        table.RemoveRow(row);
        area = ColumnarJson.Encode(table);
    }
}

/// <summary>One block of member rows, sorted by user ID, with the first and last ID it covers.</summary>
internal sealed record MemberBlock(ulong FirstId, ulong LastId, int Count, byte[] Payload);

/// <summary>A consistent view of a store: immutable area blobs and member blocks, taken under its gate.</summary>
internal sealed record GuildSnapshot(
    ulong GuildId,
    byte[]? Info,
    byte[]? Channels,
    byte[]? Threads,
    byte[]? Roles,
    byte[]? Emojis,
    byte[]? Stickers,
    byte[]? ScheduledEvents,
    byte[]? SoundboardSounds,
    byte[]? StageInstances,
    MemberBlock[] Members,
    bool MembersComplete,
    bool Unavailable,
    long Generation);
