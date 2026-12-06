using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-4 fixes to the host: a JSON value of the wrong kind, or text that isn't valid UTF-8 (which JsonDocument.Parse
/// lets through and reading it as text rejects), is answered as a client's mistake, not as a failure of the host.
/// </summary>
public sealed class Stage4HostingFixTests
{
    /// <summary>The JSON as UTF-8, with every '~' made the byte 0xFF, which is never valid in UTF-8.</summary>
    private static byte[] Raw(string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'~') bytes[i] = 0xFF;
        }
        return bytes;
    }

    private static Task<RawRestResponse> Call(HostRig rig, string method, string path, byte[] body)
        => rig.Host.CallAsync(HostRig.Guild, method, path, string.Empty, body, "application/json", null, CancellationToken.None, fromClient: true);

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(HostRig rig, string path, byte[] body)
    {
        using HttpClient http = rig.Http();
        using ByteArrayContent content = new(body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using HttpResponseMessage response = await http.PostAsync(rig.Host.RestAddress + path, content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Warnings and errors the host logs: a failure of the host, which a client's mistake must not be.</summary>
    private static (ConcurrentQueue<LogMessage> Logs, NativeLogger Logger) Logs()
    {
        ConcurrentQueue<LogMessage> logs = new();
        // The host's standing warning about plain http is not one of them
        return (logs, new NativeLogger(LogLevel.Warning, m => { if (!m.Message.Contains("listens on plain http", StringComparison.Ordinal)) logs.Enqueue(m); }));
    }

    // ----- Commands: the type and the text of a client's command -----

    [Theory]
    [InlineData("""[{"name":"play","description":"x","type":"x"}]""")]
    [InlineData("""[{"name":"play","description":"x","type":null}]""")]
    [InlineData("""[{"name":"play","description":"x","type":{}}]""")]
    [InlineData("""[{"name":"play","description":"x","type":[1]}]""")]
    [InlineData("""[{"name":"play","description":"x","type":true}]""")]
    [InlineData("""[{"name":"play","description":"x","type":1.5}]""")]
    public async Task A1_a_PUT_of_commands_with_a_type_that_is_not_an_integer_is_refused_with_400(string body)
    {
        await using HostRig rig = await HostRig.StartAsync();

        RawRestResponse reply = await Call(rig, "PUT", "/applications/900/commands", Encoding.UTF8.GetBytes(body));

        Assert.Equal(400, reply.StatusCode);
        Assert.Contains("50035", Encoding.UTF8.GetString(reply.Body));
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "PUT"); // nothing was sent to Discord
        // The same list with an integer type goes through
        Assert.Equal(200, (await Call(rig, "PUT", "/applications/900/commands", """[{"name":"play","description":"x","type":1}]"""u8.ToArray())).StatusCode);
    }

    [Theory]
    [InlineData("""{"name":"play","description":"x","type":"x"}""")]
    [InlineData("""{"name":"play","description":"x","type":null}""")]
    [InlineData("""{"name":"play","description":"x","type":{}}""")]
    public async Task A1_a_POST_of_a_command_with_a_type_that_is_not_an_integer_is_refused_with_400(string body)
    {
        await using HostRig rig = await HostRig.StartAsync();

        RawRestResponse reply = await Call(rig, "POST", "/applications/900/commands", Encoding.UTF8.GetBytes(body));

        Assert.Equal(400, reply.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "PUT");
    }

    [Fact]
    public async Task A1_a_PATCH_that_gives_a_command_a_type_that_is_not_an_integer_is_refused_with_400_and_the_command_stays()
    {
        await using HostRig rig = await HostRig.StartAsync();
        RawRestResponse created = await Call(rig, "POST", "/applications/900/commands", """{"name":"play","description":"x"}"""u8.ToArray());
        Assert.Equal(201, created.StatusCode);
        using JsonDocument made = JsonDocument.Parse(created.Body);
        string id = made.RootElement.GetProperty("id").GetString()!;

        RawRestResponse reply = await Call(rig, "PATCH", "/applications/900/commands/" + id, """{"type":"x"}"""u8.ToArray());

        Assert.Equal(400, reply.StatusCode);
        RawRestResponse list = await Call(rig, "GET", "/applications/900/commands", []);
        using JsonDocument kept = JsonDocument.Parse(list.Body);
        Assert.Equal("play", Assert.Single(kept.RootElement.EnumerateArray()).GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("[{\"name\":\"pl~y\",\"description\":\"x\"}]", "PUT")]
    [InlineData("[{\"name\":\"play\",\"description\":\"x~\"}]", "PUT")]
    [InlineData("{\"name\":\"pl~y\",\"description\":\"x\"}", "POST")]
    [InlineData("{\"name\":\"play\",\"description\":\"x~\"}", "POST")]
    public async Task A1_a_command_with_text_that_is_not_valid_UTF8_is_refused_with_400(string json, string method)
    {
        await using HostRig rig = await HostRig.StartAsync();

        RawRestResponse reply = await Call(rig, method, "/applications/900/commands", Raw(json));

        Assert.Equal(400, reply.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route.EndsWith("/commands", StringComparison.Ordinal) && c.Method != "GET"); // nothing was sent to Discord
    }

    [Fact]
    public async Task A1_a_command_with_text_that_is_not_valid_UTF8_over_HTTP_is_answered_400_and_nothing_is_logged_as_a_failure()
    {
        (ConcurrentQueue<LogMessage> logs, NativeLogger logger) = Logs();
        await using HostRig rig = await HostRig.StartAsync(logger: logger);

        (HttpStatusCode status, string body) = await PostAsync(rig, "/applications/900/commands", Raw("{\"name\":\"pl~y\",\"description\":\"x\"}"));

        Assert.Equal((HttpStatusCode.BadRequest, true), (status, body.Contains("50035", StringComparison.Ordinal)));
        Assert.Empty(logs);
    }

    // ----- The encryption hello -----

    private static byte[] HelloWith(string nonce)
        => Raw("{\"v\":1,\"kind\":\"rest\",\"id\":\"" + new string('a', 64) + "\",\"key\":\"AAAA\",\"time\":1,\"nonce\":\"" + nonce + "\",\"sig\":\"" + new string('c', 64) + "\"}");

    [Fact]
    public void A1_a_hello_or_a_reply_with_text_that_is_not_valid_UTF8_is_not_a_hello()
    {
        Assert.Null(HostEncryption.ReadHello(HelloWith("bbbb~bbbbbbbbbbbbbbbb")));
        Assert.Null(HostEncryption.ReadReply(Raw("{\"v\":1,\"session\":\"s~\",\"key\":\"AAAA\",\"lifetime_seconds\":5,\"sig\":\"x\"}")));
        // The same hello with valid text is read, so it was the text that was refused
        Assert.NotNull(HostEncryption.ReadHello(HelloWith("bbbbbbbbbbbbbbbbbbbbb")));
    }

    [Fact]
    public async Task A1_a_hello_with_text_that_is_not_valid_UTF8_is_refused_like_any_bad_hello_not_answered_500()
    {
        (ConcurrentQueue<LogMessage> logs, NativeLogger logger) = Logs();
        await using HostRig rig = await HostRig.StartAsync(logger: logger);
        using HttpClient http = LoopbackClients.Http();
        using ByteArrayContent content = new(HelloWith("bbbb~bbbbbbbbbbbbbbbb"));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        using HttpResponseMessage response = await http.PostAsync(rig.Host.RestAddress + HostEncryption.HelloRoute, content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("handshake", Assert.Single(response.Headers.GetValues(HostEncryption.ErrorHeader)));
        Assert.Empty(logs);
    }

    // ----- The gateway: IDENTIFY, RESUME and a client's requests -----

    private static Task SendBinaryAsync(ClientWebSocket socket, byte[] frame)
        => socket.SendAsync(frame, WebSocketMessageType.Binary, true, CancellationToken.None);

    [Fact]
    public async Task A1_an_IDENTIFY_whose_token_is_not_valid_UTF8_is_closed_4004_and_nothing_is_logged_as_a_failure()
    {
        (ConcurrentQueue<LogMessage> logs, NativeLogger logger) = Logs();
        await using HostRig rig = await HostRig.StartAsync(logger: logger);
        using ClientWebSocket socket = await rig.ConnectAsync();

        await SendBinaryAsync(socket, Raw("""{"op":2,"d":{"token":"ab~cd","intents":1,"properties":{}}}"""));

        Assert.Equal((WebSocketCloseStatus)4004, await HostRig.ReceiveCloseAsync(socket));
        Assert.Empty(logs);
    }

    [Fact]
    public async Task A1_a_RESUME_whose_token_or_session_is_not_valid_UTF8_is_answered_as_an_invalid_session_and_the_connection_stays()
    {
        (ConcurrentQueue<LogMessage> logs, NativeLogger logger) = Logs();
        await using HostRig rig = await HostRig.StartAsync(logger: logger);
        using ClientWebSocket socket = await rig.ConnectAsync();

        await SendBinaryAsync(socket, Raw("""{"op":6,"d":{"token":"ab~cd","session_id":"s","seq":1}}"""));
        JsonElement first = await HostRig.ReceiveOpAsync(socket, 9);
        await SendBinaryAsync(socket, Raw("""{"op":6,"d":{"token":"abcd","session_id":"s~","seq":1}}"""));
        JsonElement second = await HostRig.ReceiveOpAsync(socket, 9);
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
        await HostRig.ReceiveOpAsync(socket, 11); // still connected

        Assert.Equal((JsonValueKind.False, JsonValueKind.False), (first.GetProperty("d").ValueKind, second.GetProperty("d").ValueKind));
        Assert.Empty(logs);
    }

    [Fact]
    public async Task A1_a_gateway_request_with_half_of_a_surrogate_pair_closes_the_connection_with_4002()
    {
        (ConcurrentQueue<LogMessage> logs, NativeLogger logger) = Logs();
        await using HostRig rig = await HostRig.StartAsync(logger: logger);
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);

        // "\ud800" is half of a pair: the text can't be written again as it is, which the host does to put its own server's ID in
        await SendBinaryAsync(socket, Encoding.UTF8.GetBytes("""{"op":8,"d":{"guild_id":"10","query":"a\ud800","limit":0}}"""));

        Assert.Equal((WebSocketCloseStatus)4002, await HostRig.ReceiveCloseAsync(socket));
        Assert.DoesNotContain(rig.Backend.GatewaySends, s => s.Op == 8);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task A1_a_gateway_request_naming_a_server_with_text_that_is_not_valid_UTF8_is_dropped_and_the_client_stays_connected()
    {
        ConcurrentQueue<LogMessage> logs = new();
        await using HostRig rig = await HostRig.StartAsync(logger: new NativeLogger(LogLevel.Debug, logs.Enqueue));
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);

        // The request is handled beside the connection's loop (not awaited), so a failure in it is a task nobody observes:
        // the proof is the host's own debug line saying the request was dropped as one for another server
        await SendBinaryAsync(socket, Raw("""{"op":8,"d":{"guild_id":"1~0","query":"","limit":0}}"""));
        await HostRig.WaitUntil(() => logs.Any(l => l.Message.StartsWith("Dropped a gateway request (op 8)", StringComparison.Ordinal) && l.Message.EndsWith("for another server.", StringComparison.Ordinal)));
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
        await HostRig.ReceiveOpAsync(socket, 11); // the client is still connected

        Assert.DoesNotContain(rig.Backend.GatewaySends, s => s.Op == 8);
        Assert.DoesNotContain(logs, l => l.Level >= LogLevel.Warning && !l.Message.Contains("listens on plain http", StringComparison.Ordinal));
    }

    // ----- The route guard and emojis -----

    [Fact]
    public async Task A1_a_message_with_a_custom_id_that_is_not_valid_UTF8_is_refused_not_answered_500()
    {
        (ConcurrentQueue<LogMessage> logs, NativeLogger logger) = Logs();
        await using HostRig rig = await HostRig.StartAsync(logger: logger);
        rig.Backend.OwnerComponents.Add("owned");

        (HttpStatusCode status, string body) = await PostAsync(rig, "/channels/100/messages",
            Raw("""{"content":"x","components":[{"type":1,"components":[{"type":2,"custom_id":"ab~cd"}]}]}"""));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("valid JSON", body, StringComparison.Ordinal);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route == "/channels/100/messages");
        Assert.Empty(logs);
    }

    [Fact]
    public async Task A1_a_message_reference_naming_a_server_with_text_that_is_not_valid_UTF8_is_refused_not_answered_500()
    {
        (ConcurrentQueue<LogMessage> logs, NativeLogger logger) = Logs();
        await using HostRig rig = await HostRig.StartAsync(logger: logger);

        (HttpStatusCode status, _) = await PostAsync(rig, "/channels/100/messages", Raw("""{"content":"x","message_reference":{"guild_id":"1~0","message_id":"1"}}"""));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route == "/channels/100/messages");
        Assert.Empty(logs);
    }

    [Theory]
    [InlineData("""{"name":"ab~cd","image":"data:image/png;base64,AAAA"}""")]
    [InlineData("""{"name":"abcd","image":"data:image/png;base64,AA~A"}""")]
    public async Task A1_an_emoji_upload_with_text_that_is_not_valid_UTF8_is_refused_with_400(string json)
    {
        (ConcurrentQueue<LogMessage> logs, NativeLogger logger) = Logs();
        await using HostRig rig = await HostRig.StartAsync(logger: logger);
        Assert.True(rig.Host.RemoveClient(rig.Key));
        rig.Host.AddClient(rig.Key, HostRig.Guild, "Customer", emojis: new HostedClientEmojis("c1"));

        (HttpStatusCode status, string body) = await PostAsync(rig, "/applications/900/emojis", Raw(json));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("valid text", body, StringComparison.Ordinal);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Method == "POST" && c.Route.EndsWith("/emojis", StringComparison.Ordinal));
        Assert.Empty(logs);
    }

    [Fact]
    public void A1_an_ID_given_as_text_that_is_not_valid_UTF8_is_not_an_ID()
    {
        using JsonDocument bad = JsonDocument.Parse(Raw("""{"id":"1~0"}"""));
        using JsonDocument good = JsonDocument.Parse("""{"id":"10"}""");

        Assert.False(HostRouteGuard.TryIdValue(bad.RootElement.GetProperty("id"), out _));
        Assert.True(HostRouteGuard.TryIdValue(good.RootElement.GetProperty("id"), out ulong id));
        Assert.Equal(10UL, id);
        Assert.Null(HostRouteGuard.TextOrNull(bad.RootElement.GetProperty("id")));
        Assert.Equal("10", HostRouteGuard.TextOrNull(good.RootElement.GetProperty("id")));
    }

    // ----- Wait helpers (F1-1) -----

    [Fact]
    public async Task A_wait_that_asks_a_condition_with_a_side_effect_asks_it_once_a_round()
    {
        int asked = 0, askedAgain = 0;

        // True only on the third ask, so each helper has to go round and ask again; the count after it returns is exact: a
        // helper that asks one more time after the condition was true (to report it, say) ends on 4, and one that gives up early on fewer
        await HostRig.WaitUntil(() => Interlocked.Increment(ref asked) == 3);
        await Encrypted.WaitUntilAsync(() => Interlocked.Increment(ref askedAgain) == 3);

        Assert.Equal((3, 3), (asked, askedAgain));
    }
}
