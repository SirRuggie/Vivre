using System;
using System.Collections.Generic;
using Vivre.Core.Models;
using Vivre.Core.Updates;
using Xunit;

namespace Vivre.Core.Tests.Updates;

/// <summary>Tests for <see cref="CuLaneProgress"/> — the 2016 bar's step tracker counts and its one next step.</summary>
public class CuLaneProgressTests
{
    private static Computer Lane(string name, bool scanned = false, bool installed = false, bool verified = false) =>
        new(name)
        {
            OsBuild = 14393,
            RequiresStagedPatching = true,
            LastScannedApplicable = scanned ? DateTime.UtcNow : null,
            StagedThisSession = installed,
            UpdatePhase = installed ? "PendingReboot" : null,
            RebootRequired = installed ? true : null,
            LcuVerifiedThisSession = verified,
        };

    [Fact]
    public void From_counts_only_flagged_2016_rows()
    {
        var rows = new List<Computer>
        {
            Lane("A", scanned: true),
            Lane("B", scanned: true, installed: true),
            Lane("C", scanned: true, verified: true),
            new("UNFLAGGED") { OsBuild = 14393, LastScannedApplicable = DateTime.UtcNow },
            new("S2019") { OsBuild = 17763, RequiresStagedPatching = true, LastScannedApplicable = DateTime.UtcNow },
        };

        CuLaneProgress p = CuLaneProgress.From(true, rows);

        Assert.Equal(new CuLaneProgress(true, 3, 3, 1, 1), p);
    }

    [Fact]
    public void Summary_marks_completed_steps()
    {
        Assert.Equal("CU set ✓ · 3 CU lane machines ✓ · Scanned 1 of 3 · Reboot needed 0 · Verified 0 of 3",
            new CuLaneProgress(true, 3, 1, 0, 0).Summary);
        Assert.Equal("CU not set · No CU lane machines · Scanned 0 of 0 · Reboot needed 0 · Verified 0 of 0",
            new CuLaneProgress(false, 0, 0, 0, 0).Summary);
        Assert.Equal("CU set ✓ · 1 CU lane machine ✓ · Scanned 1 of 1 ✓ · Reboot needed 0 · Verified 1 of 1 ✓",
            new CuLaneProgress(true, 1, 1, 0, 1).Summary);
    }

    [Fact]
    public void Next_step_follows_the_lane_order()
    {
        Assert.StartsWith("Next: set this month's KB", new CuLaneProgress(false, 3, 3, 1, 0).NextStep);
        Assert.StartsWith("Next: right-click", new CuLaneProgress(true, 0, 0, 0, 0).NextStep);
        Assert.Equal("Next: scan the 2 CU lane machines not scanned this session (Scan in the toolbar).",
            new CuLaneProgress(true, 3, 1, 0, 0).NextStep);
        Assert.Equal("Next: click Install CU (no reboot).",
            new CuLaneProgress(true, 3, 3, 0, 0).NextStep);
        Assert.Equal("Next: select the 1 machine that shows \"CU installed — reboot needed\" and click Reboot & verify.",
            new CuLaneProgress(true, 3, 3, 1, 0).NextStep);
        Assert.Equal("Done: all 3 CU lane machines verified at the target build.",
            new CuLaneProgress(true, 3, 3, 0, 3).NextStep);
    }

    [Fact]
    public void Reboot_step_comes_before_unfinished_scans()
    {
        // A machine already waiting for a reboot is the most urgent next step for the operator.
        Assert.Contains("Reboot & verify", new CuLaneProgress(true, 3, 1, 1, 0).NextStep);
    }
}
