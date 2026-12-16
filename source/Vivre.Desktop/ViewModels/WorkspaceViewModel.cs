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

/// <summary>M9: severity of a completed operation — computed from real counts, not string-sniffing.</summary>
public enum OperationSeverity
{
    /// <summary>All rows succeeded or scan/schedule operations with no errors.</summary>
    Success,

    /// <summary>Some rows succeeded, some failed.</summary>
    Warning,

    /// <summary>All rows failed, or a critical error condition.</summary>
    Error,
}

/// <summary>The grid's quick state filter (paired with the name search). Drives which rows show.</summary>
public enum RowFilter
{
    /// <summary>Everything (default — no state filtering).</summary>
    All,

    /// <summary>Rows with updates available to install.</summary>
    UpdatesAvailable,

    /// <summary>Rows with a pending reboot.</summary>
    RebootPending,

    /// <summary>Rows whose last operation errored.</summary>
    Errors,

    /// <summary>Rows that are offline.</summary>
    Offline,

    /// <summary>Rows that finished cleanly (Done).</summary>
    Done,

    /// <summary>Rows whose vitality is Warning / Critical / Offline (the sick ones, for triage).</summary>
    Unhealthy,

    /// <summary>Confirmed Server 2016 (build 14393) rows — the self-populating view that drives the
    /// full-package CU lane. Unread boxes (no OS build yet) are excluded until a vitals check confirms them.</summary>
    Server2016,

    /// <summary>Rows that have not yet been scanned in this session — <see cref="Computer.UpdatePhase"/> is null.</summary>
    NotScanned,

    /// <summary>Rows with a scheduled update run queued — <see cref="Computer.ScheduledNextRun"/> is set.</summary>
    Scheduled,
}

/// <summary>
/// What the Stage flow shows the operator when this month's 2016 CU <c>.msu</c> isn't ready in the package
/// folder — the guided "here's what's missing and how to fix it" payload for the package-needed dialog.
/// </summary>
/// <param name="Ready">True when the correct package is present (Stage can proceed).</param>
/// <param name="Kb">The KB to download, e.g. "KB5094122".</param>
/// <param name="Arch">Architecture token, e.g. "x64".</param>
/// <param name="Folder">The full folder path the .msu must go in (openable / copy-pasteable).</param>
/// <param name="CatalogUrl">Microsoft Update Catalog search URL pre-filled to the KB.</param>
/// <param name="Problem">Plain-language reason the package isn't ready (missing / wrong / ambiguous).</param>
public sealed record LcuStageReadiness(
    bool Ready, string Kb, string Arch, string Folder, string CatalogUrl, string Problem);

/// <summary>
/// One independent workspace = one tab: its own computer list, selection, and
/// operations (which can run concurrently with other tabs). Owns the grid and the
/// Ping/Check sweeps. Remote operations use the credential from <see cref="Credentials"/>
/// (app-wide, shared across tabs). Created per tab by <see cref="ShellViewModel"/>.
/// </summary>
public partial class WorkspaceViewModel : ObservableObject, ITabViewModel, IDisposable
{
    private const int PingTimeoutMs = 2000;
    private const string OfflineNameNoResolveStatus = "Offline — name doesn't resolve";
    private const int MonitorIntervalSeconds = 20;

    private readonly IHostPinger _pinger;
    private readonly IHostProbe _hostProbe;
    private readonly IConfigMgrClient _configMgr;
    private readonly IWinRmEnabler _winRm;
    private readonly CredentialStore _credentials;
    private readonly IComputerListStore _lists;
    private readonly IActivityLog _activity;
    private readonly IScriptLibrary _scripts;
    private readonly IPatchService _patch;
    private readonly PatchOptions _patchOptions;
    private readonly IHostRebootProbe _rebootProbe;
    // Force reboot's channel runner: WinRM shutdown with the narrow Kerberos-auth DCOM fallback (the
    // same IRebootTrigger the Reboot Wave uses). See ForceRebootRunner for the classification.
    private readonly ForceRebootRunner _forceReboot;
    private readonly IPowerShellHost _powerShell;
    private readonly IVitalsProbe _vitals;
    private readonly IRemediationService _remediation;
    private readonly IDeploymentService _deployment;
    private readonly ISoftwareProbe _software;
    private readonly ICustomColumnProbe _customColumns;
    private readonly ICatalogSizeService _catalogSize;
    private readonly OrphanRebootServiceReaper _reaper;
    // Fresh "Last reboot" reads for the monitor's offline→online transition. Ambient DCOM (no Kerberos),
    // so it answers on the boxes _winRmRebootProbeUnsupported tracks too. Interface, not the concrete
    // reader, so the refresh razor is testable against a fake.
    private readonly IBootTimeReader _bootTime;
    // Personal, per-user (Roaming) preferences: auto-check-on-load, the grid column layout, the install cap
    // (MaxSimultaneousInstalls) and the WUG state-check concurrency (WugStateConcurrency) — each operator's own.
    private readonly AppSettingsStore _appSettings;
    // Machine-wide operational settings (this month's CU, package folders, WUG server, staged-machine list)
    // shared by every operator on the box — see SharedSettingsStore. Stateless; fresh disk read per Load so a
    // change another operator saved is picked up on the next read.
    private readonly SharedSettingsStore _shared;

    /// <summary>User-defined custom columns (machine mode), loaded from settings; the view builds a grid
    /// column per entry and the CSV export appends them. Mutated via Add/Remove which persist.</summary>
    public ObservableCollection<CustomColumnSpec> CustomColumns { get; } = [];

    /// <summary>Built-in machine-grid column headers the user has hidden (Name is never hideable); the
    /// view applies these to the grid. Mutated via SetColumnHidden which persists.</summary>
    public ObservableCollection<string> HiddenColumns { get; } = [];
    // Vitals + scans are read-only remote pulls; they share ONE app-wide budget (like the reboot probe
    // below) so opening more tabs never multiplies concurrent WinRM connections — every tab draws from
    // this shared budget and they interleave fairly, keeping this PC and the targets from being flooded.
    // The per-host timeout is started AFTER a slot is acquired, so time spent queued never counts.
    //
    // The budget is split via SplitThrottle to guarantee passive custom-column fills are never starved by
    // a saturated vitals/scan sweep (FIFO starvation: on a 319-row paste all 319 vitals tasks enqueue on
    // a single semaphore first; the 319 column waiters land behind them and wait ~2 minutes).
    //   • Total cap = MaxConcurrentScans (32 default) — UNCHANGED from the single-semaphore baseline.
    //   • Active pool = total − reserve: used by all registered sweeps (vitals, health, scan, software).
    //   • Reserved pool = Math.Min(4, total − 1): guaranteed for passive fills; active sweeps may NEVER
    //     touch it.  Passive fills may ALSO borrow from the active pool when it has room (idle-system
    //     column fill still runs at full width).  Worst-case in-flight = (total−reserve) + reserve = total.
    //     Two passive users share the reserve: custom-column fills AND user-fired ConfigMgr client actions
    //     — both short-lived and must not be starved behind a saturated sweep's FIFO queue.
    // Sized on first construction (see ctor). No lock needed: WorkspaceViewModel is constructed only on
    // the UI thread, so first-tab-wins is deterministic.
    private static SplitThrottle? _remoteSweepThrottleBacking;
    private static SplitThrottle _remoteSweepThrottle => _remoteSweepThrottleBacking!;
    private const int VitalsPerHostTimeoutSeconds = 120;
    private const int HealthPerHostTimeoutSeconds = 60;
    private const int SoftwarePerHostTimeoutSeconds = 60;
    // Bounds one client-action trigger inside RunRemoteAsync: the per-host WinRM gate wait
    // (a client action can queue behind an in-flight probe on the same box), the 20s connect,
    // and the Invoke-CimMethod call. Only the app-wide _remoteSweepThrottle queue is excluded
    // (the CTS starts after that acquire). 60s matches HealthPerHostTimeoutSeconds.
    // ALSO the per-row bound for the schedule-reboot / cancel-scheduled-task loops — same budget
    // shape (gate wait + connect + invoke), same red-teamed 60s.
    private const int ClientActionPerHostTimeoutSeconds = 60;
    // Bounds the monitor's per-host reboot-pending probe: its CCM DetermineIfRebootPending WMI leg can
    // hang forever on a broken client, and an unbounded await froze the whole monitor pass (HIGH-2).
    // 120s matches vitals; the 60s health check already runs a superset of this probe's CCM work, so
    // this is pure headroom against false-degrading a slow-but-healthy box.
    private const int RebootProbeTimeoutSeconds = 120;
    // A WUA scan is a read-only WUA search; this is the PER-ATTEMPT wall-clock cap (5 min). Each retry
    // attempt inside ScanRowAsync gets its OWN fresh budget (NOT one budget shared across all attempts +
    // backoffs — that shared form would kill attempt 2 before attempt 3 ran), so a slow attempt is bounded
    // independently and a per-attempt timeout becomes a transient (retry), resolving to the honest "Can't
    // reach WU" state only if EVERY attempt times out. Sized generously because a search on a badly-behind
    // box legitimately takes minutes (90s false-timed-out real scans). The bounded retry count caps total
    // wall-clock; the scan sweep's own per-host timeout is left at the default as a loose final backstop.
    private const int ScanAttemptTimeoutSeconds = 300;
    // Shared across tabs so a many-machine fleet can't flood WinRM with reboot probes at once.
    private static readonly SemaphoreSlim _rebootProbeThrottle = new(8);
    // Caps the parallel Enable WinRM fan-out (DCOM, its own channel — no shared gate with the probes).
    // 8 mirrors the reboot-probe cap: Enable WinRM targets sick boxes, and hammering a degraded target
    // with a wide burst makes it worse; worst case for an all-hung selection is ceil(N/8) x ~25s.
    private static readonly SemaphoreSlim _enableWinRmThrottle = new(8);
    private static readonly SemaphoreSlim _retryWinRmThrottle = new(8);
    private bool _winRmRetryRunning;
    public bool CanRetryWinRm => !_winRmRetryRunning && _powerShell is IWinRmRecovery;

    // Caps the monitor's per-pass reachability fan-out. The monitor pings (and DCOM-probes) every row
    // every MonitorIntervalSeconds; a 300-box list would otherwise launch 300 concurrent probes at once,
    // and N open tabs would multiply that. Shared across tabs (like _rebootProbeThrottle) so the whole app
    // stays bounded; 32 is wide enough that a single tab still sweeps quickly. The reboot-pending probe
    // keeps its own separate, smaller cap above.
    private static readonly SemaphoreSlim _monitorThrottle = new(32);
    // Caps the parallel "Last reboot" re-reads the monitor fires on an offline→online transition (an
    // ambient DCOM/CIM read, 8s timeout). Deliberately its OWN cap, not _monitorThrottle: that slot is
    // already released by the time we get here, and borrowing it would let these reads narrow the cheap
    // reachability fan-out. 8 mirrors _rebootProbeThrottle for the same reason — the read fires only on a
    // transition (normally zero rows a pass), but a whole cohort returning from one reboot wave in the
    // same 20s pass would otherwise open one CIM session per row at once. Shared across tabs.
    private static readonly SemaphoreSlim _bootTimeThrottle = new(8);
    // Sub-pool for the FORCE-REBOOT boot-time reads (baseline capture + the fast watch's polls). Taken
    // BEFORE _bootTimeThrottle, never instead of it — the same background/total shape HostWinRmGate uses.
    // It exists so a big force-reboot selection cannot fill all 8 shared slots: capturing baselines
    // concurrently and then having every watch poll every 5s put dozens of waiters in a FIFO queue, and the
    // monitor's own transition-time read landed behind them — a silent, log-free slowdown of the monitor
    // tick for every open tab. Capping bulk at 6 leaves 2 slots the monitor can always reach, so its worst
    // case is one read, whatever the selection size.
    private static readonly SemaphoreSlim _bootTimeBulkSlots = new(FastRebootWatch.MaxConcurrentBulkReads);
    // Hosts whose WinRM/PSRP shell init is failing (RemoteShellInitException — pending reboot or
    // MaxShellsPerUser). Value = the next time we'll RE-TEST it: we back off from probing every 20s
    // (hammering a degraded box makes it worse) but still retry every few minutes so we notice when
    // it recovers (a successful probe clears the flag immediately). Concurrent: probes run up to
    // _rebootProbeThrottle-wide.
    private readonly ConcurrentDictionary<string, DateTime> _degradedHosts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan DegradedRetryInterval = TimeSpan.FromMinutes(5);
    // Hosts whose WinRM reboot probe is permanently unsupported this session because they reject Kerberos
    // (0x80090322 — the http SPN belongs to the SSRS service account by design, never recovers). Unlike
    // _degradedHosts these are NOT retried: re-probing only spams the log every cycle, and their reboot
    // state is handled by the 2016 lane's DCOM Verify. (Value byte is unused — it's a concurrent set.)
    private readonly ConcurrentDictionary<string, byte> _winRmRebootProbeUnsupported = new(StringComparer.OrdinalIgnoreCase);
    // After a host comes back online we re-probe its reboot state a few times: a just-booted box
    // transiently still reports reboot-pending, so a single probe could catch that and strand the
    // amber dot forever (once RebootRequired is true we otherwise stop probing).
    private readonly ConcurrentDictionary<string, int> _rebootRecheckBudget = new(StringComparer.OrdinalIgnoreCase);
    private const int PostBootRebootRechecks = 5;
    // Last time we ran a reboot-pending probe for a host (any reason). The reboot-pending probe runs on a
    // single slow cadence (RebootPendingRecheckInterval) for ALL boxes — pending or not — rather than on
    // every 20s monitor pass, so a full online fleet doesn't churn a fresh WinRM shell per row each pass
    // (heavy shell churn that can poison a degraded target). The 20s loop now does only the cheap
    // online/offline ping; this stamp gates the reboot probe. Read-only (a registry/SCCM marker read); no reboot.
    private readonly ConcurrentDictionary<string, DateTime> _lastRebootProbeAt = new(StringComparer.OrdinalIgnoreCase);

    // Monotonic per-host counter bumped ONLY when the monitor's own probe writes RebootRequired. The verify
    // arc captures it before it starts and re-checks before writing its verdict: since the arc is no longer
    // awaited by the pass, a slow arc can otherwise finish holding an answer a newer probe already
    // superseded. See ArcResultFreshness for why this is a counter and not a timestamp.
    private readonly ConcurrentDictionary<string, long> _rebootStateGeneration = new(StringComparer.OrdinalIgnoreCase);

    private long RebootGeneration(string host) => _rebootStateGeneration.TryGetValue(host, out long g) ? g : 0;

    private void BumpRebootGeneration(string host) => _rebootStateGeneration.AddOrUpdate(host, 1, (_, g) => g + 1);

    // Hosts with a detached verify arc in flight. A second Force reboot on a row whose arc is still running
    // re-arms ForceRebootAwaitingVerify, which would start a SECOND arc writing the same row — the exact
    // interleaving the freshness guard exists to stop, but from a writer the guard can't distinguish. This
    // claim blocks the duplicate ARC only; the reboot itself is never gated (see RebootForceSelectedAsync).
    private readonly ConcurrentDictionary<string, byte> _verifyArcsInFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether an operation owns this row right now — a claimed row is treated as stale by the arc.</summary>
    private bool IsRowClaimed(string host) => _heldRows.ContainsKey(host) || _monitorSkipRows.ContainsKey(host);

