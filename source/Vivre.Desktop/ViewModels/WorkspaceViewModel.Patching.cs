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

// WorkspaceViewModel, split by job (2026-12-16 audit R10 step 1): Windows Update checklist, install and uninstall.
// Same class (C# partial); the reboot-primitive lines stay in WorkspaceViewModel.cs, the gate-manifested file.
public partial class WorkspaceViewModel
{
    // --- checklist enable-state tracking ----------------------------------
    // The Install/Uninstall buttons depend on which updates are ticked, but an individual
    // SelectableUpdate.IsSelected toggle raises no VM-level notification. Track the focused,
    // active-scope checklist and refresh the button enable-state when its items toggle or the
    // collection is repopulated by a scan.

    private ObservableCollection<SelectableUpdate>? _trackedChecklist;

    private void RetrackChecklist()
    {
        if (_trackedChecklist is not null)
        {
            _trackedChecklist.CollectionChanged -= OnChecklistCollectionChanged;
            foreach (SelectableUpdate u in _trackedChecklist)
            {
                u.PropertyChanged -= OnChecklistItemChanged;
            }
        }

        _trackedChecklist = FocusedActiveUpdates;

        if (_trackedChecklist is not null)
        {
            _trackedChecklist.CollectionChanged += OnChecklistCollectionChanged;
            foreach (SelectableUpdate u in _trackedChecklist)
            {
                u.PropertyChanged += OnChecklistItemChanged;
            }
        }

        RefreshChecklistCommandState();
    }

    private void OnChecklistCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // A scan repopulates the collection (Clear + Add) — re-hook every item, then refresh.
        if (_trackedChecklist is not null)
        {
            foreach (SelectableUpdate u in _trackedChecklist)
            {
                u.PropertyChanged -= OnChecklistItemChanged;
                u.PropertyChanged += OnChecklistItemChanged;
            }
        }

