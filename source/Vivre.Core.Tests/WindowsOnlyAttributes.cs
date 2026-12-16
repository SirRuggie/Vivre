using Xunit;

namespace Vivre.Core.Tests;

/// <summary>
/// A <see cref="FactAttribute"/> that runs only on Windows. These tests need Windows PowerShell 5.1,
/// cmd.exe, NTFS ACLs/locking, DPAPI, MI/DCOM or Windows path semantics. Off Windows they report as
/// SKIPPED with this reason instead of failing (noise) or silently passing without asserting (a false
/// green). On Windows they run exactly as a plain [Fact].
/// </summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = WindowsOnly.Reason;
        }
    }
}

/// <summary>The <see cref="TheoryAttribute"/> counterpart of <see cref="WindowsFactAttribute"/>.</summary>
public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = WindowsOnly.Reason;
        }
    }
}

internal static class WindowsOnly
{
    public const string Reason =
        "Requires Windows (Windows PowerShell 5.1, cmd.exe, NTFS ACL/locking, DPAPI, MI/DCOM or Windows path semantics).";
}
