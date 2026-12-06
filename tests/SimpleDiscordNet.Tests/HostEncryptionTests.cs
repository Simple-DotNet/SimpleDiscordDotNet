using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>A host on plain http on a free loopback port, with a fake bot behind it and its log kept.</summary>
internal sealed class PlainHost : IAsyncDisposable
{
    public const ulong Guild = 10;
    public const string ReplyMarker = "secret-reply-4b1d";
    public FakeHostBackend Backend { get; } = new();
    public string Key { get; private init; } = ServerHosting.NewClientKey();
    public ConcurrentQueue<LogMessage> Logs { get; } = new();
    public ServerHosting Host { get; private set; } = null!;

    public static async Task<PlainHost> StartAsync(Func<ServerHostingOptions, ServerHostingOptions>? options = null, string? key = null)
    {
        PlainHost rig = new() { Key = key ?? ServerHosting.NewClientKey() };
        rig.Backend.Replies["GET /users/@me"] = (200, $$"""{"id":"500","username":"{{ReplyMarker}}","discriminator":"0","bot":true}""");
        rig.Backend.Replies["GET /guilds/10?with_counts=true"] = (200, """{"id":"10","name":"Mine","owner_id":"1","roles":[],"approximate_member_count":3}""");
        rig.Backend.Replies["GET /guilds/10/channels"] = (200, """[{"id":"100","type":0,"guild_id":"10","name":"general"}]""");
        rig.Backend.Replies["GET /guilds/10/threads/active"] = (200, """{"threads":[],"members":[]}""");
        rig.Backend.Replies["GET /guilds/10/members/500"] = (200, """{"user":{"id":"500"},"roles":[],"joined_at":"2024-01-01T00:00:00Z"}""");
        rig.Backend.Replies["GET /channels/100"] = (200, """{"id":"100","guild_id":"10"}""");
        rig.Backend.Replies["GET /channels/200"] = (200, """{"id":"200","guild_id":"20"}""");
        // A port taken between picking it and binding it is tried again on another
        (rig.Host, _) = await Cluster.StartOnFreePortAsync(url =>
        {
            ServerHostingOptions settings = new() { ListenAddress = url + "/" };
            ServerHosting host = new(options is null ? settings : options(settings), rig.Backend, new NativeLogger(LogLevel.Information, rig.Logs.Enqueue));
            host.AddClient(rig.Key, Guild, "Customer");
            return host;
        }, host => host.StartAsync(CancellationToken.None), host => host.DisposeAsync());
        // The host works out the client's encryption ID in the background; until then a handshake is told to try again.
        // Tests start once it is known, however late that background work runs.
        await WaitForEncryptionIdsAsync(rig.Host);
        return rig;
    }

    /// <summary>Waits until the host has worked out the encryption ID of every client added so far (or dropped a removed one).</summary>
    public static async Task WaitForEncryptionIdsAsync(ServerHosting host)
    {
        FieldInfo pending = typeof(ServerHosting).GetField("_pendingCredentials", BindingFlags.Instance | BindingFlags.NonPublic)
                            ?? throw new MissingFieldException(nameof(ServerHosting), "_pendingCredentials");
        await Encrypted.WaitUntilAsync(() => (int)pending.GetValue(host)! == 0, 30);
    }

    public int Port => new Uri(Host.RestAddress).Port;

    public bool Logged(LogLevel level, string text) => Logs.Any(l => l.Level == level && l.Message.Contains(text, StringComparison.Ordinal));

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}

/// <summary>
/// A man in the middle on a loopback port: passes every byte on to the host's port, both ways, and keeps a copy of each
/// direction. The port it passes on to can be changed, as when the host restarts somewhere else.
/// </summary>
internal sealed class Relay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly MemoryStream _toHost = new();
    private readonly MemoryStream _toClient = new();
    private readonly ConcurrentQueue<TcpClient> _open = new();
    private readonly Task _accepting;
    private int _target;

    public Relay(int targetPort)
    {
        _target = targetPort;
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Target { get => Volatile.Read(ref _target); set => Volatile.Write(ref _target, value); }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string RestAddress => $"http://127.0.0.1:{Port}/api/v10";
    public string GatewayAddress => $"ws://127.0.0.1:{Port}/gateway";

    /// <summary>True when the text, as UTF-8, passed through in either direction.</summary>
    public bool Saw(string text)
    {
        byte[] needle = Encoding.UTF8.GetBytes(text);
        lock (_gate)
        {
            return _toHost.GetBuffer().AsSpan(0, (int)_toHost.Length).IndexOf(needle) >= 0
                   || _toClient.GetBuffer().AsSpan(0, (int)_toClient.Length).IndexOf(needle) >= 0;
        }
    }

    public long BytesSeen
    {
        get { lock (_gate) return _toHost.Length + _toClient.Length; }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient inbound = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = RelayAsync(inbound);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Stopping
        }
    }

    private async Task RelayAsync(TcpClient inbound)
    {
        TcpClient outbound = new(AddressFamily.InterNetwork);
        _open.Enqueue(inbound);
        _open.Enqueue(outbound);
        try
        {
            await outbound.ConnectAsync(IPAddress.Loopback, Target, _stop.Token);
            NetworkStream client = inbound.GetStream(), host = outbound.GetStream();
            await Task.WhenAny(PumpAsync(client, host, _toHost), PumpAsync(host, client, _toClient));
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // One side went away
        }
        finally
        {
            inbound.Dispose();
            outbound.Dispose();
        }
    }

    private async Task PumpAsync(Stream from, Stream to, MemoryStream copy)
    {
        byte[] buffer = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, _stop.Token)) > 0)
            {
                lock (_gate) copy.Write(buffer, 0, read);
                await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // One side went away
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        while (_open.TryDequeue(out TcpClient? connection)) connection.Dispose();
        await _accepting;
        _stop.Dispose();
    }
}

/// <summary>Keeps a copy of every request that leaves the encryption: its address, session, number, body and the status it got.</summary>
internal sealed class OuterRecorder() : DelegatingHandler(LoopbackClients.Handler())
{
    public sealed record Sent(Uri Address, string? Session, string? Sequence, byte[] Body, HttpStatusCode Status, string? Error);

    public ConcurrentQueue<Sent> Requests { get; } = new();

    public int Hellos => Requests.Count(r => r.Address.AbsolutePath.EndsWith(HostEncryption.HelloRoute, StringComparison.Ordinal));

    public Sent LastCall => Requests.Last(r => r.Address.AbsolutePath.EndsWith(HostEncryption.CallRoute, StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
        Requests.Enqueue(new Sent(request.RequestUri!, Header(request.Headers, HostEncryption.SessionHeader), Header(request.Headers, HostEncryption.SequenceHeader), body,
            response.StatusCode, Header(response.Headers, HostEncryption.ErrorHeader)));
        return response;
    }

    private static string? Header(System.Net.Http.Headers.HttpHeaders headers, string name)
        => headers.TryGetValues(name, out IEnumerable<string>? values) ? values.First() : null;
}

/// <summary>A WebSocket that hands out the messages it was given and keeps the ones sent to it, for testing the encrypting socket alone.</summary>
internal sealed class ScriptedWebSocket(params (WebSocketMessageType Type, byte[] Data)[] incoming) : WebSocket
{
    private readonly Queue<(WebSocketMessageType Type, byte[] Data)> _incoming = new(incoming);