    // Latest post-Force-reboot fast-watch generation per host. A newer dispatch replaces the published
    // identity; older detached watchers observe the mismatch and exit without writing or removing it.
    private readonly ConcurrentDictionary<string, int> _fastRebootWatches = new(StringComparer.OrdinalIgnoreCase);
    // The unified reboot-pending probe cadence: every box (pending or not) is re-probed at most this often.
    // A box known reboot-pending self-clears its amber pill on a later poll if it rebooted out-of-band; a
    // not-pending box notices a newly-pending state — both at this slow rate, never every 20s.
    private static readonly TimeSpan RebootPendingRecheckInterval = TimeSpan.FromMinutes(5);
    // How many times in a row a box has failed its cheap reachability probe (ping/DCOM) in the monitor.
    // Cleared the moment a probe succeeds. Drives the offline-confirmation below.
    private readonly ConcurrentDictionary<string, int> _consecutiveProbeFailures = new(StringComparer.OrdinalIgnoreCase);
    // Consecutive failed reachability probes required before a previously-online box is declared offline —
    // kills the false "Went offline → Back online" blips from a single dropped ping/busy WMI under load.
    private const int OfflineConfirmThreshold = 2;
    // The post-reboot rescan runs on a box that JUST rebooted (boot-time-confirmed) but may still be
    // settling; a transient unreachable mid-settle gets a short wait + retry rather than a stuck red Error.
    //
    // 60s (was 20s) so the 3 attempts span ~120s instead of ~40s. The rescan fires the instant TCP 445
    // answers (the wave's back-online gate is TcpReachabilityProbe's default port 445), which is BEFORE
    // WinRM is listening — so the old 40s span could exhaust every attempt while WinRM was still starting.
    // 120s is not a guess: it is the codebase's two existing, independently-reasoned statements of how long
    // a box may still be coming up after a reboot — RebootProbeTimeoutSeconds (120s) and
    // FastRebootWatch.Window (2 min, "room for a slow-booting VM").
    //
    // WIDENED THE DELAY, NOT THE ATTEMPT COUNT, on purpose. Attempts stay at 3 so the worst-case scan WORK
    // is unchanged (3 × ScanAttemptTimeoutSeconds): raising the count would grow the pathological ceiling on
    // the wave path, where the per-attempt cap is deliberately null (ScanAttemptCap.For), and could push a
    // row Unverified LATER than it is today. On the detached-arc path VerifyArcTimeout.Ceiling still trips
    // first and is untouched, so that deadline is identical. The fast-watch clock is not involved.
    private static readonly TimeSpan PostRebootRescanRetryDelay = TimeSpan.FromSeconds(60);
    private const int PostRebootRescanAttempts = 3;
    // Machines with a pending scheduled task — install or reboot (name → trigger time). Drives the
    // "Scheduled task" columns and lets the monitor clear them once the time has passed (client-side).
    private readonly ScheduledTaskTracker _scheduledTasks = new();
    // All operations currently running in this tab (Ping/Check/Scan/Install/Uninstall sweeps).
    // Tracked as a set rather than a single field so independent operations can overlap — Stop
    // cancels them all, and IsBusy stays true until the last one finishes. This is what lets you
    // add + scan a new machine while another machine is mid-install.
    // INVARIANT: UI-thread-only. BeginOperation/EndOperation/Stop are reached from [RelayCommand]
    // handlers whose sweeps await WITHOUT ConfigureAwait(false), so their continuations resume on
    // the UI context — this plain List (and _customColumnSweeps below) needs no locking only
    // because of that. If you ever add ConfigureAwait(false) to a sweep's own awaits, switch this
    // to a ConcurrentDictionary/lock.
    private readonly List<CancellationTokenSource> _activeCts = [];
    // Live custom-column sweeps: the sweep's CTS + the spec names it captured at launch, so
    // RemoveCustomColumn can cancel a sweep whose every spec is gone. UI-thread-only, like
    // _activeCts.
    private readonly List<(CancellationTokenSource Cts, IReadOnlyList<string> SpecNames)> _customColumnSweeps = [];
    // Install/uninstall throttle (heavy SYSTEM-task operations; per-tab). Non-readonly so
    // CurrentInstallThrottle() can swap it when the operator changes "Max simultaneous installs"
    // in Settings. In-flight sweeps capture the old semaphore reference at sweep-start and keep
    // using it; only sweeps started after the change use the new cap.
    private SemaphoreSlim _patchThrottle;
    private int _patchThrottleCap;
    private static int ClampInstallCap(int v) => Math.Clamp(v, 1, 200);

    // Silent transient-retry budget for a WUA scan/install (see TransientRetryRunner + TransientWuaError).
    // 3 retries × ~60s: each failing WUA attempt already burns ~2.5 min on Windows' own internal retries,
    // so 3 attempts + the 60s pauses ≈ 9-10 min of coverage — comfortably past a typical transient blip
    // (the proven one was 2m38s), while the 60s pause also spaces out codes that fail fast. Modest on
    // purpose: re-running a box is cheap, so a longer outage surfaces honestly rather than waiting forever.
    private const int MaxTransientRetries = 3;
    private static readonly TimeSpan TransientRetryBackoff = TimeSpan.FromSeconds(60);

    // An SLS outage fails every box at once, so a FIXED backoff makes the whole fleet retry in lockstep and
    // hammer the recovering service. Spread them with up to 15s of random jitter (same rationale + pattern
    // as the reboot-trigger jitter — Random.Shared.Next). Per-attempt, so the spread re-rolls each round.
    private const int TransientRetryJitterMs = 15_000;

    /// <summary>The inter-attempt backoff (60s) plus up to 15s of random jitter, so a fleet-wide SLS outage
    /// doesn't retry in lockstep against the recovering service. Used by both the scan and install retry.</summary>
    private static Task TransientBackoffDelayAsync(int retryNumber, CancellationToken token) =>
        Task.Delay(TransientRetryBackoff + TimeSpan.FromMilliseconds(Random.Shared.Next(TransientRetryJitterMs + 1)), token);

    // Reboot-and-verify wave throttles. Two separate concerns:
    //   _waveThrottle: concurrency width for the watch loop itself — effectively unbounded (256)
    //     so ALL selected boxes start their offline watch simultaneously; a slow box (e.g. 45-min
    //     Server 2016 commit) NEVER blocks a fast box from completing its verify/report.
    //   _rebootTriggerThrottle: concurrency width only around the instant the reboot is ISSUED —
    //     a small burst cap that staggers reboot commands to protect DCs/DNS/auth services from
    //     having too many boxes drop off the network at exactly the same moment.
    // Shared across tabs (static) so a multi-tab fleet scenario doesn't multiply the burst.
    private static readonly SemaphoreSlim _waveThrottle = new(256);
    private const int MaxConcurrentRebootIssue = 12;
    private static readonly SemaphoreSlim _rebootTriggerThrottle = new(MaxConcurrentRebootIssue);

    private CancellationTokenSource? _monitorCts;

    // --- M13/M29: overlay state machine ---

    /// <summary>Mutually-exclusive grid-area overlay, by precedence:
    /// 0 = data present (no overlay), 2 = cold start (no machines ever loaded),
    /// 3 = filter-empty (machines exist but the filter hides all).
    /// (No "bulk loading" state: rows are added synchronously and appear at once, so there is never a
    /// blank loading gap — the toolbar ring + sweep narration cover the subsequent check.)</summary>
    public int GridOverlayState
    {
        get
        {
            if (!HasComputers) return 2;
            if (VisibleRowCount == 0) return 3;
            return 0;
        }
    }

    /// <summary>Show the machines DataGrid only when in machine mode AND there is data to show. When an
    /// empty state is up the grid is collapsed so the (column-wide) DataGrid can't push the layout past
    /// the viewport — which would shove the centred empty-state card off to the side.</summary>
    public bool ShowMachineGrid => IsMachineMode && GridOverlayState == 0;

    /// <summary>Show the Windows Update view only when in update mode AND there is data (see
    /// <see cref="ShowMachineGrid"/>).</summary>
    public bool ShowUpdateGrid => IsUpdateMode && GridOverlayState == 0;

    /// <summary>The grid filter predicate: name-substring AND the active state chip.</summary>
    private bool RowMatchesFilter(object obj)
    {
        if (obj is not Computer c)
        {
            return false;
        }

        string q = _appliedFilterText;
        if (q.Length > 0 && !(c.Name?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }

        return ActiveFilter switch
        {
            RowFilter.Offline => c.IsOnline == false,
            RowFilter.UpdatesAvailable => c.PatchState == PatchState.Available || (c.UpdatesAvailable ?? 0) > 0 || c.MissingUpdates == true,
            RowFilter.RebootPending => c.RebootRequired == true || c.PatchState == PatchState.RebootPending,
            RowFilter.Errors => c.PatchState == PatchState.Error || !string.IsNullOrEmpty(c.LastError) || !string.IsNullOrEmpty(c.UpdateError),
            RowFilter.Done => c.PatchState == PatchState.Done,
            RowFilter.Unhealthy => c.VitalityBand is VitalityBand.Warning or VitalityBand.Critical or VitalityBand.Offline,
            RowFilter.Server2016 => LcuRouting.Is2016(c.OsBuild),
            RowFilter.NotScanned => c.UpdatePhase == null,
            RowFilter.Scheduled => c.ScheduledNextRun is not null,
            _ => true,
        };
    }

    /// <summary>Builds the shown-rows CSV for a maintenance-window write-up / ticket: the ACTIVE grid's
    /// visible columns exactly as displayed (the view passes them in display order — hidden columns
    /// excluded, custom columns only where they render) over the rows currently shown (respects the
    /// filter). Column resolution lives in <see cref="GridReportCsv"/>.</summary>
    public string BuildReportCsv(IReadOnlyList<ReportColumn> columns) =>
        GridReportCsv.Build(columns, _computersView.Cast<Computer>());

    /// <summary>True when at least one shown row has had a software check — gates the "Export software
    /// report" menu item so an all-blank report isn't offered.</summary>
    public bool HasSoftwareResults => _computersView.Cast<Computer>().Any(c => c.SoftwareCheck is not null);

    /// <summary>Builds an on-demand CSV of the software-check results for the rows currently shown
    /// (respects the filter) — a per-machine report for handing off: machine, online, what was searched,
    /// installed?, product + version, the service checked, and whether it's running.</summary>
    public string BuildSoftwareReportCsv() => SoftwareReportCsv.Build(_computersView.Cast<Computer>());

    /// <summary>True while a sweep (Ping All / Check All) is running — drives the busy indicator and button enable-state.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PingAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(PingOfflineCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckVitalsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallCheckedCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallCheckedCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanFocusedCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanTargetCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallTargetCommand))]
    [NotifyPropertyChangedFor(nameof(CanInstallChecked))]
    [NotifyPropertyChangedFor(nameof(CanUninstallChecked))]
    [NotifyPropertyChangedFor(nameof(CanInstallAll))]
    [NotifyPropertyChangedFor(nameof(SweepStatus))]
    [NotifyPropertyChangedFor(nameof(IsVitalsSweepRunning))]
    public partial bool IsBusy { get; set; }

    /// <summary>M8 + M12: one-line sweep narration shown beside the ProgressRing and in the status bar.
    /// ONE op  → "Checking vitals — 12/48 · 00:32" (same as before).
    /// TWO ops → "2 operations · Install 3/12 · Scan 7/40" (per-op fragments; elapsed for oldest op).
    /// THREE+  → "3 operations · Install 3/12 · Scan 7/40 · +1 more".
    /// Empty when idle.</summary>
    public string SweepStatus
    {
        get
        {
            if (!IsBusy || _activeOps.Count == 0) return string.Empty;

            if (_activeOps.Count == 1)
            {
                OperationRecord op = _activeOps[0];
                int completed = op.Completed;
                int total = op.Total;
                TimeSpan elapsed = op.Stopwatch.Elapsed;
                string elapsedStr = elapsed.TotalHours >= 1
                    ? $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
                    : $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
                return total > 0
                    ? $"{op.Label} — {completed}/{total} · {elapsedStr}"
                    : $"{op.Label} · {elapsedStr}";
            }

            // Multiple ops: show count + per-op fragments (up to 2 named; oldest elapsed).
            // Find the oldest (longest-running) stopwatch for the overall elapsed.
            TimeSpan oldestElapsed = _activeOps.Max(o => o.Stopwatch.Elapsed);
            string oldestStr = oldestElapsed.TotalHours >= 1
                ? $"{(int)oldestElapsed.TotalHours:D2}:{oldestElapsed.Minutes:D2}:{oldestElapsed.Seconds:D2}"
                : $"{(int)oldestElapsed.TotalMinutes:D2}:{oldestElapsed.Seconds:D2}";

            var parts = new List<string> { $"{_activeOps.Count} operations" };
            int shown = 0;
            foreach (OperationRecord op in _activeOps)
            {
                if (shown >= 2) break;
                string frag = op.Total > 0
                    ? $"{op.Label} {op.Completed}/{op.Total}"
                    : op.Label;
                parts.Add(frag);
                shown++;
            }

            if (_activeOps.Count > 2)
            {
                parts.Add($"+{_activeOps.Count - 2} more");
            }

            parts.Add(oldestStr);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>P: true while ANY active operation is labeled "Checking vitals" (AND busy).
    /// Drives the amber banner in WorkspaceView Row 1. Redefined to support concurrency: the banner
    /// appears whenever a vitals sweep is running, even if another op (e.g. Install) started first.</summary>
    public bool IsVitalsSweepRunning =>
        IsBusy && _activeOps.Any(op => string.Equals(op.Label, "Checking vitals", StringComparison.Ordinal));

    /// <summary>M11: the fleet band stays visible during a patch sweep OR during the 3-second hold-open
    /// after completion.</summary>
    public bool IsPatchOperationOrFleetHeld =>
        IsPatchOperationActive || _fleetBandHeld;

    /// <summary>M11: elapsed time string for the fleet band header ("01:23").
    /// Uses the oldest (longest-running) active operation's elapsed, or zero when idle.</summary>
    public string FleetElapsed
    {
        get
        {
            if (_activeOps.Count == 0) return string.Empty;
            TimeSpan e = _activeOps.Max(op => op.Stopwatch.Elapsed);
            if (e == TimeSpan.Zero) return string.Empty;
            return e.TotalHours >= 1
                ? $"{(int)e.TotalHours:D2}:{e.Minutes:D2}:{e.Seconds:D2}"
                : $"{(int)e.TotalMinutes:D2}:{e.Seconds:D2}";
        }
    }

    /// <summary>M11: "N/M machines" label for the fleet band (e.g. "12/48 machines").
    /// Aggregates completed/total by SUMMING across all active operations.</summary>
    public string FleetNofM
    {
        get
        {
            if (_activeOps.Count == 0) return string.Empty;
            int totalCompleted = _activeOps.Sum(op => op.Completed);
            int totalRows = _activeOps.Sum(op => op.Total);
            return totalRows > 0 ? $"{totalCompleted}/{totalRows} machines" : string.Empty;
        }
    }

    /// <summary>
    /// When true the tab shows the Windows Update grid + patch command bar instead of the
    /// Machines grid (same machine list, different lane). Bound to the per-tab mode toggle.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMachineMode))]
    [NotifyPropertyChangedFor(nameof(CanShowInstallToolbar))]
    [NotifyPropertyChangedFor(nameof(ShowMachineGrid))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateGrid))]
    public partial bool IsUpdateMode { get; set; }

    /// <summary>Inverse of <see cref="IsUpdateMode"/> — each grid binds its own bool through one converter.</summary>
    public bool IsMachineMode => !IsUpdateMode;

    /// <summary>True when the tab holds work worth a confirm before closing — loaded machines, or a
    /// live monitor / sweep. Empty, idle tabs close instantly (so the guard never habituates).</summary>
    public bool HasWork => Computers.Count > 0 || IsBusy || IsMonitoring;

    /// <summary>
    /// Side-panel scope toggle: false = Applicable (default; the install flow), true = Installed
    /// (the uninstall flow — the checklist shows installed updates with checkboxes, non-uninstallable
    /// rows greyed). Per-tab; drives <see cref="PatchOptions.Scope"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsApplicableMode))]
    [NotifyPropertyChangedFor(nameof(CanShowInstallToolbar))]
    [NotifyPropertyChangedFor(nameof(FocusedActiveUpdates))]
    [NotifyCanExecuteChangedFor(nameof(InstallCheckedCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallCheckedCommand))]
    [NotifyPropertyChangedFor(nameof(CanInstallChecked))]
    [NotifyPropertyChangedFor(nameof(CanUninstallChecked))]
    public partial bool IsInstalledMode { get; set; }

    /// <summary>Inverse of <see cref="IsInstalledMode"/> — bound by the "Applicable" radio in the side panel.</summary>
    public bool IsApplicableMode => !IsInstalledMode;

    /// <summary>
    /// The main toolbar's "Install" button is shown only when the tab is in Windows Update (Patching)
    /// mode <em>and</em> the scope is Applicable (uninstalling all installed updates from the toolbar
    /// would be too destructive a default — uninstall is per-machine from the side panel only).
    /// </summary>
    public bool CanShowInstallToolbar => IsUpdateMode && !IsInstalledMode;

    /// <summary>
    /// The collection bound to the side-panel checklist DataGrid — points at the focused machine's
    /// <see cref="Computer.ApplicableUpdates"/> or <see cref="Computer.InstalledUpdates"/> depending
    /// on the current scope. Each cache is populated by a Scan in its own scope and persists across
    /// scope toggles and panel close/reopen — so once you've scanned a machine in Installed scope
    /// you don't have to scan again every time the panel pops back up.
    /// </summary>
    public ObservableCollection<SelectableUpdate>? FocusedActiveUpdates =>
        FocusedComputer is null
            ? null
            : (IsInstalledMode ? FocusedComputer.InstalledUpdates : FocusedComputer.ApplicableUpdates);

    /// <summary>The update source for scan/install (bound to the patch command bar's Source toggle).</summary>
    [ObservableProperty]
    public partial UpdateSource SelectedSource { get; set; }

    public string UpdateSourceLabel => SelectedSource switch
    {
        UpdateSource.MicrosoftUpdate => "Microsoft Update",
        UpdateSource.Managed => "Managed (WSUS/SCCM)",
        _ => "Windows Update",
    };

    public string UpdateOptionsSummary => $"Drivers: {(IncludeDrivers ? "included" : "excluded")} · Exclusions: {_patchOptions.ExcludeNameContains.Count}";
    public string UpdateOptionsDescription => $"{UpdateSourceLabel} · {UpdateOptionsSummary}";

    /// <summary>Comma/newline-separated exclude terms (bound to the Exclude box); parsed into <see cref="PatchOptions"/>.</summary>
    [ObservableProperty]
    public partial string ExcludeText { get; set; } = string.Empty;

    /// <summary>
    /// Whether the patch command bar's "Include drivers" checkbox is on. Off by default — the WUA
    /// search adds <c>Type='Software'</c>, matching the Windows Update UI and BatchPatch.
    /// </summary>
    [ObservableProperty]
    public partial bool IncludeDrivers { get; set; }

    /// <summary>The update sources offered in the Source toggle.</summary>
    public IReadOnlyList<UpdateSource> UpdateSources { get; } =
        [UpdateSource.WindowsUpdate, UpdateSource.MicrosoftUpdate, UpdateSource.Managed];

    /// <summary>
    /// The machine whose update checklist the Windows Update side panel shows — the grid's focused
    /// row (set from the code-behind selection handler). Null = no machine focused.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallCheckedCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallCheckedCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanFocusedCommand))]
    [NotifyPropertyChangedFor(nameof(FocusedActiveUpdates))]
    [NotifyPropertyChangedFor(nameof(CanInstallChecked))]
    [NotifyPropertyChangedFor(nameof(CanUninstallChecked))]
    [NotifyPropertyChangedFor(nameof(IsFocusedPatching))]
    [NotifyPropertyChangedFor(nameof(IsFocusedRebootPending))]
    public partial Computer? FocusedComputer { get; set; }

    /// <summary>Keep a subscription to the focused machine's <see cref="Computer.IsPatching"/> so the
    /// checklist + per-machine buttons lock while it installs/uninstalls, and re-track the checklist
    /// when focus changes.</summary>
    partial void OnFocusedComputerChanged(Computer? oldValue, Computer? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnFocusedComputerPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnFocusedComputerPropertyChanged;
        }

        RetrackChecklist();
    }

