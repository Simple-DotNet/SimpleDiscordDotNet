using System.Buffers;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Serialization;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// The host's per-guild store: building from GUILD_CREATE, the area event matrix, member blocks, partial member
/// lists, the full-read overlay and rebuilds.
/// </summary>
public sealed class HostedGuildStoreTests
{
    private const ulong GuildId = 10;

    private static string MemberJson(ulong id, string username, string? nick = null, bool bot = false)
    {
        string botPart = bot ? ",\"bot\":true" : string.Empty;
        string nickPart = nick is null ? string.Empty : $",\"nick\":\"{nick}\"";
        string roles = id == 2 ? "[\"21\"]" : "[]";
        return $"{{\"user\":{{\"id\":\"{id}\",\"username\":\"{username}\"{botPart}}},\"roles\":{roles},\"joined_at\":\"2024-01-01T00:00:00.000000+00:00\"{nickPart}}}";
    }

    private static string Guild(int memberCount = 3, int listed = 3)
    {
        StringBuilder text = new();
        text.Append("{\"id\":\"10\",\"name\":\"Test\",\"owner_id\":\"1\",\"member_count\":").Append(memberCount)
            .Append(",\"roles\":[{\"id\":\"20\",\"name\":\"@everyone\",\"color\":0,\"position\":0,\"permissions\":\"8\"},")
            .Append("{\"id\":\"21\",\"name\":\"Admin\",\"color\":1,\"position\":1,\"permissions\":\"16\"}],")
            .Append("\"emojis\":[{\"id\":\"30\",\"name\":\"wave\",\"animated\":false}],\"stickers\":[],")
            .Append("\"channels\":[{\"id\":\"40\",\"name\":\"general\",\"type\":0,\"position\":0},")
            .Append("{\"id\":\"41\",\"name\":\"voice\",\"type\":2,\"position\":1}],")
            .Append("\"threads\":[{\"id\":\"50\",\"name\":\"thread\",\"type\":11}],")
            .Append("\"guild_scheduled_events\":[{\"id\":\"60\",\"name\":\"event\",\"scheduled_start_time\":\"2024-01-01T00:00:00.000000+00:00\"}],")
            .Append("\"soundboard_sounds\":[{\"sound_id\":\"70\",\"name\":\"sound\"}],")
            .Append("\"stage_instances\":[{\"id\":\"80\",\"channel_id\":\"41\",\"topic\":\"stage\"}],")
            .Append("\"members\":[");
        for (int i = 1; i <= listed; i++)
        {
            if (i > 1) text.Append(',');
            text.Append(MemberJson((ulong)i, i == 1 ? "bot" : i == 2 ? "alice" : "user" + i, bot: i == 1));
        }
        return text.Append("],\"voice_states\":[],\"presences\":[]}").ToString();
    }

    private static JsonDocument Parse(string json) => JsonDocument.Parse(json);

