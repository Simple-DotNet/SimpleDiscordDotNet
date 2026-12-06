using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Statistics;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class FairShareTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    // The limiter reads the time from the clock, which moves only when a test moves it: a second's slots are refilled
    // only then, however slow the machine. Its one-second timers are real, so the tests run what they do by hand
    // (RunTimersForTests) after moving the clock, and never wait for a real second.

    [Fact]
    public async Task Waiting_calls_go_out_by_priority_and_servers_take_turns()
    {
        ShardingTestClock clock = new();
        using RateLimiter limiter = new(clock);
        limiter.SetGlobalLimitScale(0.04); // 2 a second
        List<RestTicket> granted = [];
        int GrantedCount() { lock (granted) return granted.Count; }
        limiter.Granted = t => { lock (granted) granted.Add(t); };

        // Use up this second's 2 slots, so every call below waits
        using (await limiter.AcquireAsync(HttpMethod.Get, "/guilds/1", new RestTicket(1, RestPriority.Normal), Ct)) { }
        using (await limiter.AcquireAsync(HttpMethod.Get, "/guilds/1", new RestTicket(1, RestPriority.Normal), Ct)) { }

        RestTicket[] order =
        [
            new(10, RestPriority.Normal), new(10, RestPriority.Normal), new(10, RestPriority.Normal),
            new(20, RestPriority.Normal), new(30, RestPriority.Low), new(40, RestPriority.High),
        ];
        Task[] calls = order.Select((t, i) => limiter.AcquireAsync(HttpMethod.Get, $"/guilds/{t.GuildId}/x{i}", t, Ct).AsTask()).ToArray();
        await Cluster.WaitUntilAsync(() => limiter.GlobalWaiting == order.Length, TimeSpan.FromSeconds(10), () => $"{limiter.GlobalWaiting} waiting");
        Assert.Equal(0, GrantedCount()); // the clock hasn't moved, so this second's slots are still used up

        // Three seconds, two slots each
        for (int second = 1; second <= 3; second++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            limiter.RunTimersForTests(); // the one-second timers are run by hand, not waited for
            int expected = second * 2;
            await Cluster.WaitUntilAsync(() => GrantedCount() >= expected, TimeSpan.FromSeconds(10), () => $"{GrantedCount()} granted after second {second}");
            Assert.Equal(expected, GrantedCount()); // no more than the second's slots
        }
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(new ulong[] { 40, 10, 20, 10, 10, 30 }, granted.Select(t => t.GuildId));
    }

    [Fact]
    public async Task A_cancelled_wait_ends_at_once_and_gives_up_its_slot()
    {
        ShardingTestClock clock = new();
        using RateLimiter limiter = new(clock);
        limiter.SetGlobalLimitScale(0.02); // 1 a second
        using (await limiter.AcquireAsync(HttpMethod.Get, "/guilds/1", new RestTicket(1, RestPriority.Normal), Ct)) { }

        using CancellationTokenSource cancel = new();
        Task waiting = limiter.AcquireAsync(HttpMethod.Get, "/guilds/2", new RestTicket(2, RestPriority.Normal), cancel.Token).AsTask();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, limiter.GlobalWaiting); // out of the queue at once, not when a slot is next handed out

        // The cancelled call doesn't use the next second's only slot: a new call gets it, with no further second
        Task next = limiter.AcquireAsync(HttpMethod.Get, "/guilds/3", new RestTicket(3, RestPriority.Normal), Ct).AsTask();
        clock.Advance(TimeSpan.FromSeconds(1));
        limiter.RunTimersForTests(); // the one-second timers are run by hand, not waited for
        await next.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, limiter.GlobalWaiting);
    }
}

public sealed class TrafficRuleTests : IDisposable
{
    private readonly RateLimiter _limiter = new();
    private readonly TrafficControl _traffic;
    private ITrafficPolicy Policy => _traffic;

    // Server 7 owns channel 5 too, so a server rule and a channel rule can both apply to one call
    public TrafficRuleTests() => _traffic = new TrafficControl(_limiter, route => route.StartsWith("/guilds/7") || route.StartsWith("/channels/5/") ? 7UL : 0UL, null);

    public void Dispose() => _limiter.Dispose();

