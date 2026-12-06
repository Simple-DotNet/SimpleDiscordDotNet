using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Hosting;
using SimpleDiscordNet.Web;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// Round-11 fixes to hosting and the web server: a multipart rewrite holds one copy of the body (H-2), a certificate
/// reloaded for Windows is disposed when the TLS context can't be made (H-3), a client's /commands/permissions gets the same
/// refusal as /commands/{id}/permissions (H-4), and the TLS handshake time limit is tested (H-6).
/// </summary>
public sealed class Stage11HostingFixTests
{
    // ----- H-2: the multipart rewrite is written into one array of its own size -----

    private static byte[] Form(string boundary, byte[] file, string payloadJson)
    {
        using MemoryStream form = new();
        void Add(string text) => form.Write(Encoding.ASCII.GetBytes(text));
        Add($"--{boundary}\r\nContent-Disposition: form-data; name=\"payload_json\"\r\nContent-Type: application/json\r\n\r\n{payloadJson}\r\n");
        Add($"--{boundary}\r\nContent-Disposition: form-data; name=\"files[0]\"; filename=\"a.bin\"\r\nContent-Type: application/octet-stream\r\n\r\n");
        form.Write(file);
        Add($"\r\n--{boundary}--\r\n");
        return form.ToArray();
    }

    [Fact]
    public void H2_the_rewritten_form_has_the_shape_it_had_and_the_new_boundary_and_the_replaced_payload()
    {
        byte[] file = [1, 2, 3, 13, 10, 255];
        Assert.True(HostMultipart.TryRead(Form("old-boundary", file, """{"content":"a"}"""), "multipart/form-data; boundary=old-boundary", out HostMultipart? form, out string? problem), problem);

        (byte[] body, string type) = form!.Write("""{"content":"b"}"""u8.ToArray());

        string boundary = type["multipart/form-data; boundary=".Length..];
        Assert.StartsWith("host-", boundary, StringComparison.Ordinal);
        byte[] expected =
        [
            .. Encoding.ASCII.GetBytes($"--{boundary}\r\nContent-Disposition: form-data; name=\"payload_json\"\r\nContent-Type: application/json\r\n\r\n{{\"content\":\"b\"}}\r\n"),
            .. Encoding.ASCII.GetBytes($"--{boundary}\r\nContent-Disposition: form-data; name=\"files[0]\"; filename=\"a.bin\"\r\nContent-Type: application/octet-stream\r\n\r\n"),
            .. file,
            .. Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n"),
        ];
        Assert.Equal(expected, body);
    }

    [Fact]
    public void H2_rewriting_a_form_allocates_one_copy_of_it_and_not_the_growth_of_a_stream_plus_a_copy()
    {
        // GC allocation on this thread, which the rewrite doesn't spread over others and which doesn't depend on the buffer
        // pool (the rewrite uses none). The old code grew a MemoryStream (its capacities add up to about 2 to 4 times the
        // body) and then copied it with ToArray (once more)
        byte[] file = new byte[8 * 1024 * 1024];
        new Random(1).NextBytes(file);
        byte[] original = Form("old-boundary", file, """{"content":"a"}""");
        Assert.True(HostMultipart.TryRead(original, "multipart/form-data; boundary=old-boundary", out HostMultipart? form, out string? problem), problem);

        long before = GC.GetAllocatedBytesForCurrentThread();
        (byte[] body, _) = form!.Write(null);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(body.Length, original.Length - 1024, original.Length + 1024);
        Assert.True(allocated <= body.Length + 16 * 1024, $"The rewrite of a {body.Length} byte form allocated {allocated} bytes.");
    }

    // ----- H-3: a certificate reloaded for this system is disposed when the TLS context can't be made -----

