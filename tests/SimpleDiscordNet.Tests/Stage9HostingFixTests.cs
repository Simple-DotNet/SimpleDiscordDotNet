using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Rest;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-9 fixes to hosting: a replayed hello doesn't use up a client's hellos, an emoji change that throws still drops the
/// list copy, a second DisposeAsync waits for the first, a removed client's command call sends nothing, a refused command
/// listing isn't a 500, and one server's application call can't fail another server's client.
/// </summary>
public sealed class Stage9HostingFixTests
{
    // ----- H-1: only a hello with a new nonce counts against the client's hellos a minute -----

    private static async Task<(ServerHosting Host, string Key)> HostWithClientAsync()
    {
        ServerHosting host = new(new ServerHostingOptions { ListenAddress = "http://127.0.0.1:0/" }, new FakeHostBackend(), new NativeLogger(LogLevel.Warning));
        try
        {
            string key = ServerHosting.NewClientKey();
            host.AddClient(key, 10);
            await PlainHost.WaitForEncryptionIdsAsync(host);
            return (host, key);
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>A hello signed with the client's key, fresh, with a new nonce and a new key pair.</summary>
    private static byte[] NewHello(string key, string kind = HostEncryption.Rest)
    {
        (string id, byte[] signingKey) = HostEncryption.ClientCredentials(key);
        using ECDiffieHellman own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return HostEncryption.WriteHello(kind, id, own.PublicKey.ExportSubjectPublicKeyInfo(), HostEncryption.NowMs(), HostEncryption.NewNonce(), signingKey);
    }

    [Fact]
    public async Task H1_replaying_one_hello_does_not_use_up_the_clients_hellos()
    {
        (ServerHosting host, string key) = await HostWithClientAsync();
        await using (host)
        {
            long now = 1_000_000;
            host.Encryption.Ticks = () => Volatile.Read(ref now);
            byte[] recorded = NewHello(key);
            Assert.NotNull(host.Encryption.Accept(recorded, HostEncryption.Rest, out _)); // the real client's hello: 1 of its minute

            // An eavesdropper sends the same bytes again and again: each is refused as a replay, and none counts
            for (int i = 0; i < 2 * HostEncryptionSessions.HelloLimitPerMinute; i++)
                Assert.Null(host.Encryption.Accept(recorded, HostEncryption.Rest, out _));

            // The client still has all the rest of its hellos: exactly the limit in all, then the next is refused
            for (int i = 1; i < HostEncryptionSessions.HelloLimitPerMinute; i++)
                Assert.NotNull(host.Encryption.Accept(NewHello(key), HostEncryption.Rest, out _));
            Assert.Null(host.Encryption.Accept(NewHello(key), HostEncryption.Rest, out _));
            Assert.Null(host.Encryption.Accept(recorded, HostEncryption.Rest, out _)); // still a replay, at the limit too
        }
    }

    [Fact]
    public async Task H1_a_hello_refused_for_the_limit_is_not_remembered_so_the_limit_still_bounds_what_is_kept()
    {
        (ServerHosting host, string key) = await HostWithClientAsync();
        await using (host)
        {
            long now = 1_000_000;
            host.Encryption.Ticks = () => Volatile.Read(ref now);
            for (int i = 0; i < HostEncryptionSessions.HelloLimitPerMinute; i++) Assert.NotNull(host.Encryption.Accept(NewHello(key), HostEncryption.Rest, out _));
            byte[] over = NewHello(key);
            Assert.Null(host.Encryption.Accept(over, HostEncryption.Rest, out _)); // over the limit

            // Its nonce wasn't kept, so the same hello is taken once the minute is over (it is still fresh)
            Volatile.Write(ref now, now + 61_000);
            Assert.NotNull(host.Encryption.Accept(over, HostEncryption.Rest, out _));
            Assert.Null(host.Encryption.Accept(over, HostEncryption.Rest, out _)); // and then it is a replay
        }
    }

    // ----- H-2: an emoji change that throws after Discord may have applied it still drops the list copy -----

    private const string OneEmoji = """{"items":[{"id":"1003","name":"c1_party","animated":false}]}""";

    [Theory]
    [InlineData("POST", "/", """{"name":"made","image":"data:image/png;base64,AAAA"}""")]
    [InlineData("PATCH", "/1003", """{"name":"fiesta"}""")]
    [InlineData("DELETE", "/1003", "")]
    public async Task H2_an_emoji_change_that_throws_is_followed_by_a_new_read_of_the_list(string method, string route, string body)
    {
        await using HostRig rig = await HostRig.StartAsync();
        string key = ServerHosting.NewClientKey();
        rig.Host.AddClient(key, HostRig.Guild + 1, "A", emojis: new HostedClientEmojis("c1"));
        HostedClient client = rig.Host.FindClient(key)!;
        int lists = 0;
        HostEmojis emojis = new(
            (_, verb, _, _, _, _) =>
            {
                if (verb != HttpMethod.Get) throw new TaskCanceledException("Cancelled after Discord may have applied the change.");
                Interlocked.Increment(ref lists);
                return Task.FromResult(new RawRestResponse { StatusCode = 200, Body = Encoding.UTF8.GetBytes(OneEmoji), ContentType = "application/json" });
            },
            () => 900, [], new NativeLogger(LogLevel.Warning));
        Task<RawRestResponse> Read() => emojis.CallAsync(HostRig.Guild + 1, client, "GET", "/1003", default, null, CancellationToken.None);

        await Read();
        await Read();
        Assert.Equal(1, lists); // the copy is used

        await Assert.ThrowsAsync<TaskCanceledException>(() => emojis.CallAsync(HostRig.Guild + 1, client, method, route, Encoding.UTF8.GetBytes(body), "application/json", CancellationToken.None));
        int afterChange = Volatile.Read(ref lists); // the change read the list fresh itself, before it threw
        await Read();

        Assert.Equal(afterChange + 1, Volatile.Read(ref lists)); // the copy was dropped: the list is read again
    }

    // ----- H-7 (1): the two steps of the emoji list race, one at a time -----

    private static HostEmojis ListOf(Func<int> world, Func<Task>? beforeReply = null)
        => new(
            async (_, _, _, _, _, _) =>
            {
                int seen = world(); // what Discord says when the read starts
                if (beforeReply is not null) await beforeReply();
                return new RawRestResponse { StatusCode = 200, Body = Encoding.UTF8.GetBytes($$"""{"items":[{"id":"1003","name":"c1_a","w":{{seen}}}]}"""), ContentType = "application/json" };
            },
            () => 900, [], new NativeLogger(LogLevel.Warning));

    private static async Task<int> ReadWorldAsync(HostEmojis emojis, HostedClient client)
    {
        RawRestResponse reply = await emojis.CallAsync(HostRig.Guild + 1, client, "GET", "/1003", default, null, CancellationToken.None);
        return Json.Parse(Encoding.UTF8.GetString(reply.Body)).GetProperty("w").GetInt32();
    }

    private static async Task<(HostRig Rig, HostedClient Client)> EmojiClientAsync()
    {
        HostRig rig = await HostRig.StartAsync();
        string key = ServerHosting.NewClientKey();
        rig.Host.AddClient(key, HostRig.Guild + 1, "A", emojis: new HostedClientEmojis("c1"));
        return (rig, rig.Host.FindClient(key)!);
    }

    [Fact]
    public async Task H7_a_list_read_while_a_change_was_made_is_not_kept()
    {
        (HostRig rig, HostedClient client) = await EmojiClientAsync();
        await using (rig)
        {
            int world = 0, reads = 0;
            TaskCompletionSource inRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HostEmojis emojis = ListOf(() => Volatile.Read(ref world), async () =>
            {
                // Only the first read is held (a later one runs on without waiting)
                if (Interlocked.Increment(ref reads) != 1) return;
                inRead.SetResult();
                await release.Task;
            });

            Task<int> first = ReadWorldAsync(emojis, client);
            await inRead.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Volatile.Write(ref world, 1); // Discord changes the list while the read is on its way, and the host is told
            emojis.Changed();
            release.SetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(15)); // the read that was under way answers its own caller

            // It was read before the change, so it isn't kept: the next call reads again and sees the change
            Assert.Equal(1, await ReadWorldAsync(emojis, client));
            Assert.Equal(2, Volatile.Read(ref reads));
        }
    }

    [Fact]
    public async Task H7_a_change_that_comes_between_the_check_and_the_keeping_of_a_read_list_drops_it_after_it_is_kept()
    {
        (HostRig rig, HostedClient client) = await EmojiClientAsync();
        await using (rig)
        {
            int world = 0, reads = 0;
            Task? changing = null;
            HostEmojis emojis = ListOf(() => Volatile.Read(ref world));
            // Runs after the version check passed and before the list is kept. A change made there on another thread must wait
            // for the lock the keeping holds (the fix), and so drops the list after it is kept; without that lock it runs at
            // once, and the stale list is kept after it. The wait can only end early when the change is not held back, so
            // time is used for nothing but to see that: a slow machine can make the test miss the bug, never fail
            emojis.BeforeKeeping = () =>
            {
                Interlocked.Increment(ref reads);
                changing = Task.Run(emojis.Changed);
                changing.Wait(TimeSpan.FromSeconds(2));
            };

            Assert.Equal(0, await ReadWorldAsync(emojis, client));
            await changing!.WaitAsync(TimeSpan.FromSeconds(15));
            Volatile.Write(ref world, 1);
            emojis.BeforeKeeping = null;

            // The change came after the read was checked: whatever was kept is gone, so this reads again
            Assert.Equal(1, await ReadWorldAsync(emojis, client));
            Assert.Equal(1, Volatile.Read(ref reads));
        }
    }

    // ----- H-3: a second DisposeAsync returns only when the first has finished stopping -----

    [Fact]
    public async Task H3_a_second_DisposeAsync_waits_for_the_first()
    {
        await using HostRig rig = await HostRig.StartAsync();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = call => call == "GET /users/@me" ? release.Task : Task.CompletedTask;
        using System.Net.WebSockets.ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        // The login is held, so the connection stays until it is released: the first stop can't be finished meanwhile
        await HostRig.WaitUntil(() => rig.Backend.Calls.Any(c => c.Route == "/users/@me"));

        ValueTask first = rig.Host.DisposeAsync();
        ValueTask second = rig.Host.DisposeAsync();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted); // it used to return at once

        release.SetResult();
        await first.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await second.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(rig.Host.Stopping);
        Assert.Equal(0, rig.Host.TrackedConnections); // nothing is left to finish once the second returned
    }

