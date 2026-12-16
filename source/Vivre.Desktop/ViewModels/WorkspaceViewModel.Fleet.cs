using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Management.Automation;
using System.Text;
using System.Threading;
using System.Windows.Data;
using System.Windows.Threading;
using Vivre.Core.Columns;
using Vivre.Core.Computers;
using Vivre.Core.Configuration;
using Vivre.Core.Credentials;
using Vivre.Core.Deploy;
using Vivre.Core.Logging;
using Vivre.Core.Models;
using Vivre.Core.Net;
using Vivre.Core.PowerShell;
using Vivre.Core.Remoting;
using Vivre.Core.Sccm;
using Vivre.Core.Scripts;
using Vivre.Core.Software;
using Vivre.Core.Updates;
using Vivre.Core.Remediation;
using Vivre.Core.Threading;
using Vivre.Core.Vitals;
using Vivre.Core.Wug;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Vivre.Desktop.ViewModels;

// WorkspaceViewModel, split by job (2026-12-16 audit R10 step 1): fleet aggregates (status band, bottom bar, first-run hint).
// Same class (C# partial); the reboot-primitive lines stay in WorkspaceViewModel.cs, the gate-manifested file.
public partial class WorkspaceViewModel
{
    // --- fleet aggregates (Status band + bottom bar + first-run hint) ---------------------

    /// <summary>Compact per-state tally for the status band / bottom bar, e.g.
    /// "12 done · 3 installing · 2 reboot · 1 failed". Empty until a scan/install has touched a row.</summary>
    public string FleetSummary
    {
        get
        {
            int done = 0, working = 0, reboot = 0, failed = 0, available = 0, unverified = 0;
            foreach (Computer c in Computers)
            {
                switch (c.PatchState)
                {
                    case PatchState.Done: done++; break;
                    case PatchState.Scanning or PatchState.Downloading or PatchState.Installing or PatchState.Uninstalling: working++; break;
                    case PatchState.RebootPending: reboot++; break;
                    case PatchState.Error: failed++; break;
                    case PatchState.Available: available++; break;
                    case PatchState.Unverified: unverified++; break;
                }
            }

            var parts = new List<string>(5);
            if (working > 0) parts.Add($"{working} working");
            if (available > 0) parts.Add($"{available} available");
            if (reboot > 0) parts.Add($"{reboot} reboot");
            if (done > 0) parts.Add($"{done} done");
            if (unverified > 0) parts.Add($"{unverified} unverified");
            if (failed > 0) parts.Add($"{failed} failed");
            return parts.Count == 0 ? string.Empty : "Updates: " + string.Join(" · ", parts);
        }
    }

    /// <summary>Whether <see cref="FleetSummary"/> is non-empty (drives the bottom-bar separator dot).</summary>
    public bool HasFleetSummary => FleetSummary.Length > 0;

    /// <summary>Per-band vitality tally for the bottom bar, e.g.
    /// "Vitals: Healthy 40 · Warning 6 · Critical 2". Empty until a vitals sweep has scored a row.</summary>
    public string VitalsFleetSummary
    {
        get
        {
            int healthy = 0, warning = 0, critical = 0, offline = 0, unknown = 0;
            foreach (Computer c in Computers)
            {
                switch (c.VitalityBand)
                {
                    case VitalityBand.Healthy: healthy++; break;
                    case VitalityBand.Warning: warning++; break;
                    case VitalityBand.Critical: critical++; break;
                    case VitalityBand.Offline: offline++; break;
                    case VitalityBand.Unknown: unknown++; break;
                }
            }

            var parts = new List<string>(5);
            if (healthy > 0) parts.Add($"Healthy {healthy}");
            if (warning > 0) parts.Add($"Warning {warning}");
            if (critical > 0) parts.Add($"Critical {critical}");
            if (offline > 0) parts.Add($"Offline {offline}");
            if (unknown > 0) parts.Add($"Unknown {unknown}");
            return parts.Count == 0 ? string.Empty : "Vitals: " + string.Join(" · ", parts);
        }
    }

    /// <summary>Whether <see cref="VitalsFleetSummary"/> is non-empty (drives its bottom-bar separator).</summary>
    public bool HasVitalsFleetSummary => VitalsFleetSummary.Length > 0;

