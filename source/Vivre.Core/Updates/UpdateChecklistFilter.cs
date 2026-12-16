namespace Vivre.Core.Updates;

/// <summary>
/// The Updates dock's KB/title filter and the selection rules that must respect it. The dock grids
/// show only matching rows, so "All" ticks only matching rows (never an update the operator can't
/// see), "None" clears every row (clearing can only shrink what is dispatched), and the Uninstall
/// confirmation reports ticked updates the filter is hiding.
/// </summary>
public static class UpdateChecklistFilter
{
    /// <summary>True when <paramref name="filter"/> is blank or occurs in the update's KB or title
    /// (case-insensitive).</summary>
    public static bool Matches(SelectableUpdate update, string? filter)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        string f = filter.Trim();
        return (update.Kb?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)
            || (update.Title?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    /// <summary>
    /// Applies All (<paramref name="selected"/> true) or None (false) to a checklist.
    /// All ticks only rows that match <paramref name="filter"/> and are tickable: removable in
    /// Installed scope, not already installed this session in Applicable scope. None clears every row.
    /// </summary>
    public static void SetAll(IEnumerable<SelectableUpdate> updates, bool selected, bool installedScope, string? filter)
    {
        ArgumentNullException.ThrowIfNull(updates);
        foreach (SelectableUpdate update in updates)
        {
            if (!selected)
            {
                update.IsSelected = false;
                continue;
            }

            if (!Matches(update, filter))
            {
                continue; // hidden by the filter: leave its current tick alone
            }

            bool tickable = installedScope ? update.IsUninstallable : !update.InstalledThisSession;
            update.IsSelected = tickable;
        }
    }

    /// <summary>Ticked, removable installed updates that <paramref name="filter"/> is hiding — they
    /// are still part of "Uninstall checked", so the confirmation must say so.</summary>
    public static int HiddenSelectedUninstallable(IEnumerable<SelectableUpdate> installed, string? filter)
    {
        ArgumentNullException.ThrowIfNull(installed);
        return installed.Count(u => u.IsSelected && u.IsUninstallable && !Matches(u, filter));
    }
}
