using System.Collections.Concurrent;
using System.Reflection;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

public static class ServerListCommands
{
    [SlashCommand("paid-play", "Plays music")]
    [ServerList("music")]
    public static string Play() => "playing";

    [SlashCommand("paid-stats", "Server stats")]
    [ServerList("stats-pro")]
    public static string Stats() => "stats";

    [SlashCommand("paid-either", "In either list")]
    [ServerList("music", "stats-pro")]
    public static string Either() => "either";

    [ButtonHandler("paid:button")]
    [ServerList("music", Message = "Music isn't paid for here.")]
    public static void Button() { }

    [SlashCommand("staff-only", "One person")]
    [RequireUserId(55)]
    public static string Staff() => "staff";

    [SlashCommand("staff-list", "Staff list")]
    [RequireUserList("staff")]
    public static string StaffList() => "staff";
}

[SlashCommandGroup("premium", "Premium features")]
[ServerList("premium")]
public static class PremiumCommands
{
    [SlashCommand("status", "Status")]
    public static string Status() => "ok";
}

/// <summary>Named server lists and user lists: where commands are registered, who may use handlers, and live changes.</summary>
public sealed class ServerListTests : IDisposable
{
    private readonly RestFixture _rest = new();

    private static IGeneratedManifest Manifest { get; } = GeneratedRegistry.Providers
        .Select(p => p.CreateManifest())
        .Single(m => m.Ungrouped.ContainsKey("paid-play"));

    public void Dispose() => _rest.Dispose();

    private static ApplicationCommandDefinition Definition(string name) => Manifest.Definitions.Single(d => d.name == name);

    private InteractionContext Context(ulong guildId, ulong userId, NamedIdLists? servers = null, NamedIdLists? users = null) => new(_rest.Rest, new InteractionCreateEvent
    {
        Id = "1",
        Token = "t",
        ApplicationId = "2",
        GuildId = guildId == 0 ? null : guildId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ChannelId = "4",
        Type = InteractionType.ApplicationCommand,
        Author = new Author { Id = userId, Username = "sam" },
        Data = new ApplicationCommandData { Name = "x" },
        ServerLists = servers,
        UserLists = users,
    });

    [Fact]
    public void The_generator_puts_the_lists_on_commands_and_groups()
    {
        Assert.Equal(["music"], Definition("paid-play").ServerLists!);
        Assert.Equal(["stats-pro"], Definition("paid-stats").ServerLists!);
        Assert.Equal(["premium"], Definition("premium").ServerLists!);
        Assert.Equal(["music", "stats-pro"], Definition("paid-either").ServerLists!);
        Assert.Null(Definition("staff-only").ServerLists);
        Assert.NotNull(Manifest.Ungrouped["paid-play"].Checks);
        Assert.NotNull(Manifest.Components.Single(c => c.Id == "paid:button").Checks);
    }

    [Fact]
    public void A_command_appears_only_in_listed_servers_and_follows_live_changes()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithCommandRegistration(CommandRegistration.PerServer).Build();

        Assert.DoesNotContain(bot.GeneratedForGuild(5), c => c.name == "paid-play"); // an empty list means nowhere
        Assert.Contains(bot.GeneratedForGuild(5), c => c.name == "staff-only");      // unlimited commands stay everywhere

        Assert.True(bot.AddToServerList("music", 5));
        Assert.False(bot.AddToServerList("MUSIC", 5));                               // names ignore case
        Assert.Contains(bot.GeneratedForGuild(5), c => c.name == "paid-play");
        Assert.DoesNotContain(bot.GeneratedForGuild(6), c => c.name == "paid-play");
        bot.AddToServerList("stats-pro", 7);
        Assert.Contains(bot.GeneratedForGuild(7), c => c.name == "paid-either");     // in the second of its lists
        Assert.Equal(["music"], bot.GetServerListsFor(5));

        Assert.True(bot.RemoveFromServerList("music", 5));
        Assert.DoesNotContain(bot.GeneratedForGuild(5), c => c.name == "paid-play");

