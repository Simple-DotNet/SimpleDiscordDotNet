using System.Buffers;
using System.Text.Json;

namespace SimpleDiscordNet.Entities;

/// <summary>
/// Changes to how the bot looks in one server: its nickname, avatar, banner and bio there. Only what you set is sent;
/// the rest stays as it is. Send it with bot.SetServerProfileAsync. Setting the nickname needs the Change Nickname permission.
/// The bot's status, username and global avatar are the same in every server and can't be set per server.
/// <example>
/// <code>
/// await bot.SetServerProfileAsync(guildId, new ServerProfileUpdate()
///     .WithNickname("Helper")
///     .WithAvatar(await File.ReadAllBytesAsync("helper.png"), "image/png"));
/// </code>
/// </example>
/// </summary>
public sealed class ServerProfileUpdate
{
    private (bool Set, string? Value) _nick, _avatar, _banner, _bio;

    /// <summary>Sets the nickname in this server; null removes it, so the username shows.</summary>
    public ServerProfileUpdate WithNickname(string? nickname)
    {
        _nick = (true, nickname);
        return this;
    }

    /// <summary>Sets the avatar in this server from image bytes, such as a PNG, with its type, such as "image/png".</summary>
    public ServerProfileUpdate WithAvatar(byte[] image, string mimeType)
    {
        _avatar = (true, ToDataUri(image, mimeType));
        return this;
    }

    /// <summary>Removes the avatar set for this server, so the global one shows.</summary>
    public ServerProfileUpdate ClearAvatar()
    {
        _avatar = (true, null);
        return this;
    }

    /// <summary>Sets the banner in this server from image bytes, with its type, such as "image/png".</summary>
    public ServerProfileUpdate WithBanner(byte[] image, string mimeType)
    {
        _banner = (true, ToDataUri(image, mimeType));
        return this;
    }

    /// <summary>Removes the banner set for this server.</summary>
    public ServerProfileUpdate ClearBanner()
    {
        _banner = (true, null);
        return this;
    }

    /// <summary>Sets the bio shown in this server; null removes it.</summary>
    public ServerProfileUpdate WithBio(string? bio)
    {
        _bio = (true, bio);
        return this;
    }

    internal bool IsEmpty => !_nick.Set && !_avatar.Set && !_banner.Set && !_bio.Set;

    /// <summary>The JSON body. Written by hand, because a removed field must be sent as null and the library's JSON settings leave nulls out.</summary>
    internal byte[] ToJson()
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartObject();
            Write(json, "nick", _nick);
            Write(json, "avatar", _avatar);
            Write(json, "banner", _banner);
            Write(json, "bio", _bio);
            json.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(Utf8JsonWriter json, string name, (bool Set, string? Value) field)
    {
        if (!field.Set) return;
        if (field.Value is null) json.WriteNull(name);
        else json.WriteString(name, field.Value);
    }

    private static string ToDataUri(byte[] image, string mimeType)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Length == 0) throw new ArgumentException("The image is empty.", nameof(image));
        if (string.IsNullOrWhiteSpace(mimeType) || !mimeType.StartsWith("image/", StringComparison.Ordinal) || mimeType.AsSpan().ContainsAny(";,"))
            throw new ArgumentException("Give the image type, such as \"image/png\".", nameof(mimeType));
        return $"data:{mimeType};base64,{Convert.ToBase64String(image)}";
    }
}
