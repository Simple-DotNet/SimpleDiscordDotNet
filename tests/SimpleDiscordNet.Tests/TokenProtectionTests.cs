using System.Reflection;
using System.Text;
using SimpleDiscordNet.Logging;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class TokenProtectionTests
{
    private const string Token = "MTIzNDU2Nzg5.abcdef.secret-part";

    /// <summary>Every byte array and string the object holds, read from its fields.</summary>
    private static (byte[][] Bytes, string[] Strings) Held(ProtectedToken token)
    {
        FieldInfo[] fields = typeof(ProtectedToken).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        object?[] values = [.. fields.Select(f => f.GetValue(token))];
        return ([.. values.OfType<byte[]>()], [.. values.OfType<string>()]);
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;

    [Fact]
    public void The_token_is_stored_encrypted_and_never_printed()
    {
        ProtectedToken token = new(Token);
        ProtectedToken again = new(Token);

        Assert.Equal(Token, token.Reveal());
        Assert.Equal("Bot " + Token, token.AuthorizationHeader());
        Assert.Equal("***", token.ToString());
        Assert.Throws<ArgumentException>(() => new ProtectedToken(" "));

        // What the object keeps: no string, and no byte array holding the token's bytes in UTF-8 or UTF-16
        (byte[][] bytes, string[] strings) = Held(token);
        Assert.Empty(strings);
        Assert.NotEmpty(bytes);
        Assert.All(bytes, b => Assert.False(Contains(b, Encoding.UTF8.GetBytes(Token)) || Contains(b, Encoding.Unicode.GetBytes(Token)), "a field holds the token in plain text"));
        // A random key each time: the same token is stored as different bytes, so the stored form isn't a fixed encoding
        (byte[][] otherBytes, _) = Held(again);
        Assert.All(bytes, b => Assert.DoesNotContain(otherBytes, o => o.AsSpan().SequenceEqual(b)));
    }

    [Fact]
    public async Task Each_REST_call_carries_the_token_and_the_client_defaults_do_not()
    {
        using RestFixture fixture = new();
        fixture.Handler.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") };

        await fixture.Rest.GetAsync<System.Text.Json.JsonElement>("/users/@me", CancellationToken.None);
        await fixture.Rest.GetAsync<System.Text.Json.JsonElement>("/users/@me", CancellationToken.None);

        Assert.Equal(2, fixture.Handler.Requests.Count);
        Assert.All(fixture.Handler.Requests, r => Assert.Equal("Bot test-token", r.Headers.Authorization?.ToString()));
        // The shared client's defaults, which every later request would carry, hold no token after the calls
        Assert.Null(fixture.Http.DefaultRequestHeaders.Authorization);
        Assert.DoesNotContain(fixture.Http.DefaultRequestHeaders, h => h.Value.Any(v => v.Contains("test-token", StringComparison.Ordinal)));
        Assert.NotEmpty(fixture.Http.DefaultRequestHeaders.UserAgent); // the defaults the REST client does set are there
    }

    [Fact]
    public void Logged_bodies_are_capped_scrubbed_and_kept_on_one_line()
    {
        string tokenShaped = "MTA5ODc2NTQzMjEwOTg3NjU0.GaBcDe.abcdefghijklmnopqrstuvwxyz0123";
        string logged = LogText.Body($"{{\"message\":\"bad\",\n\"echo\":\"{tokenShaped}\"}}");

        Assert.DoesNotContain(tokenShaped, logged);
        Assert.Contains("***", logged);
        Assert.DoesNotContain('\n', logged);

        string longBody = LogText.Body(new string('x', 1500).Replace("x", "a b"));
        Assert.Contains("more characters", longBody);
        Assert.True(longBody.Length < LogText.MaxBodyLength + 40);
        Assert.Equal(string.Empty, LogText.Body(null));
    }
}