    // ----- H-4: a call from a client that was removed sends nothing -----

    private static readonly byte[] Play = Encoding.UTF8.GetBytes("""{"name":"play","description":"Plays"}""");

    [Fact]
    public async Task H4_a_command_call_of_a_client_removed_after_its_lookup_is_refused_and_sends_nothing()
    {
        await using HostRig rig = await HostRig.StartAsync();
        HostedClient client = rig.Host.FindClient(rig.Key)!; // found, as the host's REST handler does before the call is made
        Assert.True(rig.Host.RemoveClient(rig.Key));

        RawRestResponse reply = await rig.Host.CallAsync(HostRig.Guild, "POST", "/applications/900/guilds/10/commands", string.Empty, Play, "application/json", null, CancellationToken.None,
            fromClient: true, client);

        Assert.Equal(401, reply.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route.EndsWith("/commands", StringComparison.Ordinal));
    }

    [Fact]
    public async Task H4_a_call_that_waits_its_turn_on_the_server_is_refused_when_its_client_was_removed_meanwhile()
    {
        FakeHostBackend backend = new();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BeforeReply = call => call == "GET /applications/900/guilds/10/commands" ? release.Task : Task.CompletedTask;
        bool removed = false;

        // The first call holds the server's turn while it reads the server's list
        Task<RawRestResponse> holding = backend.Commands.ClientCallAsync(HostRig.Guild, "GET", "", default, CancellationToken.None, null, () => Volatile.Read(ref removed));
        await HostRig.WaitUntil(() => backend.Calls.Any(c => c.Route == "/applications/900/guilds/10/commands"));
        Task<RawRestResponse> waiting = backend.Commands.ClientCallAsync(HostRig.Guild, "POST", "", Play, CancellationToken.None, null, () => Volatile.Read(ref removed));
        Volatile.Write(ref removed, true); // removed while the second call waits (or just before it asks)
        release.SetResult();

        Assert.Equal(401, (await waiting.WaitAsync(TimeSpan.FromSeconds(15))).StatusCode);
        await holding.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.DoesNotContain(backend.Calls, c => c.Method == "PUT");
    }

