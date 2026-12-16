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

// WorkspaceViewModel, split by job (2026-12-16 audit R10 step 1): software check and custom grid columns.
// Same class (C# partial); the reboot-primitive lines stay in WorkspaceViewModel.cs, the gate-manifested file.
public partial class WorkspaceViewModel
{
    // --- Software check (ad-hoc "is product X installed?" → the Software column) ---

    /// <summary>Checks the given rows for an installed product whose name contains <paramref name="query"/>
    /// (right-click ▸ Check software…); empty ⇒ all rows. When <paramref name="serviceName"/> is given,
    /// also reports whether the matching service is running. Fills each row's Software column with the
    /// match + version (+ service state). Read-only; no confirm.</summary>
    public Task CheckSoftwareSelectedAsync(IReadOnlyList<Computer> rows, string query, string? serviceName = null) =>
        RunSweepAsync(rows.Count > 0 ? rows : [.. Computers], (c, ct) => CheckSoftwareRowAsync(c, query, serviceName, ct), "Checking software");

    // Per-row software check: a light, read-only registry (+ optional service) query, bounded by the
    // scan throttle with a per-host timeout so a hung box can't stall the sweep.
    private async Task CheckSoftwareRowAsync(Computer computer, string query, string? serviceName, CancellationToken token)
    {
        await SoftwareCheckState.RunAsync(computer, query, serviceName, _remoteSweepThrottle.Active, async generation =>
        {
            using var perHost = SweepPrimitives.PerHostBudget(token, TimeSpan.FromSeconds(SoftwarePerHostTimeoutSeconds));
            try
            {
                // Keep the existing reachability gate, but never describe an unreachable host as absent.
                if (await IsGenuinelyOfflineAsync(computer.Name, perHost.Token))
                {
                    RecordFailure("host is unreachable");
                    return;
                }

                SoftwareCheckResult r = await _software.CheckAsync(computer.Name, query, serviceName, CurrentPsCredential(), perHost.Token);
                if (!SoftwareCheckState.Complete(computer, query, r, generation)) return;
                if (computer.SoftwareWarning)
                    _activity.Warn(computer.Name, $"Software check '{query}' — {computer.SoftwareCheck}");
                else
                    _activity.Info(computer.Name, $"Software check '{query}' — {computer.SoftwareCheck}");
            }
            catch (OperationCanceledException) when (perHost.IsCancellationRequested && !token.IsCancellationRequested)
            {
                RecordFailure($"timed out after {SoftwarePerHostTimeoutSeconds}s");
            }
            catch (OperationCanceledException)
            {
                RecordFailure("cancelled");
                throw;
            }
            catch (Exception ex)
            {
                RecordFailure(ex.Message);
            }

            void RecordFailure(string reason)
            {
                if (!SoftwareCheckState.Fail(computer, query, reason, generation)) return;
                _activity.Warn(computer.Name, $"Software check '{query}' — {reason}");
            }
        }, token, reason => _activity.Warn(computer.Name, $"Software check '{query}' — {reason}"));
    }

    // --- Custom grid columns (user-defined script-backed columns + hide/show built-ins) ---

