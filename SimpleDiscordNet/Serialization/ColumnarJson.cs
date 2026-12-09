using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SimpleDiscordNet.Serialization;

/// <summary>
/// A compact, self-describing form for an array of JSON objects: one column per key path with a presence bitmap, so
/// repeated member fields are stored once. The host's guild store keeps encoded blobs only; <see cref="ColumnTable"/> is
/// the transient form used to add, change or remove a row. Built from spans and <see cref="Utf8JsonWriter"/>, with no
/// reflection, so it stays Native AOT and trimming safe.
/// </summary>
internal static partial class ColumnarJson
{
    /// <summary>The blob format version a reader accepts.</summary>
    public const byte Version = 1;

    /// <summary>The blob holds the original JSON array.</summary>
    public const byte CodecRaw = 0;

    /// <summary>The blob holds columns.</summary>
    public const byte CodecColumnar = 1;

    /// <summary>The first byte of a host's binary member chunk (see HostPayload.MemberChunk).</summary>
    public const byte MemberChunkKind = 1;

    /// <summary>The IDENTIFY <c>sdn.memberCodec</c> value that means binary columnar member chunks.</summary>
    public const int MemberCodecColumnar = 1;

    // A member block is 1,000 rows and an area blob is small. These caps only stop a corrupt blob from asking for huge
    // arrays before its payload turns out to be missing.
    private const int MaxRows = 100_000;
    private const int MaxKeys = 4096;
    private const int MaxArrayItems = 1_000_000;

    /// <summary>
    /// Encodes an array of objects. An array that holds anything but objects, or nothing at all, is kept as raw JSON.
    /// Arrays of eight or more objects use the columnar form; smaller ones keep the raw JSON when it is smaller.
    /// </summary>
    /// <exception cref="ArgumentException">The value is not a JSON array.</exception>
    public static byte[] Encode(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("A column array must be a JSON array.", nameof(array));

        int rowCount = 0;
        foreach (JsonElement row in array.EnumerateArray())
        {
            rowCount++;
            if (row.ValueKind != JsonValueKind.Object)
                return RawBlob(JsonMarshal.GetRawUtf8Value(array).ToArray(), rowCount);
        }
        return Encode(FromJson(array));
    }

    /// <summary>Encodes a table. Small tables keep the raw JSON when columns are not smaller; with eight or more
    /// rows the repeated keys make the columnar form smaller, so the comparison is skipped.</summary>
    public static byte[] Encode(ColumnTable table)
    {
        byte[] columnar = EncodeColumnar(table);
        // Repeated keys make the columnar form smaller once a table has a few rows. Writing the full JSON copy just
        // to compare sizes is the dominant cost of a member event, so only small tables pay for the exact check.
        if (table.RowCount >= 8) return columnar;
        byte[] json = WriteJsonBytes(table);
        return columnar.Length < json.Length + 10 ? columnar : RawBlob(json, table.RowCount);
    }

    /// <summary>True when the blob is the columnar form; false when it is raw JSON or not a blob this reader knows.</summary>
    public static bool IsColumnar(ReadOnlySpan<byte> blob)
        => blob.Length >= 2 && blob[0] == CodecColumnar && blob[1] == Version;

    /// <summary>
    /// Reads a blob into a table. A truncated, unknown or otherwise malformed blob returns false instead of throwing,
    /// so a damaged store entry is treated as a miss.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> blob, [NotNullWhen(true)] out ColumnTable? table)
    {
        table = null;
        try
        {
            return TryDecodeCore(blob, out table);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or JsonException or InvalidOperationException)
        {
            table = null;
            return false;
        }
    }

