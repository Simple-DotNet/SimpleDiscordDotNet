using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Rest;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// A check that runs before a handler. Returns the message to show the user, or null if the check passed.
/// </summary>
public delegate ValueTask<string?> CommandCheck(InteractionContext ctx, CancellationToken ct);

/// <summary>
/// The checks behind attributes such as [Cooldown]. Generated code creates these.
/// </summary>
public static class CommandChecks
{
    private const int CooldownCleanupSize = 10_000;
    private const string ReadOnlyTeamRole = "read_only";
    private const int AcceptedMembership = 2;

    private static readonly Lock CooldownGate = new();
    private static readonly Dictionary<string, DateTimeOffset> CooldownExpiry = [];
    /// <summary>The size at which expired cooldowns are next removed; it grows with the cooldowns still running.</summary>
    private static int s_nextCooldownCleanup = CooldownCleanupSize;

    /// <summary>
    /// Each bot's owners, by its own REST client (its token and address) and then by application ID, so a bot never
    /// uses owners another bot read, such as a hosted client's bot in the same process.
    /// </summary>
    private static readonly ConditionalWeakTable<RestClient, ConcurrentDictionary<string, OwnerList>> OwnersByClient = new();

    private const int MaxWarnedRoleNames = 1000;
    private static readonly Lock WarnedRoleGate = new();
    /// <summary>The role names already warned about as ambiguous, by server and name.</summary>
    private static readonly HashSet<string> WarnedRoleNames = [];

    internal static TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>
    /// Runs checks in order and tells the user about the first failure. A check that doesn't finish at once (one that
    /// calls Discord, such as a first [RequireOwner]) could take the interaction past Discord's 3 seconds for a first
    /// answer, so <paramref name="beforeSlowCheck"/>, when given, runs first: the handler's own deferral.
    /// </summary>
    /// <returns>True if the handler should run.</returns>
    internal static async ValueTask<bool> PassAsync(IReadOnlyList<CommandCheck>? checks, InteractionContext ctx, CancellationToken ct, Func<Task>? beforeSlowCheck = null)
    {
        if (checks is null) return true;

        foreach (CommandCheck check in checks)
        {
            ValueTask<string?> running = check(ctx, ct);
            string? failure;
            if (!running.IsCompleted && beforeSlowCheck is not null)
            {
                Func<Task> defer = beforeSlowCheck;
                beforeSlowCheck = null;
                // Both are waited for, so neither is left running unobserved when the other fails
                Task<string?> pending = running.AsTask();
                await Task.WhenAll(defer(), pending).ConfigureAwait(false);
                failure = await pending.ConfigureAwait(false);
            }
            else
            {
                failure = await running.ConfigureAwait(false);
            }
            if (failure is null) continue;

            await ctx.RespondAsync(failure, null, true, ct: ct).ConfigureAwait(false);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Runs checks in order without telling the user anything, for autocomplete, which can't show a message.
    /// With <paramref name="skipCooldowns"/>, cooldown checks are left out, so typing doesn't use up a cooldown.
    /// </summary>
    /// <returns>True if every check passed.</returns>
    internal static async ValueTask<bool> PassQuietlyAsync(IReadOnlyList<CommandCheck>? checks, InteractionContext ctx, CancellationToken ct, bool skipCooldowns = false)
    {
        if (checks is null) return true;

        foreach (CommandCheck check in checks)
        {
            if (skipCooldowns && IsCooldown(check)) continue;
            if (await check(ctx, ct).ConfigureAwait(false) is not null) return false;
        }

        return true;
    }

    /// <summary>True if the check was made by <see cref="Cooldown"/>.</summary>
    internal static bool IsCooldown(CommandCheck check) => check.Target is CooldownCheck;

    /// <summary>The most seconds a cooldown can last (100 years): more can't be added to the clock's time. The generator reports a [Cooldown] over this (SDN034).</summary>
    public const double MaxCooldownSeconds = 100d * 365 * 24 * 60 * 60;

    /// <summary>A cooldown of <paramref name="seconds"/>, from 0 up to <see cref="MaxCooldownSeconds"/> (not negative, infinity or NaN).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The seconds are negative, infinity, NaN or over <see cref="MaxCooldownSeconds"/>, which the clock can't add (a negative cooldown would never limit anything).</exception>
    public static CommandCheck Cooldown(string key, double seconds, CooldownScope scope, string? message = null)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0 || seconds > MaxCooldownSeconds)
            throw new ArgumentOutOfRangeException(nameof(seconds), seconds, $"A cooldown lasts from 0 up to {MaxCooldownSeconds} seconds (100 years), and isn't negative, infinite or NaN.");
        return new CooldownCheck(key, seconds, scope, message).Run;
    }

