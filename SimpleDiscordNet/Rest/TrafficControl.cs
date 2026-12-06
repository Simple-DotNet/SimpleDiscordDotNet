using System.Collections.Concurrent;
using System.Globalization;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Statistics;

namespace SimpleDiscordNet.Rest;

/// <summary>Who a REST call is for and how urgent it is, for the fair share of Discord's global limit.</summary>
internal readonly record struct RestTicket(ulong GuildId, RestPriority Priority)
{
    public static RestTicket ForRoute(string route) => new(0, RestPriority.Normal);
}

/// <summary>Decides who a REST call is for and how urgent it is, and holds it back at a cap. Called once per call.</summary>
internal interface ITrafficPolicy
{
    ValueTask<RestTicket> AdmitAsync(string route, CancellationToken ct);
}

/// <summary>
/// Controls how the bot's REST calls share Discord's limits: rules per server and channel, priorities,
/// and heavy servers that are held back. Read it from bot.Traffic. Only the program holding the bot can use it.
/// <example>
/// <code>
/// bot.Traffic.SetChannelRule(logChannelId, new TrafficRule { CallsPerMinute = 30, AtCap = AtCapAction.Drop });
/// bot.Traffic.StageChanged += (_, e) => Console.WriteLine(e.Message);
/// using (bot.Traffic.UsePriority(RestPriority.Low)) { await RebuildRolesAsync(); }
/// </code>
/// </example>
/// </summary>
public sealed class TrafficControl : ITrafficPolicy
{
    private static readonly AsyncLocal<RestPriority?> s_priority = new();

    private readonly RateLimiter _limiter;
    private readonly Func<string, ulong> _guildOf;
    private readonly ConcurrentDictionary<ulong, TrafficRule> _serverRules = new();
    private readonly ConcurrentDictionary<ulong, TrafficRule> _channelRules = new();
    private readonly ConcurrentDictionary<(int Kind, ulong Id), CapWindow> _caps = new();
    private readonly ConcurrentDictionary<ulong, StageState> _stages = new();
    private HeavyServerSettings _settings;
    private double _globalScale = 1;

    // Set by the bot: reading and changing a channel's slow mode, and logging
    internal Func<ulong, CancellationToken, Task<int?>>? ReadSlowMode { get; set; }
    internal Func<ulong, int, CancellationToken, Task>? WriteSlowMode { get; set; }
    internal Action<string, Exception?>? Log { get; set; }

    internal TrafficControl(RateLimiter limiter, Func<string, ulong> guildOf, HeavyServerSettings? settings)
    {
        _limiter = limiter;
        _guildOf = guildOf;
        settings ??= new HeavyServerSettings();
        settings.Validate(nameof(settings));
        _settings = settings;
    }

    /// <summary>Raised when a server moves to another stage, with the figures that caused it.</summary>
    public event EventHandler<ServerStageChangedEvent>? StageChanged;