    /// <summary>
    /// Writes the blob's JSON array to <paramref name="writer"/>. Raw blobs are copied; columnar blobs are written row
    /// by row, with dotted key paths restored to nested objects. A malformed blob returns false.
    /// </summary>
    public static bool TryWriteJson(Utf8JsonWriter writer, ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 2 || blob[1] != Version) return false;
        if (blob[0] == CodecRaw)
        {
            if (blob.Length < 10) return false;
            BlobReader reader = new(blob);
            reader.TryU8(out _);
            reader.TryU8(out _);
            if (!reader.TryU32(out _) || !reader.TryU32(out uint length) || length > (uint)reader.Remaining) return false;
            if (!reader.TryTake((int)length, out ReadOnlySpan<byte> json)) return false;
            writer.WriteRawValue(json, true);
            return true;
        }
        if (!TryDecode(blob, out ColumnTable? table)) return false;
        try
        {
            WriteJson(writer, table);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException or OverflowException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Builds a table from an array of objects. Nested objects are flattened to dotted key paths; arrays stay one
    /// column. A null value is the same as an absent one, as Discord's parsers treat it.
    /// </summary>
    /// <exception cref="ArgumentException">The value is not an array, or a row is not an object.</exception>
    public static ColumnTable FromJson(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("A column array must be a JSON array.", nameof(array));

        List<Dictionary<string, JsonElement>> rows = [];
        HashSet<string> keySet = new(StringComparer.Ordinal);
        foreach (JsonElement row in array.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Every row in a column array must be a JSON object.", nameof(array));
            Dictionary<string, JsonElement> flat = new(StringComparer.Ordinal);
            Flatten(row, null, flat);
            rows.Add(flat);
            foreach (string key in flat.Keys) keySet.Add(key);
        }

        string[] keys = [.. keySet];
        Array.Sort(keys, StringComparer.Ordinal);
        int rowCount = rows.Count;
        bool[][] presence = new bool[keys.Length][];
        Array[] columns = new Array[keys.Length];
        ColumnKind[] kinds = new ColumnKind[keys.Length];
        JsonElement[] values = new JsonElement[rowCount];

        for (int c = 0; c < keys.Length; c++)
        {
            string key = keys[c];
            bool[] present = new bool[rowCount];
            for (int r = 0; r < rowCount; r++)
            {
                if (rows[r].TryGetValue(key, out JsonElement value) && value.ValueKind != JsonValueKind.Null)
                {
                    present[r] = true;
                    values[r] = value;
                }
                else
                {
                    values[r] = default;
                }
            }
            ColumnKind kind = ChooseKind(values, present);
            presence[c] = present;
            kinds[c] = kind;
            columns[c] = BuildColumn(kind, values, present, rowCount);
        }

        return new ColumnTable
        {
            Keys = keys,
            Kinds = kinds,
            RowCount = rowCount,
            Presence = presence,
            Columns = columns,
        };
    }

    /// <summary>Writes a decoded table as a JSON array, restoring dotted key paths to nested objects.</summary>
    public static void WriteJson(Utf8JsonWriter writer, ColumnTable table)
    {
        writer.WriteStartArray();
        for (int row = 0; row < table.RowCount; row++)
        {
            writer.WriteStartObject();
            WriteProperties(writer, table, row, 0, table.Keys.Length, 0);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    /// <summary>Writes one table row as a JSON object, used to merge a stored area into a larger object.</summary>
    public static void WriteObject(Utf8JsonWriter writer, ColumnTable table, int row)
    {
        writer.WriteStartObject();
        WriteProperties(writer, table, row, 0, table.Keys.Length, 0);
        writer.WriteEndObject();
    }

    /// <summary>Writes one table row's properties into an object the caller already opened.</summary>
    public static void WriteObjectProperties(Utf8JsonWriter writer, ColumnTable table, int row)
        => WriteProperties(writer, table, row, 0, table.Keys.Length, 0);

    /// <summary>Writes every table row as a JSON object, without the array brackets around them.</summary>
    public static void WriteRows(Utf8JsonWriter writer, ColumnTable table)
    {
        for (int row = 0; row < table.RowCount; row++) WriteObject(writer, table, row);
    }

    /// <summary>Writes an area blob's rows into an array the caller already opened. False for a damaged blob.</summary>
    public static bool TryWriteArrayElements(Utf8JsonWriter writer, ReadOnlySpan<byte> blob)
    {
        if (!TryDecode(blob, out ColumnTable? table)) return false;
        WriteRows(writer, table);
        return true;
    }

    private static void Flatten(JsonElement obj, string? prefix, Dictionary<string, JsonElement> into, bool includeNulls = false)
    {
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            string key = prefix is null ? property.Name : prefix + "." + property.Name;
            JsonElement value = property.Value;
            if (value.ValueKind == JsonValueKind.Object)
            {
                Flatten(value, key, into, includeNulls);
                continue;
            }
            if (value.ValueKind == JsonValueKind.Null && !includeNulls) continue;
            into[key] = value;
        }
    }

    private static ColumnKind ChooseKind(JsonElement[] values, bool[] present)
    {
        bool any = false;
        bool allBool = true;
        bool allNumber = true;
        bool allInteger = true;
        bool allString = true;
        bool allNumericString = true;
        bool allTimestamp = true;
        bool allHex = true;
        bool allArray = true;
        bool arraysAreStrings = true;
        bool arraysAreNumbers = true;

        for (int i = 0; i < values.Length; i++)
        {
            if (!present[i]) continue;
            any = true;
            JsonElement value = values[i];
            switch (value.ValueKind)
            {
                case JsonValueKind.True:
                case JsonValueKind.False:
                    allNumber = false;
                    allString = false;
                    allArray = false;
                    break;
                case JsonValueKind.Number:
                    allBool = false;
                    allString = false;
                    allArray = false;
                    allNumericString = false;
                    allTimestamp = false;
                    allHex = false;
                    if (!value.TryGetInt64(out _)) allInteger = false;
                    if (!value.TryGetDouble(out _)) allNumber = false;
                    break;
                case JsonValueKind.String:
                    allBool = false;
                    allNumber = false;
                    allArray = false;
                    if (!IsNumericString(value, out _)) allNumericString = false;
                    if (!IsTimestamp(value, out _)) allTimestamp = false;
                    if (!IsHexHash(value)) allHex = false;
                    break;
                case JsonValueKind.Array:
                    allBool = false;
                    allNumber = false;
                    allString = false;
                    allNumericString = false;
                    allTimestamp = false;
                    allHex = false;
                    bool strings = true;
                    bool numbers = true;
                    foreach (JsonElement element in value.EnumerateArray())
                    {
                        if (element.ValueKind == JsonValueKind.String)
                        {
                            numbers = false;
                        }
                        else if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out _))
                        {
                            strings = false;
                        }
                        else
                        {
                            strings = false;
                            numbers = false;
                        }
                    }
                    if (!strings) arraysAreStrings = false;
                    if (!numbers) arraysAreNumbers = false;
                    break;
                default:
                    allBool = false;
                    allNumber = false;
                    allString = false;
                    allArray = false;
                    allNumericString = false;
                    allTimestamp = false;
                    allHex = false;
                    break;
            }
        }

        if (!any) return ColumnKind.Null;
        if (allBool) return ColumnKind.Bool;
        if (allNumber) return allInteger ? ColumnKind.Int64 : ColumnKind.Double;
        if (allString)
        {
            if (allNumericString) return ColumnKind.NumericString;
            if (allTimestamp) return ColumnKind.Timestamp;
            if (allHex) return ColumnKind.HexHash;
            return ColumnKind.String;
        }
        if (allArray)
        {
            if (arraysAreStrings) return ColumnKind.StringArray;
            if (arraysAreNumbers) return ColumnKind.NumberArray;
        }
        return ColumnKind.RawJson;
    }

