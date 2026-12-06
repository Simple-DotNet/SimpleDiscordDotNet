using System.Net;
using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Entities;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>The startup setting (Global or PerServer), [Global], and the global list the bot sends.</summary>
[Collection(nameof(StaticEventsCollection))]
public sealed class CommandRegistrationTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private DiscordBot Bot(Action<DiscordBot.Builder>? configure = null)
    {
        DiscordBot.Builder builder = DiscordBot.NewBuilder().WithToken("x");
        configure?.Invoke(builder);
        DiscordBot bot = builder.Build();
        // Disposes the bot's own client (its rate limiter's timers); the bot disposes the fixture's on stop, and the fixture
        // does again, which is harmless: RateLimiter.Dispose ignores a second call
        bot.UseRestForTests(_rest.Rest, "900");
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        return bot;
    }

    private string[] SentNames()
    {
        using JsonDocument doc = JsonDocument.Parse(_rest.Handler.LastBody!);
        return [.. doc.RootElement.EnumerateArray().Select(static c => c.GetProperty("name").GetString()!)];
    }

    [Fact]
    public async Task The_global_list_holds_the_global_commands_with_their_contexts()
    {
        using DiscordBot bot = Bot();

        await bot.SyncGlobalCommandsAsync();

        Assert.Equal("/applications/900/commands", _rest.Handler.Requests[^1].RequestUri!.AbsolutePath.Replace("/api/v10", string.Empty));
        string[] names = SentNames();
        Assert.Contains("numbers", names);      // unlimited, Global is the default
        Assert.Contains("dms-too", names);      // [Global(AllowDMs = true)]
        Assert.DoesNotContain("paid-play", names); // limited by [ServerList]: per server only
        using JsonDocument doc = JsonDocument.Parse(_rest.Handler.LastBody!);
        JsonElement dms = doc.RootElement.EnumerateArray().Single(static c => c.GetProperty("name").GetString() == "dms-too");
        Assert.Equal([0, 1], dms.GetProperty("contexts").EnumerateArray().Select(static v => v.GetInt32()));
        JsonElement numbers = doc.RootElement.EnumerateArray().Single(static c => c.GetProperty("name").GetString() == "numbers");
        Assert.Equal([0], numbers.GetProperty("contexts").EnumerateArray().Select(static v => v.GetInt32()));
    }

    [Fact]
    public async Task In_per_server_mode_only_Global_commands_are_in_the_global_list()
    {
        using DiscordBot bot = Bot(b => b.WithCommandRegistration(CommandRegistration.PerServer));

        await bot.SyncGlobalCommandsAsync();

        string[] names = SentNames();
        Assert.Contains("dms-too", names);
        Assert.Contains("server-only", names);
        Assert.Contains("anywhere", names);     // [UserInstallable] is global
        Assert.DoesNotContain("numbers", names);
        Assert.Contains(bot.GeneratedForGuild(5), c => c.name == "numbers");
        Assert.DoesNotContain(bot.GeneratedForGuild(5), c => c.name == "dms-too");
    }

    /// <summary>The bot's own sync, as at start and when commands change: sends the list only if it changed since last sent.</summary>
    private static Task<RawRestResponse?> SyncIfChangedAsync(DiscordBot bot)
        => (Task<RawRestResponse?>)typeof(DiscordBot).GetMethod("SyncGlobalListAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(bot, [false, CancellationToken.None])!;

    [Fact]
    public async Task An_unchanged_global_list_is_not_sent_again_unless_asked()
    {
        using DiscordBot bot = Bot();
        RawRestResponse? first = await SyncIfChangedAsync(bot); // never sent: sent
        Assert.Equal(200, first?.StatusCode);
        int sent = _rest.Handler.Requests.Count;

        RawRestResponse? unchanged = await SyncIfChangedAsync(bot); // not asked, and nothing changed: not sent
        Assert.Null(unchanged);
        Assert.Equal(sent, _rest.Handler.Requests.Count);

        await bot.SyncGlobalCommandsAsync(); // asked: sent again
        Assert.Equal(sent + 1, _rest.Handler.Requests.Count);
    }

    [Fact]
    public async Task A_refused_global_list_is_sent_again_on_the_next_sync()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"message":"Invalid Form Body","code":50035}""") };
        Assert.Equal(400, (await SyncIfChangedAsync(bot))?.StatusCode);
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };

        RawRestResponse? retried = await SyncIfChangedAsync(bot); // the refused list was never taken, so it isn't "unchanged"

        Assert.Equal(200, retried?.StatusCode);
        Assert.Equal(2, _rest.Handler.Requests.Count);
    }

    [Fact]
    public async Task A_bot_for_one_server_has_no_global_list()
    {
        using DiscordBot bot = Bot(b => b.ForServer(10));

        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.SyncGlobalCommandsAsync());
        await Assert.ThrowsAsync<ArgumentException>(() => bot.SyncSlashCommandsAsync(["20"]));
        Assert.Empty(bot.GlobalDefinitions());
        Assert.Contains(bot.GeneratedForGuild(10), c => c.name == "dms-too"); // [Global] has no effect there
        Assert.Empty(_rest.Handler.Requests);
    }

    [Fact]
    public async Task A_refused_global_list_is_reported()
    {
        using DiscordBot bot = Bot();
        _rest.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"message":"Invalid Form Body","code":50035}""") };

        await Assert.ThrowsAsync<HttpRequestException>(() => bot.SyncGlobalCommandsAsync());
    }

    [Fact]
    public void An_unknown_setting_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscordBot.NewBuilder().WithCommandRegistration((CommandRegistration)7));
    }
}
