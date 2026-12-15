using Vivre.Core.Updates;
using Xunit;

namespace Vivre.Core.Tests.Updates;

/// <summary>
/// Locks which reboot-message-column strings count as a transient PAST-EVENT notice that a new operation
/// clears. The set-site wording lives in WorkspaceViewModel (a different project), so these prefixes can
/// drift silently — this test is the regression lock. The two CURRENT-STATE notices must stay excluded so
/// their own condition-based clearers keep owning them.
/// </summary>
public class RebootMessageTextTests
{
    [Theory]
    // Past-event notices with no other clearer → cleared on the next operation.
    [InlineData("Reboot complete — back online 10:22")]
    [InlineData("Back online 10:22")]
    [InlineData("Back online 10:22 (down 5m 12s)")]
    [InlineData("Forced reboot sent 10:22")]
    // The reboot-wave column terminals: the WUA success message and the interim "verifying" state both
    // ride the "Back online" prefix, so a later scan/install auto-clears them (same lifecycle as above).
    [InlineData("Back online — rebooted. (committed in ~3 min)")]
    [InlineData("Back online — verifying…")]
    // Pre-reboot wave terminals — HOST-PREFIXED, so matched by CONTAINS on the stable middle fragment.
    // "isn't reboot-ready —" (the old hard-fail wording; defensive — no live path emits it today).
    [InlineData("APVSQL1 isn't reboot-ready — TiWorker.exe is still running. Stage it (and let it finish) first.")]
    // "not rebooted" fragment (em-dash deliberately excluded so the "; not rebooted" variant also clears):
    [InlineData("APVSQL1: servicing still running after 20 min — not rebooted; use Force reboot to override, or re-run the wave when servicing finishes.")]
    [InlineData("APVSQL1: couldn't confirm reboot-readiness for 20 min (TrustedInstaller state unreadable) — not rebooted.")]
    [InlineData("APVSQL1: servicing finished without leaving a pending reboot (or the box already rebooted) — nothing to commit; not rebooted.")]
    // "nothing staged to commit" fragment (this terminal says "no reboot needed", not "not rebooted"):
    [InlineData("APVSQL1: nothing staged to commit — no reboot needed (no pending reboot — nothing is staged).")]
    public void Transient_past_event_notices_are_cleared(string message) =>
        Assert.True(RebootMessageText.IsTransientRebootNotice(message));

    [Theory]
    // Current-state notices keep their OWN condition-based clearers — must NOT be cleared by a new operation
    // (clearing "Offline since…" while the box is still offline would wrongly blank a valid live message).
    [InlineData("Offline since 10:00 — waiting for it to come back…")]
    [InlineData("WinRM temporarily unavailable on HOST — backing off, will retry.")]
    [InlineData("WinRM temporarily unavailable on HOST (reboot still pending) — backing off.")]
    // A failed-reboot notice is a current-state failure — it must survive until something real overwrites it.
    [InlineData("Reboot failed 14:58 — WinRM error")]
    // In-flight narration — always followed by a terminal write in the same flow, so it must not self-clear.
    [InlineData("Rebooting (force)…")]
    [InlineData("Starting Reboot & verify…")]
    // Nothing to clear.
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Some unrelated message")]
    public void Current_state_and_empty_messages_are_not_cleared(string? message) =>
        Assert.False(RebootMessageText.IsTransientRebootNotice(message));
}
