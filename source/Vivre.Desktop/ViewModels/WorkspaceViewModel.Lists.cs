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

// WorkspaceViewModel, split by job (2026-12-16 audit R10 step 1): named machine lists.
// Same class (C# partial); the reboot-primitive lines stay in WorkspaceViewModel.cs, the gate-manifested file.
public partial class WorkspaceViewModel
{
    // --- Named machine lists (Lists ▾ button) ---

    /// <summary>Names of the saved machine lists.</summary>
    public IReadOnlyList<string> SavedLists() => _lists.List();
    public ListFolderSnapshot SavedListFolders(IReadOnlyList<string> names) => new ComputerListFolders(_lists).Snapshot(names);
    public void CreateListFolder(string name) => new ComputerListFolders(_lists).Create(name);
    public void RenameListFolder(string oldName, string newName) => new ComputerListFolders(_lists).Rename(oldName, newName);
    public void RemoveListFolder(string name) => new ComputerListFolders(_lists).Remove(name);
    public void MoveSavedList(string name, string? folder) => new ComputerListFolders(_lists).Move(name, folder);
    public IReadOnlyList<DeletedComputerList> DeletedLists() => _lists.DeletedLists();
    public void RestoreList(string id, string name) => _lists.Restore(id, name);

    private HashSet<string>? _savedListMembers;
    private bool _listStatusDirty;
    public string? SavedListName { get; private set; }
    public string ListStatus { get; private set; } = "Temporary list";

    // Membership only: scans, selection, sorting, and tab renames never make a list dirty.
    public void RecordSavedList(string name, IEnumerable<string> names, bool justSaved = false)
    {
        SavedListName = name.Trim();
        _savedListMembers = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _listStatusDirty = true;
        RefreshListStatus(justSaved);
    }

    public void RecordListDeleted(string name)
    {
        if (!string.Equals(name, SavedListName, StringComparison.OrdinalIgnoreCase)) return;
        SavedListName = null;
        _savedListMembers = null;
        _listStatusDirty = true;
        RefreshListStatus();
    }

    private void RefreshListStatus(bool justSaved = false)
    {
        if (!_listStatusDirty) return;
        _listStatusDirty = false;
        ListStatus = SavedListName is null ? "Temporary list"
            : !_savedListMembers!.SetEquals(Computers.Select(c => c.Name)) ? $"List: {SavedListName} · Unsaved changes"
            : $"List: {SavedListName} · {(justSaved ? "Saved" : "Unchanged since open/save")}";
        OnPropertyChanged(nameof(ListStatus));
        OnPropertyChanged(nameof(SavedListName));
    }

    public IReadOnlyList<string> ReadSavedList(string name) => _lists.LoadRequired(name);

    public string? SavedListRevision(string name) => _lists.GetRevision(name);

    public void SaveCurrentAsList(string name, bool overwrite = false, string? expectedRevision = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string[] names = Computers.Select(c => c.Name).ToArray();
        _lists.Save(name, names, overwrite, expectedRevision);
        RecordSavedList(name, names, justSaved: true);
        Title = name.Trim();
    }

    /// <summary>Deletes a saved list.</summary>
    public void DeleteList(string name, string? expectedRevision) => _lists.Delete(name, expectedRevision);

    /// <summary>True when the tab has at least one row NOT currently held by the operation registry
    /// (or when no rows exist yet — the old IsBusy gate kept all commands off until busy cleared,
    /// but with row-disjoint concurrency the buttons enable as soon as any row is free).</summary>
    private bool CanStartSweep() => Computers.Count == 0 || HasFreeRows();

    /// <summary>CanExecute for ScanTargetCommand and InstallTargetCommand: the toolbar Scan/Install all
    /// buttons must also be disabled when the tab has no machines to avoid kicking an empty sweep.</summary>
    private bool CanScanOrInstallAll() => Computers.Count > 0 && HasFreeRows();

    /// <summary>Bug 1: Install all button (Click handler, not RelayCommand) uses this for IsEnabled.
    /// Mirrors the CanExecute of InstallTargetCommand so both paths stay in sync.</summary>
    public bool CanInstallAll => Computers.Count > 0 && HasFreeRows();

    /// <summary>True when at least one row in the tab is not held by any active operation.</summary>
    private bool HasFreeRows() => Computers.Any(c => !_heldRows.ContainsKey(c.Name));

    /// <summary>Live tooltip for the Stop button: "Stop all — N operations running" (or singular form).</summary>
    public string StopTooltip
    {
        get
        {
            int n = _activeCts.Count;
            return n <= 1
                ? "Stop — pause monitoring and cancel running operations in this tab."
                : $"Stop all — {n} operations running.";
        }
    }

    // Stop is available whenever ANY work is in progress — a running sweep (IsBusy), the background monitor,
    // OR any row left in a transient working state (Scanning/Downloading/Installing/Uninstalling). The last
    // clause is the escape hatch: even if a sweep faulted and cleared IsBusy while rows are stranded, Stop
    // stays clickable so the operator can recover them without restarting Vivre.
    private bool CanStop() => IsBusy || IsMonitoring || AnyRowWorking();

