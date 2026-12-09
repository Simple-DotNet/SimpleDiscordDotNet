using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>GUILD_CREATE carries only part of a large server's members; the cache must not lose the rest.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class GuildCreateMemberMergeTests
{
    [Fact]
    public void A_partial_list_merges_and_a_complete_one_replaces()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithAutoLoadFullGuildData(false).Build();

        bot.OnGuildCreate(null, Create(3, 1, 2, 3));
        Assert.Equal(3, bot.CacheForTests.GetLiveMembers(9)!.Count);

        // Discord lists only some members of a large server: the cache keeps what it has
        bot.OnGuildCreate(null, Create(3, 1));
        Assert.Equal(3, bot.CacheForTests.GetLiveMembers(9)!.Count);

        // A member the partial list does include is brought up to date; the ones it doesn't list stay
        bot.OnGuildCreate(null, Create(3, 1) with
        {
            Members = [new DiscordMember { User = new DiscordUser { Id = 1, Username = "renamed" } }]
        });
        Assert.Equal(3, bot.CacheForTests.GetLiveMembers(9)!.Count);
        Assert.Equal("renamed", bot.CacheForTests.GetLiveMembers(9)!.Single(member => member.User.Id == 1).User.Username);

        // A complete list replaces, so a member who left while the bot was away is gone
        bot.OnGuildCreate(null, Create(2, 1, 2));
        Assert.Equal(2, bot.CacheForTests.GetLiveMembers(9)!.Count);
    }

    private static GuildCreateEvent Create(int memberCount, params ulong[] ids) => new()
    {
        Guild = new DiscordGuild { Id = 9, Name = "Nine", Member_Count = memberCount },
        Members = ids.Select(id => new DiscordMember { User = new DiscordUser { Id = id, Username = "u" + id } }).ToArray(),
        Channels = [],
        Threads = [],
    };
}
