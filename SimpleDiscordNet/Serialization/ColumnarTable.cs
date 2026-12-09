using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SimpleDiscordNet.Serialization;

/// <summary>
/// Row operations on a decoded <see cref="ColumnTable"/>: a store area or a member block is decoded, one row changes,
/// and it is encoded again. Values only ever become wider (a string column takes any string, anything else that no
/// longer fits becomes raw JSON), so a field that changes type is not lost.
/// </summary>
internal static partial class ColumnarJson
{
    /// <summary>Flattens one object row into dotted key paths, exactly as <see cref="FromJson"/> does.</summary>
    internal static void FlattenRow(JsonElement row, Dictionary<string, JsonElement> into) => Flatten(row, null, into);

    /// <summary>Flattens one object row into dotted key paths, keeping nulls, for a partial update.</summary>
    internal static void FlattenRowWithNulls(JsonElement row, Dictionary<string, JsonElement> into)
        => Flatten(row, null, into, includeNulls: true);

    /// <summary>The best column kind for one value, used when a row brings a key the table doesn't have yet.</summary>
    internal static ColumnKind KindOf(JsonElement value)
    {
        JsonElement[] values = [value];
        bool[] present = [true];
        return ChooseKind(values, present);
    }

    /// <summary>An empty typed array of the column kind.</summary>
    internal static Array CreateColumn(ColumnKind kind, int rowCount) => kind switch
    {
        ColumnKind.Bool => new bool[rowCount],
        ColumnKind.Int64 => new long[rowCount],
        ColumnKind.Double => new double[rowCount],
        ColumnKind.NumericString => new ulong[rowCount],
        ColumnKind.Timestamp => new long[rowCount],
        ColumnKind.HexHash => new string[rowCount],
        ColumnKind.String => new string[rowCount],
        ColumnKind.StringArray => new string[rowCount][],
        ColumnKind.NumberArray => new long[rowCount][],
        ColumnKind.RawJson => new byte[rowCount][],
        _ => new object?[rowCount],
    };