    [Fact]
    public async Task Calls_are_Normal_by_default_command_replies_High_and_a_scope_sets_its_own()
    {
        Assert.Equal(RestPriority.Normal, (await Policy.AdmitAsync("/guilds/7/roles", default)).Priority);
        Assert.Equal(RestPriority.High, (await Policy.AdmitAsync("/interactions/1/abc/callback", default)).Priority);
        using (_traffic.UsePriority(RestPriority.Low))
            Assert.Equal(RestPriority.Low, (await Policy.AdmitAsync("/guilds/7/roles", default)).Priority);
        Assert.Equal(7UL, (await Policy.AdmitAsync("/guilds/7/roles", default)).GuildId);
    }

    [Fact]
    public async Task A_channel_rule_wins_over_its_servers()
    {
        _traffic.SetServerRule(7, new TrafficRule { Priority = RestPriority.Low });
        _traffic.SetChannelRule(5, new TrafficRule { Priority = RestPriority.High });

        Assert.Equal(RestPriority.Low, (await Policy.AdmitAsync("/guilds/7/roles", default)).Priority);
        RestTicket inChannel = await Policy.AdmitAsync("/channels/5/messages", default);
        Assert.Equal(7UL, inChannel.GuildId); // the channel's server rule (Low) applies to this call as well
        Assert.Equal(RestPriority.High, inChannel.Priority);

        // Control: without the channel's rule, the same route takes its server's rule, so the High above is the channel's own
        _traffic.RemoveChannelRule(5);
        Assert.Equal(RestPriority.Low, (await Policy.AdmitAsync("/channels/5/messages", default)).Priority);
    }

    [Fact]
    public async Task A_full_cap_drops_or_waits_as_its_rule_says()
    {
        _traffic.SetChannelRule(5, new TrafficRule { CallsPerMinute = 2, AtCap = AtCapAction.Drop });
        _traffic.SetChannelRule(6, new TrafficRule { CallsPerMinute = 1 });

        await Policy.AdmitAsync("/channels/5/messages", default);
        await Policy.AdmitAsync("/channels/5/messages", default);
        await Assert.ThrowsAsync<RestCallDroppedException>(async () => await Policy.AdmitAsync("/channels/5/messages", default));

        await Policy.AdmitAsync("/channels/6/messages", default);
        using CancellationTokenSource cancel = new();
        ValueTask<RestTicket> waiting = Policy.AdmitAsync("/channels/6/messages", cancel.Token);
        Assert.False(waiting.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
    }

    [Fact]
    public void Bad_settings_and_rules_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _traffic.SetServerRule(1, new TrafficRule { CallsPerMinute = 0 }));
        Assert.Throws<ArgumentException>(() => _traffic.HeavyServers = new HeavyServerSettings { WatchAt = 5, HoldBackAt = 2 });
        Assert.Throws<ArgumentOutOfRangeException>(() => _traffic.HeavyServers = new HeavyServerSettings { SlowModeSeconds = 0 });
    }
}

public sealed class HeavyServerTests : IDisposable
{
    private readonly RateLimiter _limiter = new();
    private readonly List<KeyValuePair<ulong, ServerCounters>> _servers = [];
    private readonly ServerCounters _heavy = new();
    private readonly List<ServerStageChangedEvent> _changes = [];
    private readonly TrafficControl _traffic;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public HeavyServerTests()
    {
        _traffic = new TrafficControl(_limiter, route => route.StartsWith("/guilds/7") ? 7UL : 0UL, new HeavyServerSettings { CalmPeriod = TimeSpan.FromSeconds(30) });
        _traffic.StageChanged += (_, e) => { lock (_changes) _changes.Add(e); };
        _servers.Add(new(7, _heavy));
        // 99 quiet servers that each made one call, so the fair share is 50 / 100 = 0.5 calls a second
        for (ulong id = 100; id < 199; id++)
        {
            ServerCounters quiet = new();
            Interlocked.Increment(ref quiet.RestCalls);
            quiet.Sample(1);
            _servers.Add(new(id, quiet));
        }
    }

    public void Dispose() => _limiter.Dispose();

    private void Second(int calls, int messages = 0, ulong channel = 1)
    {
        Interlocked.Add(ref _heavy.RestCalls, calls);
        for (int i = 0; i < messages; i++) _heavy.CountMessage(channel);
        _heavy.Sample(1);
        _now += TimeSpan.FromSeconds(1);
        _traffic.Evaluate(_servers, 0, _now);
    }

