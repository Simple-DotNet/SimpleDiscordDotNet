using System.Net;
using System.Reflection;
using System.Text.Json;
using SimpleDiscordNet.Commands;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>The startup setting (Global or PerServer), [Global], and the global list the bot sends.</summary>
public sealed class CommandRegistrationTests : IDisposable
{
    private readonly RestFixture _rest = new();

    public void Dispose() => _rest.Dispose();

    private DiscordBot Bot(Action<DiscordBot.Builder>? configure = null)
    {
        DiscordBot.Builder builder = DiscordBot.NewBuilder().WithToken("x");
        configure?.Invoke(builder);
        DiscordBot bot = builder.Build();
        typeof(DiscordBot).GetField("_rest", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bot, _rest.Rest);
        typeof(DiscordBot).GetField("_applicationId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bot, "900");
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

    [Fact]
    public async Task An_unchanged_global_list_is_not_sent_again_unless_asked()
    {
        using DiscordBot bot = Bot();
        await bot.SyncGlobalCommandsAsync();
        int sent = _rest.Handler.Requests.Count;

        await bot.SyncGlobalCommandsAsync(); // asked: sent again

        Assert.Equal(sent + 1, _rest.Handler.Requests.Count);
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
