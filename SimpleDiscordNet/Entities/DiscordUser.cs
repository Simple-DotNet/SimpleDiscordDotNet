using System.Globalization;
using System.Text.Json.Serialization;

namespace SimpleDiscordNet.Entities;

public sealed class DiscordUser
{
    public required ulong Id { get; init; }
    public required string Username { get; init; }

    /// <summary>User's 4-digit discriminator (deprecated by Discord, may be 0 for new usernames)</summary>
    [JsonInclude]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ushort Discriminator { get; internal set; }

    /// <summary>User's display name (new username system)</summary>
    [JsonInclude]
    public string? Global_Name { get; internal set; }

    /// <summary>User's avatar hash</summary>
    [JsonInclude]
    public string? Avatar { get; internal set; }

    /// <summary>Whether the user is a bot</summary>
    [JsonInclude]
    public bool? Bot { get; internal set; }

    /// <summary>Whether the user is an Official Discord System user</summary>
    [JsonInclude]
    public bool? System { get; internal set; }

    /// <summary>User's banner hash</summary>
    [JsonInclude]
    public string? Banner { get; internal set; }

    /// <summary>User's banner color (as integer)</summary>
    [JsonInclude]
    public int? Accent_Color { get; internal set; }

    /// <summary>User's public flags</summary>
    [JsonInclude]
    public int? Public_Flags { get; internal set; }

    /// <summary>
    /// All guilds the bot shares with this user. Useful for checking mutual servers.
    /// Updated when members are cached. Empty array if user not in any cached guilds.
    /// </summary>
    [JsonIgnore]
    public DiscordGuild[] Guilds { get; internal set; } = [];

    /// <summary>
    /// Gets the user's avatar URL. Returns null if no custom avatar.
    /// </summary>
    /// <param name="size">Image size (power of 2, between 16 and 4096)</param>
    /// <param name="format">Image format (png, jpg, webp, gif). Defaults to png, use gif for animated avatars.</param>
    public string? GetAvatarUrl(int size = 256, string format = "png")
    {
        return string.IsNullOrEmpty(Avatar) ? null : $"https://cdn.discordapp.com/avatars/{Id.ToString(CultureInfo.InvariantCulture)}/{Avatar}.{format}?size={size.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Gets the default avatar URL (for users without custom avatars).
    /// </summary>
    public string GetDefaultAvatarUrl()
    {
        // New system: uses (user_id >> 22) % 6
        // Old system: uses discriminator % 5
        int index = Discriminator == 0
            ? (int)((Id >> 22) % 6)
            : Discriminator % 5;
        return $"https://cdn.discordapp.com/embed/avatars/{index.ToString(CultureInfo.InvariantCulture)}.png";
    }

    /// <summary>
    /// When this account was created, read from the timestamp inside its ID.
    /// </summary>
    [JsonIgnore]
    public DateTimeOffset CreatedAt => DateTimeOffset.FromUnixTimeMilliseconds((long)(Id >> 22) + DiscordEpochMilliseconds);

    private const long DiscordEpochMilliseconds = 1420070400000;

    /// <summary>
    /// Gets the display name to show for this user (global_name if available, otherwise username).
    /// </summary>
    public string DisplayName => Global_Name ?? Username;

    /// <summary>
    /// Gets the full username with discriminator if available (e.g., "Username#1234" or just "Username").
    /// </summary>
    public string FullUsername => Discriminator == 0
        ? Username
        : $"{Username}#{Discriminator:D4}"; // Format as 4 digits with leading zeros

    /// <summary>
    /// Returns true if this user is a bot account.
    /// </summary>
    public bool IsBot => Bot == true;

    /// <summary>The bot that produced this user, or null for one the app built itself.</summary>
    internal Context.DiscordContextOperations? Origin;

    /// <summary>
    /// Returns true if this user is the bot that produced it (for a user the app built itself, the bot in
    /// DiscordContext.BotUser). Use this to ignore the bot's own messages/events.
    /// Example: if (user.IsCurrentBot) return; // Ignore self
    /// </summary>
    public bool IsCurrentBot => (Origin is { } origin ? origin.BotUser : Context.DiscordContext.BotUser)?.Id == Id;

    /// <summary>
    /// Sends a direct message to this user by creating a DM channel and sending a message, through the bot that
    /// produced this user (DiscordContext.Operations for a user the app built itself).
    /// Example: await user.SendDMAsync("Hello!");
    /// </summary>
    public Task<DiscordMessage?> SendDMAsync(string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => ((Context.IDiscordContextOperations?)Origin ?? Context.DiscordContext.Operations).SendDMAsync(Id.ToString(CultureInfo.InvariantCulture), content, embed, ct);
}
