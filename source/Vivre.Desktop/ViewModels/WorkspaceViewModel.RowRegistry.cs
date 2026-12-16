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

// WorkspaceViewModel, split by job (2026-12-16 audit R10 step 1): row-disjoint concurrency registry.
// Same class (C# partial); the reboot-primitive lines stay in WorkspaceViewModel.cs, the gate-manifested file.
public partial class WorkspaceViewModel
{
    // --- Row-disjoint concurrency registry ---
    // Each active operation registers the set of rows it holds. UI-thread-only (same invariant as
    // _activeCts above). A row held by any registered operation cannot be targeted by a new one;
    // it is skipped at launch and gets a persistent skip message in the appropriate column.
    // The registry is keyed by machine name (case-insensitive); value = the holding operation record.
    private readonly Dictionary<string, OperationRecord> _heldRows =
        new(StringComparer.OrdinalIgnoreCase);

    // Passive ops hold no _heldRows entry (they must not block sweeps), but two of them (client
    // actions, Enable WinRM) write monitor-owned fields (LastStatus/LastError), so the monitor
    // must skip their rows explicitly. Same UI-thread-only invariant as _heldRows; keyed by
    // machine name (case-insensitive); value = the suppressing operation record.
    private readonly Dictionary<string, OperationRecord> _monitorSkipRows =
        new(StringComparer.OrdinalIgnoreCase);

    // Per-operation narration record (replaces the old scalar _sweepLabel/_sweepTotal/_sweepCompleted/_sweepStopwatch).
    private sealed class OperationRecord
    {
        internal string Label { get; }          // e.g. "Checking vitals"
        internal int Total { get; }             // row count at launch (after eligibility filter)
        internal int _completed;                // rows finished (Interlocked)
        internal int Completed => Volatile.Read(ref _completed);
        internal readonly Stopwatch Stopwatch = Stopwatch.StartNew();
        internal OperationRecord(string label, int total) { Label = label; Total = total; }
    }
    // Active operation records (parallel to _activeCts — same index).
    private readonly List<OperationRecord> _activeOps = [];

    // ── WUG state-check run tracking (UI-thread only: the check runs on the dispatcher end-to-end —
    // method body, Progress<T> callbacks, and continuations — so these need no lock) ──
    private int _wugCheckGeneration;          // bumped when a new check starts; stale runs drop their writes
    private WugStateCheckRun? _wugCheckRun;   // the in-flight run, if any

    private sealed class WugStateCheckRun
    {
        public required int Generation { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required int Total { get; init; }
        public required Dictionary<string, Computer> RowsByName { get; init; }  // OrdinalIgnoreCase
        public required HashSet<string> Pending { get; init; }                  // names with no line seen yet (OrdinalIgnoreCase)
        public int InMaint; public int NotIn; public int NoMatch; public int Unknown;
        public int Ambiguous; public int LookupErrors;
        public int Seen => Total - Pending.Count;
    }

    private DispatcherTimer? _sweepNarrationTimer;

    // 3-second hold-open latch for M11 fleet band: keeps the band visible briefly after completion.
    private DispatcherTimer? _fleetBandHoldTimer;
    private bool _fleetBandHeld;   // true while hold-open is active (prevents premature collapse)

    // Coalesces the whole-fleet summary recompute. A row-state change (e.g. a vitals/scan result) or a
    // collection change marks the tallies dirty (O(1)) instead of re-walking all N rows on the spot; a
    // UI-thread timer recomputes once per ~200 ms window while dirty, then goes idle. This is what stops the
    // O(N^2) recompute storm an N-machine auto-check-on-load sweep used to cause (319 boxes → 20-30 s freeze).
    // Per-row bindings (the machine's own dot/score/status) update IMMEDIATELY, independent of this.
    private bool _fleetDirty;
    private DispatcherTimer? _fleetRecomputeTimer;
    private static readonly TimeSpan FleetRecomputeWindow = TimeSpan.FromMilliseconds(200);

    // Free-text typing is the one filter input allowed to settle: Refresh walks the whole view and doing
    // that on every key blocks the dispatcher at fleet scale. State chips remain immediate. Keep the text
    // actually used by RowMatchesFilter separate so live shaping cannot apply a not-yet-settled edit.
    private DispatcherTimer? _filterDebounceTimer;
    private static readonly TimeSpan FilterDebounceWindow = TimeSpan.FromMilliseconds(200);
    private string _appliedFilterText = string.Empty;
    private int _visibleRowCount;

