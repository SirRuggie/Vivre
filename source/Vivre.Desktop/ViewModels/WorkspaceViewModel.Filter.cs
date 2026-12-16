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

// WorkspaceViewModel, split by job (2026-12-16 audit R10 step 1): grid filter (name search + state chips).
// Same class (C# partial); the reboot-primitive lines stay in WorkspaceViewModel.cs, the gate-manifested file.
public partial class WorkspaceViewModel
{
    // --- grid filter (name search + state chips) -------------------------------------------

    /// <summary>True once the tab has any machines — drives the filter bar's visibility.</summary>
    public bool HasComputers => Computers.Count > 0;

    /// <summary>Free-text name filter for the grid (substring, case-insensitive).</summary>
    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    /// <summary>The active quick state-filter chip.</summary>
    [ObservableProperty]
    public partial RowFilter ActiveFilter { get; set; } = RowFilter.All;

    partial void OnFilterTextChanged(string value)
    {
        if (_disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(IsFilterActive));
        _filterDebounceTimer ??= CreateFilterDebounceTimer();
        _filterDebounceTimer.Stop();
        _filterDebounceTimer.Start();
    }

    partial void OnActiveFilterChanged(RowFilter value)
    {
        if (_disposed)
        {
            return;
        }

        // A state-chip click must be immediate. Fold in the latest typed text so a pending debounce cannot
        // later produce a second, surprising result for the same user action.
        StopPendingFilterRefresh();
        _appliedFilterText = FilterText?.Trim() ?? string.Empty;
        RefreshFilter(reconfigureLiveProperties: true);

        // Opening the 2016 bar re-reads the shared CU settings once, so its header and step tracker reflect a
        // Settings change made since the tab opened (no per-recompute disk read).
        if (value == RowFilter.Server2016)
        {
            RefreshCuSettingsSnapshot();
        }
    }

    private DispatcherTimer CreateFilterDebounceTimer()
    {
        var timer = new DispatcherTimer { Interval = FilterDebounceWindow };
        timer.Tick += OnFilterDebounceTick;
        return timer;
    }

    private void OnFilterDebounceTick(object? sender, EventArgs e)
    {
        StopPendingFilterRefresh();
        if (_disposed)
        {
            return;
        }

        _appliedFilterText = FilterText?.Trim() ?? string.Empty;
        RefreshFilter();
    }

    private void StopPendingFilterRefresh() => _filterDebounceTimer?.Stop();

    private void RefreshFilter(bool reconfigureLiveProperties = false)
    {
        if (_disposed)
        {
            return;
        }

        if (reconfigureLiveProperties && _liveComputersView is not null)
        {
            // Live shaping creates a property observer for every registered property on every row. Keep
            // Name (free text) plus only the properties used by the active state predicate. DeferRefresh
            // folds the property-list rebuild and filter assignment into one Reset/view walk.
            using (_computersView.DeferRefresh())
            {
                ConfigureLiveFilterProperties(_liveComputersView);
                // Setting Filter requests a deferred refresh; calling Refresh() directly inside a
                // DeferRefresh scope can fail when ListCollectionView reads its current position.
                _computersView.Filter = RowMatchesFilter;
            }
        }
        else
        {
            _computersView.Refresh();
        }
        OnPropertyChanged(nameof(IsFilterActive));
        OnPropertyChanged(nameof(FilterStatus));
        OnPropertyChanged(nameof(VisibleRowCount));
        OnPropertyChanged(nameof(GridOverlayState));
        OnPropertyChanged(nameof(ShowMachineGrid));
        OnPropertyChanged(nameof(ShowUpdateGrid));
    }

    private void ConfigureLiveFilterProperties(ICollectionViewLiveShaping live)
    {
        string[] stateProperties = ActiveFilter switch
        {
            RowFilter.Offline => [nameof(Computer.IsOnline)],
            RowFilter.UpdatesAvailable =>
                [nameof(Computer.PatchState), nameof(Computer.UpdatesAvailable), nameof(Computer.MissingUpdates)],
            RowFilter.RebootPending => [nameof(Computer.RebootRequired), nameof(Computer.PatchState)],
            RowFilter.Errors =>
                [nameof(Computer.PatchState), nameof(Computer.LastError), nameof(Computer.UpdateError)],
            RowFilter.Done => [nameof(Computer.PatchState)],
            RowFilter.Unhealthy => [nameof(Computer.VitalityBand)],
            RowFilter.Server2016 => [nameof(Computer.OsBuild)],
            RowFilter.NotScanned => [nameof(Computer.UpdatePhase)],
            RowFilter.Scheduled => [nameof(Computer.ScheduledNextRun)],
            _ => [],
        };
        string[] desired = [nameof(Computer.Name), .. stateProperties];
        if (live.LiveFilteringProperties.SequenceEqual(desired, StringComparer.Ordinal))
        {
            return;
        }

        live.LiveFilteringProperties.Clear();
        foreach (string property in desired)
        {
            live.LiveFilteringProperties.Add(property);
        }
    }

    /// <summary>True when a name filter or a non-All state filter is in effect.</summary>
    public bool IsFilterActive => ActiveFilter != RowFilter.All || !string.IsNullOrWhiteSpace(FilterText);

    /// <summary>"Showing N of M" while filtered, otherwise empty.</summary>
    public string FilterStatus =>
        IsFilterActive ? $"Showing {VisibleRowCount} of {Computers.Count}" : string.Empty;

    /// <summary>Number of rows currently shown (the filtered set) — also what an export/CSV includes.</summary>
    public int VisibleRowCount => _visibleRowCount;
}