    private static Array BuildColumn(ColumnKind kind, JsonElement[] values, bool[] present, int rowCount)
    {
        switch (kind)
        {
            case ColumnKind.Bool:
            {
                bool[] column = new bool[rowCount];
                for (int r = 0; r < rowCount; r++) if (present[r]) column[r] = values[r].GetBoolean();
                return column;
            }
            case ColumnKind.Int64:
            {
                long[] column = new long[rowCount];
                for (int r = 0; r < rowCount; r++) if (present[r] && values[r].TryGetInt64(out long value)) column[r] = value;
                return column;
            }
            case ColumnKind.Double:
            {
                double[] column = new double[rowCount];
                for (int r = 0; r < rowCount; r++) if (present[r] && values[r].TryGetDouble(out double value)) column[r] = value;
                return column;
            }
            case ColumnKind.NumericString:
            {
                ulong[] column = new ulong[rowCount];
                for (int r = 0; r < rowCount; r++) if (present[r] && IsNumericString(values[r], out ulong value)) column[r] = value;
                return column;
            }
            case ColumnKind.Timestamp:
            {
                long[] column = new long[rowCount];
                for (int r = 0; r < rowCount; r++) if (present[r] && IsTimestamp(values[r], out long value)) column[r] = value;
                return column;
            }
            case ColumnKind.HexHash:
            {
                string[] column = new string[rowCount];
                for (int r = 0; r < rowCount; r++) if (present[r]) column[r] = NormalizeHex(values[r]);
                return column;
            }
            case ColumnKind.String:
            {
                string[] column = new string[rowCount];
                for (int r = 0; r < rowCount; r++) if (present[r]) column[r] = values[r].GetString()!;
                return column;
            }
            case ColumnKind.StringArray:
            {
                string[]?[] column = new string[rowCount][];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!present[r]) continue;
                    List<string> items = [];
                    foreach (JsonElement element in values[r].EnumerateArray()) items.Add(element.GetString()!);
                    column[r] = [.. items];
                }
                return column;
            }
            case ColumnKind.NumberArray:
            {
                long[]?[] column = new long[rowCount][];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!present[r]) continue;
                    List<long> items = [];
                    foreach (JsonElement element in values[r].EnumerateArray())
                        if (element.TryGetInt64(out long item)) items.Add(item);
                    column[r] = [.. items];
                }
                return column;
            }
            case ColumnKind.RawJson:
            {
                byte[]?[] column = new byte[rowCount][];
                for (int r = 0; r < rowCount; r++)
                    if (present[r]) column[r] = JsonMarshal.GetRawUtf8Value(values[r]).ToArray();
                return column;
            }
            default:
                return new object?[rowCount];
        }
    }

    private static bool IsNumericString(JsonElement value, out ulong number)
    {
        number = 0;
        if (value.ValueKind != JsonValueKind.String) return false;
        string? text = value.GetString();
        return text is not null
            && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number)
            && number.ToString(CultureInfo.InvariantCulture) == text;
    }

    private static bool IsNumericString(string text, out ulong number)
        => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number)
            && number.ToString(CultureInfo.InvariantCulture) == text;

    private static bool IsTimestamp(JsonElement value, out long microseconds)
    {
        microseconds = 0;
        if (value.ValueKind != JsonValueKind.String) return false;
        string? text = value.GetString();
        if (text is null || text.Length < 20 || text[4] != '-' || text[7] != '-' || text[10] != 'T') return false;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)) return false;
        microseconds = (parsed.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
        return true;
    }

    private static bool IsHexHash(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return false;
        string? text = value.GetString();
        if (text is null) return false;
        if (text.Length == 34 && text.StartsWith("a_", StringComparison.Ordinal)) return IsHex(text.AsSpan(2));
        return text.Length == 32 && IsHex(text);
    }

    private static bool IsHex(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
            if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }

    private static string NormalizeHex(JsonElement value)
    {
        string text = value.GetString()!;
        string hex = text.Length == 34 ? text[2..] : text;
        return text.Length == 34 ? "a_" + hex.ToLowerInvariant() : hex.ToLowerInvariant();
    }

    private static byte[] EncodeColumnar(ColumnTable table)
    {
        if (table.Keys.Length > ushort.MaxValue)
            throw new ArgumentException("Too many columns for one blob.", nameof(table));

        ArrayBufferWriter<byte> output = new();
        BlobWriter writer = new(output);
        writer.U8(CodecColumnar);
        writer.U8(Version);
        writer.U32((uint)table.RowCount);
        writer.U16((ushort)table.Keys.Length);

        for (int c = 0; c < table.Keys.Length; c++)
        {
            EncodeString(writer, table.Keys[c]);
            writer.U8((byte)table.Kinds[c]);
        }

        for (int c = 0; c < table.Keys.Length; c++)
        {
            ArrayBufferWriter<byte> payload = new();
            BlobWriter column = new(payload);
            EncodeColumn(column, table, c);
            writer.U32((uint)payload.WrittenCount);
            writer.Bytes(payload.WrittenSpan);
        }

        return output.WrittenSpan.ToArray();
    }

    private static void EncodeColumn(BlobWriter writer, ColumnTable table, int column)
    {
        int rowCount = table.RowCount;
        bool[] presence = table.Presence[column];
        byte[] presenceBits = new byte[(rowCount + 7) / 8];
        int presentCount = 0;
        for (int r = 0; r < rowCount; r++)
        {
            if (!presence[r]) continue;
            presenceBits[r >> 3] |= (byte)(1 << (r & 7));
            presentCount++;
        }
        writer.Bytes(presenceBits);

        switch (table.Kinds[column])
        {
            case ColumnKind.Null:
                break;
            case ColumnKind.Bool:
            {
                bool[] values = (bool[])table.Columns[column];
                byte[] valueBits = new byte[(presentCount + 7) / 8];
                int index = 0;
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (values[r]) valueBits[index >> 3] |= (byte)(1 << (index & 7));
                    index++;
                }
                writer.Bytes(valueBits);
                break;
            }
            case ColumnKind.Int64:
            {
                long[] values = (long[])table.Columns[column];
                for (int r = 0; r < rowCount; r++) if (presence[r]) writer.Varint(ZigZagEncode(values[r]));
                break;
            }
            case ColumnKind.Double:
            {
                double[] values = (double[])table.Columns[column];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    Span<byte> bytes = writer.GetSpan(8);
                    BinaryPrimitives.WriteDoubleLittleEndian(bytes, values[r]);
                    writer.Advance(8);
                }
                break;
            }
            case ColumnKind.NumericString:
            {
                ulong[] values = (ulong[])table.Columns[column];
                for (int r = 0; r < rowCount; r++) if (presence[r]) writer.Varint(values[r]);
                break;
            }
            case ColumnKind.Timestamp:
            {
                long[] values = (long[])table.Columns[column];
                for (int r = 0; r < rowCount; r++) if (presence[r]) writer.Varint(unchecked((ulong)values[r]));
                break;
            }
            case ColumnKind.HexHash:
            {
                string[] values = (string[])table.Columns[column];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    string text = values[r];
                    bool animated = text.Length == 34 && text.StartsWith("a_", StringComparison.Ordinal);
                    byte[] hash = Convert.FromHexString(animated ? text[2..] : text);
                    writer.Bytes(hash);
                    writer.U8(animated ? (byte)1 : (byte)0);
                }
                break;
            }
            case ColumnKind.String:
            {
                string[] values = (string[])table.Columns[column];
                Dictionary<string, int> distinct = new(StringComparer.Ordinal);
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (!distinct.ContainsKey(values[r])) distinct.Add(values[r], distinct.Count);
                }
                if (distinct.Count <= 255 && distinct.Count < rowCount / 2)
                {
                    string[] unique = [.. distinct.Keys];
                    Array.Sort(unique, StringComparer.Ordinal);
                    Dictionary<string, int> index = new(StringComparer.Ordinal);
                    for (int i = 0; i < unique.Length; i++) index[unique[i]] = i;
                    writer.U8(1);
                    writer.U16((ushort)unique.Length);
                    foreach (string text in unique) EncodeString(writer, text);
                    for (int r = 0; r < rowCount; r++) if (presence[r]) writer.U16((ushort)index[values[r]]);
                }
                else
                {
                    writer.U8(0);
                    for (int r = 0; r < rowCount; r++) if (presence[r]) EncodeString(writer, values[r]);
                }
                break;
            }
            case ColumnKind.StringArray:
            {
                string[]?[] values = (string[]?[])table.Columns[column];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    string[] items = values[r]!;
                    writer.Varint((ulong)items.Length);
                    foreach (string item in items)
                    {
                        if (IsNumericString(item, out ulong number))
                        {
                            writer.U8(0);
                            writer.Varint(number);
                        }
                        else
                        {
                            writer.U8(1);
                            EncodeString(writer, item);
                        }
                    }
                }
                break;
            }
            case ColumnKind.NumberArray:
            {
                long[]?[] values = (long[]?[])table.Columns[column];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    long[] items = values[r]!;
                    writer.Varint((ulong)items.Length);
                    foreach (long item in items) writer.Varint(ZigZagEncode(item));
                }
                break;
            }
            case ColumnKind.RawJson:
            {
                byte[]?[] values = (byte[]?[])table.Columns[column];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    byte[] raw = values[r]!;
                    writer.U32((uint)raw.Length);
                    writer.Bytes(raw);
                }
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(table), "Unknown column type.");
        }
    }

    private static bool TryDecodeCore(ReadOnlySpan<byte> blob, [NotNullWhen(true)] out ColumnTable? table)
    {
        table = null;
        if (blob.Length < 6) return false;
        byte codec = blob[0];
        if (codec is not (CodecRaw or CodecColumnar) || blob[1] != Version) return false;

        BlobReader reader = new(blob);
        reader.TryU8(out _);
        reader.TryU8(out _);
        if (!reader.TryU32(out uint rows) || rows > MaxRows) return false;
        int rowCount = (int)rows;

        if (codec == CodecRaw)
        {
            if (!reader.TryU32(out uint length) || length > (uint)reader.Remaining) return false;
            if (!reader.TryTake((int)length, out ReadOnlySpan<byte> json)) return false;
            using JsonDocument document = JsonDocument.Parse(json.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            foreach (JsonElement element in document.RootElement.EnumerateArray())
                if (element.ValueKind != JsonValueKind.Object) return false;
            table = FromJson(document.RootElement);
            return true;
        }

        if (!reader.TryU16(out ushort keyCount) || keyCount > MaxKeys) return false;
        string[] keys = new string[keyCount];
        ColumnKind[] kinds = new ColumnKind[keyCount];
        for (int c = 0; c < keyCount; c++)
        {
            if (!reader.TryString(out string key)) return false;
            if (!reader.TryU8(out byte kind) || kind > (byte)ColumnKind.RawJson) return false;
            keys[c] = key;
            kinds[c] = (ColumnKind)kind;
        }

        bool[][] presence = new bool[keyCount][];
        Array[] columns = new Array[keyCount];
        for (int c = 0; c < keyCount; c++)
        {
            if (!reader.TryU32(out uint length) || length > (uint)reader.Remaining) return false;
            if (!reader.TryTake((int)length, out ReadOnlySpan<byte> payload)) return false;
            if (!TryReadColumn(payload, rowCount, kinds[c], out bool[] present, out Array column)) return false;
            presence[c] = present;
            columns[c] = column;
        }

        table = new ColumnTable
        {
            Keys = keys,
            Kinds = kinds,
            RowCount = rowCount,
            Presence = presence,
            Columns = columns,
        };
        return true;
    }

    private static bool TryReadColumn(ReadOnlySpan<byte> payload, int rowCount, ColumnKind kind,
        out bool[] presence, out Array column)
    {
        presence = [];
        column = Array.Empty<object>();
        BlobReader reader = new(payload);
        int bitmapLength = (rowCount + 7) / 8;
        if (!reader.TryTake(bitmapLength, out ReadOnlySpan<byte> bitmap)) return false;

        presence = new bool[rowCount];
        int presentCount = 0;
        for (int r = 0; r < rowCount; r++)
        {
            if ((bitmap[r >> 3] & (1 << (r & 7))) == 0) continue;
            presence[r] = true;
            presentCount++;
        }

        switch (kind)
        {
            case ColumnKind.Null:
                column = new object?[rowCount];
                return true;
            case ColumnKind.Bool:
            {
                int bytes = (presentCount + 7) / 8;
                if (!reader.TryTake(bytes, out ReadOnlySpan<byte> values)) return false;
                bool[] result = new bool[rowCount];
                int index = 0;
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    result[r] = (values[index >> 3] & (1 << (index & 7))) != 0;
                    index++;
                }
                column = result;
                return true;
            }
            case ColumnKind.Int64:
            {
                long[] result = new long[rowCount];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (!reader.TryVarint(out ulong value)) return false;
                    result[r] = ZigZagDecode(value);
                }
                column = result;
                return true;
            }
            case ColumnKind.Double:
            {
                double[] result = new double[rowCount];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (!reader.TryTake(8, out ReadOnlySpan<byte> bytes)) return false;
                    result[r] = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
                }
                column = result;
                return true;
            }
            case ColumnKind.NumericString:
            {
                ulong[] result = new ulong[rowCount];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (!reader.TryVarint(out ulong value)) return false;
                    result[r] = value;
                }
                column = result;
                return true;
            }
            case ColumnKind.Timestamp:
            {
                long[] result = new long[rowCount];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (!reader.TryVarint(out ulong value)) return false;
                    result[r] = unchecked((long)value);
                }
                column = result;
                return true;
            }
            case ColumnKind.HexHash:
            {
                string[] result = new string[rowCount];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (!reader.TryTake(16, out ReadOnlySpan<byte> hash) || !reader.TryU8(out byte animated)) return false;
                    result[r] = (animated != 0 ? "a_" : string.Empty) + Convert.ToHexStringLower(hash);
                }
                column = result;
                return true;
            }
            case ColumnKind.String:
            {
                if (!reader.TryU8(out byte mode)) return false;
                string[] result = new string[rowCount];
                if (mode == 0)
                {
                    for (int r = 0; r < rowCount; r++)
                    {
                        if (!presence[r]) continue;
                        if (!reader.TryString(out string value)) return false;
                        result[r] = value;
                    }
                }
                else if (mode == 1)
                {
                    if (!reader.TryU16(out ushort count) || count > reader.Remaining) return false;
                    string[] dictionary = new string[count];
                    for (int i = 0; i < count; i++)
                        if (!reader.TryString(out dictionary[i])) return false;
                    for (int r = 0; r < rowCount; r++)
                    {
                        if (!presence[r]) continue;
                        if (!reader.TryU16(out ushort index) || index >= count) return false;
                        result[r] = dictionary[index];
                    }
                }
                else
                {
                    return false;
                }
                column = result;
                return true;
            }
            case ColumnKind.StringArray:
            {
                string[]?[] result = new string[rowCount][];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (!reader.TryVarint(out ulong rawCount) || rawCount > (ulong)(reader.Remaining / 2)
                        || rawCount > (ulong)MaxArrayItems) return false;
                    string[] items = new string[(int)rawCount];
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (!reader.TryU8(out byte marker)) return false;
                        if (marker == 0)
                        {
                            if (!reader.TryVarint(out ulong number)) return false;
                            items[i] = number.ToString(CultureInfo.InvariantCulture);
                        }
                        else if (marker == 1)
                        {
                            if (!reader.TryString(out items[i])) return false;
                        }
                        else
                        {
                            return false;
                        }
                    }
                    result[r] = items;
                }
                column = result;
                return true;
            }
            case ColumnKind.NumberArray:
            {
                long[]?[] result = new long[rowCount][];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (!reader.TryVarint(out ulong rawCount) || rawCount > (ulong)reader.Remaining
                        || rawCount > (ulong)MaxArrayItems) return false;
                    long[] items = new long[(int)rawCount];
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (!reader.TryVarint(out ulong value)) return false;
                        items[i] = ZigZagDecode(value);
                    }
                    result[r] = items;
                }
                column = result;
                return true;
            }
            case ColumnKind.RawJson:
            {
                byte[]?[] result = new byte[rowCount][];
                for (int r = 0; r < rowCount; r++)
                {
                    if (!presence[r]) continue;
                    if (!reader.TryU32(out uint length) || length > (uint)reader.Remaining) return false;
                    if (!reader.TryTake((int)length, out ReadOnlySpan<byte> raw)) return false;
                    result[r] = raw.ToArray();
                }
                column = result;
                return true;
            }
            default:
                return false;
        }
    }

    private static byte[] WriteJsonBytes(ColumnTable table)
    {
        ArrayBufferWriter<byte> output = new();
        using Utf8JsonWriter writer = new(output);
        WriteJson(writer, table);
        writer.Flush();
        return output.WrittenSpan.ToArray();
    }

    private static void WriteProperties(Utf8JsonWriter writer, ColumnTable table, int row, int start, int end, int offset)
    {
        int index = start;
        while (index < end)
        {
            ReadOnlySpan<char> key = table.Keys[index].AsSpan(offset);
            int dot = key.IndexOf('.');
            if (dot < 0)
            {
                if (table.Presence[index][row])
                {
                    writer.WritePropertyName(key);
                    WriteValue(writer, table.Kinds[index], table.Columns[index], row);
                }
                index++;
                continue;
            }

            ReadOnlySpan<char> head = key[..dot];
            int groupEnd = index;
            while (groupEnd < end)
            {
                ReadOnlySpan<char> other = table.Keys[groupEnd].AsSpan(offset);
                if (other.Length <= dot || !other.StartsWith(head) || other[dot] != '.') break;
                groupEnd++;
            }

            bool present = false;
            for (int i = index; i < groupEnd; i++)
            {
                if (!table.Presence[i][row]) continue;
                present = true;
                break;
            }
            if (present)
            {
                writer.WriteStartObject(head);
                WriteProperties(writer, table, row, index, groupEnd, offset + dot + 1);
                writer.WriteEndObject();
            }
            index = groupEnd;
        }
    }

    private static void WriteValue(Utf8JsonWriter writer, ColumnKind kind, Array column, int row)
    {
        switch (kind)
        {
            case ColumnKind.Null:
                writer.WriteNullValue();
                break;
            case ColumnKind.Bool:
                writer.WriteBooleanValue(((bool[])column)[row]);
                break;
            case ColumnKind.Int64:
                writer.WriteNumberValue(((long[])column)[row]);
                break;
            case ColumnKind.Double:
                writer.WriteNumberValue(((double[])column)[row]);
                break;
            case ColumnKind.NumericString:
                writer.WriteStringValue(((ulong[])column)[row].ToString(CultureInfo.InvariantCulture));
                break;
            case ColumnKind.Timestamp:
                WriteTimestamp(writer, ((long[])column)[row]);
                break;
            case ColumnKind.HexHash:
                writer.WriteStringValue(((string[])column)[row]);
                break;
            case ColumnKind.String:
                writer.WriteStringValue(((string[])column)[row]);
                break;
            case ColumnKind.StringArray:
            {
                string[] items = ((string[]?[])column)[row]!;
                writer.WriteStartArray();
                foreach (string item in items) writer.WriteStringValue(item);
                writer.WriteEndArray();
                break;
            }
            case ColumnKind.NumberArray:
            {
                long[] items = ((long[]?[])column)[row]!;
                writer.WriteStartArray();
                foreach (long item in items) writer.WriteNumberValue(item);
                writer.WriteEndArray();
                break;
            }
            case ColumnKind.RawJson:
                writer.WriteRawValue(((byte[]?[])column)[row]!, true);
                break;
            default:
                throw new InvalidOperationException("Unknown column type.");
        }
    }

    private static void WriteTimestamp(Utf8JsonWriter writer, long microseconds)
        => writer.WriteStringValue(FormatTimestamp(microseconds));

    private static byte[] RawBlob(byte[] json, int rowCount)
    {
        byte[] blob = new byte[10 + json.Length];
        blob[0] = CodecRaw;
        blob[1] = Version;
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(2, 4), (uint)rowCount);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(6, 4), (uint)json.Length);
        json.CopyTo(blob, 10);
        return blob;
    }

    private static void EncodeString(BlobWriter writer, string value)
    {
        int count = Encoding.UTF8.GetByteCount(value);
        writer.Varint((ulong)count);
        Span<byte> span = writer.GetSpan(count);
        Encoding.UTF8.GetBytes(value, span);
        writer.Advance(count);
    }

    private static ulong ZigZagEncode(long value) => (ulong)((value << 1) ^ (value >> 63));

    private static long ZigZagDecode(ulong value) => (long)((value >> 1) ^ (ulong)-(long)(value & 1));

    private ref struct BlobWriter
    {
        private readonly ArrayBufferWriter<byte> _output;

        public BlobWriter(ArrayBufferWriter<byte> output) => _output = output;

        public Span<byte> GetSpan(int size) => _output.GetSpan(size);

        public void Advance(int count) => _output.Advance(count);

        public void U8(byte value)
        {
            Span<byte> span = _output.GetSpan(1);
            span[0] = value;
            _output.Advance(1);
        }

        public void U16(ushort value)
        {
            Span<byte> span = _output.GetSpan(2);
            BinaryPrimitives.WriteUInt16LittleEndian(span, value);
            _output.Advance(2);
        }

        public void U32(uint value)
        {
            Span<byte> span = _output.GetSpan(4);
            BinaryPrimitives.WriteUInt32LittleEndian(span, value);
            _output.Advance(4);
        }

        public void Varint(ulong value)
        {
            Span<byte> span = _output.GetSpan(10);
            int count = 0;
            do
            {
                byte current = (byte)(value & 0x7F);
                value >>= 7;
                if (value != 0) current |= 0x80;
                span[count++] = current;
            }
            while (value != 0);
            _output.Advance(count);
        }

        public void Bytes(ReadOnlySpan<byte> value)
        {
            if (value.IsEmpty) return;
            value.CopyTo(_output.GetSpan(value.Length));
            _output.Advance(value.Length);
        }
    }

    private ref struct BlobReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _position;

        public BlobReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _position = 0;
        }

        public int Remaining => _data.Length - _position;

        public bool TryU8(out byte value)
        {
            if (_position >= _data.Length)
            {
                value = 0;
                return false;
            }
            value = _data[_position++];
            return true;
        }

        public bool TryU16(out ushort value)
        {
            if (Remaining < 2)
            {
                value = 0;
                return false;
            }
            value = BinaryPrimitives.ReadUInt16LittleEndian(_data.Slice(_position, 2));
            _position += 2;
            return true;
        }

        public bool TryU32(out uint value)
        {
            if (Remaining < 4)
            {
                value = 0;
                return false;
            }
            value = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(_position, 4));
            _position += 4;
            return true;
        }

        public bool TryVarint(out ulong value)
        {
            value = 0;
            int shift = 0;
            while (true)
            {
                if (!TryU8(out byte current)) return false;
                if (shift == 63 && (current & 0xFE) != 0) return false;
                value |= (ulong)(current & 0x7F) << shift;
                if ((current & 0x80) == 0) return true;
                shift += 7;
                if (shift > 63) return false;
            }
        }

        public bool TryTake(int count, out ReadOnlySpan<byte> value)
        {
            if (count < 0 || count > Remaining)
            {
                value = default;
                return false;
            }
            value = _data.Slice(_position, count);
            _position += count;
            return true;
        }

        public bool TryString(out string value)
        {
            value = string.Empty;
            if (!TryVarint(out ulong length) || length > (ulong)Remaining) return false;
            ReadOnlySpan<byte> bytes = _data.Slice(_position, (int)length);
            _position += (int)length;
            value = Encoding.UTF8.GetString(bytes);
            return true;
        }
    }
}