    public List<(WebSocketMessageType Type, byte[] Data)> Sent { get; } = [];

    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override void Abort() { }
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Dispose() { }

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        if (!_incoming.TryDequeue(out (WebSocketMessageType Type, byte[] Data) next))
            return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "done"));
        next.Data.CopyTo(buffer.AsSpan());
        return Task.FromResult(new WebSocketReceiveResult(next.Data.Length, next.Type, true));
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        Sent.Add((messageType, buffer.ToArray()));
        return Task.CompletedTask;
    }
}

/// <summary>Shared steps for the encryption tests.</summary>
internal static class Encrypted
{
    public const string BodyMarker = "secret-body-7f3a";
    public const string ReasonMarker = "secret-reason-9c2e";
    public const string EventMarker = "secret-event-5d8e";

    public static DiscordBot Bot(string key, string rest, string gateway, bool encrypt)
    {
        DiscordBot.Builder builder = DiscordBot.NewBuilder().WithToken(key).WithRawMode().WithApiBaseUrl(rest).WithGatewayUrl(gateway).WithProxy(false);
        return (encrypt ? builder.WithEncryptedPlainConnections() : builder).Build();
    }

    /// <summary>An HttpClient that encrypts calls to <paramref name="rest"/> with the key, through the recorder.</summary>
    public static HttpClient Http(string rest, string key, OuterRecorder recorder)
    {
        HostEncryptionClient encryption = HostEncryptionClient.Create(true, rest, null)!;
        HttpClient http = new(HostEncryptionClient.Handler(encryption, recorder));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + key);
        return http;
    }

    public static GatewayClient Gateway(string key, string gateway, bool encrypt)
        => new(key, DiscordIntents.Guilds | DiscordIntents.GuildMessages, Json.Options, gatewayUri: GatewayClient.CreateGatewayUri(gateway), followResumeUrl: false, useProxy: false,
            hostEncryption: HostEncryptionClient.Create(encrypt, null, new Uri(gateway)));

    /// <summary>An encrypted gateway connection, opened and past the host's HELLO.</summary>
    public static async Task<WebSocket> OpenAsync(string gateway, string key)
    {
        ClientWebSocket socket = LoopbackClients.Socket();
        socket.Options.SetRequestHeader(HostEncryption.GatewayHeader, HostEncryption.Version);
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        try
        {
            await socket.ConnectAsync(GatewayClient.CreateGatewayUri(gateway), limit.Token);
            WebSocket secured = await HostEncryptionClient.Create(true, null, new Uri(gateway))!.SecureGatewayAsync(socket, key, limit.Token);
            Assert.Equal(10, (await NextAsync(secured)).Payload!.Value.GetProperty("op").GetInt32());
            return secured;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static Task SendAsync(WebSocket socket, string json)
        => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    public static Task IdentifyAsync(WebSocket socket, string key)
        => SendAsync(socket, $$$"""{"op":2,"d":{"token":"{{{key}}}","intents":1,"properties":{} }}""");

    /// <summary>The next message, or the close status when the host closed.</summary>
    public static async Task<(JsonElement? Payload, WebSocketCloseStatus? Close)> NextAsync(WebSocket socket)
    {
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(15));
        byte[] buffer = new byte[512 * 1024];
        int length = 0;
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), limit.Token);
            length += result.Count;
        } while (!result.EndOfMessage);
        if (result.MessageType == WebSocketMessageType.Close) return (null, result.CloseStatus);
        return (Json.Parse(Encoding.UTF8.GetString(buffer, 0, length)), null);
    }

    public static async Task<JsonElement> ReceiveOpAsync(WebSocket socket, int op)
    {
        while (true)
        {
            (JsonElement? payload, WebSocketCloseStatus? close) = await NextAsync(socket);
            Assert.Null(close);
            if (payload!.Value.GetProperty("op").GetInt32() == op) return payload.Value;
        }
    }

    public static async Task<WebSocketCloseStatus?> ReceiveCloseAsync(WebSocket socket)
    {
        while (true)
        {
            (_, WebSocketCloseStatus? close) = await NextAsync(socket);
            if (close is not null) return close;
        }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, double seconds = 20)
    {
        long end = Environment.TickCount64 + (long)(seconds * 1000);
        while (true)
        {
            if (condition()) return; // once a round: the condition may have side effects
            if (Environment.TickCount64 >= end) Assert.Fail($"The condition wasn't met within {seconds} seconds.");
            await Task.Delay(20);
        }
    }

    /// <summary>The exception, or the first one inside it, of the type; null when there is none.</summary>
    public static T? Find<T>(Exception failure) where T : Exception
    {
        for (Exception? e = failure; e is not null; e = e.InnerException)
        {
            if (e is T found) return found;
        }
        return null;
    }
}

/// <summary>A bot of this library talking to a host on plain http with the encryption on, end to end.</summary>
public sealed class HostEncryptionEndToEndTests
{
    [Fact]
    public async Task A_bot_makes_encrypted_REST_calls_and_logs_in_over_an_encrypted_gateway()
    {
        // RequireEncryption: the host takes nothing unencrypted, so this passes only if both really are encrypted
        await using PlainHost rig = await PlainHost.StartAsync(o => o with { RequireEncryption = true });
        await using DiscordBot bot = Encrypted.Bot(rig.Key, rig.Host.RestAddress, rig.Host.GatewayAddress, encrypt: true);

        RawRestResponse me = await bot.SendRawRestAsync(HttpMethod.Get, "/users/@me");
        RawRestResponse posted = await bot.SendRawRestAsync(HttpMethod.Post, "/channels/100/messages", Encoding.UTF8.GetBytes($$"""{"content":"{{Encrypted.BodyMarker}}"}"""),
            auditReason: Encrypted.ReasonMarker);
        await bot.StartAsync();
        await Encrypted.WaitUntilAsync(() => rig.Host.Clients.Any(c => c.ConnectedSessions == 1));

        Assert.Equal(200, me.StatusCode);
        Assert.Contains(PlainHost.ReplyMarker, Encoding.UTF8.GetString(me.Body));
        Assert.Equal(200, posted.StatusCode);
        // The call inside arrived whole: method, path, body, type
        Assert.Contains(rig.Backend.Calls, c => c is { Guild: PlainHost.Guild, Method: "POST", Route: "/channels/100/messages" });
        Assert.Contains(rig.Backend.Bodies, b => b.Route == "/channels/100/messages" && Encoding.UTF8.GetString(b.Body).Contains(Encrypted.BodyMarker, StringComparison.Ordinal));
        Assert.Contains(rig.Backend.Reasons, r => r == ("/channels/100/messages", Encrypted.ReasonMarker));
        Assert.True(rig.Host.Encryption.Count >= 1);
    }

    [Fact]
    public async Task The_audit_log_reason_and_query_travel_inside_and_reach_the_host_as_sent()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        OuterRecorder recorder = new();
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, recorder);
        using HttpRequestMessage request = new(HttpMethod.Get, $"{rig.Host.RestAddress}/guilds/10/roles?limit=5");
        request.Headers.TryAddWithoutValidation("X-Audit-Log-Reason", Uri.EscapeDataString(Encrypted.ReasonMarker));

        using HttpResponseMessage reply = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal("application/json", reply.Content.Headers.ContentType?.MediaType);
        Assert.Contains(rig.Backend.Calls, c => c is { Guild: PlainHost.Guild, Method: "GET", Route: "/guilds/10/roles?limit=5" });
        Assert.Contains(rig.Backend.Reasons, r => r == ("/guilds/10/roles?limit=5", Encrypted.ReasonMarker));
        // Everything left as one POST to the call route, with only the session and number outside
        Assert.All(recorder.Requests, r => Assert.True(r.Address.AbsolutePath.EndsWith(HostEncryption.HelloRoute, StringComparison.Ordinal) || r.Address.AbsolutePath.EndsWith(HostEncryption.CallRoute, StringComparison.Ordinal)));
        Assert.DoesNotContain("roles", Encoding.Latin1.GetString(recorder.LastCall.Body), StringComparison.Ordinal);
    }
}

