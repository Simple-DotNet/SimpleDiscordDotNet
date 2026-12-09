using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SimpleDiscordNet;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Rest;
using Xunit;

namespace SimpleDiscordNet.Tests;

internal static class Json
{
    public static JsonSerializerOptions Options { get; } = new DiscordBotOptions().JsonOptions;

    /// <summary>A copy of the root, so the document (and the pooled memory it rents) is released at once.</summary>
    public static JsonElement Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public const string User = """{"id":"80351110224678912","username":"Nelly","discriminator":"0","global_name":"Nell","avatar":"8342729096ea3675442027381ff50dfe","bot":true,"public_flags":64,"accent_color":16711680}""";
    public const string Role = """{"id":"41771983423143936","name":"Mods","color":3447003,"hoist":true,"position":1,"permissions":"66321471","managed":false,"mentionable":false}""";
    public const string Member = "{\"user\":" + User + ",\"nick\":\"Nick\",\"roles\":[\"41771983423143936\"],\"joined_at\":\"2015-04-26T06:26:56.936000+00:00\",\"deaf\":false,\"mute\":false,\"flags\":0,\"pending\":false,\"permissions\":\"8\"}";
    public const string Channel = """{"id":"41771983423143937","guild_id":"41771983423143938","name":"general","type":0,"position":6,"permission_overwrites":[{"id":"41771983423143936","type":0,"allow":"1024","deny":"2048"}],"nsfw":true,"topic":"chat","parent_id":"399942396007890945"}""";
    public const string Guild = "{\"id\":\"197038439483310086\",\"name\":\"Testers\",\"icon\":\"abc\",\"owner_id\":\"73193882359173120\",\"afk_channel_id\":null,\"afk_timeout\":300,\"verification_level\":3,\"member_count\":12,\"features\":[\"COMMUNITY\"],\"roles\":[" + Role + "],\"emojis\":[{\"id\":\"1\",\"name\":\"x\",\"roles\":[],\"animated\":false}],\"premium_tier\":3,\"preferred_locale\":\"en-US\"}";
    public const string Message = "{\"id\":\"334385199974967042\",\"channel_id\":\"290926798999357250\",\"author\":" + User + ",\"content\":\"hi\",\"timestamp\":\"2017-07-11T17:27:07.299000+00:00\",\"edited_timestamp\":null,\"tts\":false,\"mention_everyone\":false,\"mentions\":[],\"mention_roles\":[\"41771983423143936\"],\"attachments\":[{\"id\":\"1\",\"filename\":\"a.png\",\"size\":10,\"url\":\"https://x/y\"}],\"embeds\":[],\"pinned\":false,\"type\":0}";
}

/// <summary>Records outgoing HTTP requests and answers them with a canned response.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; }
        = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };

    private readonly List<HttpRequestMessage> _requests = [];
    private string? _lastBody;

    /// <summary>A copy of the requests seen so far, taken under the lock, so a test may read it while calls still run.</summary>
    public IReadOnlyList<HttpRequestMessage> Requests
    {
        get { lock (_requests) return _requests.ToArray(); }
    }

    public string? LastBody
    {
        get { lock (_requests) return _lastBody; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        // Together, so a test that sees a new request can read its body
        lock (_requests)
        {
            _lastBody = body;
            _requests.Add(request);
        }
        return Respond(request);
    }
}

internal sealed class RestFixture : IDisposable
{
    public StubHandler Handler { get; } = new();
    public NativeLogger Logger { get; } = new();
    public List<string> Logs { get; } = [];
    public RestClient Rest { get; }

    /// <summary>The client the REST client sends through, for tests that check what it holds.</summary>
    public HttpClient Http { get; }

    public RestFixture()
    {
        Logger.Logged += (_, message) => Logs.Add(message.Message);
        Http = new HttpClient(Handler);
        Rest = new RestClient(Http, "test-token", Json.Options, Logger, new RateLimiter());
    }

    public void Dispose()
    {
        Rest.Dispose();
        Http.Dispose(); // the handler too
    }
}

/// <summary>A local WebSocket server that speaks just enough of the gateway protocol for tests.</summary>
internal sealed class FakeGateway : IDisposable
{
    private readonly HttpListener _listener;
    private readonly Channel<FakeConnection> _connections = Channel.CreateUnbounded<FakeConnection>();
    private readonly CancellationTokenSource _cts = new();
    private readonly int _port;

    // Every accepted connection, kept until Dispose. HttpListener's server-side WebSocket has a finalizer that closes the
    // HTTP response under it, which writes a second "101 Switching Protocols" onto the live connection. A test that
    // throws away a connection it was handed ("accepts the socket and says nothing") would then see the client read
    // those bytes as a compressed frame as soon as any garbage collection ran, which a busy full run makes certain.
    private readonly List<FakeConnection> _accepted = [];

    public FakeGateway()
    {
        // HttpListener can't take port 0, so a free port is picked first; one taken meanwhile is tried again on another
        (_listener, string url) = Cluster.OnFreePort(url =>
        {
            HttpListener listener = new();
            listener.Prefixes.Add(url + "/");
            return listener;
        }, listener => listener.Start());
        _port = new Uri(url).Port;
        _ = AcceptLoopAsync();
    }

    // 127.0.0.1 and not localhost: the listener's prefix is the same address, so it listens on the loopback only. A
    // localhost prefix would listen on every address of the machine on Windows (http.sys)
    public Uri Uri => new($"ws://127.0.0.1:{_port}/?v=10&encoding=json");
    public string ResumeUrl => $"ws://127.0.0.1:{_port}/resume";

