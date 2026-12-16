using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;

namespace Vivre.Core.Remoting;

/// <summary>
/// Shared <c>StdRegProv</c> (remote registry over DCOM/CIM) helpers. StdRegProv reports failures through a
/// Win32 <c>ReturnValue</c>, not an exception: 0 = success, 2 = ERROR_FILE_NOT_FOUND, 5 = access denied, and
/// so on. Only 0 and 2 are settled answers; every other code is "unknown" and must never read as "absent".
/// </summary>
public static class StdRegProvReader
{
    /// <summary>HKEY_LOCAL_MACHINE hive constant for StdRegProv calls.</summary>
    public const uint HklmHive = 0x80000002;

    /// <summary>Invokes <c>StdRegProv.EnumKey</c> on <paramref name="subKey"/> under HKLM and returns its raw
    /// <c>ReturnValue</c>, or <see langword="null"/> when the ReturnValue is missing or unconvertible.
    /// Only reads; callers apply the meaning (see <see cref="KeyPresence"/>).</summary>
    public static uint? EnumKeyReturnValue(CimSession session, CimOperationOptions cimOptions, string subKey)
    {
        ArgumentNullException.ThrowIfNull(session);
        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", HklmHive, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", subKey, CimType.String, CimFlags.In),
        };

        using CimMethodResult result = session.InvokeMethod(
            @"root\cimv2", "StdRegProv", "EnumKey", inParams, cimOptions);

        object? rv = result.ReturnValue?.Value;
        if (rv is null)
        {
            return null;
        }

        try
        {
            return Convert.ToUInt32(rv, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            // An unconvertible ReturnValue is "unknown" — never mistaken for 0 (present) or 2 (absent).
            return null;
        }
    }

    /// <summary>Three-way key presence from an EnumKey ReturnValue: 0 → present (true), 2 → absent (false),
    /// anything else — access denied (5), other errors, or no value — → unknown (null).</summary>
    public static bool? KeyPresence(uint? enumKeyReturnValue) => enumKeyReturnValue switch
    {
        0 => true,
        2 => false,
        _ => null,
    };
}
