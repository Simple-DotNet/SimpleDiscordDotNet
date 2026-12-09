using System.Text.Json;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Serialization;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>The client's fast path over a host's columnar member block, and its JSON fallback.</summary>
public sealed class MemberChunkCodecTests
{
    private static byte[] Block(string membersJson)
    {
        using JsonDocument document = JsonDocument.Parse(membersJson);
        return ColumnarJson.Encode(document.RootElement);
    }

    private static readonly DiscordGuild Guild = new() { Id = 10, Name = "Mine" };

    [Fact]
    public void Every_member_field_is_mapped()
    {
        const string json = """
            [{"user":{"id":"101","username":"alice","discriminator":"0","global_name":"Alice",
                     "avatar":"0123456789abcdef0123456789abcdef","bot":false,"system":false,
                     "banner":"fedcba9876543210fedcba9876543210","accent_color":5,"public_flags":7},
              "nick":"ally","roles":["201","202"],"joined_at":"2024-01-02T03:04:05.123456+00:00",
              "premium_since":"2024-02-03T04:05:06.000000+00:00","deaf":true,"mute":false,"flags":3,
              "pending":true,"permissions":"12345",
              "communication_disabled_until":"2024-03-04T05:06:07.000000+00:00",
              "avatar":"abcdef0123456789abcdef0123456789"}]
            """;

        DiscordMember[]? members = MemberChunkCodec.TryDecode(Block(json), Guild);
        Assert.NotNull(members);
        DiscordMember member = Assert.Single(members!);

        Assert.Equal(101UL, member.User.Id);
        Assert.Equal("alice", member.User.Username);
        Assert.Equal((ushort)0, member.User.Discriminator);
        Assert.Equal("Alice", member.User.Global_Name);
        Assert.Equal("0123456789abcdef0123456789abcdef", member.User.Avatar);
        Assert.False(member.User.Bot);
        Assert.False(member.User.System);
        Assert.Equal("fedcba9876543210fedcba9876543210", member.User.Banner);
        Assert.Equal(5, member.User.Accent_Color!.Value);
        Assert.Equal(7, member.User.Public_Flags!.Value);

        Assert.Equal("ally", member.Nick);
        Assert.Equal(new ulong[] { 201, 202 }, member.Roles);
        Assert.Equal("2024-01-02T03:04:05.123456+00:00", member.Joined_At);
        Assert.Equal("2024-02-03T04:05:06.000000+00:00", member.Premium_Since);
        Assert.True(member.Deaf);
        Assert.False(member.Mute);
        Assert.Equal(3, member.Flags!.Value);
        Assert.True(member.Pending);
        Assert.Equal(12345UL, member.Permissions);
        Assert.Equal("2024-03-04T05:06:07.000000+00:00", member.Communication_Disabled_Until);
        Assert.Equal("abcdef0123456789abcdef0123456789", member.Avatar);
        Assert.Same(Guild, member.Guild);
    }

    [Fact]
    public void A_block_the_fast_path_cannot_read_falls_back_to_json()
    {
        byte[] block = Block("""[{"user":{"id":"1","username":"u","bot":false,"system":false},"roles":["1",2]}]""");
        Assert.Null(MemberChunkCodec.TryDecode(block, Guild));

        DiscordMember[]? members = MemberChunkCodec.DecodeFallback(block, Guild);
        Assert.NotNull(members);
        DiscordMember member = Assert.Single(members!);
        Assert.Equal(1UL, member.User.Id);
        Assert.False(member.User.Bot); // the fast path and the JSON path agree on an explicit false
        Assert.False(member.User.System);
        Assert.Equal(new ulong[] { 1, 2 }, member.Roles);
    }

    [Fact]
    public void A_block_without_a_required_field_is_not_read()
    {
        Assert.Null(MemberChunkCodec.TryDecode(Block("""[{"roles":[]}]"""), Guild));
        Assert.Null(MemberChunkCodec.TryDecode(ReadOnlySpan<byte>.Empty, Guild));
    }
}
