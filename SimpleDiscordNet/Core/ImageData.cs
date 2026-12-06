namespace SimpleDiscordNet.Core;

/// <summary>
/// Turns the image a caller gives into what Discord's image fields take: a data URI such as
/// "data:image/png;base64,iVBORw0...". Discord refuses a bare base64 string and a URL in those fields.
/// </summary>
internal static class ImageData
{
    /// <summary>
    /// Returns a data URI for <paramref name="image"/>. A value that already is one ("data:image/...;base64,...") is
    /// returned as it is. A bare base64 string (spaces and line breaks in it are dropped) is wrapped in a data URI whose
    /// type is read from the image's first bytes: PNG, JPEG or GIF, the formats of Discord's "Image Data" reference
    /// (used by avatars), and with <paramref name="emoji"/> also WebP and AVIF, which the emoji formats allow. Null stays
    /// null. A URL, a string that isn't base64, or an image of another type throws ArgumentException naming
    /// <paramref name="paramName"/>; a data URI with its type is the way to send any type as it is.
    /// Example: string uri = ImageData.ToDataUri(Convert.ToBase64String(pngBytes), "imageBase64"); // "data:image/png;base64,..."
    /// </summary>
    public static string? ToDataUri(string? image, string paramName, bool emoji = false)
    {
        if (image is null) return null;
        string trimmed = image.Trim();
        if (trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            if (!trimmed.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A data URI for Discord must be base64, such as \"data:image/png;base64,...\".", paramName);
            return trimmed;
        }

        if (trimmed.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException("Discord takes the image itself, not a URL: give it as base64 or as a data URI such as \"data:image/png;base64,...\".", paramName);

        // Convert.FromBase64String skips white space inside the text, so the text put in the data URI must not keep it
        string base64 = RemoveWhiteSpace(trimmed);
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new ArgumentException("The image isn't base64. Give the bytes as base64, or a data URI such as \"data:image/png;base64,...\".", paramName);
        }

        string? mime = MimeOf(bytes, emoji);
        if (mime is null)
        {
            string accepted = emoji ? "PNG, JPEG, GIF, WebP or AVIF" : "PNG, JPEG or GIF";
            throw new ArgumentException($"Discord takes {accepted} images here. This isn't one of them, or isn't an image; give a data URI with its type to send it as it is.", paramName);
        }
        return $"data:{mime};base64,{base64}";
    }

    private static string RemoveWhiteSpace(string text)
    {
        if (!text.AsSpan().ContainsAny(" \t\r\n")) return text;
        System.Text.StringBuilder kept = new(text.Length);
        foreach (char c in text)
        {
            if (!char.IsWhiteSpace(c)) kept.Append(c);
        }
        return kept.ToString();
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static string? MimeOf(ReadOnlySpan<byte> b, bool emoji)
    {
        if (b.Length >= 8 && b[..8].SequenceEqual(PngSignature)) return "image/png";
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 6 && (b[..6].SequenceEqual("GIF87a"u8) || b[..6].SequenceEqual("GIF89a"u8))) return "image/gif";
        if (!emoji) return null;
        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        // An AVIF file starts with an "ftyp" box whose brand is "avif" (still) or "avis" (animated)
        if (b.Length >= 12 && b.Slice(4, 4).SequenceEqual("ftyp"u8) && (b.Slice(8, 4).SequenceEqual("avif"u8) || b.Slice(8, 4).SequenceEqual("avis"u8))) return "image/avif";
        return null;
    }
}
