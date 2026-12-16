using System.Collections;
using System.Globalization;
using System.Management.Automation;

namespace Vivre.Core.PowerShell;

/// <summary>
/// The one set of typed readers for properties on script output rows. Every probe and lane reads its
/// <see cref="PSObject"/> rows through these (import with <c>using static</c>) instead of keeping a private copy.
/// Contract: a missing property, a value of the wrong type, or a failed numeric conversion reads as "absent"
/// (null / false / the fallback) — never an exception. Blank strings read as null.
/// </summary>
public static class PSObjectReader
{
    /// <summary>The raw property value, or null when the property is missing.</summary>
    public static object? Value(PSObject row, string name) => row.Properties[name]?.Value;

    /// <summary>The value as text; null when missing, null, empty or whitespace.</summary>
    public static string? GetString(PSObject row, string name)
    {
        string? text = Value(row, name)?.ToString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>True only when the property is a real boolean true.</summary>
    public static bool GetBool(PSObject row, string name) => Value(row, name) is bool b && b;

    /// <summary>The boolean, or null when missing or not a boolean.</summary>
    public static bool? GetNullableBool(PSObject row, string name) => Value(row, name) is bool b ? b : null;

    /// <summary>The boolean, or <paramref name="fallback"/> when missing or not a boolean (rows that pre-date a field).</summary>
    public static bool GetBoolOr(PSObject row, string name, bool fallback) => Value(row, name) is bool b ? b : fallback;

    /// <summary>The DateTime, or null when missing or not a DateTime.</summary>
    public static DateTime? GetDateTime(PSObject row, string name) => Value(row, name) is DateTime dt ? dt : null;

    /// <summary>The value as an int (invariant culture), or null when missing or not convertible.</summary>
    public static int? GetInt(PSObject row, string name) => Value(row, name) switch
    {
        null => null,
        int i => i,
        IConvertible c => Convert(() => c.ToInt32(CultureInfo.InvariantCulture)),
        _ => null,
    };

    /// <summary>The value as a long (invariant culture), or null when missing or not convertible.</summary>
    public static long? GetLong(PSObject row, string name) => Value(row, name) switch
    {
        null => null,
        long l => l,
        IConvertible c => Convert(() => c.ToInt64(CultureInfo.InvariantCulture)),
        _ => null,
    };

    /// <summary>The value as a double (invariant culture), or null when missing or not convertible.</summary>
    public static double? GetDouble(PSObject row, string name) => Value(row, name) switch
    {
        null => null,
        double d => d,
        IConvertible c => Convert(() => c.ToDouble(CultureInfo.InvariantCulture)),
        _ => null,
    };

    /// <summary>Reads a property that may be a single value or a (possibly single-element) array of
    /// strings, returning a flat string list. Tolerates the way PowerShell collapses one-item arrays.</summary>
    public static IReadOnlyList<string> GetStringList(PSObject row, string name)
    {
        object? value = Value(row, name);

        // Over PowerShell remoting, an array property comes back wrapped in a PSObject whose
        // BaseObject is the real collection — unwrap it, or the IEnumerable check below misses it
        // (locally the value is already the bare array). This is what makes the names list populate
        // for remote hosts, not just the count.
        if (value is PSObject wrapper)
        {
            value = wrapper.BaseObject;
        }

        if (value is null)
        {
            return [];
        }

        var list = new List<string>();
        if (value is string s)
        {
            if (!string.IsNullOrWhiteSpace(s))
            {
                list.Add(s);
            }
        }
        else if (value is IEnumerable seq)
        {
            foreach (object? element in seq)
            {
                string? text = (element is PSObject pso ? pso.BaseObject : element)?.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    list.Add(text);
                }
            }
        }

        return list;
    }

    /// <summary>Enumerates a property as a sequence of <see cref="PSObject"/>s (each array element
    /// wrapped), tolerating a single non-array value or a collapsed one-element array.</summary>
    public static IEnumerable<PSObject> EnumerateObjects(PSObject row, string name)
    {
        object? value = Value(row, name);

        // Remoting wraps an array property in a PSObject whose BaseObject is the real collection.
        // Unwrap it so the IEnumerable case below iterates the elements instead of treating the whole
        // wrapper as one item (which is why remote Drives/Events came back empty while counts didn't).
        if (value is PSObject wrapper && wrapper.BaseObject is IEnumerable and not string)
        {
            value = wrapper.BaseObject;
        }

        switch (value)
        {
            case null:
                yield break;
            case PSObject single when single.BaseObject is not IEnumerable or string:
                yield return single;
                break;
            case IEnumerable seq when value is not string:
                foreach (object? element in seq)
                {
                    if (element is not null)
                    {
                        yield return element as PSObject ?? new PSObject(element);
                    }
                }

                break;
            default:
                yield return new PSObject(value);
                break;
        }
    }

    private static T? Convert<T>(Func<T> convert) where T : struct
    {
        try
        {
            return convert();
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }
}
