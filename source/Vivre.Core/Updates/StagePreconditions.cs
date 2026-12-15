using System.Collections.Generic;
using System.Linq;
using Vivre.Core.Models;

namespace Vivre.Core.Updates;

/// <summary>Pure pre-Stage decision predicates for the Server 2016 lane (no I/O), so the Stage
/// short-circuits are unit-testable independently of the view-model.</summary>
public static class StagePreconditions
{
    /// <summary>A box already staged AND reboot-pending this session should not be re-staged —
    /// the operator just needs to run the Reboot Wave. (Both conditions required: a reboot pending
    /// for an unrelated reason on a never-staged box is NOT "already staged".)</summary>
    public static bool IsAlreadyStaged(bool rebootRequired, bool stagedThisSession) =>
        rebootRequired && stagedThisSession;

    /// <summary>The box is already at the target UBR (no Stage needed) — true ONLY for a definitive
    /// Verified verdict. WrongBuild (readable but different) and Unreachable (null/unreadable read)
    /// both return false so the caller proceeds to Stage — fail-open on an unreadable box.</summary>
    public static bool IsAlreadyCurrent(LcuVerifyOutcome outcome) => outcome == LcuVerifyOutcome.Verified;

    /// <summary>The Stage targets that have NOT been scanned this session (LastScannedApplicable is null).
    /// An empty result means every target is scanned and Stage may proceed; a non-empty result lists the
    /// machine names the operator must scan first.</summary>
    public static IReadOnlyList<string> UnscannedThisSession(IEnumerable<Computer> targets) =>
        targets.Where(c => c.LastScannedApplicable is null).Select(c => c.Name).ToList();

    /// <summary>The 2016-staged-patching rule the panel's Stage / Verify act on: a Server 2016
    /// box the operator has explicitly flagged for staged patching. A non-flagged 2016 box patches via
    /// Windows Update, so the DISM lane never touches it.</summary>
    public static bool IsStageTarget(Computer c) => LcuRouting.Is2016(c.OsBuild) && c.RequiresStagedPatching;

    /// <summary>Choose the scope BEFORE filtering eligibility. A nonempty ineligible selection must
    /// never broaden an Install CU or Verify action to other machines in the tab.</summary>
    public static IReadOnlyList<Computer> SelectTargets(IReadOnlyList<Computer> selected, IReadOnlyList<Computer> all) =>
        (selected.Count > 0 ? selected : all).Where(IsStageTarget).ToList();

    /// <summary>True when <paramref name="boxes"/> contains at least one flagged Server 2016 box — i.e. the
    /// panel's Stage / Verify have something to act on. When false those buttons would silently
    /// no-op, so the View shows the "mark a box for staged patching first" guidance instead of touching
    /// anything.</summary>
    public static bool HasAnyStageTarget(IEnumerable<Computer> boxes) => boxes.Any(IsStageTarget);

    /// <summary>A CU lane row whose CU was installed this session and now needs a reboot to finish: the same
    /// three conditions as the grid's amber "CU installed — reboot needed" tag (2016, installed this session,
    /// RebootPending). Drives the Patching banner's count and its "Select them" action — selection only;
    /// the reboot itself still needs the operator's Reboot &amp; verify click and confirm.</summary>
    public static bool IsAwaitingCuReboot(Computer c) =>
        LcuRouting.Is2016(c.OsBuild) && c.StagedThisSession && c.PatchState == PatchState.RebootPending;

    /// <summary>The rows <see cref="IsAwaitingCuReboot"/> matches, in list order.</summary>
    public static IReadOnlyList<Computer> AwaitingCuReboot(IEnumerable<Computer> all) =>
        all.Where(IsAwaitingCuReboot).ToList();
}
