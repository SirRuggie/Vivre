using System.Text.Json;

namespace Vivre.Core.PowerShell;

/// <summary>
/// The one set of typed readers for properties on JSON rows (agent status and scan results). Import with
/// <c>using static</c>. A missing property or a value of the wrong JSON kind reads as absent, never an exception.
/// </summary>
public static class JsonElementReader
{
    /// <summary>The string, or null when missing or not a JSON string.</summary>
    public static string? GetString(JsonElement row, string name) =>
        row.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    /// <summary>True only when the property is JSON <c>true</c>.</summary>
    public static bool GetBool(JsonElement row, string name) =>
        row.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.True;

    /// <summary>The boolean, or <paramref name="fallback"/> when missing or not a JSON boolean.</summary>
    public static bool GetBoolOr(JsonElement row, string name, bool fallback) =>
        row.TryGetProperty(name, out JsonElement el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;

    /// <summary>The number as an int, or null when missing, not a number, or out of range.</summary>
    public static int? GetInt(JsonElement row, string name) =>
        row.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int n)
            ? n
            : null;
}
