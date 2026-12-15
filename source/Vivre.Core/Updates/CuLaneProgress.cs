using System.Collections.Generic;
using System.Linq;
using Vivre.Core.Models;

namespace Vivre.Core.Updates;

/// <summary>
/// The Server 2016 CU lane step tracker shown in the 2016 action bar: where the tab's CU lane machines are in
/// Set CU → Mark CU lane → Scan → Install CU → Reboot &amp; verify, and the one next action. Pure (no I/O) so the
/// wording and ordering are unit-tested. Display only: it never starts, gates or broadens any operation —
/// Install CU keeps its own scan, package and target checks.
/// </summary>
/// <param name="CuConfigured">This month's KB and target build are saved in Settings.</param>
/// <param name="Lane">Server 2016 rows flagged for the CU lane (<see cref="StagePreconditions.IsStageTarget"/>).</param>
/// <param name="Scanned">Lane rows scanned this session.</param>
/// <param name="AwaitingReboot">Lane rows with the CU installed this session that need a reboot.</param>
/// <param name="Verified">Lane rows confirmed at the target build this session.</param>
public sealed record CuLaneProgress(bool CuConfigured, int Lane, int Scanned, int AwaitingReboot, int Verified)
{
    public static CuLaneProgress From(bool cuConfigured, IEnumerable<Computer> rows)
    {
        List<Computer> lane = rows.Where(StagePreconditions.IsStageTarget).ToList();
        return new CuLaneProgress(
            cuConfigured,
            lane.Count,
            lane.Count(c => c.LastScannedApplicable is not null),
            lane.Count(StagePreconditions.IsAwaitingCuReboot),
            lane.Count(c => c.LcuVerifiedThisSession));
    }

    private const string Tick = " ✓";

    /// <summary>One line, e.g. "CU set ✓ · 3 CU lane machines ✓ · Scanned 1 of 3 · Reboot needed 0 · Verified 0 of 3".</summary>
    public string Summary => string.Join(" · ",
        CuConfigured ? "CU set" + Tick : "CU not set",
        Lane > 0 ? $"{Lane} CU lane {Machines(Lane)}{Tick}" : "No CU lane machines",
        $"Scanned {Scanned} of {Lane}" + (Lane > 0 && Scanned >= Lane ? Tick : string.Empty),
        $"Reboot needed {AwaitingReboot}",
        $"Verified {Verified} of {Lane}" + (Lane > 0 && Verified >= Lane ? Tick : string.Empty));

    /// <summary>The one next action, as a sentence that starts with "Next:" (or "Done:").</summary>
    public string NextStep
    {
        get
        {
            if (!CuConfigured)
            {
                return "Next: set this month's KB and build in Settings ▸ Server 2016 cumulative update, then click Save CU settings.";
            }

            if (Lane == 0)
            {
                return "Next: right-click each Server 2016 row that needs the CU lane ▸ Use CU lane.";
            }

            if (Verified >= Lane)
            {
                return $"Done: all {Lane} CU lane {Machines(Lane)} verified at the target build.";
            }

            if (AwaitingReboot > 0)
            {
                return $"Next: select the {AwaitingReboot} {Machines(AwaitingReboot)} {(AwaitingReboot == 1 ? "that shows" : "that show")} \"CU installed — reboot needed\" and click Reboot & verify.";
            }

            int unscanned = Lane - Scanned;
            if (unscanned > 0)
            {
                return $"Next: scan the {unscanned} CU lane {Machines(unscanned)} not scanned this session (Scan in the toolbar).";
            }

            return "Next: click Install CU (no reboot).";
        }
    }

    private static string Machines(int n) => n == 1 ? "machine" : "machines";
}