    /// <summary>True when a value fits the column kind without losing anything.</summary>
    internal static bool CanStore(ColumnKind kind, JsonElement value)
    {
        switch (kind)
        {
            case ColumnKind.Bool:
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
            case ColumnKind.Int64:
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _);
            case ColumnKind.Double:
                return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out _);
            case ColumnKind.NumericString:
                return IsNumericString(value, out _);
            case ColumnKind.Timestamp:
                return IsTimestamp(value, out _);
            case ColumnKind.HexHash:
                return IsHexHash(value);
            case ColumnKind.String:
                return value.ValueKind == JsonValueKind.String;
            case ColumnKind.StringArray:
                if (value.ValueKind != JsonValueKind.Array) return false;
                foreach (JsonElement element in value.EnumerateArray())
                    if (element.ValueKind != JsonValueKind.String) return false;
                return true;
            case ColumnKind.NumberArray:
                if (value.ValueKind != JsonValueKind.Array) return false;
                foreach (JsonElement element in value.EnumerateArray())
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out _)) return false;
                return true;
            case ColumnKind.RawJson:
                return true;
            default:
                return false;
        }
    }

    /// <summary>Writes one value into a typed column. The caller sets the presence bit.</summary>
    internal static bool TrySetValue(ColumnKind kind, Array column, int row, JsonElement value)
    {
        if (!CanStore(kind, value)) return false;
        switch (kind)
        {
            case ColumnKind.Bool:
                ((bool[])column)[row] = value.GetBoolean();
                return true;
            case ColumnKind.Int64:
                if (!value.TryGetInt64(out long number)) return false;
                ((long[])column)[row] = number;
                return true;
            case ColumnKind.Double:
                if (!value.TryGetDouble(out double real)) return false;
                ((double[])column)[row] = real;
                return true;
            case ColumnKind.NumericString:
                if (!IsNumericString(value, out ulong digits)) return false;
                ((ulong[])column)[row] = digits;
                return true;
            case ColumnKind.Timestamp:
                if (!IsTimestamp(value, out long microseconds)) return false;
                ((long[])column)[row] = microseconds;
                return true;
            case ColumnKind.HexHash:
                ((string[])column)[row] = NormalizeHex(value);
                return true;
            case ColumnKind.String:
                ((string[])column)[row] = value.GetString()!;
                return true;
            case ColumnKind.StringArray:
            {
                List<string> items = [];
                foreach (JsonElement element in value.EnumerateArray()) items.Add(element.GetString()!);
                ((string[]?[])column)[row] = [.. items];
                return true;
            }
            case ColumnKind.NumberArray:
            {
                List<long> items = [];
                foreach (JsonElement element in value.EnumerateArray())
                {
                    if (!element.TryGetInt64(out long item)) return false;
                    items.Add(item);
                }
                ((long[]?[])column)[row] = [.. items];
                return true;
            }
            case ColumnKind.RawJson:
                ((byte[]?[])column)[row] = JsonMarshal.GetRawUtf8Value(value).ToArray();
                return true;
            default:
                return false;
        }
    }

    /// <summary>A column widened to raw JSON: every present value written as its JSON text, so nothing is lost.</summary>
    internal static Array ToRawJson(ColumnKind kind, Array column, bool[] presence)
    {
        if (kind == ColumnKind.RawJson) return column;
        byte[]?[] result = new byte[presence.Length][];
        for (int row = 0; row < presence.Length; row++)
            if (presence[row]) result[row] = ValueJson(kind, column, row);
        return result;
    }

    /// <summary>A string column widened from numeric strings, timestamps or hashes.</summary>
    internal static Array ToStringColumn(ColumnKind kind, Array column, bool[] presence)
    {
        string[] result = new string[presence.Length];
        switch (kind)
        {
            case ColumnKind.NumericString:
            {
                ulong[] values = (ulong[])column;
                for (int row = 0; row < presence.Length; row++)
                    if (presence[row]) result[row] = values[row].ToString(CultureInfo.InvariantCulture);
                return result;
            }
            case ColumnKind.Timestamp:
            {
                long[] values = (long[])column;
                for (int row = 0; row < presence.Length; row++)
                    if (presence[row]) result[row] = FormatTimestamp(values[row]);
                return result;
            }
            case ColumnKind.HexHash:
            {
                string[] values = (string[])column;
                for (int row = 0; row < presence.Length; row++)
                    if (presence[row]) result[row] = values[row];
                return result;
            }
            case ColumnKind.String:
                return column;
            default:
                throw new InvalidOperationException("The column is not a string kind.");
        }
    }

    /// <summary>One value as its JSON text, used when a column widens to raw JSON.</summary>
    internal static byte[] ValueJson(ColumnKind kind, Array column, int row)
    {
        ArrayBufferWriter<byte> output = new();
        using Utf8JsonWriter writer = new(output);
        WriteValue(writer, kind, column, row);
        writer.Flush();
        return output.WrittenSpan.ToArray();
    }

    /// <summary>The ISO-8601 form a timestamp is written in: microseconds, UTC.</summary>
    internal static string FormatTimestamp(long microseconds)
    {
        DateTimeOffset value = DateTimeOffset.UnixEpoch.AddTicks(checked(microseconds * 10));
        return value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'+00:00'", CultureInfo.InvariantCulture);
    }

    /// <summary>A copy of a typed column without one row.</summary>
    internal static Array RemoveAt(ColumnKind kind, Array source, int row)
    {
        Array target = CreateColumn(kind, source.Length - 1);
        if (row > 0) Array.Copy(source, 0, target, 0, row);
        if (row < source.Length - 1) Array.Copy(source, row + 1, target, row, source.Length - row - 1);
        return target;
    }

    /// <summary>A copy of a presence bitmap without one row.</summary>
    internal static bool[] RemoveAt(bool[] source, int row)
    {
        bool[] target = new bool[source.Length - 1];
        if (row > 0) Array.Copy(source, 0, target, 0, row);
        if (row < source.Length - 1) Array.Copy(source, row + 1, target, row, source.Length - row - 1);
        return target;
    }
}

