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

// WorkspaceViewModel, split by job (2026-12-16 audit R10 step 1): Server 2016 CU lane, staged-patching decision and the reboot & verify wave.
// Same class (C# partial); the reboot-primitive lines stay in WorkspaceViewModel.cs, the gate-manifested file.
public partial class WorkspaceViewModel
{
    // --- Server 2016 full-package CU lane (the self-populating 2016 panel + "Install all" routing) ---

    /// <summary>This cycle's Server 2016 CU, e.g. "KB5094122 / 9234" — shown in the 2016 panel, set in
    /// Settings. The lane stages this KB and Verify checks the box reaches this UBR.</summary>
    public string MonthlyCuDisplay => _shared.Load().MonthlyCu?.Display ?? "(set in Settings)";

    /// <summary>The folder the operator drops the monthly CU <c>.msu</c> into (read-only display for the panel).</summary>
    public string LcuPackagesFolder => _shared.Load().LcuPackagesFolder;

    /// <summary>How many confirmed Server 2016 boxes are in this tab — drives the panel's count + visibility.
    /// Unread boxes (no OS build yet) don't count until a vitals check classifies them.</summary>
    public int Server2016Count => Computers.Count(c => LcuRouting.Is2016(c.OsBuild));

    /// <summary>True when this tab has at least one confirmed 2016 box (the panel/buttons are meaningful).</summary>
    public bool HasServer2016 => Server2016Count > 0;

    /// <summary>True when at least one 2016 box in this tab is flagged for staged patching — drives the grid's
    /// "Staged" pill column visibility (the whole column hides when nothing is flagged).</summary>
    public bool HasStagedServer2016 => StagePreconditions.HasAnyStageTarget(Computers);

    /// <summary>The rows the panel's Stage / Verify act on: the selected FLAGGED 2016 rows, or every
    /// flagged 2016 row when none are selected. A non-flagged 2016 box patches via Windows Update, so the DISM
    /// staging lane never touches it; non-2016 selections are ignored. (Clean up is decoupled from staged-state
    /// — see <see cref="Clean2016Targets"/>.)</summary>
    private IReadOnlyList<Computer> Server2016Targets() =>
        StagePreconditions.SelectTargets(SelectedComputers, Computers);

    /// <summary>Rows that need a reboot — the same rows that offer the right-click Reboot &amp; verify item
    /// (<see cref="RebootVerifyMenu.RebootNeeded"/>). Drives the Patching banner shown in every filter, so the
    /// next step after an install is visible without the right-click menu.</summary>
    public int RebootNeededCount => Computers.Count(c => RebootVerifyMenu.ShouldOfferRebootVerify(c, isUpdateMode: true));

    public bool HasRebootNeeded => RebootNeededCount > 0;

    /// <summary>e.g. "5 machines need a reboot (2 are CU lane)." — CU lane = <see cref="StagePreconditions.IsAwaitingCuReboot"/>.</summary>
    public string RebootNeededText =>
        RebootVerifyMenu.BannerText(RebootNeededCount, Computers.Count(StagePreconditions.IsAwaitingCuReboot));

    private bool? _cuConfigured;

    /// <summary>This month's KB and target build are saved (read once, refreshed when the 2016 bar opens).</summary>
    private bool CuConfigured => _cuConfigured ??= ReadCuConfigured();

    private bool ReadCuConfigured()
    {
        MonthlyCu? cu = _shared.Load().MonthlyCu;
        return cu is not null && !string.IsNullOrWhiteSpace(cu.Kb) && cu.TargetUbr > 0;
    }

    private void RefreshCuSettingsSnapshot()
    {
        _cuConfigured = ReadCuConfigured();
        OnPropertyChanged(nameof(MonthlyCuDisplay));
        OnPropertyChanged(nameof(LcuPackagesFolder));
        OnPropertyChanged(nameof(CuLane));
    }

    /// <summary>2016 bar step tracker. The view binds <c>CuLane.Summary</c> and <c>CuLane.NextStep</c>, so one change
    /// notification walks the fleet once instead of once per text line. Display only.</summary>
    public CuLaneProgress CuLane => CuLaneProgress.From(CuConfigured, Computers);

    /// <summary>The rows the banner's "Select them" selects. Selection only — never a reboot.</summary>
    public IReadOnlyList<Computer> RebootNeededRows() => RebootVerifyMenu.RebootNeeded(Computers);

    public string CuTargetSummary =>
        $"Install CU / Verify: {Server2016Targets().Count} {(SelectedComputers.Count > 0 ? "selected" : "in tab")}";

    /// <summary>The rows the panel's Clean up acts on: selection-driven and independent of staged-state — the
    /// selected 2016 boxes, or every 2016 box in the tab when none are selected. DISM component cleanup is
    /// self-contained and reboot-free, so it runs on ANY 2016 box (flagged or not) to reclaim WinSxS space and
    /// speed up normal Windows Update. Non-2016 selections are excluded. See <see cref="ComponentCleanupTargets"/>.</summary>
    private IReadOnlyList<Computer> Clean2016Targets() => ComponentCleanupTargets.Select(SelectedComputers, Computers);

    /// <summary>The 2016 Stage targets not yet scanned this session — the View blocks Stage and lists these
    /// until they're scanned. (A post-reboot rescan sets LastScannedApplicable and satisfies this gate.)</summary>
    public IReadOnlyList<string> UnscannedStageTargets() => StagePreconditions.UnscannedThisSession(Server2016Targets());

    // --- Staged-patching decision (the "Server 2016 staged update required" dialog) ---

    /// <summary>Public accessor for the panel's Stage / Verify target set (flagged 2016 boxes), so the
    /// View's stage workflow can scope to exactly the boxes the panel buttons act on.</summary>
    public IReadOnlyList<Computer> Server2016ActionTargets() => Server2016Targets();

    /// <summary>Box-scoped variant of <see cref="UnscannedStageTargets"/>: the given Stage targets not yet scanned
    /// this session. Used by the decision dialog's "Stage CU first" branch (which acts on a specific set).</summary>
    public IReadOnlyList<string> UnscannedStageTargetsFor(IReadOnlyList<Computer> boxes) =>
        StagePreconditions.UnscannedThisSession(boxes);

    /// <summary>The staged-patching decision plan for an Install / Install-all target set: which flagged 2016 boxes
    /// still need their CU staged (the dialog set) versus which proceed via the normal install, plus any
    /// Settings-vs-scan CU KB mismatches. Pure — no host is contacted.</summary>
    public StagedInstallPlan PlanStagedInstall(IReadOnlyList<Computer> targets) =>
        StagedInstallPlanner.Plan(targets, _shared.Load().MonthlyCu?.Kb);

    /// <summary>Stage this month's CU on the given flagged 2016 boxes (decision dialog "Stage CU first"). Same
    /// per-host stage as the panel button, scoped to a specific set.</summary>
    /// <remarks>INFINITE per-host timeout, like Install/Uninstall/Clean up. The 3-hour
    /// <see cref="PatchOptions.PerHostTimeout"/> clock also counted the CU transfer queue and copy, and when it
    /// fired it stopped the agent mid-DISM and deleted the package, leaving the box's outcome unknown. Dead or
    /// hung agents are still caught by the SMB lane's startup grace, service-exit check and silence watchdog
    /// (<see cref="PatchOptions.NoResponseTimeout"/>; the agent heartbeats every 10s). Stop still cancels.</remarks>
    public Task StageLcuForAsync(IReadOnlyList<Computer> boxes)
    {
        // One settings snapshot per wave: every box stages the same CU from the same folder.
        SharedSettings settings = _shared.Load();
        return RunPatchSweepAsync(boxes, (c, ct) => StageLcuRowAsync(c, settings, null, ct), "Install CU", CurrentInstallThrottle(),
            System.Threading.Timeout.InfiniteTimeSpan);
    }

    /// <summary>Install only the NON-cumulative updates on the given flagged 2016 boxes via WUA (decision dialog
    /// "Install minor updates only"). <see cref="InstallRowAsync"/> excludes the OS CU per row, so the broken
    /// Express-delta CU is never pushed through WUA; a box with no scan — or whose only pending update IS the CU —
    /// is skipped with a per-row note.</summary>
    public Task InstallMinorOnlyAsync(IReadOnlyList<Computer> boxes, bool allowPendingRebootInstall = false)
    {
        string? monthlyCuKb = _shared.Load().MonthlyCu?.Kb;
        return RunPatchSweepAsync(boxes,
            (c, ct) => InstallRowAsync(c, ct, null, minorOnly: true,
                allowPendingRebootInstall: allowPendingRebootInstall, monthlyCuKb: monthlyCuKb), "Install",
            perHostTimeout: System.Threading.Timeout.InfiniteTimeSpan);
    }

    /// <summary>Pre-dialog "already current this cycle" check for the staged-update decision. For each flagged
    /// 2016 box not yet staged/verified, read its UBR over the SAME path the pre-stage check uses
    /// (<see cref="IPatchService.VerifyLcuAsync"/> → DcomLcuBuildReader) and, when it's already at this month's
    /// target UBR, mark it verified-this-session (and log the skip to the activity log) so the planner drops it from
    /// the dialog and it installs its minor updates via WUA like a non-flagged box; the follow-on install stamps the
    /// prominent "Windows update message" column with the real outcome. FAIL-OPEN: a null/unreadable UBR
    /// (Unreachable), a WrongBuild, or any error leaves the box in the dialog set — never skip a box we couldn't
    /// confirm. Reads run concurrently bounded by the shared remote-read throttle; the reader self-times-out (8s)
    /// so a dead box can't hang the prompt.</summary>
    public async Task ResolveAlreadyCurrentAsync(IReadOnlyList<Computer> flaggedBoxes, CancellationToken token = default)
    {
        if (flaggedBoxes.Count == 0)
        {
            return;
        }

        // Visible feedback for the seconds this build read takes before the CU dialog appears (it reads over DCOM).
        CuPrecheckCount = flaggedBoxes.Count(b => !b.LcuVerifiedThisSession);
        try
        {
            await ResolveAlreadyCurrentCoreAsync(flaggedBoxes, token);
        }
        finally
        {
            CuPrecheckCount = 0;
        }
    }

    private int _cuPrecheckCount;