    private async Task AcceptLoopAsync()
    {
        HttpListenerContext? context = null;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                context = await _listener.GetContextAsync();
                HttpListenerWebSocketContext ws = await context.AcceptWebSocketAsync(null);
                FakeConnection connection = new(ws.WebSocket, context.Request.Url!.AbsolutePath);
                context = null;
                lock (_accepted) _accepted.Add(connection);
                await _connections.Writer.WriteAsync(connection);
            }
        }
        catch (Exception ex)
        {
            // Closing the listener ends the wait for a request with an exception: that is the end of a test. Anything else
            // (a request that isn't a WebSocket upgrade, say) ends the loop for good, so a later connection would never
            // be accepted: it is handed to the test as the cause instead, which NextConnectionAsync then throws at once
            // rather than after its time limit
            if (Volatile.Read(ref _disposed) == 0 && !_cts.IsCancellationRequested)
            {
                try { context?.Response.Abort(); } catch (Exception) { /* nothing more to do for a request that already failed */ }
                _connections.Writer.TryComplete(ex);
            }
        }
    }

    /// <summary>How many connections the client has opened so far.</summary>
    public int AcceptedCount
    {
        get { lock (_accepted) return _accepted.Count; }
    }

    public async Task<FakeConnection> NextConnectionAsync(int timeoutMs = 10000)
    {
        using CancellationTokenSource timeout = new(timeoutMs);
        return await _connections.Reader.ReadAsync(timeout.Token);
    }

    /// <summary>Stops listening. A second call does nothing, so a test may stop the server early inside a using.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _listener.Close();
        _cts.Dispose();
        // Closed here, not left to the garbage collector (see _accepted)
        FakeConnection[] open;
        lock (_accepted)
        {
            open = [.. _accepted];
            _accepted.Clear();
        }
        foreach (FakeConnection connection in open)
        {
            try { connection.Socket.Dispose(); } catch (Exception) { /* already closed */ }
        }
    }

    private int _disposed;
}

/// <summary>
/// A test that needs the IPv6 loopback address (::1). Skipped, with the reason, on a machine where it can't be bound,
/// such as a container without IPv6.
/// </summary>
internal sealed class IPv6LoopbackFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Available = new(static () =>
    {
        if (!Socket.OSSupportsIPv6) return false;
        try
        {
            using Socket probe = new(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            probe.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    });

    public IPv6LoopbackFactAttribute()
    {
        if (!Available.Value) Skip = "The IPv6 loopback address (::1) isn't available on this machine.";
    }
}

/// <summary>A test that only means something on Windows. Skipped, with the reason, on other systems, so it is never
/// reported as passed there without having run.</summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Runs on Windows only.";
    }
}

/// <summary>A test that only means something on Linux. Skipped, with the reason, on other systems, so it is never
/// reported as passed there without having run.</summary>
internal sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "Runs on Linux only.";
    }
}

internal sealed class FakeConnection(WebSocket socket, string path)
{
    public string Path { get; } = path;
    public WebSocket Socket { get; } = socket;

    public Task SendAsync(string json)
        => Socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    public Task SendBinaryAsync(byte[] frame)
        => Socket.SendAsync(frame, WebSocketMessageType.Binary, true, CancellationToken.None);

    public Task HelloAsync(int heartbeatIntervalMs = 60000)
        => SendAsync($$"""{"op":10,"d":{"heartbeat_interval":{{heartbeatIntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture)}}},"s":null,"t":null}""");

    public Task ReadyAsync(string sessionId, string resumeUrl, int seq = 1)
        => SendAsync($$"""{"op":0,"s":{{seq.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"t":"READY","d":{"session_id":"{{sessionId}}","resume_gateway_url":"{{resumeUrl}}",""" + """ "user":{"id":"1","username":"bot"}}}""");

    public Task CloseAsync(int code)
        => Socket.CloseOutputAsync((WebSocketCloseStatus)code, "test", CancellationToken.None);

    /// <summary>Reads the next frame, returning its opcode, or -1 when the client closed the socket.</summary>
    public async Task<(int Op, JsonElement Payload, WebSocketCloseStatus? Close)> ReceiveAsync(int timeoutMs = 10000)
    {
        using CancellationTokenSource timeout = new(timeoutMs);
        byte[] buffer = new byte[16384];
        using MemoryStream message = new();
        while (true)
        {
            WebSocketReceiveResult result = await Socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return (-1, default, result.CloseStatus);
            }

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                using JsonDocument doc = JsonDocument.Parse(message.ToArray());
                JsonElement root = doc.RootElement.Clone();
                return (root.GetProperty("op").GetInt32(), root, null);
            }
        }
    }

    /// <summary>Reads frames until one with the given opcode arrives.</summary>
    public async Task<JsonElement> ReceiveOpAsync(int op, int timeoutMs = 10000)
    {
        while (true)
        {
            (int received, JsonElement payload, _) = await ReceiveAsync(timeoutMs);
            if (received == op) return payload;
            if (received == -1) throw new InvalidOperationException($"Socket closed while waiting for op {op}.");
        }
    }

    /// <summary>Reads frames until the client closes, returning the close status it sent.</summary>
    public async Task<WebSocketCloseStatus?> ReceiveCloseAsync(int timeoutMs = 10000)
    {
        while (true)
        {
            (int received, _, WebSocketCloseStatus? close) = await ReceiveAsync(timeoutMs);
            if (received == -1) return close;
        }
    }
}
