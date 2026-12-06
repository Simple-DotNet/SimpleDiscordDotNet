using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-5 fixes to the host and the encrypted client: refusals the client can tell are the host's (a busy host, a host
/// that is still starting), what a signed refusal does and doesn't prove, a key with spaces around it, a token behind a
/// public path in the log, the warnings about copies of calls, and the reason a gateway message is closed with.
/// </summary>
public sealed class Stage5HostingFixTests
{
    private const string Users = "/users/@me";

    /// <summary>
    /// Lets a test decide what the client gets back for each delivery of an encrypted call (the first is 1): the real
    /// answer from the host, one made up as something on the way could make it, or either after the host got the call.
    /// </summary>
    private sealed class Intercept(Func<int, HttpRequestMessage, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>> onCall) : DelegatingHandler(LoopbackClients.Handler())
    {
        public int Deliveries;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith(HostEncryption.CallRoute, StringComparison.Ordinal))
                return base.SendAsync(request, cancellationToken);
            int delivery = Interlocked.Increment(ref Deliveries);
            return onCall(delivery, request, () => base.SendAsync(request, cancellationToken));
        }
    }

    /// <summary>A refusal of the call as the host would sign it (or unsigned), with a Retry-After of 1 second.</summary>
    private static HttpResponseMessage Refusal(HttpRequestMessage request, string key, int status, string reason, bool signed)
    {
        HttpResponseMessage response = new((HttpStatusCode)status) { Content = new StringContent("{}") };
        response.Headers.TryAddWithoutValidation(HostEncryption.ErrorHeader, reason);
        if (signed)
        {
            (_, byte[] signingKey) = HostEncryption.ClientCredentials(key);
            response.Headers.TryAddWithoutValidation(HostEncryption.RefusalHeader, HostEncryption.RefusalSignature(signingKey, status, reason, "POST",
                request.Headers.GetValues(HostEncryption.SessionHeader).Single(), request.Headers.GetValues(HostEncryption.SequenceHeader).Single(),
                request.Content!.Headers.ContentLength!.Value, (byte[]?)null));
        }
        response.Headers.TryAddWithoutValidation("Retry-After", "1");
        return response;
    }

    private static HttpClient Client(HostEncryptionClient encryption, DelegatingHandler inner, string key, out List<TimeSpan> waits)
    {
        List<TimeSpan> recorded = [];
        waits = recorded;
        // The waits are noted, not made: no test here waits for real
        encryption.Delay = (wait, _) =>
        {
            lock (recorded) recorded.Add(wait);
            return Task.CompletedTask;
        };
        HttpClient http = new(HostEncryptionClient.Handler(encryption, inner));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + key);
        return http;
    }

    private static Task<HttpResponseMessage> PostMessageAsync(HttpClient http, string rest)
        => http.PostAsync(rest + "/channels/100/messages", Stage1.JsonBody("""{"content":"hi"}"""));

    // ----- A4-2: a signed "busy" or "stopping" is not proof that no copy of the call ran -----

    [Fact]
    public async Task A4_2_a_busy_refusal_for_a_call_that_already_ran_is_sent_again_and_reported_as_possibly_carried_out()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rig.Host.RestAddress, null)!;
        // The host takes and runs the call; its answer is replaced on the way by a "busy" signed as the host signs it for a copy
        Intercept way = new(async (delivery, request, real) =>
        {
            HttpResponseMessage answer = await real();
            if (delivery > 1) return answer;
            answer.Dispose();
            return Refusal(request, rig.Key, 503, "busy", signed: true);
        });
        using HttpClient http = Client(encryption, way, rig.Key, out List<TimeSpan> waits);

        HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() => PostMessageAsync(http, rig.Host.RestAddress));

        Assert.Contains("may have been carried out", failure.Message, StringComparison.Ordinal); // the host refused the second delivery as a replay
        Assert.Equal(2, way.Deliveries);
        Assert.Equal(TimeSpan.FromSeconds(1), Assert.Single(waits));
        Assert.Single(rig.Backend.Calls, c => c.Method == "POST" && c.Route == "/channels/100/messages"); // it ran once, not twice
    }

    [Fact]
    public async Task A4_2_a_busy_refusal_for_a_call_that_didnt_run_is_sent_again_and_runs_once()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rig.Host.RestAddress, null)!;
        Intercept way = new((delivery, request, real) => delivery == 1 ? Task.FromResult(Refusal(request, rig.Key, 503, "busy", signed: true)) : real());
        using HttpClient http = Client(encryption, way, rig.Key, out List<TimeSpan> waits);

        using HttpResponseMessage reply = await PostMessageAsync(http, rig.Host.RestAddress);

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), Assert.Single(waits));
        Assert.Single(rig.Backend.Calls, c => c.Method == "POST" && c.Route == "/channels/100/messages");
    }

    [Fact]
    public async Task A4_2_a_host_that_stays_busy_ends_in_an_exception_not_in_a_refusal_the_caller_reads_as_not_carried_out()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rig.Host.RestAddress, null)!;
        encryption.HeldBackWait = TimeSpan.Zero; // gives up at the first answer
        Intercept way = new((_, request, _) => Task.FromResult(Refusal(request, rig.Key, 503, "busy", signed: true)));
        using HttpClient http = Client(encryption, way, rig.Key, out List<TimeSpan> waits);

        HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() => PostMessageAsync(http, rig.Host.RestAddress));

        Assert.Contains("too busy", failure.Message, StringComparison.Ordinal);
        Assert.Contains("may or may not", failure.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.Empty(waits);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route == "/channels/100/messages");
    }

    [Fact]
    public async Task A4_2_a_stopping_refusal_is_reported_as_possibly_carried_out_and_not_sent_again()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rig.Host.RestAddress, null)!;
        Intercept way = new(async (delivery, request, real) =>
        {
            HttpResponseMessage answer = await real(); // the host ran it
            answer.Dispose();
            return Refusal(request, rig.Key, 503, "stopping", signed: true);
        });
        using HttpClient http = Client(encryption, way, rig.Key, out List<TimeSpan> waits);

        HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() => PostMessageAsync(http, rig.Host.RestAddress));

        Assert.Contains("stopping", failure.Message, StringComparison.Ordinal);
        Assert.Contains("may or may not", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, way.Deliveries);
        Assert.Empty(waits);
        Assert.Single(rig.Backend.Calls, c => c.Method == "POST" && c.Route == "/channels/100/messages");
    }

    [Fact]
    public async Task A4_2_a_pending_answer_for_a_call_that_already_ran_is_sent_again_and_reported_as_possibly_carried_out()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rig.Host.RestAddress, null)!;
        // Unsigned, so anyone on the way could have made it: it can't be taken as "the host didn't run it"
        Intercept way = new(async (delivery, request, real) =>
        {
            HttpResponseMessage answer = await real();
            if (delivery > 1) return answer;
            answer.Dispose();
            return Refusal(request, rig.Key, 503, HostEncryption.PendingError, signed: false);
        });
        using HttpClient http = Client(encryption, way, rig.Key, out _);

        HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() => PostMessageAsync(http, rig.Host.RestAddress));

        Assert.Contains("may have been carried out", failure.Message, StringComparison.Ordinal);
        Assert.Single(rig.Backend.Calls, c => c.Method == "POST" && c.Route == "/channels/100/messages");
    }

    // ----- A4-1: the two refusals of an encrypted call the client used to take for tampering -----

    /// <summary>A host that knows a client's key but is still working out its encryption ID: the slots that do the work are held.</summary>
    private sealed class PendingHost : IAsyncDisposable
    {
        public ServerHosting Host { get; private set; } = null!;
        public FakeHostBackend Backend { get; } = new();
        private SemaphoreSlim _slots = null!;
        private int _held;

        public int Port => new Uri(Host.RestAddress).Port;

        public static async Task<PendingHost> StartAsync(string key)
        {
            PendingHost rig = new();
            rig.Backend.Replies["GET " + Users] = (200, """{"id":"500","username":"bot","discriminator":"0","bot":true}""");
            (rig.Host, _) = await Cluster.StartOnFreePortAsync(url =>
            {
                ServerHosting host = new(new ServerHostingOptions { ListenAddress = url + "/" }, rig.Backend, new NativeLogger(LogLevel.Warning));
                rig._slots = (SemaphoreSlim)typeof(ServerHosting).GetField("_credentialSlots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
                rig._held = rig._slots.CurrentCount;
                for (int i = 0; i < rig._held; i++) rig._slots.Wait(); // the work waits for a slot, so the ID stays unknown
                host.AddClient(key, PlainHost.Guild, "Customer");
                return host;
            }, host => host.StartAsync(CancellationToken.None), host => host.DisposeAsync());
            return rig;
        }

        /// <summary>Lets the host work out the ID, and waits until it has.</summary>
        public async Task FinishAsync()
        {
            _slots.Release(_held);
            await PlainHost.WaitForEncryptionIdsAsync(Host);
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    [Fact]
    public async Task A4_1_a_call_for_a_client_whose_ID_the_host_hasnt_worked_out_gets_pending_then_a_signed_refusal()
    {
        string key = ServerHosting.NewClientKey();
        await using PendingHost rig = await PendingHost.StartAsync(key);
        (string id, byte[] signingKey) = HostEncryption.ClientCredentials(key);
        using HttpClient http = LoopbackClients.Http();
        async Task<HttpResponseMessage> SendAsync()
        {
            using HttpRequestMessage request = new(HttpMethod.Post, rig.Host.RestAddress + HostEncryption.CallRoute) { Content = new ByteArrayContent("0123456789"u8.ToArray()) };
            request.Headers.TryAddWithoutValidation(HostEncryption.SessionHeader, "a-session-from-before-the-restart");
            request.Headers.TryAddWithoutValidation(HostEncryption.SequenceHeader, "1");
            request.Headers.TryAddWithoutValidation(HostEncryption.ClientHeader, id);
            return await http.SendAsync(request);
        }

        using HttpResponseMessage whilePending = await SendAsync();
        await rig.FinishAsync();
        using HttpResponseMessage afterwards = await SendAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, whilePending.StatusCode);
        Assert.Equal(HostEncryption.PendingError, whilePending.Headers.GetValues(HostEncryption.ErrorHeader).Single());
        Assert.Equal("1", whilePending.Headers.GetValues("Retry-After").Single());
        Assert.False(whilePending.Headers.Contains(HostEncryption.RefusalHeader)); // the host can't sign yet
        Assert.Equal(HttpStatusCode.Unauthorized, afterwards.StatusCode);
        Assert.Equal("session", afterwards.Headers.GetValues(HostEncryption.ErrorHeader).Single());
        Assert.True(HostEncryption.RefusalSigned(afterwards.Headers.GetValues(HostEncryption.RefusalHeader).Single(), signingKey, 401, "session", "POST",
            "a-session-from-before-the-restart", "1", 10, [], bodyRead: false));
    }

    [Fact]
    public async Task A4_1_a_client_with_a_session_from_before_a_host_restart_waits_while_the_host_works_out_its_ID_and_the_call_runs_once()
    {
        await using PlainHost first = await PlainHost.StartAsync();
        await using Relay relay = new(first.Port);
        OuterRecorder recorder = new();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, relay.RestAddress, null)!;
        using HttpClient http = Client(encryption, recorder, first.Key, out List<TimeSpan> waits);
        using (HttpResponseMessage before = await http.GetAsync(relay.RestAddress + Users)) Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        // The host comes back behind the same address: it knows the client's key but is still working out its ID, and has no session
        await using PendingHost second = await PendingHost.StartAsync(first.Key);
        relay.Target = second.Port;
        await first.DisposeAsync();
        // The same encryption client (and so the same session) on a new connection pool: a kept-alive connection of the
        // old pool may still be piped through the relay to the stopped host, and a call written into it would be lost
        OuterRecorder afterRestart = new();
        using HttpClient httpAfter = Client(encryption, afterRestart, first.Key, out _);
        // What the client waits for (a note, not a wait) is what lets the host finish
        List<TimeSpan> noted = waits;
        encryption.Delay = async (wait, _) =>
        {
            lock (noted) noted.Add(wait);
            await second.FinishAsync();
        };

        using HttpResponseMessage again = await httpAfter.GetAsync(relay.RestAddress + Users);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), Assert.Single(noted));
        Assert.Contains(afterRestart.Requests, r => r is { Status: HttpStatusCode.ServiceUnavailable, Error: HostEncryption.PendingError });
        Assert.Contains(afterRestart.Requests, r => r is { Status: HttpStatusCode.Unauthorized, Error: "session" });
        Assert.Single(second.Backend.Calls, c => c.Route == Users); // once, on the host that has the client
    }

    [Fact]
    public async Task A4_1_a_call_the_host_refuses_as_too_many_bodies_are_being_read_gets_a_signed_busy_and_is_sent_again()
    {
        // The room for bodies at once from one address: 12 times MaxRequestBytes, but never less than for two JSON bodies at
        // the cap (39 times MaxJsonBodyBytes each, which MaxRequestBytes limits to 1024 here): 79,872 bytes
        await using PlainHost rig = await PlainHost.StartAsync(o => o with { MaxRequestBytes = 1024 });
        string rest = $"http://127.0.0.1:{rig.Port}/api/v10";
        OuterRecorder recorder = new();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rest, null)!;
        using HttpClient http = Client(encryption, recorder, rig.Key, out List<TimeSpan> waits);
        using (HttpResponseMessage first = await http.GetAsync(rest + Users)) Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        string session = recorder.LastCall.Session!;
        WebServer server = (WebServer)typeof(ServerHosting).GetField("_server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Host)!;
        await Encrypted.WaitUntilAsync(() => server.BodyBytesInFlight == 0);

        // Calls start their bodies and send none of it: all the room but one byte is taken (each takes up to 16 KiB at the start),
        // so the next call can't get its room
        long limit = server.Limits.MaxBodyBytesPerAddress;
        Assert.Equal(2 * (3 + HostRouteGuard.JsonReserveFactor) * 1024L, limit);
        List<TcpClient> held = [];
        List<int> sizes = [];
        for (long left = limit - 1; left > 0; left -= sizes[^1]) sizes.Add((int)Math.Min(16 * 1024, left));
        try
        {
            for (int i = 0; i < sizes.Count; i++)
            {
                TcpClient tcp = new();
                held.Add(tcp);
                await tcp.ConnectAsync(IPAddress.Loopback, rig.Port);
                await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"POST /api/v10{HostEncryption.CallRoute} HTTP/1.1\r\nHost: x\r\n{HostEncryption.SessionHeader}: {session}\r\n" +
                    $"{HostEncryption.SequenceHeader}: {100 + i}\r\nContent-Type: application/octet-stream\r\nContent-Length: {sizes[i]}\r\n\r\n"));
            }
            await Encrypted.WaitUntilAsync(() => server.BodyBytesInFlight == limit - 1);
            // What the client waits for (a note, not a wait) is what gives the room back
            List<TimeSpan> noted = waits;
            encryption.Delay = (wait, _) =>
            {
                lock (noted) noted.Add(wait);
                foreach (TcpClient tcp in held) tcp.Dispose();
                return Task.CompletedTask;
            };

            using HttpResponseMessage reply = await http.GetAsync(rest + Users);

            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            Assert.NotEmpty(noted);
            Assert.All(noted, wait => Assert.Equal(TimeSpan.FromSeconds(1), wait));
            Assert.Contains(recorder.Requests, r => r is { Status: HttpStatusCode.ServiceUnavailable, Error: "busy" });
            Assert.Equal(2, rig.Backend.Calls.Count(c => c.Route == Users)); // the first call, and this one once
        }
        finally
        {
            foreach (TcpClient tcp in held) tcp.Dispose();
        }
    }

    // ----- A4-3: a client key with spaces around it -----

    [Theory]
    [InlineData(" {0}")]
    [InlineData("{0} ")]
    [InlineData("\t{0}\n")]
    public async Task A4_3_a_client_key_with_whitespace_at_its_start_or_end_is_refused(string shape)
    {
        await using HostRig rig = await HostRig.StartAsync();
        string key = ServerHosting.NewClientKey();
        int before = rig.Host.Clients.Count;

        ArgumentException refused = Assert.Throws<ArgumentException>(() => rig.Host.AddClient(string.Format(CultureInfo.InvariantCulture, shape, key), HostRig.Guild + 1, "Padded"));

        Assert.Equal("clientKey", refused.ParamName);
        Assert.Equal(before, rig.Host.Clients.Count);
        rig.Host.AddClient(key, HostRig.Guild + 1, "Plain"); // the same key without the whitespace is fine
        Assert.Equal(before + 1, rig.Host.Clients.Count);
    }

    // ----- A4-4: the log hides a token behind a public path -----

    [Theory]
    [InlineData("/bots/api/v10/webhooks/123/SECRETTOKEN/messages/4", "/bots/api/v10/webhooks/123/***/messages/4")]
    [InlineData("/a/b/Interactions/123/SECRETTOKEN/callback", "/a/b/Interactions/123/***/callback")]
    [InlineData("/bots/api/v10/webhooks/123/SEC%52ETTOKEN", "/bots/api/v10/webhooks/123/***")]
    [InlineData("/webhooks/123/SECRETTOKEN", "/webhooks/123/***")]
    [InlineData("/api/v10/interactions/123/SECRETTOKEN/callback", "/api/v10/interactions/123/***/callback")]
    [InlineData("/api/v10/channels/100/messages", "/api/v10/channels/100/messages")]
    public void A4_4_a_token_in_a_route_is_hidden_with_or_without_a_path_in_front(string path, string logged)
    {
        string text = HostRouteGuard.ForLog(path);

        Assert.Equal(logged, text);
        Assert.DoesNotContain("SECRETTOKEN", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A4_4_a_route_that_cant_be_read_is_cut_after_its_first_part_wherever_the_token_is()
        => Assert.DoesNotContain("SECRETTOKEN", HostRouteGuard.ForLog("/bots/api/v10/webhooks/1/SECRETTOKEN/%zz"), StringComparison.Ordinal);

    // ----- A4-5: copies of a call can't write unlimited warnings -----

    [Fact]
    public async Task A4_5_refused_copies_of_a_call_are_warned_about_once_a_minute_per_session()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        long movedMs = 0;
        rig.Host.Encryption.Ticks = () => Environment.TickCount64 + Interlocked.Read(ref movedMs);
        OuterRecorder recorder = new();
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, recorder);
        using (HttpResponseMessage roles = await http.GetAsync($"{rig.Host.RestAddress}/guilds/10/roles")) Assert.Equal(HttpStatusCode.OK, roles.StatusCode);
        OuterRecorder.Sent call = recorder.LastCall;
        using HttpClient plain = LoopbackClients.Http();
        async Task<HttpStatusCode> CopyAsync()
        {
            using HttpRequestMessage request = new(HttpMethod.Post, call.Address) { Content = new ByteArrayContent(call.Body) };
            request.Headers.TryAddWithoutValidation(HostEncryption.SessionHeader, call.Session);
            request.Headers.TryAddWithoutValidation(HostEncryption.SequenceHeader, call.Sequence);
            using HttpResponseMessage response = await plain.SendAsync(request);
            Assert.Equal("replay", response.Headers.GetValues(HostEncryption.ErrorHeader).Single());
            return response.StatusCode;
        }
        int Warnings() => rig.Logs.Count(l => l.Level == LogLevel.Warning && l.Message.Contains("replayed", StringComparison.Ordinal));

        for (int i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, await CopyAsync());
        int afterFive = Warnings();
        Interlocked.Add(ref movedMs, 61_000);
        await CopyAsync();

        Assert.Equal(1, afterFive); // five copies, one line
        Assert.Equal(2, Warnings());
        Assert.Contains(rig.Logs, l => l.Level == LogLevel.Warning && l.Message.Contains("4 more were refused", StringComparison.Ordinal));
    }

    [Fact]
    public void A4_5_the_warning_gate_lets_one_through_a_minute_and_counts_the_rest()
    {
        HostEncryptedSession session = new("s", null!, [], [], long.MaxValue);

        Assert.True(session.TryWarn(0, out int none));
        Assert.False(session.TryWarn(1_000, out _));
        Assert.False(session.TryWarn(59_999, out _));
        Assert.True(session.TryWarn(60_000, out int skipped));
        Assert.True(session.TryWarn(120_000, out int quiet));

        Assert.Equal((0, 2, 0), (none, skipped, quiet));
    }

    // ----- A4-6: an empty gateway message is not "too large" -----

    [Fact]
    public async Task A4_6_an_empty_gateway_message_is_closed_as_a_decode_error()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();

        await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true, CancellationToken.None);

        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
        Assert.Equal("Decode error", socket.CloseStatusDescription);
    }

    [Fact]
    public async Task A4_6_a_gateway_message_over_the_limit_is_still_closed_as_too_large()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();

        await socket.SendAsync(new byte[HostGatewayHandler.MaxMessageBytes + 1000].AsMemory(), WebSocketMessageType.Text, true, CancellationToken.None);

        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
        Assert.Equal("Message too large", socket.CloseStatusDescription);
    }

    // ----- The comment on C2: the writer the host uses for a client's gateway request escapes '<' as six characters -----

    [Fact]
    public void The_writer_for_a_clients_gateway_request_writes_a_less_than_sign_as_six_characters()
    {
        string written = Encoding.UTF8.GetString(HostPayload.Write(json => json.WriteStringValue("<")));

        Assert.Equal("\"\\" + "u003C\"", written);
    }
}
