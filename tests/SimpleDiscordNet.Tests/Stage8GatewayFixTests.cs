using System.Reflection;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Fixes from the 2026-12-06 round-7 stage-1 review of the gateway events.</summary>
public sealed class Stage8GatewayFixTests : IDisposable
{
    private readonly GatewayClient _gateway = new("token", DiscordIntents.Guilds, Json.Options, useProxy: false);
    private readonly List<Exception> _errors = [];

    public Stage8GatewayFixTests() => _gateway.Error += (_, ex) => _errors.Add(ex);

    public void Dispose() => _gateway.Dispose();

    // ----- G-1: a GUILD_CREATE that holds only an unavailable guild object is not a parse error -----

    [Fact]
    public void A_guild_create_for_an_unavailable_guild_raises_no_error_and_no_GuildCreate()
    {
        int created = 0;
        _gateway.GuildCreate += (_, _) => created++;

        _gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"5","unavailable":true}"""));

        Assert.Empty(_errors.Select(e => e.GetType().Name + ": " + e.Message));
        Assert.Equal(0, created);
        // The guild is still known to the shard, as the outage does not mean the bot left
        Assert.Equal([5UL], _gateway.GetGuildIds());
    }

    [Fact]
    public void The_full_guild_create_that_follows_the_outage_is_raised()
    {
        GuildCreateEvent? got = null;
        _gateway.GuildCreate += (_, e) => got = e;

        _gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"5","unavailable":true}"""));
        _gateway.HandleDispatch("GUILD_CREATE", Json.Parse("""{"id":"5","name":"five","unavailable":false}"""));

        Assert.Empty(_errors);
        Assert.Equal("five", got!.Guild.Name);
        Assert.Equal([5UL], _gateway.GetGuildIds());
    }

    // ----- G-3: a bot's own gateway raises the static DiscordEvents -----

    [Collection(nameof(StaticEventsCollection))]
    public sealed class BotLevelEventTests
    {
        private static GatewayClient GatewayOf(DiscordBot bot)
            => (GatewayClient)typeof(DiscordBot).GetField("_gateway", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bot)!;

        [Fact]
        public void A_reaction_remove_all_reaches_DiscordEvents_ReactionsCleared()
        {
            using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
            List<MessageEvent> got = [];
            List<Exception> errors = [];
            EventHandler<MessageEvent> handler = (_, e) => got.Add(e);
            EventHandler<Exception> onError = (_, e) => errors.Add(e);
            DiscordEvents.ReactionsCleared += handler;
            DiscordEvents.Error += onError;
            try
            {
                GatewayOf(bot).HandleDispatch("MESSAGE_REACTION_REMOVE_ALL", Json.Parse("""{"channel_id":"4","message_id":"5","guild_id":"3"}"""));
            }
            finally
            {
                DiscordEvents.ReactionsCleared -= handler;
                DiscordEvents.Error -= onError;
            }

            Assert.Empty(errors.Select(e => e.GetType().Name + ": " + e.Message));
            MessageEvent only = Assert.Single(got);
            Assert.Equal(5UL, only.MessageId);
            Assert.Equal(4UL, only.ChannelId);
            Assert.Equal(3UL, only.GuildId);
        }

        [Fact]
        public void An_auto_moderation_action_execution_and_a_rule_event_reach_DiscordEvents()
        {
            using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build();
            List<AutoModerationActionExecutionEvent> executions = [];
            List<AutoModerationRuleCreatedEvent> rules = [];
            List<Exception> errors = [];
            EventHandler<AutoModerationActionExecutionEvent> onExecution = (_, e) => executions.Add(e);
            EventHandler<AutoModerationRuleCreatedEvent> onRule = (_, e) => rules.Add(e);
            EventHandler<Exception> onError = (_, e) => errors.Add(e);
            DiscordEvents.AutoModerationActionExecution += onExecution;
            DiscordEvents.AutoModerationRuleCreated += onRule;
            DiscordEvents.Error += onError;
            try
            {
                GatewayClient gateway = GatewayOf(bot);
                gateway.HandleDispatch("AUTO_MODERATION_ACTION_EXECUTION", Json.Parse(
                    """{"guild_id":"3","action":{"type":1},"rule_id":"7","rule_trigger_type":1,"user_id":"9","content":"x"}"""));
                gateway.HandleDispatch("AUTO_MODERATION_RULE_CREATE", Json.Parse("""{"id":"7","guild_id":"3","name":"r","creator_id":"1","event_type":1,"trigger_type":3,"enabled":true}"""));
            }
            finally
            {
                DiscordEvents.AutoModerationActionExecution -= onExecution;
                DiscordEvents.AutoModerationRuleCreated -= onRule;
                DiscordEvents.Error -= onError;
            }

            Assert.Empty(errors.Select(e => e.GetType().Name + ": " + e.Message));
            AutoModerationActionExecutionEvent execution = Assert.Single(executions);
            Assert.Equal(7UL, execution.RuleId);
            Assert.Equal(1, execution.Action!.Type);
            AutoModerationRuleCreatedEvent rule = Assert.Single(rules);
            Assert.Equal("r", rule.Rule!.Name);
        }
    }
}