/// <summary>What someone between the bot and the host sees.</summary>
public sealed class HostEncryptionMiddlemanTests
{
    [Fact]
    public async Task A_relay_sees_no_path_header_key_body_reply_or_event_of_encrypted_traffic()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        await using Relay relay = new(rig.Port);
        await using DiscordBot bot = Encrypted.Bot(rig.Key, relay.RestAddress, relay.GatewayAddress, encrypt: true);

        RawRestResponse me = await bot.SendRawRestAsync(HttpMethod.Get, "/users/@me");
        RawRestResponse posted = await bot.SendRawRestAsync(HttpMethod.Post, "/channels/100/messages", Encoding.UTF8.GetBytes($$"""{"content":"{{Encrypted.BodyMarker}}"}"""),
            auditReason: Encrypted.ReasonMarker);
        Assert.Equal(200, me.StatusCode);
        Assert.Contains(PlainHost.ReplyMarker, Encoding.UTF8.GetString(me.Body));
        Assert.Equal(200, posted.StatusCode);

        using GatewayClient gateway = Encrypted.Gateway(rig.Key, relay.GatewayAddress, encrypt: true);
        ConcurrentQueue<string> events = new();
        gateway.RawDispatch += (name, data, _) => events.Enqueue(name + ":" + (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("content", out JsonElement c) ? c.GetString() : ""));
        await gateway.ConnectAsync(CancellationToken.None);
        await Encrypted.WaitUntilAsync(() => events.Contains("GUILD_CREATE:"));
        rig.Host.OnDispatch("MESSAGE_CREATE", Json.Parse($$"""{"guild_id":"10","channel_id":"100","content":"{{Encrypted.EventMarker}}"}"""));
        await Encrypted.WaitUntilAsync(() => events.Contains("MESSAGE_CREATE:" + Encrypted.EventMarker));
        await gateway.DisconnectAsync();

        Assert.True(relay.Saw(HostEncryption.CallRoute)); // the traffic did go through the relay
        Assert.False(relay.Saw(rig.Key));
        Assert.False(relay.Saw("users/@me"));
        Assert.False(relay.Saw("channels/100"));
        Assert.False(relay.Saw("Authorization: Bot"));
        Assert.False(relay.Saw("X-Audit-Log-Reason"));
        Assert.False(relay.Saw(Encrypted.ReasonMarker));
        Assert.False(relay.Saw(Encrypted.BodyMarker));
        Assert.False(relay.Saw(PlainHost.ReplyMarker));
        Assert.False(relay.Saw(Encrypted.EventMarker));
        Assert.False(relay.Saw("GUILD_CREATE"));
        Assert.False(relay.Saw("heartbeat_interval"));
        Assert.False(relay.Saw("\"op\""));
    }

    [Fact]
    public async Task Without_the_opt_in_plain_addresses_stay_plain_and_a_relay_reads_everything()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        await using Relay relay = new(rig.Port);
        await using DiscordBot bot = Encrypted.Bot(rig.Key, relay.RestAddress, relay.GatewayAddress, encrypt: false);

        RawRestResponse me = await bot.SendRawRestAsync(HttpMethod.Get, "/users/@me");
        using GatewayClient gateway = Encrypted.Gateway(rig.Key, relay.GatewayAddress, encrypt: false);
        ConcurrentQueue<string> events = new();
        gateway.RawDispatch += (name, _, _) => events.Enqueue(name);
        await gateway.ConnectAsync(CancellationToken.None);
        await Encrypted.WaitUntilAsync(() => events.Contains("GUILD_CREATE"));
        await gateway.DisconnectAsync();

        Assert.Equal(200, me.StatusCode);
        Assert.Equal(0, rig.Host.Encryption.Count);
        Assert.False(relay.Saw(HostEncryption.HelloRoute));
        Assert.True(relay.Saw("users/@me"));
        Assert.True(relay.Saw(rig.Key));
        Assert.True(relay.Saw(PlainHost.ReplyMarker));
        Assert.True(relay.Saw("GUILD_CREATE"));
        Assert.Null(DiscordAddresses.Resolve(relay.RestAddress, relay.GatewayAddress).Encryption);
    }

    [Fact]
    public async Task A_wrong_client_key_cant_complete_the_handshake_for_REST_or_the_gateway()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        string wrong = ServerHosting.NewClientKey();
        await using DiscordBot bot = Encrypted.Bot(wrong, rig.Host.RestAddress, rig.Host.GatewayAddress, encrypt: true);

        HttpRequestException rest = await Assert.ThrowsAsync<HttpRequestException>(() => bot.SendRawRestAsync(HttpMethod.Get, "/users/@me"));
        using GatewayClient gateway = Encrypted.Gateway(wrong, rig.Host.GatewayAddress, encrypt: true);
        Exception connect = await Assert.ThrowsAnyAsync<Exception>(() => gateway.ConnectAsync(CancellationToken.None));

        Assert.Equal(HttpStatusCode.Unauthorized, rest.StatusCode);
        HostEncryptionRefusedException? refused = Encrypted.Find<HostEncryptionRefusedException>(connect);
        Assert.True(refused is not null, connect.ToString());
        Assert.Equal(4004, refused.CloseCode);
        Assert.Equal(0, rig.Host.Encryption.Count);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route == "/users/@me");
        Assert.All(rig.Host.Clients, c => Assert.Equal(0, c.ConnectedSessions));
    }

    [Fact]
    public async Task A_hello_with_the_right_ID_but_signed_with_another_key_or_sent_twice_or_late_is_refused()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        (string id, byte[] signingKey) = HostEncryption.ClientCredentials(rig.Key);
        (_, byte[] otherSigningKey) = HostEncryption.ClientCredentials(ServerHosting.NewClientKey());
        using ECDiffieHellman own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = own.PublicKey.ExportSubjectPublicKeyInfo();
        using HttpClient http = LoopbackClients.Http();
        async Task<HttpResponseMessage> HelloAsync(byte[] hello)
        {
            using ByteArrayContent content = new(hello);
            return await http.PostAsync(rig.Host.RestAddress + HostEncryption.HelloRoute, content);
        }

        using HttpResponseMessage forged = await HelloAsync(HostEncryption.WriteHello(HostEncryption.Rest, id, publicKey, HostEncryption.NowMs(), HostEncryption.NewNonce(), otherSigningKey));
        using HttpResponseMessage late = await HelloAsync(HostEncryption.WriteHello(HostEncryption.Rest, id, publicKey, HostEncryption.NowMs() - (long)TimeSpan.FromMinutes(20).TotalMilliseconds, HostEncryption.NewNonce(), signingKey));
        using HttpResponseMessage otherKind = await HelloAsync(HostEncryption.WriteHello(HostEncryption.Gateway, id, publicKey, HostEncryption.NowMs(), HostEncryption.NewNonce(), signingKey));
        byte[] good = HostEncryption.WriteHello(HostEncryption.Rest, id, publicKey, HostEncryption.NowMs(), HostEncryption.NewNonce(), signingKey);
        using HttpResponseMessage first = await HelloAsync(good);
        using HttpResponseMessage again = await HelloAsync(good);

        foreach (HttpResponseMessage refused in new[] { forged, late, otherKind, again })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal("handshake", refused.Headers.GetValues(HostEncryption.ErrorHeader).Single());
        }
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(1, rig.Host.Encryption.Count);
    }

    [Fact]
    public void A_host_answer_signed_with_another_key_or_for_another_hello_isnt_accepted()
    {
        string key = ServerHosting.NewClientKey();
        (string id, byte[] signingKey) = HostEncryption.ClientCredentials(key);
        (_, byte[] otherSigningKey) = HostEncryption.ClientCredentials(ServerHosting.NewClientKey());
        using ECDiffieHellman client = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using ECDiffieHellman host = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] clientKey = client.PublicKey.ExportSubjectPublicKeyInfo();
        byte[] hostKey = host.PublicKey.ExportSubjectPublicKeyInfo();
        string nonce = HostEncryption.NewNonce();
        HostEncryption.Hello hello = HostEncryption.ReadHello(HostEncryption.WriteHello(HostEncryption.Rest, id, clientKey, HostEncryption.NowMs(), nonce, signingKey))!;

        HostEncryption.HelloReply genuine = HostEncryption.ReadReply(HostEncryption.WriteReply("s1", hostKey, 3600, hello, signingKey))!;
        HostEncryption.HelloReply forged = HostEncryption.ReadReply(HostEncryption.WriteReply("s1", hostKey, 3600, hello, otherSigningKey))!;

        Assert.True(HostEncryption.HelloSigned(hello, signingKey));
        Assert.False(HostEncryption.HelloSigned(hello, otherSigningKey));
        Assert.True(HostEncryption.ReplySigned(genuine, HostEncryption.Rest, clientKey, nonce, signingKey));
        Assert.False(HostEncryption.ReplySigned(forged, HostEncryption.Rest, clientKey, nonce, signingKey));
        Assert.False(HostEncryption.ReplySigned(genuine, HostEncryption.Rest, clientKey, HostEncryption.NewNonce(), signingKey)); // another hello's number
        Assert.False(HostEncryption.ReplySigned(genuine, HostEncryption.Gateway, clientKey, nonce, signingKey));
        // The ID on the wire is neither the key's hash (what the host stores) nor the signing key
        Assert.NotEqual(Convert.ToHexString(HostEncryption.KeyHash(key)), id);
        Assert.NotEqual(Convert.ToHexString(signingKey), id);
    }

    [Fact]
    public void Both_sides_derive_the_same_two_keys_and_only_those()
    {
        (_, byte[] signingKey) = HostEncryption.ClientCredentials(ServerHosting.NewClientKey());
        using ECDiffieHellman client = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using ECDiffieHellman host = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] clientKey = client.PublicKey.ExportSubjectPublicKeyInfo();
        byte[] hostKey = host.PublicKey.ExportSubjectPublicKeyInfo();

        (byte[] clientUp, byte[] clientDown) = HostEncryption.DeriveKeys(client, hostKey, clientKey, hostKey, signingKey, "s1");
        (byte[] hostUp, byte[] hostDown) = HostEncryption.DeriveKeys(host, clientKey, clientKey, hostKey, signingKey, "s1");
        (byte[] otherSession, _) = HostEncryption.DeriveKeys(host, clientKey, clientKey, hostKey, signingKey, "s2");

        Assert.Equal(clientUp, hostUp);
        Assert.Equal(clientDown, hostDown);
        Assert.NotEqual(clientUp, clientDown);
        Assert.NotEqual(clientUp, otherSession);
    }
}

