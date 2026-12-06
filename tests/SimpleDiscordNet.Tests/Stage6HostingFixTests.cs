using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Clients for tests that talk to a loopback server: they never use the process's default proxy (HTTP_PROXY, ALL_PROXY
/// or the system's), so the traffic stays on this machine and a proxy setting can't fail a test.
/// </summary>
internal static class LoopbackClients
{
    /// <summary>A handler that goes straight to the address.</summary>
    public static SocketsHttpHandler Handler() => new() { UseProxy = false };

    public static HttpClient Http() => new(Handler());

    public static ClientWebSocket Socket()
    {
        ClientWebSocket socket = new();
        socket.Options.Proxy = null;
        return socket;
    }
}

/// <summary>Round-6 fixes to hosting and the web server.</summary>
public sealed class Stage6HostingFixTests : IAsyncLifetime
{
    private const ulong Guild = 10;
    private readonly FakeHostBackend _backend = new();
    private ServerHosting? _host;

    public async Task InitializeAsync()
    {
        _backend.Owner = [new ApplicationCommandDefinition { name = "status", type = 1, description = "The bot's own" }];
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
        => _host!.CallAsync(Guild, method, path, string.Empty, Encoding.UTF8.GetBytes(body), "application/json", null, CancellationToken.None);

    private static string[] Names(RawRestResponse list)
    {
        using JsonDocument doc = JsonDocument.Parse(list.Body);
        return [.. doc.RootElement.EnumerateArray().Select(c => c.GetProperty("name").GetString()!).Order(StringComparer.Ordinal)];
    }

    // ----- A5-1: a PATCH can't rename a command onto another one of the client's and delete it -----

    [Fact]
    public async Task A5_1_a_patch_renaming_a_command_onto_another_of_the_clients_is_refused_and_changes_nothing()
    {
        await Call("PUT", "/applications/900/commands", """[{"name":"play","description":"Plays"},{"name":"stop","description":"Stops"}]""");
        ulong play = _backend.CommandIds["play/1"];
        string sentBefore = _backend.LastCommandList;

        RawRestResponse patched = await Call("PATCH", $"/applications/900/commands/{play}", """{"name":"stop"}""");

        Assert.Equal(400, patched.StatusCode);
        Assert.Contains("50035", Encoding.UTF8.GetString(patched.Body), StringComparison.Ordinal);
        Assert.Equal(["play", "stop"], Names(await Call("GET", "/applications/900/commands"))); // both are still there
        Assert.Equal(sentBefore, _backend.LastCommandList); // and nothing was sent to Discord for it
    }

    [Fact]
    public async Task A5_1_a_patch_to_a_free_name_and_a_post_over_an_existing_name_still_work()
    {
        await Call("PUT", "/applications/900/commands", """[{"name":"play","description":"Plays"},{"name":"stop","description":"Stops"}]""");
        ulong play = _backend.CommandIds["play/1"];

        RawRestResponse renamed = await Call("PATCH", $"/applications/900/commands/{play}", """{"name":"halt"}""");
        RawRestResponse overwritten = await Call("POST", "/applications/900/commands", """{"name":"stop","description":"Stops again"}""");

        Assert.Equal(200, renamed.StatusCode);
        Assert.Equal(200, overwritten.StatusCode); // Discord's POST replaces a command with the same name
        Assert.Equal(["halt", "stop"], Names(await Call("GET", "/applications/900/commands")));
    }

    // ----- A5-2: a code that can't be an invite's is refused before it is looked up and kept -----

    [Theory]
    [InlineData("abcDEF-123_x", true)]
    [InlineData("ab!cd", false)]
    [InlineData("a.b", false)]
    public async Task A5_2_a_code_outside_an_invites_shape_is_refused_without_a_lookup(string code, bool looked)
    {
        int lookups = 0;
        HostRouteGuard guard = new(() => 900, (_, _, _) => ValueTask.FromResult<ulong?>(10), (_, _, _, _) => ValueTask.FromResult<ulong?>(10),
            (_, _, _) => { lookups++; return ValueTask.FromResult<ulong?>(10); }, _ => null);

        GuardResult result = await guard.CheckAsync(10, "DELETE", "/invites/" + code, ReadOnlyMemory<byte>.Empty, null, CancellationToken.None);

        Assert.Equal(looked ? 1 : 0, lookups);
        Assert.Equal(looked ? GuardOutcome.Forward : GuardOutcome.Deny, result.Outcome);
    }

    [Fact]
    public async Task A5_2_a_very_long_code_is_refused_without_a_lookup_and_a_64_character_one_is_looked_up()
    {
        int lookups = 0;
        HostRouteGuard guard = new(() => 900, (_, _, _) => ValueTask.FromResult<ulong?>(10), (_, _, _, _) => ValueTask.FromResult<ulong?>(10),
            (_, _, _) => { lookups++; return ValueTask.FromResult<ulong?>(10); }, _ => null);

        GuardResult longCode = await guard.CheckAsync(10, "DELETE", "/invites/" + new string('a', 65), ReadOnlyMemory<byte>.Empty, null, CancellationToken.None);
        Assert.Equal(GuardOutcome.Deny, longCode.Outcome);
        Assert.Equal(0, lookups);

        GuardResult limit = await guard.CheckAsync(10, "DELETE", "/invites/" + new string('a', 64), ReadOnlyMemory<byte>.Empty, null, CancellationToken.None);
        Assert.Equal(GuardOutcome.Forward, limit.Outcome);
        Assert.Equal(1, lookups);
    }

    // ----- A5-3: a "pending" answer that outlasts the wait isn't blamed on something on the way -----

    private sealed class PendingForever : DelegatingHandler
    {
        public PendingForever() : base(LoopbackClients.Handler()) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith(HostEncryption.CallRoute, StringComparison.Ordinal))
                return base.SendAsync(request, cancellationToken);
            HttpResponseMessage answer = new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            answer.Headers.TryAddWithoutValidation(HostEncryption.ErrorHeader, HostEncryption.PendingError);
            answer.Headers.TryAddWithoutValidation("Retry-After", "1");
            return Task.FromResult(answer);
        }
    }

    [Fact]
    public async Task A5_3_a_pending_answer_for_the_whole_wait_says_the_host_hasnt_worked_out_the_ID()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rig.Host.RestAddress, null)!;
        encryption.HeldBackWait = TimeSpan.Zero; // gives up at the first answer
        encryption.Delay = (_, _) => Task.CompletedTask;
        using HttpClient http = new(HostEncryptionClient.Handler(encryption, new PendingForever()));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + rig.Key);

        HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() => http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody("""{"content":"hi"}""")));

        Assert.Contains("has not yet worked out this client's ID", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("something on the way", failure.Message, StringComparison.Ordinal);
        Assert.Contains("may or may not", failure.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
    }

    // ----- WebServerRequest: no "100 Continue" for a body the server then refuses with 503 -----

    [Fact]
    public async Task A5_notes_a_body_refused_for_room_is_answered_503_without_a_100_Continue_first()
    {
        await using WebServer server = new("http://127.0.0.1:0/", null, async (request, _) =>
        {
            byte[]? body = await request.ReadBodyAsync(1_000_000);
            await request.RespondAsync(body is null ? 413 : 200, ReadOnlyMemory<byte>.Empty, null);
        }, null, new WebServerLimits { MaxBodyBytesInFlight = 1024 });
        server.Start();

        string reply = await Stage1.RawAsync(server.Port, "POST /x HTTP/1.1\r\nHost: x\r\nContent-Length: 200000\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 503", reply, StringComparison.Ordinal);
        Assert.DoesNotContain("100 Continue", reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A5_notes_a_chunked_body_refused_for_room_is_answered_503_without_a_100_Continue_first()
    {
        await using WebServer server = new("http://127.0.0.1:0/", null, async (request, _) =>
        {
            byte[]? body = await request.ReadBodyAsync(1_000_000);
            await request.RespondAsync(body is null ? 413 : 200, ReadOnlyMemory<byte>.Empty, null);
        }, null, new WebServerLimits { MaxBodyBytesInFlight = 1024 });
        server.Start();

        string reply = await Stage1.RawAsync(server.Port, "POST /x HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 503", reply, StringComparison.Ordinal);
        Assert.DoesNotContain("100 Continue", reply, StringComparison.Ordinal);
    }

    // ----- Tests that refused for another reason than the one they name -----

    [Fact]
    public void Mi3_an_address_with_user_info_is_refused_for_its_user_info()
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() => ListenAddress.Parse("http://user@127.0.0.1:80/"));

        Assert.Contains("must be just the scheme, host and port", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Mi3_a_bare_CR_in_a_header_is_refused_by_the_line_ending_rule()
    {
        Assert.False(HttpRequestHead.TryParse(Encoding.Latin1.GetBytes("GET / HTTP/1.1\r\nHost: x\rY: z"), 100, out _, out int status, out string? error));

        Assert.Equal(400, status);
        Assert.Equal("Bare CR", error);
    }
}
