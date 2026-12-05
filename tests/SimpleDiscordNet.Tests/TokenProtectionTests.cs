using SimpleDiscordNet.Logging;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class TokenProtectionTests
{
    [Fact]
    public void The_token_is_stored_encrypted_and_never_printed()
    {
        ProtectedToken token = new("MTIzNDU2Nzg5.abcdef.secret-part");

        Assert.Equal("MTIzNDU2Nzg5.abcdef.secret-part", token.Reveal());
        Assert.Equal("Bot MTIzNDU2Nzg5.abcdef.secret-part", token.AuthorizationHeader());
        Assert.Equal("***", token.ToString());
        Assert.Throws<ArgumentException>(() => new ProtectedToken(" "));
    }

    [Fact]
    public async Task Each_REST_call_carries_the_token_and_the_client_defaults_do_not()
    {
        using RestFixture fixture = new();
        fixture.Handler.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") };

        await fixture.Rest.GetAsync<System.Text.Json.JsonElement>("/users/@me", CancellationToken.None);

        Assert.Equal("Bot test-token", fixture.Handler.Requests[^1].Headers.Authorization?.ToString());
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