/// <summary>Replays, changed messages, and sessions that end or are lost.</summary>
public sealed class HostEncryptionSessionTests
{
    [Fact]
    public async Task A_replayed_or_changed_encrypted_call_is_refused_and_never_reaches_the_bot()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        OuterRecorder recorder = new();
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, recorder);
        using (HttpResponseMessage roles = await http.GetAsync($"{rig.Host.RestAddress}/guilds/10/roles")) Assert.Equal(HttpStatusCode.OK, roles.StatusCode);
        OuterRecorder.Sent call = recorder.LastCall;
        using HttpClient plain = LoopbackClients.Http();
        async Task<HttpResponseMessage> SendAsync(string? session, string sequence, byte[] body)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, call.Address) { Content = new ByteArrayContent(body) };
            if (session is not null) request.Headers.TryAddWithoutValidation(HostEncryption.SessionHeader, session);
            request.Headers.TryAddWithoutValidation(HostEncryption.SequenceHeader, sequence);
            return await plain.SendAsync(request);
        }
        byte[] changed = call.Body.ToArray();
        changed[^1] ^= 1;
        ulong next = ulong.Parse(call.Sequence!) + 1;

        using HttpResponseMessage replayed = await SendAsync(call.Session, call.Sequence!, call.Body);
        using HttpResponseMessage renumbered = await SendAsync(call.Session, next.ToString(System.Globalization.CultureInfo.InvariantCulture), call.Body); // the number is sealed in
        using HttpResponseMessage tampered = await SendAsync(call.Session, (next + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), changed);
        using HttpResponseMessage noSession = await SendAsync(null, call.Sequence!, call.Body);
        using HttpResponseMessage unknown = await SendAsync("not-a-session", call.Sequence!, call.Body);

        Assert.Equal((HttpStatusCode.Unauthorized, "replay"), (replayed.StatusCode, replayed.Headers.GetValues(HostEncryption.ErrorHeader).Single()));
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid"), (renumbered.StatusCode, renumbered.Headers.GetValues(HostEncryption.ErrorHeader).Single()));
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid"), (tampered.StatusCode, tampered.Headers.GetValues(HostEncryption.ErrorHeader).Single()));
        Assert.Equal((HttpStatusCode.Unauthorized, "session"), (noSession.StatusCode, noSession.Headers.GetValues(HostEncryption.ErrorHeader).Single()));
        Assert.Equal((HttpStatusCode.Unauthorized, "session"), (unknown.StatusCode, unknown.Headers.GetValues(HostEncryption.ErrorHeader).Single()));
        Assert.Single(rig.Backend.Calls, c => c.Route == "/guilds/10/roles");
    }

    [Fact]
    public async Task A_session_past_its_lifetime_is_ended_by_the_host_and_agreed_again_without_the_caller_noticing()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        // A lifetime of 100 s: the client renews on its own at 90 s, which a test run never reaches, so what ends the session
        // is the host's clock, moved here past the lifetime and the grace (as long as the lifetime when that is shorter than 5 minutes)
        rig.Host.Encryption.Lifetime = TimeSpan.FromSeconds(100);
        long movedMs = 0;
        rig.Host.Encryption.Ticks = () => Environment.TickCount64 + Interlocked.Read(ref movedMs);
        OuterRecorder recorder = new();
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, recorder);

        using (HttpResponseMessage before = await http.GetAsync($"{rig.Host.RestAddress}/users/@me")) Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        string first = recorder.LastCall.Session!;
        Assert.NotNull(rig.Host.Encryption.Get(first));
        Interlocked.Add(ref movedMs, 201_000);
        Assert.Null(rig.Host.Encryption.Get(first));
        using (HttpResponseMessage after = await http.GetAsync($"{rig.Host.RestAddress}/users/@me")) Assert.Equal(HttpStatusCode.OK, after.StatusCode);

        Assert.Equal(2, recorder.Hellos);
        Assert.NotEqual(first, recorder.LastCall.Session);
        Assert.Equal(2, rig.Backend.Calls.Count(c => c.Route == "/users/@me"));
    }

    [Fact]
    public async Task A_session_the_host_lost_is_agreed_again_and_the_call_sent_once_more()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        OuterRecorder recorder = new();
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, recorder);
        using (HttpResponseMessage before = await http.GetAsync($"{rig.Host.RestAddress}/users/@me")) Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        rig.Host.Encryption.Clear(); // as a restart does
        using HttpResponseMessage again = await http.GetAsync($"{rig.Host.RestAddress}/users/@me");

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(2, recorder.Hellos);
        Assert.Single(recorder.Requests, r => r is { Status: HttpStatusCode.Unauthorized, Error: "session" });
        Assert.Equal(2, rig.Backend.Calls.Count(c => c.Route == "/users/@me")); // the refused one wasn't carried out
    }

    [Fact]
    public async Task After_a_host_restart_a_bot_agrees_new_sessions_for_REST_and_the_gateway()
    {
        await using PlainHost first = await PlainHost.StartAsync();
        await using Relay relay = new(first.Port);
        await using DiscordBot bot = Encrypted.Bot(first.Key, relay.RestAddress, relay.GatewayAddress, encrypt: true);
        Assert.Equal(200, (await bot.SendRawRestAsync(HttpMethod.Get, "/users/@me")).StatusCode);
        await bot.StartAsync();
        await Encrypted.WaitUntilAsync(() => first.Host.Clients.Any(c => c.ConnectedSessions == 1));

        // The host comes back on another port behind the same address, knowing the same client but none of its sessions
        await using PlainHost second = await PlainHost.StartAsync(key: first.Key);
        relay.Target = second.Port;
        await first.DisposeAsync(); // stopping twice is safe, so the using above changes nothing

        await Encrypted.WaitUntilAsync(() => second.Host.Clients.Any(c => c.ConnectedSessions == 1));
        RawRestResponse me = await bot.SendRawRestAsync(HttpMethod.Get, "/users/@me");

        Assert.Equal(200, me.StatusCode);
        Assert.Contains(second.Backend.Calls, c => c.Route == "/users/@me");
        Assert.True(second.Host.Encryption.Count >= 1);
        Assert.False(relay.Saw(first.Key));
    }

    [Fact]
    public void The_replay_window_takes_each_number_once_in_any_order_within_1024()
    {
        ReplayWindow window = new();

        Assert.False(window.TryUse(0));
        Assert.True(window.TryUse(1));
        Assert.True(window.TryUse(3));
        Assert.True(window.TryUse(2));
        Assert.False(window.TryUse(2));
        Assert.False(window.TryUse(3));
        Assert.True(window.TryUse(2000));
        Assert.True(window.TryUse(1500));
        Assert.False(window.TryUse(1500));
        Assert.False(window.TryUse(900)); // older than the window
        Assert.True(window.TryUse(5000));
        Assert.False(window.TryUse(2000));
        Assert.True(window.TryUse(4999));
    }

    [Fact]
    public async Task An_encrypted_socket_message_replayed_changed_reordered_or_unencrypted_ends_the_connection()
    {
        byte[] up = RandomNumberGenerator.GetBytes(32), down = RandomNumberGenerator.GetBytes(32);
        ScriptedWebSocket wire = new();
        using EncryptedWebSocket sender = new(wire, up.ToArray(), down.ToArray(), 1024);
        await sender.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes("one")), WebSocketMessageType.Text, true, CancellationToken.None);
        await sender.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes("two")), WebSocketMessageType.Text, true, CancellationToken.None);
        byte[] first = wire.Sent[0].Data, second = wire.Sent[1].Data;
        byte[] changed = first.ToArray();
        changed[^1] ^= 1;

        Assert.All(wire.Sent, s => Assert.Equal(WebSocketMessageType.Binary, s.Type));
        Assert.DoesNotContain("one", Encoding.Latin1.GetString(first), StringComparison.Ordinal);
        Assert.Equal("one|two", await ReceiveAsync((WebSocketMessageType.Binary, first), (WebSocketMessageType.Binary, second)));
        await Assert.ThrowsAsync<WebSocketException>(() => ReceiveAsync((WebSocketMessageType.Binary, first), (WebSocketMessageType.Binary, first))); // replayed
        await Assert.ThrowsAsync<WebSocketException>(() => ReceiveAsync((WebSocketMessageType.Binary, second))); // reordered or dropped
        await Assert.ThrowsAsync<WebSocketException>(() => ReceiveAsync((WebSocketMessageType.Binary, changed)));
        await Assert.ThrowsAsync<WebSocketException>(() => ReceiveAsync((WebSocketMessageType.Text, Encoding.UTF8.GetBytes("""{"op":10}"""))));

        async Task<string> ReceiveAsync(params (WebSocketMessageType Type, byte[] Data)[] frames)
        {
            using EncryptedWebSocket receiver = new(new ScriptedWebSocket(frames), down.ToArray(), up.ToArray(), 1024);
            List<string> texts = [];
            byte[] buffer = new byte[256];
            for (int i = 0; i < frames.Length; i++)
            {
                ValueWebSocketReceiveResult result = await receiver.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                Assert.Equal(WebSocketMessageType.Text, result.MessageType);
                texts.Add(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }
            return string.Join('|', texts);
        }
    }
}

