namespace Vivre.Core.Remoting;

/// <summary>
/// The one definition of Vivre's OS-level "reboot pending" signals, as a PowerShell fragment the monitor's reboot
/// probe, the Health check and Vitals all embed, so the grid's reboot column can't disagree between them.
/// <para>Sets <c>$osRebootPending</c> from: the CBS RebootPending key, the Windows Update RebootRequired key, and a
/// pending computer rename (ActiveComputerName differs from ComputerName). Each caller adds the ConfigMgr client's
/// own signals on top. <c>PendingFileRenameOperations</c> is deliberately excluded: benign AV/installer file ops
/// fill it on long-uptime servers, so it massively over-reports.</para>
/// <para>Read-only. Nothing here reboots; the reboot primitives live only in the gate-manifested files.</para>
/// </summary>
public static class PendingRebootSignals
{
    /// <summary>PowerShell that defines <c>$osRebootPending</c> (bool). Never throws; an unreadable rename key
    /// counts as "no rename pending".</summary>
    public const string Fragment = """
        $rpCbs = Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending'
        $rpWu  = Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired'
        $rpRename = $false
        try {
            $rpActive = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ActiveComputerName' -Name ComputerName -ErrorAction Stop).ComputerName
            $rpNext   = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName' -Name ComputerName -ErrorAction Stop).ComputerName
            $rpRename = [bool]($rpActive -and $rpNext -and ($rpActive -ne $rpNext))
        } catch { }
        $osRebootPending = [bool]($rpCbs -or $rpWu -or $rpRename)
        """;
}