        RefreshChecklistCommandState();
        // Re-evaluate session-install summary when the list is replaced by a fresh scan.
        OnPropertyChanged(nameof(FocusedSessionInstalledCount));
        OnPropertyChanged(nameof(FocusedSessionRebootPending));
    }

    private void OnChecklistItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectableUpdate.IsSelected))
        {
            RefreshChecklistCommandState();
        }
        else if (e.PropertyName == nameof(SelectableUpdate.InstalledThisSession)
              || e.PropertyName == nameof(SelectableUpdate.InstalledThisSessionRebootPending))
        {
            OnPropertyChanged(nameof(FocusedSessionInstalledCount));
            OnPropertyChanged(nameof(FocusedSessionRebootPending));
        }
    }

    private void RefreshChecklistCommandState()
    {
        InstallCheckedCommand.NotifyCanExecuteChanged();
        UninstallCheckedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanInstallChecked));
        OnPropertyChanged(nameof(CanUninstallChecked));
    }

    /// <summary>Cancels the running sweep and halts continuous monitoring (the Monitor toggle restarts it).</summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        // Cancel every running operation (there may be several overlapping — e.g. an install on one
        // machine and a scan on another). BeginStop in the PS host makes each cancel non-blocking.
        foreach (CancellationTokenSource cts in _activeCts.ToArray())
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Finished between the snapshot and here — nothing to cancel.
            }
        }

        IsMonitoring = false;

        // Recover any ORPHANED in-flight rows — a transient working state with no live operation holding
        // them (e.g. stranded by a prior fault). Rows a running op still holds are left to that op's own
        // cancellation (it sets "Cancelled"); these stragglers would otherwise sit in "Scanning" forever,
        // making restart the only escape. This is what makes Stop a genuine recovery, not just a cancel.
        foreach (Computer c in Computers)
        {
            if (!_heldRows.ContainsKey(c.Name) &&
                c.PatchState is PatchState.Scanning or PatchState.Downloading or PatchState.Installing or PatchState.Uninstalling)
            {
                c.UpdatePhase = PatchPhase.Idle.ToString();
                c.UpdateMessage = "Stopped";
                c.IsPatching = false; // clear the independent latch too, or the row stays locked out of scan/install
            }
        }

        StopCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Registers a new running operation: tracks its CTS (so Stop cancels it), optionally
    /// registers target rows in the row registry, and flips busy on. IsBusy stays on until the last
    /// concurrent op ends.</summary>
    /// <param name="label">Short human label for the sweep, e.g. "Checking vitals" (used by <see cref="SweepStatus"/>).</param>
    /// <param name="eligibleRows">The rows this operation will run on (already eligibility-filtered).</param>
    /// <param name="registerRows">When false (passive mode), rows are NOT added to <see cref="_heldRows"/> —
    /// the operation participates in narration and is Stop-cancellable, but it does not block any other op.</param>
    /// <param name="suppressMonitor">When true, the operation's rows are registered in <see cref="_monitorSkipRows"/>
    /// so the monitor skips them. Set ONLY by passive ops that write monitor-owned fields (LastStatus/LastError) —
    /// active ops already exclude their rows via <see cref="_heldRows"/>, so this is redundant for them.</param>
    private (CancellationTokenSource Cts, OperationRecord Record) BeginOperation(string? label, IReadOnlyList<Computer> eligibleRows, bool registerRows = true, bool suppressMonitor = false)
    {
        var cts = new CancellationTokenSource();
        _activeCts.Add(cts);

        var record = new OperationRecord(label ?? string.Empty, eligibleRows.Count);
        _activeOps.Add(record);

        // Register each eligible row in the held-rows dictionary so concurrent ops can detect conflicts.
        // Passive operations skip this — they must not block or be blocked by other sweeps.
        if (registerRows)
        {
            foreach (Computer row in eligibleRows)
            {
                _heldRows[row.Name] = record;
            }
        }

        // A passive op that writes monitor-owned fields (LastStatus/LastError) registers its rows here so
        // the monitor skips them — active ops don't need this (their rows are already held via _heldRows).
        if (suppressMonitor)
        {
            foreach (Computer row in eligibleRows)
            {
                _monitorSkipRows[row.Name] = record;
            }
        }

        // Start the narration timer on the first op; subsequent ops just join the existing tick.
        if (_activeCts.Count == 1)
        {
            // 1 s ticker: re-evaluates SweepStatus (elapsed + counter) and the fleet band elapsed, so the
            // clock advances smoothly and the N/M counter keeps pace with completing rows.
            _sweepNarrationTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _sweepNarrationTimer.Tick -= OnSweepNarrationTick;
            _sweepNarrationTimer.Tick += OnSweepNarrationTick;
            _sweepNarrationTimer.Start();
        }

        IsBusy = true;

        // Notify commands that depend on free-row availability (a new op may have consumed the last free rows).
        RaiseCanExecuteForSweepCommands();

        return (cts, record);
    }

    /// <summary>Increments the per-row completion counter for the given operation record. Call from any thread (uses Interlocked).</summary>
    private static void IncrementSweepCompleted(OperationRecord record)
    {
        Interlocked.Increment(ref record._completed);
    }

    private void OnSweepNarrationTick(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(SweepStatus));
        OnPropertyChanged(nameof(IsVitalsSweepRunning));
        OnPropertyChanged(nameof(FleetElapsed));
        OnPropertyChanged(nameof(FleetNofM));
    }

    /// <summary>Retires an operation; releases its held rows, clears busy and sweep narration when none remain.</summary>
    private void EndOperation(CancellationTokenSource cts, OperationRecord record)
    {
        int idx = _activeCts.IndexOf(cts);
        if (idx >= 0)
        {
            _activeCts.RemoveAt(idx);
            _activeOps.RemoveAt(idx);
        }

        cts.Dispose();

        // Release every row this operation held (in finally — all exit paths call EndOperation).
        foreach (KeyValuePair<string, OperationRecord> kv in _heldRows.ToList())
        {
            if (ReferenceEquals(kv.Value, record))
            {
                _heldRows.Remove(kv.Key);
            }
        }

        // Release any monitor-skip entries this operation registered (passive ops only; see BeginOperation).
        foreach (KeyValuePair<string, OperationRecord> kv in _monitorSkipRows.ToList())
        {
            if (ReferenceEquals(kv.Value, record))
            {
                _monitorSkipRows.Remove(kv.Key);
            }
        }

        // Notify commands that free rows are available again.
        RaiseCanExecuteForSweepCommands();

        if (_activeCts.Count == 0)
        {
            // Stop narration timer and clear sweep state.
            if (_sweepNarrationTimer is { } st)
            {
                st.Stop();
                st.Tick -= OnSweepNarrationTick;
            }

            // M11: arm the 3-second hold-open so the fleet band lingers after completion.
            _fleetBandHeld = true;
            _fleetBandHoldTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _fleetBandHoldTimer.Stop();
            _fleetBandHoldTimer.Tick -= OnFleetBandHoldTick;
            _fleetBandHoldTimer.Tick += OnFleetBandHoldTick;
            _fleetBandHoldTimer.Start();

            IsBusy = false;

            // Refresh all narration/fleet properties now that the last op ended.
            OnPropertyChanged(nameof(SweepStatus));
            OnPropertyChanged(nameof(IsVitalsSweepRunning));
            OnPropertyChanged(nameof(FleetElapsed));
            OnPropertyChanged(nameof(FleetNofM));
            OnPropertyChanged(nameof(IsPatchOperationOrFleetHeld));
            OnPropertyChanged(nameof(StopTooltip));
        }
        else
        {
            // Still busy — refresh narration for the ops that remain.
            OnPropertyChanged(nameof(SweepStatus));
            OnPropertyChanged(nameof(IsVitalsSweepRunning));
            OnPropertyChanged(nameof(FleetElapsed));
            OnPropertyChanged(nameof(FleetNofM));
            OnPropertyChanged(nameof(StopTooltip));
        }
    }

    /// <summary>Raises CanExecuteChanged for every command that depends on free-row availability,
    /// and re-evaluates the computed CanInstallAll / StopTooltip properties.</summary>
    private void RaiseCanExecuteForSweepCommands()
    {
        PingAllCommand.NotifyCanExecuteChanged();
        PingOfflineCommand.NotifyCanExecuteChanged();
        CheckAllCommand.NotifyCanExecuteChanged();
        CheckVitalsCommand.NotifyCanExecuteChanged();
        ScanUpdatesCommand.NotifyCanExecuteChanged();
        InstallUpdatesCommand.NotifyCanExecuteChanged();
        InstallCheckedCommand.NotifyCanExecuteChanged();
        UninstallCheckedCommand.NotifyCanExecuteChanged();
        ScanFocusedCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        ScanTargetCommand.NotifyCanExecuteChanged();
        InstallTargetCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanInstallAll));
        OnPropertyChanged(nameof(CanInstallChecked));
        OnPropertyChanged(nameof(CanUninstallChecked));
        OnPropertyChanged(nameof(CanActOnSelection));
        OnPropertyChanged(nameof(StopTooltip));
    }

    private void OnFleetBandHoldTick(object? sender, EventArgs e)
    {
        _fleetBandHoldTimer?.Stop();
        _fleetBandHeld = false;
        OnPropertyChanged(nameof(IsPatchOperationOrFleetHeld));
    }

    private bool _disposed;

    /// <summary>Releases the tab's background work when it's closed (and on app shutdown): cancels every
    /// in-flight operation and the continuous monitor loop, and disposes the monitor cancellation source.
    /// The scan/install/vitals SemaphoreSlim throttles are intentionally NOT disposed — a sweep just
    /// cancelled here may still call Release() as it unwinds, and they hold no unmanaged handle (we only use
    /// WaitAsync/Release, never AvailableWaitHandle), so the GC reclaims them safely once the work finishes.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _directoryLabelCts.Cancel();
        _directoryLabelCts.Dispose();
        _directoryLabelPending.Clear();
        Stop();                 // cancels every active operation and flips IsMonitoring off (disposing _monitorCts)
        _monitorCts?.Dispose(); // belt-and-suspenders: covers the case where monitoring was already off
        _monitorCts = null;
        ((INotifyCollectionChanged)_computersView).CollectionChanged -= OnVisibleRowsChanged;

        if (_filterDebounceTimer is { } filterTimer)
        {
            filterTimer.Stop();
            filterTimer.Tick -= OnFilterDebounceTick;
            _filterDebounceTimer = null;
        }

        if (_sweepNarrationTimer is { } st)
        {
            st.Stop();
            st.Tick -= OnSweepNarrationTick;
            _sweepNarrationTimer = null;
        }

        if (_fleetBandHoldTimer is { } fbt)
        {
            fbt.Stop();
            fbt.Tick -= OnFleetBandHoldTick;
            _fleetBandHoldTimer = null;
        }

        if (_fleetRecomputeTimer is { } frt)
        {
            frt.Stop();
            frt.Tick -= OnFleetRecomputeTick;
            _fleetRecomputeTimer = null;
        }

        // Defensive: drop the collection, per-row, focus, and checklist subscriptions wired up in the
        // constructor and as rows/focus change. These are tab-local cycles the GC can already reclaim once
        // the tab is unreferenced, so they aren't a live leak — but unhooking them here is the same hygiene
        // as the view/timer unsubscribes above, and mirrors RetrackChecklist's own teardown.
        Computers.CollectionChanged -= OnComputersChanged;
        foreach (Computer c in _subscribedComputers)
        {
            c.PropertyChanged -= OnComputerStateChanged;
        }
        _subscribedComputers.Clear();

        if (FocusedComputer is { } focused)
        {
            focused.PropertyChanged -= OnFocusedComputerPropertyChanged;
        }

        if (_trackedChecklist is not null)
        {
            _trackedChecklist.CollectionChanged -= OnChecklistCollectionChanged;
            foreach (SelectableUpdate u in _trackedChecklist)
            {
                u.PropertyChanged -= OnChecklistItemChanged;
            }

            _trackedChecklist = null;
        }
    }

    /// <summary>An offline row that a running operation still owns (held by a sweep, mid-install/uninstall,
    /// or suppressed for a client action) — e.g. a box that reads offline because it is mid-reboot.
    /// Remove offline keeps these.</summary>
    private bool IsOfflineRowInUse(Computer c) => IsRowBusy(c) || c.IsPatching || _monitorSkipRows.ContainsKey(c.Name);

    /// <summary>How many rows Remove offline would drop right now (offline and not in use).</summary>
    public int RemovableOfflineCount => Computers.Count(c => c.IsOnline == false && !IsOfflineRowInUse(c));

    /// <summary>Drops the offline rows from the grid, keeping any a running operation still owns.</summary>
    [RelayCommand]
    private void RemoveOffline()
    {
        var offline = Computers.Where(c => c.IsOnline == false).ToList();
        var removed = offline.Where(c => !IsOfflineRowInUse(c)).ToList();
        int kept = offline.Count - removed.Count;
        foreach (Computer computer in removed)
        {
            Computers.Remove(computer);
            SelectedComputers.Remove(computer);
            ForgetHostState(computer.Name);
        }

        if (FocusedComputer is { } focused && !Computers.Contains(focused))
        {
            FocusedComputer = null;
        }

        if (removed.Count > 0 || kept > 0)
        {
            string keptText = kept > 0 ? $"; kept {kept} still in use by a running operation" : string.Empty;
            _activity.Info(null, $"Removed {removed.Count} offline machine(s) from this tab{keptText}.");
        }

        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(HasSelection));
    }

    /// <summary>Clears the Command result column on every row.</summary>
    [RelayCommand]
    private void ClearResults()
    {
        foreach (Computer computer in Computers)
        {
            computer.CommandResult = null;
        }
    }

    /// <param name="passive">When true the eligibility filter and skip messages are skipped entirely —
    /// ALL rows in <paramref name="rows"/> participate regardless of the held-rows registry — and rows
    /// are NOT registered in <see cref="_heldRows"/> (so concurrent operations are never blocked by this
    /// sweep). A CTS is still created (Stop cancels it) and an <see cref="OperationRecord"/> is still
    /// registered (narration / N-of-M stays honest). Used for the custom-column fill, which is purely
    /// read-only and must not block or be blocked by any patch/scan/vitals operation on the same rows.</param>
    /// <param name="onBegin">Invoked once with the sweep's CTS right after it's created, so a caller can register it (custom-column fills track theirs so a column removal can cancel them).</param>
    private async Task RunSweepAsync(IReadOnlyList<Computer> rows, Func<Computer, CancellationToken, Task> operation, string? label = null, bool passive = false, Action<CancellationTokenSource>? onBegin = null)
    {
        // No targets at all (e.g. Ping All on an empty tab) → silent no-op, exactly as before the
        // registry existed. The zero-ELIGIBLE message below is for "all targets busy" only.
        if (rows.Count == 0) return;

        IReadOnlyList<Computer> eligible;

        if (passive)
        {
            // Passive mode: run on every supplied row without consulting or updating the registry.
            eligible = rows;
            _activity.Info(null, $"Started {label ?? "sweep"} on {eligible.Count} (passive)");
        }
        else
        {
            // Vitals/health/ping skips → CommandResult column.
            IReadOnlyList<Computer>? admitted = AdmitRows(rows, label ?? "sweep", static (row, message) => row.CommandResult = message);
            if (admitted is null)
            {
                return;
            }

            eligible = admitted;
        }

        (CancellationTokenSource cts, OperationRecord record) = BeginOperation(label, eligible, registerRows: !passive);
        onBegin?.Invoke(cts);
        try
        {
            Task work = Task.WhenAll(eligible.Select(row => WrapWithCompletion(operation, row, record, cts.Token)));
            await SweepPrimitives.AwaitUnlessStoppedAsync(work, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // User pressed Stop — finished rows keep their results.
        }
        finally
        {
            EndOperation(cts, record);
        }
    }

    /// <summary>Busy-row admission shared by <see cref="RunSweepAsync"/> and <see cref="RunPatchSweepAsync"/>:
    /// rows held by a running operation are skipped with a message in the caller's result column, written
    /// BEFORE BeginOperation so they are not in the new operation's set. Returns null (after a Warn) when
    /// every target is busy, so the caller starts nothing; otherwise logs the start line.</summary>
    private IReadOnlyList<Computer>? AdmitRows(IReadOnlyList<Computer> rows, string startLabel, Action<Computer, string> writeSkip)
    {
        SweepPrimitives.Admission admission = SweepPrimitives.Admit(
            rows, name => _heldRows.TryGetValue(name, out OperationRecord? holder) ? holder.Label : null);

        foreach ((Computer row, string blockingLabel) in admission.Skipped)
        {
            writeSkip(row, SweepPrimitives.Admission.SkipMessage(blockingLabel));
        }

        if (admission.Eligible.Count == 0)
        {
            _activity.Warn(null, admission.NothingStartedMessage);
            return null;
        }

        _activity.Info(null, admission.StartedMessage(startLabel));
        return admission.Eligible;
    }

    /// <summary>Wraps a per-row sweep task so the completion counter is incremented after it finishes
    /// (success or handled failure). The increment is thread-safe via <see cref="IncrementSweepCompleted"/>.
    /// Cancelled rows are NOT counted as completed — on Stop the counter freezes where it was rather than
    /// racing to N.</summary>
    private async Task WrapWithCompletion(Func<Computer, CancellationToken, Task> operation, Computer row, OperationRecord record, CancellationToken token)
    {
        bool cancelled = false;
        try
        {
            await operation(row, token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            throw;
        }
        finally
        {
            if (!cancelled) { IncrementSweepCompleted(record); }
        }
    }

    /// <summary>
    /// Like <see cref="RunSweepAsync"/> (shares Stop / IsBusy / the cancellation race) but
    /// bounded — installs are heavy, so each host runs under a <see cref="SemaphoreSlim"/>
    /// throttle and a per-host timeout so one stuck box never holds up the grid.
    /// </summary>
    /// <summary>Raised once when a Scan/Install/Uninstall sweep finishes (not on cancel).
    /// Carries the human summary AND the severity computed from real counts — the shell shows it as
    /// a tray balloon (unfocused) or the in-window completion bar (focused).</summary>
    public event Action<string, OperationSeverity>? OperationCompleted;

    /// <summary>Returns the semaphore to use as the install throttle, swapping to a fresh one if the
    /// operator has changed "Max simultaneous installs" in Settings since the last sweep. Called on the
    /// UI thread at sweep-start, so reference assignment is safe and no lock is needed.
    /// SAFE: in-flight sweeps captured the OLD semaphore at their start and keep using it — we never
    /// resize a live semaphore, so no in-flight slot accounting is disturbed. A brief overlap of an
    /// old sweep at the old cap and a new sweep at the new cap is acceptable; they use independent
    /// semaphores and the total concurrent load stays bounded.</summary>
    private SemaphoreSlim CurrentInstallThrottle()
    {
        int cap = ClampInstallCap(_appSettings.Load().MaxSimultaneousInstalls);
        if (cap != _patchThrottleCap)
        {
            // Operator changed "Max simultaneous installs". Swap to a fresh semaphore at the new cap.
            // SAFE: in-flight sweeps captured the OLD semaphore (it's passed BY REFERENCE into
            // RunPatchSweepAsync at their start) and keep using it — we never resize a live semaphore,
            // so no in-flight slot accounting is disturbed. Sweeps started AFTER the change use the new
            // cap. Reference assignment is atomic and this runs on the UI thread at sweep-start, so no
            // torn read. (A brief overlap of an old sweep at the old cap + a new sweep at the new cap is
            // acceptable and bounded — they use independent semaphores.)
            _patchThrottle = new SemaphoreSlim(cap);
            _patchThrottleCap = cap;
        }

        return _patchThrottle;
    }

    private async Task RunPatchSweepAsync(
        IReadOnlyList<Computer> rows,
        Func<Computer, CancellationToken, Task> operation,
        string? operationLabel = null,
        SemaphoreSlim? throttle = null,
        TimeSpan? perHostTimeout = null)
    {
        // Scans pass the high scan throttle; install/uninstall default to the current install cap.
        throttle ??= CurrentInstallThrottle();
        // Per-host timeout by sweep type: Install/Uninstall, 2016 Install CU and Clean up pass INFINITE (the lane's
        // silence watchdog is their safety net — see InstallUpdatesAsync's remarks); the Reboot Wave passes
        // its own hard cap; Scan and the rest default to the shared PatchOptions timeout so a hung box
        // can't pin the grid.
        TimeSpan hostTimeout = perHostTimeout ?? _patchOptions.PerHostTimeout;

        // Derive a sweep narration label from the operation type so the ProgressRing isn't silent.
        string? narrationLabel = operationLabel switch
        {
            "Scan" => "Scanning for updates",
            "Install" => "Installing updates",
            "Uninstall" => "Uninstalling updates",
            "Schedule" => "Scheduling install",
            _ => operationLabel,
        };

        // No targets at all → silent no-op (mirrors RunSweepAsync; the zero-eligible message
        // below is reserved for "all targets busy").
        if (rows.Count == 0) return;

        // Patch-lane skips → UpdateMessage column.
        IReadOnlyList<Computer>? eligible = AdmitRows(rows, operationLabel ?? "operation", static (row, message) => row.UpdateMessage = message);
        if (eligible is null)
        {
            return;
        }

        (CancellationTokenSource cts, OperationRecord record) = BeginOperation(narrationLabel, eligible);
        bool cancelled = false;
        try
        {
            Task work = Task.WhenAll(eligible.Select(row => RunOnePatchHostAsync(row, operation, throttle, record, hostTimeout, cts.Token)));
            cancelled = !await SweepPrimitives.AwaitUnlessStoppedAsync(work, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Stop pressed — finished/in-flight rows keep their results.
            cancelled = true;
        }
        finally
        {
            EndOperation(cts, record);
        }

        // One completion signal per sweep (not per row), only for a real finish.
        if (!cancelled && operationLabel is not null)
        {
            (string summary, OperationSeverity severity) = BuildCompletionSummary(operationLabel, eligible);
            OperationCompleted?.Invoke(summary, severity);
        }
    }

    private static (string Summary, OperationSeverity Severity) BuildCompletionSummary(string label, IReadOnlyList<Computer> rows)
    {
        if (string.Equals(label, "Schedule", StringComparison.Ordinal))
        {
            int scheduled = rows.Count(r => r.ScheduledNextRun is not null);
            int errs = rows.Count(r => r.PatchState == PatchState.Error);
            string s = $"Scheduled {scheduled} machine(s)";
            if (errs > 0) s += $", {errs} failed — see Activity log";
            // All scheduled = Success; any error = Warning (partial).
            OperationSeverity sev = errs == 0 ? OperationSeverity.Success : OperationSeverity.Warning;
            return (s, sev);
        }

        if (string.Equals(label, "Scan", StringComparison.Ordinal))
        {
            // A scan leaves EVERY machine in PatchState.Available (that's just "scan done") — so
            // count the ones that actually found updates by their update count, not the state.
            int avail = rows.Count(r => r.UpdatesAvailable > 0);
            int errs = rows.Count(r => r.PatchState == PatchState.Error);
            string s = $"Scan finished — {rows.Count} machine(s)";
            if (avail > 0) s += $", {avail} with updates";
            if (errs > 0) s += $", {errs} failed — see Activity log";
            OperationSeverity sev = errs == 0 ? OperationSeverity.Success
                : errs == rows.Count ? OperationSeverity.Error
                : OperationSeverity.Warning;
            return (s, sev);
        }

        // 2016 lane — Stage: the two-bucket result the operator asked for. A staged box ends amber
        // (RebootPending); an already-current box ends green (Done). Both are successes — only Error is red.
        if (string.Equals(label, "Install CU", StringComparison.Ordinal))
        {
            int staged = rows.Count(r => r.PatchState == PatchState.RebootPending);
            int current = rows.Count(r => r.PatchState == PatchState.Done);
            int errs = rows.Count(r => r.PatchState == PatchState.Error);
            var bits = new List<string>(3);
            if (staged > 0) bits.Add($"{staged} CU installed — reboot needed (Reboot & verify)");
            if (current > 0) bits.Add($"{current} already current");
            if (errs > 0) bits.Add($"{errs} failed");
            string s = bits.Count > 0 ? $"Install CU finished — {string.Join(", ", bits)}" : "Install CU finished";
            if (errs > 0) s += " — see Activity log";
            OperationSeverity sev = errs == 0 ? OperationSeverity.Success
                : (staged > 0 || current > 0) ? OperationSeverity.Warning
                : OperationSeverity.Error;
            return (s, sev);
        }

        // 2016 lane — Clean up / Reboot Wave / Verify: a simple done/failed tally (reboot-pending rows are
        // still mid-commit during a wave, so they count as neither yet).
        if (label is "Clean up" or "Reboot & verify" or "Verify")
        {
            int ok = rows.Count(r => r.PatchState == PatchState.Done);
            int unverified = rows.Count(r => r.PatchState == PatchState.Unverified);
            int errs = rows.Count(r => r.PatchState == PatchState.Error);
            string s = $"{label} finished — {ok} ok";
            if (unverified > 0) s += $", {unverified} unverified — re-check";
            if (errs > 0) s += $", {errs} failed — see Activity log";
            // Unverified isn't a clean success (we couldn't confirm the box) — downgrade to Warning.
            OperationSeverity sev = errs == 0 && unverified == 0 ? OperationSeverity.Success
                : (ok > 0 || unverified > 0) ? OperationSeverity.Warning
                : OperationSeverity.Error;
            return (s, sev);
        }

        // Install / Uninstall: compute real counts to drive severity. In a mixed "Install all" the reboot
        // bucket splits — a 2016 box at RebootPending was STAGED (awaiting the Reboot Wave), a non-2016 box
        // genuinely needs a reboot — so the operator sees the two outcomes distinctly (installed vs staged).
        int done = rows.Count(r => r.PatchState == PatchState.Done);
        int staged2016 = rows.Count(r => r.PatchState == PatchState.RebootPending && LcuRouting.Is2016(r.OsBuild));
        int needReboot = rows.Count(r => r.PatchState == PatchState.RebootPending && !LcuRouting.Is2016(r.OsBuild));
        int unverifiedInstall = rows.Count(r => r.PatchState == PatchState.Unverified);
        int failed = rows.Count(r => r.PatchState == PatchState.Error);
        var parts = new List<string> { $"{done} installed" };
        if (staged2016 > 0) parts.Add($"{staged2016} CU installed — reboot needed (Reboot & verify)");
        if (needReboot > 0) parts.Add($"{needReboot} need a reboot — use Reboot & verify");
        if (unverifiedInstall > 0) parts.Add($"{unverifiedInstall} unverified — re-check");
        if (failed > 0) parts.Add($"{failed} failed");
        string summary = $"{label} finished — " + string.Join(", ", parts);
        if (failed > 0) summary += " — see Activity log";

        // Any failure at all = Error severity unless something also succeeded (partial = Warning); all
        // failed with nothing installed/staged/reboot = Error.
        OperationSeverity severity;
        if (failed == 0 && unverifiedInstall == 0)
        {
            severity = OperationSeverity.Success;
        }
        else if (done > 0 || staged2016 > 0 || needReboot > 0 || unverifiedInstall > 0)
        {
            severity = OperationSeverity.Warning; // partial / unconfirmed
        }
        else
        {
            severity = OperationSeverity.Error; // all failed
        }

        return (summary, severity);
    }

    private async Task RunOnePatchHostAsync(
        Computer row,
        Func<Computer, CancellationToken, Task> operation,
        SemaphoreSlim throttle,
        OperationRecord record,
        TimeSpan hostTimeout,
        CancellationToken token)
    {
        // No ConfigureAwait(false): the per-row operation writes data-bound Computer state (PatchState is a
        // live-filtering grid property), so its continuations MUST resume on the captured UI context.
        // Stripping the SynchronizationContext here — as ConfigureAwait(false) did — made ApplyStatus run on
        // a thread-pool thread under throttle contention (a large fleet), which threw "the calling thread
        // cannot access this object" on the live CollectionView and orphaned the rest of the sweep.
        await throttle.WaitAsync(token);
        try
        {
            using var perHost = SweepPrimitives.PerHostBudget(token, hostTimeout);
            try
            {
                await operation(row, perHost.Token);
            }
            catch (OperationCanceledException) when (perHost.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // Per-host timeout (not a user Stop): surface it, release the slot, and let the rest of the
                // sweep continue — a box never stays stuck in its transient (e.g. Scanning) state.
                row.UpdateError = $"Timed out after {FormatDownDuration(hostTimeout)}";
                row.UpdateMessage = "Timed out";
                row.UpdatePhase = PatchPhase.Error.ToString();
                _activity.Error(row.Name, row.UpdateError);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A per-row operation threw unexpectedly (transport/threading fault, a crashing callback).
                // NEVER let it fault the whole Task.WhenAll or strand this box in a transient state: mark it
                // failed and move on, so one bad box can't orphan the other 100+ in the sweep.
                row.UpdateError = ex.Message;
                row.UpdateMessage = "Failed";
                row.UpdatePhase = PatchPhase.Error.ToString();
                _activity.Error(row.Name, $"{(string.IsNullOrEmpty(record.Label) ? "Operation" : record.Label)} failed on {row.Name} — {ex.Message}");
            }
        }
        finally
        {
            throttle.Release();
            IncrementSweepCompleted(record); // count this host done regardless of outcome

            // Release THIS row from the held set the moment its own work finishes — don't wait for the
            // whole sweep's EndOperation (which only fires after Task.WhenAll, i.e. behind the SLOWEST box).
            // So a box that finishes early is immediately eligible for Reboot & verify or a new scan, and
            // the fleet's Scan/Install commands re-enable (CanStartSweep → HasFreeRows) as rows free instead
            // of staying disabled behind the slowest box. Safe: this finally runs on the UI thread (no
            // ConfigureAwait(false) on the awaits above — same invariant ApplyStatus relies on), so it never
            // races EndOperation (also UI-thread). ReferenceEquals guards against releasing a row that some
            // LATER operation now holds (the eligibility filter prevents that today, but it keeps the release
            // correct regardless). EndOperation's batch sweep stays as the safety-net for rows that never ran
            // (e.g. a sweep cancelled before a queued row started).
            if (_heldRows.TryGetValue(row.Name, out OperationRecord? holder) && ReferenceEquals(holder, record))
            {
                _heldRows.Remove(row.Name);
                RaiseCanExecuteForSweepCommands();
            }
        }
    }

    /// <summary>The calm "retrying" row state shown between transient WU reach retries — deliberately a
    /// quiet working state, NOT an error, so the operator sees nothing alarming while the silent
    /// re-dispatch runs. (<see cref="TransientRetryRunner"/> calls this before each backoff pause.)</summary>
    private static void SetTransientRetryingState(Computer computer, int retryNumber)
    {
        // CALLED OFF THE UI THREAD. This is the onRetrying callback TransientRetryRunner.RunAsync invokes
        // AFTER `await attempt(...).ConfigureAwait(false)`, so it runs on a thread-pool thread — NOT on the
        // sweep's UI continuation. UpdatePhase is a live-filtered grid property (PatchState derives from it),
        // and writing it off the UI thread re-shapes the live CollectionView on the writing thread → throws
        // "the calling thread cannot access this object" (this was the live v1.13.0 crash on a transient
        // retry, install AND scan). Unlike progress.Report — which the UI-built Progress<T> marshals for us —
        // a direct callback does NOT marshal, so we marshal here. Inline when already on the UI thread (or no
        // Application, e.g. unit tests).
        Dispatcher? dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ApplyTransientRetryingState(computer, retryNumber);
        }
        else
        {
            dispatcher.InvokeAsync(() => ApplyTransientRetryingState(computer, retryNumber));
        }
    }

    private static void ApplyTransientRetryingState(Computer computer, int retryNumber)
    {
        computer.UpdateError = null;
        computer.UpdateProgress = null;
        computer.UpdatePhase = PatchPhase.Scanning.ToString(); // blue "working" — never the red Error pill
        computer.UpdateMessage = $"Couldn't reach Windows Update — retrying ({retryNumber}/{MaxTransientRetries})…";
    }

    /// <summary>The honest, actionable message for an exhausted transient reach failure: names the HRESULT
    /// and the try count, never a bare code, and NEVER reads as "up to date".</summary>
    private static string BuildUnreachableMessage(string lastTransientMessage)
    {
        string code = TransientWuaError.FirstTransientToken(lastTransientMessage) ?? "transient network error";
        int tries = MaxTransientRetries + 1;
        return $"Couldn't reach Windows Update ({code}) after {tries} tries — likely a transient network issue, try again.";
    }

    private async Task ScanRowAsync(Computer computer, CancellationToken token)
    {
        // Never scan a row that's mid-install/uninstall — a scan would overwrite its live phase,
        // message and progress and clear its checklist. Leave the in-flight operation untouched.
        if (computer.IsPatching)
        {
            _activity.Info(computer.Name, "Scan skipped — an update operation is in progress on this machine.");
            return;
        }

        // Reachability gate: a WUA scan over WinRM/SMB against a box that's simply offline (powered off /
        // ping-down) only yields a scary "Can't reach over WinRM or SMB" remoting error. Short-circuit to a
        // calm "Offline" — for an explicit operator scan too (an offline box is offline either way). A
        // reachable box (even ping-only/unmanageable) is NOT short-circuited: its scan runs and surfaces the
        // honest remoting error. IsOnline null (never probed) → probe first so a null can neither slip a
        // doomed attempt through nor skip a scan without evidence the box is actually down.
        bool? reachable = computer.IsOnline;
        if (reachable is null)
        {
            (bool online, _, _) = await ProbeReachabilityAsync(computer, token);
            reachable = online;
            computer.IsOnline = online;
            computer.LastStatus = online ? "Online" : "Offline";
        }
        if (ReachabilityGating.ScanShouldShortCircuitOffline(reachable))
        {
            computer.UpdateError = null;
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Offline";
            return;
        }

        // A new operation supersedes any lingering past-event reboot notice (it has no other clearer, so it
        // would otherwise linger in the Reboot-message column across this unrelated op). Current-state notices
        // ("Offline since…" / "WinRM temporarily unavailable…") keep their own clearers — see RebootMessageText.
        if (RebootMessageText.IsTransientRebootNotice(computer.RebootMessage)) { computer.RebootMessage = null; }
        computer.UpdateError = null;
        computer.UpdateProgress = null;
        computer.UpdatePhase = PatchPhase.Scanning.ToString();
        computer.UpdateMessage = "Scanning…";
        // Freeze this scan's settings through retries/fallback and result processing; later UI
        // changes apply to subsequent scans, not an operation already dispatched.
        PatchOptions scanOptions = _patchOptions.Clone();
        UpdateScope scopeAtScan = scanOptions.Scope;
        try
        {
            // A transient WU reach hiccup (the proven SLS 0x80072EE2 timeout) re-runs the whole scan
            // silently, up to the retry budget; an exhausted reach failure resolves to an honest
            // "couldn't reach WU" state (never a false "up to date"), and a terminal error surfaces at once.
            HostPatchStatus status = await TransientRetryRunner.RunAsync(
                attempt: async ct =>
                {
                    // Each attempt gets its OWN fresh 5-min budget (linked to the operation token), so a
                    // slow/hung attempt is bounded independently rather than eating one shared budget across
                    // all attempts + backoffs. A per-attempt timeout (NOT a user Stop) is a reach failure →
                    // surface it as transient (HRESULT 0x80240438) so the runner retries; if every attempt
                    // times out it resolves to the honest "Can't reach WU" state — never a silent give-up.
                    using var attemptCts = SweepPrimitives.PerHostBudget(ct, TimeSpan.FromSeconds(ScanAttemptTimeoutSeconds));
                    try
                    {
                        return await _patch.ScanAsync(computer.Name, scanOptions, _credentials.Current, attemptCts.Token);
                    }
                    catch (OperationCanceledException) when (attemptCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        return HostPatchStatus.Failed(
                            $"Windows Update scan didn't respond within {ScanAttemptTimeoutSeconds}s (HRESULT 0x80240438) — the update source wasn't fully reached.");
                    }
                },
                maxRetries: MaxTransientRetries,
                delay: TransientBackoffDelayAsync,
                // INVARIANT: a callback handed to a Core runner (onRetrying/buildExhausted/attempt) runs on
                // the runner's post-ConfigureAwait(false) context — a thread-pool thread, NOT this UI sweep
                // continuation — so it must NOT write UI-bound/live-filtered state directly; route via the
                // UI-built IProgress or marshal. SetTransientRetryingState marshals to the Dispatcher itself.
                onRetrying: n => SetTransientRetryingState(computer, n),
                buildExhausted: msg => HostPatchStatus.Unreachable(BuildUnreachableMessage(msg)),
                token);
            ApplyStatus(computer, status, scopeAtScan);
            // A scan that got a real answer proves the box's OS responded over WinRM/SMB (managed) — as
            // opposed to the "Can't reach over WinRM or SMB" both-transports-down failure (Phase.Error).
            // Mark it so a later reboot/drop shows the "waiting for it to come back" tracking (case 2).
            if (status.Phase is not PatchPhase.Error) { computer.WasConfirmedOnline = true; }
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
            computer.UpdateMessage = "Scan failed";
            computer.UpdatePhase = PatchPhase.Error.ToString();
            _activity.Error(computer.Name, $"Scan failed — {ex.Message}");
        }
    }

    /// <summary>
    /// Per-host uninstall — same shape as <see cref="InstallRowAsync"/> but only ever runs when
    /// there's an explicit selection of uninstallable updates (no "uninstall everything by default"
    /// fallback). Per-host clone of the shared options carries the KB list and Scope=Installed.
    /// </summary>
    private async Task UninstallRowAsync(Computer computer, CancellationToken token)
    {
        if (computer.IsPatching)
        {
            return;
        }

        if (computer.InstalledUpdates.Count == 0
            || !computer.InstalledUpdates.Any(u => u.IsSelected && u.IsUninstallable))
        {
            computer.UpdateError = null;
            computer.UpdateProgress = null;
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "No uninstallable updates selected";
            return;
        }

        string[] selectedKbs = [.. computer.InstalledUpdates
            .Where(u => u.IsSelected && u.IsUninstallable && !string.IsNullOrWhiteSpace(u.Kb))
            .Select(u => u.Kb!)];
        if (selectedKbs.Length == 0)
        {
            computer.UpdateError = null;
            computer.UpdateProgress = null;
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Selected updates have no KB id to target";
            return;
        }

        PatchOptions options = _patchOptions.Clone();
        options.Scope = UpdateScope.Installed;
        options.IncludeKbArticleIds = selectedKbs;

        // A new operation supersedes any lingering past-event reboot notice (see RebootMessageText / ScanRowAsync).
        if (RebootMessageText.IsTransientRebootNotice(computer.RebootMessage)) { computer.RebootMessage = null; }
        computer.IsPatching = true;
        computer.UpdateError = null;
        computer.UpdateProgress = 0;
        computer.UpdatePhase = PatchPhase.Scanning.ToString();
        computer.UpdateMessage = "Starting uninstall…";

        // Same late-line gate as InstallRowAsync: a line draining from the remote pipeline after the
        // operation resolved must not overwrite the terminal row state (flag stays on the UI context).
        bool operationEnded = false;
        var progress = new Progress<HostPatchStatus>(s =>
        {
            if (operationEnded)
            {
                return;
            }

            ApplyStatus(computer, s);
        });
        try
        {
            HostPatchStatus final = await _patch.UninstallAsync(computer.Name, options, _credentials.Current, progress, token);
            // Completion: a finished uninstall with any failure is NOT a success — force the red Error pill.
            ApplyStatus(computer, final, failuresAreErrors: true);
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
            computer.UpdateMessage = "Uninstall failed";
            computer.UpdatePhase = PatchPhase.Error.ToString();
            _activity.Error(computer.Name, $"Uninstall failed — {ex.Message}");
        }
        finally
        {
            operationEnded = true;
            computer.IsPatching = false;
        }
    }

    /// <param name="minorOnly">True for the decision dialog's "Install minor updates only" branch: a flagged 2016
    /// box installs its non-CU updates via WUA, with the cumulative update KB explicitly excluded so the broken
    /// Express-delta CU is never pushed through WUA. Requires a scan (to know what to exclude).</param>
    private async Task InstallRowAsync(Computer computer, CancellationToken token, DateTime? scheduleAt = null,
        bool minorOnly = false, bool allowPendingRebootInstall = false, string? monthlyCuKb = null)
    {
        // Don't start a second operation on a row already installing/uninstalling.
        if (computer.IsPatching)
        {
            return;
        }

        // Per-box routing by OS build (the single decision; LcuRouting.Is2016 is the same predicate the
        // self-populating 2016 panel uses). Confirmed Server 2016 → the full-package CU lane (the broken
        // Express-delta WUA pipeline is exactly what fails its monthly CU). An unread box is deliberately
        // NOT guessed onto either lane — a vitals check classifies it first. Everything else → WUA.
        // [DECISION SURFACED TO OPERATOR: unread → skip-with-nudge, not silent-fallback-to-WUA. Flip this
        //  one block to fall through if you'd rather an unclassified box just take the WUA path.]
        if (computer.OsBuild is null)
        {
            computer.UpdatePhase = PatchPhase.Idle.ToString();
            computer.UpdateMessage = "Unknown OS build — run Check Vitals first so Vivre can pick the right update lane.";
            return;
        }

        if (LcuRouting.Is2016(computer.OsBuild))
        {
            // The full-package DISM lane is only for boxes the operator has FLAGGED for staged patching (WUA's
            // Express-delta CU fails them). A NON-flagged 2016 box patches via normal Windows Update like a
            // 2019/2022 box, so it falls through to the WUA path below.
            if (computer.RequiresStagedPatching && !minorOnly)
            {
                // Flagged box: never auto-stage and never WUA-install the OS CU from here — the decision dialog,
                // shown up front by the View, owns that choice. Resolve the no-prompt cases; otherwise skip with
                // guidance so a path that reaches this row directly can't silently do the wrong thing.
                if (StagePreconditions.IsAlreadyStaged(computer.RebootRequired == true, computer.StagedThisSession))
                {
                    computer.UpdateMessage = "CU installed — use Reboot & verify before installing other updates.";
                    return;
                }

                // Same predicate the View's decision dialog uses (single source of truth) — blocks ONLY when an OS
                // CU actually needs staging: a scan that shows a Server 2016 OS CU, or an unscanned box we can't
                // clear. A freshly-scanned flagged box with NO OS CU (e.g. OS already current, only minor updates
                // like Office/Defender pending) has nothing to stage, so it falls through to the normal WUA install
                // of its ticked minor updates instead of being dead-ended here.
                if (StagedInstallPlanner.NeedsStageDecision(computer))
                {
                    computer.UpdatePhase = PatchPhase.Idle.ToString();
                    computer.UpdateMessage = "Needs the CU — use Install in the toolbar to choose Install CU or minor updates only.";
                    return;
                }
                // else: nothing to stage (no OS CU in scan), or the CU is already verified/committed this session →
                // its remaining minor updates go via WUA below.
            }
            // minorOnly (operator chose "Install minor updates only") falls through to WUA with the CU excluded.
        }

        // "Install minor updates only" (decision dialog): exclude the OS cumulative update so the broken
        // Express-delta CU is never pushed through WUA. Needs a scan to know what to exclude — without one we
        // can't safely separate the CU from the rest, so skip rather than risk WUA-installing the CU.
        var cuExclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (minorOnly)
        {
            if (computer.ApplicableUpdates.Count == 0)
            {
                computer.UpdatePhase = PatchPhase.Idle.ToString();
                computer.UpdateMessage = "Scan first — minor-only install needs the scan to exclude the cumulative update.";
                return;
            }

            // SAFETY: the OS CU must never reach WUA on a flagged box. Require this month's CU to be set in
            // Settings (the same gate the Stage lane uses) so cuExclude always has the operator-declared KB as a
            // floor, then ALSO exclude EVERY CU-titled update the scan shows (CuKbs — not the single-confident
            // FindCuKb) so an ambiguous scan listing two CU KBs can't let one slip through.
            // monthlyCuKb is read ONCE when the minor-only wave starts, so every box in the wave excludes the same KB.
            string? settingsCu = monthlyCuKb;
            if (string.IsNullOrWhiteSpace(settingsCu))
            {
                computer.UpdatePhase = PatchPhase.Idle.ToString();
                computer.UpdateMessage = "Set this month's CU (KB) in Settings before installing minor updates only.";
                return;
            }

            cuExclude.Add(Lcu2016CuMatcher.NormalizeKb(settingsCu));
            cuExclude.UnionWith(Lcu2016CuMatcher.CuKbs(computer.ApplicableUpdates.Select(u => (u.Title, u.Kb))));
        }

        // Honor the per-machine checklist. Clone the shared options (concurrent hosts read it) and
        // scope this host's install to its ticked KBs: never scanned ⇒ no checklist ⇒ install all
        // (not-excluded, unchanged); scanned but nothing ticked ⇒ skip without launching a task.
        PatchOptions options = _patchOptions.Clone();
        // Operation-local only: shared session options stay fail-closed, and scheduled work never inherits
        // an approval that was given for an immediate Install-anyway click.
        options.AllowPendingRebootInstall = scheduleAt is null && allowPendingRebootInstall;
        if (scheduleAt is { } scheduledTime)
        {
            options.RunBehavior = RunBehavior.ScheduleAt;
            options.ScheduleAt = scheduledTime;
        }

        // Snapshot the target set now (before IsPatching is set) so we know which rows to mark
        // after a zero-failure install.  Must mirror the IncludeKbArticleIds computation below
        // EXACTLY (ticked AND has a KB id, minus the excluded CU in minor-only mode) — a ticked
        // KB-less update is silently not targeted by the agent, so marking it "Installed" would lie.
        // If no checklist exists (never scanned) the snapshot is empty — no rows to mark, but the
        // partial-failure banner still applies.
        bool IsTarget(SelectableUpdate u) =>
            u.IsSelected && !string.IsNullOrWhiteSpace(u.Kb)
            && (!minorOnly || !cuExclude.Contains(Lcu2016CuMatcher.NormalizeKb(u.Kb!)));

        SelectableUpdate[] targetSnapshot = computer.ApplicableUpdates.Count > 0
            ? [.. computer.ApplicableUpdates.Where(IsTarget)]
            : [];

        if (computer.ApplicableUpdates.Count > 0)
        {
            if (!computer.ApplicableUpdates.Any(u => u.IsSelected))
            {
                computer.UpdateError = null;
                computer.UpdateProgress = null;
                computer.UpdatePhase = PatchPhase.Idle.ToString();
                computer.UpdateMessage = "No updates selected";
                return;
            }

            string[] selectedKbs = [.. computer.ApplicableUpdates.Where(IsTarget).Select(u => u.Kb!)];
            if (selectedKbs.Length == 0)
            {
                computer.UpdateError = null;
                computer.UpdateProgress = null;
                computer.UpdatePhase = PatchPhase.Idle.ToString();
                computer.UpdateMessage = minorOnly
                    ? "No minor updates to install — only the cumulative update is pending. Use Install CU (no reboot) first."
                    : "Selected updates have no KB id to target";
                return;
            }

            options.IncludeKbArticleIds = selectedKbs;
        }

        // A new operation supersedes any lingering past-event reboot notice (see RebootMessageText / ScanRowAsync).
        if (RebootMessageText.IsTransientRebootNotice(computer.RebootMessage)) { computer.RebootMessage = null; }
        computer.IsPatching = true;
        computer.UpdateError = null;
        computer.UpdateProgress = 0;
        computer.UpdatePhase = PatchPhase.Scanning.ToString();
        computer.UpdateMessage = scheduleAt is null ? "Starting…" : "Scheduling…";

        // Progress<T> marshals callbacks to the captured (UI) context; WPF also auto-marshals
        // the scalar property updates, so the grid stays current as the SYSTEM task reports in.
        // Suppress a TRANSIENT reach error mid-stream so the row never flashes red — the runner will
        // retry it silently. Normal progress (Scanning/Downloading/Installing) still applies live.
        // Lines can still drain from the remote pipeline after the operation has resolved (the pipeline
        // stop is asynchronous) — a late-arriving line must never overwrite the terminal row state. Both
        // the flag write (finally) and this read run on the captured UI context, so no marshalling needed.
        bool operationEnded = false;
        var progress = new Progress<HostPatchStatus>(s =>
        {
            if (operationEnded)
            {
                return;
            }

            if (s.Phase == PatchPhase.Error && TransientWuaError.IsTransient(s.Message))
            {
                return;
            }

            ApplyStatus(computer, s);
        });
        // Latch "install began" PRODUCER-SIDE (synchronously, on the streaming thread) rather than in
        // the posted Progress callback above: on retry attempts the re-entry guard below reads the flag
        // on a thread-pool continuation, and it raced the UI-posted write (the audit MED) — the queued
        // post could still be undrained when the guard read, re-running an install that had begun.
        var install = new InstallBeganLatch(progress);
        try
        {
            // Wrap the WHOLE install (service-registration → search → download → install): a transient
            // WU reach hiccup re-dispatches the entire operation silently, up to the retry budget; an
            // exhausted reach failure resolves to an honest "couldn't reach WU" state (never a false
            // "installed"/"up to date"), and a real install failure surfaces at once with no retry.
            HostPatchStatus final = await TransientRetryRunner.RunAsync(
                attempt: async ct =>
                {
                    HostPatchStatus r = await _patch.InstallAsync(computer.Name, options, _credentials.Current, install, ct);

                    // RE-ENTRY GUARD: once install has BEGUN, a late transient must NOT trigger a re-run —
                    // the re-search would find 0 applicable (already installed) and report a false "up to
                    // date"/zero, silently dropping the installed count and reboot-pending. Surface it as a
                    // terminal error (no transient HRESULT in the text, so the runner won't retry) telling
                    // the operator to re-scan. Search/download transients (install never began) still retry.
                    if (install.Began && r.Phase == PatchPhase.Error && TransientWuaError.IsTransient(r.Message))
                    {
                        return HostPatchStatus.Failed(
                            $"Install was interrupted after it began on {computer.Name} — some updates may have installed. Re-scan to confirm; not retried, to avoid dropping the installed count.");
                    }

                    return r;
                },
                maxRetries: MaxTransientRetries,
                delay: TransientBackoffDelayAsync,
                // INVARIANT: a callback handed to a Core runner (onRetrying/buildExhausted/attempt) runs on
                // the runner's post-ConfigureAwait(false) context — a thread-pool thread, NOT this UI sweep
                // continuation — so it must NOT write UI-bound/live-filtered state directly; route via the
                // UI-built IProgress or marshal. SetTransientRetryingState marshals to the Dispatcher itself.
                // The re-entry guard's began-flag is safe to read on the pool thread — InstallBeganLatch
                // latches it synchronously on the producing thread, so no UI post is in its path.
                onRetrying: n => SetTransientRetryingState(computer, n),
                buildExhausted: msg => HostPatchStatus.Unreachable(BuildUnreachableMessage(msg)),
                token);
            // Completion: a finished install with any failure is NOT a success — force the red Error pill.
            ApplyStatus(computer, final, failuresAreErrors: true);
            // An install that got a real answer reached the box's OS over WinRM/SMB (managed), unlike a
            // both-transports-down "Can't reach" failure (Phase.Error). Mark it so a subsequent reboot/drop
            // keeps its "waiting for it to come back" tracking (case 2).
            if (final.Phase is not PatchPhase.Error) { computer.WasConfirmedOnline = true; }
            // Stamp the post-reboot outcome counts ONLY for a real install outcome: a
            // failed/unreachable/deferred attempt or a ScheduleAt registration must not clobber the
            // counts of the install that actually set up the pending reboot, and an
            // installed-nothing pass has nothing to report ("installed 0" was the bug).
            if (scheduleAt is null
                && final.Phase is PatchPhase.Done or PatchPhase.PendingReboot
                && (final.InstalledCount > 0 || final.FailedCount > 0))
            {
                computer.LastInstallInstalledCount = final.InstalledCount;
                computer.LastInstallFailedCount = final.FailedCount;
            }

            // Scheduled (not run now): record the schedule and surface it as the row message. An exhausted
            // reach failure (Unreachable) is NOT a successful schedule — exclude it alongside Error.
            if (scheduleAt is { } when && final.Phase == PatchPhase.Done && final.ScheduledTaskName is { } taskName)
            {
                _scheduledTasks.Record(computer.Name, taskName, "Install updates", when);
                RefreshScheduledDisplay(computer);
            }

            // Reflect the install result in the per-machine Updates panel (display-only; no
            // install logic changes).  The protocol doesn't tell us which individual updates
            // succeeded vs failed, so:
            //   • Zero failures + ≥1 installed  → mark every item in the target snapshot
            //     as "installed this session" (greyed/struck chip); untick them so they are
            //     excluded from any future InstallChecked without re-selection.
            //   • Any failures                  → leave per-row state untouched; show an
            //     honest banner on the Computer instead.
            if (final.Phase is PatchPhase.Done or PatchPhase.PendingReboot
                && final.InstalledCount > 0
                && final.FailedCount == 0
                && scheduleAt is null)
            {
                bool rebootPending = final.RebootPending || final.Phase == PatchPhase.PendingReboot;
                foreach (SelectableUpdate item in targetSnapshot)
                {
                    item.InstalledThisSession = true;
                    item.InstalledThisSessionRebootPending = rebootPending;
                    // Untick so InstallChecked doesn't re-target already-installed items;
                    // the user would need to re-tick deliberately to re-install.
                    item.IsSelected = false;
                }
            }
            else if (final.Phase is PatchPhase.Done or PatchPhase.PendingReboot
                     && final.FailedCount > 0
                     && scheduleAt is null)
            {
                computer.LastInstallNote =
                    $"Install completed with {final.FailedCount} failure(s) — rescan after reboot for exact state.";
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
            computer.UpdateMessage = "Install failed";
            computer.UpdatePhase = PatchPhase.Error.ToString();
            _activity.Error(computer.Name, $"Install failed — {ex.Message}");
        }
        finally
        {
            operationEnded = true;
            computer.IsPatching = false;
        }
    }
}
