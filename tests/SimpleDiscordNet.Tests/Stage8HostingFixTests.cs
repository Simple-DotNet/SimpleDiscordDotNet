using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-8 fixes to hosting: a hosted client never sees the emoji uploader's account, can't use the library's own member
/// request nonce, the encryption handshake caps its wait, hellos are bounded per client, the emoji list copy can't be
/// kept stale, and a request sent before READY doesn't stop the heartbeats being answered.
/// </summary>
public sealed class Stage8HostingFixTests
{
    // ----- H-1: the emoji's user object is never passed on -----

    private const string UserObject = """{"id":"777","username":"the-owner","avatar":"abc","discriminator":"0"}""";

    private static readonly string Emojis = $$"""
        {"items":[
          {"id":"1001","name":"general","animated":false,"user":{{UserObject}}},
          {"id":"1003","name":"c1_party","animated":false,"user":{{UserObject}}}]}
        """;

    private static async Task<(HostRig Rig, string Key)> EmojiRigAsync()
    {
        HostRig rig = await HostRig.StartAsync(o => o with { SharedEmojiIds = [1001] });
        try
        {
            rig.Backend.Replies["GET /applications/900/emojis"] = (200, Emojis);
            rig.Backend.Replies["POST /applications/900/emojis"] = (201, $$"""{"id":"1006","name":"c1_made","user":{{UserObject}}}""");
            rig.Backend.Replies["PATCH /applications/900/emojis/1003"] = (200, $$"""{"id":"1003","name":"c1_fiesta","user":{{UserObject}}}""");
            string key = ServerHosting.NewClientKey();
            rig.Host.AddClient(key, HostRig.Guild + 1, "A", emojis: new HostedClientEmojis("c1"));
            return (rig, key);
        }
        catch
        {
            await rig.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public async Task H1_a_clients_emoji_replies_carry_no_user_object()
    {
        (HostRig rig, string key) = await EmojiRigAsync();
        await using (rig)
        {
            using HttpClient http = Stage1.Http(key);
            string route = rig.Host.RestAddress + "/applications/900/emojis";
            string list = await http.GetStringAsync(route);
            string one = await http.GetStringAsync(route + "/1003");
            using HttpResponseMessage made = await http.PostAsync(route, Stage1.JsonBody("""{"name":"made","image":"data:image/png;base64,AAAA"}"""));
            using HttpResponseMessage renamed = await http.PatchAsync(route + "/1003", Stage1.JsonBody("""{"name":"fiesta"}"""));

            // The other fields stay
            Assert.Equal(["1001", "1003"], Json.Parse(list).GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
            Assert.Equal("c1_party", Json.Parse(one).GetProperty("name").GetString());
            Assert.Equal(HttpStatusCode.Created, made.StatusCode);
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
            string madeBody = await made.Content.ReadAsStringAsync();
            string renamedBody = await renamed.Content.ReadAsStringAsync();
            Assert.Equal("c1_made", Json.Parse(madeBody).GetProperty("name").GetString());
            Assert.Equal("c1_fiesta", Json.Parse(renamedBody).GetProperty("name").GetString());
            foreach (string body in new[] { list, one, madeBody, renamedBody })
            {
                Assert.DoesNotContain("\"user\"", body, StringComparison.Ordinal);
                Assert.DoesNotContain("the-owner", body, StringComparison.Ordinal);
                Assert.DoesNotContain("777", body, StringComparison.Ordinal);
            }
        }
    }

    // ----- H-2: a client can't use the library's own member request nonce -----

    [Fact]
    public async Task H2_a_member_request_with_the_librarys_nonce_goes_out_without_it_and_another_nonce_stays()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);
        await HostRig.ReceiveOpAsync(socket, 0);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"sdn-1"}}""");
        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"sdn-2-abc"}}""");
        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"abc"}}""");
        // The prefix spelled with a JSON unicode escape for its first letter is the same text once read
        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0,"nonce":"\u0073dn-2-abc"}}""");
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Count(s => s.Op == 8) == 4);

        string[] data = rig.Backend.GatewaySends.Where(s => s.Op == 8).Select(s => s.Data).ToArray();
        Assert.DoesNotContain("sdn-", data[0], StringComparison.Ordinal);
        Assert.DoesNotContain("nonce", data[0], StringComparison.Ordinal);
        Assert.DoesNotContain("nonce", data[1], StringComparison.Ordinal);
        Assert.Contains("\"nonce\":\"abc\"", data[2], StringComparison.Ordinal);
        Assert.DoesNotContain("nonce", data[3], StringComparison.Ordinal); // the escaped spelling is dropped too
        Assert.DoesNotContain("dn-2-abc", data[3], StringComparison.Ordinal);
        Assert.Contains("\"guild_id\":\"10\"", data[0], StringComparison.Ordinal); // the rest of the request is as it was
    }

    // ----- H-3: the REST handshake's pending wait is capped -----

    private sealed class AnswerWith(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    private sealed class Stopped : Exception;

    [Fact]
    public async Task H3_a_pending_handshake_answer_with_a_huge_Retry_After_waits_at_most_30_seconds()
    {
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, "http://127.0.0.1:9/api/v10", null)!;
        List<TimeSpan> waits = [];
        encryption.Delay = (time, _) =>
        {
            waits.Add(time);
            throw new Stopped(); // one wait is enough to see; the test doesn't wait for the time to pass
        };
        using HttpClient http = new(HostEncryptionClient.Handler(encryption, new AnswerWith(_ =>
        {
            HttpResponseMessage response = new(HttpStatusCode.ServiceUnavailable);
            response.Headers.TryAddWithoutValidation(HostEncryption.ErrorHeader, HostEncryption.PendingError);
            response.Headers.TryAddWithoutValidation("Retry-After", "100000000");
            return response;
        })));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + ServerHosting.NewClientKey());

        await Assert.ThrowsAsync<Stopped>(() => http.GetAsync("http://127.0.0.1:9/api/v10/users/@me"));

        Assert.Equal([TimeSpan.FromSeconds(30)], waits);
    }

    [Fact]
    public async Task H3_a_pending_handshake_answer_with_a_short_Retry_After_waits_as_told()
    {
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, "http://127.0.0.1:9/api/v10", null)!;
        List<TimeSpan> waits = [];
        encryption.Delay = (time, _) =>
        {
            waits.Add(time);
            throw new Stopped();
        };
        using HttpClient http = new(HostEncryptionClient.Handler(encryption, new AnswerWith(_ =>
        {
            HttpResponseMessage response = new(HttpStatusCode.ServiceUnavailable);
            response.Headers.TryAddWithoutValidation(HostEncryption.ErrorHeader, HostEncryption.PendingError);
            response.Headers.TryAddWithoutValidation("Retry-After", "7");
            return response;
        })));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + ServerHosting.NewClientKey());

        await Assert.ThrowsAsync<Stopped>(() => http.GetAsync("http://127.0.0.1:9/api/v10/users/@me"));

        Assert.Equal([TimeSpan.FromSeconds(7)], waits);
    }

    // ----- H-4: hellos are bounded per client -----

    private static async Task<(ServerHosting Host, string KeyA, string KeyB)> TwoClientsAsync()
    {
        ServerHosting host = new(new ServerHostingOptions { ListenAddress = "http://127.0.0.1:0/" }, new FakeHostBackend(), new NativeLogger(LogLevel.Warning));
        try
        {
            string a = ServerHosting.NewClientKey(), b = ServerHosting.NewClientKey();
            host.AddClient(a, 10);
            host.AddClient(b, 11);
            await PlainHost.WaitForEncryptionIdsAsync(host);
            return (host, a, b);
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static HostEncryptionSessions.Agreed? Hello(HostEncryptionSessions sessions, string key, string kind = HostEncryption.Rest)
    {
        (string id, byte[] signingKey) = HostEncryption.ClientCredentials(key);
        using System.Security.Cryptography.ECDiffieHellman own = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        return sessions.Accept(HostEncryption.WriteHello(kind, id, own.PublicKey.ExportSubjectPublicKeyInfo(), HostEncryption.NowMs(), HostEncryption.NewNonce(), signingKey), kind, out _);
    }

    [Fact]
    public async Task H4_a_client_may_send_only_so_many_signed_hellos_a_minute_and_another_client_is_not_held_up()
    {
        (ServerHosting host, string a, string b) = await TwoClientsAsync();
        await using (host)
        {
            long now = 1_000_000;
            host.Encryption.Ticks = () => Volatile.Read(ref now);

            for (int i = 0; i < HostEncryptionSessions.HelloLimitPerMinute; i++) Assert.NotNull(Hello(host.Encryption, a));
            Assert.Null(Hello(host.Encryption, a)); // over the limit: a valid, fresh, signed hello is refused
            Assert.Null(Hello(host.Encryption, a, HostEncryption.Gateway)); // gateway hellos count too
            Assert.NotNull(Hello(host.Encryption, b)); // each client has its own count

            Volatile.Write(ref now, now + 61_000);
            Assert.NotNull(Hello(host.Encryption, a)); // the next minute
        }
    }

    [Fact]
    public async Task H4_a_hello_signed_with_another_key_does_not_use_up_a_clients_hellos()
    {
        (ServerHosting host, string a, string b) = await TwoClientsAsync();
        await using (host)
        {
            host.Encryption.Ticks = () => 1_000_000;
            (string id, _) = HostEncryption.ClientCredentials(a);
            (_, byte[] otherKey) = HostEncryption.ClientCredentials(b);
            using System.Security.Cryptography.ECDiffieHellman own = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            byte[] publicKey = own.PublicKey.ExportSubjectPublicKeyInfo();
            for (int i = 0; i < HostEncryptionSessions.HelloLimitPerMinute * 2; i++)
                Assert.Null(host.Encryption.Accept(HostEncryption.WriteHello(HostEncryption.Rest, id, publicKey, HostEncryption.NowMs(), HostEncryption.NewNonce(), otherKey), HostEncryption.Rest, out _));

            Assert.NotNull(Hello(host.Encryption, a));
        }
    }

    // ----- H-5: a list read before a change is never kept after it -----

    /// <summary>
    /// A smoke test of the emoji list under concurrent readers: it never returns a list older than the last change. It
    /// can't catch the race the fix closes (a read in flight when Changed runs: no read is in flight at that point of
    /// this loop, see Stage9HostingFixTests, where the two steps of that race are tested one by one); it catches a list
    /// kept after Changed for any other reason.
    /// </summary>
    [Fact]
    public async Task H5_smoke_the_emoji_list_read_after_a_change_is_never_older_than_that_change()
    {
        await using HostRig rig = await HostRig.StartAsync();
        string key = ServerHosting.NewClientKey();
        rig.Host.AddClient(key, HostRig.Guild + 1, "A", emojis: new HostedClientEmojis("c1"));
        HostedClient client = rig.Host.FindClient(key)!;
        int world = 0; // what Discord's list says: it changes, and then Changed() is told
        HostEmojis emojis = new(
            async (_, _, _, _, _, _) =>
            {
                int seen = Volatile.Read(ref world);
                await Task.Yield();
                return new RawRestResponse { StatusCode = 200, Body = Encoding.UTF8.GetBytes($$"""{"items":[{"id":"1003","name":"c1_a","w":{{seen}}}]}"""), ContentType = "application/json" };
            },
            () => 900, [], new NativeLogger(LogLevel.Warning));

        async Task<int> ReadAsync()
        {
            RawRestResponse reply = await emojis.CallAsync(HostRig.Guild + 1, client, "GET", "/1003", default, null, CancellationToken.None);
            return Json.Parse(Encoding.UTF8.GetString(reply.Body)).GetProperty("w").GetInt32();
        }

        using CancellationTokenSource stop = new();
        Task[] readers = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await ReadAsync();
                // A kept list is returned without waiting, so without this the loop never gives its pool thread back: four
                // of them hold every worker of a small machine, and other tests run into their time limits
                await Task.Yield();
            }
        }))];
        try
        {
            for (int i = 0; i < 3000; i++)
            {
                Interlocked.Increment(ref world);
                emojis.Changed();
                // Once Changed has returned, a copy read before it must be gone: nothing reads a value older than this change
                Assert.True(await ReadAsync() >= i + 1);
                await Task.Yield();
            }
        }
        finally
        {
            // Also when an assertion above fails: the readers don't spin on for the rest of the run. They are only waited
            // for here, not observed: a reader that failed must not replace the assertion failure that is on its way out
            await stop.CancelAsync();
            await Task.WhenAny(Task.WhenAll(readers), Task.Delay(TimeSpan.FromSeconds(30)));
        }
        // Reached only when the loop passed: now a reader that failed fails the test
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(30));
    }

    // ----- H-6: a request sent before READY doesn't hold up the heartbeats -----

    [Fact]
    public async Task H6_a_request_sent_before_READY_is_kept_while_heartbeats_are_answered_and_goes_out_after_the_login()
    {
        await using HostRig rig = await HostRig.StartAsync();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = call => call == "GET /users/@me" ? release.Task : Task.CompletedTask;
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);

        await HostRig.SendAsync(socket, """{"op":4,"d":{"guild_id":"10","channel_id":"100","self_mute":false,"self_deaf":false}}""");
        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0}}""");
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
        // The login is held: the heartbeat is still answered, and nothing went to Discord yet
        await HostRig.ReceiveOpAsync(socket, 11);
        Assert.Empty(rig.Backend.GatewaySends);

        release.SetResult();
        await HostRig.ReceiveOpAsync(socket, 0); // READY
        await HostRig.WaitUntil(() => rig.Backend.GatewaySends.Count == 2);
        Assert.Equal([4, 8], rig.Backend.GatewaySends.Select(s => s.Op).ToArray()); // in the order they were sent
    }

    [Fact]
    public async Task H6_more_requests_than_the_limit_before_READY_close_the_connection()
    {
        await using HostRig rig = await HostRig.StartAsync();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = call => call == "GET /users/@me" ? release.Task : Task.CompletedTask;
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);

        for (int i = 0; i < 17; i++) await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0}}""");

        Assert.Equal((WebSocketCloseStatus)4008, await HostRig.ReceiveCloseAsync(socket));
        release.TrySetResult();
        // The login ends after the release; the connection is untracked only when it has (bounded wait), so nothing that
        // would go out after it is missed by the check
        await HostRig.WaitUntil(() => rig.Host.TrackedConnections == 0);
        Assert.Empty(rig.Backend.GatewaySends);
    }
}