    [Fact]
    public async Task A_server_far_over_its_share_is_watched_then_held_back_and_its_calls_go_last()
    {
        Second(100);
        Assert.Equal(ServerStage.Watched, _traffic.GetStage(7));

        Second(100);
        Assert.Equal(ServerStage.HeldBack, _traffic.GetStage(7));
        Assert.Equal([ServerStage.Watched, ServerStage.HeldBack], _changes.Select(c => c.To));
        Assert.Equal(0.5, _changes[0].FairShare);

        Assert.Equal(RestPriority.Low, (await ((ITrafficPolicy)_traffic).AdmitAsync("/guilds/7/roles", default)).Priority);
    }

    [Fact]
    public void A_calm_server_moves_down_one_stage_per_calm_period()
    {
        Second(100);
        Second(100);
        int seconds = 0;
        // The 10-second rate falls below Watched after about 25 quiet seconds; the stage drops 30 seconds later
        while (_traffic.GetStage(7) == ServerStage.HeldBack && seconds++ < 120) Second(0);
        Assert.Equal(ServerStage.Watched, _traffic.GetStage(7));
        Assert.InRange(seconds, 50, 60);

        seconds = 0;
        while (_traffic.GetStage(7) == ServerStage.Watched && seconds++ < 120) Second(0);
        Assert.Equal(ServerStage.Normal, _traffic.GetStage(7));
        Assert.InRange(seconds, 30, 31);
        Assert.Empty(_traffic.GetHeavyServers());
    }

    [Fact]
    public void An_exempt_server_is_never_held_back_and_AlwaysHeldBack_always_is()
    {
        _traffic.SetServerRule(7, new TrafficRule { Exempt = true });
        Second(100);
        Second(100);
        Assert.Equal(ServerStage.Normal, _traffic.GetStage(7));

        _traffic.SetServerRule(8, new TrafficRule { AlwaysHeldBack = true });
        Assert.Equal(ServerStage.HeldBack, _traffic.GetStage(8));
    }

    [Fact]
    public async Task Slow_mode_is_turned_on_in_the_busiest_channels_and_put_back()
    {
        List<(ulong Channel, int Seconds)> writes = [];
        _traffic.ReadSlowMode = (channel, _) => Task.FromResult<int?>(channel == 2 ? 3 : 0);
        _traffic.WriteSlowMode = (channel, seconds, _) => { lock (writes) writes.Add((channel, seconds)); return Task.CompletedTask; };
        _traffic.HeavyServers = new HeavyServerSettings { SlowModeEnabled = true, SlowModeChannels = 2, SlowModeSeconds = 10, CalmPeriod = TimeSpan.FromSeconds(1) };
        TaskCompletionSource<ServerStageChangedEvent> slowOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _traffic.StageChanged += (_, e) => { if (e.To == ServerStage.SlowMode) slowOn.TrySetResult(e); };

        Second(100);
        Second(100); // held back: channels are counted from here
        for (int i = 0; i < 30; i++) _heavy.CountMessage(2);
        for (int i = 0; i < 5; i++) _heavy.CountMessage(3);
        Second(100, messages: 60, channel: 1); // 95 messages in the second: slow mode

        ServerStageChangedEvent on = await slowOn.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new ulong[] { 1, 2 }, on.SlowModeChannels.Order());
        Assert.Contains((1UL, 10), writes);
        Assert.Contains((2UL, 10), writes);

        await _traffic.RestoreAllAsync();
        Assert.Contains((1UL, 0), writes);
        Assert.Contains((2UL, 3), writes);
    }

    [Fact]
    public void Many_refused_calls_slow_every_call_down_until_they_drop()
    {
        _traffic.Evaluate(_servers, 5000, _now);
        Assert.Equal(25, _limiter.EffectiveGlobalLimit);

        _traffic.Evaluate(_servers, 8000, _now);
        Assert.Equal(10, _limiter.EffectiveGlobalLimit);

        _traffic.Evaluate(_servers, 4500, _now); // between the levels: no change
        Assert.Equal(10, _limiter.EffectiveGlobalLimit);

        _traffic.Evaluate(_servers, 100, _now);
        Assert.Equal(50, _limiter.EffectiveGlobalLimit);
    }
}