    /// <summary>
    /// When a server counts as heavy, and what is done about it. Change it at any time; the next check, within a second, uses it.
    /// </summary>
    public HeavyServerSettings HeavyServers
    {
        get => Volatile.Read(ref _settings);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            value.Validate(nameof(value));
            Volatile.Write(ref _settings, value);
        }
    }

    /// <summary>Sets the limits and priority for one server's calls, replacing any earlier rule.</summary>
    public void SetServerRule(ulong guildId, TrafficRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Check(rule);
        _serverRules[guildId] = rule;
        _caps.TryRemove((CapServer, guildId), out _);
    }

    /// <summary>Removes a server's rule. Returns false if it had none.</summary>
    public bool RemoveServerRule(ulong guildId)
    {
        _caps.TryRemove((CapServer, guildId), out _);
        return _serverRules.TryRemove(guildId, out _);
    }

    /// <summary>Sets the limits and priority for one channel's calls, replacing any earlier rule. It wins over its server's rule.</summary>
    public void SetChannelRule(ulong channelId, TrafficRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Check(rule);
        _channelRules[channelId] = rule;
        _caps.TryRemove((CapChannel, channelId), out _);
    }

    /// <summary>Removes a channel's rule. Returns false if it had none.</summary>
    public bool RemoveChannelRule(ulong channelId)
    {
        _caps.TryRemove((CapChannel, channelId), out _);
        return _channelRules.TryRemove(channelId, out _);
    }

    /// <summary>The rule for a channel when one is set.</summary>
    public TrafficRule? GetChannelRule(ulong channelId) => _channelRules.TryGetValue(channelId, out TrafficRule? rule) ? rule : null;

    /// <summary>The rule for a server when one is set.</summary>
    public TrafficRule? GetServerRule(ulong guildId) => _serverRules.TryGetValue(guildId, out TrafficRule? rule) ? rule : null;

    /// <summary>The stage a server is in.</summary>
    public ServerStage GetStage(ulong guildId)
    {
        if (_serverRules.TryGetValue(guildId, out TrafficRule? rule) && rule.AlwaysHeldBack) return ServerStage.HeldBack;
        return _stages.TryGetValue(guildId, out StageState? state) ? state.Stage : ServerStage.Normal;
    }

    /// <summary>
    /// The ticket for a gateway send made for a hosted client in a server. The bot's own sends go before it on the
    /// connection, and a held-back server's go after every other server's, as its REST calls get low priority.
    /// </summary>
    internal GatewayTicket ClientGatewayTicket(ulong guildId)
        => new(guildId, guildId != 0 && GetStage(guildId) >= ServerStage.HeldBack ? GatewayPriority.HeldBack : GatewayPriority.Client);

    /// <summary>Every server that isn't Normal, with its stage.</summary>
    public IReadOnlyDictionary<ulong, ServerStage> GetHeavyServers()
        => _stages.Where(s => s.Value.Stage != ServerStage.Normal).ToDictionary(s => s.Key, s => s.Value.Stage);

    /// <summary>
    /// Moves a server back to Normal at once, putting back any slow mode the library turned on. A server already at
    /// Normal is left as it is (no StageChanged). Does nothing once the bot is stopping: stopping puts every slow mode
    /// back itself. A check running at the same moment can't undo the reset: a stage it worked out from the stage
    /// before the reset isn't applied, and the next check starts from Normal.
    /// </summary>
    public void ResetStage(ulong guildId)
    {
        if (Volatile.Read(ref _stopping)) return;
        if (_stages.TryGetValue(guildId, out StageState? state))
            Transition(guildId, state, null, ServerStage.Normal, null, 0, "reset by the program");
    }

    /// <summary>
    /// Gives the REST calls made in this flow of code a priority, until the returned handle is disposed.
    /// Use it in a using statement around background work. A value that isn't one of RestPriority's throws
    /// ArgumentOutOfRangeException.
    /// </summary>
    public IDisposable UsePriority(RestPriority priority)
    {
        CheckPriority(priority, nameof(priority));
        return new PriorityScope(priority);
    }

    internal static void SetFlowPriority(RestPriority priority)
    {
        CheckPriority(priority, nameof(priority));
        s_priority.Value = priority;
    }

    private static void CheckPriority(RestPriority priority, string name)
    {
        if (priority is not (RestPriority.High or RestPriority.Normal or RestPriority.Low))
            throw new ArgumentOutOfRangeException(name, priority, "The priority must be RestPriority.High, Normal or Low.");
    }

    // True in the library's own slow-mode reads and writes, which are part of holding a server back and so
    // don't wait in that server's caps
    private static readonly AsyncLocal<bool> s_ownCall = new();

    private long _applicationId; // the bot's application ID once known, 0 before; read and written with Interlocked

    /// <summary>
    /// The bot's application ID, set by the bot once it knows it (from an interaction or from Discord). Interaction
    /// replies are sent to /webhooks/{application ID}/{interaction token}, so with it they are told apart from other
    /// webhooks' calls. 0 while it isn't known.
    /// </summary>
    internal ulong ApplicationId
    {
        get => (ulong)Interlocked.Read(ref _applicationId);
        set
        {
            Interlocked.Exchange(ref _applicationId, (long)value);
            // The global limit's exemption covers interaction replies only, which the limiter tells apart by the same ID
            _limiter.ApplicationId = value;
        }
    }

    /// <summary>
    /// True for a command reply: an /interactions route, or a webhook route with a token whose webhook is the bot's
    /// application (an interaction's follow-up). Another webhook's route with a token is an ordinary call. While the
    /// application ID isn't known yet, every webhook route with a token counts as a command reply, so no reply is held back.
    /// </summary>
    internal bool IsCommandReply(string route) => RestRoute.IsInteractionRoute(route, ApplicationId);

    ValueTask<RestTicket> ITrafficPolicy.AdmitAsync(string route, CancellationToken ct)
    {
        ulong guildId = _guildOf(route);
        if (IsCommandReply(route))
            return new ValueTask<RestTicket>(new RestTicket(guildId, RestPriority.High));
        if (s_ownCall.Value)
            return new ValueTask<RestTicket>(new RestTicket(guildId, RestPriority.Normal));

        ulong channelId = ChannelOf(route);
        TrafficRule? channelRule = channelId != 0 && _channelRules.TryGetValue(channelId, out TrafficRule? cr) ? cr : null;
        TrafficRule? serverRule = guildId != 0 && _serverRules.TryGetValue(guildId, out TrafficRule? sr) ? sr : null;
        bool heldBack = serverRule?.AlwaysHeldBack == true || (guildId != 0 && _stages.TryGetValue(guildId, out StageState? st) && st.Stage >= ServerStage.HeldBack);

        RestPriority priority = heldBack ? RestPriority.Low : channelRule?.Priority ?? serverRule?.Priority ?? s_priority.Value ?? RestPriority.Normal;
        RestTicket ticket = new(guildId, priority);

        CapWindow? channelCap = channelRule?.CallsPerMinute is int cpm ? Cap(CapChannel, channelId, cpm) : null;
        CapWindow? serverCap = serverRule?.CallsPerMinute is int spm ? Cap(CapServer, guildId, spm) : null;
        CapWindow? heldCap = heldBack ? Cap(CapHeldBack, guildId, HeavyServers.HeldBackCallsPerMinute) : null;
        if (channelCap is null && serverCap is null && heldCap is null)
            return new ValueTask<RestTicket>(ticket);

        // A rule that says Drop drops at once when its cap is full. Its call is taken in the same step as the check, so a
        // call made at the same moment can't fill the cap in between and leave this one waiting. A call that is dropped
        // gives back what it took from the channel's cap.
        bool channelDrops = channelCap is not null && channelRule!.AtCap == AtCapAction.Drop;
        bool serverDrops = serverCap is not null && serverRule!.AtCap == AtCapAction.Drop;
        if (channelDrops && !channelCap!.TryTake(out TimeSpan channelWait))
            throw new RestCallDroppedException($"The channel's cap of {channelCap.Limit} calls a minute was reached ({RestRoute.Redact(route)}).", channelWait);
        if (serverDrops && !serverCap!.TryTake(out TimeSpan serverWait))
        {
            if (channelDrops) channelCap!.GiveBack();
            throw new RestCallDroppedException($"The server's cap of {serverCap.Limit} calls a minute was reached ({RestRoute.Redact(route)}).", serverWait);
        }

        // Take one call from each cap that waits, in turn. Caps already taken stay taken when a later one must be waited
        // for, since the call will go; if that wait is cancelled, the call won't go, and every cap it took is given back.
        CapWindow?[] caps = [channelDrops ? null : channelCap, serverDrops ? null : serverCap, heldCap];
        int full = 0;
        while (full < caps.Length && (caps[full] is not { } cap || cap.TryTake(out _)))
            full++;
        if (full == caps.Length) return new ValueTask<RestTicket>(ticket);

        CapWindow?[] dropped = [channelDrops ? channelCap : null, serverDrops ? serverCap : null];
        return WaitForCapsAsync(ticket, caps, full, dropped, ct);
    }

    private static async ValueTask<RestTicket> WaitForCapsAsync(RestTicket ticket, CapWindow?[] caps, int from, CapWindow?[] dropped, CancellationToken ct)
    {
        int i = from;
        try
        {
            for (; i < caps.Length; i++)
            {
                if (caps[i] is not { } cap) continue;
                while (!cap.TryTake(out TimeSpan wait))
                    await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            return ticket;
        }
        catch
        {
            // The call never goes: what it took isn't used. Caps before i were taken; the one at i wasn't.
            for (int taken = 0; taken < i; taken++) caps[taken]?.GiveBack();
            foreach (CapWindow? cap in dropped) cap?.GiveBack();
            throw;
        }
    }

    /// <summary>
    /// Called once a second by the statistics loop: updates each server's rates, moves servers between stages,
    /// and slows every call down while too many calls are being refused.
    /// </summary>
    internal void Evaluate(IEnumerable<KeyValuePair<ulong, ServerCounters>> servers, int invalidRequests, DateTimeOffset now)
    {
        // Once the bot is stopping, no server changes stage, so no slow mode is turned on after it has been put back
        if (Volatile.Read(ref _stopping)) return;
        double scale = invalidRequests >= 8000 ? 0.2 : invalidRequests >= 5000 ? 0.5 : invalidRequests < 4000 ? 1 : _globalScale;
        if (scale != _globalScale)
        {
            _globalScale = scale;
            _limiter.SetGlobalLimitScale(scale);
            Log?.Invoke(scale < 1
                ? $"{invalidRequests} refused calls in 10 minutes: every REST call is slowed to {_limiter.EffectiveGlobalLimit} a second until it drops."
                : "Refused calls dropped: the REST limit is back to normal.", null);
        }

        HeavyServerSettings settings = HeavyServers;
        List<(ulong Id, ServerCounters Counters)> all = [];
        int active = 0;
        foreach ((ulong id, ServerCounters counters) in servers)
        {
            all.Add((id, counters));
            if (counters.RestRateLong > 0.01) active++;
        }
        double fairShare = (double)_limiter.EffectiveGlobalLimit / Math.Max(1, active);

        foreach ((ulong guildId, ServerCounters counters) in all)
        {
            _stages.TryGetValue(guildId, out StageState? state);
            TrafficRule? rule = _serverRules.TryGetValue(guildId, out TrafficRule? r) ? r : null;
            if (state is null && (counters.RestRateShort < settings.MinimumCallsPerSecond || rule?.Exempt == true || !settings.Enabled))
                continue;

            state ??= _stages.GetOrAdd(guildId, static _ => new StageState());
            ServerStage current = state.Stage;
            ServerStage target = current;

            if (!settings.Enabled || rule?.Exempt == true)
            {
                target = ServerStage.Normal;
            }
            else
            {
                double watchLevel = Math.Max(settings.MinimumCallsPerSecond, settings.WatchAt * fairShare);
                double holdLevel = Math.Max(settings.MinimumCallsPerSecond, settings.HoldBackAt * fairShare);
                double messages = counters.MessageRate;

                if (counters.RestRateShort >= watchLevel && target < ServerStage.Watched) target = ServerStage.Watched;
                if (counters.RestRateLong >= holdLevel && target < ServerStage.HeldBack) target = ServerStage.HeldBack;
                if (target >= ServerStage.HeldBack && settings.SlowModeEnabled && messages >= settings.SlowModeMessagesPerSecond) target = ServerStage.SlowMode;
                if (current == ServerStage.SlowMode && !settings.SlowModeEnabled) target = ServerStage.HeldBack;

                bool calm = counters.RestRateShort < watchLevel && (current != ServerStage.SlowMode || messages < settings.SlowModeMessagesPerSecond / 2);
                // Under the server's lock, which a change of stage (ResetStage included) also takes to clear it
                lock (state)
                {
                    if (target == current && current != ServerStage.Normal && calm)
                    {
                        state.CalmSince ??= now;
                        if (now - state.CalmSince.Value >= settings.CalmPeriod)
                        {
                            target = current - 1;
                            state.CalmSince = now;
                        }
                    }
                    else if (!calm)
                    {
                        state.CalmSince = null;
                    }
                }
            }

            Decided?.Invoke(guildId);
            if (target != current)
                Transition(guildId, state, current, target, counters, fairShare, null);
            if (state.Stage == ServerStage.Normal && !state.HasSlowMode)
            {
                counters.CountChannels(false);
                _stages.TryRemove(guildId, out _);
            }
        }
    }

    /// <summary>For tests: runs in Evaluate after a server's next stage was worked out, before it is applied.</summary>
    internal Action<ulong>? Decided { get; set; }

    /// <summary>
    /// Moves a server to <paramref name="target"/>. With <paramref name="expected"/>, only when the server is still at
    /// that stage: Evaluate worked the target out from it, and a change made since (by ResetStage) wins. The stage is
    /// read and written, and slow-mode work queued, under the server's lock, so two changes at once queue their work in
    /// the order the stage changed and neither is lost or done twice.
    /// </summary>
    private void Transition(ulong guildId, StageState state, ServerStage? expected, ServerStage target, ServerCounters? counters, double fairShare, string? why)
    {
        ServerStage from;
        bool slowWork;
        string summary;
        lock (state)
        {
            from = state.Stage;
            if ((expected is { } stage && from != stage) || from == target) return;
            state.Stage = target;
            state.CalmSince = null;

            summary = $"Server {guildId} moved from {from} to {target}" + (why is null
                ? $": {counters?.RestRateShort ?? 0:F1} calls a second recently, {counters?.RestRateLong ?? 0:F1} over a minute, fair share {fairShare:F2}."
                : $" ({why}).");

            slowWork = true;
            if (target == ServerStage.SlowMode && from != ServerStage.SlowMode && counters is not null)
            {
                ulong[] busiest = counters.BusiestChannels(HeavyServers.SlowModeChannels);
                string turnedOn = summary;
                ServerStage was = from;
                StartSlowModeWork(state, () => ApplySlowModeAsync(guildId, state, busiest, channels => Raise(Make(was, channels, turnedOn + $" Slow mode on in {channels.Count} channel(s)."))));
            }
            else if (from == ServerStage.SlowMode && target != ServerStage.SlowMode)
            {
                string putBack = summary;
                ServerStage was = from;
                StartSlowModeWork(state, () => RestoreSlowModeAsync(state, channels => Raise(Make(was, channels, putBack + $" Slow mode put back in {channels.Count} channel(s)."))));
            }
            else
            {
                slowWork = false;
            }
        }

        if (target >= ServerStage.HeldBack && counters is not null)
            counters.CountChannels(true);
        if (target < ServerStage.HeldBack)
        {
            _caps.TryRemove((CapHeldBack, guildId), out _);
            counters?.CountChannels(false);
        }

        // A change with slow-mode work raises StageChanged when that work ends, off this thread
        if (!slowWork) Raise(Make(from, [], summary));

        ServerStageChangedEvent Make(ServerStage left, IReadOnlyList<ulong> channels, string message) => new()
        {
            GuildId = guildId,
            From = left,
            To = target,
            CallsPerSecond = Math.Round(counters?.RestRateShort ?? 0, 2),
            CallsPerSecondLong = Math.Round(counters?.RestRateLong ?? 0, 2),
            FairShare = Math.Round(fairShare, 3),
            MessagesPerSecond = Math.Round(counters?.MessageRate ?? 0, 2),
            SlowModeChannels = channels,
            Message = message,
        };
    }

    // Slow mode being turned on or put back, so stopping can wait for it before it puts everything back
    private readonly List<Task> _slowModeWork = [];
    private bool _stopping; // set under _slowModeWork's lock; once set, it stays set (a stopped bot doesn't start again)

    /// <summary>
    /// Starts slow-mode work and keeps track of it, unless the bot is stopping. A server's slow-mode work runs one
    /// piece at a time, in order: putting slow mode back waits for turning it on to finish, so it puts back every
    /// channel that was changed, and the other way round.
    /// </summary>
    private void StartSlowModeWork(StageState state, Func<Task> work)
    {
        lock (_slowModeWork)
        {
            if (Volatile.Read(ref _stopping)) return;
            _slowModeWork.RemoveAll(static t => t.IsCompleted);
            Task next = RunAfterAsync(state.Work, work);
            state.Work = next;
            _slowModeWork.Add(next);
        }
    }

    private static async Task RunAfterAsync(Task previous, Func<Task> work)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // The earlier piece reports its own failures; this one runs anyway
        }
        // Always on a pool thread: when the earlier piece has already ended, the await above goes on synchronously on the
        // caller's thread, which holds the server's lock and _slowModeWork's, and the work ends by raising StageChanged
        await Task.Run(work).ConfigureAwait(false);
    }

    private async Task ApplySlowModeAsync(ulong guildId, StageState state, ulong[] channels, Action<IReadOnlyList<ulong>> done)
    {
        s_ownCall.Value = true;
        List<ulong> changed = [];
        if (ReadSlowMode is { } read && WriteSlowMode is { } write)
        {
            int seconds = HeavyServers.SlowModeSeconds;
            foreach (ulong channelId in channels)
            {
                try
                {
                    if (Volatile.Read(ref _stopping)) break;
                    // The server left SlowMode while this ran (it calmed down, or was reset): the channels not changed
                    // yet stay as they are, and the restore queued behind this puts back the ones that were
                    if (state.Stage != ServerStage.SlowMode) break;
                    int old = await read(channelId, CancellationToken.None).ConfigureAwait(false) ?? 0;
                    if (old >= seconds) continue;
                    // Stopping waits for this, then puts back what it saved; a channel not changed yet isn't changed
                    if (Volatile.Read(ref _stopping) || state.Stage != ServerStage.SlowMode) break;
                    await write(channelId, seconds, CancellationToken.None).ConfigureAwait(false);
                    lock (state) state.Saved[channelId] = old;
                    changed.Add(channelId);
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"Couldn't turn on slow mode in channel {channelId} of server {guildId}. The bot needs the Manage Channels permission there.", ex);
                }
            }
        }
        done(changed);
    }

    private async Task RestoreSlowModeAsync(StageState state, Action<IReadOnlyList<ulong>> done)
    {
        s_ownCall.Value = true;
        KeyValuePair<ulong, int>[] saved;
        lock (state)
        {
            saved = state.Saved.ToArray();
            state.Saved.Clear();
        }
        List<ulong> restored = [];
        if (WriteSlowMode is { } write)
        {
            foreach ((ulong channelId, int old) in saved)
            {
                try
                {
                    await write(channelId, old, CancellationToken.None).ConfigureAwait(false);
                    restored.Add(channelId);
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"Couldn't put back slow mode ({old} s) in channel {channelId}.", ex);
                }
            }
        }
        done(restored);
    }

    /// <summary>
    /// Puts back every slow mode the library turned on. Called when the bot stops. From then on no server changes
    /// stage (Evaluate and ResetStage do nothing); slow mode still being turned on is waited for first, so what it
    /// changes is put back too. Every server ends at Normal.
    /// </summary>
    internal async Task RestoreAllAsync()
    {
        Task[] running;
        lock (_slowModeWork)
        {
            _stopping = true;
            running = _slowModeWork.ToArray();
            _slowModeWork.Clear();
        }
        try
        {
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Slow mode work failed while the bot stopped: {ex.Message}", ex);
        }

        foreach ((ulong guildId, StageState state) in _stages)
        {
            await RestoreSlowModeAsync(state, static _ => { }).ConfigureAwait(false);
            lock (state)
            {
                state.Stage = ServerStage.Normal;
                state.CalmSince = null;
            }
            _caps.TryRemove((CapHeldBack, guildId), out _);
        }
        _stages.Clear();
    }

    private void Raise(ServerStageChangedEvent e)
    {
        Log?.Invoke(e.Message, null);
        if (StageChanged is not { } handlers) return;
        foreach (EventHandler<ServerStageChangedEvent> handler in handlers.GetInvocationList().Cast<EventHandler<ServerStageChangedEvent>>())
        {
            try { handler(this, e); }
            catch (Exception ex) { Log?.Invoke($"A StageChanged handler failed: {ex.Message}", ex); }
        }
    }

    private const int CapServer = 0, CapChannel = 1, CapHeldBack = 2;

    private CapWindow Cap(int kind, ulong id, int perMinute)
    {
        CapWindow window = _caps.GetOrAdd((kind, id), static (_, limit) => new CapWindow(limit), perMinute);
        window.Limit = perMinute;
        return window;
    }

    private static void Check(TrafficRule rule)
    {
        if (rule.CallsPerMinute is < 1)
            throw new ArgumentOutOfRangeException(nameof(rule), "CallsPerMinute must be at least 1, or null for no cap.");
        if (rule.Priority is { } priority && priority is not (RestPriority.High or RestPriority.Normal or RestPriority.Low))
            throw new ArgumentOutOfRangeException(nameof(rule), "Priority must be RestPriority.High, Normal or Low, or null for the default.");
    }

    private static ulong ChannelOf(string route)
    {
        const string prefix = "/channels/";
        if (!route.StartsWith(prefix, StringComparison.Ordinal)) return 0;
        int end = route.IndexOfAny(['/', '?'], prefix.Length);
        ReadOnlySpan<char> id = end < 0 ? route.AsSpan(prefix.Length) : route.AsSpan(prefix.Length, end - prefix.Length);
        return ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong channelId) ? channelId : 0;
    }

    private sealed class StageState
    {
        private volatile ServerStage _stage;
        /// <summary>Read without a lock; written, with CalmSince, under lock(this) (see Transition).</summary>
        public ServerStage Stage { get => _stage; set => _stage = value; }
        public DateTimeOffset? CalmSince { get; set; }
        public Dictionary<ulong, int> Saved { get; } = [];

        /// <summary>The server's last slow-mode work; the next waits for it. Changed under the owner's _slowModeWork lock.</summary>
        public Task Work { get; set; } = Task.CompletedTask;
        public bool HasSlowMode { get { lock (this) return Saved.Count > 0; } }
    }

    private sealed class PriorityScope : IDisposable
    {
        private readonly RestPriority? _previous;
        private bool _disposed;

        public PriorityScope(RestPriority priority)
        {
            _previous = s_priority.Value;
            s_priority.Value = priority;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            s_priority.Value = _previous;
        }
    }

    /// <summary>Calls in the last 60 seconds, against a limit.</summary>
    private sealed class CapWindow(int limit)
    {
        private readonly Queue<long> _times = new();
        private volatile int _limit = limit;

        public int Limit { get => _limit; set => _limit = value; }

        /// <summary>Gives back the call taken last, for a call that was dropped after all.</summary>
        public void GiveBack()
        {
            lock (_times)
            {
                if (_times.Count == 0) return;
                // The newest entry is at the end of the queue; keep every other one, in order
                int keep = _times.Count - 1;
                for (int i = 0; i < keep; i++) _times.Enqueue(_times.Dequeue());
                _times.Dequeue();
            }
        }

        public bool TryTake(out TimeSpan wait)
        {
            lock (_times)
            {
                long now = Environment.TickCount64;
                Prune(now);
                if (_times.Count < _limit)
                {
                    _times.Enqueue(now);
                    wait = TimeSpan.Zero;
                    return true;
                }
                wait = TimeSpan.FromMilliseconds(Math.Max(1, 60_000 - (now - _times.Peek())));
                return false;
            }
        }

        private void Prune(long now)
        {
            while (_times.Count > 0 && (now - _times.Peek() >= 60_000 || _times.Count > _limit))
                _times.Dequeue();
        }
    }
}
