using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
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

    /// <summary>A JSON body over <see cref="HostRouteGuard.MaxJsonBytes"/>, refused with 413 before any of it is read.</summary>
    TooLarge,

    /// <summary>No room among the server's limits on bodies in memory for reading the JSON body; refused with 503, to be tried again.</summary>
    Busy,
}

/// <param name="Body">For a checked body: the body to send instead of the client's, written from what was checked.</param>
/// <param name="ContentType">The type of <paramref name="Body"/>.</param>
internal readonly record struct GuardResult(GuardOutcome Outcome, string? Route = null, string? LocalKind = null, string? Reason = null, byte[]? Body = null, string? ContentType = null)
{
    public static GuardResult Allow(string route) => new(GuardOutcome.Forward, route);
    public static GuardResult Allow(string route, byte[] body, string contentType) => new(GuardOutcome.Forward, route, Body: body, ContentType: contentType);
    public static GuardResult Answer(string kind, string? route = null) => new(GuardOutcome.Local, route, kind);
    public static GuardResult Refuse(string reason) => new(GuardOutcome.Deny, Reason: reason);
    public static GuardResult TooLarge(string reason) => new(GuardOutcome.TooLarge, Reason: reason);
    public static GuardResult Busy(string reason) => new(GuardOutcome.Busy, Reason: reason);
}