/// <summary>How one column stores its present values.</summary>
internal enum ColumnKind : byte
{
    /// <summary>No values. The column is only a presence bitmap.</summary>
    Null = 0,
    /// <summary>True or false.</summary>
    Bool = 1,
    /// <summary>A 64-bit signed integer.</summary>
    Int64 = 2,
    /// <summary>A double-precision number.</summary>
    Double = 3,
    /// <summary>A string of digits that is written back quoted.</summary>
    NumericString = 4,
    /// <summary>An ISO-8601 timestamp, stored as microseconds since the Unix epoch.</summary>
    Timestamp = 5,
    /// <summary>A 16-byte hash written as 32 hex characters, optionally with an <c>a_</c> prefix.</summary>
    HexHash = 6,
    /// <summary>A UTF-8 string, in a dictionary when that is smaller.</summary>
    String = 7,
    /// <summary>An array of strings, each numeric or not.</summary>
    StringArray = 8,
    /// <summary>An array of 64-bit signed integers.</summary>
    NumberArray = 9,
    /// <summary>A value kept as its raw JSON text.</summary>
    RawJson = 10,
}

/// <summary>
/// The decoded form of a blob: one entry per dotted key path, each with a presence bitmap and a typed array over all
/// rows. It is transient; the store keeps the encoded blob.
/// </summary>
internal sealed partial class ColumnTable
{
    /// <summary>The dotted key paths, sorted ordinally so encoding is deterministic.</summary>
    public string[] Keys { get; set; } = [];

