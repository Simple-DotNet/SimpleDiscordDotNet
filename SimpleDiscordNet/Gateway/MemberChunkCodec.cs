using System.Buffers;
using System.Globalization;
using System.Text.Json;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Serialization;

namespace SimpleDiscordNet.Gateway;

/// <summary>
/// Turns a stored member block back into the objects the gateway's own member chunks produce. The fast path maps the
/// columnar key paths straight onto <see cref="DiscordMember"/>; a block this reader doesn't understand is written
/// back as JSON and parsed by the gateway, so the fast path can never make a block unreadable.
/// </summary>
internal static class MemberChunkCodec
{
    /// <summary>The block as members, or null when a required column is missing or has an unexpected type.</summary>
    public static DiscordMember[]? TryDecode(ReadOnlySpan<byte> block, DiscordGuild guild)
    {
        if (!ColumnarJson.TryDecode(block, out ColumnTable? table)) return null;
        DiscordMember[] members = new DiscordMember[table.RowCount];
        for (int row = 0; row < table.RowCount; row++)
        {
            if (!table.TryGetUInt64("user.id", row, out ulong id) || id == 0) return null;
            if (!table.TryGetString("user.username", row, out string? username) || username is null) return null;

            DiscordUser user = new() { Id = id, Username = username };
            if (table.TryGetUInt64("user.discriminator", row, out ulong discriminator) && discriminator <= ushort.MaxValue)
                user.Discriminator = (ushort)discriminator;
            user.Global_Name = table.GetStringOrNull("user.global_name", row);
            user.Avatar = table.GetStringOrNull("user.avatar", row);
            user.Bot = table.GetBoolOrNull("user.bot", row);
            user.System = table.GetBoolOrNull("user.system", row);
            user.Banner = table.GetStringOrNull("user.banner", row);
            user.Accent_Color = table.GetInt32OrNull("user.accent_color", row);
            user.Public_Flags = table.GetInt32OrNull("user.public_flags", row);

            DiscordMember member = new() { User = user, Guild = guild };
            member.Nick = table.GetStringOrNull("nick", row);
            if (table.TryGetStringArray("roles", row, out string[] roles))
            {
                ulong[] ids = new ulong[roles.Length];
                for (int i = 0; i < roles.Length; i++)
                {
                    if (!ulong.TryParse(roles[i], NumberStyles.None, CultureInfo.InvariantCulture, out ids[i])) return null;
                }
                member.Roles = ids;
            }
            else if (table.IndexOf("roles") >= 0 && table.IsPresent(table.IndexOf("roles"), row))
            {
                return null; // a role array that isn't plain strings is left to the JSON path
            }
            member.Avatar = table.GetStringOrNull("avatar", row);
            member.Joined_At = table.GetStringOrNull("joined_at", row);
            member.Premium_Since = table.GetStringOrNull("premium_since", row);
            member.Deaf = table.GetBoolOrNull("deaf", row);
            member.Mute = table.GetBoolOrNull("mute", row);
            member.Flags = table.GetInt32OrNull("flags", row);
            member.Pending = table.GetBoolOrNull("pending", row);
            if (table.TryGetUInt64("permissions", row, out ulong permissions)) member.Permissions = permissions;
            member.Communication_Disabled_Until = table.GetStringOrNull("communication_disabled_until", row);
            members[row] = member;
        }
        return members;
    }

    /// <summary>The block written back as a members object and parsed by the gateway, or null when it can't be read.</summary>
    public static DiscordMember[]? DecodeFallback(ReadOnlySpan<byte> block, DiscordGuild guild)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("members");
            if (!ColumnarJson.TryWriteArrayElements(writer, block)) return null;
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenSpan.ToArray());
        return GatewayClient.ParseMembers(document.RootElement, guild);
    }
}