    private void LoadColumnLayout()
    {
        try
        {
            AppSettings s = _appSettings.Load();
            foreach (CustomColumnSpec spec in s.CustomColumns)
            {
                if (CustomColumns.Any(c => string.Equals(c.Name, spec.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    _activity.Warn(null, $"Ignored duplicate saved custom column '{spec.Name}'; the first definition is kept.");
                    continue;
                }
                CustomColumns.Add(spec);
            }

            foreach (string header in s.HiddenColumns)
            {
                // Preserve saved visibility after the configuration column was renamed.
                HiddenColumns.Add(header == "Staged" ? "CU lane" : header);
            }
        }
        catch (Exception ex)
        {
            _activity.Warn(null, $"Couldn't load saved column layout — using defaults. {ex.Message}");
        }
    }

    // Load-modify-save so we don't clobber other settings (theme, etc.) saved meanwhile.
    private void SaveColumnLayout()
    {
        try
        {
            AppSettings s = _appSettings.Load();
            s.CustomColumns = [.. CustomColumns];
            s.HiddenColumns = [.. HiddenColumns];
            _appSettings.Save(s);
        }
        catch (Exception ex)
        {
            _activity.Warn(null, $"Couldn't save column layout: {ex.Message}");
        }
    }

    /// <summary>Adds a uniquely named custom column and persists. The view picks up the collection
    /// change to build the grid column; the caller typically runs it afterwards to fill values.</summary>
    public void AddCustomColumn(CustomColumnSpec spec)
    {
        CustomColumnSpec? existing = CustomColumns.FirstOrDefault(c => string.Equals(c.Name, spec.Name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            throw new InvalidOperationException($"A custom column named '{existing.Name}' already exists. Choose another name, or remove the existing column first.");
        }

        CustomColumns.Add(spec);
        SaveColumnLayout();
    }

    /// <summary>Removes a custom column by name and persists. The view removes the grid column.</summary>
    public void RemoveCustomColumn(string name)
    {
        CustomColumnSpec? existing = CustomColumns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            CustomColumns.Remove(existing);
            foreach (Computer computer in Computers) computer.CustomValues.Remove(existing.Name);
            SaveColumnLayout();

            // Cancel any running custom-column sweep whose EVERY captured spec is now gone (partial
            // removal keeps the sweep running for its remaining columns). Result writes also require
            // the exact captured spec to remain installed, so a late old run cannot refill a removed
            // or replaced column merely because its name was reused.
            var live = CustomColumns.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach ((CancellationTokenSource cts, IReadOnlyList<string> names) in _customColumnSweeps.ToArray())
            {
                if (!names.Any(n => live.Contains(n)))
                {
                    try { cts.Cancel(); }
                    catch (ObjectDisposedException) { /* sweep ended between snapshot and here */ }
                }
            }
        }
    }

    /// <summary>Hides/shows a built-in column (by header) and persists; the view applies the visibility.</summary>
    public void SetColumnHidden(string header, bool hidden)
    {
        bool has = HiddenColumns.Contains(header);
        if (hidden && !has)
        {
            HiddenColumns.Add(header);
        }
        else if (!hidden && has)
        {
            HiddenColumns.Remove(header);
        }
        else
        {
            return;
        }

        SaveColumnLayout();
    }

    /// <summary>Runs every custom column's script across the given rows (empty ⇒ all) and fills each row's
    /// values. One combined call per host (not per column). Read-only; no confirm.
    /// Runs in passive mode: does NOT register rows in the held-rows registry, so it never blocks
    /// and is never blocked by concurrent vitals/scan/install operations. Stop still cancels it.
    /// Uses the shared app-wide <see cref="_remoteSweepThrottle"/> reserved-priority budget — guaranteed progress
    /// even when the active pool is saturated by a concurrent vitals/scan sweep.</summary>
    public async Task RunCustomColumnsSelectedAsync(IReadOnlyList<Computer> rows)
    {
        // Custom columns are a Health-grid feature: SyncColumns targets ComputerGrid only and
        // UpdateGrid has no custom-column rendering path, so running fills on a Patching tab
        // wastes remote probes for columns the grid can never display.
        // Also skip when no specs are configured — a zero-spec pass would narrate an op that
        // does nothing ("Custom columns 0/N").
        if (IsUpdateMode || CustomColumns.Count == 0)
        {
            return;
        }

        IReadOnlyList<CustomColumnSpec> specs = [.. CustomColumns];
        List<string> specNames = [.. specs.Select(s => s.Name)];
        CancellationTokenSource? mine = null;
        try
        {
            await RunSweepAsync(rows.Count > 0 ? rows : [.. Computers],
                (c, ct) => RunCustomColumnRowAsync(c, specs, ct), "Custom columns", passive: true,
                onBegin: cts => { mine = cts; _customColumnSweeps.Add((cts, specNames)); });
        }
        finally
        {
            if (mine is not null) { _customColumnSweeps.RemoveAll(e => ReferenceEquals(e.Cts, mine)); }
        }
    }

    /// <summary>Runs a single custom column's script across the rows (empty ⇒ all) — used when a column is
    /// added, so only the new column fills and the others' already-fetched values aren't re-run.
    /// Runs in passive mode (see <see cref="RunCustomColumnsSelectedAsync"/>).</summary>
    public async Task RunCustomColumnAsync(IReadOnlyList<Computer> rows, CustomColumnSpec spec)
    {
        // Custom columns are a Health-grid feature; the Patching grid (UpdateGrid) never renders
        // them, so skip the fill entirely on update-mode tabs.
        if (IsUpdateMode)
        {
            return;
        }

        IReadOnlyList<CustomColumnSpec> specs = [spec];
        List<string> specNames = [spec.Name];
        CancellationTokenSource? mine = null;
        try
        {
            await RunSweepAsync(rows.Count > 0 ? rows : [.. Computers],
                (c, ct) => RunCustomColumnRowAsync(c, specs, ct), "Custom columns", passive: true,
                onBegin: cts => { mine = cts; _customColumnSweeps.Add((cts, specNames)); });
        }
        finally
        {
            if (mine is not null) { _customColumnSweeps.RemoveAll(e => ReferenceEquals(e.Cts, mine)); }
        }
    }

    // Skip cells whose column was removed mid-sweep (the sweep iterates a launch-time
    // snapshot). Safe to read CustomColumns here: this method's continuations resume on the
    // UI thread (no ConfigureAwait(false)), the same thread that mutates the collection.
    private bool IsLiveCustomColumn(CustomColumnSpec spec) =>
        CustomColumns.Any(c => ReferenceEquals(c, spec));

    // Per-row: one combined custom-column call, bounded by the scan throttle with a per-host timeout.
    // Uses AcquirePassiveAsync so the reserved pool guarantees prompt access even when the active pool
    // is fully held by a saturated vitals/scan sweep.
    private async Task RunCustomColumnRowAsync(Computer computer, IReadOnlyList<CustomColumnSpec> specs, CancellationToken token)
    {
        using IDisposable permit = await _remoteSweepThrottle.AcquirePassiveAsync(token);

        // Skip the doomed custom-column probe on a genuinely-offline box (unreachable by ping AND ambient
        // DCOM) — it would only burn a timeout and litter "timed out"/"WinRM n/a" in the cells. Write a clean
        // "Offline" instead. Per-sweep: a box that answers on a later sweep re-runs and refills normally.
        if (await IsGenuinelyOfflineAsync(computer.Name, token))
        {
            foreach (CustomColumnSpec spec in specs)
            {
                if (!IsLiveCustomColumn(spec)) { continue; }
                computer.CustomValues[spec.Name] = "Offline";
            }

            return;
        }

        foreach (CustomColumnSpec spec in specs)
        {
            if (!IsLiveCustomColumn(spec)) { continue; }
            computer.CustomValues[spec.Name] = "…";
        }

        using var perHost = SweepPrimitives.PerHostBudget(token, TimeSpan.FromSeconds(SoftwarePerHostTimeoutSeconds));
        try
        {
            IReadOnlyDictionary<string, string?> values =
                await _customColumns.RunAsync(computer.Name, specs, CurrentPsCredential(), perHost.Token);
            foreach (CustomColumnSpec spec in specs)
            {
                if (!IsLiveCustomColumn(spec)) { continue; }
                computer.CustomValues[spec.Name] = values.TryGetValue(spec.Name, out string? v) ? v : null;
            }
        }
        catch (OperationCanceledException) when (perHost.IsCancellationRequested && !token.IsCancellationRequested)
        {
            foreach (CustomColumnSpec spec in specs)
            {
                if (!IsLiveCustomColumn(spec)) { continue; }
                computer.CustomValues[spec.Name] = "timed out";
            }

            _activity.Warn(computer.Name, $"Custom columns timed out after {SoftwarePerHostTimeoutSeconds}s");
        }
        catch (OperationCanceledException)
        {
            foreach (CustomColumnSpec spec in specs)
            {
                if (IsLiveCustomColumn(spec)) { computer.CustomValues[spec.Name] = "cancelled"; }
            }

            throw;
        }
        catch (Exception ex) when (ex.IsWinRmUnavailable())
        {
            foreach (CustomColumnSpec spec in specs)
            {
                if (!IsLiveCustomColumn(spec)) { continue; }
                computer.CustomValues[spec.Name] = "WinRM n/a";
            }

            (string rowError, string logLine) = WinRmDeadEnd.Describe("custom columns", "Custom columns", ex);
            computer.LastError = rowError;
            _activity.Warn(computer.Name, logLine);
        }
        catch (Exception ex)
        {
            foreach (CustomColumnSpec spec in specs)
            {
                if (!IsLiveCustomColumn(spec)) { continue; }
                computer.CustomValues[spec.Name] = "error";
            }

            computer.LastError = ex.Message;
            _activity.Warn(computer.Name, $"Custom columns failed — {ex.Message}");
        }
    }
}