/// <summary>
/// Decides what a hosted client may do through the host: only calls about its own server go through.
/// Everything not listed here is refused, so a route Discord adds later is closed until it is reviewed.
/// </summary>
/// <param name="applicationId">The bot's application ID.</param>
/// <param name="channelGuild">The server of a channel (asking server, channel), or null when it isn't known.</param>
/// <param name="webhookGuild">
/// The server of a webhook (asking server, webhook, the webhook's token when the route has one: the lookup then needs no
/// permission in the server).
/// </param>
/// <param name="inviteGuild">The server of an invite (asking server, code).</param>
/// <param name="interactionGuild">The server an interaction token was passed to a client for.</param>
/// <param name="ownerComponent">True when the bot itself handles a button, menu or modal ID in the server.</param>
internal sealed class HostRouteGuard(
    Func<ulong> applicationId,
    Func<ulong, ulong, CancellationToken, ValueTask<ulong?>> channelGuild,
    Func<ulong, ulong, string?, CancellationToken, ValueTask<ulong?>> webhookGuild,
    Func<ulong, string, CancellationToken, ValueTask<ulong?>> inviteGuild,
    Func<string, ulong?> interactionGuild,
    Func<ulong, string, bool>? ownerComponent = null)
{
    public const string LocalGateway = "gateway";
    public const string LocalGatewayBot = "gateway-bot";
    public const string LocalMyGuilds = "my-guilds";
    /// <summary>The application, with only what a client needs.</summary>
    public const string LocalApplication = "application";
    /// <summary>The client's own commands; <see cref="GuardResult.Route"/> holds what follows /commands.</summary>
    public const string LocalCommands = "commands";
    /// <summary>The client's application emojis; <see cref="GuardResult.Route"/> is "/" or "/{emoji ID}".</summary>
    public const string LocalEmojis = "emojis";

    // A body read twice must mean one thing: a repeated key is refused rather than read as the first or the last
    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };
    private static readonly JsonWriterOptions Rewrite = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// How many bytes of the server's room for bodies in memory a call takes for each byte of a JSON body the host reads
    /// (see the reserve of <see cref="CheckAsync"/>). Reading a body builds an index of it, 12 bytes for each value, name,
    /// array or object start and end: up to 8 times the body (for text such as "[],[],"), in a buffer that grows by
    /// doubling to a power of two, so up to 16 times the body at the end and as much again in the smaller buffers it
    /// grew from; then the body is written again and copied, 2 times. That comes to at most 34 times. Measured with a cold
    /// buffer pool, one call, bodies of "[],[]," and "0,0,": 16 to 33.5 times the body, the most for a body just over a size
    /// at which the index buffer doubles. 36 covers it with a margin.
    /// </summary>
    public const int JsonReserveFactor = 36;

    /// <summary>
    /// The largest JSON body a client's call may carry for the host to read (<see cref="ServerHostingOptions.MaxJsonBodyBytes"/>);
    /// a larger one is refused before any of it is read. A client's call only: the owner's own code is trusted.
    /// </summary>
    public int MaxJsonBytes { get; init; } = ServerHostingOptions.DefaultMaxJsonBodyBytes;

    /// <param name="guildId">The client's server.</param>
    /// <param name="method">GET, POST and so on.</param>
    /// <param name="path">
    /// The route without /api/v10 and without the query, for example /channels/1/messages, as the caller sent it. It is
    /// checked in its canonical form (see <see cref="Canonical"/>), and a route that goes on is that form, so what is
    /// sent is exactly what was checked.
    /// </param>
    /// <param name="body">The request body, read for the few routes that name another channel or server in it.</param>
    /// <param name="contentType">The body's media type.</param>
    /// <param name="client">
    /// True for a hosted client's call: a message, interaction reply or webhook message it sends may not carry a button,
    /// menu or modal ID the bot itself handles, since a click on it would run the bot's handler. False for the owner's
    /// own code through a <see cref="HostedServer"/>, which may use the bot's IDs.
    /// </param>
    /// <param name="reserve">
    /// Takes room for the given number of bytes among the server's limits on request bodies in memory, held until the
    /// call is answered, and says false when there isn't any. Called for a client's call, before a JSON body is read
    /// (the host's own reading of it and the copies it makes take more memory than the body: see
    /// <see cref="JsonReserveFactor"/>), with <see cref="JsonReserveFactor"/> times the body's length. Null: not counted.
    /// </param>
    /// <returns>
    /// A client's JSON body the host reads (the guard's own checks, the client's commands and emojis) over
    /// <see cref="MaxJsonBytes"/> comes back as <see cref="GuardOutcome.TooLarge"/>, and one there is no room for as
    /// <see cref="GuardOutcome.Busy"/>; in both nothing of it was read.
    /// </returns>
    public async ValueTask<GuardResult> CheckAsync(ulong guildId, string method, string path, ReadOnlyMemory<byte> body, string? contentType, CancellationToken ct, bool client = true, Func<long, bool>? reserve = null)
    {
        JsonRoom room = client ? new JsonRoom(MaxJsonBytes, reserve) : new JsonRoom(int.MaxValue, null);
        GuardResult result = await CheckRouteAsync(guildId, method, path, body, contentType, ct, client, room).ConfigureAwait(false);
        // The host reads the body of a client's command or emoji call itself, so it counts the same
        if (result is { Outcome: GuardOutcome.Local, LocalKind: LocalCommands or LocalEmojis } && !body.IsEmpty && room.Take(body.Length) is { } refused) return refused;
        return result;
    }

    /// <summary>The cap and the room for reading JSON bodies in one call (see <see cref="CheckAsync"/>).</summary>
    private readonly record struct JsonRoom(int Max, Func<long, bool>? Reserve)
    {
        /// <summary>Null when a JSON body of this length may be read (the room is taken), otherwise why not.</summary>
        public GuardResult? Take(int length)
        {
            if (length > Max) return GuardResult.TooLarge($"A JSON body is at most {Max} bytes.");
            if (Reserve is not null && !Reserve(JsonReserveFactor * (long)length)) return GuardResult.Busy("Too many request bodies are being read at once.");
            return null;
        }
    }

    private async ValueTask<GuardResult> CheckRouteAsync(ulong guildId, string method, string path, ReadOnlyMemory<byte> body, string? contentType, CancellationToken ct, bool client, JsonRoom room)
    {
        if (Canonical(path) is not { } canonical) return GuardResult.Refuse("Malformed route.");
        path = canonical;
        string[] s = path.Trim('/').Split('/');
        if (s.Length == 0 || s.Any(static p => p.Length == 0 || p is "." or ".."))
            return GuardResult.Refuse("Malformed route.");
        // The fixed parts of a route are compared without regard to case, in case Discord reads them that way; IDs are
        // digits, and tokens and invite codes are read from s as sent
        string[] k = Array.ConvertAll(s, static p => p.ToLowerInvariant());
        bool get = method == "GET";
        string id = guildId.ToString(CultureInfo.InvariantCulture);

        switch (k[0])
        {
            case "gateway":
                if (!get) break;
                if (s.Length == 1) return GuardResult.Answer(LocalGateway);
                if (s.Length == 2 && k[1] == "bot") return GuardResult.Answer(LocalGatewayBot);
                break;

            case "users":
                if (s.Length >= 2 && k[1] == "@me")
                {
                    if (s.Length == 2) return get ? GuardResult.Allow(path) : GuardResult.Refuse("The bot's own profile is shared by every server and can't be changed from one.");
                    if (s.Length == 3 && k[2] == "guilds" && get) return GuardResult.Answer(LocalMyGuilds);
                    if (s.Length == 5 && k[2] == "guilds" && s[3] == id && k[4] == "member" && get) return GuardResult.Allow(path);
                    if (k[2] == "channels") return GuardResult.Refuse("Direct messages aren't available through the host.");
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
                if (s.Length >= 3 && k[2] == "followers") return GuardResult.Refuse("Following a channel into another one isn't available through the host.");
                if (await channelGuild(guildId, channelId, ct).ConfigureAwait(false) != guildId) return GuardResult.Refuse("That channel isn't in the client's server.");
                if (s.Length >= 3 && k[2] == "messages" && method is "POST" or "PATCH")
                {
                    return await CheckBodyAsync(path, body, contentType, allowFiles: true,
                        async (root, token) => OwnerIds(guildId, root, client) ?? await MessageReferenceAsync(guildId, root, token).ConfigureAwait(false), ct, room).ConfigureAwait(false);
                }
                // A forum or media post: a thread made with its first message, whose buttons are checked
                if (s.Length == 3 && k[2] == "threads" && method == "POST")
                    return await CheckBodyAsync(path, body, contentType, allowFiles: true, (root, _) => ValueTask.FromResult(OwnerIds(guildId, root, client)), ct, room).ConfigureAwait(false);
                if (s.Length == 3 && k[2] == "send-soundboard-sound" && method == "POST")
                    return await CheckBodyAsync(path, body, contentType, allowFiles: false, (root, _) => ValueTask.FromResult(SoundSource(guildId, root)), ct, room).ConfigureAwait(false);
                return GuardResult.Allow(path);

            case "webhooks":
                if (s.Length < 2 || !TryId(s[1], out ulong webhookId)) break;
                if (webhookId == applicationId())
                {
                    // Interaction follow-ups: /webhooks/{application}/{interaction token}/...
                    if (s.Length < 3 || interactionGuild(s[2]) != guildId)
                        return GuardResult.Refuse("That interaction isn't from the client's server, or its token has ended.");
                }
                else if (await webhookGuild(guildId, webhookId, s.Length >= 3 ? s[2] : null, ct).ConfigureAwait(false) != guildId)
                {
                    return GuardResult.Refuse("That webhook isn't in the client's server.");
                }
                // A message sent or edited with the webhook's token: its buttons and menus are checked
                if (s.Length >= 3 && method is "POST" or "PATCH")
                    return await CheckBodyAsync(path, body, contentType, allowFiles: true, (root, _) => ValueTask.FromResult(OwnerIds(guildId, root, client)), ct, room).ConfigureAwait(false);
                // Changing the webhook itself may move it to another channel (channel_id), which must be in the client's server too
                if (s.Length == 2 && method == "PATCH")
                    return await CheckBodyAsync(path, body, contentType, allowFiles: false, (root, token) => WebhookChannelAsync(guildId, root, token), ct, room).ConfigureAwait(false);
                return GuardResult.Allow(path);

            case "interactions":
                if (s.Length == 4 && k[3] == "callback" && interactionGuild(s[2]) == guildId)
                {
                    // The reply may carry a message with buttons, or a modal
                    return method == "POST"
                        ? await CheckBodyAsync(path, body, contentType, allowFiles: true, (root, _) => ValueTask.FromResult(OwnerIds(guildId, root, client)), ct, room).ConfigureAwait(false)
                        : GuardResult.Allow(path);
                }
                return GuardResult.Refuse("That interaction isn't from the client's server, or its token has ended.");

            case "applications":
                if (s.Length == 2 && k[1] == "@me") return get ? GuardResult.Answer(LocalApplication) : GuardResult.Refuse("The application is shared by every server and can't be changed from one.");
                if (s.Length < 3 || !TryId(s[1], out ulong app) || app != applicationId()) break;
                if (k[2] == "commands")
                {
                    // The client's own commands become its server's commands, merged with the bot's own there; only its
                    // server sees them, and they update at once
                    return GuardResult.Answer(LocalCommands, "/" + string.Join('/', s.Skip(3)));
                }
                if (k[2] == "guilds" && s.Length >= 5 && k[4] == "commands")
                    return s[3] == id ? GuardResult.Answer(LocalCommands, "/" + string.Join('/', s.Skip(5))) : GuardResult.Refuse("Only the client's own server is available.");
                if (k[2] == "emojis" && s.Length <= 4)
                {
                    // A client's emojis are answered by the host: it sees only those meant for it, and changes only its own
                    if (client) return s.Length == 3 || IsId(s[3]) ? GuardResult.Answer(LocalEmojis, s.Length == 3 ? "/" : "/" + s[3]) : GuardResult.Refuse("Malformed route.");
                    if (get) return GuardResult.Allow(path);
                }
                break;

            case "oauth2":
                if (get && s.Length == 3 && k[1] == "applications" && k[2] == "@me") return GuardResult.Answer(LocalApplication);
                break;

            case "invites":
                if (s.Length != 2) break;
                if (get) return GuardResult.Allow(path);
                if (method == "DELETE")
                {
                    // Looked up and kept per code, so a code that can't be one is refused before that (a client can't fill the cache with long text)
                    if (!IsInviteCode(s[1])) return GuardResult.Refuse("Malformed invite code.");
                    return await inviteGuild(guildId, s[1], ct).ConfigureAwait(false) == guildId
                        ? GuardResult.Allow(path)
                        : GuardResult.Refuse("That invite isn't for the client's server.");
                }
                break;

            case "stage-instances":
                if (s.Length == 2 && TryId(s[1], out ulong stageChannel))
                    return await channelGuild(guildId, stageChannel, ct).ConfigureAwait(false) == guildId ? GuardResult.Allow(path) : GuardResult.Refuse("That channel isn't in the client's server.");
                if (s.Length == 1 && method == "POST")
                    return await CheckBodyAsync(path, body, contentType, allowFiles: false, (root, token) => StageChannelAsync(guildId, root, token), ct, room).ConfigureAwait(false);
                break;

            case "stickers":
            case "sticker-packs":
            case "soundboard-default-sounds":
                if (get) return GuardResult.Allow(path);
                break;

            case "voice":
                if (get && s.Length == 2 && k[1] == "regions") return GuardResult.Allow(path);
                break;
        }

        return GuardResult.Refuse("That route isn't available through the host.");
    }

    /// <summary>
    /// The one form of a route that is checked and sent, or null when it is refused. Escapes of unreserved characters
    /// (letters, digits, - . _ ~) are decoded, as System.Uri and Discord would read them, so "%6Dessages" is checked as
    /// "messages". Every other escape is kept, in upper case. Refused: anything but visible ASCII, a backslash, '#' or
    /// '?', an empty segment (//), an escape that isn't two hex digits, and escapes of '/', '\', '%' and control
    /// characters, which a server may read as another route. Dot segments, sent plainly or encoded, are left for the
    /// caller to refuse.
    /// </summary>
    internal static string? Canonical(string path)
    {
        if (path.Length == 0 || path[0] != '/') return null;
        System.Text.StringBuilder? text = null;
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (c is <= ' ' or >= (char)0x7F or '\\' or '#' or '?') return null;
            if (c == '/' && i > 0 && path[i - 1] == '/') return null;
            if (c != '%')
            {
                text?.Append(c);
                continue;
            }
            if (i + 2 >= path.Length || !char.IsAsciiHexDigit(path[i + 1]) || !char.IsAsciiHexDigit(path[i + 2])) return null;
            int value = Convert.ToInt32(path.Substring(i + 1, 2), 16);
            if (value is < 0x20 or 0x7F or '/' or '\\' or '%') return null;
            text ??= new System.Text.StringBuilder(path.Length).Append(path, 0, i);
            if (char.IsAsciiLetterOrDigit((char)value) || value is '-' or '.' or '_' or '~') text.Append((char)value);
            else text.Append('%').Append(char.ToUpperInvariant(path[i + 1])).Append(char.ToUpperInvariant(path[i + 2]));
            i += 2;
        }
        return text?.ToString() ?? path;
    }

    /// <summary>
    /// Checks a body that may name another channel or server, and passes on a copy written from what was checked, so
    /// what Discord reads is what was checked. JSON is read strictly (a repeated key or anything unreadable is
    /// refused); an upload's payload_json is checked the same way, and the form is written again. An empty body passes.
    /// The JSON is read only when it is within the cap and there is room for reading it (<paramref name="room"/>).
    /// </summary>
    /// <param name="check">Gives the reason to refuse the parsed JSON, or null when it may go.</param>
    private static async ValueTask<GuardResult> CheckBodyAsync(string path, ReadOnlyMemory<byte> body, string? contentType, bool allowFiles,
        Func<JsonElement, CancellationToken, ValueTask<string?>> check, CancellationToken ct, JsonRoom room)
    {
        if (body.IsEmpty) return GuardResult.Allow(path);
        if (HostMultipart.IsMultipart(contentType))
        {
            if (!allowFiles) return GuardResult.Refuse("This route takes JSON only.");
            if (!HostMultipart.TryRead(body, contentType!, out HostMultipart? form, out string? problem)) return GuardResult.Refuse(problem!);
            byte[]? payload = null;
            if (form!.Payload is { } json)
            {
                (payload, GuardResult? failed) = await CheckJsonAsync(json, check, ct, room).ConfigureAwait(false);
                if (payload is null) return failed!.Value;
            }
            (byte[] written, string type) = form.Write(payload);
            return GuardResult.Allow(path, written, type);
        }

        if (contentType is not null && !IsJsonType(contentType)) return GuardResult.Refuse("The body must be application/json or multipart/form-data.");
        (byte[]? rewritten, GuardResult? refusal) = await CheckJsonAsync(body, check, ct, room).ConfigureAwait(false);
        return rewritten is null ? refusal!.Value : GuardResult.Allow(path, rewritten, "application/json");
    }

    /// <summary>
    /// The JSON written again from the parsed document, or null and the refusal. Nothing is read when the JSON is over the
    /// cap or there is no room for reading it (<see cref="JsonRoom.Take"/>): that is what bounds the memory a body costs.
    /// </summary>
    private static async ValueTask<(byte[]? Json, GuardResult? Refused)> CheckJsonAsync(ReadOnlyMemory<byte> json, Func<JsonElement, CancellationToken, ValueTask<string?>> check, CancellationToken ct, JsonRoom room)
    {
        if (room.Take(json.Length) is { } noRoom) return (null, noRoom);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, StrictJson);
        }
        catch (JsonException)
        {
            return (null, GuardResult.Refuse("The body isn't valid JSON, or repeats a key."));
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, GuardResult.Refuse("The body must be a JSON object."));
            if (await check(doc.RootElement, ct).ConfigureAwait(false) is { } reason) return (null, GuardResult.Refuse(reason));
            try
            {
                ArrayBufferWriter<byte> buffer = new(json.Length + 16);
                using (Utf8JsonWriter writer = new(buffer, Rewrite)) doc.RootElement.WriteTo(writer);
                return (buffer.WrittenSpan.ToArray(), null);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return (null, GuardResult.Refuse("The body isn't valid JSON.")); // for example a string with half of a surrogate pair
            }
        }
    }

    internal static bool IsJsonType(string contentType)
    {
        int semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        return string.Equals((semicolon < 0 ? contentType : contentType[..semicolon]).Trim(), "application/json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A message that replies to or forwards another message names that message's channel; forwarding copies its text,
    /// so the named channel must be in the client's server too.
    /// </summary>
    private async ValueTask<string?> MessageReferenceAsync(ulong guildId, JsonElement message, CancellationToken ct)
    {
        const string outside = "Replies and forwards must stay in the client's server.";
        if (!message.TryGetProperty("message_reference", out JsonElement reference) || reference.ValueKind == JsonValueKind.Null) return null;
        if (reference.ValueKind != JsonValueKind.Object) return "message_reference must be an object.";
        if (reference.TryGetProperty("guild_id", out JsonElement g) && g.ValueKind != JsonValueKind.Null && (!TryIdValue(g, out ulong named) || named != guildId))
            return outside;
        if (reference.TryGetProperty("channel_id", out JsonElement c) && c.ValueKind != JsonValueKind.Null
            && (!TryIdValue(c, out ulong channel) || await channelGuild(guildId, channel, ct).ConfigureAwait(false) != guildId))
            return outside;
        return null;
    }

    /// <summary>
    /// For a client's call: refused when any custom_id in the body (a button's, a menu's or a modal's, however deep in
    /// the components) is one the bot itself handles in the server, since a click on it would run the bot's handler.
    /// </summary>
    private string? OwnerIds(ulong guildId, JsonElement body, bool client)
    {
        if (!client || ownerComponent is null) return null;
        string? found = null;
        bool unreadable = false;
        Walk(body, 0);
        if (unreadable) return "The body isn't valid JSON."; // a custom_id that isn't valid UTF-8: parsing lets it through, reading it as text doesn't
        return found is null ? null : "That button, menu or modal ID is one the bot itself handles, so a client can't send it.";

        void Walk(JsonElement element, int depth)
        {
            if (found is not null || unreadable || depth > 64) return;
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.NameEquals("custom_id") && property.Value.ValueKind == JsonValueKind.String)
                    {
                        if (TextOrNull(property.Value) is not { } customId) { unreadable = true; return; }
                        if (ownerComponent(guildId, customId))
                        {
                            found = customId;
                            return;
                        }
                    }
                    Walk(property.Value, depth + 1);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray()) Walk(item, depth + 1);
            }
        }
    }

    /// <summary>A stage starts in a channel named in the body, which must be in the client's server.</summary>
    private async ValueTask<string?> StageChannelAsync(ulong guildId, JsonElement body, CancellationToken ct)
        => body.TryGetProperty("channel_id", out JsonElement c) && TryIdValue(c, out ulong channel) && await channelGuild(guildId, channel, ct).ConfigureAwait(false) == guildId
            ? null
            : "That channel isn't in the client's server.";

    /// <summary>A webhook moved with channel_id must stay in the client's server; without channel_id (or null) it stays where it is.</summary>
    private async ValueTask<string?> WebhookChannelAsync(ulong guildId, JsonElement body, CancellationToken ct)
    {
        if (!body.TryGetProperty("channel_id", out JsonElement c) || c.ValueKind == JsonValueKind.Null) return null;
        return TryIdValue(c, out ulong channel) && await channelGuild(guildId, channel, ct).ConfigureAwait(false) == guildId
            ? null
            : "That channel isn't in the client's server.";
    }

    /// <summary>A soundboard sound from another server (source_guild_id) would use that server's sounds.</summary>
    private static string? SoundSource(ulong guildId, JsonElement body)
        => !body.TryGetProperty("source_guild_id", out JsonElement source) || source.ValueKind == JsonValueKind.Null || (TryIdValue(source, out ulong named) && named == guildId)
            ? null
            : "Only the client's own server's sounds are available.";

    /// <summary>An ID given as a JSON string or number (not 0).</summary>
    internal static bool TryIdValue(JsonElement value, out ulong id)
    {
        id = 0;
        return value.ValueKind switch
        {
            JsonValueKind.String => TryId(TextOrNull(value), out id),
            JsonValueKind.Number => value.TryGetUInt64(out id) && id != 0,
            _ => false,
        };
    }

    /// <summary>
    /// A JSON string's text, or null when it isn't valid UTF-8 (or isn't a string). JsonDocument.Parse lets such a string
    /// through, and reading it as text throws InvalidOperationException, which would be a 500 for what is a client's mistake.
    /// </summary>
    internal static string? TextOrNull(JsonElement value)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsId(string text) => TryId(text, out _);

    /// <summary>
    /// An invite's code: letters, digits, hyphens and underscores (a custom code can have hyphens), up to 64 characters. The length
    /// cap is the host's own (not verified against Discord's limit for custom codes): it is there so lookups keyed by
    /// code stay small.
    /// </summary>
    private static bool IsInviteCode(string text)
    {
        if (text.Length is 0 or > 64) return false;
        foreach (char c in text)
        {
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_')) return false;
        }
        return true;
    }

    private static bool TryId(string? text, out ulong id)
        => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;

    /// <summary>
    /// For logs: a route, with or without /api/v10 in front (and any other path in front of that, as a host served under a
    /// path gets), with the token of an interaction or webhook route hidden, whatever the case or encoding of its parts. A route that can't be read is cut after its first part, so a
    /// token in it can't reach the log either. Long routes are cut at 200 characters.
    /// </summary>
    public static string ForLog(string path)
    {
        const string api = "/api/v10";
        string prefix = path.StartsWith(api + "/", StringComparison.OrdinalIgnoreCase) ? path[..api.Length] : string.Empty;
        string route = path[prefix.Length..];
        string? canonical = Canonical(route);
        string[] segments = (canonical ?? route).Split('/');
        string text;
        if (canonical is null)
        {
            text = prefix + (segments.Length > 2 ? string.Join('/', segments[..2]) + "/..." : route);
        }
        else
        {
            // The token is the second segment after "interactions" or "webhooks", wherever they are: a host served under a
            // path (PublicAddress with one) gets routes with that path in front, which this doesn't know
            for (int i = 1; i + 2 < segments.Length; i++)
            {
                if (segments[i].Equals("interactions", StringComparison.OrdinalIgnoreCase) || segments[i].Equals("webhooks", StringComparison.OrdinalIgnoreCase))
                {
                    segments[i + 2] = "***";
                    i += 2;
                }
            }
            text = prefix + string.Join('/', segments);
        }
        return text.Length > 200 ? text[..200] + "..." : text;
    }
}
