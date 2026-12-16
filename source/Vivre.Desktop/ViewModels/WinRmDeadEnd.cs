using Vivre.Core.PowerShell;

namespace Vivre.Desktop.ViewModels;

internal static class WinRmDeadEnd
{
    // Appended ONLY on a Kerberos rejection — the durable, cached state where the software check's
    // DCOM fallback is guaranteed to have a working channel. Describes the MECHANISM, not liveness
    // (a cached rejection can fire without contacting the box).
    public const string SoftwareRedirect =
        " For installed software, use right-click ▸ Software ▸ Check software… — it reads"
        + " over the DCOM backup channel, so it works on Kerberos-broken boxes like this.";

    /// <summary>
    /// The row error and Activity line for an action that can't run because WinRM is broken on the box
    /// (Kerberos/SPN or the service is down). Adds <see cref="SoftwareRedirect"/> only on a Kerberos rejection.
    /// </summary>
    /// <param name="rowAction">How the row error names the action, e.g. "the health check".</param>
    /// <param name="logAction">How the Activity line names it, e.g. "Health check".</param>
    public static (string RowError, string LogLine) Describe(string rowAction, string logAction, Exception ex)
    {
        string hint = ex is KerberosWrongPrincipalException ? SoftwareRedirect : string.Empty;
        return ($"WinRM is broken on this box, so {rowAction} can't run remotely here." + hint,
                $"{logAction} skipped — WinRM unavailable on this box.{hint}");
    }
}
