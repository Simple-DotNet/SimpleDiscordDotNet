using System.Globalization;
using System.Text.Json;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Serialization;

namespace SimpleDiscordNet.Hosting;

/// <summary>
/// The application's emojis as hosted clients see them (see <see cref="HostedClientEmojis"/>). The host keeps one copy
/// of the application's emoji list, read with the bot's token and read again after <see cref="RefreshInterval"/> or
/// after any change made through the host, and answers clients' calls from it. A client sees the emojis assigned to it,
/// the host's shared ones and its own uploads (named with its prefix); it uploads through the host, which names the
/// upload with its prefix, and renames or deletes only its own uploads.
/// </summary>
/// <param name="rest">Sends a call with the bot's token, for the given server's budget.</param>
internal sealed class HostEmojis(
    Func<ulong, HttpMethod, string, ReadOnlyMemory<byte>, string?, CancellationToken, Task<RawRestResponse>> rest,
    Func<ulong> applicationId,
    IReadOnlyList<ulong> shared,
    NativeLogger logger)
{
    /// <summary>
    /// How long the list is used before it is read again: a change the owner's bot makes outside the host shows to clients
    /// within this time. Changes through the host show at once.
    /// </summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    /// <summary>Discord's "Unknown Emoji" error code.</summary>
    private const int UnknownEmoji = 10014;
    /// <summary>Discord's "Maximum number of emojis reached" error code.</summary>
    private const int MaxEmojisReached = 30008;
    /// <summary>Discord's "Missing Access" error code.</summary>
    private const int MissingAccess = 50001;
    /// <summary>Discord's "Invalid Form Body" error code.</summary>
    private const int InvalidFormBody = 50035;
    private const int MinNameLength = 2;
    private const int MaxNameLength = 32;

    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };

    private readonly HashSet<ulong> _shared = [.. shared];
    // Not disposed: neither hands out its wait handle, so there is nothing to free, and a call still running when the
    // host stops can release them safely
    private readonly SemaphoreSlim _load = new(1, 1);
    private readonly SemaphoreSlim _writes = new(1, 1);
    private volatile Snapshot? _snapshot;
    // Counts changes (see Changed): a list read while a change was made may be from before it, so it isn't kept
    private long _version;
    // Makes Changed and the keeping of a read list one step each, so a list read before a change can't be kept after it
    private readonly object _gate = new();

    /// <summary>For tests only: runs between the version check that lets a read list be kept and the keeping of it, under the lock.</summary>
    internal Action? BeforeKeeping { get; set; }

    private readonly record struct Emoji(ulong Id, string Name, byte[] Json);

    private sealed record Snapshot(Emoji[] Items, long LoadedAt, long Expires);

    /// <summary>
    /// Drops the copy, so the next call reads the list again: after the bot itself changes an emoji. A read already
    /// under way isn't kept either, since Discord may have answered it before the change.
    /// </summary>
    public void Changed()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _version);
            _snapshot = null;
        }
    }

    /// <summary>
    /// A client's emoji call; <paramref name="route"/> is "/" or "/{emoji ID}", as the guard gave it.
    /// <paramref name="discordReply"/>, when given, is told the status of each of Discord's replies to the calls made for it.
    /// </summary>
    public async Task<RawRestResponse> CallAsync(ulong guildId, HostedClient client, string method, string route, ReadOnlyMemory<byte> body, string? contentType, CancellationToken ct,
        Action<int>? discordReply = null)
    {
        ulong emojiId = route.Length > 1 && ulong.TryParse(route.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? id : 0;
        // Every call to Discord made for this one, so its replies are told to discordReply
        async Task<RawRestResponse> Rest(HttpMethod verb, string path, ReadOnlyMemory<byte> sent, string? type)
        {
            RawRestResponse reply = await rest(guildId, verb, path, sent, type, ct).ConfigureAwait(false);
            discordReply?.Invoke(reply.StatusCode);
            return reply;
        }
        switch (method)
        {
            case "GET":
            {
                (Snapshot? list, RawRestResponse? error) = await ListAsync(Rest, fresh: false, ct).ConfigureAwait(false);
                if (list is null) return error!;
                if (emojiId == 0)
                {
                    return Json(200, HostPayload.Write(json =>
                    {
                        json.WriteStartObject();
                        json.WriteStartArray("items");
                        foreach (Emoji emoji in list.Items)
                        {
                            if (Visible(client, emoji)) json.WriteRawValue(emoji.Json, skipInputValidation: true);
                        }
                        json.WriteEndArray();
                        json.WriteEndObject();
                    }));
                }
                // One the client may not see is answered as Discord answers one that doesn't exist
                return Find(list, emojiId) is { } found && Visible(client, found) ? Json(200, found.Json) : Error(404, "Unknown Emoji", UnknownEmoji);
            }
            case "POST" when emojiId == 0:
                return await UploadAsync(Rest, client, body, contentType, ct).ConfigureAwait(false);
            case "PATCH" or "DELETE" when emojiId != 0:
                return await ChangeAsync(Rest, client, method, emojiId, body, contentType, ct).ConfigureAwait(false);
            default:
                return Error(405, "405: Method Not Allowed", 0);
        }
    }

    /// <summary>A call to Discord for one client call: method, route, body and its content type.</summary>
    private delegate Task<RawRestResponse> Sender(HttpMethod method, string route, ReadOnlyMemory<byte> body, string? contentType);

    private async Task<RawRestResponse> UploadAsync(Sender rest, HostedClient client, ReadOnlyMemory<byte> body, string? contentType, CancellationToken ct)
    {
        if (client.Emojis.Prefix is not { } prefix)
            return Error(403, "Missing Access: this client can't upload emojis, since the host's owner gave it no emoji prefix.", MissingAccess);
        if (ReadBody(body, contentType, out string? given, out string? image) is { } bad) return bad;
        if (image is null) return Error(400, "Invalid Form Body: image is required.", InvalidFormBody);
        if (Prefixed(prefix, given) is not { } name)
            return Error(400, $"Invalid Form Body: an emoji's name here is {prefix}_ and the name given; together they must be {MinNameLength} to {MaxNameLength} letters, digits and underscores.", InvalidFormBody);

        // One upload at a time, so two at once can't both pass the cap
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (Snapshot? list, RawRestResponse? error) = await ListAsync(rest, fresh: true, ct).ConfigureAwait(false);
            if (list is null) return error!;
            int own = list.Items.Count(e => Own(client, e));
            if (own >= client.Emojis.MaxUploads)
                return Error(400, $"Maximum number of emojis reached: this client may have {client.Emojis.MaxUploads} uploaded at once.", MaxEmojisReached);
            if (list.Items.Length >= ServerHosting.MaxApplicationEmojis)
                return Error(400, $"Maximum number of emojis reached: the application holds {ServerHosting.MaxApplicationEmojis}.", MaxEmojisReached);
            byte[] sent = HostPayload.Write(json =>
            {
                json.WriteStartObject();
                json.WriteString("name", name);
                json.WriteString("image", image);
                json.WriteEndObject();
            });
            RawRestResponse reply;
            try
            {
                reply = await rest(HttpMethod.Post, Route(""), sent, "application/json").ConfigureAwait(false);
            }
            finally
            {
                // Also when the call throws (cancelled, timed out): Discord may have applied it, so the list copy is out of date
                Changed();
            }
            return WithoutUser(reply);
        }
        finally
        {
            _writes.Release();
        }
    }

    private async Task<RawRestResponse> ChangeAsync(Sender rest, HostedClient client, string method, ulong emojiId, ReadOnlyMemory<byte> body, string? contentType, CancellationToken ct)
    {
        byte[]? sent = null;
        if (method == "PATCH")
        {
            if (client.Emojis.Prefix is not { } prefix) return Error(403, "Missing Access: this client has no emoji prefix, so it has no uploads to change.", MissingAccess);
            if (ReadBody(body, contentType, out string? given, out _) is { } bad) return bad;
            if (given is null) return Error(400, "Invalid Form Body: name is required.", InvalidFormBody);
            if (Prefixed(prefix, given) is not { } name)
                return Error(400, $"Invalid Form Body: an emoji's name here is {prefix}_ and the name given; together they must be {MinNameLength} to {MaxNameLength} letters, digits and underscores.", InvalidFormBody);
            sent = HostPayload.Write(json => { json.WriteStartObject(); json.WriteString("name", name); json.WriteEndObject(); });
        }

        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Read fresh, so the name the ownership is read from is the current one
            (Snapshot? list, RawRestResponse? error) = await ListAsync(rest, fresh: true, ct).ConfigureAwait(false);
            if (list is null) return error!;
            if (Find(list, emojiId) is not { } emoji || !Visible(client, emoji)) return Error(404, "Unknown Emoji", UnknownEmoji);
            if (!Own(client, emoji)) return Error(403, "Missing Access: that emoji is shared with this client to use, not to change.", MissingAccess);
            string route = Route("/" + emojiId.ToString(CultureInfo.InvariantCulture));
            RawRestResponse reply;
            try
            {
                reply = method == "PATCH"
                    ? await rest(HttpMethod.Patch, route, sent, "application/json").ConfigureAwait(false)
                    : await rest(HttpMethod.Delete, route, default, null).ConfigureAwait(false);
            }
            finally
            {
                // Also when the call throws (cancelled, timed out): Discord may have applied it, so the list copy is out of date
                Changed();
            }
            return WithoutUser(reply);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>
    /// The name an upload gets: the client's prefix, an underscore and the name given; a name that already starts with
    /// the prefix and underscore (one read back from the list) isn't prefixed twice. Null when it isn't a name Discord
    /// takes: 2 to 32 letters, digits and underscores; and for the prefix and underscore alone, which names nothing
    /// after the prefix, so it wouldn't count as the client's own (see <see cref="Own"/>).
    /// </summary>
    internal static string? Prefixed(string prefix, string? given)
    {
        if (string.IsNullOrEmpty(given)) return null;
        string name = given.StartsWith(prefix + "_", StringComparison.Ordinal) ? given : prefix + "_" + given;
        if (name.Length <= prefix.Length + 1) return null;
        if (name.Length is < MinNameLength or > MaxNameLength) return null;
        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return null;
        }
        return name;
    }

    /// <summary>Reads name and image from a JSON body; an error reply when the body isn't a JSON object with string values for them.</summary>
    private static RawRestResponse? ReadBody(ReadOnlyMemory<byte> body, string? contentType, out string? name, out string? image)
    {
        name = image = null;
        if (contentType is not null && !HostRouteGuard.IsJsonType(contentType)) return Error(400, "Invalid Form Body: the body must be application/json.", InvalidFormBody);
        try
        {
            using JsonDocument document = JsonDocument.Parse(body, StrictJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return Error(400, "Invalid Form Body: the body must be a JSON object.", InvalidFormBody);
            foreach (JsonProperty field in document.RootElement.EnumerateObject())
            {
                if (field.NameEquals("name"u8) || field.NameEquals("image"u8))
                {
                    if (field.Value.ValueKind != JsonValueKind.String) return Error(400, $"Invalid Form Body: {field.Name} must be a string.", InvalidFormBody);
                    if (HostRouteGuard.TextOrNull(field.Value) is not { } text) return Error(400, $"Invalid Form Body: {field.Name} isn't valid text.", InvalidFormBody);
                    if (field.NameEquals("name"u8)) name = text;
                    else image = text;
                }
            }
            return null;
        }
        catch (JsonException)
        {
            return Error(400, "Invalid Form Body: the body isn't valid JSON.", InvalidFormBody);
        }
    }

    private bool Visible(HostedClient client, Emoji emoji)
        => _shared.Contains(emoji.Id) || (client.Emojis.AssignedIds?.Contains(emoji.Id) ?? false) || Own(client, emoji);

    private static bool Own(HostedClient client, Emoji emoji)
        => client.Emojis.Prefix is { } prefix && emoji.Name.Length > prefix.Length + 1
           && emoji.Name.StartsWith(prefix, StringComparison.Ordinal) && emoji.Name[prefix.Length] == '_';

    private static Emoji? Find(Snapshot list, ulong id)
    {
        foreach (Emoji emoji in list.Items)
        {
            if (emoji.Id == id) return emoji;
        }
        return null;
    }

    private string Route(string rest) => "/applications/" + applicationId().ToString(CultureInfo.InvariantCulture) + "/emojis" + rest;

    /// <summary>
    /// The list, from the copy while it is current, or read again (<paramref name="fresh"/>: read now, unless another
    /// caller read it after this one asked). Discord's error reply when it can't be read.
    /// </summary>
    private async Task<(Snapshot? List, RawRestResponse? Error)> ListAsync(Sender rest, bool fresh, CancellationToken ct)
    {
        long asked = Environment.TickCount64;
        if (!fresh && _snapshot is { } current && current.Expires > asked) return (current, null);
        await _load.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_snapshot is { } loaded && (fresh ? loaded.LoadedAt >= asked : loaded.Expires > Environment.TickCount64)) return (loaded, null);
            // Taken before the call: the list is as of now, and kept only if nothing changed while it was read
            long started = Environment.TickCount64;
            long version = Interlocked.Read(ref _version);
            RawRestResponse reply = await rest(HttpMethod.Get, Route(""), default, null).ConfigureAwait(false);
            if (reply.StatusCode != 200) return (null, reply);
            List<Emoji> items = [];
            try
            {
                using JsonDocument list = JsonDocument.Parse(reply.Body);
                if (list.RootElement.ValueKind == JsonValueKind.Object && list.RootElement.TryGetProperty("items"u8, out JsonElement array) && array.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in array.EnumerateArray())
                    {
                        if (JsonIds.Read(item, "id"u8) is var id and not 0 && item.TryGetProperty("name"u8, out JsonElement name) && name.ValueKind == JsonValueKind.String)
                            items.Add(new Emoji(id, name.GetString()!, HostPayload.Write(json => WriteWithoutUser(item, json))));
                    }
                }
            }
            catch (JsonException ex)
            {
                logger.Log(LogLevel.Warning, $"Couldn't read the application's emoji list: {ex.Message}");
                return (null, Error(502, "502: Bad Gateway", 0));
            }
            Snapshot snapshot = new([.. items], started, started + (long)RefreshInterval.TotalMilliseconds);
            // A change made while it was read may be missing from it: used for this call, not kept
            lock (_gate)
            {
                if (Interlocked.Read(ref _version) == version)
                {
                    BeforeKeeping?.Invoke();
                    _snapshot = snapshot;
                }
            }
            return (snapshot, null);
        }
        finally
        {
            _load.Release();
        }
    }

    /// <summary>
    /// Writes an emoji object without its <c>user</c> property: Discord names there the team member who uploaded the emoji
    /// in the application's settings, or the bot user, and the host's own owner and team are never shown to a client.
    /// </summary>
    private static void WriteWithoutUser(JsonElement emoji, Utf8JsonWriter json)
    {
        if (emoji.ValueKind != JsonValueKind.Object)
        {
            emoji.WriteTo(json);
            return;
        }
        json.WriteStartObject();
        foreach (JsonProperty field in emoji.EnumerateObject())
        {
            if (field.NameEquals("user"u8)) continue;
            field.WriteTo(json);
        }
        json.WriteEndObject();
    }

    /// <summary>Discord's reply with the emoji's <c>user</c> property removed (see <see cref="WriteWithoutUser"/>); other replies as they are.</summary>
    private static RawRestResponse WithoutUser(RawRestResponse reply)
    {
        if (reply.StatusCode is < 200 or > 299 || reply.Body.Length == 0) return reply;
        try
        {
            using JsonDocument document = JsonDocument.Parse(reply.Body);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("user"u8, out _)) return reply;
            return new RawRestResponse { StatusCode = reply.StatusCode, Body = HostPayload.Write(json => WriteWithoutUser(document.RootElement, json)), ContentType = reply.ContentType };
        }
        catch (JsonException)
        {
            return reply;
        }
    }

    private static RawRestResponse Json(int status, byte[] body) => new() { StatusCode = status, Body = body, ContentType = "application/json" };

    private static RawRestResponse Error(int status, string message, int code)
        => Json(status, HostPayload.Write(json => { json.WriteStartObject(); json.WriteString("message", message); json.WriteNumber("code", code); json.WriteEndObject(); }));
}
