using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-10 fixes to hosting: a JSON body is capped and its reading is counted against the in-flight limits (H-1), a
/// removed client's in-flight message leaves no record (H-2).
/// </summary>
public sealed class Stage10HostingFixTests
{
    private const int Cap = ServerHostingOptions.DefaultMaxJsonBodyBytes;

    /// <summary>
    /// A JSON object of exactly <paramref name="bytes"/> bytes made of tiny tokens, which cost the most to read: with the
    /// unit "[]," two index rows of 12 bytes for every 3 bytes of body.
    /// </summary>
    internal static byte[] Tiny(int bytes, string unit = "[],")
    {
        byte[] prefix = Encoding.UTF8.GetBytes("{\"content\":\"x\",\"a\":[");
        byte[] suffix = Encoding.UTF8.GetBytes("0]}");
        byte[] repeated = Encoding.UTF8.GetBytes(unit);
        byte[] body = new byte[bytes];
        prefix.CopyTo(body, 0);
        int at = prefix.Length, end = bytes - suffix.Length;
        while (at + repeated.Length <= end)
        {
            repeated.CopyTo(body, at);
            at += repeated.Length;
        }
        while (at < end) body[at++] = (byte)' '; // JSON white space
        suffix.CopyTo(body, end);
        return body;
    }

    /// <summary>A small JSON object followed by white space up to <paramref name="bytes"/>: costs the room a body of that size takes, but little to read.</summary>
    private static byte[] Padded(int bytes)
    {
        byte[] body = new byte[bytes];
        Array.Fill(body, (byte)' ');
        "{\"content\":\"x\"}"u8.CopyTo(body);
        return body;
    }

    private static ByteArrayContent JsonContent(byte[] body)
    {
        ByteArrayContent content = new(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    // ----- H-1: a JSON body is capped, and reading it is counted -----

    [Fact]
    public async Task A_JSON_body_over_the_cap_is_refused_with_413_and_never_sent_to_Discord()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using HttpClient http = Stage1.Http(rig.Key);

        using HttpResponseMessage reply = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", JsonContent(Tiny(Cap + 1)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, reply.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "POST");
    }

    [Fact]
    public async Task A_JSON_body_of_tiny_tokens_at_the_cap_is_read_and_sent_on()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using HttpClient http = Stage1.Http(rig.Key);

        using HttpResponseMessage reply = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", JsonContent(Tiny(Cap)));

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Single(rig.Backend.Calls, c => c.Method == "POST");
        // Written again from what was read, so without the white space the body was padded with
        Assert.Equal(Tiny(Cap).Count(b => b != (byte)' '), rig.Backend.Bodies.Single(b => b.Route == "/channels/100/messages").Body.Length);
    }

    [Fact]
    public async Task The_payload_JSON_of_an_upload_over_the_cap_is_refused_with_413()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using HttpClient http = Stage1.Http(rig.Key);
        using MultipartFormDataContent form = new("b10");
        form.Add(new ByteArrayContent(Tiny(Cap + 1)), "payload_json");
        form.Add(new ByteArrayContent("data"u8.ToArray()), "files[0]", "a.txt");

