using System.Collections.Concurrent;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Sharding;
using Xunit;

namespace SimpleDiscordNet.Tests;

public static class OwnerEventHandlers
{
    public static readonly ConcurrentQueue<(DiscordBot Bot, string What)> Seen = new();

    [OnShardConnected]
    public static void Connected(DiscordBot bot, ShardConnectionEvent e) => Seen.Enqueue((bot, $"connected:{e.ShardId}"));

    [OnRawEvent("MESSAGE_CREATE")]
    public static Task MessageAsync(DiscordBot bot, RawGatewayEvent e)
    {
        Seen.Enqueue((bot, "raw:" + e.Name));
        return Task.CompletedTask;
    }
}

/// <summary>Owner-only attributes run only for the app's own or trusted assemblies, on the bot's own events.</summary>
public sealed class OwnerEventTests
{
    private static RawGatewayEvent Raw(string name) => new() { Name = name, Data = JsonDocument.Parse("{}").RootElement.Clone(), ShardId = 0 };

    [Fact]
    public void Handlers_from_an_assembly_that_is_not_the_apps_own_are_never_connected()
    {
        // Under the test runner the entry assembly is the runner, so this test assembly isn't the owner
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();

        Assert.False(bot.IsOwnerAssembly(typeof(OwnerEventTests).Assembly));
        Assert.Null(bot.ShardConnectedHandlers);
        Assert.False(bot.WantsOwnerRaw("MESSAGE_CREATE"));
    }

    [Fact]
    public async Task A_trusted_assembly_gets_its_bots_shard_events()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(typeof(OwnerEventTests).Assembly).Build();

        bot.RaiseShardConnected(3);

        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!OwnerEventHandlers.Seen.Contains((bot, "connected:3")) && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.Contains((bot, "connected:3"), OwnerEventHandlers.Seen);
    }

    [Fact]
    public async Task Raw_handlers_run_only_for_their_event_name()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").TrustAssembly(typeof(OwnerEventTests).Assembly).Build();

        Assert.True(bot.WantsOwnerRaw("MESSAGE_CREATE"));
        Assert.False(bot.WantsOwnerRaw("GUILD_CREATE")); // no copy is made for events nobody handles

        await bot.RunOwnerRawAsync(Raw("GUILD_CREATE"));
        await bot.RunOwnerRawAsync(Raw("MESSAGE_CREATE"));

        Assert.Equal(["raw:MESSAGE_CREATE"], OwnerEventHandlers.Seen.Where(s => s.Bot == bot).Select(s => s.What));
    }
}