    /// <summary>CU lane machines whose build is being read before the Install CU decision dialog; 0 when idle.</summary>
    public int CuPrecheckCount
    {
        get => _cuPrecheckCount;
        private set
        {
            if (_cuPrecheckCount == value) return;
            _cuPrecheckCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCuPrecheckRunning));
            OnPropertyChanged(nameof(CuPrecheckText));
        }
    }

    public bool IsCuPrecheckRunning => _cuPrecheckCount > 0;

    public string CuPrecheckText => _cuPrecheckCount == 1
        ? "Checking the build on 1 CU lane machine before the Server 2016 CU dialog opens…"
        : $"Checking the build on {_cuPrecheckCount} CU lane machines before the Server 2016 CU dialog opens…";

    private bool _installDecisionActive;

    /// <summary>One Install decision (build check + CU dialog) at a time per tab: an extra Install click while one
    /// is being prepared is ignored, so repeated clicks during the build read can't open duplicate dialogs.</summary>
    public bool TryBeginInstallDecision()
    {
        if (_installDecisionActive)
        {
            _activity.Info(null, "Install is still preparing the Server 2016 CU dialog — the extra click was ignored.");
            return false;
        }

        _installDecisionActive = true;
        return true;
    }

    public void EndInstallDecision() => _installDecisionActive = false;

    private async Task ResolveAlreadyCurrentCoreAsync(IReadOnlyList<Computer> flaggedBoxes, CancellationToken token)
    {

        int targetUbr = _shared.Load().MonthlyCu?.TargetUbr ?? 0;
        var outcomes = new ConcurrentDictionary<string, LcuVerifyOutcome>(StringComparer.OrdinalIgnoreCase);

        async Task ReadOneAsync(Computer box)
        {
            await _remoteSweepThrottle.Active.WaitAsync(token);
            try
            {
                LcuVerifyResult result = await _patch.VerifyLcuAsync(box.Name, targetUbr, token);
                outcomes[box.Name] = result.Outcome;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Couldn't read the UBR — fail open: no outcome recorded ⇒ the box stays in the dialog set.
                _activity.Warn(box.Name, $"Pre-dialog currency check couldn't read the build — box stays in the staged-update dialog. {ex.Message}");
            }
            finally
            {
                _remoteSweepThrottle.Active.Release();
            }
        }

        // A box already verified this session needs no read — PartitionByCurrency excludes it on that flag alone.
        await Task.WhenAll(flaggedBoxes.Where(b => !b.LcuVerifiedThisSession).Select(ReadOneAsync));

        (IReadOnlyList<Computer> alreadyCurrent, _) = StagedInstallPlanner.PartitionByCurrency(
            flaggedBoxes, c => outcomes.TryGetValue(c.Name, out LcuVerifyOutcome o) ? o : null);

        foreach (Computer box in alreadyCurrent)
        {
            box.LcuVerifiedThisSession = true; // confirmed at target UBR this cycle → drops from the dialog, WUA minor
            // Don't stamp the prominent "Windows update message" column here — the normal install that follows
            // sets the real outcome (Installed N / Up to date). The routing detail stays in the activity log only.
            _activity.Info(box.Name, "CU already current — skipping the staged-update prompt; minor updates install via Windows Update.");
        }
    }

    /// <summary>Marks or unmarks a Server 2016 box for staged patching: flips the live per-row flag (routing and
    /// the grid's Staged column react immediately) AND persists the host in <see cref="SharedSettings.StagedHosts"/>
    /// (the machine-wide shared store) so the choice survives restarts and seeds future row loads. No-op for a
    /// non-2016 box — the flag is only meaningful there.</summary>
    public void SetStagedPatching(Computer computer, bool staged)
    {
        if (computer is null || !LcuRouting.Is2016(computer.OsBuild))
        {
            return;
        }

        computer.RequiresStagedPatching = staged;

        try
        {
            // Sibling-safe: Update reads the shared file fresh and changes ONLY StagedHosts — a degraded read
            // refuses the write (throws) rather than stomping the other operational keys with defaults.
            _shared.Update(settings =>
            {
                if (staged)
                {
                    settings.StagedHosts.Add(computer.Name);
                }
                else
                {
                    settings.StagedHosts.Remove(computer.Name);
                }
            });
        }
        catch (Exception ex)
        {
            // The shared save is synchronous and throws on failure (including a refused degraded read). A flag
            // that LOOKS set but didn't persist would mis-route this box down the wrong WUA lane after a restart,
            // so revert the live flag to match reality and surface it — the operator must re-do the change.
            computer.RequiresStagedPatching = !staged;
            _activity.Error(computer.Name, $"Couldn't save the staged-patching change — reverted: {ex.Message}");
        }
    }

    private static LcuTarget BuildLcuTarget(SharedSettings s) =>
        new(s.MonthlyCu.Kb, s.MonthlyCu.Arch, TargetUbr: s.MonthlyCu.TargetUbr);

    // A stopped UNC read may finish later; retries must not accumulate blocking readers.
    private readonly SemaphoreSlim _lcuPreflightReadGate = new(1, 1);

    /// <summary>Read-only precheck for the panel's Stage button: is this month's CU <c>.msu</c> present +
    /// correct in the package folder? The View calls this BEFORE staging — when not Ready it shows the guided
    /// "drop the file here" prompt instead of touching any box. (No host is contacted.)</summary>
    public async Task<LcuStageReadiness> CheckLcuStageReadinessAsync()
    {
        // Reuse normal busy/Stop tracking; this read-only preflight owns no remote rows.
        var (cts, record) = BeginOperation("Checking CU package", [], registerRows: false);
        try
        {
            CancellationToken token = cts.Token;
            LcuStageReadiness readiness = await Task.Run(async () =>
            {
                await _lcuPreflightReadGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    return CheckLcuStageReadiness();
                }
                finally { _lcuPreflightReadGate.Release(); }
            }, token).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return readiness;
        }
        finally { EndOperation(cts, record); }
    }

    public LcuStageReadiness CheckLcuStageReadiness()
    {
        SharedSettings s = _shared.Load();
        string kb = s.MonthlyCu?.Kb?.Trim() ?? string.Empty;

        // No KB configured yet — guide to Settings instead of resolving (the resolver requires a KB). This is
        // the first thing a fresh hand-off will hit if they haven't set the month's CU.
        if (kb.Length == 0)
        {
            return new LcuStageReadiness(
                Ready: false,
                Kb: "(not set)",
                Arch: s.MonthlyCu?.Arch ?? "x64",
                Folder: s.LcuPackagesFolder,
                CatalogUrl: "https://www.catalog.update.microsoft.com",
                Problem: "This month's CU isn't set yet. Open Settings ▸ \"Server 2016 cumulative update\" and enter the KB (e.g. KB5094122) and the build number after the update first — or drop the .msu in the CU package folder and use Read from package.");
        }

        LcuTarget target = BuildLcuTarget(s);
        LcuPackageResolution r = _patch.CheckLcuPackage(s.LcuPackagesFolder, target);
        return new LcuStageReadiness(
            Ready: r.Status == LcuPackageStatus.Found,
            Kb: kb,
            Arch: s.MonthlyCu?.Arch ?? "x64",
            Folder: s.LcuPackagesFolder,
            CatalogUrl: r.CatalogUrl,
            Problem: r.Message);
    }

    /// <summary>Panel button: free component-store space on the selected 2016 boxes — or every 2016 box in the tab
    /// when none are selected (<see cref="Clean2016Targets"/>) — via DISM cleanup as SYSTEM. Selection-driven and
    /// independent of staged-state: it speeds up normal Windows Update on any 2016 box and makes room for a CU.
    /// Safe to run any time — the agent refuses if a reboot is pending.</summary>
    /// <remarks>Cleanup runs with an INFINITE per-host timeout so the 3-hour <see cref="PatchOptions.PerHostTimeout"/>
    /// never cancels-the-watch + tears down + deletes the progress file mid-cleanup. A backlogged 2016 component
    /// store can take many hours to reclaim; the watch stays alive the whole time. A genuinely dead agent is still
    /// caught — the agent emits a terminal Error on a real DISM failure, and the lane's silence-watchdog
    /// (<see cref="PatchOptions.NoResponseTimeout"/>) still trips on total silence (the agent's 10s heartbeat +
    /// ~20s "Cleaning" lines keep a WORKING-or-STALLED cleanup from tripping it). Past the 8-hour ceiling the row
    /// gets a display-only "still going, check the box" flag — never a teardown.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CleanUp2016Async() =>
        RunPatchSweepAsync(Clean2016Targets(), ComponentCleanupLcuRowAsync, "Clean up", CurrentInstallThrottle(),
            // Infinite per-host timeout: RunOnePatchHostAsync's CancelAfter(hostTimeout) never fires for cleanup.
            System.Threading.Timeout.InfiniteTimeSpan);

    // Panel button "Stage" routes through the View's RunStageWorkflowAsync (scan-gate + package-readiness loop)
    // and StageLcuForAsync — the same shared workflow the decision dialog's "Stage CU first" uses.

    /// <summary>Explains why a captured reboot approval became invalid without issuing a reboot.</summary>
    public void ReportRebootApprovalChanged(string message) => _activity.Warn(null, message);

    /// <summary>Fleet-wide reboot + verify: reboots ALL selected machines (graceful first, forced after the
    /// go-offline window — or forced immediately, never waiting that window, when the DCOM reboot call is
    /// refused because a session is logged on, Active or merely disconnected), then tracks each until it is
    /// confirmed back online. 2016 boxes verify by build/UBR; others verify by re-scan. Long-running — the View
    /// must confirm first (production reboot). Acts ONLY on the approved snapshot; never reboots the whole
    /// fleet by default.</summary>
    public Task RebootAndVerifyAsync(IReadOnlyList<Computer> approvedTargets)
    {
        var selected = approvedTargets.ToList();
        if (selected.Count == 0)
        {
            _activity.Warn(null, "Reboot & verify: select the machine(s) to reboot first.");
            return Task.CompletedTask;
        }

        // One shared gate per wave invocation: limits how many reboots are ISSUED simultaneously
        // (burst protection for DCs/DNS/auth), but never holds a slot through the offline watch —
        // so all boxes watch + verify in parallel, independent of each other.
        var gate = new RebootTriggerGate(_rebootTriggerThrottle, jitterMs: 500);

        // Read the operator's servicing-wait knob ONCE at click time (clamped 5–120) so every box in THIS wave
        // uses the same pre-reboot settle bound even if the setting is edited mid-wave. The wave waits this long
        // for in-progress servicing to finish before rebooting, then stops WITHOUT rebooting (never forces).
        var servicingSettle = TimeSpan.FromMinutes(Math.Clamp(_appSettings.Load().ServicingWaitMinutes, 5, 120));

        // Same for this month's target build: one read per wave, so every 2016 box verifies against the same UBR.
        int targetUbr = _shared.Load().MonthlyCu?.TargetUbr ?? 0;

        return RunPatchSweepAsync(selected, (c, ct) => RebootWaveRowAsync(c, gate, servicingSettle, targetUbr, ct), "Reboot & verify", _waveThrottle,
            // The wave self-bounds at its OWN honest terminals — the HardCap (since the reboot was ordered) and
            // the PostReturnConfirmWindow (reachable-but-unconfirmed → neutral Unverified). Both must fire BEFORE
            // this generic per-host watchdog, so the operator sees the wave's honest outcome, never a bare
            // "Timed out". Add the pre-reboot servicing-settle window (a box can wait the whole window before the
            // reboot even starts) + the longest forced go-offline window + a margin so a legitimately-still-
            // committing box is never cut short. Standalone Verify is the net past this.
            servicingSettle + RebootWaveOptions.Default.HardCap + RebootWaveOptions.ForSlowCommit.ForcedGoOfflineWindow + TimeSpan.FromMinutes(15));
    }

    /// <summary>Panel button: read each targeted 2016 box's build/UBR and confirm the CU committed. Read-only;
    /// a box that can't be read yet is "not back up yet" (re-run later), never a failure.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Verify2016Async()
    {
        int targetUbr = _shared.Load().MonthlyCu?.TargetUbr ?? 0;
        return RunPatchSweepAsync(Server2016Targets(), (c, ct) => VerifyLcuRowAsync(c, targetUbr, ct), "Verify",
            _remoteSweepThrottle.Active);
    }

    /// <summary>Per-host stage for the 2016 lane: resolve + deliver + DISM-add this month's CU, then map the
    /// terminal status to a glanceable row state — amber "staged — run Reboot Wave" (the action-needed state,
    /// distinct from green-done and red-failed), green "already current", or red on failure.</summary>
    private async Task StageLcuRowAsync(Computer computer, SharedSettings settings, DateTime? scheduleAt, CancellationToken token)
    {
        if (computer.IsPatching)
        {
            return;
        }

        // Defense-in-depth: the 2016 DISM lane is only for FLAGGED boxes. A non-flagged 2016 box patches via
        // Windows Update — never stage it. (The panel's targets are already flagged-only; this guards any direct
        // call, e.g. a future code path, from staging a box the operator chose to keep on the WUA lane.)
        if (LcuRouting.Is2016(computer.OsBuild) && !computer.RequiresStagedPatching)
        {
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Not configured for the CU lane — patches via Windows Update. Choose Use CU lane first.";
            return;
        }

        // Already staged this session (staged + reboot-pending) — skip; the operator runs the Reboot Wave.
        if (StagePreconditions.IsAlreadyStaged(computer.RebootRequired == true, computer.StagedThisSession))
        {
            computer.UpdateMessage = "CU already installed — reboot needed (Reboot & verify)";
            return;
        }

        // The 2016 lane is stage-and-stop — it has no scheduled-install mode (the operator commits via the
        // Reboot Wave). Say so rather than silently staging now on a scheduled request.
        if (scheduleAt is not null)
        {
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Server 2016 CU lane uses Install CU + Reboot & verify — scheduled install isn't available here.";
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.MonthlyCu?.Kb))
        {
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Set this month's CU (KB + build number) in Settings before installing the CU on 2016 boxes.";
            return;
        }

        // Already current — read the box's UBR (same call Verify makes) and skip Stage if it already
        // matches the target. FAIL-OPEN: a null/unreadable read or any error proceeds to Stage.
        int targetUbr = settings.MonthlyCu?.TargetUbr ?? 0;
        try
        {
            LcuVerifyResult current = await _patch.VerifyLcuAsync(computer.Name, targetUbr, token);
            if (StagePreconditions.IsAlreadyCurrent(current.Outcome))
            {
                computer.UpdateMessage = "Already current — skipped";
                return;
            }
        }
        catch (OperationCanceledException)
        {
            throw; // user Stop — propagate
        }
        catch (Exception ex)
        {
            // Couldn't read the UBR — fail open, proceed to Stage (DISM will catch an already-current box).
            _activity.Trace(computer.Name, $"Install CU: current build unreadable, installing anyway: {ex.Message}");
        }

        LcuTarget target = BuildLcuTarget(settings);

        computer.IsPatching = true;
        computer.UpdateError = null;
        computer.UpdateProgress = 0;
        computer.UpdatePhase = PatchPhase.Staging.ToString();
        computer.UpdateMessage = "Checking the update package…";

        // Same mapping on every progress tick AND on the terminal return, so a late progress post can't
        // clobber the final row state (they converge to the same values regardless of order).
        var progress = new Progress<HostPatchStatus>(s => ApplyLcuStageStatus(computer, s, target.Kb));
        try
        {
            // No ConfigureAwait(false): the result-application below mutates data-bound Computer state
            // (live-filtered properties), so the continuation must resume on the captured (UI) context.
            HostPatchStatus final = await _patch
                .StageLcuAsync(computer.Name, settings.LcuPackagesFolder, target, _patchOptions, progress, token);
            ApplyLcuStageStatus(computer, final, target.Kb);

            switch (final.Phase)
            {
                case PatchPhase.PendingReboot:
                    _activity.Info(computer.Name, $"Installed {target.Kb} — reboot needed (use Reboot & verify to finish).");
                    break;
                case PatchPhase.Deferred:
                    // A servicing-busy refusal — NOT a stage. Say "couldn't stage, reboot first", never "Staged …".
                    _activity.Warn(computer.Name, $"Couldn't install {target.Kb} — a reboot is already pending. Reboot to clear the pending state first, then run Install CU again.");
                    break;
                case PatchPhase.Done:
                    _activity.Info(computer.Name, $"{computer.Name} is already current for {target.Kb}.");
                    break;
                case PatchPhase.Error:
                    _activity.Error(computer.Name, $"Install CU {target.Kb} failed — {final.Message}");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Clear any transient phase (Scanning/Installing/…) so a user Stop never leaves the row stuck
            // spinning — it resolves to Idle, or to amber RebootPending if a reboot is still flagged.
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Cancelled";
            throw;
        }
        catch (Exception ex)
        {
            computer.UpdateError = ex.Message;
            computer.UpdateMessage = "Install CU failed";
            computer.UpdatePhase = PatchPhase.Error.ToString();
            _activity.Error(computer.Name, $"Install CU failed — {ex.Message}");
        }
        finally
        {
            computer.IsPatching = false;
        }
    }

    /// <summary>Maps a stage <see cref="HostPatchStatus"/> onto a row via the pure
    /// <see cref="Lcu2016RowState.MapStageTerminal"/> decision (tested in Vivre.Core.Tests). A real stage
    /// (PendingReboot) forces the amber reboot-pending state AND sets <see cref="Computer.StagedThisSession"/>;
    /// a Deferred servicing-busy refusal is reboot-pending too (amber) but is NEVER staged — the operator must
    /// reboot first. <see cref="Computer.RebootRequired"/> is only ever forced true here (never cleared, so a
    /// true set elsewhere survives), matching the prior behaviour. Non-terminal progress ticks fall through to
    /// the live-progress default.</summary>
    // Instance (was static) only so it can bump the reboot generation: a stage that forces reboot-pending is
    // newer knowledge than any verify arc still in flight. The mapping decision itself stays pure in
    // Lcu2016RowState.MapStageTerminal; both call sites are already instance context.
    private void ApplyLcuStageStatus(Computer computer, HostPatchStatus status, string kb)
    {
        switch (status.Phase)
        {
            case PatchPhase.PendingReboot:
            case PatchPhase.Deferred:
            case PatchPhase.Done:
            case PatchPhase.Error:
                Lcu2016RowState.StageRowOutcome outcome = Lcu2016RowState.MapStageTerminal(status.Phase, kb, status.Message);
                // Only force RebootRequired true — never clear a true set elsewhere (matches prior behaviour).
                if (outcome.RebootRequired)
                {
                    computer.RebootRequired = true;
                    BumpRebootGeneration(computer.Name);
                }
                computer.StagedThisSession = outcome.Staged; // Verify uses this (not RebootRequired) to tell rollback from never-staged
                if (outcome.Staged)
                {
                    // A real (re)stage supersedes any prior verified state; a Deferred refusal must NOT touch it.
                    computer.LcuVerifiedThisSession = false;
                }
                computer.UpdatePhase = outcome.Phase;
                // A clean terminal (staged/current) sits at 100%; an error/deferral leaves the bar as-is.
                if (status.Phase is PatchPhase.PendingReboot or PatchPhase.Done)
                {
                    computer.UpdateProgress = 100;
                }
                // Surface the agent's message as the row error only on a real failure (not a deferral, which is
                // a clean "reboot first" outcome, and not a successful stage/current).
                computer.UpdateError = status.Phase == PatchPhase.Error ? status.Message : null;
                computer.UpdateMessage = outcome.Message;
                break;
            default:
                computer.UpdatePhase = status.Phase.ToString();
                computer.UpdateProgress = status.Percent;
                computer.UpdateMessage = status.Message;
                break;
        }
    }

    /// <summary>Per-host component-store cleanup (DISM /StartComponentCleanup as SYSTEM) for the 2016 lane.
    /// Keeps a LIVE host-side "Cleaning — {elapsed}" readout so the row never looks frozen even when DISM's
    /// percent stalls (the elapsed is independent of the agent's %); the agent's last-known % + "looks
    /// stalled" hint decorate it, and past the 8-hour ceiling a "still going, check the box" flag is appended.
    /// On a terminal status the live readout stops and the per-box terminal label
    /// (<see cref="Lcu2016RowState.MapCleanupTerminal"/>) wins: "Cleaned — ready to Stage" (green) /
    /// "Cleaned — reboot-pending (reboot before Stage)" (amber) / "Deferred" (servicing-busy refusal).</summary>
    private async Task ComponentCleanupLcuRowAsync(Computer computer, CancellationToken token)
    {
        if (computer.IsPatching)
        {
            return;
        }

        computer.IsPatching = true;
        computer.UpdateError = null;
        computer.UpdateProgress = 0;
        computer.UpdatePhase = PatchPhase.Cleaning.ToString();
        computer.UpdateMessage = "Cleaning the component store…";

        // Host-side liveness state. Both the progress callback and the elapsed-updater tick run on the
        // captured UI context (no ConfigureAwait(false) anywhere in this method's path), so the single-
        // threaded UI context serializes every read/write of these — no locking needed. The progress
        // callback only RECORDS the agent's latest % + stalled hint (and forwards to ApplyStatus for the
        // reboot-pending/error bookkeeping); the updater RENDERS the live "Cleaning — {elapsed}" label.
        DateTime startedUtc = DateTime.UtcNow;
        int? latestPercent = null;
        bool latestStalled = false;
        bool terminalSeen = false;
        bool progressClosed = false;

        var progress = new Progress<HostPatchStatus>(s =>
        {
            // Queued callbacks must not replace a final result or a user cancellation.
            if (progressClosed || terminalSeen || token.IsCancellationRequested) return;
            // The SMB bootstrap calls its generic startup phase Scanning. This operation is cleanup;
            // retain its active phase and elapsed message until actual cleanup progress arrives.
            if (s.Phase == PatchPhase.Scanning) return;
            if (s.Phase == PatchPhase.Cleaning)
            {
                computer.UpdatePhase = PatchPhase.Cleaning.ToString();
                // A non-terminal "Cleaning" display line: capture its % + stalled hint for the updater, but
                // do NOT write the message here (the updater owns the live label so it never looks frozen).
                latestPercent = s.Percent;
                latestStalled = s.Message?.Contains("looks stalled", StringComparison.OrdinalIgnoreCase) == true;
                return;
            }

            // Other statuses go through the shared bookkeeping
            // (RebootRequired on 3010, error recording, etc.). The terminal label is applied below the await.
            terminalSeen = s.Phase is PatchPhase.Done or PatchPhase.PendingReboot or PatchPhase.Deferred or PatchPhase.Error;
            ApplyStatus(computer, s);
        });

        // The elapsed-updater loop: refreshes the live "Cleaning — {elapsed}" label every ~2.5s until the
        // cleanup completes. Cancelled via updaterCts when the cleanup terminates (success, error, or Stop).
        using var updaterCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task updater = RunCleanupElapsedUpdaterAsync(computer, startedUtc, () => latestPercent, () => latestStalled, () => terminalSeen, updaterCts.Token);

        try
        {
            // No ConfigureAwait(false): the result-application below mutates data-bound Computer state
            // (live-filtered properties), so the continuation must resume on the captured (UI) context.
            HostPatchStatus final = await _patch
                .ComponentCleanupLcuAsync(computer.Name, _patchOptions, progress, token);
            progressClosed = true;

            // Stop the live readout before applying the terminal label so it can't overwrite it on a late tick.
            updaterCts.Cancel();
            try { await updater; } catch (OperationCanceledException) { /* expected on cancel */ }

            // Shared bookkeeping (RebootRequired on the 3010 PendingReboot case, error recording) …
            ApplyStatus(computer, final);

            // The access-denied (locked-files) cleanup is a SUCCESS-WITH-CAVEAT, not a failure: the agent
            // emits raw facts, the classifier decides. Render it as the neutral "Cleaned" state (which
            // DerivePatchState maps to green Done), never red — the AV/EDR caveat lives in the activity log.
            ComponentCleanupClassification? classified = final.CleanupFacts is { } facts
                ? ComponentCleanupClassifier.Classify(facts.ExitCode, facts.AnalyzeOk, facts.ReclaimablePackages)
                : null;

            if (classified is { Outcome: ComponentCleanupOutcome.CleanedFilesLocked } locked)
            {
                computer.UpdatePhase = "Cleaned";
                computer.UpdateMessage = locked.ShortStatus!;
                _activity.Info(computer.Name, locked.Detail!);
            }
            else
            {
                // … the per-box terminal label wins over ApplyStatus's generic message.
                (string phase, string message) = Lcu2016RowState.MapCleanupTerminal(final.Phase, final.Message);
                computer.UpdatePhase = phase;
                computer.UpdateMessage = message;
            }
        }
        catch (OperationCanceledException)
        {
            progressClosed = true;
            // Clear any transient phase (Scanning/Cleaning/…) so a user Stop never leaves the row stuck
            // spinning — it resolves to Idle, or to amber RebootPending if a reboot is still flagged.
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Cancelled";
            throw;
        }
        catch (Exception ex)
        {
            progressClosed = true;
            computer.UpdateError = ex.Message;
            computer.UpdateMessage = "Cleanup failed";
            computer.UpdatePhase = PatchPhase.Error.ToString();
            _activity.Error(computer.Name, $"Component cleanup failed — {ex.Message}");
        }
        finally
        {
            progressClosed = true;
            // Belt-and-braces: ensure the updater is stopped on every exit path (cancel/error too).
            updaterCts.Cancel();
            try { await updater; } catch { /* updater already faulted/cancelled — nothing to surface */ }
            computer.IsPatching = false;
        }
    }

    /// <summary>The live host-side elapsed readout for a running cleanup. Refreshes the row's
    /// <see cref="Computer.UpdateMessage"/> (and % bar) every ~2.5s with <see cref="Lcu2016RowState.BuildCleanupProgressLabel"/>
    /// so the row never looks frozen even while DISM's percent sits still — the elapsed is the real liveness.
    /// Runs on the captured UI context (no ConfigureAwait(false)) so it never races the data-bound writes the
    /// rest of the method makes. Stops the moment a terminal status is seen or the token is cancelled; the
    /// caller then applies the terminal label.</summary>
    private static async Task RunCleanupElapsedUpdaterAsync(
        Computer computer, DateTime startedUtc, Func<int?> percent, Func<bool> stalled, Func<bool> terminalSeen, CancellationToken token)
    {
        while (!token.IsCancellationRequested && !terminalSeen())
        {
            TimeSpan elapsed = DateTime.UtcNow - startedUtc;
            bool pastCeiling = Lcu2016RowState.IsPastCleanupCeiling(elapsed, Lcu2016RowState.CleanupCeiling);
            computer.UpdateMessage = Lcu2016RowState.BuildCleanupProgressLabel(elapsed, percent(), stalled(), pastCeiling);
            if (percent() is int p)
            {
                computer.UpdateProgress = p;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2.5), token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Per-host Reboot Wave: routes to the 2016 or WUA lane based on the host's OS build, then runs
    /// a shared post-reboot rescan to confirm the outcome and set the row's final message.
    /// <list type="bullet">
    ///   <item><description><see cref="RebootVerifyLane.Lcu2016"/>: UBR-confirmed full-package CU lane —
    ///   the wave itself declares success; the rescan supplements the UBR Done message.</description></item>
    ///   <item><description><see cref="RebootVerifyLane.Wua"/>: WUA lane — "Done" means the box is back
    ///   and OS-queryable; the actual verify comes from the post-reboot Applicable rescan.</description></item>
    /// </list>
    /// </summary>
    private async Task RebootWaveRowAsync(Computer computer, IRebootGate gate, TimeSpan servicingSettle, int targetUbr, CancellationToken token)
    {
        if (computer.IsPatching)
        {
            return;
        }

        // Override-aware: a non-flagged 2016 box patched via WUA verifies via the WUA lane, not UBR.
        RebootVerifyLane lane = LcuRouting.RebootVerifyLaneFor(computer.OsBuild, computer.RequiresStagedPatching);

        computer.IsPatching = true;
        computer.UpdateError = null;
        computer.UpdatePhase = PatchPhase.Rebooting.ToString();
        computer.UpdateMessage = "Starting Reboot & verify…";
        // Narrate the reboot in ITS OWN column too. The monitor (the column's usual writer) is paused
        // while a sweep runs (IsBusy), so without these writes the column stays blank for the whole
        // wave — the operator flew blind through a reboot. Same strings as the activity/update
        // narration; no second vocabulary.
        computer.RebootMessage = "Starting Reboot & verify…";

        var progress = new Progress<HostPatchStatus>(s =>
        {
            ApplyStatus(computer, s);
            // Mirror the wave's REBOOT-lifecycle reports ("Rebooting (graceful)…", "Committing
            // (offline) — N min…", "Back online — waiting for it to finish coming up to verify…")
            // into the Reboot message column. Rebooting-phase only — the readiness check (Scanning)
            // and the terminal states write their own column text below.
            if (s.Phase == PatchPhase.Rebooting)
            {
                computer.RebootMessage = s.Message;
            }
        });
        try
        {
            // No ConfigureAwait(false): the result-application below mutates data-bound Computer state
            // (live-filtered properties), so the continuation must resume on the captured (UI) context.
            // The operator's servicing-wait knob overrides the pre-reboot settle window on BOTH lanes (uniform;
            // the Default/WUA probe answers Ready immediately so the override is inert there, but passing it
            // keeps the two lanes symmetric and the host timeout above honest).
            HostPatchStatus final;
            if (lane == RebootVerifyLane.Lcu2016)
            {
                // 2016 staged box: it commits the CU slowly on shutdown and can hold the network up for
                // 15–20+ min, so use the longer go-offline windows (ForSlowCommit) — the 8-min default
                // false-failed these as "the reboot isn't taking" while they were genuinely committing.
                final = await _patch
                    .RebootWaveLcuAsync(computer.Name, targetUbr, RebootWaveOptions.ForSlowCommit with { ServicingSettleWindow = servicingSettle }, progress, token, gate);
            }
            else
            {
                final = await _patch
                    .RebootWaveWuaAsync(computer.Name, RebootWaveOptions.Default with { ServicingSettleWindow = servicingSettle }, progress, token, gate);
            }

            ApplyStatus(computer, final);
            if (final.Phase == PatchPhase.Done)
            {
                computer.RebootRequired = false; // committed — clear the staged/reboot-pending flag (→ green)
                BumpRebootGeneration(computer.Name);
                computer.StagedThisSession = false; // committed — no longer a pending stage
                if (lane == RebootVerifyLane.Lcu2016)
                {
                    computer.LcuVerifiedThisSession = true; // 2016 CU committed → remaining minor updates go via WUA
                }

                _activity.Info(computer.Name, final.Message);

                computer.RebootMessage = "Back online — verifying…";

                // Post-reboot rescan runs AFTER the wave returns Done — ORDERING GUARANTEE.
                // For 2016 the UBR check always precedes this; for WUA this is the primary verify.
                await ReportPostRebootOutcomeAsync(computer, is2016: lane == RebootVerifyLane.Lcu2016, token);

                // Terminal column text = the wave's own success message (WUA lane: "Back online —
                // rebooted. (committed in ~N min)" — the "Back online" prefix keeps it in the
                // transient-clearable class, same lifecycle as the monitor's notices).
                computer.RebootMessage = final.Message;
            }
            else if (final.Phase == PatchPhase.Unverified)
            {
                // The box came back on the network but the wave couldn't confirm the reboot within its bound
                // (unreadable UBR, or never seen going down and not provable). A neutral terminal — NOT red,
                // NOT green: surface the wave's honest "couldn't confirm — use Verify" in the reboot column and
                // log it as a warning. ApplyStatus above already applied the Unverified phase/message to the
                // update columns.
                computer.RebootMessage = final.Message;
                _activity.Warn(computer.Name, $"Reboot & verify — {final.Message}");
            }
            else if (final.Phase == PatchPhase.NothingToCommit)
            {
                // The wave issued NO reboot: the pre-reboot readiness read got a SETTLED StdRegProv answer that
                // the CBS RebootPending key is ABSENT (EnumKey ReturnValue 2) — nothing was staged, so there was
                // nothing to reboot for. Calm/neutral (reduces to Idle), never an error and never green "up to
                // date". ApplyStatus(final) above already wrote the "NothingToCommit" phase + message and cleared
                // the probe-only marker; surface the wave's honest terminal in the reboot column and the log too.
                computer.RebootMessage = final.Message;
                // Clear the pending flags on this DEFINITE not-pending probe answer. The NothingToCommit verdict
                // comes from a successful StdRegProv read of CBS RebootPending returning ABSENT (rv==2) — an
                // actual not-pending PROBE reading, NOT a scan inference — so it satisfies the cardinal rule that
                // RebootRequired=false may be written only from a definite probe answer.
                computer.RebootRequired = false;
                BumpRebootGeneration(computer.Name);
                computer.StagedThisSession = false;
                _activity.Info(computer.Name, final.Message);
            }
            else if (final.Phase == PatchPhase.Error)
            {
                // The wave's failure text is already honest and self-contained ("hasn't returned after
                // N min — … Use Verify once it's back up.") — surface it in the reboot column too, as a
                // current-state notice (not transient-clearable; it stands until a later reboot/monitor
                // transition overwrites it).
                computer.RebootMessage = final.Message;
                _activity.Error(computer.Name, $"Reboot & verify — {final.Message}");
            }
        }
        catch (OperationCanceledException)
        {
            // Clear any transient phase (Scanning/Installing/…) so a user Stop never leaves the row stuck
            // spinning — it resolves to Idle, or to amber RebootPending if a reboot is still flagged.
            // The reboot column deliberately keeps its last narration: the box may genuinely still be
            // mid-reboot after a Stop, and the monitor's transitions will overwrite it as truth arrives.
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Cancelled";
            throw;
        }
        catch (Exception ex)
        {
            computer.UpdateError = ex.Message;
            computer.UpdateMessage = "Reboot & verify failed";
            computer.UpdatePhase = PatchPhase.Error.ToString();
            computer.RebootMessage = $"Reboot failed — {ex.Message}";
            _activity.Error(computer.Name, $"Reboot & verify failed — {ex.Message}");
        }
        finally
        {
            computer.IsPatching = false;
        }
    }

    /// <summary>
    /// Shared post-reboot outcome step: runs an Applicable rescan, probes for a lingering reboot,
    /// then writes a final outcome string to <see cref="Computer.UpdateMessage"/>.
    /// <para>
    /// For the WUA lane this is the primary verify (the wave only confirms the box is responsive).
    /// For the 2016 lane the UBR Done message is kept as the primary; this appends a supplementary note.
    /// A rescan or probe failure is surfaced honestly — it never produces a false "up to date" result.
    /// This method is pure outcome-reporting: it never triggers a reboot, install, or uninstall.
    /// </para>
    /// </summary>
    /// <summary>
    /// Runs the verify arc OFF the monitor's critical path and owns everything that detaching makes the
    /// caller's responsibility: the arc's own deadline, its <see cref="CancellationTokenSource"/> lifetime,
    /// and the fact that nothing awaits it — so every exit, including a fault, must land the row somewhere
    /// honest and leave a record. Started (never awaited) from the monitor's UI context, and with no
    /// <c>ConfigureAwait(false)</c> anywhere on the path, so the arc's data-bound writes stay UI-thread-safe.
    /// </summary>
    private async Task RunDetachedVerifyArcAsync(
        Computer computer, bool is2016, CancellationToken monitorToken, long generationAtStart)
    {
        CancellationTokenSource? arcCts = null;
        try
        {
            arcCts = CancellationTokenSource.CreateLinkedTokenSource(monitorToken);
            arcCts.CancelAfter(VerifyArcTimeout.Ceiling);
            await ReportPostRebootOutcomeAsync(
                computer, is2016, arcCts.Token,
                () => ArcResultFreshness.IsCurrent(
                    generationAtStart, RebootGeneration(computer.Name), IsRowClaimed(computer.Name)),
                fromDetachedArc: true);
        }
        catch (OperationCanceledException) when (
            arcCts is not null
            && VerifyArcTimeout.IsArcDeadline(arcCts.IsCancellationRequested, monitorToken.IsCancellationRequested))
        {
            // OUR ceiling, not a Stop: land the row honest — a cut-short arc proved nothing, so it must never
            // leave the row looking rebooted or up to date. Freshness-gated for the same reason the verdict
            // is: a newer probe may have answered while this arc hung, and MarkUnverified would both undo
            // that fresher truth AND clear UnverifiedRebootProbeOnly, stranding the row amber because
            // MonitorSelfHeal keys off exactly that flag.
            MarkArcUnverifiedIfStillCurrent(computer, generationAtStart, VerifyArcTimeout.ActivityLine(computer.Name));
        }
        catch (OperationCanceledException)
        {
            // Monitoring stopped (Stop / toggle off / tab closed). We learned nothing and the operator is
            // no longer watching this tab — leave the row exactly as the last completed step left it.
        }
        catch (Exception ex)
        {
            // Nothing detached may fail silently. Without this the task faults UNOBSERVED and the row sits on
            // "rechecking for updates…" forever with no record anywhere — the same invisible-failure family
            // this whole arc has been about. A faulted arc proved nothing, so it lands Unverified too —
            // freshness-gated, for the reason given on the ceiling arm above.
            MarkArcUnverifiedIfStillCurrent(computer, generationAtStart, $"Post-reboot verify failed — {ex.Message}", isError: true);
        }
        finally
        {
            // Release the one-arc-per-host claim BEFORE disposing, so a later Force reboot on this row can
            // always start a fresh arc even if disposal were to throw.
            _verifyArcsInFlight.TryRemove(computer.Name, out _);
            arcCts?.Dispose();
        }
    }

    /// <summary>
    /// Lands a detached arc's failure on the row, but ONLY while its result is still the newest thing known
    /// about that row. A stale failure is logged and dropped: overwriting a fresher probe answer is the same
    /// defect whether the arc succeeded or died, and here it would also clear the self-heal flag.
    /// </summary>
    private void MarkArcUnverifiedIfStillCurrent(Computer computer, long generationAtStart, string line, bool isError = false)
    {
        if (!ArcResultFreshness.IsCurrent(generationAtStart, RebootGeneration(computer.Name), IsRowClaimed(computer.Name)))
        {
            // Stale: leave the verdict to whoever owns the row now — but still strip OUR OWN in-progress
            // stamp, or a ceiling-cut arc that never reached the rescan leaves the row reading
            // "…rechecking for updates…" permanently, with no terminal state and nothing to recover it.
            ArcResultFreshness.ClearProgressStamp(computer);
            _activity.Warn(computer.Name, ArcResultFreshness.StaleLine(computer.Name), InstanceTag);
            return;
        }

        VerifyArcTimeout.MarkUnverified(computer);
        if (isError)
        {
            _activity.Error(computer.Name, line, InstanceTag);
        }
        else
        {
            _activity.Warn(computer.Name, line, InstanceTag);
        }
    }

    /// <param name="isStillCurrent">Freshness checker, supplied ONLY by the monitor's detached call. Null (the
    /// reboot wave) keeps the previous behaviour exactly: the wave awaits this inline, so nothing can race it.</param>
    /// <param name="fromDetachedArc">True ONLY for the monitor's detached arc. Stated explicitly rather than
    /// inferred from <paramref name="isStillCurrent"/> being non-null: they happen to coincide today, but a
    /// future caller wanting freshness without being the arc would silently inherit the arc's scan cap and
    /// bump suppression. Two meanings, two parameters.</param>
    private async Task ReportPostRebootOutcomeAsync(
        Computer computer, bool is2016, CancellationToken token, Func<bool>? isStillCurrent = null, bool fromDetachedArc = false)
    {
        string name = computer.Name;

        // The reboot wave's success message (e.g. "Back online — rebooted. (committed in ~0 min)") is the
        // row's message right now. Capture it BEFORE the rescan's ApplyStatus below overwrites it, so the
        // 2016 outcome keeps the commit note as its base — and so we never read it back as "Up to date"
        // (reading the overwritten value is what produced the doubled "Up to date · up to date").
        string committedMessage = computer.UpdateMessage ?? string.Empty;

        // Make the AUTOMATIC post-reboot recheck VISIBLE while the rescan runs — operators were manually
        // rescanning because the row looked finished. The rescan below is awaited, so this is what shows
        // during it; the final outcome (further below) then replaces it. Keep the commit/elapsed note alongside.
        computer.UpdateMessage = committedMessage.Length > 0
            ? $"{committedMessage} · rechecking for updates…"
            : "Back online — rechecking for updates…";

        // Stale exit, shared by BOTH freshness checks below. It undoes the arc's OWN progress stamp — and
        // only that, and only if nothing fresher has already replaced it — so a discarded arc can never
        // strand the row reading "rechecking for updates…" with no terminal state. A bare `return` here is
        // what the first cut of this guard did, and on the scan-failed path (where ApplyStatus never runs and
        // the honest "couldn't rescan" write lives BELOW the guard) that left the row stuck on the progress
        // text permanently — a new invisible-wrong-state bug introduced by the fix for the old one.
        bool appliedStatus = false;
        void AbandonAsStale()
        {
            if (appliedStatus)
            {
                // We already wrote scan results onto this row — and a zero-applicable scan writes a GREEN
                // Done "Up to date". Staleness discovered after that point cannot be undone by clearing a
                // message: leaving it would be a false green on a box whose reboot we never confirmed. Mark
                // it Unverified instead — the safe direction, and it is our own write we are correcting.
                VerifyArcTimeout.MarkUnverified(computer);
            }
            else
            {
                ArcResultFreshness.ClearProgressStamp(computer);
            }

            _activity.Warn(name, ArcResultFreshness.StaleLine(name), InstanceTag);
        }

        // ── a) Applicable rescan (read-only: ScanAsync only, never Install/Uninstall/Reboot) ──────
        // The box JUST rebooted (boot-time-confirmed) but may still be settling; a transient unreachable
        // ("network name no longer available") mid-settle is NOT a terminal failure — wait briefly and
        // retry. A genuinely failed rescan is surfaced as an honest "couldn't rescan" (below), and is NEVER
        // stamped onto the row's phase — that is what previously left a recovering box stuck on a red Error.
        bool scanFailed = false;
        for (int attempt = 1; ; attempt++)
        {
            HostPatchStatus status;
            // Per-attempt ceiling for the MONITOR's arc ONLY. The reboot wave shares this loop and must keep
            // its prior uncapped behaviour: a staged 2016 box chewing through a CU backlog can legitimately
            // run past the cap, and cutting it to Unverified would regress the lane built for those boxes.
            // ScanAttemptCap owns the rule (and documents why the arc's own branch is currently inert).
            TimeSpan? cap = ScanAttemptCap.For(fromDetachedArc, ScanAttemptTimeoutSeconds);
            using CancellationTokenSource? attemptCts =
                cap is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
            if (cap is { } window)
            {
                attemptCts!.CancelAfter(window);
            }

            try
            {
                PatchOptions applicableOptions = _patchOptions.Clone();
                applicableOptions.Scope = UpdateScope.Applicable;

                // This rescan fires the instant TCP 445 answers, i.e. BEFORE WinRM is listening — so a
                // non-Kerberos session loss here usually means "WinRM isn't up yet", not "this box needs the
                // SMB lane". Suppress the SMB fallback on the NON-FINAL attempts so we don't drop an agent EXE
                // and create a remote Vivre_WUA_* service on a healthy box for a result we're about to retry.
                // The FINAL attempt leaves it TRUE, which is what keeps every cohort's rescue intact — including
                // a Kerberos-broken box whose transport cache is still empty (the wave is all-DCOM and makes no
                // WinRM call, so nothing has marked it yet, and its failure arrives as a session loss rather
                // than the Kerberos type). Set on the per-call CLONE only; the shared _patchOptions is never
                // touched, so the operator-initiated scan keeps its unconditional fallback.
                bool finalAttempt = attempt >= PostRebootRescanAttempts;
                applicableOptions.AllowSmbScanFallback = finalAttempt;
                // Trace has no origin overload (IActivityLog.Trace is 2-arg), so the tab tag rides in the
                // message rather than adding an interface member for one line.
                _activity.Trace(
                    name,
                    $"post-reboot rescan: attempt {attempt} of {PostRebootRescanAttempts} — SMB/SCM fallback "
                    + $"{(finalAttempt ? "PERMITTED (final attempt)" : "SUPPRESSED")}  [{InstanceTag}]");

                status = await _patch.ScanAsync(name, applicableOptions, _credentials.Current, attemptCts?.Token ?? token);
            }
            catch (OperationCanceledException) when (
                attemptCts is not null && attemptCts.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // THIS attempt's deadline only — not a Stop, and not the arc ceiling (which cancels `token`
                // too and so falls through to the rethrow below). Treat it as a failed attempt so the
                // settle-retry still gets its turn, and so it lands on the honest couldn't-rescan path.
                status = HostPatchStatus.Failed("rescan timed out");
            }
            catch (OperationCanceledException)
            {
                throw; // Stop, or the arc ceiling — don't swallow it.
            }
            catch (Exception ex)
            {
                _activity.Trace(name, $"Post-reboot rescan threw: {ex.Message}");
                status = HostPatchStatus.Failed("rescan threw");
            }

            if (status.Phase != PatchPhase.Error)
            {
                // Freshness BEFORE the row writes, not only before the verdict: ApplyStatus writes UpdatePhase,
                // UpdateMessage and — on a reboot-pending scan — RebootRequired itself. Checking only at the
                // verdict let a stale arc mutate the row first and then "discard" a decision that had already
                // landed, which is precisely what this guard exists to prevent.
                if (isStillCurrent is not null && !isStillCurrent())
                {
                    AbandonAsStale();
                    return;
                }

                ApplyStatus(computer, status, UpdateScope.Applicable, fromDetachedArc: fromDetachedArc);
                appliedStatus = true;   // from here on, abandoning must correct our own write, not just clear it
                // Read-only readiness: the post-reboot rescan surfaces what's STILL applicable. Auto-select
                // those updates for THIS box so the operator can one-click Install them — the same readiness
                // a fresh scan gives. (ApplyStatus → ReplaceUpdatesForScope preserves prior selection, which
                // here inherits the just-completed install's untick on a re-found still-applicable update,
                // leaving it surfaced-but-unchecked so the checked-updates-only Install finds nothing.) This
                // ONLY selects — it never installs and never reboots; the operator still clicks Install.
                computer.SelectAllApplicableUpdates();
                break;
            }

            // The rescan couldn't reach the box (still settling after the reboot). Do NOT ApplyStatus the
            // Error (that stamped a stuck red on a recovering box). If attempts remain, wait and retry.
            if (attempt >= PostRebootRescanAttempts)
            {
                scanFailed = true;
                break;
            }

            await Task.Delay(PostRebootRescanRetryDelay, token);
        }

        // ── b) remaining after rescan ─────────────────────────────────────────────────────────────
        int remaining = computer.ApplicableCount ?? 0;

        // ── c) reboot-still-pending probe (best-effort; never PendingFileRenameOperations) ───────
        // Bounded like the monitor's probe (HIGH-2): a wedged CCM provider must cost ~120s and an
        // honest "couldn't confirm", not the wave's 4h45m per-host cap. Declared before the try so
        // the catch filter below can see it; the linked token goes INTO the probe so the deadline
        // reaches the WinRM invoke. background stays default (false): operator priority on the gate.
        using var perCall = SweepPrimitives.PerHostBudget(token, TimeSpan.FromSeconds(RebootProbeTimeoutSeconds));
        bool? rebootStillPending = null; // null = probe couldn't answer — never rendered clean
        try
        {
            rebootStillPending = await _rebootProbe.IsRebootPendingAsync(name, CurrentPsCredential(), perCall.Token);
        }
        catch (OperationCanceledException) when (perCall.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Probe timeout, not a Stop — unknown. MUST NOT rethrow: an OCE from here would read as
            // a wave cancel at RebootWaveRowAsync's catch and mark the whole sweep cancelled. This
            // is a one-shot operator action, not the monitor loop: no degraded backoff either.
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Kerberos, WinRM, or any other probe failure — unknown, never clean/pending.
            _activity.Trace(name, $"Reboot-pending probe failed, state unknown: {ex.Message}");
        }

        // ── c2) staleness guard (monitor-detached arc only; the wave passes no checker) ───────────
        // The arc is no longer awaited by the monitor pass, so the monitor's 20s probe keeps running while
        // this arc is in flight. If a newer probe already wrote the row's reboot state, THIS verdict is
        // stale and must not land. Placed BEFORE the count consumption below so a discarded verdict doesn't
        // silently eat LastInstall* either — a stale arc must change nothing at all.
        if (isStillCurrent is not null && !isStillCurrent())
        {
            AbandonAsStale();
            return;
        }

        // ── d) install counts from the last meaningful install, consumed once ─────────────────────
        int? installed = computer.LastInstallInstalledCount;
        int? failed    = computer.LastInstallFailedCount;
        // Consume: this wave reports them once; a second wave must not re-claim them. (Every
        // cancellation path above throws BEFORE this point, so a cancelled wave keeps the counts
        // for a retry wave.)
        computer.LastInstallInstalledCount = null;
        computer.LastInstallFailedCount = null;

        // ── e/f) write outcome ────────────────────────────────────────────────────────────────────
        if (!is2016)
        {
            // WUA lane: outcome string IS the primary UpdateMessage. Classify once (single source of
            // precedence) so the chip's display state can't drift from the message.
            RebootOutcomeKind kind = RebootOutcomeSelector.Classify(failed, remaining, rebootStillPending, scanFailed);
            string outcome = RebootOutcomeSelector.Select(installed, failed, remaining, rebootStillPending, scanFailed);
            computer.UpdateMessage = outcome;
            computer.RebootRequired = rebootStillPending;
            // A hand reboot + clean probe: when the reboot-pending probe answered DEFINITELY false (NOT null),
            // the reboot committed, so clear the staged-awaiting-reboot flag too. Honest-unknown rule: only a
            // definite not-pending PROBE answer clears it — NEVER a clean scan alone (a scan can't prove a reboot
            // completed). A null (couldn't-confirm) probe leaves StagedThisSession untouched.
            if (rebootStillPending == false)
            {
                computer.StagedThisSession = false;
            }
            // Couldn't confirm/rescan → neutral "Unverified" chip, never a green "Up to date". Keyed off the
            // OUTCOME (not off RebootRequired==null, which fresh unscanned rows also share). DerivePatchState
            // keeps this amber if a reboot is known pending.
            if (kind is RebootOutcomeKind.CouldntConfirm or RebootOutcomeKind.CouldntRescan)
            {
                computer.UpdatePhase = PatchPhase.Unverified.ToString();
            }
            // Arm the self-heal marker ONLY for the probe-only variant (CouldntConfirm: the rescan came
            // back clean, only the reboot-pending probe couldn't answer). Unconditional so it also clears
            // to false on CouldntRescan and every green/remaining/failed outcome — a later definite-clean
            // monitor probe may then lift only a probe-only Unverified row (MonitorSelfHeal.ShouldSelfHeal).
            computer.UnverifiedRebootProbeOnly = kind == RebootOutcomeKind.CouldntConfirm;
            _activity.Info(name, outcome, InstanceTag);
        }
        else
        {
            // 2016 lane. The rescan's ApplyStatus above already wrote the scan conclusion onto the row, so
            // appending a supplement that restates it printed the same thing twice ("Up to date · up to
            // date"). Compose a single clear message instead — DISPLAY only; the rescan still runs once.
            if (scanFailed)
            {
                // The rescan errored, so ApplyStatus did NOT overwrite the row — keep the wave's commit
                // message (captured above) and flag that the automatic recheck didn't complete.
                computer.UpdateMessage = committedMessage.Length > 0
                    ? $"{committedMessage} · couldn't rescan — re-check"
                    : "Couldn't rescan after reboot — re-check";
                // Couldn't rescan → neutral "Unverified" chip, never a green "Up to date" (the wave left the
                // row at Done). Applies to 2016 too: the operator's call is "couldn't rescan = Unverified"
                // regardless of box type — errs toward re-checking, the safe direction on a patching box.
                computer.UpdatePhase = PatchPhase.Unverified.ToString();
                // Couldn't-rescan is NOT probe-only — don't let a later clean probe self-heal it. Set false
                // explicitly rather than relying on the wave's earlier ApplyStatus clear alone (red-team amendment).
                computer.UnverifiedRebootProbeOnly = false;
                _activity.Info(name, $"{name}: couldn't rescan — re-check", InstanceTag);
            }
            else if (remaining > 0)
            {
                computer.UpdateMessage = $"{remaining} update(s) still applicable — run a WUA pass";
                _activity.Info(name, $"{name}: {remaining} update(s) still applicable — run a WUA pass", InstanceTag);
            }
            else
            {
                computer.UpdateMessage = "Up to date";
                _activity.Info(name, $"{name}: up to date", InstanceTag);
            }
        }
    }

    /// <summary>Per-host Verify: read the box's build/UBR and decide whether the staged CU committed. Read-only
    /// (no IsPatching claim) so it can run any time. Verified clears reboot-pending (→ green); wrong build is
    /// red; "can't read it yet" just leaves a re-check message (never a failure).</summary>
    private async Task VerifyLcuRowAsync(Computer computer, int targetUbr, CancellationToken token)
    {

        computer.UpdateError = null;
        computer.UpdateMessage = "Verifying build…";
        try
        {
            // No ConfigureAwait(false): the result writes below mutate data-bound Computer state
            // (live-filtered properties), so the continuation must resume on the captured (UI) context.
            LcuVerifyResult result = await _patch.VerifyLcuAsync(computer.Name, targetUbr, token);
            switch (result.Outcome)
            {
                case LcuVerifyOutcome.Verified:
                    computer.RebootRequired = false;
                    BumpRebootGeneration(computer.Name);
                    computer.StagedThisSession = false; // committed — no longer a pending stage
                    computer.LcuVerifiedThisSession = true; // CU confirmed at target UBR → minor updates now go via WUA
                    computer.UpdatePhase = PatchPhase.Done.ToString();
                    computer.UpdateMessage = result.CurrentBuild is { } vBuild && result.Ubr is { } vUbr
                        ? $"Verified · now at {vBuild}.{vUbr}"
                        : result.Message;
                    break;
                case LcuVerifyOutcome.WrongBuild:
                {
                    // Distinguish "never staged, just unpatched" from "staged + rebooted but rolled back".
                    // Use StagedThisSession, NOT RebootRequired: the latter is also set by the health refresh,
                    // the reboot-pending probe, and any reboot-required scan, so it's true for unrelated
                    // pending reboots and would mislabel a never-staged box as "rolled back".
                    bool wasStaged = computer.StagedThisSession;
                    string at = result.CurrentBuild is { } b && result.Ubr is { } u
                        ? $"{b}.{u}"
                        : "an unexpected build";
                    string message = wasStaged
                        ? $"Rolled back — at {at}, expected .{targetUbr}"
                        : $"Not patched — at {at}, expected .{targetUbr} · run Install CU first";
                    computer.UpdatePhase = PatchPhase.Error.ToString();
                    computer.UpdateError = message;
                    computer.UpdateMessage = message;
                    if (wasStaged)
                    {
                        _activity.Error(computer.Name, message);
                    }
                    else
                    {
                        _activity.Warn(computer.Name, message); // unpatched isn't a failure — it's "stage it"
                    }

                    break;
                }
                case LcuVerifyOutcome.Unreachable:
                    // Pingable-but-still-coming-up, or unreachable — a retry, not a failure. Leave the row's
                    // existing state (it may still be staged/amber) and just surface the re-check hint.
                    computer.UpdateMessage = result.Message;
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Clear any transient phase (Scanning/Installing/…) so a user Stop never leaves the row stuck
            // spinning — it resolves to Idle, or to amber RebootPending if a reboot is still flagged.
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Cancelled";
            throw;
        }
        catch (Exception ex)
        {
            computer.UpdateError = ex.Message;
            computer.UpdateMessage = "Verify failed";
            _activity.Error(computer.Name, $"Verify failed — {ex.Message}");
        }
    }

    private void RefreshScheduledDisplay(Computer computer)
    {
        string? previousAction = computer.ScheduledAction;
        DateTime? previousTime = computer.ScheduledNextRun;
        var next = _scheduledTasks.Next(computer.Name, DateTime.Now);
        computer.ScheduledAction = next is null ? null : next.Action
            + (next.TaskCount > 1 ? $" (+{next.TaskCount - 1} more)" : "")
            + (next.Unconfirmed ? " (unconfirmed)" : "");
        computer.ScheduledNextRun = next?.At;
        if (next is not null && (previousAction != computer.ScheduledAction || previousTime != next.At))
            computer.UpdateMessage = FormatScheduledMessage(computer.ScheduledAction, next.At);
        else if (next is null && previousTime is { } oldTime
            && computer.UpdateMessage == FormatScheduledMessage(previousAction, oldTime))
            computer.UpdateMessage = "Scheduled time passed — verify the result on the host.";
    }

    private static string FormatScheduledMessage(string? action, DateTime when)
    {
        string verb = action?.Replace("Install updates", "Install", StringComparison.Ordinal) ?? "Task";
        // {when} is the operator's host-local pick; the "(your time)" tag makes that explicit so a
        // remote box in another zone can't be misread (the task fires at the same absolute instant).
        return $"{verb} scheduled for {when:g} (your time)";
    }

    /// <summary>Writes a <see cref="HostPatchStatus"/> snapshot onto a row, logging phase transitions only.
    /// <paramref name="scopeForScan"/> is set by <see cref="ScanRowAsync"/> so the scan result lands in the
    /// right per-scope cache on <see cref="Computer"/>; null (the Progress&lt;T&gt; callback path) uses the
    /// shared options' current scope, which only matters for the Phase.Available branch.
    /// <paramref name="failuresAreErrors"/> is set ONLY by the install/uninstall COMPLETION callers: when true
    /// and the status carries <see cref="HostPatchStatus.FailedCount"/> &gt; 0, the row is forced to the Error
    /// phase (red pill) so a partial/total failure can never read green "Up to date" or hide behind amber
    /// reboot-pending. Default false so scan / cleanup / reboot-verify (which share this method) are never
    /// painted red by an unrelated count.</summary>
    /// <param name="fromDetachedArc">True ONLY for the monitor's detached verify arc. Suppresses the
    /// reboot-generation bump below: the arc must not invalidate its own verdict, and it has already passed
    /// the freshness gate to get here. Every other caller represents newer knowledge and bumps.</param>
    private void ApplyStatus(Computer computer, HostPatchStatus status, UpdateScope? scopeForScan = null, bool failuresAreErrors = false, bool fromDetachedArc = false)
    {
        UpdateScope scope = scopeForScan ?? _patchOptions.Scope;

        // A scan that finds zero APPLICABLE updates means the box is up to date — show the green "Done"
        // state (which the Done filter includes), not "Available" (which implies updates exist and would
        // wrongly exclude a current box). Applicable scope only — an Installed-scope scan with no rows means
        // "nothing installed", a different thing. The Available bookkeeping below still runs, so the
        // (now-empty) update list, count, and scan timestamp are refreshed for the row.
        bool upToDate = status.Phase == PatchPhase.Available
            && status.AvailableCount == 0
            && scope == UpdateScope.Applicable;

        string phase = (upToDate ? PatchPhase.Done : status.Phase).ToString();

        // ERROR > REBOOT-PENDING > UP-TO-DATE: a completed install/uninstall with ANY failure is NOT a
        // success — force the red Error pill so a partial or total failure can never read green "Up to date"
        // or hide behind an amber reboot-pending. DerivePatchState maps PatchPhase.Error → PatchState.Error
        // regardless of RebootRequired (Error beats reboot-pending), and RebootRequired is still set below, so
        // the reboot DOT stays lit alongside the Error pill. Gated to the install/uninstall COMPLETION callers
        // via failuresAreErrors, so a scan / cleanup / reboot-verify that shares ApplyStatus can never be
        // painted red by an unrelated count. The honest "Installed N, M failed" message text is preserved.
        if (failuresAreErrors && status.FailedCount > 0)
        {
            phase = PatchPhase.Error.ToString();
        }

        string message = upToDate ? "Up to date" : status.Message;
        bool phaseChanged = !string.Equals(computer.UpdatePhase, phase, StringComparison.Ordinal);

        computer.UpdatePhase = phase;
        // Any completed scan/install supersedes the probe-only marker: this row's Unverified (if any) is
        // being replaced by a real scan conclusion, so it's no longer a bare "couldn't confirm reboot".
        computer.UnverifiedRebootProbeOnly = false;
        computer.UpdateMessage = message;
        computer.UpdateProgress = status.Percent;

        // A scheduled box shows its schedule as the salient fact (matches the "Scheduled" pill). This wins
        // over the scan/idle message; cleared automatically once the monitor clears ScheduledNextRun.
        if (computer.ScheduledNextRun is { } schedWhen)
        {
            computer.UpdateMessage = FormatScheduledMessage(computer.ScheduledAction, schedWhen);
        }

        if (status.Phase == PatchPhase.Available)
        {
            computer.UpdatesAvailable = status.AvailableCount;
            ReplaceUpdatesForScope(computer, scope, status.Updates);
            // Fill the real download sizes from the Microsoft Update Catalog (async, cached per KB). The grid
            // shows a dash / WUA-definite size until the lookup answers, then upgrades to the catalog size.
            // Fire-and-forget — display-only, never blocks or gates the scan.
            ResolveCatalogSizesAsync(computer, scope).Forget(_activity, "Update size lookup");
            // Cache per-scope so toggling between Applicable / Installed preserves the data.
            if (scope == UpdateScope.Installed)
            {
                computer.InstalledMessage = status.Message;
                computer.InstalledCount = status.AvailableCount;
                computer.LastScannedInstalled = DateTime.Now;
            }
            else
            {
                computer.ApplicableMessage = status.Message;
                computer.ApplicableCount = status.AvailableCount;
                computer.LastScannedApplicable = DateTime.Now;
                // A new Applicable scan supersedes any prior session-install state: the fresh scan
                // is the new source of truth, so clear the partial-failure banner.  Per-row
                // InstalledThisSession flags are reset inside ReplaceUpdatesForScope (new items).
                computer.LastInstallNote = null;
            }
        }

        if (status.RebootPending)
        {
            computer.RebootRequired = true;
            if (!fromDetachedArc)
            {
                BumpRebootGeneration(computer.Name);
            }
        }

        // Unreachable (transient retries exhausted) is a failure too — record it as the row error and log
        // it as an error, same as a hard Error, so the Errors filter and error column reflect it.
        if (status.Phase is PatchPhase.Error or PatchPhase.Unreachable)
        {
            computer.UpdateError = status.Message;
        }

        if (phaseChanged && status.Phase != PatchPhase.Idle)
        {
            if (status.Phase is PatchPhase.Error or PatchPhase.Unreachable)
            {
                _activity.Error(computer.Name, status.Message);
            }
            else if (status.Phase == PatchPhase.Deferred)
            {
                // A servicing-busy refusal (reboot already pending) — not a failure, but not a success
                // either. Warn so the operator sees the "reboot first" message stand out, while the chip
                // reads amber RebootPending (never green) via DerivePatchState.
                _activity.Warn(computer.Name, message);
            }
            else
            {
                _activity.Info(computer.Name, $"{phase}: {message}");
            }
        }
    }

    /// <summary>
    /// Repopulates the per-scope checklist on <paramref name="computer"/> from a fresh scan,
    /// preserving the user's prior unticks by KB (fallback title) so a re-scan in the same scope
    /// doesn't silently re-select updates they chose to skip. Routes into either
    /// <see cref="Computer.ApplicableUpdates"/> or <see cref="Computer.InstalledUpdates"/> based
    /// on the scope that was active when the scan ran.
    /// </summary>
    private static void ReplaceUpdatesForScope(Computer computer, UpdateScope scope, IReadOnlyList<SoftwareUpdate> updates)
    {
        ObservableCollection<SelectableUpdate> target = scope == UpdateScope.Installed
            ? computer.InstalledUpdates
            : computer.ApplicableUpdates;

        var prior = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (SelectableUpdate existing in target)
        {
            // A successful install unticks its snapshot automatically. That is not an operator
            // opt-out: if a fresh Applicable scan reports the KB again (including a new definition
            // revision), use the normal selected default. Keep explicit skips and Installed-scope
            // uninstall choices unchanged. Without a fresh scan, completed items stay unticked.
            if (scope == UpdateScope.Applicable && existing.InstalledThisSession)
            {
                continue;
            }

            prior[existing.Kb ?? existing.Title] = existing.IsSelected;
        }

        // Install (Applicable) defaults ticked — you opt out of the few you don't want.
        // Uninstall (Installed) defaults UNticked — removal is opt-in, never accidental.
        bool defaultSelected = scope != UpdateScope.Installed;

        // Installed scope: show most-recently-installed first by default (the user can still
        // click the "Installed" column to re-sort). Updates whose install date couldn't be matched
        // from WUA history (null InstalledAt) sort to the bottom. Applicable scope keeps scan order.
        IEnumerable<SoftwareUpdate> ordered = scope == UpdateScope.Installed
            ? updates.OrderByDescending(u => u.InstalledAt ?? DateTime.MinValue)
            : updates;

        target.Clear();
        foreach (SoftwareUpdate update in ordered)
        {
            bool selected = prior.TryGetValue(update.ArticleId ?? update.Title, out bool wasSelected)
                ? wasSelected
                : defaultSelected;
            // Never pre-tick a non-removable update in Installed scope (can't be removed by any engine).
            if (scope == UpdateScope.Installed && !update.IsUninstallable)
            {
                selected = false;
            }

            target.Add(new SelectableUpdate(update, selected));
        }
    }

    /// <summary>
    /// Fills <see cref="SelectableUpdate.CatalogSizeBytes"/> from the Microsoft Update Catalog, but ONLY for the
    /// rows whose WUA <c>MaxDownloadSize</c> is implausibly large — the inflated express-CU case
    /// (<see cref="UpdateSizeResolver.NeedsCatalogLookup"/>). Every other row already shows its real WUA size with
    /// no network call, so the catalog (and its jump-box TLS dependency) is touched only for the handful of rows
    /// that need it. One lookup per unique KB+architecture (the shared service caches across machines and tabs);
    /// the result is applied to whatever rows currently carry that KB, so a re-scan that rebuilt the list still
    /// gets the cached size. Display-only — touches no install/reboot path. The service swallows catalog failures
    /// to null (→ dash); this wrapper guards the unexpected so a fire-and-forget never crashes the app.
    /// </summary>
    private async Task ResolveCatalogSizesAsync(Computer computer, UpdateScope scope)
    {
        try
        {
            ObservableCollection<SelectableUpdate> target = scope == UpdateScope.Installed
                ? computer.InstalledUpdates
                : computer.ApplicableUpdates;

            // Distinct (KB, arch) pairs to look up — ONLY rows with an absurd MaxDownloadSize (express CUs);
            // arch is derived best-effort from the update title. No absurd rows ⇒ no catalog traffic at all.
            var lookups = target
                .Where(u => !string.IsNullOrWhiteSpace(u.Kb)
                            && UpdateSizeResolver.NeedsCatalogLookup(u.Update.MaxDownloadSizeBytes))
                .Select(u => (Kb: u.Kb!, Arch: UpdateSizeResolver.ArchFromTitle(u.Title)))
                .Distinct()
                .ToList();

            foreach ((string kb, string? arch) in lookups)
            {
                // No ConfigureAwait(false): ApplyStatus (our caller) runs on the UI thread, so the continuation
                // resumes there and setting the observable below is thread-safe — the same invariant ApplyStatus
                // already relies on when it writes bound properties directly.
                long? bytes = await _catalogSize.GetSizeBytesAsync(kb, arch);
                if (bytes is null)
                {
                    continue;
                }

                // Apply to the CURRENT rows for this KB+arch — the list may have been replaced by a newer scan
                // while the lookup was in flight (the collection instance is stable; only its contents change).
                foreach (SelectableUpdate u in target)
                {
                    if (string.Equals(u.Kb, kb, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(UpdateSizeResolver.ArchFromTitle(u.Title), arch, StringComparison.Ordinal))
                    {
                        u.CatalogSizeBytes = bytes;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Catalog sizing is a display nicety; never let a fire-and-forget failure escape.
            _activity.Warn(computer.Name, $"Couldn't resolve catalog update sizes. {ex.Message}");
        }
    }

    private async Task PingRowAsync(Computer computer, CancellationToken token)
    {
        computer.LastError = null;
        computer.LastStatus = "Pinging…";
        try
        {
            (bool online, string? error, PingErrorKind kind) = await ProbeReachabilityAsync(computer, token);
            computer.IsOnline = online;
            // A name-resolution failure IS the offline state, not an error — a calm status and an empty
            // error cell (keeping it out of the Errors filter). The raw reason still goes to the activity
            // log below. Any other offline reason keeps its scary error text.
            computer.LastStatus = online ? "Online" : kind == PingErrorKind.NameResolution ? OfflineNameNoResolveStatus : "Offline";
            computer.LastError = online || kind == PingErrorKind.NameResolution ? null : error;
            if (online)
            {
                // If the monitor was stopped while this box was down, a stale "Offline since …" reboot
                // message can linger; a confirmed-online ping clears it so it doesn't contradict the green dot.
                if (computer.RebootMessage is { } rm && rm.StartsWith("Offline since", StringComparison.Ordinal))
                {
                    computer.RebootMessage = null;
                }

                _activity.Info(computer.Name, "Ping: online");
            }
            else
            {
                _activity.Warn(computer.Name, $"Ping: offline — {error}");
            }
        }
        catch (OperationCanceledException)
        {
            computer.LastStatus = "Cancelled";
            throw;
        }
    }

    /// <summary>
    /// Determines reachability: ICMP first, then — only if ICMP fails AND explicit credentials
    /// are stored — an authenticated WMI/DCOM probe (many servers block ping but answer WMI).
    /// Returns whether the host is online, the reason when offline, and the typed <see cref="PingErrorKind"/>
    /// describing THAT reason string — NameResolution only when the returned text is the ping's own
    /// name-doesn't-resolve failure, so a caller can treat that one case as a calm offline. Any other
    /// offline text (a WMI probe error, an exception message) is Other and stays a real error. Only
    /// cancellation throws.
    /// </summary>
    private async Task<(bool Online, string? Error, PingErrorKind ErrorKind)> ProbeReachabilityAsync(Computer computer, CancellationToken token)
    {
        PingResult ping = await _pinger.PingAsync(computer.Name, PingTimeoutMs, token);
        if (ping.IsOnline)
        {
            return (true, null, PingErrorKind.Other);
        }

        if (_credentials.Current is null)
        {
            return (false, ping.Error, ping.ErrorKind);
        }

        try
        {
            ProbeResult probe = await _hostProbe.CanReachAsync(computer.Name, _credentials.Current, token);
            // The "WMI: …" probe text is not a ping name-resolution failure — keep it Other so it's never
            // suppressed. The kind stays NameResolution only when we fall back to the ping's own reason.
            return probe.Reachable
                ? (true, null, PingErrorKind.Other)
                : (false, probe.Error ?? ping.Error, probe.Error is null ? ping.ErrorKind : PingErrorKind.Other);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, ex.Message, PingErrorKind.Other);
        }
    }
}
