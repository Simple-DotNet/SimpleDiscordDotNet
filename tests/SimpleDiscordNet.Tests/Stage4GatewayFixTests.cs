using System.Collections.Concurrent;
using System.Net.WebSockets;
using SimpleDiscordNet.Gateway;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>Fixes from the 2026-12-06 round-4 stage-1 review of the gateway connection.</summary>
public sealed class Stage4GatewayFixTests
{
    // ----- C-1: a close reason from the other end reaches the log scrubbed -----

    [Fact]
    public async Task A_close_reason_with_line_breaks_direction_controls_and_a_token_is_scrubbed_in_the_error_message()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        TaskCompletionSource<WebSocketException> closeError = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Error += (_, ex) =>
        {
            if (ex is WebSocketException { NativeErrorCode: 4000 } wsEx) closeError.TrySetResult(wsEx);
        };
        await gateway.ConnectAsync(CancellationToken.None);
        FakeConnection connection = await server.NextConnectionAsync();
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2);

        string token = new('A', 70);
        string reason = "bye\r\n[Error] forged line \u202E\u2028 " + token;
        await connection.Socket.CloseOutputAsync((WebSocketCloseStatus)4000, reason, CancellationToken.None);

        WebSocketException error = await closeError.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("Close: 4000 - bye", error.Message);
        Assert.DoesNotContain(error.Message.ToCharArray(), c => c is '\r' or '\n' or '\u202E' or '\u2028');
        Assert.DoesNotContain(token, error.Message);
        Assert.Contains("***", error.Message);
    }

    // ----- C-2: DisconnectAsync called from a handler on the receive loop doesn't wait for that loop -----

    [Fact]
    public async Task DisconnectAsync_waited_for_in_an_event_handler_on_the_receive_loop_finishes_without_the_close_timeout()
    {
        using FakeGateway server = new();
        // A close timeout far past the test's wait: waiting for the loop from the loop could only end by it
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false)
        {
            CloseTimeout = TimeSpan.FromSeconds(60)
        };
        TaskCompletionSource<bool> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Connected += (_, _) =>
        {
            Task disconnect = gateway.DisconnectAsync();
            finished.TrySetResult(disconnect.Wait(TimeSpan.FromSeconds(10)));
        };
        await gateway.ConnectAsync(CancellationToken.None);
        FakeConnection connection = await server.NextConnectionAsync();
        await connection.HelloAsync();
        await connection.ReceiveOpAsync(2);
        await connection.ReadyAsync("session-1", server.ResumeUrl);

        Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(gateway.WillReconnect);
        // The clean close still went out before the handler returned
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await connection.ReceiveCloseAsync());
    }

    // ----- C-3: DisconnectAsync while the first socket is opening -----

    [Fact]
    public async Task DisconnectAsync_while_the_first_socket_is_opening_closes_that_socket_cleanly()
    {
        using FakeGateway server = new();
        GatewayClient? gatewayRef = null;
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false)
        {
            // Runs once the socket is connected and before the client stores it: DisconnectAsync here sees only the old,
            // unopened socket, as it does when it comes in while ConnectAsync is still opening
            WrapSocket = ws =>
            {
                gatewayRef!.DisconnectAsync().GetAwaiter().GetResult();
                return ws;
            }
        };
        gatewayRef = gateway;

        Task connect = gateway.ConnectAsync(CancellationToken.None);
        FakeConnection connection = await server.NextConnectionAsync();
        Task<WebSocketCloseStatus?> close = connection.ReceiveCloseAsync();
        WebSocketCloseStatus? status = await close.WaitAsync(TimeSpan.FromSeconds(10));
        await connection.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        await connect.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(WebSocketCloseStatus.NormalClosure, status);
        Assert.False(gateway.WillReconnect);
        // LoopEnded would be false for a loop that never started and for one still running, so the task field is read: no loop was ever started
        Assert.Null(typeof(GatewayClient).GetField("_loopTask", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(gateway));
    }

    // ----- C-4: no ObjectDisposedException from the stop token once Dispose has run -----

    [Fact]
    public async Task A_heartbeat_sent_as_Dispose_has_run_ends_cleanly()
    {
        GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options);
        gateway.Dispose();

        // Read the stop token of a freed source: it threw ObjectDisposedException
        bool sent = await gateway.SendHeartbeatAsync(Timeout.InfiniteTimeSpan, CancellationToken.None);

        Assert.True(sent);
    }

    [Fact]
    public async Task DisconnectAsync_after_Dispose_reports_no_error()
    {
        GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options);
        ConcurrentQueue<Exception> errors = new();
        gateway.Error += (_, ex) => errors.Enqueue(ex);
        gateway.Dispose();

        await gateway.DisconnectAsync();

        Assert.Empty(errors);
    }

    // ----- C-5: a connection that never gets a HELLO is dropped and opened again -----

    [Fact]
    public async Task A_gateway_that_never_sends_HELLO_is_dropped_after_the_deadline_and_the_connection_opened_again()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false)
        {
            HelloTimeout = TimeSpan.FromMilliseconds(300)
        };
        TaskCompletionSource<Exception> timedOut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Error += (_, ex) =>
        {
            if (ex is not TimeoutException) return;
            // The 300 ms was for the silent socket. The error is raised before the connection is opened again, so the next
            // socket gets the long limit, and the test needs no real connection or HELLO within 300 ms
            gateway.HelloTimeout = TimeSpan.FromSeconds(30);
            timedOut.TrySetResult(ex);
        };
        await gateway.ConnectAsync(CancellationToken.None);
        await server.NextConnectionAsync(); // accepts the socket and says nothing

        Exception error = await timedOut.Task.WaitAsync(TimeSpan.FromSeconds(10));
        FakeConnection second = await server.NextConnectionAsync(15000);

        Assert.Contains("HELLO", error.Message);
        // The new connection logs in as usual
        await second.HelloAsync();
        await second.ReceiveOpAsync(2);
        Assert.True(gateway.WillReconnect);
    }
}
