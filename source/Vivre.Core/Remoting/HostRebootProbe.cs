using System.Management.Automation;
using Vivre.Core.PowerShell;

namespace Vivre.Core.Remoting;

/// <summary>
/// Aggregates the reliable pending-reboot markers (CBS, Windows Update Auto Update, a pending
/// computer rename, and the SCCM client when installed) into a single small PowerShell run over
/// WinRM. <c>PendingFileRenameOperations</c> is deliberately excluded — it over-reports on
/// long-uptime servers (benign AV/installer file ops). Mirrors the dispatch pattern of
/// <c>ConfigMgrClient</c>: same <see cref="IPowerShellHost"/>, local-or-remote based on the host.
/// </summary>
public sealed class HostRebootProbe : IHostRebootProbe
{
    private readonly IPowerShellHost _powerShell;

    public HostRebootProbe(IPowerShellHost powerShell) => _powerShell = powerShell;

    public async Task<bool?> IsRebootPendingAsync(
        string host,
        PSCredential? credential = null,
        CancellationToken cancellationToken = default,
        bool background = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);

        PSExecutionResult result = await _powerShell
            .RunOnHostAsync(host, Script, credential, cancellationToken, background).ConfigureAwait(false);

        if (result.Output.Count == 0)
        {
            return null;
        }

        object? value = result.Output[0].Properties["RebootPending"]?.Value;
        return value is bool b ? b : null;
    }


    // Raw string with {{ }} interpolation: the shared OS signals, then the ConfigMgr client's own answer.
    private const string Script = $$"""
        $ErrorActionPreference = 'SilentlyContinue'
        {{PendingRebootSignals.Fragment}}
        $pending = $osRebootPending

        if (-not $pending) {
            try {
                $util = Get-CimInstance -Namespace 'ROOT\ccm\ClientSDK' -ClassName CCM_ClientUtilities -ErrorAction Stop
                $r = Invoke-CimMethod -InputObject $util -MethodName DetermineIfRebootPending -ErrorAction Stop
                if ($r -and ($r.RebootPending -or $r.IsHardRebootPending)) { $pending = $true }
            } catch { }
        }

        [PSCustomObject]@{ RebootPending = [bool]$pending }
        """;
}
