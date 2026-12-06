using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Fixes from the 2026-12-06 round-6 stage-1 review of the gateway events and the member requests.</summary>
public sealed class Stage7GatewayFixTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private readonly GatewayClient _gateway = new("token", DiscordIntents.Guilds, Json.Options, useProxy: false);
    private readonly List<Exception> _errors = [];

    public Stage7GatewayFixTests() => _gateway.Error += (_, ex) => _errors.Add(ex);

    public void Dispose() => _gateway.Dispose();

    // ----- G-1: MESSAGE_REACTION_REMOVE_ALL has channel_id, message_id and an optional guild_id, and no id -----

    [Theory]
    [InlineData("""{"channel_id":"4","message_id":"5","guild_id":"3"}""", 3UL)]
    [InlineData("""{"channel_id":"4","message_id":"5"}""", null)] // a direct message has no guild_id
    public void Reaction_remove_all_with_discords_fields_is_raised(string payload, ulong? guildId)
    {
        MessageEvent? got = null;
        _gateway.MessageReactionRemoveAll += (_, e) => got = e;

        _gateway.HandleDispatch("MESSAGE_REACTION_REMOVE_ALL", Json.Parse(payload));

        Assert.Empty(_errors.Select(e => e.GetType().Name + ": " + e.Message));
        Assert.NotNull(got);
        Assert.Equal(5UL, got.MessageId);
        Assert.Equal(4UL, got.ChannelId);
        Assert.Equal(guildId, got.GuildId);
    }

    [Fact]
    public void Message_delete_still_reads_the_messages_id()
    {
        MessageEvent? got = null;
        _gateway.MessageDelete += (_, e) => got = e;

        _gateway.HandleDispatch("MESSAGE_DELETE", Json.Parse("""{"id":"5","channel_id":"4","guild_id":"3"}"""));

        Assert.Empty(_errors);
        Assert.Equal(5UL, got!.MessageId);
    }

    // ----- G-2 and G-3: AutoMod events -----

    [Fact]
    public void An_action_execution_without_a_channel_is_raised_with_every_field_discord_sent()
    {
        AutoModerationActionExecutionEvent? got = null;
        _gateway.AutoModerationActionExecution += (_, e) => got = e;

        _gateway.HandleDispatch("AUTO_MODERATION_ACTION_EXECUTION", Json.Parse(
            """{"guild_id":"3","action":{"type":3,"metadata":{"duration_seconds":600}},"rule_id":"7","rule_trigger_type":6,"user_id":"9","content":"","matched_keyword":"bad","matched_content":null}"""));

        Assert.Empty(_errors.Select(e => e.GetType().Name + ": " + e.Message));
        Assert.NotNull(got);
        Assert.Null(got.ChannelId);
        Assert.Null(got.MessageId);
        Assert.Equal(3UL, got.GuildId);
        Assert.Equal(7UL, got.RuleId);
        Assert.Equal(9UL, got.UserId);
        Assert.Equal(6, got.RuleTriggerType);
        Assert.Equal("bad", got.MatchedKeyword);
        Assert.Null(got.MatchedContent);
        Assert.Equal("", got.Content);
        Assert.Equal(3, got.Action!.Type);
        Assert.Equal(600, got.Action.DurationSeconds);
        Assert.Null(got.Action.ChannelId);
    }

    [Fact]
    public void An_action_execution_with_a_channel_message_and_alert_carries_them()
    {
        AutoModerationActionExecutionEvent? got = null;
        _gateway.AutoModerationActionExecution += (_, e) => got = e;

        _gateway.HandleDispatch("AUTO_MODERATION_ACTION_EXECUTION", Json.Parse(
            """{"guild_id":"3","action":{"type":2,"metadata":{"channel_id":"44"}},"rule_id":"7","rule_trigger_type":1,"user_id":"9","channel_id":"4","message_id":"5","alert_system_message_id":"6","content":"hi bad","matched_keyword":"bad","matched_content":"bad"}"""));

        Assert.Empty(_errors);
        Assert.Equal(4UL, got!.ChannelId);
        Assert.Equal(5UL, got.MessageId);
        Assert.Equal(6UL, got.AlertSystemMessageId);
        Assert.Equal("hi bad", got.Content);
        Assert.Equal("bad", got.MatchedContent);
        Assert.Equal(2, got.Action!.Type);
        Assert.Equal(44UL, got.Action.ChannelId);
    }

    [Fact]
    public void An_action_execution_without_an_action_is_still_raised()
    {
        AutoModerationActionExecutionEvent? got = null;
        _gateway.AutoModerationActionExecution += (_, e) => got = e;

        _gateway.HandleDispatch("AUTO_MODERATION_ACTION_EXECUTION", Json.Parse("""{"guild_id":"3","rule_id":"7","user_id":"9"}"""));

        Assert.Empty(_errors);
        Assert.Null(got!.Action);
    }

    private const string Rule = """{"id":"7","guild_id":"3","name":"No spam","creator_id":"1","event_type":1,"trigger_type":3,"enabled":true,"exempt_roles":["11"],"exempt_channels":["12"],"actions":[{"type":1}]}""";

    [Fact]
    public void The_rule_events_carry_the_rule()
    {
        AutoModerationRuleCreatedEvent? created = null;
        AutoModerationRuleUpdatedEvent? updated = null;
        AutoModerationRuleDeletedEvent? deleted = null;
        _gateway.AutoModerationRuleCreated += (_, e) => created = e;
        _gateway.AutoModerationRuleUpdated += (_, e) => updated = e;
        _gateway.AutoModerationRuleDeleted += (_, e) => deleted = e;

        _gateway.HandleDispatch("AUTO_MODERATION_RULE_CREATE", Json.Parse(Rule));
        _gateway.HandleDispatch("AUTO_MODERATION_RULE_UPDATE", Json.Parse(Rule));
        _gateway.HandleDispatch("AUTO_MODERATION_RULE_DELETE", Json.Parse(Rule));

        Assert.Empty(_errors.Select(e => e.GetType().Name + ": " + e.Message));
        foreach ((ulong guild, ulong ruleId, DiscordAutoModerationRule? rule) in new[]
        {
            (created!.GuildId, created.RuleId, created.Rule), (updated!.GuildId, updated.RuleId, updated.Rule), (deleted!.GuildId, deleted.RuleId, deleted.Rule)
        })
        {
            Assert.Equal(3UL, guild);
            Assert.Equal(7UL, ruleId);
            Assert.NotNull(rule);
            Assert.Equal("No spam", rule.Name);
            Assert.Equal("1", rule.Creator_Id);
            Assert.Equal(3, rule.Trigger_Type);
            Assert.Equal(true, rule.Enabled);
            Assert.Equal(["11"], rule.Exempt_Roles!);
            Assert.Equal(["12"], rule.Exempt_Channels!);
        }
    }

    [Fact]
    public void A_rule_event_whose_rule_cannot_be_read_is_still_raised_without_it()
    {
        AutoModerationRuleCreatedEvent? created = null;
        _gateway.AutoModerationRuleCreated += (_, e) => created = e;

        // No name and no creator: not a rule the library can hold, but the IDs are there
        _gateway.HandleDispatch("AUTO_MODERATION_RULE_CREATE", Json.Parse("""{"id":"7","guild_id":"3"}"""));

        Assert.Empty(_errors);
        Assert.Equal(7UL, created!.RuleId);
        Assert.Null(created.Rule);
    }

    // ----- G-4: the library's member request carries a nonce, and only a chunk with it ends the wait -----

    [Fact]
    public void A_members_chunk_carries_the_nonce_of_its_request()
    {
        GuildMembersChunkEvent? with = null, without = null;
        _gateway.GuildMembersChunk += (_, e) => { if (e.ChunkIndex == 0) with = e; else without = e; };

        _gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse($$"""{"guild_id":"9","members":[{{Json.Member}}],"chunk_index":0,"chunk_count":2,"nonce":"sdn-4"}"""));
        _gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse($$"""{"guild_id":"9","members":[{{Json.Member}}],"chunk_index":1,"chunk_count":2}"""));

        Assert.Empty(_errors);
        Assert.Equal("sdn-4", with!.Nonce);
        Assert.Null(without!.Nonce);
    }

    [Fact]
    public async Task A_member_request_with_a_nonce_sends_it_and_one_without_sends_none()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        await gateway.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
        FakeConnection connection = await server.NextConnectionAsync();
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2);
        await connection.ReadyAsync("session-1", server.ResumeUrl);

        await gateway.RequestGuildMembersAsync("5", "sdn-12").WaitAsync(Limit);
        JsonElement withNonce = (await connection.ReceiveOpAsync(8)).GetProperty("d");
        await gateway.RequestGuildMembersAsync("5").WaitAsync(Limit);
        JsonElement withoutNonce = (await connection.ReceiveOpAsync(8)).GetProperty("d");

        Assert.Equal("sdn-12", withNonce.GetProperty("nonce").GetString());
        Assert.Equal("5", withNonce.GetProperty("guild_id").GetString());
        Assert.False(withoutNonce.TryGetProperty("nonce", out _));
    }

    [Fact]
    public void The_nonce_fits_the_32_bytes_discord_allows_for_every_request_number()
    {
        Assert.True(DiscordBot.MemberRequestNonce(int.MaxValue).Length <= 32);
        Assert.NotEqual(DiscordBot.MemberRequestNonce(1), DiscordBot.MemberRequestNonce(11));
    }

    [Collection(nameof(StaticEventsCollection))]
    public sealed class MemberChunkWaitTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

        private static string Chunk(ulong guild, int index, int count, string? nonce)
            => $$"""{"guild_id":"{{guild}}","members":[{{Json.Member}}],"chunk_index":{{index}},"chunk_count":{{count}}{{(nonce is null ? "" : $",\"nonce\":\"{nonce}\"")}}}""";

        private static bool Wait(Func<bool> condition)
        {
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(10);
            return condition();
        }

        private static (DiscordBot Bot, GatewayClient Gateway) NewBot(TimeProvider? clock = null)
        {
            DiscordBot.Builder builder = DiscordBot.NewBuilder().WithToken("x");
            if (clock is not null) builder = builder.WithTimeProvider(clock);
            DiscordBot bot = builder.Build();
            Field<EntityCache>(bot, "_cache").UpsertGuild(new DiscordGuild { Id = 9, Name = "Nine" });
            return (bot, Field<GatewayClient>(bot, "_gateway"));
        }

        [Fact]
        public void Only_the_last_chunk_with_the_libraries_nonce_ends_the_wait_and_raises_GuildReady()
        {
            (DiscordBot bot, GatewayClient gateway) = NewBot();
            using (bot)
            {
                int ready = 0;
                EventHandler<GuildEvent> handler = (_, e) => { if (e.Guild.Id == 9) Interlocked.Increment(ref ready); };
                DiscordEvents.GuildReady += handler;
                try
                {
                    int request = bot.AwaitMemberChunks(9);
                    ConcurrentDictionary<ulong, int> pending = Field<ConcurrentDictionary<ulong, int>>(bot, "_pendingMemberChunks");

                    // The last chunk of somebody else's request for the same server: no nonce (an app's SendRawAsync), and another nonce
                    gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse(Chunk(9, 0, 1, null)));
                    gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse(Chunk(9, 0, 1, "mine")));
                    gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse(Chunk(9, 0, 1, DiscordBot.MemberRequestNonce(request + 1))));
                    Assert.Equal(0, Volatile.Read(ref ready));
                    Assert.True(pending.ContainsKey(9), "A chunk of another request ended the library's wait.");

                    // The library's own request: an earlier chunk of it doesn't end the wait, the last one does
                    gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse(Chunk(9, 0, 2, DiscordBot.MemberRequestNonce(request))));
                    Assert.Equal(0, Volatile.Read(ref ready));
                    gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse(Chunk(9, 1, 2, DiscordBot.MemberRequestNonce(request))));

                    Assert.Equal(1, Volatile.Read(ref ready));
                    Assert.False(pending.ContainsKey(9));
                }
                finally
                {
                    DiscordEvents.GuildReady -= handler;
                }
            }
        }

        [Fact]
        public void The_last_chunk_of_a_replaced_request_does_not_end_the_wait_of_the_newer_one()
        {
            (DiscordBot bot, GatewayClient gateway) = NewBot();
            using (bot)
            {
                int ready = 0;
                EventHandler<GuildEvent> handler = (_, e) => { if (e.Guild.Id == 9) Interlocked.Increment(ref ready); };
                DiscordEvents.GuildReady += handler;
                try
                {
                    int first = bot.AwaitMemberChunks(9);
                    int second = bot.AwaitMemberChunks(9); // a new GUILD_CREATE for the same server

                    gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse(Chunk(9, 0, 1, DiscordBot.MemberRequestNonce(first))));
                    Assert.Equal(0, Volatile.Read(ref ready));

                    gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse(Chunk(9, 0, 1, DiscordBot.MemberRequestNonce(second))));
                    Assert.Equal(1, Volatile.Read(ref ready));
                }
                finally
                {
                    DiscordEvents.GuildReady -= handler;
                }
            }
        }

        [Fact]
        public void The_timeout_still_ends_a_wait_whose_chunks_never_came_with_the_nonce()
        {
            CommandsTestClock clock = new();
            (DiscordBot bot, GatewayClient gateway) = NewBot(clock);
            using (bot)
            {
                int ready = 0;
                EventHandler<GuildEvent> handler = (_, e) => { if (e.Guild.Id == 9) Interlocked.Increment(ref ready); };
                DiscordEvents.GuildReady += handler;
                try
                {
                    int request = bot.AwaitMemberChunks(9);
                    bot.StartMemberChunkTimeout(9, request);
                    Assert.True(Wait(() => clock.ActiveTimers == 1));
                    // Discord ignored the nonce (an invalid one is dropped): the chunk has none
                    gateway.HandleDispatch("GUILD_MEMBERS_CHUNK", Json.Parse(Chunk(9, 0, 1, null)));
                    Assert.Equal(0, Volatile.Read(ref ready));

                    clock.Advance(TimeSpan.FromSeconds(31));

                    Assert.True(Wait(() => Volatile.Read(ref ready) == 1));
                }
                finally
                {
                    DiscordEvents.GuildReady -= handler;
                }
            }
        }

        [Fact]
        public async Task A_member_request_sent_again_after_a_gateway_rate_limit_carries_the_nonce_of_the_waiting_request()
        {
            using FakeGateway server = new();
            using GatewayClient sender = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
            await sender.ConnectAsync(CancellationToken.None).WaitAsync(Limit);
            FakeConnection connection = await server.NextConnectionAsync();
            await connection.HelloAsync();
            await connection.ReceiveOpAsync(2);
            await connection.ReadyAsync("session-1", server.ResumeUrl);
            (DiscordBot bot, _) = NewBot();
            using (bot)
            {
                int request = bot.AwaitMemberChunks(9);

                CoreReflection.Call(bot, "OnGatewayRateLimited", sender, new GatewayRateLimitedEvent { Opcode = 8, GuildId = 9, RetryAfter = TimeSpan.Zero });

                JsonElement sent = (await connection.ReceiveOpAsync(8)).GetProperty("d");
                Assert.Equal(DiscordBot.MemberRequestNonce(request), sent.GetProperty("nonce").GetString());
            }
        }

        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    }
}