/// <summary>RequireEncryption, the opt-in's limits, and plain http on the host.</summary>
public sealed class HostEncryptionOptionTests
{
    [Fact]
    public async Task RequireEncryption_refuses_plain_REST_and_gateway_and_takes_encrypted_ones()
    {
        await using PlainHost rig = await PlainHost.StartAsync(o => o with { RequireEncryption = true });
        using HttpClient plain = LoopbackClients.Http();
        plain.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + rig.Key);

        using HttpResponseMessage rest = await plain.GetAsync($"{rig.Host.RestAddress}/users/@me");
        using ClientWebSocket socket = LoopbackClients.Socket();
        await socket.ConnectAsync(GatewayClient.CreateGatewayUri(rig.Host.GatewayAddress), CancellationToken.None);
        WebSocketCloseStatus? close = await Encrypted.ReceiveCloseAsync(socket);

        Assert.Equal(HttpStatusCode.Unauthorized, rest.StatusCode);
        Assert.Equal("required", rest.Headers.GetValues(HostEncryption.ErrorHeader).Single());
        Assert.Equal((WebSocketCloseStatus)4004, close);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route == "/users/@me");

        OuterRecorder recorder = new();
        using HttpClient encrypted = Encrypted.Http(rig.Host.RestAddress, rig.Key, recorder);
        using HttpResponseMessage encryptedReply = await encrypted.GetAsync($"{rig.Host.RestAddress}/users/@me");
        Assert.Equal(HttpStatusCode.OK, encryptedReply.StatusCode);
        using WebSocket secured = await Encrypted.OpenAsync(rig.Host.GatewayAddress, rig.Key);
        await Encrypted.IdentifyAsync(secured, rig.Key);
        await Encrypted.ReceiveOpAsync(secured, 0);
        Assert.Single(rig.Host.Clients, c => c.ConnectedSessions == 1);
        Assert.True(rig.Logged(LogLevel.Information, "RequireEncryption"));
    }

    [Fact]
    public async Task RequireEncryption_has_no_effect_on_https_and_the_encryption_isnt_offered_there()
    {
        using CertificateFolder folder = new();
        await using SelfSignedHost rig = await SelfSignedHost.StartAsync(SelfSignedHost.Options(folder.File("host.pfx")) with { RequireEncryption = true });
        HostCertificateTrust trust = HostCertificateTrust.Create(rig.Host.CertificateFingerprint, null, [new Uri(rig.Host.RestAddress)])!;
        using HttpClient http = new(HostCertificateTrust.Handler(trust, () => LoopbackClients.Handler()));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bot " + rig.Key);
        using HttpClient anonymous = new(HostCertificateTrust.Handler(trust, () => LoopbackClients.Handler()));

        using HttpResponseMessage me = await http.GetAsync($"{rig.Host.RestAddress}/users/@me");
        // Over https the route is an ordinary REST path, so without a key it gets the plain 401
        using ByteArrayContent empty = new("{}"u8.ToArray());
        using HttpResponseMessage hello = await anonymous.PostAsync(rig.Host.RestAddress + HostEncryption.HelloRoute, empty);

        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, hello.StatusCode);
        Assert.False(hello.Headers.Contains(HostEncryption.ErrorHeader));
        Assert.Equal(0, rig.Host.Encryption.Count);
        Assert.Null(HostEncryptionClient.Create(true, rig.Host.RestAddress, new Uri(rig.Host.GatewayAddress))); // nothing to encrypt on https and wss
    }

    [Fact]
    public async Task A_plain_http_host_warns_at_start_that_traffic_is_unencrypted()
    {
        await using PlainHost open = await PlainHost.StartAsync();
        await using PlainHost strict = await PlainHost.StartAsync(o => o with { RequireEncryption = true });

        Assert.True(open.Logged(LogLevel.Warning, "plain http"));
        Assert.False(strict.Logged(LogLevel.Warning, "plain http"));
    }

    [Fact]
    public void A_host_may_listen_on_plain_http_on_any_address()
    {
        new ServerHostingOptions { ListenAddress = "http://+:9080/", PublicAddress = "http://bots.example.com:9080" }.Validate();
        new ServerHostingOptions { ListenAddress = "http://0.0.0.0:9080/", PublicAddress = "https://bots.example.com" }.Validate(); // a proxy in front serves https
        new ServerHostingOptions { ListenAddress = "http://203.0.113.7:9080/", RequireEncryption = true }.Validate();
        Assert.Throws<ArgumentException>(() => new ServerHostingOptions { ListenAddress = "http://+:9080/", PublicAddress = "ws://bots.example.com:9080" }.Validate());
    }

    [Fact]
    public async Task With_the_opt_in_a_host_that_doesnt_offer_encryption_gets_nothing_unencrypted()
    {
        ConcurrentQueue<string> requests = new();
        ConcurrentQueue<WebSocketMessageType> gatewayMessages = new();
        await using WebServer server = new("http://127.0.0.1:0/", null, async (request, ct) =>
        {
            requests.Enqueue($"{request.Method} {request.Path} auth={request.Header("Authorization") is not null}");
            if (request.IsWebSocketRequest)
            {
                using WebSocket? socket = await request.AcceptWebSocketAsync();
                if (socket is null) return;
                // An older host: Discord's HELLO at once, unencrypted
                await socket.SendAsync("""{"op":10,"d":{"heartbeat_interval":41250}}"""u8.ToArray(), WebSocketMessageType.Text, true, ct);
                byte[] buffer = new byte[64 * 1024];
                try
                {
                    using CancellationTokenSource limit = new(TimeSpan.FromSeconds(5));
                    while (true)
                    {
                        ValueWebSocketReceiveResult part = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
                        if (part.MessageType == WebSocketMessageType.Close) break;
                        if (part.EndOfMessage) gatewayMessages.Enqueue(part.MessageType);
                    }
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
                {
                    // The client went away
                }
                return;
            }
            await request.ReadBodyAsync(1024 * 1024);
            await request.RespondAsync(404, """{"message":"404: Not Found","code":0}"""u8.ToArray(), "application/json");
        }, new NativeLogger(LogLevel.Warning));
        server.Start(); // on a port the system picks
        string address = $"http://127.0.0.1:{server.Port}";
        string key = ServerHosting.NewClientKey();
        await using DiscordBot bot = Encrypted.Bot(key, address + "/api/v10", address.Replace("http://", "ws://", StringComparison.Ordinal) + "/gateway", encrypt: true);

        HttpRequestException rest = await Assert.ThrowsAsync<HttpRequestException>(() => bot.SendRawRestAsync(HttpMethod.Get, "/users/@me"));
        using GatewayClient gateway = Encrypted.Gateway(key, address.Replace("http://", "ws://", StringComparison.Ordinal) + "/gateway", encrypt: true);
        Exception connect = await Assert.ThrowsAnyAsync<Exception>(() => gateway.ConnectAsync(CancellationToken.None));
        await Encrypted.WaitUntilAsync(() => !gatewayMessages.IsEmpty, 5);

        Assert.Contains("encryption", rest.Message, StringComparison.Ordinal);
        Assert.True(Encrypted.Find<HostEncryptionRefusedException>(connect) is not null, connect.ToString());
        // Only the handshake reached it: no call, no key, no login
        Assert.Contains(requests, r => r == $"POST /api/v10{HostEncryption.HelloRoute} auth=False");
        Assert.DoesNotContain(requests, r => r.Contains("users", StringComparison.Ordinal) || r.Contains("auth=True", StringComparison.Ordinal));
        Assert.All(gatewayMessages, type => Assert.Equal(WebSocketMessageType.Binary, type)); // the hello only, never the unencrypted login
    }

    [Fact]
    public async Task The_opt_in_covers_only_custom_plain_addresses_never_Discords_or_https()
    {
        DiscordAddresses plain = DiscordAddresses.Resolve("http://bots.example.com:9080/api/v10", "ws://bots.example.com:9080/gateway", encryptPlain: true);
        DiscordAddresses secure = DiscordAddresses.Resolve("https://bots.example.com/api/v10", "wss://bots.example.com/gateway", encryptPlain: true);
        DiscordAddresses discord = DiscordAddresses.Resolve(null, null, encryptPlain: true);
        DiscordAddresses discordPlain = DiscordAddresses.Resolve("http://discord.com/api/v10", null, encryptPlain: true);
        DiscordAddresses off = DiscordAddresses.Resolve("http://bots.example.com:9080/api/v10", "ws://bots.example.com:9080/gateway");

        HostEncryptionClient encryption = plain.Encryption!;
        Assert.True(encryption.AppliesToRest(new Uri("http://bots.example.com:9080/api/v10/users/@me")));
        Assert.False(encryption.AppliesToRest(new Uri("https://bots.example.com:9080/api/v10/users/@me")));
        Assert.False(encryption.AppliesToRest(new Uri("http://bots.example.com:9081/api/v10/users/@me")));
        Assert.False(encryption.AppliesToRest(new Uri("https://discord.com/api/v10/users/@me")));
        Assert.True(encryption.AppliesToGateway(plain.Gateway));
        Assert.False(encryption.AppliesToGateway(new Uri("wss://gateway.discord.gg/?v=10&encoding=json")));
        Assert.Null(secure.Encryption);
        Assert.Null(discord.Encryption);
        Assert.Null(discordPlain.Encryption);
        Assert.Null(off.Encryption);
    }

    [Fact]
    public async Task EncryptPlainConnections_in_the_options_makes_FromOptions_encrypt_its_calls()
    {
        // RequireEncryption: the host answers an unencrypted call with 401, so a 200 shows the option took effect
        await using PlainHost rig = await PlainHost.StartAsync(o => o with { RequireEncryption = true });
        await using DiscordBot encrypted = DiscordBot.FromOptions(new DiscordBotOptions
            { Token = rig.Key, RawMode = true, UseProxy = false, ApiBaseUrl = rig.Host.RestAddress, GatewayUrl = rig.Host.GatewayAddress, EncryptPlainConnections = true });
        await using DiscordBot plain = DiscordBot.FromOptions(new DiscordBotOptions
            { Token = rig.Key, RawMode = true, UseProxy = false, ApiBaseUrl = rig.Host.RestAddress, GatewayUrl = rig.Host.GatewayAddress });

        RawRestResponse me = await encrypted.SendRawRestAsync(HttpMethod.Get, "/users/@me");
        RawRestResponse refused = await plain.SendRawRestAsync(HttpMethod.Get, "/users/@me");

        Assert.Equal(200, me.StatusCode);
        Assert.Contains(PlainHost.ReplyMarker, Encoding.UTF8.GetString(me.Body));
        Assert.Equal(401, refused.StatusCode);
        Assert.True(rig.Host.Encryption.Count >= 1);
    }
}

