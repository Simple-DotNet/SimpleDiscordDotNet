using System.Globalization;
using System.Text.Json;

namespace SimpleDiscordNet.Hosting;

internal enum GuardOutcome
{
    /// <summary>Send it to Discord, at <see cref="GuardResult.Route"/>.</summary>
    Forward,

    /// <summary>The host answers it itself; <see cref="GuardResult.LocalKind"/> says which answer.</summary>
    Local,

    /// <summary>Refused with 403.</summary>
    Deny,
}

internal readonly record struct GuardResult(GuardOutcome Outcome, string? Route = null, string? LocalKind = null, string? Reason = null)
{
    public static GuardResult Allow(string route) => new(GuardOutcome.Forward, route);
    public static GuardResult Answer(string kind, string? route = null) => new(GuardOutcome.Local, route, kind);
    public static GuardResult Refuse(string reason) => new(GuardOutcome.Deny, Reason: reason);
}

/// <summary>
/// Decides what a hosted client may do through the host: only calls about its own server go through.
/// Everything not listed here is refused, so a route Discord adds later is closed until it is reviewed.
/// </summary>
internal sealed class HostRouteGuard(
    Func<ulong> applicationId,
    Func<ulong, CancellationToken, ValueTask<ulong?>> channelGuild,
    Func<ulong, CancellationToken, ValueTask<ulong?>> webhookGuild,
    Func<string, CancellationToken, ValueTask<ulong?>> inviteGuild,
    Func<string, ulong?> interactionGuild)
{
    public const string LocalGateway = "gateway";
    public const string LocalGatewayBot = "gateway-bot";
    public const string LocalMyGuilds = "my-guilds";
    /// <summary>The client's own commands; <see cref="GuardResult.Route"/> holds what follows /commands.</summary>
    public const string LocalCommands = "commands";

    /// <param name="guildId">The client's server.</param>
    /// <param name="method">GET, POST and so on.</param>
    /// <param name="path">The route without /api/v10 and without the query, for example /channels/1/messages.</param>
    /// <param name="body">The request body, read for the few routes that name another channel in it.</param>
    /// <param name="contentType">The body's media type.</param>
    public async ValueTask<GuardResult> CheckAsync(ulong guildId, string method, string path, ReadOnlyMemory<byte> body, string? contentType, CancellationToken ct)
    {
        string[] s = path.Trim('/').Split('/');
        if (s.Length == 0 || s.Any(static p => p.Length == 0 || p is "." or ".."))
            return GuardResult.Refuse("Malformed route.");
        bool get = method == "GET";
        string id = guildId.ToString(CultureInfo.InvariantCulture);

        switch (s[0])
        {
            case "gateway":
                if (!get) break;
                if (s.Length == 1) return GuardResult.Answer(LocalGateway);
                if (s.Length == 2 && s[1] == "bot") return GuardResult.Answer(LocalGatewayBot);
                break;

            case "users":
                if (s.Length >= 2 && s[1] == "@me")
                {
                    if (s.Length == 2) return get ? GuardResult.Allow(path) : GuardResult.Refuse("The bot's own profile is shared by every server and can't be changed from one.");
                    if (s.Length == 3 && s[2] == "guilds" && get) return GuardResult.Answer(LocalMyGuilds);
                    if (s.Length == 5 && s[2] == "guilds" && s[3] == id && s[4] == "member" && get) return GuardResult.Allow(path);
                    if (s[2] == "channels") return GuardResult.Refuse("Direct messages aren't available through the host.");
                    break;
                }
                if (s.Length == 2 && get && IsId(s[1])) return GuardResult.Allow(path);
                break;

            case "guilds":
                if (s.Length < 2 || s[1] != id) return GuardResult.Refuse("Only the client's own server is available.");
                if (s.Length == 2 && method == "DELETE") return GuardResult.Refuse("The host doesn't allow deleting a server.");
                return GuardResult.Allow(path);

            case "channels":
                if (s.Length < 2 || !TryId(s[1], out ulong channelId)) break;
                if (s.Length >= 3 && s[2] == "followers") return GuardResult.Refuse("Following a channel into another one isn't available through the host.");
                if (await channelGuild(channelId, ct).ConfigureAwait(false) != guildId) return GuardResult.Refuse("That channel isn't in the client's server.");
                if (s.Length >= 3 && s[2] == "messages" && method is "POST" or "PATCH")
                {
                    GuardResult? referenced = await CheckMessageReferenceAsync(guildId, body, contentType, ct).ConfigureAwait(false);
                    if (referenced is { } refused) return refused;
                }
                return GuardResult.Allow(path);

            case "webhooks":
                if (s.Length < 2 || !TryId(s[1], out ulong webhookId)) break;
                if (webhookId == applicationId())
                {
                    // Interaction follow-ups: /webhooks/{application}/{interaction token}/...
                    return s.Length >= 3 && interactionGuild(s[2]) == guildId
                        ? GuardResult.Allow(path)
                        : GuardResult.Refuse("That interaction isn't from the client's server, or its token has ended.");
                }
                return await webhookGuild(webhookId, ct).ConfigureAwait(false) == guildId
                    ? GuardResult.Allow(path)
                    : GuardResult.Refuse("That webhook isn't in the client's server.");

            case "interactions":
                if (s.Length == 4 && s[3] == "callback" && interactionGuild(s[2]) == guildId) return GuardResult.Allow(path);
                return GuardResult.Refuse("That interaction isn't from the client's server, or its token has ended.");

            case "applications":
                if (s.Length == 2 && s[1] == "@me") return get ? GuardResult.Allow(path) : GuardResult.Refuse("The application is shared by every server and can't be changed from one.");
                if (s.Length < 3 || !TryId(s[1], out ulong app) || app != applicationId()) break;
                if (s[2] == "commands")
                {
                    // The client's own commands become its server's commands, merged with the bot's own there; only its
                    // server sees them, and they update at once
                    return GuardResult.Answer(LocalCommands, "/" + string.Join('/', s.Skip(3)));
                }
                if (s[2] == "guilds" && s.Length >= 5 && s[4] == "commands")
                    return s[3] == id ? GuardResult.Answer(LocalCommands, "/" + string.Join('/', s.Skip(5))) : GuardResult.Refuse("Only the client's own server is available.");
                if (s[2] == "emojis" && get) return GuardResult.Allow(path);
                break;

            case "oauth2":
                if (get && s.Length == 3 && s[1] == "applications" && s[2] == "@me") return GuardResult.Allow(path);
                break;

            case "invites":
                if (s.Length != 2) break;
                if (get) return GuardResult.Allow(path);
                if (method == "DELETE")
                    return await inviteGuild(s[1], ct).ConfigureAwait(false) == guildId
                        ? GuardResult.Allow(path)
                        : GuardResult.Refuse("That invite isn't for the client's server.");
                break;

            case "stage-instances":
                if (s.Length == 2 && TryId(s[1], out ulong stageChannel))
                    return await channelGuild(stageChannel, ct).ConfigureAwait(false) == guildId ? GuardResult.Allow(path) : GuardResult.Refuse("That channel isn't in the client's server.");
                if (s.Length == 1 && method == "POST")
                {
                    ulong? named = ReadId(body, "channel_id");
                    return named is { } c && await channelGuild(c, ct).ConfigureAwait(false) == guildId
                        ? GuardResult.Allow(path)
                        : GuardResult.Refuse("That channel isn't in the client's server.");
                }
                break;

            case "stickers":
            case "sticker-packs":
            case "soundboard-default-sounds":
                if (get) return GuardResult.Allow(path);
                break;

            case "voice":
                if (get && s.Length == 2 && s[1] == "regions") return GuardResult.Allow(path);
                break;
        }

        return GuardResult.Refuse("That route isn't available through the host.");
    }

    /// <summary>
    /// A message that replies to or forwards another message names that message's channel; forwarding copies its text,
    /// so the named channel must be in the client's server too. Uploads carry the JSON in a form part, so a reference there is refused.
    /// </summary>
    private async ValueTask<GuardResult?> CheckMessageReferenceAsync(ulong guildId, ReadOnlyMemory<byte> body, string? contentType, CancellationToken ct)
    {
        if (body.IsEmpty) return null;
        if (contentType is not null && contentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            return body.Span.IndexOf("message_reference"u8) >= 0
                ? GuardResult.Refuse("Replies and forwards can't be sent with files through the host; send the file first.")
                : null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("message_reference", out JsonElement reference)
                || reference.ValueKind != JsonValueKind.Object) return null;
            if (reference.TryGetProperty("guild_id", out JsonElement g) && (!TryIdValue(g, out ulong named) || named != guildId))
                return GuardResult.Refuse("Replies and forwards must stay in the client's server.");
            if (reference.TryGetProperty("channel_id", out JsonElement c))
            {
                if (!TryIdValue(c, out ulong channel) || await channelGuild(channel, ct).ConfigureAwait(false) != guildId)
                    return GuardResult.Refuse("Replies and forwards must stay in the client's server.");
            }
            return null;
        }
        catch (JsonException)
        {
            return null; // Discord refuses a body it can't read
        }
    }

    private static ulong? ReadId(ReadOnlyMemory<byte> body, string property)
    {
        if (body.IsEmpty) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(property, out JsonElement value) && TryIdValue(value, out ulong id) ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryIdValue(JsonElement value, out ulong id)
    {
        id = 0;
        return value.ValueKind switch
        {
            JsonValueKind.String => TryId(value.GetString(), out id),
            JsonValueKind.Number => value.TryGetUInt64(out id),
            _ => false,
        };
    }

    private static bool IsId(string text) => TryId(text, out _);

    private static bool TryId(string? text, out ulong id)
        => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;

    /// <summary>For logs: a route with tokens hidden.</summary>
    public static string ForLog(string path) => Rest.RestRoute.Redact(path);
}
