using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SimpleDiscordNet.Serialization;

/// <summary>
/// Reads Discord IDs (snowflakes, sent as strings) straight from a parsed event's UTF-8 bytes, without making a string.
/// Used on the per-event path, which runs for every event of every server.
/// </summary>
internal static class JsonIds
{
    /// <summary>The ID in <paramref name="property"/> of an object, or 0 if it is missing or not an ID.</summary>
    public static ulong Read(JsonElement obj, ReadOnlySpan<byte> property)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out JsonElement value) ? Read(value) : 0;

    /// <summary>The ID a string element holds, or 0.</summary>
    public static ulong Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return 0;
        ReadOnlySpan<byte> raw = JsonMarshal.GetRawUtf8Value(value); // with its quotes
        if (raw.Length < 3) return 0;
        raw = raw[1..^1];
        if (ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)) return id;
        // Digits written as \u escapes are valid JSON, though Discord doesn't send them
        return raw.IndexOf((byte)'\\') >= 0 && ulong.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id) ? id : 0;
    }
}