    /// <summary>True while any row is actively scanning/downloading/installing — drives the band's visibility.</summary>
    public bool IsPatchOperationActive =>
        Computers.Any(c => c.PatchState is PatchState.Scanning or PatchState.Downloading or PatchState.Installing or PatchState.Uninstalling);

    /// <summary>Overall progress (avg of the rows currently downloading/installing) for the band's bar; 0 when none.</summary>
    public int FleetProgress
    {
        get
        {
            int[] vals = [.. Computers
                .Where(c => c.PatchState is PatchState.Downloading or PatchState.Installing or PatchState.Uninstalling)
                .Select(c => c.UpdateProgress ?? 0)];
            return vals.Length == 0 ? 0 : (int)Math.Round(vals.Average());
        }
    }

    /// <summary>Shown in update mode until any row has been scanned (a real PatchState beyond Idle appeared).</summary>
    public bool ShowUpdateFirstRunHint =>
        IsUpdateMode && Computers.Count > 0 && Computers.All(c => c.PatchState == PatchState.Idle);

    /// <summary>Push the Source toggle's value into this tab's patch options.</summary>
    partial void OnSelectedSourceChanged(UpdateSource value)
    {
        _patchOptions.Source = value;
        OnPropertyChanged(nameof(UpdateSourceLabel));
        OnPropertyChanged(nameof(UpdateOptionsDescription));
    }