    private bool AnyRowWorking() =>
        Computers.Any(c => c.PatchState is PatchState.Scanning or PatchState.Downloading or PatchState.Installing or PatchState.Uninstalling);

    /// <summary>Pings every row (reachability only — no SCCM health).</summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanStartSweep))]
    private Task PingAllAsync() => RunSweepAsync([.. Computers], PingRowAsync, "Pinging");

    /// <summary>Pings just the given rows (toolbar Ping All ▸ Ping selected). Empty does nothing — a
    /// selection shortcut never falls back to every row.</summary>
    public Task PingSelectedAsync(IReadOnlyList<Computer> rows) =>
        rows.Count == 0 ? Task.CompletedTask : RunSweepAsync([.. rows], PingRowAsync, "Pinging selected");

    /// <summary>Re-pings the rows not currently online (offline or never checked).</summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanStartSweep))]
    private Task PingOfflineAsync() => RunSweepAsync([.. Computers.Where(c => c.IsOnline != true)], PingRowAsync, "Pinging offline");

    /// <summary>Pings and pulls SCCM client health for every row (health is attempted even if ping fails).</summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanStartSweep))]
    private Task CheckAllAsync() => RunSweepAsync([.. Computers], CheckRowAsync, "Checking health");

    /// <summary>The single "Check Vitals" button: SCCM client health AND deep OS vitals (disk / memory /
    /// CPU / uptime / stopped services / recent errors, scored 0-100) for every row — one click does
    /// both. Read-only, no confirm. Each row's health+vitals pass holds ONE active-pool slot from the shared
    /// <see cref="_remoteSweepThrottle"/> (see <see cref="CheckHealthAndVitalsRowAsync"/>), so every open
    /// tab draws from one app-wide budget and they interleave fairly.</summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanStartSweep))]
    private Task CheckVitalsAsync() => RunSweepAsync([.. Computers], CheckHealthAndVitalsRowAsync, "Checking vitals");

    /// <summary>Reads vitals for just the given rows (right-click ▸ Triage on a single row); empty ⇒ all.</summary>
    public Task CheckVitalsSelectedAsync(IReadOnlyList<Computer> rows) =>
        RunSweepAsync(rows.Count > 0 ? rows : [.. Computers], CheckVitalsRowAsync, "Checking vitals");

    /// <summary>Per-row work for the combined "Check Vitals" sweep: SCCM client health, then OS vitals,
    /// under ONE shared-throttle slot held across both halves. Holding a single slot (instead of acquiring
    /// once for health and again for vitals) keeps each row's two reads contiguous, so a row goes from
    /// "Checking…" straight through to a score and open tabs interleave fairly — rather than the whole fleet
    /// finishing health first and only then starting vitals (which made a second tab show "health
    /// unavailable" and then sit idle until the first tab's vitals had all completed).</summary>
    private async Task CheckHealthAndVitalsRowAsync(Computer computer, CancellationToken token)
    {
        computer.LastStatus = "Checking…"; // immediate pending state before queueing, so a waiting row never looks idle
        await _remoteSweepThrottle.Active.WaitAsync(token);
        try
        {
            // Skip the vitals half when the health core found the box genuinely offline (unreachable by ping
            // AND ambient DCOM) — no point paying the vitals timeout on a box we already know is down.
            if (await CheckRowCoreAsync(computer, token))
            {
                await CheckVitalsCoreAsync(computer, token);
            }
        }
        finally
        {
            _remoteSweepThrottle.Active.Release();
        }
    }

    /// <summary>Runs health + vitals for just the given rows (e.g. the single-machine "Check Vitals"
    /// button in the detail window); empty ⇒ all rows. Uses <see cref="CheckHealthAndVitalsRowAsync"/>
    /// so both the SCCM health half and the OS vitals half run in one throttle slot.</summary>
    public Task CheckHealthAndVitalsSelectedAsync(IReadOnlyList<Computer> rows) =>
        RunSweepAsync(rows.Count > 0 ? rows : [.. Computers], CheckHealthAndVitalsRowAsync, "Checking vitals");

    /// <summary>Returns true when <paramref name="c"/> is currently held by a running operation
    /// (i.e. a sweep has it registered in the held-rows registry). Used by the detail window to
    /// disable its "Check Vitals" button while a fleet sweep is already touching the machine.</summary>
    internal bool IsRowBusy(Computer c) => _heldRows.ContainsKey(c.Name);

    /// <summary>Builds the per-machine Details view-model, wired for triage: the remediation service,
    /// the session credential, a combined health+vitals refresh (used by the "Check Vitals" button in
    /// the detail window), and a can-start delegate that gates the button while the machine is held.</summary>
    public ComputerDetailViewModel CreateDetailViewModel(Computer computer) =>
        new(
            computer,
            _activity,
            _remediation,
            CurrentPsCredential,
            () => CheckVitalsSelectedAsync([computer]),
            async () =>
            {
                await CheckHealthAndVitalsSelectedAsync([computer]);
                await FetchOperatingSystemAsync(computer);
            },
            () => !IsRowBusy(computer));
}
