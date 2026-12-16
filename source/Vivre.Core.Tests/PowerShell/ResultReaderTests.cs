using System.Management.Automation;
using System.Text.Json;
using Vivre.Core.PowerShell;
using Xunit;

namespace Vivre.Core.Tests.PowerShell;

/// <summary>Pins the shared readers to the behaviour the eight private copies had, so a probe never changes a column.</summary>
public sealed class ResultReaderTests
{
    private static PSObject Row(params (string Name, object? Value)[] props)
    {
        var row = new PSObject();
        foreach ((string name, object? value) in props)
        {
            row.Properties.Add(new PSNoteProperty(name, value));
        }

        return row;
    }

    [Fact]
    public void Strings_read_blank_and_missing_as_null()
    {
        PSObject row = Row(("A", "x"), ("B", "  "), ("C", null), ("D", 42));
        Assert.Equal("x", PSObjectReader.GetString(row, "A"));
        Assert.Null(PSObjectReader.GetString(row, "B"));
        Assert.Null(PSObjectReader.GetString(row, "C"));
        Assert.Null(PSObjectReader.GetString(row, "Missing"));
        Assert.Equal("42", PSObjectReader.GetString(row, "D"));
    }

    [Fact]
    public void Booleans_require_a_real_bool()
    {
        PSObject row = Row(("T", true), ("F", false), ("S", "True"));
        Assert.True(PSObjectReader.GetBool(row, "T"));
        Assert.False(PSObjectReader.GetBool(row, "S"));
        Assert.Null(PSObjectReader.GetNullableBool(row, "S"));
        Assert.False(PSObjectReader.GetNullableBool(row, "F"));
        Assert.True(PSObjectReader.GetBoolOr(row, "Missing", fallback: true));
        Assert.False(PSObjectReader.GetBoolOr(row, "F", fallback: true));
    }

    [Fact]
    public void Numbers_convert_invariantly_and_failures_read_as_null()
    {
        PSObject row = Row(("I", 5), ("S", "7"), ("Bad", "seven"), ("Big", long.MaxValue), ("D", "1.5"), ("U", 3u));
        Assert.Equal(5, PSObjectReader.GetInt(row, "I"));
        Assert.Equal(7, PSObjectReader.GetInt(row, "S"));
        Assert.Equal(3, PSObjectReader.GetInt(row, "U"));
        Assert.Null(PSObjectReader.GetInt(row, "Bad"));
        Assert.Null(PSObjectReader.GetInt(row, "Big"));
        Assert.Equal(long.MaxValue, PSObjectReader.GetLong(row, "Big"));
        Assert.Equal(1.5, PSObjectReader.GetDouble(row, "D"));
        Assert.Null(PSObjectReader.GetDouble(row, "Missing"));
    }

    [Fact]
    public void Dates_require_a_real_DateTime()
    {
        var when = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        PSObject row = Row(("W", when), ("S", "2026-12-16"));
        Assert.Equal(when, PSObjectReader.GetDateTime(row, "W"));
        Assert.Null(PSObjectReader.GetDateTime(row, "S"));
    }

    [Fact]
    public void String_lists_flatten_single_values_and_arrays_and_skip_blanks()
    {
        PSObject row = Row(("One", "a"), ("Many", new object?[] { "a", " ", null, new PSObject("b") }), ("Wrapped", new PSObject(new[] { "c" })));
        Assert.Equal(["a"], PSObjectReader.GetStringList(row, "One"));
        Assert.Equal(["a", "b"], PSObjectReader.GetStringList(row, "Many"));
        Assert.Equal(["c"], PSObjectReader.GetStringList(row, "Wrapped"));
        Assert.Empty(PSObjectReader.GetStringList(row, "Missing"));
    }

    [Fact]
    public void Json_readers_require_the_right_kind()
    {
        JsonElement row = JsonDocument.Parse("""{"s":"x","n":5,"big":9999999999,"t":true,"f":false,"sb":"true"}""").RootElement;
        Assert.Equal("x", JsonElementReader.GetString(row, "s"));
        Assert.Null(JsonElementReader.GetString(row, "n"));
        Assert.Equal(5, JsonElementReader.GetInt(row, "n"));
        Assert.Null(JsonElementReader.GetInt(row, "big"));
        Assert.Null(JsonElementReader.GetInt(row, "s"));
        Assert.True(JsonElementReader.GetBool(row, "t"));
        Assert.False(JsonElementReader.GetBool(row, "f"));
        Assert.False(JsonElementReader.GetBool(row, "sb"));
        Assert.False(JsonElementReader.GetBoolOr(row, "f", fallback: true));
        Assert.True(JsonElementReader.GetBoolOr(row, "missing", fallback: true));
    }
}