    /// <summary>
    /// A number for each bot's REST client, so cooldowns are kept per bot: hosted clients of one host share its
    /// application ID, but each has its own client.
    /// </summary>
    private static readonly ConditionalWeakTable<RestClient, string> BotKeys = new();
    private static long s_nextBotKey;

    private static string BotKey(RestClient rest)
        => BotKeys.GetValue(rest, static _ => Interlocked.Increment(ref s_nextBotKey).ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// A cooldown. Its own class, so <see cref="IsCooldown"/> can tell it from other checks. Entries are kept per bot
    /// (its REST client), so two bots in one process don't share them, even hosted clients of one host, which share
    /// the host's application ID.
    /// </summary>
    private sealed class CooldownCheck(string key, double seconds, CooldownScope scope, string? message)
    {
        public ValueTask<string?> Run(InteractionContext ctx, CancellationToken ct)
        {
            string target = scope switch
            {
                CooldownScope.User => ctx.User?.Id.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                CooldownScope.Channel => ctx.ChannelId ?? string.Empty,
                CooldownScope.Guild => ctx.GuildId ?? ctx.ChannelId ?? string.Empty,
                _ => string.Empty
            };
            string entry = $"{BotKey(ctx.Rest)}|{ctx.ApplicationId}|{key}|{(int)scope}|{target}";
            DateTimeOffset now = Time.GetUtcNow();

            lock (CooldownGate)
            {
                if (CooldownExpiry.TryGetValue(entry, out DateTimeOffset expiry) && expiry > now)
                {
                    int wait = (int)Math.Ceiling((expiry - now).TotalSeconds);
                    return ValueTask.FromResult<string?>(message ?? $"⏳ Try again in {wait} {(wait == 1 ? "second" : "seconds")}.");
                }

                RemoveExpiredCooldowns(now);
                CooldownExpiry[entry] = now.AddSeconds(seconds);
            }

            return ValueTask.FromResult<string?>(null);
        }
    }

    /// <summary>
    /// Removes expired cooldowns once there are many. The next cleanup waits until the store has doubled from what was
    /// left, so a store full of running cooldowns isn't scanned again on every use. Called under the lock.
    /// </summary>
    private static void RemoveExpiredCooldowns(DateTimeOffset now)
    {
        if (CooldownExpiry.Count < s_nextCooldownCleanup) return;

        foreach (KeyValuePair<string, DateTimeOffset> cooldown in CooldownExpiry)
        {
            if (cooldown.Value <= now) CooldownExpiry.Remove(cooldown.Key);
        }
        s_nextCooldownCleanup = Math.Max(CooldownCleanupSize, CooldownExpiry.Count * 2);
    }

    /// <summary>For tests: how many cooldowns are stored.</summary>
    internal static int CooldownCount
    {
        get { lock (CooldownGate) return CooldownExpiry.Count; }
    }

    public static CommandCheck RequireRole(string[] roles, string? message = null)
    {
        return (ctx, _) =>
        {
            if (ctx.Member is not { } member)
                return ValueTask.FromResult<string?>(message ?? "❌ This only works in a server.");

            foreach (string role in roles)
            {
                if (HasRole(ctx, member, role))
                    return ValueTask.FromResult<string?>(null);
            }

            string names = string.Join(", ", roles);
            return ValueTask.FromResult<string?>(message ?? $"❌ You need one of these roles: {names}.");
        };
    }

    /// <summary>
    /// True if the member has the role, given by ID or by name. A name is looked up in the cached server's roles only:
    /// a role the interaction itself carries (a role picked in an option) is chosen by the caller, so it never counts for
    /// a name. With no cached server (raw mode, or a server not cached yet) a name never matches, and a Warning says so
    /// once per server and name; give role IDs there. Role names are not unique in a server, and a member who can create
    /// roles can make one with any name, so a name that more than one role has matches nobody (a Warning naming it is
    /// logged once) instead of passing for the member who holds any one of them.
    /// </summary>
    private static bool HasRole(InteractionContext ctx, DiscordMember member, string role)
    {
        if (ulong.TryParse(role, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id))
            return member.HasRole(id);

        if (ctx.Guild?.Roles is not { } cached)
        {
            WarnNoCachedRoles(ctx, role);
            return false;
        }

        ulong matched = 0;
        bool found = false;
        if (!Collect(cached, role, ref matched, ref found))
        {
            WarnAmbiguousRole(ctx, role);
            return false;
        }
        return found && member.HasRole(matched);
    }

    /// <summary>
    /// Looks for the one role with this name (ignoring case) among <paramref name="roles"/>: false as soon as a second
    /// role with another ID has it.
    /// </summary>
    private static bool Collect(IEnumerable<DiscordRole> roles, string name, ref ulong matched, ref bool found)
    {
        foreach (DiscordRole candidate in roles)
        {
            if (!candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (!found)
            {
                matched = candidate.Id;
                found = true;
            }
            else if (matched != candidate.Id)
            {
                return false;
            }
        }
        return true;
    }

    private static void WarnAmbiguousRole(InteractionContext ctx, string name)
    {
        if (ctx.Logger is not { } logger) return;

        // Once per server and name, so a busy command doesn't fill the log; the set is emptied when it gets large
        string key = $"{ctx.GuildId}:{name.ToUpperInvariant()}";
        lock (WarnedRoleGate)
        {
            if (WarnedRoleNames.Count >= MaxWarnedRoleNames) WarnedRoleNames.Clear();
            if (!WarnedRoleNames.Add(key)) return;
        }
        logger.Log(LogLevel.Warning, $"[RequireRole(\"{name}\")] can't tell which role is meant in server {ctx.GuildId}: more than one role there is named \"{name}\", so no one passes by that name. Use the role's ID instead of its name.");
    }

    private static void WarnNoCachedRoles(InteractionContext ctx, string name)
    {
        if (ctx.Logger is not { } logger) return;

        // Once per server and name, in the same set as the duplicate-name warning (its key can't equal one of these)
        string key = $"nocache:{ctx.GuildId}:{name.ToUpperInvariant()}";
        lock (WarnedRoleGate)
        {
            if (WarnedRoleNames.Count >= MaxWarnedRoleNames) WarnedRoleNames.Clear();
            if (!WarnedRoleNames.Add(key)) return;
        }
        logger.Log(LogLevel.Warning, $"[RequireRole(\"{name}\")] can't look up a role by name in server {ctx.GuildId}: the server's roles aren't cached (raw mode, or it isn't loaded yet), so no one passes by that name. Use the role's ID instead of its name.");
    }

    /// <summary>
    /// The check behind [RequirePermissions]: passes for a member who has every one of these permissions where the
    /// command is used, from the permissions Discord sends with the interaction (Administrator has them all). Discord
    /// only hides a command by its top-level permissions, so this is what holds each subcommand of a group to its own.
    /// Outside a server there are no member permissions to check, so it passes there. In a server, a member whose
    /// permissions weren't sent is refused. 0 means administrators only, as Discord reads a command's permissions.
    /// </summary>
    public static CommandCheck RequirePermissions(ulong permissions, string? message = null)
    {
        ulong needed = permissions == 0 ? (ulong)PermissionFlags.Administrator : permissions;
        return (ctx, _) =>
        {
            if (ctx.GuildId is null) return ValueTask.FromResult<string?>(null);

            ulong granted = ctx.Member?.Permissions ?? 0;
            if ((granted & (ulong)PermissionFlags.Administrator) != 0) return ValueTask.FromResult<string?>(null);

            ulong missing = needed & ~granted;
            return ValueTask.FromResult(missing == 0 ? null : message ?? $"❌ You need these permissions: {(PermissionFlags)missing}.");
        };
    }

    public static CommandCheck RequireBotPermissions(ulong permissions, string? message = null)
    {
        return (ctx, _) =>
        {
            // Discord sends this with every interaction. If it's ever absent, let Discord decide
            if (ctx.BotPermissions is not { } granted || (granted & (ulong)PermissionFlags.Administrator) != 0)
                return ValueTask.FromResult<string?>(null);

            ulong missing = permissions & ~granted;
            return ValueTask.FromResult(missing == 0 ? null : message ?? $"❌ I need these permissions: {(PermissionFlags)missing}.");
        };
    }

    /// <summary>Passes in a server that is in one of the named server lists; refuses everywhere else, DMs included.</summary>
    public static CommandCheck InServerList(string[] lists, string? message = null)
    {
        return (ctx, _) =>
        {
            ulong guildId = ctx.GuildId is not null && ulong.TryParse(ctx.GuildId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong g) ? g : 0;
            bool allowed = guildId != 0 && ctx.ServerLists?.ContainsAny(lists, guildId) == true;
            return ValueTask.FromResult(allowed ? null : message ?? "❌ This isn't available in this server.");
        };
    }

    /// <summary>Passes only for these users.</summary>
    public static CommandCheck RequireUserId(ulong[] users, string? message = null)
    {
        return (ctx, _) =>
        {
            bool allowed = ctx.User is { } user && Array.IndexOf(users, user.Id) >= 0;
            return ValueTask.FromResult(allowed ? null : message ?? "❌ You can't use this.");
        };
    }

    /// <summary>Passes only for users in one of the named user lists.</summary>
    public static CommandCheck RequireUserList(string[] lists, string? message = null)
    {
        return (ctx, _) =>
        {
            bool allowed = ctx.User is { } user && ctx.UserLists?.ContainsAny(lists, user.Id) == true;
            return ValueTask.FromResult(allowed ? null : message ?? "❌ You can't use this.");
        };
    }

    public static CommandCheck RequireOwner(string? message = null)
    {
        return async (ctx, ct) =>
        {
            HashSet<ulong> owners = await GetOwnersAsync(ctx.ApplicationId, ctx.Rest, ct).ConfigureAwait(false);
            bool isOwner = ctx.User is { } user && owners.Contains(user.Id);
            return isOwner ? null : message ?? "❌ Only the bot's owner can use this.";
        };
    }

    /// <summary>
    /// How long an owner list read from Discord is used before it is read again: 10 minutes, so a team member who is
    /// removed loses [RequireOwner] commands within that time without a restart. If a read fails, the last list read is
    /// kept and read again a minute later. <see cref="ClearOwnerCache"/> forgets the lists at once.
    /// </summary>
    public static TimeSpan OwnerListLifetime { get; } = TimeSpan.FromMinutes(10);

    /// <summary>After a failed read, how long the last owner list read is used before the next read.</summary>
    private static readonly TimeSpan OwnerRetryAfterFailure = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Forgets every owner list read so far, so the next [RequireOwner] check reads the owners from Discord again at
    /// once, for example right after a team member is removed.
    /// </summary>
    public static void ClearOwnerCache() => OwnersByClient.Clear();

    /// <summary>
    /// One application's owners as last read, and the read in progress, if any. Callers that arrive while a read runs
    /// share it. A list older than <see cref="OwnerListLifetime"/> is read again; if that read fails, the last list
    /// read is kept and used for another minute before the next read, so a short Discord outage doesn't lock the owners
    /// out. Without any list, a failure is thrown and not kept, so the next check tries again.
    /// </summary>
    private sealed class OwnerList
    {
        public readonly Lock Gate = new();
        public HashSet<ulong>? Last;
        public DateTimeOffset ReadAt;
        public Task<HashSet<ulong>>? Reading;
    }

    private static async Task<HashSet<ulong>> GetOwnersAsync(string applicationId, RestClient rest, CancellationToken ct)
    {
        ConcurrentDictionary<string, OwnerList> lists = OwnersByClient.GetValue(rest, static _ => new ConcurrentDictionary<string, OwnerList>(StringComparer.Ordinal));
        OwnerList list = lists.GetOrAdd(applicationId, static _ => new OwnerList());

        Task<HashSet<ulong>> reading;
        lock (list.Gate)
        {
            if (list.Last is { } fresh && Time.GetUtcNow() - list.ReadAt < OwnerListLifetime) return fresh;
            // The shared read gets no caller's token: one caller giving up (its interaction cancelled) must not fail
            // the read for everyone waiting on it. Each caller stops waiting on its own token instead
            reading = list.Reading ??= LoadOwnersAsync(rest, CancellationToken.None);
        }

        try
        {
            HashSet<ulong> owners = await reading.WaitAsync(ct).ConfigureAwait(false);
            lock (list.Gate)
            {
                if (ReferenceEquals(list.Reading, reading))
                {
                    list.Last = owners;
                    list.ReadAt = Time.GetUtcNow();
                    list.Reading = null;
                }
            }
            return owners;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // This caller stopped waiting; the shared read goes on for the others
            throw;
        }
        catch
        {
            HashSet<ulong>? last;
            lock (list.Gate)
            {
                // A failed read must not stick, or the check would fail until a restart
                if (ReferenceEquals(list.Reading, reading))
                {
                    list.Reading = null;
                    // With a list to fall back on, the next read waits a minute, so an outage isn't met with a read per check
                    if (list.Last is not null) list.ReadAt = Time.GetUtcNow() - OwnerListLifetime + OwnerRetryAfterFailure;
                }
                last = list.Last;
            }
            if (last is not null) return last;
            throw;
        }
    }

    private static async Task<HashSet<ulong>> LoadOwnersAsync(RestClient rest, CancellationToken ct)
    {
        ApplicationInfo app = await rest.GetApplicationAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Couldn't read the application's owner from Discord.");

        HashSet<ulong> owners = [];
        if (app.Team is { } team)
        {
            owners.Add(team.Owner_User_Id);
            foreach (ApplicationTeamMember member in team.Members)
            {
                // Only a member who accepted the invitation counts: Discord's Team Member Object lists
                // membership_state INVITED = 1 and ACCEPTED = 2, and an invited person isn't on the team yet
                if (member.Membership_State == AcceptedMembership && member.Role != ReadOnlyTeamRole) owners.Add(member.User.Id);
            }
        }
        else if (app.Owner is { } owner)
        {
            owners.Add(owner.Id);
        }

        return owners;
    }

    internal static void ResetForTests()
    {
        lock (CooldownGate)
        {
            CooldownExpiry.Clear();
            s_nextCooldownCleanup = CooldownCleanupSize;
        }
        OwnersByClient.Clear();
        lock (WarnedRoleGate) WarnedRoleNames.Clear();
    }
}
