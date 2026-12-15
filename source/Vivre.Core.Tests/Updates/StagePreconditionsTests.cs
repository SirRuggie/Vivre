using System;
using System.Collections.Generic;
using System.Linq;
using Vivre.Core.Models;
using Vivre.Core.Updates;
using Xunit;

namespace Vivre.Core.Tests.Updates;

/// <summary>
/// Tests for <see cref="StagePreconditions.IsAlreadyStaged"/> — both conditions required.
/// </summary>
public class StagePreconditionsTests
{
    [Fact]
    public void BothTrue_returns_true()
    {
        bool result = StagePreconditions.IsAlreadyStaged(rebootRequired: true, stagedThisSession: true);

        Assert.True(result);
    }

    [Fact]
    public void BothFalse_returns_false()
    {
        bool result = StagePreconditions.IsAlreadyStaged(rebootRequired: false, stagedThisSession: false);

        Assert.False(result);
    }

    [Fact]
    public void RebootRequired_only_returns_false()
    {
        // A reboot-pending-only box (not staged this session) must not be skipped.
        bool result = StagePreconditions.IsAlreadyStaged(rebootRequired: true, stagedThisSession: false);

        Assert.False(result);
    }

    [Fact]
    public void StagedThisSession_only_returns_false()
    {
        // Staged but no reboot-pending means the flag cleared; allow re-stage.
        bool result = StagePreconditions.IsAlreadyStaged(rebootRequired: false, stagedThisSession: true);

        Assert.False(result);
    }
}

/// <summary>
/// Tests for <see cref="StagePreconditions.IsAlreadyCurrent"/> — true ONLY on a definitive
/// Verified verdict; WrongBuild and Unreachable both fail-open (proceed to Stage).
/// </summary>
public class StagePreconditions_IsAlreadyCurrent_Tests
{
    [Fact]
    public void Verified_returns_true()
    {
        // Definitive match — skip Stage.
        bool result = StagePreconditions.IsAlreadyCurrent(LcuVerifyOutcome.Verified);

        Assert.True(result);
    }

    [Fact]
    public void WrongBuild_returns_false()
    {
        // UBR readable but differs — different build, proceed to Stage.
        bool result = StagePreconditions.IsAlreadyCurrent(LcuVerifyOutcome.WrongBuild);

        Assert.False(result);
    }

    [Fact]
    public void Unreachable_returns_false()
    {
        // Null/failed read — fail-open, proceed to Stage (DISM will catch an already-current box).
        bool result = StagePreconditions.IsAlreadyCurrent(LcuVerifyOutcome.Unreachable);

        Assert.False(result);
    }
}

/// <summary>
/// Tests for <see cref="StagePreconditions.UnscannedThisSession"/> — returns the names of targets
/// whose <c>LastScannedApplicable</c> is null (i.e. not yet scanned this session).
/// </summary>
public class StagePreconditions_UnscannedThisSession_Tests
{
    [Fact]
    public void AllScanned_returns_empty_list()
    {
        // Every target has been scanned — Stage may proceed.
        var targets = new List<Computer>
        {
            new Computer("BOX01") { LastScannedApplicable = DateTime.Now },
            new Computer("BOX02") { LastScannedApplicable = DateTime.Now },
        };

        IReadOnlyList<string> result = StagePreconditions.UnscannedThisSession(targets);

        Assert.Empty(result);
    }

    [Fact]
    public void OneUnscanned_returns_that_box_name()
    {
        // BOX02 has not been scanned — it must appear in the result; BOX01 must not.
        var targets = new List<Computer>
        {
            new Computer("BOX01") { LastScannedApplicable = DateTime.Now },
            new Computer("BOX02") { LastScannedApplicable = null },
        };

        IReadOnlyList<string> result = StagePreconditions.UnscannedThisSession(targets);

        Assert.Equal(["BOX02"], result);
    }

    [Fact]
    public void PostRebootRescan_satisfies_gate()
    {
        // A box whose LastScannedApplicable was set (as a post-reboot rescan would) is NOT unscanned.
        var targets = new List<Computer>
        {
            new Computer("REBOOTED") { LastScannedApplicable = DateTime.Now.AddMinutes(-2) },
        };

        IReadOnlyList<string> result = StagePreconditions.UnscannedThisSession(targets);

        Assert.DoesNotContain("REBOOTED", result);
    }

    [Fact]
    public void EmptyInput_returns_empty_list()
    {
        // No targets at all — trivially satisfied (nothing blocks Stage).
        IReadOnlyList<string> result = StagePreconditions.UnscannedThisSession([]);

        Assert.Empty(result);
    }
}

/// <summary>
/// Tests for <see cref="StagePreconditions.IsStageTarget"/> / <see cref="StagePreconditions.HasAnyStageTarget"/>
/// — the "flagged Server 2016 box" rule the panel's Stage / Verify act on (Clean up is selection-driven and
/// staged-independent — see <see cref="ComponentCleanupTargetsTests"/>). When no box qualifies the View shows
/// the "mark a box for staged patching first" guidance instead of silently no-opping.
/// </summary>
public class StagePreconditions_StageTarget_Tests
{
    private const int Server2016 = 14393; // LcuRouting.Server2016Build
    private const int Server2019 = 17763;

    [Theory]
    [InlineData(null, true)]
    [InlineData(Server2019, true)]
    [InlineData(Server2016, false)]
    public void Ineligible_selection_never_targets_another_machine(int? build, bool flagged)
    {
        var selected = new Computer("DUMMY-SELECTED") { OsBuild = build, RequiresStagedPatching = flagged };
        var other = new Computer("DUMMY-OTHER") { OsBuild = Server2016, RequiresStagedPatching = true };
        Assert.Empty(StagePreconditions.SelectTargets([selected], [selected, other]));
    }