    private void OnFocusedComputerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Computer.IsPatching))
        {
            OnPropertyChanged(nameof(IsFocusedPatching));
            RefreshChecklistCommandState();
        }
        else if (e.PropertyName == nameof(Computer.RebootRequired))
        {
            OnPropertyChanged(nameof(IsFocusedRebootPending));
            RefreshChecklistCommandState();
        }
    }

    /// <summary>True while the focused machine has an install/uninstall in flight — drives the
    /// checklist lock (DataGrid/All/None disabled) and the per-machine button enable-state.</summary>
    public bool IsFocusedPatching => FocusedComputer?.IsPatching == true;

    /// <summary>
    /// True when the focused machine has a reboot pending. After an install, WUA keeps reporting the
    /// just-installed update as still "applicable" until the reboot finalizes the servicing
    /// transaction — so a re-scan shows it again and the user could be fooled into re-installing.
    /// Installing more while a reboot is pending is also what the agent's boot-busy guard refuses to
    /// do. So we surface this and block Install until the machine is rebooted.
    /// </summary>
    public bool IsFocusedRebootPending => FocusedComputer?.RebootRequired == true;

    /// <summary>
    /// When true, a background loop continuously re-checks every row's online/offline state on
    /// an interval (and newly-added rows are checked immediately). On by default; turned off by
    /// Stop or the Monitor toggle. Bound two-way to the toolbar's Monitor toggle.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial bool IsMonitoring { get; set; }

    /// <summary>The credential used for remote operations (shared with the Settings + Run Script windows).</summary>
    public CredentialStore Credentials => _credentials;

    /// <summary>The app's one per-user settings store (shared with the windows a tab opens).</summary>
    public AppSettingsStore PersonalSettings => _appSettings;

    /// <summary>The app's one machine-wide settings store (shared with the windows a tab opens).</summary>
    public SharedSettingsStore SharedStore => _shared;

    /// <summary>Services are injected from the composition root (App) and shared across tabs.</summary>
    public WorkspaceViewModel(IHostPinger pinger, IHostProbe hostProbe, IConfigMgrClient configMgr, IWinRmEnabler winRm, CredentialStore credentials, IComputerListStore lists, IActivityLog activity, IScriptLibrary scripts, IPatchService patch, PatchOptions patchOptions, IHostRebootProbe rebootProbe, IPowerShellHost powerShell, IVitalsProbe vitals, IRemediationService remediation, IDeploymentService deployment, ISoftwareProbe software, ICustomColumnProbe customColumns, ICatalogSizeService catalogSize, OrphanRebootServiceReaper reaper, ForceRebootRunner forceReboot, IBootTimeReader bootTime, Vivre.Core.Operations.HostOperationCoordinator operations, AppSettingsStore appSettings, SharedSettingsStore sharedSettings, IAdLinuxLabelLookup? adLinuxLabels = null)
    {
        // Required, never defaulted: a private coordinator would let this tab and another work the same host at
        // once, and every tab must share the app's one settings stores.
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        _shared = sharedSettings ?? throw new ArgumentNullException(nameof(sharedSettings));
        _adLinuxLabels = adLinuxLabels;
        Operations = operations ?? throw new ArgumentNullException(nameof(operations));
        _pinger = pinger;
        _hostProbe = hostProbe;
        _configMgr = configMgr;
        _winRm = winRm;
        _powerShell = powerShell;
        _credentials = credentials;
        _lists = lists;
        _activity = new WorkspaceActivityLog(activity, () => InstanceTag);
        _scripts = scripts;
        _patch = patch;
        _patchOptions = patchOptions.Clone(); // Each workspace owns its operational settings.
        _patchThrottleCap = ClampInstallCap(_appSettings.Load().MaxSimultaneousInstalls);
        _patchThrottle = new SemaphoreSlim(_patchThrottleCap);
        // First tab wins: the shared read budget is set once from the singleton PatchOptions and then
        // reused by every subsequent tab. Safe without a lock because all WorkspaceViewModel instances
        // are constructed on the UI thread (ShellViewModel.NewTab dispatches to no background thread).
        if (_remoteSweepThrottleBacking is null)
        {
            int total    = Math.Max(2, patchOptions.MaxConcurrentScans);
            int reserved = Math.Min(4, total - 1);
            _remoteSweepThrottleBacking = new SplitThrottle(total, reserved);
        }
        _rebootProbe = rebootProbe;
        _forceReboot = forceReboot;
        _vitals = vitals;
        _remediation = remediation;
        _deployment = deployment;
        _software = software;
        _customColumns = customColumns;
        _catalogSize = catalogSize;
        _reaper = reaper;
        _bootTime = bootTime;
        LoadColumnLayout();
        SelectedSource = patchOptions.Source;
        ExcludeText = string.Join(", ", patchOptions.ExcludeNameContains);
        IncludeDrivers = patchOptions.IncludeDrivers;
        IsInstalledMode = patchOptions.Scope == UpdateScope.Installed;
        // Keep the status-bar online/total live as rows are added/removed and their state changes.
        Computers.CollectionChanged += OnComputersChanged;

        // The grid filter: a live-shaped view over Computers so a row that (e.g.) errors mid-sweep
        // appears under the Errors filter automatically. With the default filter (All + no text)
        // every row passes, so this is inert until the user filters.
        _computersView = CollectionViewSource.GetDefaultView(Computers);
        _computersView.Filter = RowMatchesFilter;
        if (_computersView is ICollectionViewLiveShaping live && live.CanChangeLiveFiltering)
        {
            _liveComputersView = live;
            ConfigureLiveFilterProperties(live);
            live.IsLiveFiltering = true;
        }

        // Subscribe to the CollectionView's own CollectionChanged — this fires AFTER the view
        // incorporates the new/removed row (unlike Computers.CollectionChanged which fires before),
        // so GridOverlayState and VisibleRowCount read the correct post-update count.
        ((INotifyCollectionChanged)_computersView).CollectionChanged += OnVisibleRowsChanged;

        // No seeding — the grid starts empty; the user opens a saved list or pastes one.
        IsMonitoring = true; // start watching online/offline straight away
    }

    /// <summary>Re-notify overlay and filter-status properties after the CollectionView updates its count.
    /// Cache view membership counts here and coalesce the dependent fleet/overlay notifications so
    /// bulk additions do not repeatedly update every binding.</summary>
    private void OnVisibleRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Avoid repeatedly enumerating the entire view from bindings/getters. Normal add/remove/replace
        // notifications adjust the cached count in O(1); Refresh/live-shaping Reset is counted once here.
        _visibleRowCount = e.Action switch
        {
            NotifyCollectionChangedAction.Add => _visibleRowCount + (e.NewItems?.Count ?? 0),
            NotifyCollectionChangedAction.Remove => _visibleRowCount - (e.OldItems?.Count ?? 0),
            NotifyCollectionChangedAction.Replace => _visibleRowCount
                - (e.OldItems?.Count ?? 0) + (e.NewItems?.Count ?? 0),
            NotifyCollectionChangedAction.Reset => _computersView.Cast<Computer>().Count(),
            _ => _visibleRowCount,
        };
        MarkFleetDirty();
    }

    private readonly IAdLinuxLabelLookup? _adLinuxLabels;
    private readonly CancellationTokenSource _directoryLabelCts = new();
    private readonly HashSet<Computer> _directoryLabelPending = [];
    private bool _directoryLabelsRunning;

    private void QueueDirectoryLabel(Computer computer)
    {
        if (_disposed || _adLinuxLabels is null || System.Windows.Application.Current?.Dispatcher is null) return;
        _directoryLabelPending.Add(computer);
        if (_directoryLabelsRunning) return;
        _directoryLabelsRunning = true;
        RefreshDirectoryLabelsAsync().Forget(_activity, "AD label lookup");
    }

    private async Task RefreshDirectoryLabelsAsync()
    {
        CancellationToken token = _directoryLabelCts.Token;
        try
        {
            // Coalesce a whole list load, let the grid paint, and never join the scan pipeline.
            await Dispatcher.Yield(DispatcherPriority.Background);
            while (!_disposed && _directoryLabelPending.Count > 0)
            {
                var batch = _directoryLabelPending.Take(AdLinuxLabelLookup.BatchSize)
                    .Select(c => (Row: c, Name: c.Name)).ToArray();
                foreach (var item in batch) _directoryLabelPending.Remove(item.Row);
                var result = await _adLinuxLabels!.LookupAsync(batch.Select(x => x.Name).ToArray(), token);
                if (_disposed) return;
                if (result.Error is { } error) _activity.Trace(null, error);
                foreach (var item in batch)
                {
                    if (!_subscribedComputers.Contains(item.Row) || item.Row.Name != item.Name) continue;
                    if (result.Values.TryGetValue(item.Name.Trim().TrimEnd('.'), out string? os))
                        item.Row.DirectoryOperatingSystem = os;
                    else if (result.Available)
                        item.Row.DirectoryOperatingSystem = null;
                }
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _activity.Trace(null, $"AD Linux labels unavailable: {ex.Message}"); }
        finally { _directoryLabelsRunning = false; }
    }

    /// <summary>Subscribe/unsubscribe row state changes and refresh the online/total summary.</summary>
    private void OnComputersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _listStatusDirty = true;
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (Computer c in _subscribedComputers)
            {
                c.PropertyChanged -= OnComputerStateChanged;
            }

            _subscribedComputers.Clear();
            _directoryLabelPending.Clear();
        }

        if (e.OldItems is not null)
        {
            foreach (Computer c in e.OldItems)
            {
                if (_subscribedComputers.Remove(c))
                {
                    c.PropertyChanged -= OnComputerStateChanged;
                    _directoryLabelPending.Remove(c);
                }
            }
        }

        IEnumerable<Computer> added = e.NewItems is not null
            ? e.NewItems.Cast<Computer>()
            : e.Action == NotifyCollectionChangedAction.Reset ? Computers : [];
        foreach (Computer c in added)
        {
            if (_subscribedComputers.Add(c))
            {
                c.PropertyChanged += OnComputerStateChanged;
                QueueDirectoryLabel(c);
            }
        }

        // The per-row subscribe/unsubscribe above ALWAYS runs immediately (never coalesced) so every row stays
        // live and the Reset/NewItems==null re-subscription is never skipped. Only the expensive whole-fleet
        // recompute is coalesced — a bulk add fires this per row, so doing it on the spot is O(N^2); the timer
        // does it once. RaiseFleetAggregates covers the full set this used to raise inline (+ VisibleRowCount).
        MarkFleetDirty();
    }

    private void OnComputerStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Computer.Name):
                _listStatusDirty = true;
                MarkFleetDirty();
                if (sender is Computer renamed)
                {
                    renamed.DirectoryOperatingSystem = null;
                    QueueDirectoryLabel(renamed);
                }
                break;
            // IsOnline drives OnlineSummary (a whole-list count). Every box's online result fires this during
            // an auto-check sweep, so COALESCE the recompute instead of re-counting the whole list per result
            // (this per-result whole-fleet recompute was the measured O(N^2) freeze). The row's own online dot
            // still updates immediately via its binding — only the fleet tally is coalesced.
            case nameof(Computer.IsOnline):
                MarkFleetDirty();
                break;
            // Progress ticks are the highest-frequency change funnelled through here during an install sweep,
            // and FleetProgress is the ONLY fleet aggregate whose value depends on UpdateProgress — so a tick
            // raises JUST FleetProgress, IMMEDIATELY (kept narrow + live for a smooth bar; never the full
            // recompute). EXACT match only — a null/blank PropertyName never lands here; it falls below.
            case nameof(Computer.UpdateProgress):
                OnPropertyChanged(nameof(FleetProgress));
                break;
            // PatchState / VitalityBand drive the fleet tallies (a null/blank "all changed" is folded in so a
            // coarse change still recomputes). These storm during scan / install / vitals sweeps — one per
            // result across the fleet — so COALESCE the whole-fleet recompute via the timer (O(N^2) → O(N)).
            // The row's own chip/band update immediately via its bindings; only the TALLIES are coalesced.
            case nameof(Computer.PatchState):
            case nameof(Computer.VitalityBand):
            case null:
            case "":
                MarkFleetDirty();
                break;
            // A vitals check populates OsBuild, which makes a box appear in the self-populating 2016 panel —
            // COALESCE the re-tally (it storms as the whole fleet gets classified during the sweep). The 2016
            // count/visibility AND the orphaned-filter reset are both in RaiseFleetAggregates.
            case nameof(Computer.OsBuild):
                MarkFleetDirty();
                break;
            // Install CU sets / a verified commit clears this flag; it feeds the "reboot needed" banner count.
            case nameof(Computer.StagedThisSession):
                MarkFleetDirty();
                break;
            // A scan result feeds the 2016 bar's "Scanned N of M" step; storms during a scan sweep, so coalesce.
            case nameof(Computer.LastScannedApplicable):
                MarkFleetDirty();
                break;
            // The operator marked/unmarked a SINGLE box for staged patching — a rare one-off action, not a
            // sweep storm — so raise immediately (the Staged column should appear/disappear at once).
            case nameof(Computer.RequiresStagedPatching):
                OnPropertyChanged(nameof(HasStagedServer2016));
                OnPropertyChanged(nameof(CuTargetSummary));
                OnPropertyChanged(nameof(CuLane));
                break;
        }
    }

    /// <summary>Re-publish all the derived fleet aggregates after a row state change.</summary>
    private void RaiseFleetChanged()
    {
        OnPropertyChanged(nameof(FleetSummary));
        OnPropertyChanged(nameof(HasFleetSummary));
        OnPropertyChanged(nameof(VitalsFleetSummary));
        OnPropertyChanged(nameof(HasVitalsFleetSummary));
        OnPropertyChanged(nameof(IsPatchOperationActive));
        OnPropertyChanged(nameof(IsPatchOperationOrFleetHeld)); // M11: drives band visibility
        OnPropertyChanged(nameof(FleetProgress));
        OnPropertyChanged(nameof(ShowUpdateFirstRunHint));
        // Live filtering can change the shown count as rows change state under an active filter.
        OnPropertyChanged(nameof(FilterStatus));
    }

    /// <summary>Request a coalesced recompute of the whole-fleet summaries. Cheap (O(1)): marks the tallies
    /// dirty and ensures the recompute timer is running. The actual O(N) recompute happens at most once per
    /// <see cref="FleetRecomputeWindow"/> on the UI thread (see <see cref="OnFleetRecomputeTick"/>), so an
    /// N-result sweep costs O(N) total instead of the old O(N^2) (one whole-list recompute per result).
    /// Called only on the UI thread (collection/view changes and row PropertyChanged all fire there).</summary>
    private void MarkFleetDirty()
    {
        if (_disposed)
        {
            return;
        }

        _fleetDirty = true;
        _fleetRecomputeTimer ??= CreateFleetRecomputeTimer();
        if (!_fleetRecomputeTimer.IsEnabled)
        {
            _fleetRecomputeTimer.Start();
        }
    }

    /// <summary>Creates the coalescing timer. A <see cref="DispatcherTimer"/> fires on the thread that creates
    /// it — the UI thread (the VM is built and operated on the UI thread, same as <see cref="_fleetBandHoldTimer"/>)
    /// — so the recompute and its property raises stay UI-thread, which the live-filtered grid requires.</summary>
    private DispatcherTimer CreateFleetRecomputeTimer()
    {
        var timer = new DispatcherTimer { Interval = FleetRecomputeWindow };
        timer.Tick += OnFleetRecomputeTick;
        return timer;
    }

    /// <summary>Coalescing tick: if anything was marked dirty since the last tick, recompute the fleet
    /// aggregates ONCE and clear the flag; otherwise stop (go idle). This guarantees the trailing edge — the
    /// LAST dirty mark is always followed by a tick that finds it dirty and recomputes, because the timer only
    /// stops on a tick that finds NOTHING dirty (and dirty is cleared only by a recompute). So the final
    /// tallies are exactly correct once the sweep ends; no final update is ever dropped.</summary>
    private void OnFleetRecomputeTick(object? sender, EventArgs e)
    {
        if (_fleetDirty)
        {
            _fleetDirty = false;
            RaiseFleetAggregates();
        }
        else
        {
            _fleetRecomputeTimer?.Stop();
        }
    }

    /// <summary>The COMPLETE set of whole-fleet aggregates a row-state or collection change can affect, raised
    /// together once by the coalescing timer. Superset union of what <see cref="OnComputersChanged"/>'s tail,
    /// the storm cases of <see cref="OnComputerStateChanged"/>, and <see cref="OnVisibleRowsChanged"/> each used
    /// to raise synchronously per change — so none goes stale. (Re-raising an aggregate whose value didn't
    /// actually change is harmless: WPF skips the binding update when the value is equal.)</summary>
    private void RaiseFleetAggregates()
    {
        RefreshListStatus();
        OnPropertyChanged(nameof(OnlineSummary));
        OnPropertyChanged(nameof(HasComputers));
        OnPropertyChanged(nameof(VisibleRowCount));
        OnPropertyChanged(nameof(GridOverlayState));
        OnPropertyChanged(nameof(ShowMachineGrid));
        OnPropertyChanged(nameof(ShowUpdateGrid));
        ScanTargetCommand.NotifyCanExecuteChanged();
        InstallTargetCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanInstallAll));
        OnPropertyChanged(nameof(Server2016Count));
        OnPropertyChanged(nameof(HasServer2016));
        OnPropertyChanged(nameof(HasStagedServer2016));
        OnPropertyChanged(nameof(CuTargetSummary));
        OnPropertyChanged(nameof(RebootNeededCount));
        OnPropertyChanged(nameof(HasRebootNeeded));
        OnPropertyChanged(nameof(RebootNeededText));
        OnPropertyChanged(nameof(CuLane));
        // The 2016 chip just vanished — never leave its (now-invisible) filter active hiding every row.
        if (!HasServer2016 && ActiveFilter == RowFilter.Server2016) { ActiveFilter = RowFilter.All; }
        RaiseFleetChanged();
    }

    // --- Windows Update lane (scan / install) ---

    /// <summary>Scans every row for applicable updates from the selected source.</summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanStartSweep))]
    private Task ScanUpdatesAsync() => RunPatchSweepAsync([.. Computers], ScanRowAsync, "Scan", _remoteSweepThrottle.Active);

    /// <summary>Downloads + installs applicable updates on every row (via a one-time SYSTEM task per host).</summary>
    /// <remarks>Install/Uninstall sweeps pass an INFINITE per-host timeout (like 2016 Clean up): the old 3-hour
    /// wall clock tore down actively-progressing installs mid-run (and its cleanup deleted the progress file
    /// under the live watcher). Two nets replace it: the lane's silence watchdog
    /// (<see cref="PatchOptions.NoResponseTimeout"/>) fails a dead/hung SESSION fast, and the watcher's
    /// task-state death probe reports an agent that dies without a terminal line (crash, EDR kill, or the
    /// task's 12h ExecutionTimeLimit) within ~16s — so a box writing progress is never cut off, and a dead
    /// one never spins forever.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanStartSweep))]
    private Task InstallUpdatesAsync() => RunPatchSweepAsync([.. Computers], (c, ct) => InstallRowAsync(c, ct), "Install",
        perHostTimeout: System.Threading.Timeout.InfiniteTimeSpan);

    /// <summary>Scans the given rows (right-click "Updates ▸ Scan"); empty ⇒ all rows.</summary>
    public Task ScanSelectedAsync(IReadOnlyList<Computer> rows) =>
        RunPatchSweepAsync(rows.Count > 0 ? rows : [.. Computers], ScanRowAsync, "Scan", _remoteSweepThrottle.Active);

    /// <summary>Installs on the given rows (right-click "Updates ▸ Install"); empty ⇒ all rows.</summary>
    public Task InstallSelectedAsync(IReadOnlyList<Computer> rows, bool allowPendingRebootInstall = false) =>
        RunPatchSweepAsync(rows.Count > 0 ? rows : [.. Computers],
            (c, ct) => InstallRowAsync(c, ct, allowPendingRebootInstall: allowPendingRebootInstall), "Install",
            perHostTimeout: System.Threading.Timeout.InfiniteTimeSpan);

    /// <summary>Registers a one-time SYSTEM task on each row to install at <paramref name="at"/>
    /// (instead of now). Populates the "Scheduled task" columns; the monitor clears them once the
    /// time passes.</summary>
    public Task ScheduleInstallSelectedAsync(IReadOnlyList<Computer> rows, DateTime at) =>
        RunPatchSweepAsync(rows.Count > 0 ? rows : [.. Computers], (c, ct) => InstallRowAsync(c, ct, at), "Schedule");

    // --- Software deploy (push a package + run it as SYSTEM) ---

    /// <summary>
    /// Stages an admin-supplied package to the given rows (right-click ▸ Stage software…). The source +
    /// destination are chosen in the Stage window; this runs a per-row copy through
    /// <see cref="IDeploymentService"/> (SMB, else WinRM) using the bounded patch sweep (a payload copy
    /// is heavy on the wire). Nothing is installed — the files are just delivered for the admin to run.
    /// </summary>
    /// <param name="sourcePath">The file or folder on this machine to copy.</param>
    /// <param name="sourceIsFolder">True when the source is a folder.</param>
    /// <param name="targetPath">The final file/folder path on each target.</param>
    /// <param name="packageName">For the activity log + row status.</param>
    public Task StageSelectedAsync(IReadOnlyList<Computer> rows, string sourcePath, bool sourceIsFolder, string targetPath, string packageName) =>
        // Bounded by the install throttle (a payload copy is heavy on the wire). No operationLabel:
        // staging tracks Command result, not PatchState, so the patch-style completion summary doesn't
        // apply — per-row results + the activity log carry the outcome.
        RunPatchSweepAsync(
            rows.Count > 0 ? rows : [.. Computers],
            (c, ct) => StageRowAsync(c, sourcePath, sourceIsFolder, targetPath, packageName, ct),
            operationLabel: null,
            CurrentInstallThrottle());

    /// <summary>Per-host stage: copy the package to the target and reflect the result on the row's
    /// Command result + the activity log. Nothing is executed on the target.</summary>
    private async Task StageRowAsync(Computer computer, string sourcePath, bool sourceIsFolder, string targetPath, string packageName, CancellationToken token)
    {
        computer.LastError = null;
        computer.CommandResult = $"Staging {packageName}…";
        try
        {
            StageResult result = await _deployment.StageAsync(
                computer.Name, sourcePath, sourceIsFolder, targetPath, CurrentPsCredential(), token);

            if (result.Ok)
            {
                // Preserve recovery/cleanup guidance returned after a successful publication.
                computer.CommandResult = $"{packageName}: {result.Message}";
                _activity.Info(computer.Name, $"Stage '{packageName}': {result.Message}");
            }
            else
            {
                computer.CommandResult = $"{packageName}: {result.Message}";
                computer.LastError = result.Message;
                _activity.Error(computer.Name, $"Stage '{packageName}' failed — {result.Message}");
            }
        }
        catch (OperationCanceledException ex)
        {
            computer.CommandResult = $"{packageName}: cancelled — {ex.Message}";
            _activity.Warn(computer.Name, $"Stage '{packageName}' cancelled — {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            computer.LastError = ex.Message;
            computer.CommandResult = $"{packageName}: failed — {ex.Message}";
            _activity.Error(computer.Name, $"Stage '{packageName}' failed — {ex.Message}");
        }
    }

    /// <summary>
    /// Registers a one-time SYSTEM scheduled task (<c>Vivre_Reboot</c>) on each selected machine that
    /// force-restarts it at <paramref name="at"/>. No agent needed — just <c>shutdown /r /f</c>.
    /// Populates the "Scheduled task" columns; the monitor clears them once the time passes.
    /// </summary>
    public async Task ScheduleRebootSelectedAsync(IReadOnlyList<Computer> rows, DateTime at, CancellationToken token = default)
    {
        // The operator's picked time means THIS host's wall-clock; the task is registered on the
        // remote box, so anchor it to an absolute UTC instant and assign it directly to StartBoundary
        // (a raw string keeps the Z that -At would strip). See ScheduleTimeFormatter.
        string startBoundary = ScheduleTimeFormatter.FormatStartBoundaryUtc(at);
        string script = $$"""
            $trigger   = New-ScheduledTaskTrigger -Once -At (Get-Date)
            $trigger.StartBoundary = '{{startBoundary}}'
            $action    = New-ScheduledTaskAction -Execute 'shutdown.exe' -Argument '/r /f /t 0 /c "Vivre scheduled reboot"'
            $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -RunLevel Highest
            $settings  = New-ScheduledTaskSettingsSet
            Register-ScheduledTask -TaskName 'Vivre_Reboot' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
            'OK'
            """;

        foreach (Computer computer in (rows.Count > 0 ? rows : [.. SelectedComputers]).ToList())
        {
            computer.LastError = null;
            computer.LastStatus = "Scheduling reboot…";

            // Per-row budget (the client-action bound, red-teamed to 60s in d600009: the linked CTS
            // covers the per-host WinRM gate wait + the 20s connect + the invoke, all inside
            // RunRemoteAsync). A hung box fails ITS OWN row and the loop moves on. SEQUENTIAL on
            // purpose — ScheduledNextRun is a live-filter input (RowMatchesFilter ▸ Scheduled) and the
            // bare awaits keep every row write on the UI thread; do NOT parallelize (the 7d8abd4
            // cross-thread class). CTS before try — the catch filters need it in scope.
            using var perHost = SweepPrimitives.PerHostBudget(token, TimeSpan.FromSeconds(ClientActionPerHostTimeoutSeconds));
            try
            {
                PSExecutionResult result = await _powerShell.RunOnHostAsync(computer.Name, script, CurrentPsCredential(), perHost.Token);

                ApplyScheduleOutcome(computer, at,
                    ScheduleRegistrationOutcome.Classify(result.HadErrors, result.Errors, unconfirmed: false));
            }
            catch (OperationCanceledException) when (perHost.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // The row timed out mid-request — we do NOT know whether Register-ScheduledTask landed,
                // and the safe direction is asymmetric (see ScheduleRegistrationOutcome): treat the box
                // as SCHEDULED with an honest couldn't-confirm, never as silently unscheduled.
                ApplyScheduleOutcome(computer, at,
                    ScheduleRegistrationOutcome.Classify(hadErrors: false, [], unconfirmed: true));
                _activity.Warn(computer.Name,
                    $"Schedule reboot: no answer within {ClientActionPerHostTimeoutSeconds}s — treating as scheduled; verify on the box.");
            }
            catch (OperationCanceledException)
            {
                // Operator cancel tripped MID-INVOKE for THIS row — the request was in flight, so this
                // row is just as unconfirmed as a timeout (chip lit) before we quit walking the list.
                // Rows never reached were never sent anything; their (dark) state is already the truth.
                ApplyScheduleOutcome(computer, at,
                    ScheduleRegistrationOutcome.Classify(hadErrors: false, [], unconfirmed: true));
                _activity.Warn(computer.Name,
                    "Schedule reboot cancelled mid-request — treating as scheduled; verify on the box.");
                return;
            }
            catch (Exception ex) when (token.IsCancellationRequested)
            {
                // A cancel racing a failure (the d600009 rule: cancellation can surface as a wrapped
                // exception, not an OCE) — same mid-invoke ambiguity as above, then quit walking.
                ApplyScheduleOutcome(computer, at,
                    ScheduleRegistrationOutcome.Classify(hadErrors: false, [], unconfirmed: true));
                _activity.Warn(computer.Name,
                    $"Schedule reboot cancelled mid-request — treating as scheduled; verify on the box. ({ex.Message})");
                return;
            }
            catch (Exception ex) when (ScheduleRegistrationOutcome.IsUnconfirmedFailure(ex))
            {
                // The box was reached (or we can't prove it wasn't) and then the failure hit — the
                // canonical case is a MID-INVOKE session drop (RemoteSessionLostException.AtConnect ==
                // false: "work may already be in flight"). Same asymmetry as the timeout: chip lit.
                ApplyScheduleOutcome(computer, at,
                    ScheduleRegistrationOutcome.Classify(hadErrors: false, [], unconfirmed: true));
                _activity.Warn(computer.Name,
                    $"Schedule reboot: lost the box mid-request — treating as scheduled; verify on the box. ({ex.Message})");
            }
            catch (Exception ex)
            {
                // Provably pre-execution (connect-phase session loss, Kerberos rejection, shell-init)
                // or a terminating in-script error — the task was NOT registered; dark is the truth.
                computer.LastStatus = "Schedule failed";
                computer.LastError = ex.Message;
                _activity.Error(computer.Name, $"Schedule reboot failed — {ex.Message}");
            }
        }
    }

    /// <summary>Applies one registration outcome to the row. TreatAsScheduled lights the Scheduled
    /// marker (and the <c>_scheduledTasks</c> tracking) even when UNCONFIRMED — a dark row over an
    /// armed <c>Vivre_Reboot</c> task is the dangerous direction (an unexpected reboot); a lit row
    /// over a task that never registered is merely a reboot that doesn't come.</summary>
    private void ApplyScheduleOutcome(Computer computer, DateTime at, ScheduleRegistrationOutcome outcome)
    {
        if (!outcome.TreatAsScheduled)
        {
            computer.LastStatus = outcome.Status;
            computer.LastError = outcome.Detail;
            _activity.Error(computer.Name, $"Schedule reboot failed — {outcome.Detail}");
            return;
        }

        _scheduledTasks.Record(computer.Name, "Vivre_Reboot", "Reboot", at, confirmed: outcome.Detail is null);
        RefreshScheduledDisplay(computer);

        if (outcome.Detail is null)
        {
            computer.LastStatus = $"Reboot scheduled for {at:g} (your time)";
            computer.UpdateMessage = FormatScheduledMessage(computer.ScheduledAction, computer.ScheduledNextRun ?? at);
            _activity.Info(computer.Name, $"Reboot scheduled for {at:g} (your time)");
        }
        else
        {
            // Unconfirmed: the call sites log the specific reason (timeout / mid-invoke drop / cancel)
            // — this method only writes the row state.
            computer.LastStatus = outcome.Status;
            computer.UpdateMessage = $"{FormatScheduledMessage(computer.ScheduledAction, computer.ScheduledNextRun ?? at)} — couldn't confirm; verify on the box";
            computer.LastError = outcome.Detail;
        }
    }

    /// <summary>
    /// Cancels any pending Vivre scheduled task (install or reboot — <c>Vivre_*</c>) on each selected
    /// machine and clears its "Scheduled task" columns. Safe: it only removes pending tasks.
    /// </summary>
    public async Task CancelScheduledTaskSelectedAsync(IReadOnlyList<Computer> rows, CancellationToken token = default)
    {
        // Verify by absence: after the unregister, re-query and report what survived — the chip may
        // only clear on the explicit REMOVED proof. Two layers, BOTH load-bearing (do not remove
        // either): the REMOVED/REMAINING output proves what actually remains on the box, and the
        // !HadErrors gate in Classify catches a failed enumeration too — a suppressed
        // -EA SilentlyContinue error still sets HadErrors, while a genuine wildcard no-match sets
        // nothing (verified against real 5.1), so a broken Task Scheduler can't fake a REMOVED.
        // Unregister keeps its default error action so its failures land in HadErrors/Errors.
        const string script = "Get-ScheduledTask -TaskName 'Vivre_*' -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false; $rem = @(Get-ScheduledTask -TaskName 'Vivre_*' -ErrorAction SilentlyContinue); if ($rem.Count -gt 0) { 'REMAINING: ' + ($rem.TaskName -join ', ') } else { 'REMOVED' }";
        foreach (Computer computer in (rows.Count > 0 ? rows : [.. SelectedComputers]).ToList())
        {
            computer.LastError = null;
            computer.LastStatus = "Cancelling scheduled task…";

            // Per-row budget (the client-action 60s bound — gate wait + 20s connect + invoke, see
            // ClientActionPerHostTimeoutSeconds): THE safety fix for this loop. A hung box previously
            // stalled the whole selection forever, leaving every later box's Vivre_Reboot task armed;
            // now it fails its own row at 60s and the rest of the list still gets cancelled. SEQUENTIAL
            // on purpose — ScheduledNextRun is a live-filter input and the bare awaits keep row writes
            // on the UI thread; do NOT parallelize. CTS before try — the catch filters need it in scope.
            using var perHost = SweepPrimitives.PerHostBudget(token, TimeSpan.FromSeconds(ClientActionPerHostTimeoutSeconds));
            try
            {
                PSExecutionResult result = await _powerShell.RunOnHostAsync(computer.Name, script, CurrentPsCredential(), perHost.Token);

                ScheduledTaskCancelOutcome outcome = ScheduledTaskCancelOutcome.Classify(
                    result.HadErrors,
                    [.. result.Output.Select(static o => o?.BaseObject?.ToString() ?? o?.ToString() ?? string.Empty)],
                    result.Errors);

                if (outcome.Cleared)
                {
                    // Verified: no Vivre_* task remains. Clear the scheduled state but leave a cancel
                    // breadcrumb on the row instead of blanking it: write the SAME text to the Patching
                    // "Windows update message" column as to Fleet Health's "Last status", so both grids
                    // read identically. It stays until the row's next action naturally replaces it.
                    computer.ScheduledAction = null;
                    computer.ScheduledNextRun = null;
                    _scheduledTasks.Remove(computer.Name);
                    string cancelStatus = ScheduledTaskMessage.CancelStatus(hadErrors: false);
                    computer.LastStatus = cancelStatus;
                    computer.UpdateMessage = cancelStatus;
                    _activity.Info(computer.Name, "Cancelled pending scheduled task(s).");
                }
                else
                {
                    // The unregister failed or couldn't be verified — a task (worst case Vivre_Reboot)
                    // may still fire, so the Scheduled chip and tracking stay honest (kept; the monitor
                    // still time-clears them at trigger time). The activity log is the durable record:
                    // the monitor nulls LastError on the next pass for an online box.
                    computer.LastStatus = outcome.Status;
                    computer.UpdateMessage = "Cancel failed — task may still fire";
                    computer.LastError = outcome.Detail;
                    _activity.Error(computer.Name, $"Cancel scheduled task failed — {outcome.Detail}");
                }
            }
            catch (OperationCanceledException) when (perHost.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // The row timed out — the unregister may or may not have run, so NEVER clear the
                // Scheduled marker here (the task may still fire; a wrongly-dark chip would hide a live
                // reboot). Fail THIS row honestly and keep walking the list.
                computer.LastStatus = "Timed out";
                computer.UpdateMessage = "Cancel failed — task may still fire";
                computer.LastError = $"Cancel timed out after {ClientActionPerHostTimeoutSeconds}s";
                _activity.Warn(computer.Name,
                    $"Cancel scheduled task timed out after {ClientActionPerHostTimeoutSeconds}s — the task may still fire; the Scheduled marker stays.");
            }
            catch (OperationCanceledException)
            {
                // Operator cancel = quit walking the list. Untouched rows keep their honest, lit
                // Scheduled state — Stop never un-schedules anything on a box.
                computer.LastStatus = "Cancelled";
                return;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                // A cancel racing a failure must read "Cancelled", never "failed" (the d600009 rule).
                computer.LastStatus = "Cancelled";
                return;
            }
            catch (Exception ex)
            {
                computer.LastStatus = "Cancel failed";
                computer.LastError = ex.Message;
                _activity.Error(computer.Name, $"Cancel scheduled task failed — {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Scans only the focused machine — wired to the side-panel "Scan" button that appears inside
    /// the empty-state hint when this scope has never been scanned for the focused row. Distinct
    /// from the toolbar's ScanUpdates (which sweeps every row), so the user can fill in just the
    /// machine they're looking at without re-scanning the whole tab.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanScanFocused))]
    private Task ScanFocusedAsync() =>
        FocusedComputer is { } c ? RunPatchSweepAsync([c], ScanRowAsync, "Scan", _remoteSweepThrottle.Active) : Task.CompletedTask;

    private bool CanScanFocused() => FocusedComputer is { } c && !_heldRows.ContainsKey(c.Name);

    /// <summary>Installs only the ticked updates on the focused machine (the side panel's "Install checked").</summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanInstallChecked))]
    private Task InstallCheckedAsync() =>
        FocusedComputer is { } c
            ? RunPatchSweepAsync([c], (c, ct) => InstallRowAsync(c, ct), "Install",
                perHostTimeout: System.Threading.Timeout.InfiniteTimeSpan)
            : Task.CompletedTask;

    /// <summary>Whether "Install checked" can run: Applicable scope, a focused machine with a scanned
    /// checklist, not held by a running operation, not patching, and NOT with a reboot pending (a
    /// pending reboot means just-installed updates still read as applicable and installing more would
    /// just be deferred by the agent's boot-busy guard — reboot first). Re-evaluated as boxes toggle /
    /// reboot state flips.</summary>
    public bool CanInstallChecked =>
        !IsInstalledMode && FocusedComputer is { } c && c.ApplicableUpdates.Count > 0
        && !c.IsPatching && c.RebootRequired != true
        && !_heldRows.ContainsKey(c.Name);

    /// <summary>Number of updates in the focused machine's Applicable list that were installed in
    /// this session (i.e. have <see cref="SelectableUpdate.InstalledThisSession"/> set). Zero when
    /// none have been installed or no machine is focused. Used by the summary line in the Updates panel.</summary>
    public int FocusedSessionInstalledCount =>
        FocusedComputer?.ApplicableUpdates.Count(u => u.InstalledThisSession) ?? 0;

    /// <summary>True when at least one session-installed update on the focused machine reported a
    /// reboot as required. Drives the "reboot pending" qualifier in the summary line.</summary>
    public bool FocusedSessionRebootPending =>
        FocusedComputer?.ApplicableUpdates.Any(u => u.InstalledThisSession && u.InstalledThisSessionRebootPending) == true;

    /// <summary>
    /// Uninstalls only the ticked updates on the focused machine. Only enabled in Installed scope
    /// and when at least one ticked update is actually uninstallable. The confirmation dialog lives
    /// in the view's code-behind so the VM doesn't pop UI directly.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanUninstallChecked))]
    public Task UninstallCheckedAsync() =>
        FocusedComputer is { } c
            ? RunPatchSweepAsync([c], UninstallRowAsync, "Uninstall",
                perHostTimeout: System.Threading.Timeout.InfiniteTimeSpan)
            : Task.CompletedTask;

    /// <summary>Whether "Uninstall checked" can run: Installed scope, the focused row not held by a
    /// running operation, and at least one ticked update that's actually removable. Bound by the
    /// button's enable-state (the button uses a Click handler for its confirm dialog) and re-evaluated
    /// live as boxes toggle, so it's disabled before a scan and whenever nothing removable is ticked.</summary>
    public bool CanUninstallChecked =>
        IsInstalledMode && FocusedComputer is { } c && !c.IsPatching
        && !_heldRows.ContainsKey(c.Name)
        && c.InstalledUpdates.Any(u => u.IsSelected && u.IsUninstallable);

    /// <summary>Ticks every update in the focused machine's checklist that the dock's filter shows
    /// (<paramref name="filter"/> is the filter box text). Hidden rows keep their current tick.</summary>
    [RelayCommand]
    private void SelectAllUpdates(string? filter) => SetAllUpdatesSelected(true, filter);

    /// <summary>Unticks every update in the focused machine's checklist, shown or hidden.</summary>
    [RelayCommand]
    private void SelectNoUpdates() => SetAllUpdatesSelected(false, null);

    private void SetAllUpdatesSelected(bool selected, string? filter)
    {
        if (FocusedComputer is not { } c)
        {
            return;
        }

        bool installed = IsInstalledMode;
        ObservableCollection<SelectableUpdate> target = installed ? c.InstalledUpdates : c.ApplicableUpdates;
        // "All" never selects a non-removable update in Installed scope (neither WUA nor DISM can
        // remove it), never re-ticks an update already installed this session in Applicable scope,
        // and never ticks a row the filter hides. "None" always clears every row.
        UpdateChecklistFilter.SetAll(target, selected, installed, filter);
    }

    // --- selection-aware toolbar (Scan/Install act on the selection, or all rows when none) ------

    /// <summary>"Scan selected (N)" when rows are selected, else "Scan all".</summary>
    public string ScanButtonLabel =>
        SelectedComputers.Count > 0 ? $"Scan selected ({SelectedComputers.Count})" : "Scan all";

    /// <summary>"Install selected (N)" when rows are selected, else "Install all".</summary>
    public string InstallButtonLabel =>
        SelectedComputers.Count > 0 ? $"Install selected ({SelectedComputers.Count})" : "Install all";

    /// <summary>Toolbar Scan: scoped to the selection, or every row when nothing's selected.
    /// Disabled when the tab has no machines (see <see cref="CanScanOrInstallAll"/>).</summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanScanOrInstallAll))]
    private Task ScanTarget() =>
        SelectedComputers.Count > 0 ? ScanSelectedAsync([.. SelectedComputers]) : ScanUpdatesAsync();

    /// <summary>Toolbar Install: scoped to the selection, or every row when nothing's selected.
    /// Disabled when the tab has no machines (see <see cref="CanScanOrInstallAll"/>).</summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanScanOrInstallAll))]
    private Task InstallTarget() =>
        SelectedComputers.Count > 0 ? InstallSelectedAsync([.. SelectedComputers]) : InstallUpdatesAsync();

    /// <summary>
    /// Fires <paramref name="action"/> against every selected row in parallel on the shared WinRM
    /// budget, bounded per box so one hung target can't stall the batch. Source-generated as
    /// <c>TriggerScheduleCommand</c>; bound to each right-click menu item with the action as the
    /// command parameter. Registered as a PASSIVE operation (registerRows: false) so the Stop button
    /// cancels it but it never blocks — or is blocked by — another running sweep.
    /// </summary>
    [RelayCommand]
    private async Task TriggerScheduleAsync(ScheduleAction? action)
    {
        // No ConfigureAwait(false) anywhere in this method or the per-row helper: LastError is a
        // live-filtering grid property, so every continuation must stay on the captured UI context.
        if (action is null)
        {
            return;
        }

        var rows = SelectedComputers.ToList();
        if (rows.Count == 0)
        {
            return;
        }

        (CancellationTokenSource cts, OperationRecord record) = BeginOperation(action.Label, rows, registerRows: false, suppressMonitor: true);
        try
        {
            Task work = Task.WhenAll(rows.Select(row => TriggerScheduleRowAsync(row, action, record, cts.Token)));
            // Stop frees the UI immediately even while a call lingers; per-row results already applied are kept.
            await SweepPrimitives.AwaitUnlessStoppedAsync(work, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Stop pressed — finished/in-flight rows keep their per-row results.
        }
        finally
        {
            EndOperation(cts, record);
        }
    }

    /// <summary>One client-action trigger against one box, bounded so a hung box can't stall the batch:
    /// the linked CTS drives cancellation into PSRunspaceHost, which stops/abandons and observes its own
    /// task — no belt needed on the WinRM path, unlike the DCOM enabler.</summary>
    private async Task TriggerScheduleRowAsync(Computer computer, ScheduleAction action, OperationRecord record, CancellationToken token)
    {
        using IDisposable slot = await _remoteSweepThrottle.AcquirePassiveAsync(token);
        using var perHost = SweepPrimitives.PerHostBudget(token, TimeSpan.FromSeconds(ClientActionPerHostTimeoutSeconds)); // before try — the catch filters need it in scope
        bool accepted = false;
        try
        {
            computer.LastError = null;
            computer.LastStatus = $"{action.Label}…";
            computer.CommandResult = computer.LastStatus;
            computer.LastStatus = await _configMgr.TriggerScheduleAsync(
                computer.Name, action, CurrentPsCredential(), perHost.Token);
            accepted = true;
            _activity.Info(computer.Name, computer.LastStatus);
        }
        catch (OperationCanceledException) when (perHost.IsCancellationRequested && !token.IsCancellationRequested)
        {
            computer.LastStatus = "Timed out";
            computer.LastError = $"{action.Label} timed out after {ClientActionPerHostTimeoutSeconds}s";
            _activity.Warn(computer.Name, $"{action.Label} timed out on {computer.Name} after {ClientActionPerHostTimeoutSeconds}s.");
        }
        catch (OperationCanceledException)
        {
            computer.LastStatus = "Cancelled";
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // A Stop racing a failure must read "Cancelled", never "failed" — the remote call may
            // surface cancellation as a wrapped SDK exception, not an OCE (and never spray Error lines).
            computer.LastStatus = "Cancelled";
        }
        catch (SccmQueryException ex)
        {
            computer.LastStatus = "Action failed";
            computer.LastError = ex.Message;
            _activity.Error(computer.Name, $"{action.Label} failed — {ex.Message}");
        }
        catch (RemoteShellInitException ex)
        {
            // Transient shell-init (MaxShellsPerUser / busy box) — calm retry message, Warn not Error.
            computer.LastStatus = "WinRM busy";
            computer.LastError = ex.Message;
            _activity.Warn(computer.Name, $"{action.Label} skipped — {ex.Message}");
        }
        catch (Exception ex) when (ex.IsWinRmUnavailable())
        {
            (string rowError, string logLine) = WinRmDeadEnd.Describe(action.Label, action.Label, ex);
            computer.LastStatus = "WinRM unavailable";
            computer.LastError = rowError;
            _activity.Warn(computer.Name, logLine);
        }
        catch (Exception ex)
        {
            // One degraded box must never abort the action on the rest of the selection — this closes
            // the old RemoteShellInitException escape that aborted the whole sweep.
            computer.LastStatus = "Action failed";
            computer.LastError = ex.Message;
            _activity.Error(computer.Name, $"{action.Label} failed — {ex.Message}");
        }
        finally
        {
            // Mirror the outcome into Command result (3rd column) like every other row action; Last status
            // is the 14th column and usually off-screen. Success text already names the action.
            computer.CommandResult = accepted ? computer.LastStatus : $"{action.Label}: {computer.LastStatus}";
            IncrementSweepCompleted(record);
        }
    }

    /// <summary>Explicit, read-only recovery check for the selected machines using this credential
    /// snapshot. The Core recovery service bounds the connection check and fences stale cache writes.</summary>
    public async Task RetryWinRmSelectedAsync()
    {
        if (!CanRetryWinRm || _powerShell is not IWinRmRecovery recovery) { return; }
        var rows = SelectedComputers.ToList();
        if (rows.Count == 0) { return; }
        ConnectionCredential? credential = _credentials.Current;
        var (cts, record) = BeginOperation("Retrying WinRM", rows, registerRows: false);
        _winRmRetryRunning = true;
        try
        {
            foreach (Computer row in rows) { row.CommandResult = "WinRM: waiting to retry…"; }
            await Task.WhenAll(rows.Select(row => RetryWinRmRowAsync(row, recovery, credential, record, cts.Token)));
        }
        finally
        {
            _winRmRetryRunning = false;
            EndOperation(cts, record);
        }
    }

    private async Task RetryWinRmRowAsync(Computer computer, IWinRmRecovery recovery,
        ConnectionCredential? credential, OperationRecord record, CancellationToken token)
    {
        bool acquired = false;
        try
        {
            await _retryWinRmThrottle.WaitAsync(token);
            acquired = true;
            token.ThrowIfCancellationRequested();
            computer.CommandResult = "WinRM: checking fresh connection…";
            WinRmRetryResult result = await recovery.RetryWinRmAsync(
                computer.Name, credential?.ToPowerShellCredential(), 5985, false, token);
            token.ThrowIfCancellationRequested();
            // Settings may change while the old credential is being checked. Its isolated cache verdict
            // remains valid for that connection, but cannot be advertised as verifying the new settings.
            if (!ReferenceEquals(credential, _credentials.Current))
            {
                computer.CommandResult = "WinRM: credentials changed — retry with current settings";
                _activity.Warn(computer.Name, computer.CommandResult);
                return;
            }
            computer.CommandResult = result.Outcome switch
            {
                WinRmRetryOutcome.Succeeded => "WinRM: connection verified",
                WinRmRetryOutcome.TimedOut => "WinRM: retry timed out",
                WinRmRetryOutcome.Cancelled => "WinRM: retry cancelled",
                _ => $"WinRM: retry failed — {result.Message}",
            };
            if (result.Outcome is WinRmRetryOutcome.Succeeded or WinRmRetryOutcome.Cancelled)
                _activity.Info(computer.Name, $"Retry WinRM: {result.Message}");
            else
                _activity.Warn(computer.Name, $"Retry WinRM: {result.Message}");
        }
        catch (OperationCanceledException)
        {
            computer.CommandResult = "WinRM: retry cancelled";
        }
        catch (Exception ex)
        {
            computer.CommandResult = $"WinRM: retry failed — {ex.Message}";
            _activity.Error(computer.Name, computer.CommandResult);
        }
        finally
        {
            if (acquired) { _retryWinRmThrottle.Release(); }
            IncrementSweepCompleted(record);
        }
    }

    /// <summary>
    /// Enables WinRM/PSRemoting (over DCOM) on the selected machines. Invoked from the
    /// context menu after the user confirms. Runs regardless of ping state — DCOM is a
    /// different channel, and these are exactly the machines WinRM can't reach yet.
    /// Parallel (capped at <see cref="_enableWinRmThrottle"/>) with a per-box time bound, so one
    /// hung box no longer strands the rest of the selection; registered as a PASSIVE operation
    /// (registerRows: false) so the Stop button cancels it but it never blocks — or is blocked
    /// by — another running sweep.
    /// </summary>
    public async Task EnableWinRmSelectedAsync()
    {
        // No ConfigureAwait(false) anywhere in this method or the per-row helper: LastError is a
        // live-filtering grid property, so every continuation must stay on the captured UI context.
        var rows = SelectedComputers.ToList();
        if (rows.Count == 0)
        {
            return;
        }

        (CancellationTokenSource cts, OperationRecord record) = BeginOperation("Enabling WinRM", rows, registerRows: false, suppressMonitor: true);
        try
        {
            Task work = Task.WhenAll(rows.Select(row => EnableWinRmRowAsync(row, record, cts.Token)));
            // Stop frees the UI immediately even while a CIM call lingers on its background thread;
            // per-row results already applied are kept.
            await SweepPrimitives.AwaitUnlessStoppedAsync(work, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Stop pressed — finished/in-flight rows keep their per-row results.
        }
        finally
        {
            EndOperation(cts, record);
        }
    }

    /// <summary>One Enable WinRM attempt against one box, bounded so a hung DCOM target can't stall
    /// the batch: the enabler carries its own 20s CIM timeouts, and the 25s WaitAsync belt covers the
    /// case CIM's timeout can't (the RPC connect to a fully-offline target).</summary>
    private async Task EnableWinRmRowAsync(Computer computer, OperationRecord record, CancellationToken token)
    {
        await _enableWinRmThrottle.WaitAsync(token);
        try
        {
            computer.LastError = null;
            computer.LastStatus = "Enabling WinRM…";
            Task<string> enable = _winRm.EnableAsync(computer.Name, _credentials.Current, token);
            // The 25s belt below may abandon this task (a Stop, or an RPC connect that outruns CIM's
            // own timeout); observe its eventual fault so an abandoned call can't resurface minutes
            // later as a global "Background task error" line — the same observer idiom as the sweep.
            _ = enable.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            computer.LastStatus = await enable.WaitAsync(TimeSpan.FromSeconds(25), token);
            _activity.Info(computer.Name, computer.LastStatus);
        }
        catch (OperationCanceledException)
        {
            computer.LastStatus = "Cancelled";
        }
        catch (TimeoutException)
        {
            computer.LastStatus = "Enable WinRM timed out";
            computer.LastError = "No response from DCOM within 25s";
            _activity.Warn(computer.Name, $"Enable WinRM timed out on {computer.Name} — no DCOM response within 25s.");
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // CIM cancellation surfaces as CimException → WinRmEnableException, not OCE — a Stop
            // must read "Cancelled", never "failed" (and never spray Error log lines).
            computer.LastStatus = "Cancelled";
        }
        catch (Exception ex)
        {
            computer.LastStatus = "Enable WinRM failed";
            computer.LastError = ex.Message;
            _activity.Error(computer.Name, $"Enable WinRM failed — {ex.Message}");
        }
        finally
        {
            _enableWinRmThrottle.Release();
            IncrementSweepCompleted(record);
        }
    }

    /// <summary>
    /// Force-reboots the selected machines now (<c>shutdown /r /f /t 5</c> — the small delay lets the
    /// WinRM call return cleanly before the box goes down). The most common Windows-Update follow-up;
    /// invoked from the context menu after the user confirms. The monitor reports each box back online.
    /// On a WinRM Kerberos AUTH rejection — where the command provably never reached the box — the
    /// runner completes the SAME confirmed reboot over the DCOM → SMB/SCM trigger the Reboot Wave
    /// already uses there (see <see cref="ForceRebootRunner"/>); any other failure surfaces as before,
    /// no fallback, so an ambiguous WinRM failure can never double-reboot a box.
    /// </summary>
    public async Task RebootForceSelectedAsync(IReadOnlyList<Computer> rows, CancellationToken token = default)
    {
        List<Computer> targets = [.. rows];

        foreach (Computer row in targets)
        {
            row.LastError = null;
            row.UnverifiedRebootProbeOnly = false;
            row.ForceRebootAwaitingVerify = false;
            row.ForceRebootAwaitingRestartEvidence = false;
            row.LastStatus = "Rebooting (force)…";
            // Same text in the Reboot message column (the Patching grid has no Last-status column, so
            // without this the whole attempt is invisible there — the incident's blind spot). The
            // runner's narration hook then reports the DCOM hand-off live if the Kerberos fallback fires.
            row.RebootMessage = "Rebooting (force)…";
        }

        // PHASE 1 — uptime baselines for the WHOLE set, concurrently. The baseline must still be taken
        // BEFORE its box is told to go down (that ordering is what makes the uptime proof mean anything, and
        // it holds for every row here because this phase completes before any dispatch). Taking them one at a
        // time put an unreachable box's full DCOM timeout in front of every REMAINING row's reboot, so a
        // multi-row Force reboot could sit for minutes before the last box was told anything. Running them
        // together bounds this phase by the slowest single read instead of their sum. Still through the shared
        // _bootTimeThrottle — no private lane — and no Task.Run / ConfigureAwait(false): every read starts on
        // this UI context and returns to it, which the row writes below require.
        BootTimeReading?[] baselines =
            await Task.WhenAll(targets.Select(c => CaptureRebootBaselineAsync(c.Name, token)));

        // PHASE 2 — dispatch, deliberately UNCHANGED: same rows, same order, one at a time. Making the READ
        // concurrent is safe; making the reboot dispatch concurrent would change a reboot path, so it stays
        // exactly as it was.
        for (int i = 0; i < targets.Count; i++)
        {
            Computer computer = targets[i];
            BootTimeReading? rebootBaseline = baselines[i];
            int rebootGeneration = ForceRebootDispatchEvidence.BeginDispatch(computer);
            try
            {
                ForceRebootResult result = await _forceReboot.RebootAsync(
                    computer.Name, CurrentPsCredential(), token,
                    new Progress<string>(s =>
                    {
                        if (ForceRebootDispatchEvidence.IsCurrentDispatch(computer, rebootGeneration))
                        {
                            computer.RebootMessage = s;
                        }
                    }));

                // Another authorized Force click may have completed while this dispatch was awaiting its
                // transport. Its generation owns all row narration and watcher setup; this older result must
                // not replace the newer watcher claim or overwrite newer evidence state.
                if (!ForceRebootDispatchEvidence.IsCurrentDispatch(computer, rebootGeneration))
                {
                    continue;
                }

                if (result.Error is { } error)
                {
                    // The WinRM channel worked and shutdown.exe itself reported the failure — same surface
                    // as before this runner existed; deliberately no fallback (double-act risk).
                    computer.LastStatus = "Reboot command failed";
                    computer.LastError = error;
                    computer.RebootMessage = $"Reboot failed {DateTime.Now:HH:mm} — {error}";
                    _activity.Error(computer.Name, $"Force reboot failed — {error}");
                }
                else if (result.Dispatch == RebootDispatch.AlreadyInProgress)
                {
                    // Only the DCOM/SMB fallback reports this (Win32 1115): the box is already going down
                    // on its own — going-offline, not a failure, and nothing gets re-fired.
                    computer.LastStatus = "Shutdown already in progress — going down";
                    computer.WasConfirmedOnline = true; // reached over remoting — genuinely managed, so track its return
                    computer.RebootMessage = $"Forced reboot sent {DateTime.Now:HH:mm} — a shutdown was already in progress";
                    _activity.Info(computer.Name, "Force reboot: a shutdown is already in progress — the box is going down on its own.");
                    _rebootRecheckBudget[computer.Name] = PostBootRebootRechecks;
                    // A hand Force reboot rejoins the verify arc: when the box returns and the monitor's probe
                    // answers definitively clean, it runs the same post-reboot recheck the wave's Done arm does.
                    computer.ForceRebootAwaitingVerify = true;
                    StartFastRebootWatch(computer, rebootBaseline, computer.LastStatus, rebootGeneration, token);
                }
                else if (result.Dispatch is RebootDispatch.Uncertain or RebootDispatch.EscalatedToForcedUncertain)
                {
                    computer.LastStatus = "Reboot not confirmed — checking for restart";
                    computer.WasConfirmedOnline = true;
                    computer.RebootMessage = $"Reboot not confirmed {DateTime.Now:HH:mm} — checking for restart";
                    _activity.Warn(computer.Name,
                        "Force reboot dispatch was not acknowledged — checking offline/uptime evidence; no additional reboot was sent.");
                    ForceRebootDispatchEvidence.BeginUncertain(computer);
                    StartFastRebootWatch(computer, rebootBaseline, computer.LastStatus, rebootGeneration, token);
                }
                else
                {
                    // Issued — or, in theory only, EscalatedToForced. The runner always asks the trigger for
                    // the FORCED form and the trigger escalates only a refused GRACEFUL call, so that value
                    // is unreachable here; if it ever arrived it would mean exactly what this arm already
                    // says (the box is going down under a forced reboot), so it is handled identically.
                    computer.LastStatus = "Reboot forced — going down";
                    computer.WasConfirmedOnline = true; // the reboot ran over WinRM or DCOM/SMB — genuinely managed, so track its return
                    computer.RebootMessage = result.Channel == ForceRebootChannel.Dcom
                        ? $"Forced reboot sent {DateTime.Now:HH:mm} (DCOM)"
                        : $"Forced reboot sent {DateTime.Now:HH:mm}";
                    _activity.Info(computer.Name, result.Channel == ForceRebootChannel.Dcom
                        ? "Forced reboot — WinRM auth rejected (Kerberos); completed over the DCOM/SMB channel"
                        : "Forced reboot (shutdown /r /f /t 5)");
                    // Once the machine comes back online the monitor will re-probe reboot-pending status
                    // (up to PostBootRebootRechecks times) so the Reboot Pending column clears automatically.
                    _rebootRecheckBudget[computer.Name] = PostBootRebootRechecks;
                    // A hand Force reboot rejoins the verify arc: when the box returns and the monitor's probe
                    // answers definitively clean, it runs the same post-reboot recheck the wave's Done arm does.
                    computer.ForceRebootAwaitingVerify = true;
                    StartFastRebootWatch(computer, rebootBaseline, computer.LastStatus, rebootGeneration, token);
                }
            }
            catch (OperationCanceledException)
            {
                if (ForceRebootDispatchEvidence.IsCurrentDispatch(computer, rebootGeneration))
                {
                    computer.LastStatus = "Cancelled";
                }
                throw;
            }
            catch (Exception ex)
            {
                // Includes the trigger's both-channels-failed InvalidOperationException (DCOM + SMB/SCM
                // reasons in one message) and every non-Kerberos WinRM failure — surfaced, never retried.
                if (ForceRebootDispatchEvidence.IsCurrentDispatch(computer, rebootGeneration))
                {
                    computer.LastStatus = "Reboot command failed";
                    computer.LastError = ex.Message;
                    computer.RebootMessage = $"Reboot failed {DateTime.Now:HH:mm} — {ex.Message}";
                    _activity.Error(computer.Name, $"Force reboot failed — {ex.Message}");
                }
            }
        }
    }

    /// <summary>Reads the pre-reboot boot time through the SAME 8-slot throttle every other boot-time read
    /// uses — the fast watch must not get its own private lane.</summary>
    /// <summary>
    /// One force-reboot boot-time read: the bulk sub-pool FIRST, then the shared throttle — never the shared
    /// one alone. That ordering is what reserves slots for the monitor; taking only the shared throttle here
    /// is the bug this exists to prevent. Both are released in <c>finally</c>, and each wait sits outside its
    /// own try so a cancelled wait cannot release a slot it never took.
    /// </summary>
    private async Task<BootTimeReading?> ReadBootTimeForRebootAsync(string host, CancellationToken token)
    {
        await _bootTimeBulkSlots.WaitAsync(token);
        try
        {
            await _bootTimeThrottle.WaitAsync(token);
            try
            {
                return await _bootTime.ReadAsync(host, token);
            }
            finally
            {
                _bootTimeThrottle.Release();
            }
        }
        finally
        {
            _bootTimeBulkSlots.Release();
        }
    }

    private async Task<BootTimeReading?> CaptureRebootBaselineAsync(string host, CancellationToken token)
    {
        try
        {
            return await ReadBootTimeForRebootAsync(host, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _activity.Trace(host, $"Reboot baseline boot time unreadable: {ex.Message}");
            return null;   // unreadable baseline = no proof is possible; the watch says so rather than guessing
        }
    }

    /// <summary>Starts the per-row fast watch, at most one per host. Started (never awaited) from the UI
    /// context so its own awaits keep it — no <c>Task.Run</c>, no <c>ConfigureAwait(false)</c>.</summary>
    private void StartFastRebootWatch(
        Computer computer,
        BootTimeReading? baseline,
        string expectedStatus,
        int rebootGeneration,
        CancellationToken token)
    {
        // Publish the newest dispatch identity before its watcher starts. Any older watcher remains harmless:
        // it checks this identity after every await and its conditional finally cannot remove this claim.
        _fastRebootWatches[computer.Name] = rebootGeneration;
        RunFastRebootWatchAsync(computer, baseline, expectedStatus, rebootGeneration, token).Forget(_activity, "Reboot watch");
    }

    /// <summary>
    /// Watches ONE force-rebooted row closely enough to catch a machine that reboots faster than the monitor
    /// can see. Proof is a boot time that advanced past <see cref="RebootWave.UptimeProofMargin"/> — the wave's
    /// own evidence — NOT an observed drop, which is exactly what the monitor misses on a fast VM.
    /// <para>
    /// It defers rather than competes: it stands down the moment the monitor sees the box go offline (that
    /// path writes everything correctly), and every write is gated by the SAME three-leg freshness check the
    /// detached verify arc uses, so a newer probe or a sweep that claimed the row always wins.
    /// </para>
    /// </summary>
    private async Task RunFastRebootWatchAsync(
        Computer computer,
        BootTimeReading? baseline,
        string expectedStatus,
        int rebootGeneration,
        CancellationToken token)
    {
        try
        {
            var sinceDispatch = System.Diagnostics.Stopwatch.StartNew();

            // No baseline (the pre-reboot read failed) → no proof is POSSIBLE, so don't burn a full window of
            // DCOM reads pretending otherwise. The reboot itself already went out — that is what the operator
            // ordered and it is unaffected. Fall straight through to the backstop so this row still lands
            // honestly instead of sitting on "going down" forever, and say once why it can't be proven.
            if (baseline is null)
            {
                _activity.Warn(
                    computer.Name,
                    "Couldn't read the uptime before the reboot, so this reboot can't be proven — falling back to normal monitoring. If monitoring doesn't see it go offline either, the row will be left Unverified and will need a re-check.",
                    InstanceTag);
                await GiveUpUnprovenRebootAsync(
                    computer, sinceDispatch.Elapsed, expectedStatus, rebootGeneration, token);
                return;
            }

            while (sinceDispatch.Elapsed < FastRebootWatch.Window)
            {
                await Task.Delay(FastRebootWatch.Interval, token);

                if (!IsCurrentFastRebootWatch(computer, rebootGeneration))
                {
                    return;
                }

                if (FastRebootWatch.ShouldStandDown(computer.IsOnline))
                {
                    return;   // the monitor saw the drop — the normal transition owns this row, backstop included
                }

                // NOTE the gate here is the row-CLAIM leg only, deliberately NOT the reboot generation.
                // This method arms _rebootRecheckBudget on the very row it watches, which makes the monitor
                // probe reboot-pending every pass, and every definite probe bumps the generation. Gating on
                // the generation therefore had this watch destroy itself within one or two passes — and,
                // because that exit skipped the backstop, it left the row in exactly the stuck state the
                // watch exists to prevent. A reboot-pending answer is not newer evidence about whether the
                // box rebooted; an operation CLAIMING the row is, and that is what we still defer to.
                if (IsRowClaimed(computer.Name))
                {
                    break;   // a sweep owns this row now — fall through to the backstop, don't vanish
                }

                // Bulk sub-pool + shared throttle, same as the baseline read: a tab-full of watches polling
                // every 5s must never crowd the monitor out of the shared pool.
                BootTimeReading? current = await ReadBootTimeForRebootAsync(computer.Name, token);

                if (!IsCurrentFastRebootWatch(computer, rebootGeneration))
                {
                    return;
                }

                if (UptimeRebootProof.IsProven(baseline, current, sinceDispatch.Elapsed))
                {
                    await ApplyProvenReturnAsync(computer, expectedStatus, rebootGeneration, token);
                    return;
                }
            }

            await GiveUpUnprovenRebootAsync(computer, sinceDispatch.Elapsed, expectedStatus, rebootGeneration, token);
        }
        catch (OperationCanceledException)
        {
            // Stop / tab closed — we learned nothing, so change nothing.
        }
        catch (Exception ex)
        {
            // Detached: nothing observes this task, so a fault must not vanish.
            _activity.Error(computer.Name, $"Post-reboot watch failed — {ex.Message}", InstanceTag);
        }
        finally
        {
            ((ICollection<KeyValuePair<string, int>>)_fastRebootWatches)
                .Remove(new KeyValuePair<string, int>(computer.Name, rebootGeneration));
        }
    }

    private bool IsCurrentFastRebootWatch(Computer computer, int generation) =>
        computer.ForceRebootGeneration == generation
        && _fastRebootWatches.TryGetValue(computer.Name, out int current)
        && current == generation;

    /// <summary>
    /// Writes everything the offline→online transition would have written for a row whose reboot was proven
    /// by boot time instead of by an observed drop. Deliberately reuses the transition's OWN strings and
    /// bookkeeping so the two paths cannot drift apart.
    /// </summary>
    private async Task ApplyProvenReturnAsync(
        Computer computer,
        string expectedStatus,
        int rebootGeneration,
        CancellationToken token)
    {
        // Re-check AT the write, not just before the read: the boot-time read above sits behind a semaphore
        // wait plus an 8s DCOM query, and a sweep can claim the row inside that window. The verify arc's own
        // handlers re-check immediately before writing for exactly this reason.
        if (!IsCurrentFastRebootWatch(computer, rebootGeneration)
            || !string.Equals(computer.LastStatus, expectedStatus, StringComparison.Ordinal)
            || IsRowClaimed(computer.Name))
        {
            return;
        }

        // Same bookkeeping the transition does: a box that just booted must be re-probed, and a degraded
        // flag from before the reboot is stale. Leaving these is how a row ends up in a state nothing ever
        // probes again — which is exactly how the field row got permanently stuck.
        _degradedHosts.TryRemove(computer.Name, out _);
        _rebootRecheckBudget[computer.Name] = PostBootRebootRechecks;
        if (computer.ForceRebootAwaitingRestartEvidence)
        {
            ForceRebootDispatchEvidence.RecordRestartEvidence(computer, rebootGeneration);
        }

        // No drop was observed, so there is no honest down-duration to report — the transition's own
        // no-downtime wording is precisely this case, reused verbatim rather than approximated.
        computer.WentOfflineAt = null;
        computer.LastStatus = "Online";
        computer.LastError = null;   // the transition clears this too; a probe blip during the reboot leaves text here
        string back = $"Back online {DateTime.Now:HH:mm}";
        computer.RebootMessage = back;
        _activity.Info(computer.Name, back, InstanceTag);

        // Last, because it awaits: re-read "Last reboot" through the same helper the transition calls.
        await RefreshLastBootTimeAsync(computer, token);
    }

    /// <summary>
    /// The backstop that makes "stuck on <c>Reboot forced — going down</c> forever" impossible. Fires only
    /// once the wave's FORCED go-offline window has passed with neither an observed drop nor a boot-time
    /// advance — standing down at the fast window is not the same as giving up, and a genuinely slow box
    /// must not be called failed while it is still legitimately committing.
    /// </summary>
    private async Task GiveUpUnprovenRebootAsync(
        Computer computer,
        TimeSpan alreadyWatched,
        string expectedStatus,
        int rebootGeneration,
        CancellationToken token)
    {
        TimeSpan forcedWindow = RebootWaveOptions.Default.ForcedGoOfflineWindow;
        TimeSpan remaining = forcedWindow - alreadyWatched;

        // Sliced, not one long sleep. A single Delay for the whole remainder held this host's watch claim —
        // and so blocked any later Force reboot's watch — for the full window even when the monitor had
        // already seen the box drop seconds in. Re-checking on the monitor's own cadence lets the common
        // case release in seconds. No DCOM here: these are field reads, so slicing costs nothing.
        while (remaining > TimeSpan.Zero)
        {
            TimeSpan slice = remaining < FastRebootWatch.GiveUpPollInterval ? remaining : FastRebootWatch.GiveUpPollInterval;
            await Task.Delay(slice, token);
            remaining -= slice;

            if (!IsCurrentFastRebootWatch(computer, rebootGeneration))
            {
                return;
            }

            if (FastRebootWatch.ShouldStandDown(computer.IsOnline) || IsRowClaimed(computer.Name))
            {
                return;   // someone with better information owns this row now
            }
        }

        if (!IsCurrentFastRebootWatch(computer, rebootGeneration)
            || FastRebootWatch.ShouldStandDown(computer.IsOnline)
            || IsRowClaimed(computer.Name))
        {
            return;   // someone with better information owns this row now
        }

        // Only rewrite the row if it is STILL sitting on the exact status this dispatch wrote. Captured at
        // dispatch rather than compared against a literal, so it covers both arms (the forced one and the
        // "shutdown already in progress" one) and cannot be silently disabled by a wording edit. Anything
        // else means another path already resolved the row and this backstop has nothing to correct.
        if (!string.Equals(computer.LastStatus, expectedStatus, StringComparison.Ordinal))
        {
            return;
        }

        // Honest landing, existing semantics: never green, never left mid-progress. Only assert "Online" if
        // the monitor actually established it — with monitoring off, IsOnline is null and claiming Online
        // would put that word next to a grey dot.
        if (computer.IsOnline == true)
        {
            computer.LastStatus = "Online";
        }

        VerifyArcTimeout.MarkUnverified(computer);
        ForceRebootDispatchEvidence.ExpireUnverified(computer);
        _activity.Warn(
            computer.Name,
            $"Force reboot: no reboot could be proven within {forcedWindow.TotalMinutes:N0} min — the box was never seen to go offline and its uptime never reset. Left Unverified.",
            InstanceTag);
    }

    /// <summary>
    /// Sets WhatsUp Gold maintenance mode (enter/exit) for <paramref name="computers"/> in the
    /// background (fire-and-forget from the caller): it runs the WUG set under Windows PowerShell 5.1
    /// (mapping names → WUG DeviceIds server-side — it does NOT run on the target machines) and reports
    /// progress live into each row's <c>Command result</c> column + the activity log, so the caller can
    /// close its dialog and keep working. <paramref name="password"/> is the WhatsUp Gold login, kept
    /// separate from the target/remote credential and never stored; it's turned into plaintext only to
    /// hand to the child process via an environment variable (never logged or put on a command line).
    /// </summary>
    public async Task SetWugMaintenanceAsync(
        IReadOnlyList<Computer> computers,
        bool enable,
        string server,
        string username,
        System.Security.SecureString password,
        string reason,
        CancellationToken token = default)
    {
        if (computers.Count == 0)
        {
            return;
        }

        string mode = enable ? "ON" : "OFF";
        IReadOnlyList<string> names = [.. computers.Select(c => c.Name)];

        // Immediate per-row feedback in the grid + a start line in the activity log.
        foreach (Computer c in computers)
        {
            c.CommandResult = $"WhatsUp Gold: setting maintenance {mode}…";
        }

        _activity.Info(null, $"WhatsUp Gold: setting maintenance {mode} for {names.Count} machine(s)…");

        // Live step updates from the run (constructed here, on the UI thread, so reports marshal back
        // to it). The WUG inventory pull is genuinely slow on a large install, so we show progress and
        // give it a generous cap rather than cutting a working run off at an arbitrary few minutes.
        var progress = new Progress<string>(step => _activity.Info(null, $"WhatsUp Gold: {step}"));

        WugMaintenanceResult result;
        try
        {
            string plain = new System.Net.NetworkCredential(string.Empty, password).Password;
            result = await WugMaintenance.RunAsync(names, enable, server, username, plain, reason, TimeSpan.FromMinutes(10), token, progress);
        }
        catch (OperationCanceledException)
        {
            // The operator cancelled — that is NOT a WUG failure. Leave a neutral per-row note and an info
            // line, rather than stamping every row "failed — The operation was canceled."
            foreach (Computer c in computers)
            {
                c.CommandResult = "WhatsUp Gold: cancelled";
            }

            _activity.Info(null, "WhatsUp Gold maintenance cancelled.");
            return;
        }
        catch (Exception ex)
        {
            foreach (Computer c in computers)
            {
                c.CommandResult = $"WhatsUp Gold: failed — {ex.Message}";
            }

            _activity.Error(null, $"WhatsUp Gold maintenance failed — {ex.Message}");
            return;
        }

        // The overall batch may be partial; only names confirmed changed get a success row.
        var unmatched = new HashSet<string>(result.Unmatched, StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(result.AmbiguousNames ?? [], StringComparer.OrdinalIgnoreCase);
        var lookupErrors = new HashSet<string>(result.LookupErrorNames ?? [], StringComparer.OrdinalIgnoreCase);
        var succeeded = new HashSet<string>(result.SucceededNames ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (Computer c in computers)
        {
            c.CommandResult = ambiguous.Contains(c.Name) ? WugRowText.Ambiguous
                : lookupErrors.Contains(c.Name) ? WugRowText.LookupError
                : unmatched.Contains(c.Name) ? WugRowText.NoMatchingDevice
                : succeeded.Contains(c.Name) || (result.SucceededNames is null && result.Ok)
                    ? $"WhatsUp Gold: maintenance {mode}"
                    : "WhatsUp Gold: change not confirmed";
        }

        string summary = $"WhatsUp Gold maintenance {mode}: {result.DevicesSet} device(s) changed, "
            + $"{unmatched.Count} unmatched, {ambiguous.Count} ambiguous, {lookupErrors.Count} lookup failed";
        if (result.Ok && ambiguous.Count == 0 && lookupErrors.Count == 0)
            _activity.Info(null, summary);
        else if (result.DevicesSet > 0)
            _activity.Warn(null, $"{summary} — partial coverage. {result.Error}");
        else
            _activity.Error(null, $"{summary}. {result.Error}");
    }

    /// <summary>
    /// Reads the current WhatsUp Gold maintenance state for <paramref name="computers"/> in the
    /// background, streaming each machine's state onto its row as WUG answers. READ-ONLY — it never
    /// sets maintenance; it writes each machine's current state into its <c>Command result</c> column
    /// and adds one activity-log summary. Stop cancels it (a passive operation — it lights the toolbar
    /// Stop without blocking other sweeps); a second check supersedes the first. <b>Must be called on
    /// the UI thread</b> — the method body, the <see cref="Progress{T}"/> callbacks, and every
    /// continuation run on the dispatcher, which is what keeps the grid writes thread-safe.
    /// <paramref name="password"/> is the WhatsUp Gold login, kept separate from the target/remote
    /// credential and never stored; it's turned into plaintext only inside the reused wrapper
    /// (<see cref="GetWugMaintenanceStateAsync"/>).
    /// </summary>
    public async Task CheckWugStateAsync(
        IReadOnlyList<Computer> computers,
        string server,
        string username,
        System.Security.SecureString password,
        CancellationToken token = default)
    {
        if (computers.Count == 0)
        {
            return;
        }

        // Supersede: a second check takes over. Cancel the old run (the launcher kills its child), stamp
        // its unreached rows the aborted state, and say so — a superseded run must never look completed.
        if (_wugCheckRun is { } old)
        {
            try { old.Cts.Cancel(); } catch (ObjectDisposedException) { /* already retired */ }
            foreach (string name in old.Pending)
            {
                if (old.RowsByName.TryGetValue(name, out Computer? oc)) { oc.CommandResult = WugRowText.NotChecked; }
            }

            _activity.Info(null, $"WhatsUp Gold: previous state check superseded — {WugMaintenance.ComposeStoppedMessage(old.Seen, old.Total)}");
            _wugCheckRun = null;
        }

        var (cts, record) = BeginOperation("Checking WhatsUp Gold state", computers, registerRows: false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, token);
        try
        {
            int gen = ++_wugCheckGeneration;
            IReadOnlyList<string> names = [.. computers.Select(c => c.Name)];

            var rowsByName = new Dictionary<string, Computer>(StringComparer.OrdinalIgnoreCase);
            foreach (Computer c in computers) { rowsByName[c.Name] = c; }   // last-wins on duplicate names

            var run = new WugStateCheckRun
            {
                Generation = gen,
                Cts = cts,
                Total = computers.Count,
                RowsByName = rowsByName,
                Pending = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase),
            };
            _wugCheckRun = run;

            foreach (Computer c in computers) { c.CommandResult = WugRowText.Checking; }
            _activity.Info(null, $"WhatsUp Gold: checking maintenance state for {computers.Count} machine(s)…");

            // THE SOLE PER-ROW WRITER while the read streams. Constructed HERE, on the UI thread, so it
            // captures the dispatcher context and every callback runs on the dispatcher (same mechanism as
            // SetWugMaintenanceAsync's progress) — never write CommandResult from the stdout reader thread.
            var progress = new Progress<Vivre.Core.Wug.WugDeviceState>(d =>
            {
                if (gen != _wugCheckGeneration || _wugCheckRun != run) { return; } // superseded or finalized
                if (!run.RowsByName.TryGetValue(d.Name, out Computer? c)) { return; }
                if (!run.Pending.Remove(d.Name)) { return; }                     // count each input once
                IncrementSweepCompleted(record);                                 // honest N/M in the sweep narration
                if (d.Outcome == WugLookupOutcome.Ambiguous) { c.CommandResult = WugRowText.Ambiguous; run.Ambiguous++; }
                else if (d.Outcome == WugLookupOutcome.LookupError) { c.CommandResult = WugRowText.LookupError; run.LookupErrors++; }
                else if (!d.Matched)               { c.CommandResult = WugRowText.NoMatchingDevice;  run.NoMatch++; }
                else if (d.InMaintenance == true)  { c.CommandResult = WugRowText.ComposeInMaintenance(d.Reason, d.User, d.SinceUtc); run.InMaint++; }
                else if (d.InMaintenance == false) { c.CommandResult = WugRowText.NotInMaintenance;  run.NotIn++; }
                else                               { c.CommandResult = WugRowText.StateUnknown;      run.Unknown++; }
            });

            Vivre.Core.Wug.WugMaintenanceStateResult result;
            try
            {
                // NO ConfigureAwait(false): the dispatcher continuation keeps the reconcile UI-thread-safe.
                // The linked token preserves the caller's `token` semantics AND wires Stop's CTS in.
                result = await GetWugMaintenanceStateAsync(names, server, username, password, linked.Token, progress);
            }
            catch (OperationCanceledException)
            {
                // Stop (or supersede) — the launcher already killed the child. If this run is still
                // current, stamp what never resolved and say so LOUDLY: an aborted run must never be
                // indistinguishable from a completed one.
                if (gen == _wugCheckGeneration)
                {
                    foreach (string name in run.Pending)
                    {
                        if (run.RowsByName.TryGetValue(name, out Computer? c)) { c.CommandResult = WugRowText.NotChecked; }
                    }

                    _activity.Info(null, $"WhatsUp Gold state check: {WugMaintenance.ComposeStoppedMessage(run.Seen, run.Total)}");
                    if (_wugCheckRun == run) { _wugCheckRun = null; }
                }

                return;
            }
            catch (Exception ex)
            {
                // Belt-and-suspenders (the wrapper folds failures into the result): same aborted-row rule.
                if (gen == _wugCheckGeneration)
                {
                    foreach (string name in run.Pending)
                    {
                        if (run.RowsByName.TryGetValue(name, out Computer? c)) { c.CommandResult = WugRowText.NotChecked; }
                    }

                    _activity.Error(null, $"WhatsUp Gold state check failed — {ex.Message}");
                    if (_wugCheckRun == run) { _wugCheckRun = null; }
                }

                return;
            }

            if (gen != _wugCheckGeneration) { return; }  // superseded while draining — the new run owns the grid

            // Reconcile only rows with no streamed line from the authoritative final snapshot.
            // Retiring the run below rejects queued callbacks so they cannot double-count or overwrite final rows.
            var unmatched = new HashSet<string>(result.Unmatched, StringComparer.OrdinalIgnoreCase);
            var ambiguousNames = new HashSet<string>(result.AmbiguousNames ?? [], StringComparer.OrdinalIgnoreCase);
            var lookupErrorNames = new HashSet<string>(result.LookupErrorNames ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (string name in run.Pending)
            {
                if (!run.RowsByName.TryGetValue(name, out Computer? c)) { continue; }

                if (ambiguousNames.Contains(name))
                {
                    c.CommandResult = WugRowText.Ambiguous; run.Ambiguous++;
                }
                else if (lookupErrorNames.Contains(name))
                {
                    c.CommandResult = WugRowText.LookupError; run.LookupErrors++;
                }
                else if (unmatched.Contains(name))
                {
                    c.CommandResult = WugRowText.NoMatchingDevice; run.NoMatch++;
                }
                else if (result.ByName.TryGetValue(name, out bool? s) && s is bool inMaint)
                {
                    // WUG answered with a definite state for this row.
                    if (inMaint)
                    {
                        Vivre.Core.Wug.WugMaintenanceDetail? det =
                            result.DetailsByName is { } dd && dd.TryGetValue(name, out Vivre.Core.Wug.WugMaintenanceDetail? found) ? found : null;
                        c.CommandResult = WugRowText.ComposeInMaintenance(det?.Reason, det?.User, det?.SinceUtc);
                        run.InMaint++;
                    }
                    else { c.CommandResult = WugRowText.NotInMaintenance; run.NotIn++; }
                }
                else if (result.ByName.ContainsKey(name) || result.Error is null)
                {
                    // WUG answered (or simply had no line) but no definite state — a genuine data gap.
                    c.CommandResult = WugRowText.StateUnknown; run.Unknown++;
                }
                else
                {
                    // WUG never answered for this row — never "unknown", which would read as a WUG data gap.
                    c.CommandResult = WugRowText.NotChecked;
                }
            }

            string stateSummary = $"WhatsUp Gold state: {run.InMaint} in maintenance, {run.NotIn} not, "
                + $"{run.NoMatch} no matching device, {run.Ambiguous} ambiguous, {run.LookupErrors} lookup failed, {run.Unknown} unknown";
            if (run.Ambiguous > 0 || run.LookupErrors > 0) _activity.Warn(null, stateSummary);
            else _activity.Info(null, stateSummary);
            if (result.Error is null)
            {
                // The in-maintenance digest (who/why/since per machine) from the authoritative summary —
                // a fleet answer in the dock without touching the grid. Null when nothing is in maintenance.
                if (WugRowText.ComposeMaintenanceDigest(result.ByName, result.DetailsByName) is { } digest)
                {
                    _activity.Info(null, digest);
                }
            }
            else
            {
                // Chunk 1's abort text already names the last machine and N-of-M (e.g. "Stalled after X —
                // 47 of 324 checked (no result for 90s)"); the unreached rows above were stamped NotChecked.
                _activity.Error(null, $"WhatsUp Gold state check failed — {result.Error}");
            }

            if (_wugCheckRun == run) { _wugCheckRun = null; }
        }
        finally
        {
            EndOperation(cts, record);  // every exit path — Stop/abort/exception/success
        }
    }

    /// <summary>
    /// Tests whether the WhatsUpGoldPS module is installed and whether the supplied credentials can
    /// reach <paramref name="server"/>.  The <paramref name="password"/> is converted to plaintext
    /// only via <see cref="System.Net.NetworkCredential"/> and passed to the child process via the
    /// <c>VIVRE_WUG_PASS</c> environment variable — never on a command line, never stored.
    /// </summary>
    public async Task<Vivre.Core.Wug.WugPreflightResult> TestWugConnectionAsync(
        string server,
        string username,
        System.Security.SecureString password,
        CancellationToken token = default)
    {
        try
        {
            string plain = new System.Net.NetworkCredential(string.Empty, password).Password;
            return await Vivre.Core.Wug.WugMaintenance.TestConnectionAsync(server, username, plain, TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new Vivre.Core.Wug.WugPreflightResult(false, false, ex.Message);
        }
    }

    /// <summary>
    /// Reads the current WhatsUp Gold maintenance state for <paramref name="names"/> without changing
    /// anything, keyed back by machine name (<c>true</c> = in maintenance, <c>false</c> = not, <c>null</c>
    /// = unknown). <paramref name="deviceProgress"/>, if set, receives each machine's state as it streams
    /// back. The <paramref name="password"/> is converted to plaintext only via <see
    /// cref="System.Net.NetworkCredential"/> and passed to the child process via the <c>VIVRE_WUG_PASS</c>
    /// environment variable — never on a command line, never stored. Operator cancellation (via
    /// <paramref name="token"/>) is rethrown, not folded into an error result, so Stop is never repainted
    /// as a failure.
    /// </summary>
    public async Task<Vivre.Core.Wug.WugMaintenanceStateResult> GetWugMaintenanceStateAsync(
        IReadOnlyList<string> names,
        string server,
        string username,
        System.Security.SecureString password,
        CancellationToken token = default,
        IProgress<Vivre.Core.Wug.WugDeviceState>? deviceProgress = null)
    {
        try
        {
            string plain = new System.Net.NetworkCredential(string.Empty, password).Password;
            // Read the operator's concurrency setting at call time (like CurrentInstallThrottle) so a check
            // uses the value in effect when it launches; core + the script own the [1,4] clamp, so pass raw.
            int concurrency = _appSettings.Load().WugStateConcurrency;
            // Amendment 2 — once results stream, "a line arrived recently" is the health signal: the 90s
            // stall watchdog catches a wedge, and the ceiling is a runaway backstop sized so it cannot fire
            // on a healthy 324-box run; a total cap that guillotines a slow-but-working run is exactly what
            // this replaces.
            return await Vivre.Core.Wug.WugMaintenance.GetMaintenanceStateAsync(
                names, server, username, plain,
                Vivre.Core.Wug.WugMaintenance.StateReadCeiling, token, deviceProgress,
                Vivre.Core.Wug.WugMaintenance.StateReadStallTimeout,
                concurrency: concurrency).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The core now rethrows operator cancel; folding it into an error result would repaint Stop as
            // a failure. Let it propagate so the caller runs its aborted-run path.
            throw;
        }
        catch (Exception ex)
        {
            return new Vivre.Core.Wug.WugMaintenanceStateResult(
                new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase), [], ex.Message);
        }
    }

    /// <summary>
    /// Installs the WhatsUpGoldPS module from the PowerShell Gallery for the current user.
    /// Operator-consented; the silent auto-install inside <c>SetWugMaintenanceAsync</c> is separate.
    /// </summary>
    public async Task<(bool Ok, string? Error)> InstallWugModuleAsync(CancellationToken token = default)
    {
        try
        {
            return await Vivre.Core.Wug.WugMaintenance.InstallModuleAsync(TimeSpan.FromMinutes(3), token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Reads the OS caption + build for one machine on demand (e.g. when its detail window opens),
    /// if not already known. Best-effort — a single quick WinRM query; leaves <see
    /// cref="Computer.OperatingSystem"/> as-is on failure.
    /// </summary>
    public async Task FetchOperatingSystemAsync(Computer computer, CancellationToken token = default)
    {
        if (!string.IsNullOrEmpty(computer.OperatingSystem))
        {
            return; // already known
        }

        const string script =
            "$o = Get-CimInstance Win32_OperatingSystem; \"$(($o.Caption -replace '^Microsoft ','').Trim()) — $($o.Version)\"";
        try
        {
            PSExecutionResult result = await _powerShell.RunOnHostAsync(computer.Name, script, CurrentPsCredential(), token);

            string? os = result.Output.Count > 0 ? result.Output[0]?.BaseObject?.ToString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(os))
            {
                computer.OperatingSystem = os;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Best-effort — the detail window just shows "—" if the OS can't be read (offline, no WinRM).
            _activity.Trace(computer.Name, $"Operating system read failed: {ex.Message}");
        }
    }


    private static string SummarizeHealth(SccmClientInfo health)
    {
        if (health.IsHealthy)
        {
            return "Healthy";
        }

        var issues = new List<string>();
        if (health.RebootRequired)
        {
            issues.Add("reboot required");
        }

        if (health.MissingUpdates)
        {
            issues.Add("updates missing");
        }

        if (health.RunningUpdates)
        {
            issues.Add("install running");
        }

        return string.Join(", ", issues);
    }
}