        using HttpResponseMessage reply = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", form);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, reply.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "POST");
    }

    [Fact]
    public async Task A_client_command_list_and_an_emoji_body_over_the_cap_are_refused_with_413()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using HttpClient http = Stage1.Http(rig.Key);
        byte[] list = new byte[Cap + 1];
        Array.Fill(list, (byte)' ');
        list[0] = (byte)'[';
        list[^1] = (byte)']';

        using HttpResponseMessage commands = await http.PutAsync(rig.Host.RestAddress + "/applications/900/commands", JsonContent(list));
        using HttpResponseMessage emoji = await http.PostAsync(rig.Host.RestAddress + "/applications/900/emojis", JsonContent(Tiny(Cap + 1)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, commands.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, emoji.StatusCode);
    }

    [Fact]
    public async Task An_encrypted_call_with_a_JSON_body_over_the_cap_is_answered_413()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, new OuterRecorder());

        using HttpResponseMessage reply = await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", JsonContent(Tiny(Cap + 1)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, reply.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "POST");
    }

    [Fact]
    public async Task The_owners_own_code_is_not_held_to_the_cap()
    {
        await using HostRig rig = await HostRig.StartAsync();

        RawRestResponse reply = await rig.Host.Server(HostRig.Guild).SendAsync(HttpMethod.Post, "/channels/100/messages", Tiny(Cap + 1));

        Assert.Equal(200, reply.StatusCode);
    }

    [Fact]
    public async Task While_two_bodies_hold_the_room_for_reading_a_third_gets_503_and_after_they_are_answered_the_room_is_free()
    {
        // MaxRequestBytes 8 MiB and no limit on the one address: the room for bodies in memory is 312 MiB, which holds two
        // 4 MiB JSON bodies at the cap (each: the body, its copy and 36 times its size for reading it, 152 MiB) and not three
        await using HostRig rig = await HostRig.StartAsync(o => new ServerHostingOptions { ListenAddress = o.ListenAddress, MaxRequestBytes = 8 * 1024 * 1024, MaxConnectionsPerAddress = 0 });
        int entered = 0;
        TaskCompletionSource twoInside = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = async call =>
        {
            if (call != "POST /channels/100/messages") return;
            if (Interlocked.Increment(ref entered) == 2) twoInside.TrySetResult();
            await release.Task;
        };
        using HttpClient http = Stage1.Http(rig.Key);
        http.Timeout = TimeSpan.FromSeconds(60);
        string address = rig.Host.RestAddress + "/channels/100/messages";

        Task<HttpResponseMessage> first = http.PostAsync(address, JsonContent(Padded(Cap)));
        Task<HttpResponseMessage> second = http.PostAsync(address, JsonContent(Padded(Cap)));
        await twoInside.Task.WaitAsync(TimeSpan.FromSeconds(30));
        using HttpResponseMessage third = await http.PostAsync(address, JsonContent(Padded(Cap)));
        release.SetResult();
        using HttpResponseMessage firstReply = await first, secondReply = await second;
        using HttpResponseMessage fourth = await http.PostAsync(address, JsonContent(Padded(Cap)));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, third.StatusCode);
        Assert.Equal("1", third.Headers.GetValues("Retry-After").Single());
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK], [firstReply.StatusCode, secondReply.StatusCode, fourth.StatusCode]);
        Assert.Equal(3, rig.Backend.Calls.Count(c => c.Method == "POST")); // the third was never sent on
    }

    // The cap itself, and a size just over one at which the index buffer doubles: the dearest body for its size (see HostRouteGuard.JsonReserveFactor)
    //
    // Only what the guard asks the room for is checked here. How much a read allocates is not: it is measured in a process
    // of its own with a cold buffer pool (the figures are in the comment of HostRouteGuard.JsonReserveFactor), because in this
    // process ArrayPool<byte>.Shared already holds buffers from earlier tests, and then a read of the same body allocates
    // about 2 times its size instead of 16 to 33 (measured in round 10). A check of "allocated <= reserved" in this process
    // therefore passes for any allocation below 36 times the body whenever the pool is warm, so it can't catch the cost of a
    // read growing, and it is not kept.
    [Theory]
    [InlineData(Cap)]
    [InlineData((2 * 1024 * 1024) + 4096)]
    public async Task The_guard_takes_36_times_a_JSON_bodys_size_before_reading_it(int size)
    {
        HostRouteGuard guard = Guard();
        byte[] body = Tiny(size);
        List<long> asked = [];

        GuardResult result = await guard.CheckAsync(Own, "POST", "/channels/100/messages", body, "application/json", CancellationToken.None, reserve: bytes => { asked.Add(bytes); return true; });

        Assert.Equal(GuardOutcome.Forward, result.Outcome);
        Assert.Equal([36L * body.Length], asked);
        Assert.Equal(36, HostRouteGuard.JsonReserveFactor);
    }

    [Fact]
    public async Task A_body_the_guard_has_no_room_for_is_Busy_and_not_read_and_one_over_the_cap_is_TooLarge_and_not_asked_for()
    {
        HostRouteGuard guard = Guard();
        byte[] body = Tiny(Cap);
        long before = GC.GetAllocatedBytesForCurrentThread();
        GuardResult busy = await guard.CheckAsync(Own, "POST", "/channels/100/messages", body, "application/json", CancellationToken.None, reserve: _ => false);
        long busyAllocated = GC.GetAllocatedBytesForCurrentThread() - before;

        int asked = 0;
        byte[] over = Tiny(Cap + 1);
        before = GC.GetAllocatedBytesForCurrentThread();
        GuardResult large = await guard.CheckAsync(Own, "POST", "/channels/100/messages", over, "application/json", CancellationToken.None, reserve: _ => { asked++; return true; });
        long largeAllocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(GuardOutcome.Busy, busy.Outcome);
        Assert.Equal(GuardOutcome.TooLarge, large.Outcome);
        Assert.Equal(0, asked);
        // Neither parsed anything: reading the body would take many times its size
        Assert.True(busyAllocated < 256 * 1024, $"{busyAllocated} bytes allocated");
        Assert.True(largeAllocated < 256 * 1024, $"{largeAllocated} bytes allocated");
    }

    [Fact]
    public async Task A_body_with_a_cap_set_lower_is_refused_at_that_size_and_the_owners_calls_are_never_capped()
    {
        HostRouteGuard guard = Guard(maxJson: 2048);
        byte[] body = Tiny(2049);

        GuardResult client = await guard.CheckAsync(Own, "POST", "/channels/100/messages", body, "application/json", CancellationToken.None);
        GuardResult owner = await guard.CheckAsync(Own, "POST", "/channels/100/messages", body, "application/json", CancellationToken.None, client: false);

        Assert.Equal(GuardOutcome.TooLarge, client.Outcome);
        Assert.Equal(GuardOutcome.Forward, owner.Outcome);
    }

    [Theory]
    [InlineData(1023, false)]
    [InlineData(1024, true)]
    [InlineData(ServerHostingOptions.MaxRequestBytesLimit, true)]
    public void The_JSON_cap_is_between_1_KiB_and_1_GiB(int value, bool valid)
    {
        ServerHostingOptions options = new() { ListenAddress = "http://127.0.0.1:0/", MaxJsonBodyBytes = value };

        if (valid) options.Validate();
        else Assert.Throws<ArgumentOutOfRangeException>(nameof(ServerHostingOptions.MaxJsonBodyBytes), options.Validate);
    }

    private const ulong Own = 10;

    private static HostRouteGuard Guard(int maxJson = Cap) => new(
        () => 900,
        (_, _, _) => ValueTask.FromResult<ulong?>(Own),
        (_, _, _, _) => ValueTask.FromResult<ulong?>(Own),
        (_, _, _) => ValueTask.FromResult<ulong?>(Own),
        _ => Own) { MaxJsonBytes = maxJson };

    private static System.Text.Json.JsonElement Click(ulong interaction, ulong message) => Json.Parse($$$"""
        {"id":"{{{interaction}}}","type":3,"guild_id":"10","channel_id":"100","token":"t{{{interaction}}}","application_id":"900",
         "data":{"custom_id":"shared-id","component_type":2},"message":{"id":"{{{message}}}","channel_id":"100"}}
        """);

    // ----- H-2: a message a removed client's call made is not recorded -----

    [Fact]
    public async Task A_message_made_by_a_call_that_was_under_way_when_its_client_was_removed_is_not_recorded_for_the_next_client()
    {
        await using HostRig rig = await HostRig.StartAsync();
        ulong message = Stage1.IdAt(Stage1.NowMs + 120_000);
        rig.Backend.Replies["POST /channels/100/messages"] = (200, $$"""{"id":"{{message}}","channel_id":"100","content":"hi"}""");
        rig.Backend.OwnerComponents.Add("shared-id");
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.BeforeReply = async call =>
        {
            if (call != "POST /channels/100/messages") return;
            held.TrySetResult();
            await release.Task;
        };
        using HttpClient http = Stage1.Http(rig.Key);
        Task<HttpResponseMessage> posting = http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody("""{"content":"hi"}"""));
        await held.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(rig.Host.RemoveClient(rig.Key));
        rig.Host.AddClient(ServerHosting.NewClientKey(), HostRig.Guild, "Next");
        release.SetResult();
        using (await posting) { }

        // A click on that message: with no record of it, it is a message the host's record covers and the client didn't make
        ulong click = Stage1.IdAt(Stage1.NowMs + 130_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(click, message));
        Assert.False(rig.Host.IsClientInteraction(HostRig.Guild, click.ToString(), 3, 0, "shared-id"));
    }

    [Fact]
    public async Task A_message_made_by_a_client_still_there_is_recorded()
    {
        await using HostRig rig = await HostRig.StartAsync();
        ulong message = Stage1.IdAt(Stage1.NowMs + 120_000);
        rig.Backend.Replies["POST /channels/100/messages"] = (200, $$"""{"id":"{{message}}","channel_id":"100","content":"hi"}""");
        rig.Backend.OwnerComponents.Add("shared-id");
        using HttpClient http = Stage1.Http(rig.Key);
        using (await http.PostAsync(rig.Host.RestAddress + "/channels/100/messages", Stage1.JsonBody("""{"content":"hi"}"""))) { }

        ulong click = Stage1.IdAt(Stage1.NowMs + 130_000);
        rig.Host.OnDispatch("INTERACTION_CREATE", Click(click, message));
        Assert.True(rig.Host.IsClientInteraction(HostRig.Guild, click.ToString(), 3, 0, "shared-id"));
    }

    // ----- The Retry-After cap on the call path (the handshake's is tested in Stage8HostingFixTests) -----

    /// <summary>Passes everything to the host, but answers an encrypted call itself: "pending" (unsigned) with a Retry-After.</summary>
    private sealed class HoldBackCalls(string retryAfter) : DelegatingHandler(LoopbackClients.Handler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith(HostEncryption.CallRoute, StringComparison.Ordinal)) return base.SendAsync(request, cancellationToken);
            HttpResponseMessage response = new(HttpStatusCode.ServiceUnavailable);
            response.Headers.TryAddWithoutValidation(HostEncryption.ErrorHeader, HostEncryption.PendingError);
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            return Task.FromResult(response);
        }
    }

    private sealed class Stopped : Exception;

    private static async Task<List<TimeSpan>> WaitsOfHeldBackCallAsync(string retryAfter)
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rig.Host.RestAddress, null)!;
        List<TimeSpan> waits = [];
        encryption.Delay = (time, _) =>
        {
            waits.Add(time);
            throw new Stopped(); // one wait is enough to see; the test doesn't wait for the time to pass
        };
        using HttpClient http = new(HostEncryptionClient.Handler(encryption, new HoldBackCalls(retryAfter)));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + rig.Key);

        await Assert.ThrowsAsync<Stopped>(() => http.GetAsync(rig.Host.RestAddress + "/users/@me"));
        return waits;
    }

    [Fact]
    public async Task A_held_back_call_answer_with_a_huge_Retry_After_waits_at_most_30_seconds()
        => Assert.Equal([TimeSpan.FromSeconds(30)], await WaitsOfHeldBackCallAsync("100000000"));

    [Fact]
    public async Task A_held_back_call_answer_with_a_short_Retry_After_waits_as_told()
        => Assert.Equal([TimeSpan.FromSeconds(7)], await WaitsOfHeldBackCallAsync("7"));

    // ----- H-3: a close after a message the host stopped reading reaches the client -----

    [Fact]
    public async Task H3_the_close_for_a_message_over_the_limit_reaches_a_client_that_reads_after_the_host_closed()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        // The host reads the first 64 KiB, answers with the close and lets go of the connection: what the client sent after
        // that is still unread, and a connection closed with unread data is reset, which drops what the client had not read yet
        await socket.SendAsync(new byte[HostGatewayHandler.MaxMessageBytes + 1000].AsMemory(), WebSocketMessageType.Text, true, CancellationToken.None);
        await HostRig.WaitUntil(() => rig.Host.TrackedConnections == 0);
        await Task.Delay(300); // time for the host's end to close and the reset (if there is one) to arrive; this only makes a failure show, a pass doesn't depend on it

        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
        Assert.Equal("Message too large", socket.CloseStatusDescription);
    }

    [Fact]
    public async Task H3_the_close_for_an_empty_message_reaches_a_client_that_reads_after_the_host_closed()
    {
        await using HostRig rig = await HostRig.StartAsync();
        using ClientWebSocket socket = await rig.ConnectAsync();
        await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true, CancellationToken.None);
        await HostRig.WaitUntil(() => rig.Host.TrackedConnections == 0);
        await Task.Delay(300);

        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
        Assert.Equal("Decode error", socket.CloseStatusDescription);
    }
}
