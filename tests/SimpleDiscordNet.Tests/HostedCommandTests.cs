using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A hosted client's commands, merged with the bot's own in the client's server, and who gets which interaction.</summary>
public sealed class HostedCommandTests : IAsyncLifetime
{
    private const ulong Guild = 10;
    private readonly FakeHostBackend _backend = new();
    private ServerHosting? _host;

    public HostedCommandTests()
    {
        _backend.Owner = [new ApplicationCommandDefinition { name = "status", type = 1, description = "The bot's own" }];
    }

    private ServerHosting Host => _host ?? throw new InvalidOperationException("Not started");

    public async Task InitializeAsync()
    {
        (_host, _) = await Cluster.StartOnFreePortAsync(url =>
        {
            ServerHosting host = new(new ServerHostingOptions { ListenAddress = url + "/" }, _backend, new NativeLogger(LogLevel.Warning));
            host.AddClient(ServerHosting.NewClientKey(), Guild);
            return host;
        }, host => host.StartAsync(CancellationToken.None), host => host.DisposeAsync());
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    private Task<RawRestResponse> Call(string method, string path, string body = "")
        => Host.CallAsync(Guild, method, path, string.Empty, Encoding.UTF8.GetBytes(body), "application/json", null, CancellationToken.None);

    private static string Text(RawRestResponse r) => Encoding.UTF8.GetString(r.Body);

    private static int Count(string list, string name) => list.Split($"\"name\":\"{name}\"").Length - 1;

    [Fact]
    public async Task A_clients_commands_are_merged_with_the_bots_own_and_it_sees_only_its_own()
    {
        RawRestResponse put = await Call("PUT", "/applications/900/commands", """[{"name":"play","description":"Plays","contexts":[0],"integration_types":[0]}]""");
        RawRestResponse list = await Call("GET", "/applications/900/commands");

        Assert.Equal(200, put.StatusCode);
        Assert.Equal(1, Count(_backend.LastCommandList, "status")); // the bot's command stays
        Assert.Equal(1, Count(_backend.LastCommandList, "play"));
        Assert.DoesNotContain("status", Text(list));                 // the client sees only its own
        Assert.Contains("play", Text(list));
        Assert.All(_backend.Calls.Where(c => c.Route.Contains("/commands")), c => Assert.Equal("/applications/900/guilds/10/commands", c.Route));
    }

    [Fact]
    public async Task On_a_name_clash_the_bot_wins_and_the_clients_other_commands_still_go_in()
    {
        RawRestResponse put = await Call("PUT", "/applications/900/commands", """[{"name":"status","description":"Mine"},{"name":"play","description":"Plays"}]""");
        RawRestResponse post = await Call("POST", "/applications/900/commands", """{"name":"status","description":"Again"}""");

        Assert.Equal(400, put.StatusCode);
        Assert.Contains("status", Text(put));
        Assert.Equal(1, Count(_backend.LastCommandList, "play"));
        Assert.Equal(1, Count(_backend.LastCommandList, "status"));
        Assert.Equal(400, post.StatusCode);
    }

    [Fact]
    public async Task A_client_can_change_and_delete_only_its_own_commands()
    {
        await Call("PUT", "/applications/900/commands", """[{"name":"play","description":"Plays"}]""");
        ulong play = _backend.CommandIds["play/1"];
        ulong status = _backend.CommandIds["status/1"];

        RawRestResponse patchOwner = await Call("PATCH", $"/applications/900/commands/{status}", """{"description":"Hijack"}""");
        RawRestResponse deleteOwner = await Call("DELETE", $"/applications/900/commands/{status}");
        RawRestResponse created = await Call("POST", "/applications/900/commands", """{"name":"stop","description":"Stops"}""");
        RawRestResponse patched = await Call("PATCH", $"/applications/900/commands/{play}", """{"description":"Plays louder"}""");
        RawRestResponse deleted = await Call("DELETE", $"/applications/900/commands/{play}");

        Assert.Equal(404, patchOwner.StatusCode);
        Assert.Equal(404, deleteOwner.StatusCode);
        Assert.Equal(201, created.StatusCode);
        Assert.Equal(200, patched.StatusCode);
        Assert.Equal(204, deleted.StatusCode);
        Assert.Equal(1, Count(_backend.LastCommandList, "status"));
        Assert.Equal(1, Count(_backend.LastCommandList, "stop"));
        Assert.Equal(0, Count(_backend.LastCommandList, "play"));
    }

    [Fact]
    public async Task The_bots_own_resend_keeps_the_clients_commands()
    {
        await Call("PUT", "/applications/900/commands", """[{"name":"play","description":"Plays"}]""");
        _backend.Owner = [new ApplicationCommandDefinition { name = "status", type = 1, description = "Changed" }, new ApplicationCommandDefinition { name = "help", type = 1, description = "Help" }];

        await _backend.Commands.SyncAsync(Guild, force: true, CancellationToken.None);

        Assert.Equal(1, Count(_backend.LastCommandList, "play"));
        Assert.Equal(1, Count(_backend.LastCommandList, "help"));
    }

    [Fact]
    public async Task After_a_restart_the_clients_commands_are_read_back_not_wiped()
    {
        // The server already holds the bot's command and the client's, from before the restart
        _backend.Replies["GET /applications/900/guilds/10/commands"] = (200, """[{"id":"1","name":"status","type":1,"description":"d"},{"id":"2","name":"play","type":1,"description":"d"}]""");

        await _backend.Commands.SyncAsync(Guild, force: true, CancellationToken.None);

        Assert.Equal(1, Count(_backend.LastCommandList, "play"));
        Assert.Equal(1, Count(_backend.LastCommandList, "status"));
    }

    private const string BeforeRestart = """[{"id":"1","name":"status","type":1,"description":"d"},{"id":"2","name":"play","type":1,"description":"d"},{"id":"3","name":"old-bot","type":1,"description":"removed from the bot"}]""";

    [Fact]
    public async Task After_a_restart_commands_read_back_keep_working_until_the_client_sends_its_list()
    {
        _backend.Replies["GET /applications/900/guilds/10/commands"] = (200, BeforeRestart);
        await _backend.Commands.SyncAsync(Guild, force: true, CancellationToken.None);
        Assert.Equal(1, Count(_backend.LastCommandList, "old-bot"));               // unclaimed: kept for now
        Assert.True(Host.IsClientInteraction(Guild, 2, _backend.CommandIds["play/1"], null));

        RawRestResponse put = await Call("PUT", "/applications/900/guilds/10/commands", """[{"name":"play","description":"Plays"}]""");

        Assert.Equal(200, put.StatusCode);
        Assert.Equal(1, Count(_backend.LastCommandList, "play"));
        Assert.Equal(1, Count(_backend.LastCommandList, "status"));
        Assert.Equal(0, Count(_backend.LastCommandList, "old-bot"));               // the client didn't send it: removed
    }

    [Fact]
    public async Task Commands_no_client_claimed_are_removed_when_the_window_ends()
    {
        _backend.Replies["GET /applications/900/guilds/10/commands"] = (200, BeforeRestart);
        await _backend.Commands.SyncAsync(Guild, force: true, CancellationToken.None);

        await _backend.Commands.ExpireUnclaimedAsync(CancellationToken.None);
        await _backend.Commands.SyncAsync(Guild, force: false, CancellationToken.None);

        Assert.Equal(0, Count(_backend.LastCommandList, "old-bot"));
        Assert.Equal(0, Count(_backend.LastCommandList, "play"));
        Assert.Equal(1, Count(_backend.LastCommandList, "status"));

        await Call("PUT", "/applications/900/guilds/10/commands", """[{"name":"play","description":"Plays"}]"""); // the client comes back
        Assert.Equal(1, Count(_backend.LastCommandList, "play"));
    }

    [Fact]
    public async Task Commands_read_back_after_the_window_are_removed_at_once()
    {
        _backend.Replies["GET /applications/900/guilds/10/commands"] = (200, BeforeRestart);
        _backend.Commands.ClaimDeadline = DateTimeOffset.MinValue;

        await _backend.Commands.SyncAsync(Guild, force: true, CancellationToken.None);

        Assert.Equal(0, Count(_backend.LastCommandList, "old-bot"));
        Assert.Equal(0, Count(_backend.LastCommandList, "play"));
        Assert.Equal(1, Count(_backend.LastCommandList, "status"));
    }

    [Fact]
    public async Task A_client_cannot_take_a_name_the_bot_uses_globally()
    {
        _backend.Global = [new ApplicationCommandDefinition { name = "help", type = 1, description = "The bot's global help" }];

        RawRestResponse post = await Call("POST", "/applications/900/commands", """{"name":"help","description":"Mine"}""");

        Assert.Equal(400, post.StatusCode);
        Assert.Equal(0, Count(_backend.LastCommandList, "help")); // never added to the server's list
    }

    [Fact]
    public async Task Interactions_go_to_whoever_owns_the_command_or_button()
    {
        await Call("PUT", "/applications/900/commands", """[{"name":"play","description":"Plays"}]""");
        _backend.OwnerComponents.Add("bot:refresh");

        Assert.True(Host.IsClientInteraction(Guild, 2, _backend.CommandIds["play/1"], null));
        Assert.True(Host.IsClientInteraction(Guild, 4, _backend.CommandIds["play/1"], null));
        Assert.False(Host.IsClientInteraction(Guild, 2, _backend.CommandIds["status/1"], null));
        Assert.True(Host.IsClientInteraction(Guild, 3, 0, "client:button"));
        Assert.False(Host.IsClientInteraction(Guild, 3, 0, "bot:refresh"));
        Assert.False(Host.IsClientInteraction(20, 2, _backend.CommandIds["play/1"], null)); // not a hosted server
    }

    [Fact]
    public async Task An_unchanged_list_is_not_sent_again()
    {
        _backend.Hosted = false;
        int before = _backend.Calls.Count(c => c.Method == "PUT" && c.Guild == 30);
        RawRestResponse first = await _backend.Commands.SyncAsync(30, force: false, CancellationToken.None);
        int puts = _backend.Calls.Count(c => c.Method == "PUT" && c.Guild == 30);
        RawRestResponse again = await _backend.Commands.SyncAsync(30, force: false, CancellationToken.None);

        // The first sync sent the list, so the second has something to compare with
        Assert.Equal(200, first.StatusCode);
        Assert.Equal(before + 1, puts);
        Assert.Equal(204, again.StatusCode);
        Assert.Equal(puts, _backend.Calls.Count(c => c.Method == "PUT" && c.Guild == 30));
    }

    [Fact]
    public void Commands_can_be_limited_to_server_lists_and_the_lists_are_not_sent_to_Discord()
    {
        ApplicationCommandDefinition limited = new() { name = "admin", description = "d", ServerLists = ["staff"], Global = true };
        ApplicationCommandDefinition everywhere = new() { name = "ping", description = "d" };
        SimpleDiscordNet.Commands.NamedIdLists lists = new();
        lists.Set("staff", [5, 6]);

        Assert.True(limited.IsFor(5, lists));
        Assert.False(limited.IsFor(7, lists));
        Assert.False(limited.IsFor(5, null));
        Assert.True(everywhere.IsFor(7, null));
        string json = JsonSerializer.Serialize(limited, SimpleDiscordNet.Serialization.DiscordJsonContext.Default.ApplicationCommandDefinition);
        Assert.DoesNotContain("ServerLists", json);
        Assert.DoesNotContain("Global", json);
    }
}