    /// <summary>Parse the Exclude box into this tab's patch options (split on comma/newline, trim, drop blanks).</summary>
    partial void OnExcludeTextChanged(string value)
    {
        _patchOptions.ExcludeNameContains =
            [.. (value ?? string.Empty)
                .Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        OnPropertyChanged(nameof(UpdateOptionsSummary));
        OnPropertyChanged(nameof(UpdateOptionsDescription));
    }

    /// <summary>Push the "Include drivers" checkbox into this tab's patch options.</summary>
    partial void OnIncludeDriversChanged(bool value)
    {
        _patchOptions.IncludeDrivers = value;
        OnPropertyChanged(nameof(UpdateOptionsSummary));
        OnPropertyChanged(nameof(UpdateOptionsDescription));
    }

    /// <summary>
    /// Push the side-panel scope toggle into this tab's patch options and restore each row's
    /// visible "Windows update message" / count from the per-scope cache (so the grid reflects
    /// whichever scope is active). The per-scope SelectableUpdate collections on
    /// <see cref="Computer"/> are NOT cleared — once a scope has been scanned, that data sticks
    /// across toggles and panel close/reopen until the user re-scans in that scope.
    /// </summary>
    partial void OnIsInstalledModeChanged(bool value)
    {
        _patchOptions.Scope = value ? UpdateScope.Installed : UpdateScope.Applicable;

        foreach (Computer c in Computers)
        {
            // Net rule: no terminal status — success (Done/RebootPending, which includes the 2016
            // Cleaned/Deferred terminals) or failure (Error, incl. the "Can't reach WU" Unreachable
            // state) — is ever blanked by a scope-toggle, and neither is an in-flight row (IsPatching).
            // Those rows carry operation detail (e.g. "Installed 3 updates", "Can't reach WU"),
            // NOT a scope-scoped scan result; the target scope's cached message is often null for them,
            // so swapping would silently blank the detail. Only a non-terminal scanned state (e.g.
            // Available) has a real cached message on both sides and should swap. The per-scope COUNTS
            // still track for every row regardless — only the message is preserved for terminal/in-flight rows.
            if (!ScopeToggleRule.PreservesMessageOnScopeToggle(c.PatchState, c.IsPatching))
            {
                c.UpdateMessage = value ? c.InstalledMessage : c.ApplicableMessage;
            }

            c.UpdatesAvailable = value ? c.InstalledCount : c.ApplicableCount;
        }

        // The active checklist collection changed (Applicable ↔ Installed) — re-track it for the
        // Install/Uninstall enable-state.
        RetrackChecklist();
    }

    /// <summary>
    /// When the tab flips into Windows Update (Patching) mode, kick an immediate monitor pass so the
    /// Pending Reboot column populates straight away instead of waiting for the next 20 s tick.
    /// </summary>
    partial void OnIsUpdateModeChanged(bool value)
    {
        // The first-run hint + fleet band are update-mode-only — refresh their visibility on the flip.
        OnPropertyChanged(nameof(ShowUpdateFirstRunHint));
        OnPropertyChanged(nameof(IsPatchOperationActive));

        // Entering Health (machine mode): the patch-only filters have no chip in the Health bar to clear
        // them, so don't leave the grid silently filtered — fall back to All. (Distinct trigger from the
        // Server2016 orphan-reset that fires when 2016 boxes leave a tab; both converge on ActiveFilter=All.)
        if (!value && ActiveFilter is RowFilter.UpdatesAvailable or RowFilter.Server2016)
        {
            ActiveFilter = RowFilter.All;
        }

        if (value && IsMonitoring && _monitorCts is { } cts && Computers.Count > 0)
        {
            MonitorRowsAsync([.. Computers], cts.Token).Forget(_activity, "Monitoring");
        }
    }

    /// <summary>Starts/stops the continuous monitor loop when <see cref="IsMonitoring"/> flips.</summary>
    partial void OnIsMonitoringChanged(bool value)
    {
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = null;

        if (value)
        {
            var cts = new CancellationTokenSource();
            _monitorCts = cts;
            MonitorLoopAsync(cts.Token).Forget(_activity, "Monitoring loop");
        }
    }

    /// <summary>The shared activity log (also handed to the Run Script window).</summary>
    public IActivityLog Activity => _activity;

    /// <summary>The shared script library — backs the cascading "Run script" menu and the Run Script window.</summary>
    public IScriptLibrary ScriptLibrary => _scripts;
    public Vivre.Core.Operations.HostOperationCoordinator Operations { get; }

    /// <summary>The shared routing PowerShell host — also handed to the Run Script window so script runs go
    /// through the same Kerberos→SMB transport cache (fast-fail + WinRM-healthy recording) as every other op.</summary>
    public IPowerShellHost PowerShell => _powerShell;

    /// <summary>PowerShell credential for remote ops, or null to use the current Windows login.</summary>
    private PSCredential? CurrentPsCredential() => _credentials.Current?.ToPowerShellCredential();

    public bool IsClosed => _disposed;

    private int _activeMonitorPasses;

    public bool HasActiveFleetWork => _activeMonitorPasses > 0 || IsBusy || _activeCts.Count > 0 || AnyRowWorking() || Computers.Any(c => c.IsPatching);

    public bool NeedsExitWarning => HasActiveFleetWork || (IsMonitoring && Computers.Count > 0)
        || Computers.Any(c => c.ScheduledNextRun is not null);

    /// <summary>Reconciles membership, retaining surviving rows and their operational state.</summary>
    public void SetComputers(IEnumerable<string> names)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string[] wanted = names.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var keep = new HashSet<string>(wanted, StringComparer.OrdinalIgnoreCase);
        Computer[] removed = Computers.Where(c => !keep.Contains(c.Name)).ToArray();
        if (removed.Length > 0 && HasActiveFleetWork)
            throw new InvalidOperationException("This tab has active operations. Wait for them to finish, or use Stop and wait for cancellation before removing machines.");
        if (removed.Length == Computers.Count && removed.Length > 0)
        {
            foreach (Computer row in removed) ForgetHostState(row.Name);
            SelectedComputers.Clear();
            FocusedComputer = null;
            Computers.Clear(); // One Reset for a full clear; no retained rows to preserve.
        }
        else
        {
            foreach (Computer row in removed)
            {
                ForgetHostState(row.Name);
                SelectedComputers.Remove(row);
                Computers.Remove(row);
            }
        }
        if (FocusedComputer is { } focused && !Computers.Contains(focused)) FocusedComputer = null;
        AddComputers(wanted);
        // Move existing objects rather than rebuilding them when the requested order changes.
        var rowsByName = Computers.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < wanted.Length; i++)
        {
            Computer row = rowsByName[wanted[i]];
            if (!ReferenceEquals(Computers[i], row)) Computers.Move(Computers.IndexOf(row), i);
        }
    }

    /// <summary>Appends machines to the grid, skipping blanks and ones already present.</summary>
    public void AddComputers(IEnumerable<string> names, bool autoCheck = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var existing = new HashSet<string>(Computers.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
        var added = new List<Computer>();
        // Load settings once before the loop — StagedHosts is the persisted set of host names the
        // operator has flagged for the DISM lane; seed each new row's flag from it now.
        HashSet<string> stagedHosts = _shared.Load().StagedHosts;
        foreach (string name in names.Select(n => n.Trim()).Where(n => n.Length > 0))
        {
            if (existing.Add(name))
            {
                var computer = new Computer(name) { LastStatus = "Not checked" };
                computer.RequiresStagedPatching = StagedHostMatching.IsStaged(stagedHosts, name);
                Computers.Add(computer);
                added.Add(computer);
            }
        }

        if (added.Count == 0)
        {
            return;
        }

        // Check newly-added rows right away rather than waiting for the next monitor tick.
        if (IsMonitoring && _monitorCts is { } cts)
        {
            MonitorRowsAsync(added, cts.Token).Forget(_activity, "Monitoring");
        }

        // "Live by default": run the FULL Check Vitals pass on the new rows — exactly what the Check
        // Vitals button does (SCCM client health, the health dots, AND the 0-100 vitals score) — so the
        // grid's data is just there on load. Unless turned off (Settings ▸ Auto-check on load). Scoped to
        // the rows just loaded; the manual button stays for re-checks.
        if (autoCheck && AutoCheckOnLoadEnabled())
        {
            // Defer the auto-check kickoff to AFTER the just-added rows render. Kicking it inline runs the
            // sweep's synchronous prologue (a "Checking…" write per row + the first ping batch) on the UI
            // thread before the grid can paint, and on a cold process the first remote call's continuation pays
            // a one-time PowerShell SDK warm-up there too — starving the shell's first paint for several seconds.
            // At Background priority (below Render/Input/Loaded) the loaded rows lay out and paint first, then
            // vitals begin a render cycle later. Auto-check still runs on load — only its START moves later; the
            // heavy remote work (runspace open / invoke) is already off the UI thread. Capture the exact rows
            // just added so the deferred sweep's scope is unchanged, and run inline when there's no dispatcher
            // (e.g. tests) so behaviour is preserved there.
            IReadOnlyList<Computer> toSweep = added;
            void KickAutoCheck()
            {
                // Vitals registers rows in the held-rows registry (preventing conflicting ops); the custom-column
                // fill runs passively (no registration) so it never blocks and is never blocked by the sweep.
                RunSweepAsync(toSweep, CheckHealthAndVitalsRowAsync, "Checking vitals").Forget(_activity, "Auto-check");
                RunCustomColumnsSelectedAsync(toSweep).Forget(_activity, "Custom columns");
            }

            Dispatcher? dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                KickAutoCheck();
            }
            else
            {
                _ = dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (Action)KickAutoCheck);
            }

            // Reap any orphaned Vivre_Reboot_* services on the just-loaded hosts — leftovers of the
            // SMB/SCM reboot fallback's best-effort delete losing the race with the reboot. Inside the
            // auto-check gate deliberately: it is the app's "may Vivre reach out to every box on load?"
            // consent switch. ApplicationIdle (below the vitals Background kickoff): the reaper has zero
            // first-paint value and must not compete with the vitals burst. ReapAsync owns all its
            // faults (never throws) and dedups per session, so tab churn never re-sweeps.
            string[] toReap = [.. added.Select(c => c.Name)];
            if (dispatcher is null)
            {
                _reaper.ReapAsync(toReap).Forget(_activity, "Orphan reboot-service cleanup");
            }
            else
            {
                _ = dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                    (Action)(() => _reaper.ReapAsync(toReap).Forget(_activity, "Orphan reboot-service cleanup")));
            }
        }
    }

    // Reads the persisted "auto-check on load" flag (default on). Read at load time so a runtime toggle
    // in Settings takes effect on the next list load without restarting.
    private bool AutoCheckOnLoadEnabled()
    {
        try
        {
            return _appSettings.Load().AutoCheckOnLoad;
        }
        catch (Exception ex)
        {
            _activity.Warn(null, $"Couldn't read the auto-check-on-load setting — defaulting to on. {ex.Message}");
            return true;
        }
    }
}