    [Fact]
    public void Mixed_selection_keeps_only_its_eligible_rows()
    {
        var chosen = new Computer("DUMMY-CHOSEN") { OsBuild = Server2016, RequiresStagedPatching = true };
        var unflagged = new Computer("DUMMY-WUA") { OsBuild = Server2016 };
        var other = new Computer("DUMMY-OTHER") { OsBuild = Server2016, RequiresStagedPatching = true };
        Assert.Equal([chosen], StagePreconditions.SelectTargets([chosen, unflagged], [chosen, unflagged, other]));
        Assert.Equal([chosen, other], StagePreconditions.SelectTargets([], [chosen, unflagged, other]));
        Assert.Empty(StagePreconditions.SelectTargets([], []));
    }

    [Fact]
    public void Flagged_2016_box_is_a_stage_target()
    {
        var box = new Computer("BOX") { OsBuild = Server2016, RequiresStagedPatching = true };

        Assert.True(StagePreconditions.IsStageTarget(box));
    }

    [Fact]
    public void Unflagged_2016_box_is_not_a_stage_target()
    {
        // A 2016 box the operator hasn't marked patches via Windows Update — not the DISM lane.
        var box = new Computer("BOX") { OsBuild = Server2016, RequiresStagedPatching = false };

        Assert.False(StagePreconditions.IsStageTarget(box));
    }

    [Fact]
    public void Flagged_non_2016_box_is_not_a_stage_target()
    {
        // The staged flag only routes 2016 boxes; a flagged 2019 box is still a normal-WUA box.
        var box = new Computer("BOX") { OsBuild = Server2019, RequiresStagedPatching = true };

        Assert.False(StagePreconditions.IsStageTarget(box));
    }

    [Fact]
    public void Box_with_unknown_build_is_not_a_stage_target()
    {
        // An unscanned box (null OsBuild) can't be a 2016 stage target.
        var box = new Computer("BOX") { OsBuild = null, RequiresStagedPatching = true };

        Assert.False(StagePreconditions.IsStageTarget(box));
    }

    [Fact]
    public void HasAnyStageTarget_true_when_one_flagged_2016_present()
    {
        var boxes = new List<Computer>
        {
            new("A") { OsBuild = Server2019, RequiresStagedPatching = true },
            new("B") { OsBuild = Server2016, RequiresStagedPatching = false },
            new("C") { OsBuild = Server2016, RequiresStagedPatching = true },
        };

        Assert.True(StagePreconditions.HasAnyStageTarget(boxes));
    }

    [Fact]
    public void HasAnyStageTarget_false_when_no_flagged_2016()
    {
        // 2016 boxes exist but none are flagged (the gap the guidance dialog covers), plus a flagged 2019 box.
        var boxes = new List<Computer>
        {
            new("A") { OsBuild = Server2016, RequiresStagedPatching = false },
            new("B") { OsBuild = Server2019, RequiresStagedPatching = true },
        };

        Assert.False(StagePreconditions.HasAnyStageTarget(boxes));
    }

    [Fact]
    public void HasAnyStageTarget_false_for_empty()
    {
        Assert.False(StagePreconditions.HasAnyStageTarget([]));
    }
}

/// <summary>
/// Tests for <see cref="StagePreconditions.IsAwaitingCuReboot"/> — the "reboot needed" banner count. It must match
/// the grid's amber "CU installed — reboot needed" tag: 2016 AND installed this session AND RebootPending.
/// </summary>
public class StagePreconditions_IsAwaitingCuReboot_Tests
{
    private static Computer Row(string name, int? osBuild, bool stagedThisSession, string phase, bool? rebootRequired) =>
        new(name) { OsBuild = osBuild, StagedThisSession = stagedThisSession, UpdatePhase = phase, RebootRequired = rebootRequired };

    [Fact]
    public void Installed_2016_row_waiting_for_reboot_is_counted()
    {
        Assert.True(StagePreconditions.IsAwaitingCuReboot(Row("A", 14393, true, "PendingReboot", true)));
    }

    [Fact]
    public void Reboot_pending_2016_row_not_installed_this_session_is_not_counted()
    {
        // Reboot pending for an unrelated reason: not a CU lane install, so no banner.
        Assert.False(StagePreconditions.IsAwaitingCuReboot(Row("B", 14393, false, "PendingReboot", true)));
    }

    [Fact]
    public void Non_2016_reboot_pending_row_is_not_counted()
    {
        Assert.False(StagePreconditions.IsAwaitingCuReboot(Row("C", 17763, true, "PendingReboot", true)));
    }

    [Fact]
    public void Committed_row_is_not_counted()
    {
        // After a verified commit the row is Done; the banner must clear.
        Assert.False(StagePreconditions.IsAwaitingCuReboot(Row("D", 14393, true, "Done", false)));
    }

    [Fact]
    public void Unread_build_is_not_counted()
    {
        Assert.False(StagePreconditions.IsAwaitingCuReboot(Row("E", null, true, "PendingReboot", true)));
    }

    [Fact]
    public void AwaitingCuReboot_returns_only_matching_rows_in_list_order()
    {
        var rows = new List<Computer>
        {
            Row("A", 14393, true, "PendingReboot", true),
            Row("B", 14393, false, "PendingReboot", true),
            Row("C", 14393, true, "PendingReboot", true),
            Row("D", 20348, true, "PendingReboot", true),
        };

        Assert.Equal(["A", "C"], StagePreconditions.AwaitingCuReboot(rows).Select(c => c.Name));
    }
}