internal sealed partial class ColumnTable
{
    /// <summary>
    /// Replaces one row. Keys the new row doesn't have lose their presence; keys it has and the table doesn't gain a
    /// column in sorted position. The row count does not change.
    /// </summary>
    public void SetRow(int row, JsonElement value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, RowCount);
        if (value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("A table row must be a JSON object.", nameof(value));

        Dictionary<string, JsonElement> values = new(StringComparer.Ordinal);
        ColumnarJson.FlattenRow(value, values);

        for (int column = 0; column < Keys.Length; column++)
        {
            if (!values.TryGetValue(Keys[column], out JsonElement cell) || cell.ValueKind == JsonValueKind.Null)
            {
                Presence[column][row] = false;
                continue;
            }
            SetCell(column, row, cell);
        }

        foreach ((string key, JsonElement cell) in values)
        {
            if (cell.ValueKind == JsonValueKind.Null || IndexOf(key) >= 0) continue;
            AddColumn(key, row, cell);
        }
    }

    /// <summary>Appends one row and returns its index. Keys the table doesn't have gain a column.</summary>
    public int AddRow(JsonElement value) => InsertRow(RowCount, value);

    /// <summary>Inserts one row at <paramref name="row"/>, moving the rows after it up. Keys the table doesn't have gain a column.</summary>
    public int InsertRow(int row, JsonElement value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(row, RowCount);
        if (value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("A table row must be a JSON object.", nameof(value));

        Dictionary<string, JsonElement> values = new(StringComparer.Ordinal);
        ColumnarJson.FlattenRow(value, values);

        int oldCount = RowCount;
        for (int column = 0; column < Keys.Length; column++)
        {
            Array source = Columns[column];
            Array target = ColumnarJson.CreateColumn(Kinds[column], oldCount + 1);
            if (row > 0) Array.Copy(source, 0, target, 0, row);
            if (row < oldCount) Array.Copy(source, row, target, row + 1, oldCount - row);
            Columns[column] = target;

            bool[] presence = new bool[oldCount + 1];
            if (row > 0) Array.Copy(Presence[column], 0, presence, 0, row);
            if (row < oldCount) Array.Copy(Presence[column], row, presence, row + 1, oldCount - row);
            Presence[column] = presence;
        }
        RowCount = oldCount + 1;

        foreach ((string key, JsonElement cell) in values)
        {
            if (cell.ValueKind == JsonValueKind.Null) continue;
            int column = IndexOf(key);
            if (column >= 0) SetCell(column, row, cell);
            else AddColumn(key, row, cell);
        }
        return row;
    }

    /// <summary>
    /// Changes only the keys the value has, leaving every other cell as it is; a null clears the key (a null object
    /// clears every key below it). Used for a partial GUILD_UPDATE.
    /// </summary>
    public void MergeRow(int row, JsonElement value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, RowCount);
        if (value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("A table row must be a JSON object.", nameof(value));

        Dictionary<string, JsonElement> values = new(StringComparer.Ordinal);
        ColumnarJson.FlattenRowWithNulls(value, values);
        foreach ((string key, JsonElement cell) in values)
        {
            if (cell.ValueKind == JsonValueKind.Null)
            {
                ClearColumn(key, row);
                continue;
            }
            int column = IndexOf(key);
            if (column >= 0) SetCell(column, row, cell);
            else AddColumn(key, row, cell);
        }
    }

    /// <summary>Clears one key, and every key below it when the value was an object.</summary>
    private void ClearColumn(string key, int row)
    {
        for (int column = 0; column < Keys.Length; column++)
        {
            if (!string.Equals(Keys[column], key, StringComparison.Ordinal)
                && !Keys[column].StartsWith(key + ".", StringComparison.Ordinal)) continue;
            Presence[column][row] = false;
        }
    }

    /// <summary>Removes one row, moving the rows after it down. Empty columns are kept.</summary>
    public void RemoveRow(int row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, RowCount);

        for (int column = 0; column < Keys.Length; column++)
        {
            Columns[column] = ColumnarJson.RemoveAt(Kinds[column], Columns[column], row);
            Presence[column] = ColumnarJson.RemoveAt(Presence[column], row);
        }
        RowCount--;
    }

    /// <summary>A table of the same shape holding rows <paramref name="start"/> to <paramref name="start"/>+count-1.</summary>
    public ColumnTable TakeRows(int start, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start + count, RowCount);