    private static X509Certificate2 Certificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    }

    [Fact]
    public void H3_a_failing_TLS_context_disposes_the_reloaded_certificate_and_never_the_apps_own()
    {
        using X509Certificate2 own = Certificate();
        X509Certificate2? given = null;

        InvalidOperationException thrown = Assert.Throws<InvalidOperationException>(() => ServerCertificate.FromCertificate(own, usable =>
        {
            given = usable;
            throw new InvalidOperationException("no context");
        }));

        Assert.Equal("no context", thrown.Message);
        Assert.NotNull(given);
        // The app's own certificate is still usable, whether or not it was the one passed on (it is, except on Windows,
        // where a copy is made)
        Assert.NotEqual(IntPtr.Zero, own.Handle);
        if (!ReferenceEquals(given, own)) Assert.Equal(IntPtr.Zero, given!.Handle); // the copy was disposed
    }

    [Fact]
    public void H3_a_certificate_whose_context_is_made_is_served_and_disposed_with_the_server_certificate()
    {
        using X509Certificate2 own = Certificate();
        X509Certificate2? given = null;

        ServerCertificate served = ServerCertificate.FromCertificate(own, usable =>
        {
            given = usable;
            return System.Net.Security.SslStreamCertificateContext.Create(usable, null, offline: true);
        });
        Assert.NotEqual(IntPtr.Zero, given!.Handle);
        served.Dispose();

        Assert.NotEqual(IntPtr.Zero, own.Handle); // the app's own is never disposed by the server certificate
        if (!ReferenceEquals(given, own)) Assert.Equal(IntPtr.Zero, given.Handle);
    }

    // ----- H-4: /commands/permissions is refused like /commands/{id}/permissions -----

    private static string? Message(RawRestResponse reply) => System.Text.Json.JsonDocument.Parse(reply.Body).RootElement.GetProperty("message").GetString();

    [Theory]
    [InlineData("/permissions")]
    [InlineData("/permissions/")]
    [InlineData("/123/permissions")]
    [InlineData("/123/permissions/456")]
    public async Task H4_every_permissions_route_of_a_clients_commands_is_answered_403_with_the_permissions_text(string rest)
    {
        FakeHostBackend backend = new();

        foreach (string method in new[] { "GET", "PUT", "POST", "DELETE" })
        {
            RawRestResponse reply = await backend.Commands.ClientCallAsync(HostRig.Guild, method, rest, default, CancellationToken.None);

            Assert.Equal(403, reply.StatusCode);
            Assert.Equal("Command permissions aren't available through the host.", Message(reply));
        }
        Assert.Empty(backend.Calls); // nothing went to Discord
    }

    [Fact]
    public async Task H4_a_route_that_is_neither_an_id_nor_permissions_is_still_an_unknown_command()
    {
        FakeHostBackend backend = new();

        RawRestResponse reply = await backend.Commands.ClientCallAsync(HostRig.Guild, "GET", "/not-an-id", default, CancellationToken.None);

        Assert.Equal(404, reply.StatusCode);
        Assert.Equal("Unknown application command", Message(reply));
    }

    // ----- H-6: a client that doesn't start the TLS handshake is closed when WebServerLimits.HandshakeTimeout is up -----

    /// <summary>
    /// Real time, on purpose: the limit is a timer on a socket read, and nothing here moves it. The handshake time is 1 s
    /// and the waits are 10 to 15 s, so a server without the limit (the default is 10 s, and without the timer there is
    /// none) fails this test by its own wait, not by a flaky margin.
    /// </summary>
    [Fact]
    public async Task H6_a_client_that_sends_nothing_to_a_TLS_server_is_closed_after_the_handshake_time_and_its_connection_is_counted_out()
    {
        using X509Certificate2 certificate = WebServerTestCertificates.SelfSigned();
        using ServerCertificate served = ServerCertificate.FromCertificate(certificate);
        await using WebServer server = new("https://127.0.0.1:0/", served, (_, _) => Task.CompletedTask, null, new WebServerLimits { HandshakeTimeout = TimeSpan.FromSeconds(1) });
        server.Start();
        using TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Port);

        await HostRig.WaitUntil(() => server.OpenConnections == 1); // counted while it waits for the client's first bytes

        // The client sends nothing. The server closes the connection once the handshake time is up
        byte[] buffer = new byte[64];
        using CancellationTokenSource wait = new(TimeSpan.FromSeconds(15));
        int read;
        try { read = await tcp.GetStream().ReadAsync(buffer, wait.Token); }
        catch (IOException) { read = 0; } // closed by a reset instead of a FIN
        Assert.Equal(0, read);
        await HostRig.WaitUntil(() => server.OpenConnections == 0);
    }
}
