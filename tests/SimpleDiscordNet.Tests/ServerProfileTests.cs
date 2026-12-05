using System.Net;
using System.Text.Json;
using SimpleDiscordNet.Entities;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class ServerProfileTests
{
    [Fact]
    public void Only_set_fields_are_sent_and_removed_ones_are_null()
    {
        JsonElement json = Json.Parse(System.Text.Encoding.UTF8.GetString(new ServerProfileUpdate()
            .WithNickname("Helper")
            .ClearAvatar()
            .WithBanner([1, 2, 3], "image/png")
            .ToJson()));

        Assert.Equal("Helper", json.GetProperty("nick").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("avatar").ValueKind);
        Assert.Equal("data:image/png;base64,AQID", json.GetProperty("banner").GetString());
        Assert.False(json.TryGetProperty("bio", out _));
    }

    [Fact]
    public void A_bad_image_type_or_an_empty_update_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new ServerProfileUpdate().WithAvatar([1], "png"));
        Assert.Throws<ArgumentException>(() => new ServerProfileUpdate().WithAvatar([], "image/png"));
        Assert.True(new ServerProfileUpdate().IsEmpty);
    }

    [Fact]
    public async Task The_bot_patches_its_own_member_and_throws_when_refused()
    {
        using BotFixture fixture = new();
        fixture.RespondWith("{}");

        await fixture.Bot.SetServerProfileAsync(7, new ServerProfileUpdate().WithBio("hi"), reason: "rebrand");

        Assert.Equal(HttpMethod.Patch, fixture.Handler.Requests[^1].Method);
        Assert.Equal("/guilds/7/members/@me", fixture.LastRoute);
        Assert.Equal("""{"bio":"hi"}""", fixture.Handler.LastBody);

        fixture.Handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"code":50013}""") };
        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Bot.SetServerProfileAsync(7, new ServerProfileUpdate().WithNickname(null)));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Bot.SetServerProfileAsync(7, new ServerProfileUpdate()));
    }
}