        bool[][] presence = new bool[Keys.Length][];
        Array[] columns = new Array[Keys.Length];
        for (int column = 0; column < Keys.Length; column++)
        {
            bool[] bitmap = new bool[count];
            Array.Copy(Presence[column], start, bitmap, 0, count);
            presence[column] = bitmap;
            Array values = ColumnarJson.CreateColumn(Kinds[column], count);
            Array.Copy(Columns[column], start, values, 0, count);
            columns[column] = values;
        }
        return new ColumnTable
        {
            Keys = (string[])Keys.Clone(),
            Kinds = (ColumnKind[])Kinds.Clone(),
            RowCount = count,
            Presence = presence,
            Columns = columns,
        };
    }

    /// <summary>The row whose numeric key column holds <paramref name="id"/>, or -1.</summary>
    public int IndexOfNumeric(string key, ulong id)
    {
        int column = IndexOf(key);
        if (column < 0) return -1;
        for (int row = 0; row < RowCount; row++)
            if (Presence[column][row] && TryReadNumeric(column, row, out ulong value) && value == id) return row;
        return -1;
    }

    /// <summary>The row a member ID belongs at in a table sorted by its numeric key column.</summary>
    public int InsertionRow(string key, ulong id)
    {
        int column = IndexOf(key);
        if (column < 0) return RowCount;
        for (int row = 0; row < RowCount; row++)
        {
            if (!Presence[column][row]) continue;
            if (!TryReadNumeric(column, row, out ulong value)) continue;
            if (value > id) return row;
        }
        return RowCount;
    }

    /// <summary>
    /// The row of a table sorted by a numeric key, or the bitwise complement of the row the ID belongs at. Falls back
    /// to the linear scan when a row in the key column isn't readable, so a damaged table is still searched safely.
    /// </summary>
    public int IndexOfSortedNumeric(string key, ulong id)
    {
        int column = IndexOf(key);
        if (column < 0) return -1;
        int low = 0;
        int high = RowCount - 1;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            if (!Presence[column][middle] || !TryReadNumeric(column, middle, out ulong value))
                return IndexOfNumeric(key, id);
            if (value == id) return middle;
            if (value < id) low = middle + 1;
            else high = middle - 1;
        }
        return ~low;
    }

    /// <summary>The row a member ID belongs at in a table sorted by its numeric key column.</summary>
    public int InsertionRowSorted(string key, ulong id)
    {
        int index = IndexOfSortedNumeric(key, id);
        return index >= 0 ? index : ~index;
    }

    private bool TryReadNumeric(int column, int row, out ulong value)
    {
        value = 0;
        switch (Kinds[column])
        {
            case ColumnKind.NumericString:
                value = ((ulong[])Columns[column])[row];
                return true;
            case ColumnKind.String:
                return ulong.TryParse(((string[])Columns[column])[row], NumberStyles.None, CultureInfo.InvariantCulture, out value);
            case ColumnKind.RawJson:
            {
                // The key column was widened because one row held something else: the ID is a JSON string of digits
                byte[] raw = ((byte[]?[])Columns[column])[row]!;
                return raw.Length >= 3 && raw[0] == (byte)'"' && raw[^1] == (byte)'"'
                    && ulong.TryParse(raw.AsSpan(1, raw.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out value);
            }
            default:
                return false;
        }
    }

    /// <summary>A non-negative number in a column, or false when it is absent or not one.</summary>
    public bool TryGetUInt64(string key, int row, out ulong value)
    {
        value = 0;
        int column = IndexOf(key);
        if (column < 0 || row < 0 || row >= RowCount || !Presence[column][row]) return false;
        switch (Kinds[column])
        {
            case ColumnKind.NumericString:
                value = ((ulong[])Columns[column])[row];
                return true;
            case ColumnKind.Int64:
            {
                long number = ((long[])Columns[column])[row];
                if (number < 0) return false;
                value = (ulong)number;
                return true;
            }
            case ColumnKind.String:
                return ulong.TryParse(((string[])Columns[column])[row], NumberStyles.None, CultureInfo.InvariantCulture, out value);
            case ColumnKind.RawJson:
                return TryReadNumeric(column, row, out value);
            default:
                return false;
        }
    }

    /// <summary>A boolean in a column, or false when it is absent or not one.</summary>
    public bool TryGetBool(string key, int row, out bool value)
    {
        value = false;
        int column = IndexOf(key);
        if (column < 0 || row < 0 || row >= RowCount || !Presence[column][row] || Kinds[column] != ColumnKind.Bool) return false;
        value = ((bool[])Columns[column])[row];
        return true;
    }

    /// <summary>A string in a column, or false when it is absent or not representable as text.</summary>
    public bool TryGetString(string key, int row, out string? value)
    {
        value = null;
        int column = IndexOf(key);
        if (column < 0 || row < 0 || row >= RowCount || !Presence[column][row]) return false;
        switch (Kinds[column])
        {
            case ColumnKind.String:
            case ColumnKind.HexHash:
                value = ((string[])Columns[column])[row];
                return true;
            case ColumnKind.NumericString:
                value = ((ulong[])Columns[column])[row].ToString(CultureInfo.InvariantCulture);
                return true;
            case ColumnKind.Timestamp:
                value = ColumnarJson.FormatTimestamp(((long[])Columns[column])[row]);
                return true;
            case ColumnKind.RawJson:
            {
                try
                {
                    using JsonDocument document = JsonDocument.Parse(((byte[]?[])Columns[column])[row]!);
                    if (document.RootElement.ValueKind != JsonValueKind.String) return false;
                    value = document.RootElement.GetString();
                    return value is not null;
                }
                catch (JsonException)
                {
                    return false;
                }
            }
            default:
                return false;
        }
    }

    /// <summary>A string array in a column, or false when it is absent or not one.</summary>
    public bool TryGetStringArray(string key, int row, out string[] values)
    {
        values = [];
        int column = IndexOf(key);
        if (column < 0 || row < 0 || row >= RowCount || !Presence[column][row] || Kinds[column] != ColumnKind.StringArray) return false;
        values = ((string[]?[])Columns[column])[row]!;
        return true;
    }

    public string? GetStringOrNull(string key, int row) => TryGetString(key, row, out string? value) ? value : null;
    public bool? GetBoolOrNull(string key, int row) => TryGetBool(key, row, out bool value) ? value : null;
    public int? GetInt32OrNull(string key, int row)
        => TryGetUInt64(key, row, out ulong value) && value <= int.MaxValue ? (int)value : null;

    private void SetCell(int column, int row, JsonElement value)
    {
        ColumnKind kind = Kinds[column];
        if (ColumnarJson.TrySetValue(kind, Columns[column], row, value))
        {
            Presence[column][row] = true;
            return;
        }

        // A string column takes any string; anything else that no longer fits becomes raw JSON, so nothing is lost
        if ((kind is ColumnKind.NumericString or ColumnKind.Timestamp or ColumnKind.HexHash)
            && value.ValueKind == JsonValueKind.String)
        {
            Columns[column] = ColumnarJson.ToStringColumn(kind, Columns[column], Presence[column]);
            Kinds[column] = ColumnKind.String;
            ((string[])Columns[column])[row] = value.GetString()!;
            Presence[column][row] = true;
            return;
        }

        Columns[column] = ColumnarJson.ToRawJson(kind, Columns[column], Presence[column]);
        Kinds[column] = ColumnKind.RawJson;
        ((byte[]?[])Columns[column])[row] = JsonMarshal.GetRawUtf8Value(value).ToArray();
        Presence[column][row] = true;
    }

    private void AddColumn(string key, int row, JsonElement value)
    {
        ColumnKind kind = ColumnarJson.KindOf(value);
        Array column = ColumnarJson.CreateColumn(kind, RowCount);
        if (!ColumnarJson.TrySetValue(kind, column, row, value))
        {
            kind = ColumnKind.RawJson;
            column = ColumnarJson.CreateColumn(kind, RowCount);
            if (!ColumnarJson.TrySetValue(kind, column, row, value))
                throw new InvalidOperationException("The value can't be stored in any column kind.");
        }

        bool[] presence = new bool[RowCount];
        presence[row] = true;
        int index = Array.BinarySearch(Keys, key, StringComparer.Ordinal);
        if (index >= 0) return;
        index = ~index;
        Keys = Insert(Keys, key, index);
        Kinds = Insert(Kinds, kind, index);
        Presence = Insert(Presence, presence, index);
        Columns = Insert(Columns, column, index);
    }

    private static T[] Insert<T>(T[] source, T value, int index)
    {
        T[] target = new T[source.Length + 1];
        if (index > 0) Array.Copy(source, 0, target, 0, index);
        target[index] = value;
        if (index < source.Length) Array.Copy(source, index, target, index + 1, source.Length - index);
        return target;
    }
}
