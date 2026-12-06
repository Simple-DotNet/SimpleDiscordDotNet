using System.Reflection;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Models.Requests;
using SimpleDiscordNet.Rest;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>The changes made when the stage-1 fixes were put together: route tokens, builder checks.</summary>
public sealed class Stage1MergeFixTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    [Theory]
    [InlineData("aW50ZXJhY3Rpb246OjEyMzQ1Njc4OTA.abc-_XYZ")]
    [InlineData("t")]
    public void A_token_that_is_one_route_segment_is_accepted(string token)
        => Assert.Equal(token, RestRoute.CheckToken(token));

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../../channels/1/messages")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a?b")]
    [InlineData("a#b")]
    [InlineData("a%2Fb")]
    [InlineData("a b")]
    [InlineData("a\nb")]
    [InlineData("a\u007fb")]
    public void A_token_that_would_change_the_route_is_refused(string token)
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() => RestRoute.CheckToken(token));
        Assert.Equal("token", refused.ParamName);
    }

    // The payloads are types the library serialises, so the call gets as far as its route; and the refusal is checked by
    // its parameter name: without the token check the dot-segment check of every call would refuse the route too, but as "route"

    [Fact]
    public async Task An_interaction_callback_with_a_token_that_leaves_its_segment_is_not_sent()
    {
        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(() =>
            _rest.Rest.PostInteractionCallbackAsync("123", "../../channels/1/messages", new InteractionResponse { type = 4 }, CancellationToken.None));
        Assert.Equal("token", refused.ParamName);
        Assert.Empty(_rest.Handler.Requests);
    }

    [Fact]
    public async Task A_webhook_message_edit_with_a_token_that_leaves_its_segment_is_not_sent()
    {
        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(() =>
            _rest.Rest.PatchWebhookMessageAsync<DiscordMessage>("123", "x/../../y", "456", new WebhookMessageRequest { content = "hi" }, CancellationToken.None));
        Assert.Equal("webhookToken", refused.ParamName); // CheckToken names the argument it was given
        Assert.Empty(_rest.Handler.Requests);
    }

    [Theory]
    [InlineData("coordinator")]
    [InlineData("Coordinator")]
    [InlineData("has space")]
    [InlineData("")]
    public void The_builder_refuses_a_worker_ID_the_cluster_would_refuse(string workerId)
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() =>
            DiscordBot.NewBuilder().WithToken("x").WithDistributedWorker("http://127.0.0.1:1/", "http://127.0.0.1:2/", workerId));
        Assert.Equal("workerId", refused.ParamName);
    }

    private static object? BuilderField(DiscordBot.Builder builder, string name)
        => typeof(DiscordBot.Builder).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(builder);

    [Fact]
    public void The_builder_takes_a_plain_worker_ID_or_none()
    {
        DiscordBot.Builder named = DiscordBot.NewBuilder().WithToken("x").WithDistributedWorker("http://127.0.0.1:1/", "http://127.0.0.1:2/", "worker-1");
        DiscordBot.Builder unnamed = DiscordBot.NewBuilder().WithToken("x").WithDistributedWorker("http://127.0.0.1:1/", "http://127.0.0.1:2/");

        Assert.Equal("worker-1", BuilderField(named, "_workerId"));
        // Without one, the machine name and the listen port: the same ID after a restart, which the cluster accepts
        string generated = Assert.IsType<string>(BuilderField(unnamed, "_workerId"));
        Assert.Equal(SimpleDiscordNet.Sharding.ClusterId.DefaultWorkerId("http://127.0.0.1:2/"), generated);
        Assert.EndsWith("-2", generated, StringComparison.Ordinal);
        Assert.True(SimpleDiscordNet.Sharding.ClusterId.IsValidId(generated));
        DiscordBot.Builder again = DiscordBot.NewBuilder().WithToken("x").WithDistributedWorker("http://127.0.0.1:1/", "http://127.0.0.1:2/");
        Assert.Equal(generated, BuilderField(again, "_workerId"));
    }

    [Fact]
    public void A_negative_minimum_cluster_size_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.NewBuilder().WithMinimumClusterSize(-1));
        DiscordBot.Builder builder = DiscordBot.NewBuilder().WithMinimumClusterSize(0).WithMinimumClusterSize(4);
        Assert.Equal(4, BuilderField(builder, "_minimumClusterSize"));
    }
}

/// <summary>An interaction's channel comes from the bot that received it. Touches DiscordContext's statics.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class Stage1MergeContextFixTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    [Fact]
    public void An_interactions_channel_comes_from_the_receiving_bots_cache_not_the_process_wide_one()
    {
        using DiscordBot receiving = DiscordBot.NewBuilder().WithToken("x").Build();
        using DiscordBot other = DiscordBot.NewBuilder().WithToken("y").Build();
        receiving.CacheForTests.UpsertGuild(new DiscordGuild { Id = 3, Name = "s" });
        receiving.CacheForTests.UpsertChannel(3, new DiscordChannel { Id = 4, Name = "general", Type = 0 });
        // The other bot is the one DiscordContext answers for, as when it started last
        DiscordContext.SetProvider(other, null, other.CacheForTests);
        try
        {
            InteractionCreateEvent click = new()
            {
                Id = "900",
                Token = "t",
                ApplicationId = "2",
                GuildId = "3",
                ChannelId = "4",
                Type = InteractionType.MessageComponent,
                Author = new Author { Id = 55, Username = "sam" },
                Component = new MessageComponentData { CustomId = "c", ComponentType = 2 }
            };

            InteractionContext ctx = new(_rest.Rest, receiving.WithShardLookup(click));

            Assert.Null(DiscordContext.GetChannel(4)); // the process-wide lookup doesn't have it
            Assert.Equal("general", ctx.Channel?.Name);
        }
        finally
        {
            DiscordContext.ClearProvider(other);
        }
    }
}