    // The grid's default view, with a live filter (name search + state). Both mode grids bind
    // Computers, so they share this view — filtering once affects whichever grid is showing.
    private readonly ICollectionView _computersView;
    private readonly ICollectionViewLiveShaping? _liveComputersView;
    private readonly HashSet<Computer> _subscribedComputers = [];

    /// <summary>Tab title (editable — double-click the tab header to rename).</summary>
    [ObservableProperty]
    public partial string Title { get; set; } = "New tab";

    // Monotonic per-tab number, assigned once at construction and never reused. Titles alone can't identify a
    // tab (two Patching tabs are both "New tab" until renamed), so this is what actually disambiguates them.
    private static int _instanceCounter;
    private readonly int _instanceId = Interlocked.Increment(ref _instanceCounter);

    /// <summary>
    /// Workspace attribution for Activity and the rolling file, e.g. <c>Health · Fleet #3</c>.
    /// Captured when emitted; the stable instance number distinguishes tabs with identical titles.
    /// </summary>
    private string InstanceTag => $"{(IsUpdateMode ? "Patching" : "Health")} · {Title} #{_instanceId}";

    /// <summary>Machine workspaces are always closeable (<see cref="ITabViewModel"/>).</summary>
    public bool CanClose => true;

    /// <summary>Rows shown in the computer grid.</summary>
    public ObservableCollection<Computer> Computers { get; } = [];

    /// <summary>Rows the user has selected (kept in sync from the grid's selection).</summary>
    public ObservableCollection<Computer> SelectedComputers { get; } = [];

    /// <summary>"N selected" for the status bar, or empty when nothing is selected. The main
    /// guardrail for selection-scoped actions (Delete / Scan / Install selected).</summary>
    public string SelectionSummary => SelectedComputers.Count > 0 ? $"{SelectedComputers.Count} selected" : string.Empty;

    /// <summary>True when at least one row is selected (drives the status-bar selection indicator).</summary>
    public bool HasSelection => SelectedComputers.Count > 0;

    /// <summary>Live selected-row count for the contextual command bar label (e.g. "3 machines selected").</summary>
    public int SelectedComputerCount => SelectedComputers.Count;

    /// <summary>Enabled while at least one selected row is free (not held by any running operation).
    /// Gates the selection-cluster Scan (N) / Install (N) buttons. The click path re-filters via the
    /// registry, so any staleness between this re-evaluation and the click is harmless.</summary>
    public bool CanActOnSelection => HasSelection && SelectedComputers.Any(c => !_heldRows.ContainsKey(c.Name));

    /// <summary>Raised by <see cref="RequestClearSelection"/> so the active <c>WorkspaceView</c> can call
    /// <c>UnselectAll()</c> on both its DataGrids. The VM itself does NOT hold a reference to the grids —
    /// the view subscribes in <c>OnViewLoaded</c> and unsubscribes in <c>OnViewUnloaded</c>.</summary>
    public event Action? ClearSelectionRequested;

    /// <summary>Called by MainWindow's command-bar Clear button to deselect all rows in the active grids.
    /// Raises <see cref="ClearSelectionRequested"/>; the subscribed WorkspaceView handles the actual UnselectAll.</summary>
    public void RequestClearSelection() => ClearSelectionRequested?.Invoke();

    /// <summary>Live "Online: (online/total)" summary for this tab, shown in the bottom status bar.
    /// Recomputed whenever a row's online state changes or the list grows/shrinks.</summary>
    public string OnlineSummary => $"Online: ({Computers.Count(c => c.IsOnline == true)}/{Computers.Count})";

    /// <summary>Names of the online rows (IsOnline == true), for the grid's Copy ▸ All online devices.</summary>
    public IReadOnlyList<string> OnlineNames => [.. Computers.Where(c => c.IsOnline == true).Select(c => c.Name)];

    /// <summary>Names of the offline rows (IsOnline == false), for the grid's Copy ▸ All offline devices.</summary>
    public IReadOnlyList<string> OfflineNames => [.. Computers.Where(c => c.IsOnline == false).Select(c => c.Name)];

    /// <summary>ConfigMgr client actions shown in the grid's right-click menu.</summary>
    public IReadOnlyList<ScheduleAction> ClientActions => Core.Sccm.ClientActions.All;
}