    // ----- H-5: a refused command listing is answered with Discord's status or 502, not logged as an error -----

    [Theory]
    [InlineData(500, 502)]
    [InlineData(503, 502)]
    [InlineData(401, 502)]
    [InlineData(403, 403)]
    [InlineData(404, 404)]
    public async Task H5_a_command_listing_that_Discord_refuses_is_not_a_500_or_an_error_in_the_log(int discordStatus, int expected)
    {
        ConcurrentQueue<LogMessage> logs = new();
        await using HostRig rig = await HostRig.StartAsync(logger: new NativeLogger(LogLevel.Debug, logs.Enqueue));
        rig.Backend.Replies["GET /applications/900/guilds/10/commands"] = (discordStatus, """{"message":"no","code":0}""");
        using HttpClient http = rig.Http();

        using HttpResponseMessage reply = await http.GetAsync(rig.Host.RestAddress + "/applications/900/guilds/10/commands");

        Assert.Equal(expected, (int)reply.StatusCode);
        Assert.DoesNotContain(logs, m => m.Level >= LogLevel.Error);
    }

    // ----- H-6: one server's application call can't fail another server's client -----

    [Fact]
    public async Task H6_a_cap_refusing_one_servers_application_call_does_not_fail_another_servers_client()
    {
        await using HostRig rig = await HostRig.StartAsync();
        string otherKey = ServerHosting.NewClientKey();
        rig.Host.AddClient(otherKey, 11, "Other");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int held = 0;
        // Server 10's call is held, then refused by its own budget's cap; server 11's budget has room
        rig.Backend.BeforeReply = call => call == "GET /applications/@me" && Interlocked.Increment(ref held) == 1 ? release.Task : Task.CompletedTask;
        rig.Backend.ThrowsFor = (guild, call) => guild == 10 && call == "GET /applications/@me" ? new RestCallDroppedException("The server's cap is full.") : null;
        using HttpClient first = rig.Http();
        using HttpClient second = Stage1.Http(otherKey);

        Task<HttpResponseMessage> firstReply = first.GetAsync(rig.Host.RestAddress + "/applications/@me");
        await HostRig.WaitUntil(() => rig.Backend.Calls.Any(c => c.Guild == 10 && c.Route == "/applications/@me"));
        using HttpResponseMessage secondReply = await second.GetAsync(rig.Host.RestAddress + "/applications/@me").WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(HttpStatusCode.OK, secondReply.StatusCode); // it made its own call, under its own budget
        Assert.Contains(rig.Backend.Calls, c => c.Guild == 11 && c.Route == "/applications/@me");
        release.SetResult();
        using HttpResponseMessage refused = await firstReply.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
    }
}
