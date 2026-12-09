using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SimpleDiscordNet.Serialization;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// The columnar codec used by the host's guild store: every column type, sparse rows, nested paths, raw fallback,
/// malformed blobs and deterministic re-encoding.
/// </summary>
public sealed class ColumnarJsonTests
{
    private static byte[] Encode(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return ColumnarJson.Encode(document.RootElement);
    }

    private static string Decode(byte[] blob)
    {
        ArrayBufferWriter<byte> buffer = new();
        using Utf8JsonWriter writer = new(buffer);
        Assert.True(ColumnarJson.TryWriteJson(writer, blob));
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static ColumnTable Table(string json)
    {
        Assert.True(ColumnarJson.TryDecode(Encode(json), out ColumnTable? table));
        return table!;
    }

    private static void AssertJson(string expected, string actual)
    {
        JsonNode? left = JsonNode.Parse(expected);
        JsonNode? right = JsonNode.Parse(actual);
        Assert.True(JsonNode.DeepEquals(left, right), $"Expected {expected}{Environment.NewLine}but got {actual}");
    }

    private const string Members = """
        [
          {"user":{"id":"101","username":"alice","discriminator":"0","global_name":"Alice","avatar":"0123456789abcdef0123456789abcdef","bot":false,"system":false,"public_flags":0},
           "nick":"álîçé","roles":["201","202","203"],"joined_at":"2024-01-02T03:04:05.123456+00:00","premium_since":"2024-02-03T04:05:06.000000+00:00","deaf":false,"mute":true,"flags":0,"pending":false,"permissions":"12345","avatar":"fedcba9876543210fedcba9876543210"},
          {"user":{"id":"102","username":"bob","discriminator":"0","bot":true,"system":false,"public_flags":0},
           "roles":[],"joined_at":"2024-01-02T03:04:06.000000+00:00","deaf":false,"mute":false,"flags":0,"pending":false}
        ]
        """;

    [Fact]
    public void A_member_list_round_trips()
    {
        byte[] blob = Encode(Members);
        Assert.Equal(ColumnarJson.CodecColumnar, blob[0]);
        AssertJson(Members, Decode(blob));
    }

    [Fact]
    public void Nulls_become_absent()
    {
        AssertJson("""[{"b":1}]""", Decode(Encode("""[{"a":null,"b":1}]""")));
        AssertJson("""[{"user":{"id":"1"}}]""",
            Decode(Encode("""[{"user":{"id":"1","banner":null,"accent_color":null}}]""")));
    }

    [Fact]
    public void A_sparse_column_keeps_its_presence_map()
    {
        const string json = """[{"a":1},{"b":2},{"a":3}]""";
        ColumnTable table = Table(json);
        int a = table.IndexOf("a");
        int b = table.IndexOf("b");
        Assert.True(a >= 0 && b >= 0);
        Assert.True(table.IsPresent(a, 0));
        Assert.False(table.IsPresent(a, 1));
        Assert.True(table.IsPresent(a, 2));
        Assert.False(table.IsPresent(b, 0));
        Assert.True(table.IsPresent(b, 1));
        AssertJson(json, Decode(Encode(json)));
    }

    [Fact]
    public void Nested_objects_are_restored_on_output()
    {
        const string json = """[{"user":{"id":"1","roles":[]},"deep":{"a":{"b":true}}}]""";
        AssertJson(json, Decode(Encode(json)));
        ColumnTable table = Table(json);
        Assert.True(table.IndexOf("user.id") >= 0);
        Assert.True(table.IndexOf("deep.a.b") >= 0);
    }

    [Theory]
    [InlineData("""[{"v":true},{"v":false},{"v":true}]""", ColumnKind.Bool)]
    [InlineData("""[{"v":-9223372036854775808},{"v":9223372036854775807},{"v":0}]""", ColumnKind.Int64)]
    [InlineData("""[{"v":1.5},{"v":-2.25},{"v":1e300}]""", ColumnKind.Double)]
    [InlineData("""[{"v":"123"},{"v":"456"}]""", ColumnKind.NumericString)]
    [InlineData("""[{"v":"2024-01-01T00:00:00.123456+00:00"}]""", ColumnKind.Timestamp)]
    [InlineData("""[{"v":"0123456789abcdef0123456789abcdef"}]""", ColumnKind.HexHash)]
    [InlineData("""[{"v":"a_0123456789abcdef0123456789abcdef"}]""", ColumnKind.HexHash)]
    [InlineData("""[{"v":["1","2"]},{"v":[]}]""", ColumnKind.StringArray)]
    [InlineData("""[{"v":[1,2,3]},{"v":[]}]""", ColumnKind.NumberArray)]
    [InlineData("""[{"v":1},{"v":"x"}]""", ColumnKind.RawJson)]
    [InlineData("""[{"v":["1","two",3]}]""", ColumnKind.RawJson)]
    public void Every_column_type_round_trips(string json, object kind)
    {
        ColumnTable table = Table(json);
        Assert.Equal((ColumnKind)kind, table.Kinds[table.IndexOf("v")]);
        AssertJson(json, Decode(Encode(json)));
    }

    [Fact]
    public void A_timestamp_keeps_microseconds_and_normalizes_the_zone()
    {
        string actual = Decode(Encode("""[{"t":"2024-01-01T05:06:07.123456Z"}]"""));
        AssertJson("""[{"t":"2024-01-01T05:06:07.123456+00:00"}]""", actual);

        DateTimeOffset expected = DateTimeOffset.Parse("2024-01-01T05:06:07.123456Z", System.Globalization.CultureInfo.InvariantCulture);
        DateTimeOffset written = DateTimeOffset.Parse(JsonNode.Parse(actual)![0]!["t"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected.UtcTicks, written.UtcTicks);
    }

    [Fact]
    public void An_unknown_key_becomes_a_column()
    {
        const string json = """[{"future_field":{"nested":1},"items":[{"x":1}]}]""";
        ColumnTable table = Table(json);
        Assert.True(table.IndexOf("future_field.nested") >= 0);
        Assert.Equal(ColumnKind.RawJson, table.Kinds[table.IndexOf("items")]);
        AssertJson(json, Decode(Encode(json)));
    }

    [Fact]
    public void Raw_json_is_kept_when_columns_are_larger()
    {
        const string json = """[{"a":1,"b":2}]""";
        byte[] blob = Encode(json);
        Assert.Equal(ColumnarJson.CodecRaw, blob[0]);
        AssertJson(json, Decode(blob));
    }

    [Fact]
    public void An_empty_array_round_trips()
    {
        byte[] blob = Encode("[]");
        Assert.Equal(ColumnarJson.CodecColumnar, blob[0]);
        AssertJson("[]", Decode(blob));
    }

    [Fact]
    public void Repeated_strings_use_the_dictionary_form()
    {
        StringBuilder text = new("[");
        for (int i = 0; i < 200; i++)
        {
            if (i > 0) text.Append(',');
            text.Append("{\"nick\":\"").Append(i % 2 == 0 ? "a-repeated-nickname-of-forty-characters-x" : "another-repeated-nickname-forty-chars-y").Append("\"}");
        }
        string json = text.Append(']').ToString();

        byte[] blob = Encode(json);
        // Dictionary: about 350 bytes. Inline strings: about 6,000.
        Assert.True(blob.Length < 1000, $"The blob was {blob.Length} bytes, so the strings were not put in a dictionary.");
        AssertJson(json, Decode(blob));
    }

    [Fact]
    public void A_long_string_and_many_roles_round_trip()
    {
        string nick = new('n', 5000);
        string roles = string.Join(',', Enumerable.Range(1, 100).Select(id => "\"" + (1000 + id) + "\""));
        string json = $"[{{\"nick\":\"{nick}\",\"roles\":[{roles}]}}]";
        AssertJson(json, Decode(Encode(json)));
    }

    [Fact]
    public void A_version_this_reader_does_not_know_is_refused()
    {
        byte[] blob = Encode("""[{"id":"1"},{"id":"2"}]""");
        Assert.Equal(ColumnarJson.CodecColumnar, blob[0]);
        byte[] unknown = (byte[])blob.Clone();
        unknown[1] = 99;

        Assert.False(ColumnarJson.TryDecode(unknown, out _));
        ArrayBufferWriter<byte> buffer = new();
        using Utf8JsonWriter writer = new(buffer);
        Assert.False(ColumnarJson.TryWriteJson(writer, unknown));
    }

    [Fact]
    public void Malformed_blobs_do_not_throw()
    {
        byte[] valid = Encode(Members);
        Assert.Equal(ColumnarJson.CodecColumnar, valid[0]);

        List<byte[]> broken = [Array.Empty<byte>(), [1], [1, 1], [1, 1, 0, 0, 0, 0], [1, 1, 0, 0, 0, 1, 1, 0, 1, 0, 200]];
        for (int length = 0; length < valid.Length; length++) broken.Add(valid[..length]);

        foreach (byte[] blob in broken)
        {
            Assert.False(ColumnarJson.TryDecode(blob, out _));
            ArrayBufferWriter<byte> buffer = new();
            using Utf8JsonWriter writer = new(buffer);
            Assert.False(ColumnarJson.TryWriteJson(writer, blob));
        }
    }

    [Fact]
    public void A_blob_asking_for_too_many_rows_is_refused()
    {
        // rows = 100_001, no columns: refused before any per-row array is allocated
        byte[] blob = [ColumnarJson.CodecColumnar, ColumnarJson.Version, 0xA1, 0x86, 0x01, 0x00, 0x00, 0x00];
        Assert.False(ColumnarJson.TryDecode(blob, out _));
    }

    [Fact]
    public void Encoding_is_deterministic()
    {
        byte[] first = Encode(Members);
        Assert.Equal(ColumnarJson.CodecColumnar, first[0]);
        Assert.True(ColumnarJson.TryDecode(first, out ColumnTable? table));
        byte[] second = ColumnarJson.Encode(table!);
        Assert.Equal(first, second);
    }

    [Fact]
    public void A_table_row_can_be_changed()
    {
        ColumnTable table = Table("""[{"id":"1","name":"a"},{"id":"2","name":"b"}]""");
        using JsonDocument change = JsonDocument.Parse("""{"id":"2","name":"c"}""");
        table.SetRow(1, change.RootElement);
        AssertJson("""[{"id":"1","name":"a"},{"id":"2","name":"c"}]""", Decode(ColumnarJson.Encode(table)));
    }

    [Fact]
    public void Changing_a_row_adds_a_key_or_clears_one()
    {
        ColumnTable table = Table("""[{"id":"1","name":"a"},{"id":"2","name":"b"}]""");

        using (JsonDocument withNick = JsonDocument.Parse("""{"id":"2","name":"b","nick":"bee"}"""))
            table.SetRow(1, withNick.RootElement);
        AssertJson("""[{"id":"1","name":"a"},{"id":"2","name":"b","nick":"bee"}]""", Decode(ColumnarJson.Encode(table)));

        using (JsonDocument withoutName = JsonDocument.Parse("""{"id":"1"}"""))
            table.SetRow(0, withoutName.RootElement);
        AssertJson("""[{"id":"1"},{"id":"2","name":"b","nick":"bee"}]""", Decode(ColumnarJson.Encode(table)));
    }

    [Fact]
    public void A_numeric_string_column_widens_to_a_string_column()
    {
        ColumnTable table = Table("""[{"id":"1"},{"id":"2"}]""");
        using JsonDocument change = JsonDocument.Parse("""{"id":"abc"}""");
        table.SetRow(0, change.RootElement);
        Assert.Equal(ColumnKind.String, table.Kinds[table.IndexOf("id")]);
        AssertJson("""[{"id":"abc"},{"id":"2"}]""", Decode(ColumnarJson.Encode(table)));
    }

    [Fact]
    public void A_column_that_changes_type_becomes_raw_json()
    {
        ColumnTable table = Table("""[{"v":1},{"v":2}]""");
        using JsonDocument change = JsonDocument.Parse("""{"v":true}""");
        table.SetRow(0, change.RootElement);
        Assert.Equal(ColumnKind.RawJson, table.Kinds[table.IndexOf("v")]);
        AssertJson("""[{"v":true},{"v":2}]""", Decode(ColumnarJson.Encode(table)));
    }

    [Fact]
    public void Rows_can_be_added_removed_and_split()
    {
        ColumnTable table = Table("""[{"id":"1"},{"id":"2"},{"id":"3"},{"id":"4"}]""");
        Assert.Equal(2, table.IndexOfNumeric("id", 3));
        Assert.Equal(-1, table.IndexOfNumeric("id", 9));

        using (JsonDocument added = JsonDocument.Parse("""{"id":"5","nick":"five"}"""))
            Assert.Equal(4, table.AddRow(added.RootElement));
        table.RemoveRow(1);
        AssertJson("""[{"id":"1"},{"id":"3"},{"id":"4"},{"id":"5","nick":"five"}]""", Decode(ColumnarJson.Encode(table)));

        ColumnTable half = table.TakeRows(1, 2);
        Assert.Equal(2, half.RowCount);
        AssertJson("""[{"id":"3"},{"id":"4"}]""", Decode(ColumnarJson.Encode(half)));
    }
}