    private static string Json(byte[] blob)
    {
        ArrayBufferWriter<byte> buffer = new();
        using Utf8JsonWriter writer = new(buffer);
        Assert.True(ColumnarJson.TryWriteJson(writer, blob));
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static JsonDocument Array(byte[] blob) => Parse(Json(blob));

    private static JsonDocument Object(byte[] blob)
    {
        Assert.True(ColumnarJson.TryDecode(blob, out ColumnTable? table));
        ArrayBufferWriter<byte> buffer = new();
        using Utf8JsonWriter writer = new(buffer);
        ColumnarJson.WriteObject(writer, table!, 0);
        writer.Flush();
        return Parse(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static JsonDocument Member(HostedGuildStore store, ulong id)
    {
        Assert.True(store.TryGetMember(id, out byte[] member), $"Member {id} is not in the store.");
        return Parse(Encoding.UTF8.GetString(member));
    }

    private static void Apply(HostedGuildStore store, string name, string json)
    {
        using JsonDocument document = Parse(json);
        store.Apply(name, document.RootElement);
    }

    [Fact]
    public void Build_fills_every_area()
    {
        using JsonDocument guild = Parse(Guild());
        HostedGuildStore store = new(GuildId);

        Assert.True(store.Build(guild.RootElement));
        Assert.True(store.MembersComplete);
        GuildSnapshot snapshot = store.Snapshot();

        Assert.Equal(GuildId, snapshot.GuildId);
        using (JsonDocument info = Object(snapshot.Info!))
        {
            Assert.Equal("Test", info.RootElement.GetProperty("name").GetString());
            Assert.Equal(3, info.RootElement.GetProperty("member_count").GetInt32());
            Assert.False(info.RootElement.TryGetProperty("channels", out _));
            Assert.False(info.RootElement.TryGetProperty("members", out _));
            Assert.False(info.RootElement.TryGetProperty("unavailable", out _));
            Assert.False(info.RootElement.TryGetProperty("large", out _));
        }

        using (JsonDocument channels = Array(snapshot.Channels!)) Assert.Equal(2, channels.RootElement.GetArrayLength());
        using (JsonDocument threads = Array(snapshot.Threads!)) Assert.Equal(1, threads.RootElement.GetArrayLength());
        using (JsonDocument roles = Array(snapshot.Roles!)) Assert.Equal(2, roles.RootElement.GetArrayLength());
        using (JsonDocument emojis = Array(snapshot.Emojis!)) Assert.Equal(1, emojis.RootElement.GetArrayLength());
        using (JsonDocument stickers = Array(snapshot.Stickers!)) Assert.Equal(0, stickers.RootElement.GetArrayLength());
        using (JsonDocument events = Array(snapshot.ScheduledEvents!)) Assert.Equal(1, events.RootElement.GetArrayLength());
        using (JsonDocument sounds = Array(snapshot.SoundboardSounds!)) Assert.Equal(1, sounds.RootElement.GetArrayLength());
        using (JsonDocument stages = Array(snapshot.StageInstances!)) Assert.Equal(1, stages.RootElement.GetArrayLength());

        Assert.Single(snapshot.Members);
        Assert.Equal(3, snapshot.Members[0].Count);
        using JsonDocument alice = Member(store, 2);
        Assert.Equal("alice", alice.RootElement.GetProperty("user").GetProperty("username").GetString());
        Assert.Equal("21", alice.RootElement.GetProperty("roles")[0].GetString());
        Assert.False(store.TryGetMember(99, out _));
    }

    [Fact]
    public void Each_event_changes_only_its_area()
    {
        using JsonDocument guild = Parse(Guild());
        HostedGuildStore store = new(GuildId);
        Assert.True(store.Build(guild.RootElement));

        Apply(store, "CHANNEL_CREATE", """{"id":"42","guild_id":"10","name":"new","type":0,"position":2}""");
        GuildSnapshot afterCreate = store.Snapshot();
        using (JsonDocument channels = Array(afterCreate.Channels!)) Assert.Equal(3, channels.RootElement.GetArrayLength());
        using (JsonDocument roles = Array(afterCreate.Roles!)) Assert.Equal(2, roles.RootElement.GetArrayLength());

        Apply(store, "CHANNEL_UPDATE", """{"id":"40","guild_id":"10","name":"renamed","type":0,"position":0}""");
        using (JsonDocument channels = Array(store.Snapshot().Channels!))
        {
            Assert.Equal("renamed", channels.RootElement[0].GetProperty("name").GetString());
        }

        Apply(store, "CHANNEL_DELETE", """{"id":"41","guild_id":"10"}""");
        using (JsonDocument channels = Array(store.Snapshot().Channels!)) Assert.Equal(2, channels.RootElement.GetArrayLength());

        Apply(store, "GUILD_ROLE_CREATE", """{"guild_id":"10","role":{"id":"22","name":"New","color":0,"position":2,"permissions":"0"}}""");
        using (JsonDocument roles = Array(store.Snapshot().Roles!)) Assert.Equal(3, roles.RootElement.GetArrayLength());

        Apply(store, "GUILD_EMOJIS_UPDATE", """{"guild_id":"10","emojis":[]}""");
        using (JsonDocument emojis = Array(store.Snapshot().Emojis!)) Assert.Equal(0, emojis.RootElement.GetArrayLength());

        Apply(store, "THREAD_LIST_SYNC", """{"guild_id":"10","threads":[{"id":"51","name":"other","type":11}]}""");
        using (JsonDocument threads = Array(store.Snapshot().Threads!))
        {
            Assert.Equal(1, threads.RootElement.GetArrayLength());
            Assert.Equal("51", threads.RootElement[0].GetProperty("id").GetString());
        }

        Apply(store, "GUILD_SCHEDULED_EVENT_DELETE", """{"id":"60","guild_id":"10"}""");
        using (JsonDocument events = Array(store.Snapshot().ScheduledEvents!)) Assert.Equal(0, events.RootElement.GetArrayLength());

        Apply(store, "STAGE_INSTANCE_DELETE", """{"id":"80","guild_id":"10","channel_id":"41"}""");
        using (JsonDocument stages = Array(store.Snapshot().StageInstances!)) Assert.Equal(0, stages.RootElement.GetArrayLength());

        Apply(store, "GUILD_UPDATE", """{"id":"10","name":"Renamed"}""");
        GuildSnapshot afterUpdate = store.Snapshot();
        using (JsonDocument info = Object(afterUpdate.Info!))
        {
            Assert.Equal("Renamed", info.RootElement.GetProperty("name").GetString());
            Assert.Equal("1", info.RootElement.GetProperty("owner_id").GetString());
            Assert.Equal(3, info.RootElement.GetProperty("member_count").GetInt32());
        }
        using (JsonDocument channels = Array(afterUpdate.Channels!)) Assert.Equal(2, channels.RootElement.GetArrayLength());
        Assert.True(afterUpdate.Generation > 0);
    }

    [Fact]
    public void Member_events_change_one_block()
    {
        using JsonDocument guild = Parse(Guild());
        HostedGuildStore store = new(GuildId);
        Assert.True(store.Build(guild.RootElement));

        Apply(store, "GUILD_MEMBER_ADD",
            """{"guild_id":"10","user":{"id":"4","username":"dave"},"roles":[],"joined_at":"2024-01-04T00:00:00.000000+00:00"}""");
        using (JsonDocument dave = Member(store, 4)) Assert.Equal("dave", dave.RootElement.GetProperty("user").GetProperty("username").GetString());

        Apply(store, "GUILD_MEMBER_UPDATE",
            """{"guild_id":"10","user":{"id":"2","username":"alice"},"roles":[],"nick":"ally","joined_at":"2024-01-02T00:00:00.000000+00:00"}""");
        using (JsonDocument alice = Member(store, 2))
        {
            Assert.Equal("ally", alice.RootElement.GetProperty("nick").GetString());
            Assert.Equal(0, alice.RootElement.GetProperty("roles").GetArrayLength());
        }

        Apply(store, "GUILD_MEMBER_REMOVE", """{"guild_id":"10","user":{"id":"3","username":"bob"}}""");
        Assert.False(store.TryGetMember(3, out _));
        Assert.Equal(3, store.Snapshot().Members.Sum(block => block.Count));
    }

    [Fact]
    public void A_partial_guild_create_is_incomplete_and_keeps_its_members()
    {
        using JsonDocument guild = Parse(Guild(memberCount: 5_000, listed: 3));
        HostedGuildStore store = new(GuildId);
        Assert.True(store.Build(guild.RootElement));
        Assert.False(store.MembersComplete);
        Assert.Equal(3, store.Snapshot().Members.Sum(block => block.Count));
        using (JsonDocument first = Member(store, 1)) Assert.Equal("bot", first.RootElement.GetProperty("user").GetProperty("username").GetString());
    }

    [Fact]
    public void A_full_read_applies_the_events_that_arrive_meanwhile()
    {
        using JsonDocument guild = Parse(Guild(memberCount: 5_000, listed: 3));
        HostedGuildStore store = new(GuildId);
        Assert.True(store.Build(guild.RootElement));
        Assert.True(store.TryBeginMemberRead());

        using (JsonDocument added = Parse($$"""{"guild_id":"10","user":{"id":"4","username":"dave"},"roles":[],"joined_at":"2024-01-04T00:00:00.000000+00:00"}"""))
            store.MemberAddedOrUpdated(4, added.RootElement);
        store.MemberRemoved(2);

        List<(ulong Id, byte[] Member)> pages =
        [
            (1UL, Encoding.UTF8.GetBytes(MemberJson(1, "bot", bot: true))),
            (2UL, Encoding.UTF8.GetBytes(MemberJson(2, "alice"))),
            (3UL, Encoding.UTF8.GetBytes(MemberJson(3, "user3"))),
        ];
        store.CompleteMemberRead(pages);

        Assert.True(store.MembersComplete);
        Assert.False(store.TryGetMember(2, out _));
        Assert.True(store.TryGetMember(1, out _));
        Assert.True(store.TryGetMember(3, out _));
        using (JsonDocument dave = Member(store, 4)) Assert.Equal("dave", dave.RootElement.GetProperty("user").GetProperty("username").GetString());
        Assert.Equal(3, store.Snapshot().Members.Sum(block => block.Count));
    }

    [Fact]
    public void A_rebuild_during_a_read_discards_the_read()
    {
        HostedGuildStore store = new(GuildId);
        using (JsonDocument partial = Parse(Guild(memberCount: 5_000, listed: 3)))
            Assert.True(store.Build(partial.RootElement));
        Assert.True(store.TryBeginMemberRead());

        using (JsonDocument fresh = Parse(Guild()))
            Assert.True(store.Build(fresh.RootElement));
        long generation = store.Generation;

        store.CompleteMemberRead([(1UL, Encoding.UTF8.GetBytes(MemberJson(1, "bot", bot: true))),
            (2UL, Encoding.UTF8.GetBytes(MemberJson(2, "alice"))),
            (3UL, Encoding.UTF8.GetBytes(MemberJson(3, "user3"))),
            (4UL, Encoding.UTF8.GetBytes(MemberJson(4, "dave")))]);

        Assert.Equal(generation, store.Generation);
        Assert.True(store.MembersComplete);
        Assert.False(store.TryGetMember(4, out _));
        Assert.Equal(3, store.Snapshot().Members.Sum(block => block.Count));
    }

    [Fact]
    public void An_unavailable_guild_create_leaves_the_store_as_it_was()
    {
        HostedGuildStore store = new(GuildId);
        using (JsonDocument guild = Parse(Guild()))
            Assert.True(store.Build(guild.RootElement));
        long generation = store.Generation;

        using (JsonDocument unavailable = Parse("""{"id":"10","unavailable":true}"""))
            Assert.False(store.Build(unavailable.RootElement));

        Assert.Equal(generation, store.Generation);
        using JsonDocument info = Object(store.Snapshot().Info!);
        Assert.Equal("Test", info.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void Events_after_a_rebuild_are_kept_when_the_old_read_is_discarded()
    {
        HostedGuildStore store = new(GuildId);
        using (JsonDocument partial = Parse(Guild(memberCount: 5_000, listed: 3)))
            Assert.True(store.Build(partial.RootElement));
        Assert.True(store.TryBeginMemberRead());

        store.MemberRemoved(2); // older than the rebuild below, so the rebuilt snapshot wins
        using (JsonDocument fresh = Parse(Guild(memberCount: 5_000, listed: 3)))
            Assert.True(store.Build(fresh.RootElement));
        using (JsonDocument added = Parse(MemberJson(4, "dave")))
            store.MemberAddedOrUpdated(4, added.RootElement);

        store.CompleteMemberRead([(1UL, Encoding.UTF8.GetBytes(MemberJson(1, "bot", bot: true))),
            (2UL, Encoding.UTF8.GetBytes(MemberJson(2, "alice"))),
            (3UL, Encoding.UTF8.GetBytes(MemberJson(3, "user3")))]);

        Assert.True(store.TryGetMember(2, out _)); // the rebuild's snapshot has it
        Assert.True(store.TryGetMember(4, out _)); // the event after the rebuild is newer
        Assert.False(store.MembersComplete); // the rebuild was partial
    }

    [Fact]
    public void A_member_event_between_snapshot_and_commit_cancels_the_answer()
    {
        using JsonDocument guild = Parse(Guild());
        HostedGuildStore store = new(GuildId);
        Assert.True(store.Build(guild.RootElement));

        Assert.True(store.TrySnapshotMembers(out MemberBlock[] blocks, out long version));
        Assert.Equal(3, blocks.Sum(block => block.Count));

        store.MemberRemoved(2);
        Assert.False(store.TryCommitMembers(version, () => true));

        // The next snapshot has the removal and can be committed
        Assert.True(store.TrySnapshotMembers(out blocks, out version));
        Assert.Equal(2, blocks.Sum(block => block.Count));
        Assert.True(store.TryCommitMembers(version, () => true));
    }

    [Fact]
    public void An_unavailable_delete_marks_the_store_and_a_create_clears_it()
    {
        HostedGuildStore store = new(GuildId);
        using (JsonDocument guild = Parse(Guild()))
            Assert.True(store.Build(guild.RootElement));
        Assert.False(store.Snapshot().Unavailable);

        store.MarkUnavailable();
        Assert.True(store.Snapshot().Unavailable);
        Assert.False(store.TrySnapshotMembers(out _, out _));

        using (JsonDocument guild = Parse(Guild()))
            Assert.True(store.Build(guild.RootElement));
        Assert.False(store.Snapshot().Unavailable);
    }

    [Fact]
    public void A_paged_read_builds_blocks_and_applies_the_overlay()
    {
        HostedGuildStore store = new(GuildId);
        using (JsonDocument guild = Parse(Guild(memberCount: 5_000, listed: 1)))
            Assert.True(store.Build(guild.RootElement));
        Assert.True(store.TryBeginMemberRead());

        List<(ulong Id, byte[] Member)> page =
        [
            (1UL, Encoding.UTF8.GetBytes(MemberJson(1, "bot", bot: true))),
            (2UL, Encoding.UTF8.GetBytes(MemberJson(2, "alice")))
        ];
        Assert.True(store.AppendMemberReadPage(page));
        store.MemberRemoved(2); // an event while the read was running
        store.CompleteMemberReadPages();

        Assert.True(store.MembersComplete);
        Assert.True(store.TryGetMember(1, out _));
        Assert.False(store.TryGetMember(2, out _));
    }

    [Fact]
    public void A_member_block_splits_past_a_thousand_rows()
    {
        using JsonDocument guild = Parse(Guild(memberCount: 1_000, listed: 1_000));
        HostedGuildStore store = new(GuildId);
        Assert.True(store.Build(guild.RootElement));
        Assert.Single(store.Snapshot().Members);

        Apply(store, "GUILD_MEMBER_ADD",
            """{"guild_id":"10","user":{"id":"1001","username":"dave"},"roles":[],"joined_at":"2024-01-04T00:00:00.000000+00:00"}""");

        GuildSnapshot snapshot = store.Snapshot();
        Assert.Equal(2, snapshot.Members.Length);
        Assert.Equal(500, snapshot.Members[0].Count);
        Assert.Equal(501, snapshot.Members[1].Count);
        Assert.True(snapshot.Members[0].LastId < snapshot.Members[1].FirstId);
        Assert.True(store.TryGetMember(1001, out _));
        Assert.True(store.TryGetMember(500, out _));
    }

    [Fact]
    public void A_guild_update_null_clears_the_field()
    {
        using JsonDocument guild = Parse("""
            {"id":"10","name":"Test","icon":"abc","banner":"def","member_count":1,
             "members":[{"user":{"id":"1","username":"bot"},"roles":[],"joined_at":"2024-01-01T00:00:00.000000+00:00"}]}
            """);
        HostedGuildStore store = new(GuildId);
        Assert.True(store.Build(guild.RootElement));

        Apply(store, "GUILD_UPDATE", """{"id":"10","icon":null,"banner":null}""");

        using JsonDocument info = Object(store.Snapshot().Info!);
        Assert.False(info.RootElement.TryGetProperty("icon", out _));
        Assert.False(info.RootElement.TryGetProperty("banner", out _));
        Assert.Equal("Test", info.RootElement.GetProperty("name").GetString()); // other fields stay
    }

    [Fact]
    public void A_complete_guild_create_during_a_read_applies_the_overlay_before_answering()
    {
        HostedGuildStore store = new(GuildId);
        using (JsonDocument partial = Parse(Guild(memberCount: 5_000, listed: 3)))
            Assert.True(store.Build(partial.RootElement));
        Assert.True(store.TryBeginMemberRead());

        // The fresh snapshot is current; the removal after it is newer than the blocks and waits in the overlay
        using (JsonDocument fresh = Parse(Guild()))
            Assert.True(store.Build(fresh.RootElement));
        using (JsonDocument removed = Parse("""{"guild_id":"10","user":{"id":"2","username":"alice"}}"""))
            store.Apply("GUILD_MEMBER_REMOVE", removed.RootElement);

        int answered = -1;
        Assert.True(store.TryAnswerMembers(blocks =>
        {
            answered = blocks.Sum(block => block.Count);
            return true;
        }));
        Assert.Equal(2, answered); // the overlay's removal is in the answer
        Assert.False(store.TryGetMember(2, out _)); // and was applied to the blocks

        // The older read finishing must not put the removed member back
        store.CompleteMemberRead([(1UL, Encoding.UTF8.GetBytes(MemberJson(1, "bot", bot: true))),
            (2UL, Encoding.UTF8.GetBytes(MemberJson(2, "alice"))),
            (3UL, Encoding.UTF8.GetBytes(MemberJson(3, "user3")))]);
        Assert.False(store.TryGetMember(2, out _));
        Assert.True(store.MembersComplete);
    }
}