    /// <summary>The storage of each column, parallel to <see cref="Keys"/>.</summary>
    public ColumnKind[] Kinds { get; set; } = [];

    /// <summary>Rows in every column.</summary>
    public int RowCount { get; set; }

    /// <summary>For each column, which rows have a value; parallel to <see cref="Keys"/>.</summary>
    public bool[][] Presence { get; set; } = [];

    /// <summary>The typed array of each column: <c>bool[]</c>, <c>long[]</c>, <c>string[]</c> and so on.</summary>
    public Array[] Columns { get; set; } = [];

    /// <summary>The index of a key path, or -1.</summary>
    public int IndexOf(string key)
    {
        for (int i = 0; i < Keys.Length; i++)
            if (string.Equals(Keys[i], key, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>True when the row has a value in the column.</summary>
    public bool IsPresent(int column, int row) => Presence[column][row];

    /// <summary>A number in a column, as a long, or false when it is absent or not a number.</summary>
    public bool TryGetInt64(string key, int row, out long value)
    {
        value = 0;
        int column = IndexOf(key);
        if (column < 0 || row < 0 || row >= RowCount || !Presence[column][row]) return false;
        switch (Kinds[column])
        {
            case ColumnKind.Int64:
                value = ((long[])Columns[column])[row];
                return true;
            case ColumnKind.NumericString:
            {
                ulong number = ((ulong[])Columns[column])[row];
                if (number > long.MaxValue) return false;
                value = (long)number;
                return true;
            }
            case ColumnKind.Double:
            {
                double number = ((double[])Columns[column])[row];
                if (number < long.MinValue || number > long.MaxValue || number != Math.Truncate(number)) return false;
                value = (long)number;
                return true;
            }
            default:
                return false;
        }
    }
}