/// <summary>The checks a plain call gets apply the same to an encrypted one.</summary>
public sealed class HostEncryptionGuardTests
{
    [Fact]
    public async Task An_encrypted_call_is_checked_by_the_guard_for_the_clients_server()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, new OuterRecorder());

        using HttpResponseMessage own = await http.GetAsync($"{rig.Host.RestAddress}/guilds/10/roles?limit=5");
        using HttpResponseMessage other = await http.GetAsync($"{rig.Host.RestAddress}/guilds/20/roles");
        using StringContent message = new("""{"content":"x"}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage otherChannel = await http.PostAsync($"{rig.Host.RestAddress}/channels/200/messages", message);

        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, otherChannel.StatusCode);
        Assert.Contains(rig.Backend.Calls, c => c is { Guild: PlainHost.Guild, Method: "GET", Route: "/guilds/10/roles?limit=5" });
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route.StartsWith("/guilds/20", StringComparison.Ordinal) || c.Route.StartsWith("/channels/200/messages", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_encrypted_call_over_the_cap_gets_the_same_429_and_retry_after()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        rig.Backend.Throws["GET /guilds/10/roles"] = new RestCallDroppedException("The server's cap of 5 calls a minute was reached (/guilds/10/roles).", TimeSpan.FromSeconds(12.5));
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, new OuterRecorder());

        using HttpResponseMessage reply = await http.GetAsync($"{rig.Host.RestAddress}/guilds/10/roles");

        Assert.Equal(HttpStatusCode.TooManyRequests, reply.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(13), reply.Headers.RetryAfter?.Delta);
        Assert.Equal("user", reply.Headers.GetValues("X-RateLimit-Scope").Single());
        using JsonDocument body = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        Assert.Equal(12.5, body.RootElement.GetProperty("retry_after").GetDouble());
    }

    [Fact]
    public async Task An_encrypted_call_with_a_body_over_the_limit_is_refused_with_413()
    {
        await using PlainHost rig = await PlainHost.StartAsync(o => o with { MaxRequestBytes = 1024 });
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, new OuterRecorder());

        using StringContent large = new($$"""{"content":"{{new string('x', 2000)}}"}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage reply = await http.PostAsync($"{rig.Host.RestAddress}/channels/100/messages", large);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, reply.StatusCode);
        Assert.DoesNotContain(rig.Backend.Calls, c => c.Route == "/channels/100/messages");
    }

    [Fact]
    public async Task A_removed_client_loses_its_encrypted_session_and_cant_agree_a_new_one()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        using HttpClient http = Encrypted.Http(rig.Host.RestAddress, rig.Key, new OuterRecorder());
        using (HttpResponseMessage before = await http.GetAsync($"{rig.Host.RestAddress}/users/@me")) Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        Assert.True(rig.Host.RemoveClient(rig.Key));
        HttpRequestException refused = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"{rig.Host.RestAddress}/users/@me"));

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Single(rig.Backend.Calls, c => c.Route == "/users/@me");
    }

    [Fact]
    public async Task The_login_limit_applies_to_encrypted_gateway_connections()
    {
        // A long interval, so the second login is refused however long the machine stalls between the two (the default is 5 s of real time)
        await using PlainHost rig = await PlainHost.StartAsync(o => o with { ClientLoginInterval = TimeSpan.FromMinutes(5) });
        using WebSocket first = await Encrypted.OpenAsync(rig.Host.GatewayAddress, rig.Key);
        using WebSocket second = await Encrypted.OpenAsync(rig.Host.GatewayAddress, rig.Key);

        await Encrypted.IdentifyAsync(first, rig.Key);
        await Encrypted.ReceiveOpAsync(first, 0);
        await Encrypted.IdentifyAsync(second, rig.Key);
        JsonElement tooSoon = await Encrypted.ReceiveOpAsync(second, 9);

        Assert.Equal(9, tooSoon.GetProperty("op").GetInt32());
        Assert.Single(rig.Host.Clients, c => c.ConnectedSessions == 1);
    }

    [Fact]
    public async Task The_per_client_gateway_request_cap_applies_to_encrypted_connections()
    {
        await using PlainHost rig = await PlainHost.StartAsync(o => o with { ClientGatewayRequestsPerMinute = 2 });
        using WebSocket socket = await Encrypted.OpenAsync(rig.Host.GatewayAddress, rig.Key);
        await Encrypted.IdentifyAsync(socket, rig.Key);
        await Encrypted.ReceiveOpAsync(socket, 0);

        for (int i = 0; i < 3; i++) await Encrypted.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0}}""");

        Assert.Equal((WebSocketCloseStatus)4008, await Encrypted.ReceiveCloseAsync(socket));
        Assert.Equal(2, rig.Backend.GatewaySends.Count);
    }

    [Fact]
    public async Task An_encrypted_gateway_message_for_another_server_is_still_refused()
    {
        await using PlainHost rig = await PlainHost.StartAsync();
        using WebSocket socket = await Encrypted.OpenAsync(rig.Host.GatewayAddress, rig.Key);
        await Encrypted.IdentifyAsync(socket, rig.Key);
        await Encrypted.ReceiveOpAsync(socket, 0);

        await Encrypted.SendAsync(socket, """{"op":31,"d":{"guild_ids":["20"]}}""");
        await Encrypted.SendAsync(socket, """{"op":31,"d":{"guild_ids":["10"]}}""");
        await Encrypted.WaitUntilAsync(() => !rig.Backend.GatewaySends.IsEmpty, 10);
        await Encrypted.SendAsync(socket, """{"op":1,"d":null}""");
        await Encrypted.ReceiveOpAsync(socket, 11);

        (ulong guild, int op, string data) = Assert.Single(rig.Backend.GatewaySends);
        Assert.Equal((PlainHost.Guild, 31, """{"guild_ids":["10"]}"""), (guild, op, data));
    }
}

/// <summary>The call format inside the encryption, and the checks it gets.</summary>
public sealed class HostEncryptionFormatTests
{
    [Fact]
    public void A_call_and_a_reply_read_back_as_written()
    {
        byte[] call = HostEncryption.WriteRequest("PATCH", "/channels/100?x=1", [new("Content-Type", "application/json"), new("X-Audit-Log-Reason", "a%20b")], "{\"a\":1}"u8);
        byte[] reply = HostEncryption.WriteResponse(429, [new("Retry-After", "3")], "{}"u8);

        HostEncryption.Envelope readCall = HostEncryption.ReadRequest(call)!;
        HostEncryption.Envelope readReply = HostEncryption.ReadResponse(reply)!;

        Assert.Equal(("PATCH", "/channels/100?x=1", "{\"a\":1}"), (readCall.Method, readCall.Target, Encoding.UTF8.GetString(readCall.Body.Span)));
        Assert.Equal(new KeyValuePair<string, string>[] { new("Content-Type", "application/json"), new("X-Audit-Log-Reason", "a%20b") }, readCall.Headers);
        Assert.Equal((429, "3", "{}"), (readReply.Status, readReply.Headers.Single().Value, Encoding.UTF8.GetString(readReply.Body.Span)));
    }

    [Fact]
    public void A_malformed_call_is_refused()
    {
        byte[] good = HostEncryption.WriteRequest("GET", "/users/@me", [], []);

        Assert.Null(HostEncryption.ReadRequest(good[..^1]));
        Assert.Null(HostEncryption.ReadRequest((byte[])[.. good, 0]));
        Assert.Null(HostEncryption.ReadRequest((byte[])[2, .. good[1..]]));
        Assert.Null(HostEncryption.ReadRequest(HostEncryption.WriteRequest("get", "/users/@me", [], [])));
        Assert.Null(HostEncryption.ReadRequest(HostEncryption.WriteRequest("GET", "users/@me", [], [])));
        Assert.Null(HostEncryption.ReadRequest(HostEncryption.WriteRequest("GET", "/users/ @me", [], [])));
        Assert.Null(HostEncryption.ReadRequest(HostEncryption.WriteRequest("GET", "/users/@me", [new("X-Bad", "a\r\nInjected: 1")], [])));
        Assert.Null(HostEncryption.ReadRequest(HostEncryption.WriteRequest("GET", "/users/@me", [new("Bad Name", "x")], [])));
    }

    [Theory]
    [InlineData("/api/v10/channels/100/messages?limit=5", true)]
    [InlineData("/api/v10/channels/../guilds/20", false)]
    [InlineData("/api/v10/channels/%2e%2e/guilds/20", false)]
    [InlineData("/api/v10/channels/100%2fmessages", false)]
    [InlineData("/api/v10/channels/100%00", false)]
    [InlineData("/api/v10/channels/100#x", false)]
    [InlineData("/api/v10/channels/100\\x", false)]
    [InlineData("/api/v10/channels/é", false)]
    public void A_call_inside_is_checked_as_a_request_line_is(string target, bool accepted)
    {
        Assert.Equal(accepted, HttpRequestHead.TrySplitTarget(target, out string path, out string query));
        if (accepted) Assert.Equal(("/api/v10/channels/100/messages", "?limit=5"), (path, query));
    }

    [Fact]
    public void Sealed_bytes_open_only_with_the_same_key_number_and_session()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] sealedBytes = HostEncryption.Seal(key, 7, "secret"u8, HostEncryption.RequestContext("s1"));

        Assert.Equal("secret", Encoding.UTF8.GetString(HostEncryption.Open(key, 7, sealedBytes, HostEncryption.RequestContext("s1"))!));
        Assert.Null(HostEncryption.Open(key, 8, sealedBytes, HostEncryption.RequestContext("s1")));
        Assert.Null(HostEncryption.Open(key, 7, sealedBytes, HostEncryption.RequestContext("s2")));
        Assert.Null(HostEncryption.Open(key, 7, sealedBytes, HostEncryption.ResponseContext("s1"))); // a reply can't pass as a call
        Assert.Null(HostEncryption.Open(RandomNumberGenerator.GetBytes(32), 7, sealedBytes, HostEncryption.RequestContext("s1")));
    }
}

/// <summary>The slow key derivation (HostEncryption.KeyRounds) and the host working client IDs out in the background.</summary>
public sealed class HostEncryptionKeyDerivationTests
{
    [Fact]
    public void The_ID_and_signing_key_come_from_100000_PBKDF2_rounds_and_match_on_both_sides()
    {
        string key = ServerHosting.NewClientKey();
        byte[] hash = HostEncryption.KeyHash(key);
        byte[] slow = Rfc2898DeriveBytes.Pbkdf2(hash, "SimpleDiscordNet.HostEncryption.v1.slow"u8.ToArray(), 100_000, HashAlgorithmName.SHA256, 32);

        (string id, byte[] signingKey) = HostEncryption.ClientCredentials(key); // the client's way
        (string hostId, byte[] hostSigningKey) = HostEncryption.Credentials(hash); // the host's way, from the stored hash

        Assert.Equal(100_000, HostEncryption.KeyRounds);
        Assert.Equal(Convert.ToHexString(HMACSHA256.HashData(slow, "SimpleDiscordNet.HostEncryption.v1.id"u8)), id);
        Assert.Equal(HMACSHA256.HashData(slow, "SimpleDiscordNet.HostEncryption.v1.sign"u8), signingKey);
        Assert.Equal(id, hostId);
        Assert.Equal(signingKey, hostSigningKey);
        // The ID on the wire isn't the fast hash of the key any more
        Assert.NotEqual(Convert.ToHexString(HMACSHA256.HashData(hash, "SimpleDiscordNet.HostEncryption.v1.id"u8)), id);
    }

    [Fact]
    public void An_unknown_ID_while_IDs_are_still_being_worked_out_is_told_to_try_again()
    {
        (string id, byte[] signingKey) = HostEncryption.ClientCredentials(ServerHosting.NewClientKey());
        using ECDiffieHellman own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] hello = HostEncryption.WriteHello(HostEncryption.Rest, id, own.PublicKey.ExportSubjectPublicKeyInfo(), HostEncryption.NowMs(), HostEncryption.NewNonce(), signingKey);
        bool working = true;
        HostEncryptionSessions sessions = new(_ => null, () => working);

        Assert.Null(sessions.Accept(hello, HostEncryption.Rest, out bool pending));
        Assert.True(pending);

        working = false;
        Assert.Null(sessions.Accept(hello, HostEncryption.Rest, out pending));
        Assert.False(pending); // nothing left to work out: the ID is simply unknown
    }

    [Fact]
    public async Task A_client_added_to_a_running_host_gets_its_ID_in_the_background_and_a_removed_one_never_does()
    {
        await using ServerHosting host = new(new ServerHostingOptions { ListenAddress = "http://127.0.0.1:0/" }, new FakeHostBackend(), new NativeLogger(LogLevel.Warning));
        string kept = ServerHosting.NewClientKey();
        string removed = ServerHosting.NewClientKey();
        (string keptId, _) = HostEncryption.ClientCredentials(kept);
        (string removedId, _) = HostEncryption.ClientCredentials(removed);

        host.AddClient(kept, 10);
        host.AddClient(removed, 11);
        Assert.True(host.RemoveClient(removed));

        HostEncryptionSessions sessions = host.Encryption;
        using ECDiffieHellman own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = own.PublicKey.ExportSubjectPublicKeyInfo();
        (_, byte[] keptKey) = HostEncryption.ClientCredentials(kept);
        (_, byte[] removedKey) = HostEncryption.ClientCredentials(removed);

        await PlainHost.WaitForEncryptionIdsAsync(host); // the background work is done, however late it ran
        HostEncryptionSessions.Agreed? agreed = sessions.Accept(HostEncryption.WriteHello(HostEncryption.Rest, keptId, publicKey, HostEncryption.NowMs(), HostEncryption.NewNonce(), keptKey), HostEncryption.Rest, out _);
        Assert.NotNull(agreed);
        Assert.Null(sessions.Accept(HostEncryption.WriteHello(HostEncryption.Rest, removedId, publicKey, HostEncryption.NowMs(), HostEncryption.NewNonce(), removedKey), HostEncryption.Rest, out bool pending));
        Assert.False(pending);
    }
}