        bot.SetServerList("premium", [8, 9]);
        Assert.Contains(bot.GeneratedForGuild(9), c => c.name == "premium");
        Assert.True(bot.DeleteServerList("premium"));
        Assert.DoesNotContain(bot.GeneratedForGuild(9), c => c.name == "premium");
        Assert.Throws<ArgumentOutOfRangeException>(() => bot.AddToServerList("music", 0));
    }

    [Fact]
    public void In_global_mode_unlimited_commands_are_global_and_listed_ones_stay_per_server()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").Build(); // Global is the default
        bot.AddToServerList("music", 5);

        Assert.Contains(bot.GlobalDefinitions(), c => c.name == "staff-only");
        Assert.DoesNotContain(bot.GlobalDefinitions(), c => c.name == "paid-play");
        Assert.Contains(bot.GeneratedForGuild(5), c => c.name == "paid-play");
        Assert.DoesNotContain(bot.GeneratedForGuild(5), c => c.name == "staff-only"); // never in both lists
        Assert.All(bot.GeneratedForGuild(5), c => Assert.Null(c.contexts));            // server commands carry no contexts
    }

    [Fact]
    public void Set_reports_only_the_servers_that_went_in_or_out()
    {
        List<ulong> changed = [];
        NamedIdLists lists = new((_, ids) => changed.AddRange(ids));
        lists.Set("music", [1, 2, 3]);
        changed.Clear();

        lists.Set("music", [2, 3, 4]);

        Assert.Equal([1UL, 4UL], changed.Order());
    }

    [Fact]
    public void Lists_can_be_changed_from_many_threads_at_once()
    {
        NamedIdLists lists = new();
        Parallel.For(1, 2001, i =>
        {
            lists.Add("music", (ulong)i);
            if (i % 2 == 0) lists.Remove("music", (ulong)i);
            lists.Add("other", (ulong)i);
        });

        Assert.Equal(1000, lists.Get("music").Length);
        Assert.Equal(2000, lists.Get("other").Length);
    }

    [Fact]
    public async Task Only_servers_already_registered_are_sent_again()
    {
        FakeHostBackend backend = new() { Hosted = false };
        ConcurrentDictionary<ulong, byte> queued = (ConcurrentDictionary<ulong, byte>)typeof(GuildCommandRegistry)
            .GetField("_queued", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(backend.Commands)!;
        await backend.Commands.SyncAsync(30, force: false, CancellationToken.None);

        backend.Commands.EnqueueIfKnown(30);
        backend.Commands.EnqueueIfKnown(31); // the bot was never in this server

        Assert.True(queued.ContainsKey(30));
        Assert.False(queued.ContainsKey(31));
    }

    [Fact]
    public void Changing_a_server_list_through_the_bot_queues_only_known_servers_whose_commands_use_it()
    {
        using DiscordBot bot = DiscordBot.NewBuilder().WithToken("x").WithCommandRegistration(CommandRegistration.PerServer).Build();
        GuildCommandRegistry registry = (GuildCommandRegistry)CoreReflection.Field(bot, "_commandRegistry")!;
        ConcurrentDictionary<ulong, byte> queued = (ConcurrentDictionary<ulong, byte>)typeof(GuildCommandRegistry)
            .GetField("_queued", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registry)!;
        registry.Arrived(5); // servers the bot is in (not hosted, so not queued on arrival)
        registry.Arrived(6);
        Assert.False(queued.ContainsKey(5));
        Assert.False(queued.ContainsKey(6));

        Assert.True(bot.AddToServerList("music", 5));            // paid-play uses "music": its list is sent again
        Assert.True(bot.AddToServerList("nobody-uses-this", 6)); // no command uses this list
        Assert.True(bot.AddToServerList("music", 77));           // a server the bot was never in

        Assert.True(queued.ContainsKey(5));
        Assert.False(queued.ContainsKey(6));
        Assert.False(queued.ContainsKey(77));

        queued.Clear();
        Assert.True(bot.RemoveFromServerList("music", 5));       // leaving a list resyncs too
        Assert.True(queued.ContainsKey(5));
    }

    [Fact]
    public async Task Handlers_with_a_server_list_refuse_other_servers_and_DMs()
    {
        NamedIdLists servers = new();
        servers.Add("music", 5);
        CommandCheck check = Manifest.Components.Single(c => c.Id == "paid:button").Checks![0];

        Assert.Null(await check(Context(5, 1, servers), CancellationToken.None));
        Assert.Equal("Music isn't paid for here.", await check(Context(6, 1, servers), CancellationToken.None));
        Assert.NotNull(await check(Context(0, 1, servers), CancellationToken.None));
        Assert.NotNull(await check(Context(5, 1, null), CancellationToken.None)); // no lists attached: refused

        servers.Add("stats-pro", 7);
        CommandCheck either = Manifest.Ungrouped["paid-either"].Checks![0];
        Assert.Null(await either(Context(7, 1, servers), CancellationToken.None));  // in the second of its lists
        Assert.NotNull(await either(Context(8, 1, servers), CancellationToken.None));
    }

    [Fact]
    public async Task User_checks_allow_only_the_listed_people()
    {
        NamedIdLists users = new();
        users.Add("staff", 77);
        CommandCheck byId = Manifest.Ungrouped["staff-only"].Checks![0];
        CommandCheck byList = Manifest.Ungrouped["staff-list"].Checks![0];

        Assert.Null(await byId(Context(5, 55), CancellationToken.None));
        Assert.NotNull(await byId(Context(5, 56), CancellationToken.None));
        Assert.Null(await byList(Context(5, 77, users: users), CancellationToken.None));
        Assert.NotNull(await byList(Context(5, 78, users: users), CancellationToken.None));
        Assert.Null(await byList(Context(0, 77, users: users), CancellationToken.None)); // works in DMs too
    }
}
