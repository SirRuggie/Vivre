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

// WorkspaceViewModel, split by job (2026-12-16 audit R10 step 1): continuous monitoring.
// Same class (C# partial); the reboot-primitive lines stay in WorkspaceViewModel.cs, the gate-manifested file.
public partial class WorkspaceViewModel
{
    // --- continuous monitoring (IsMonitoring) ---

    private async Task MonitorLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                // Don't fight an operation on the rows it owns — skip PER ROW, not for the whole tab.
                // A row is skipped only while it's held by an active op (_heldRows) or its monitor-owned
                // fields are being written by a passive op (_monitorSkipRows); every other row keeps
                // probing, so its online dot and reboot state stay live mid-wave / mid-install. A
                // full-fleet sweep holds every row, emptying the snapshot — the same pause as before.
                if (Computers.Count > 0)
                {
                    var free = Computers
                        .Where(c => !_heldRows.ContainsKey(c.Name) && !_monitorSkipRows.ContainsKey(c.Name))
                        .ToList();
                    if (free.Count > 0)
                    {
                        await MonitorRowsAsync(free, token);
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(MonitorIntervalSeconds), token);
            }
        }
        catch (OperationCanceledException)
        {
            // Monitoring was turned off (Stop / toggle / tab closed) — just exit the loop.
        }
        catch (Exception ex)
        {
            // A non-cancellation fault would otherwise kill the monitor silently while the toggle still reads
            // "on". Surface it and flip the toggle off so the operator knows to restart it. (The loop's awaits
            // don't ConfigureAwait(false), so this runs on the UI context — touching IsMonitoring is safe.)
            _activity.Error(null, $"Monitoring stopped unexpectedly — {ex.Message}");
            IsMonitoring = false;
        }
    }

    private async Task MonitorRowsAsync(IReadOnlyList<Computer> rows, CancellationToken token)
    {
        _activeMonitorPasses++;
        try
        {
            await Task.WhenAll(rows.Select(row => MonitorRowAsync(row, token)));
        }
        catch (OperationCanceledException)
        {
            // Monitoring stopped mid-pass.
        }
        finally { _activeMonitorPasses--; }
    }

    /// <summary>
    /// One quiet reachability check used by the monitor: updates the online dot every pass but
    /// only rewrites the status / logs on a state <em>change</em>, so it doesn't spam the activity
    /// log or clobber a richer status (e.g. a Check All health summary) while nothing changes.
    /// </summary>
    private async Task MonitorRowAsync(Computer computer, CancellationToken token)
    {
        // Advance to the next known task when a trigger time passes; no execution claim or remote call.
        RefreshScheduledDisplay(computer);

        bool? previous = computer.IsOnline;
        // Throttle the reachability fan-out so a full list doesn't launch one ping/DCOM probe per row at
        // once every pass (the manual Ping All path is separate). The reboot-pending probe further down
        // holds its own throttle, so releasing here first keeps the two caps independent.
        bool online;
        string? error;
        PingErrorKind kind;
        await _monitorThrottle.WaitAsync(token);
        try
        {
            (online, error, kind) = await ProbeReachabilityAsync(computer, token);
        }
        finally
        {
            _monitorThrottle.Release();
        }

        // Confirm an offline before believing it. A single failed reachability probe under load (a dropped
        // ping / busy WMI) is transient; only OfflineConfirmThreshold consecutive failures flip a
        // previously-online box. This suppresses the false "Went offline → Back online" blips.
        int consecutiveFailures = online
            ? 0
            : _consecutiveProbeFailures.AddOrUpdate(computer.Name, 1, (_, n) => n + 1);
        if (online)
        {
            _consecutiveProbeFailures.TryRemove(computer.Name, out _);
        }
        bool effectiveOnline = ReachabilityConfirmation.ConfirmEffectiveOnline(previous, online, consecutiveFailures, OfflineConfirmThreshold);

        computer.IsOnline = effectiveOnline;
        computer.LastError = online
            ? null
            : effectiveOnline
                ? "probe timed out (busy)"   // unconfirmed single failure — soft note, NOT an offline state
                : kind == PingErrorKind.NameResolution ? null : error;   // confirmed offline: a name that doesn't resolve is the offline state (no error, stays out of Errors filter); any other reason keeps its real text

        // A host that just came back online (offline→online) may have actually rebooted: clear any
        // "degraded WinRM" flag so we probe it again, and open a short re-probe window (a just-booted
        // box transiently still reports reboot-pending, so a single probe could strand the amber dot).
        if (online && previous == false)
        {
            _degradedHosts.TryRemove(computer.Name, out _);
            _rebootRecheckBudget[computer.Name] = PostBootRebootRechecks;
            // ...and re-read "Last reboot", which is stale by definition on a box that just came back:
            // LastBootTime is only ever written by Check All / Check Vitals, so before this the grid kept
            // showing the PREVIOUS boot after every reboot. This transition is the one place that catches
            // BOTH the Reboot & Verify wave and a one-off Force reboot, and it isn't gated to Patching.
            // Fires once per transition (not per pass) and blanks the cell on a failed read — see
            // BootTimeRefresh for why an honest blank beats a stale timestamp here.
            await RefreshLastBootTimeAsync(computer, token);
        }

        // Keep the Pending Reboot column live — a small registry/SCCM-aggregated probe over WinRM,
        // throttled so a large fleet doesn't open dozens of runspaces at once. NOTE the column exists on
        // BOTH grids, so the IsUpdateMode admission below is a COST bound, not a relevance one: it is why
        // the Health grid's Pending Reboot column is only as fresh as the last Check/Vitals sweep. The
        // second admission (a row awaiting force-reboot verification) is scoped per row and budget-bounded
        // precisely so that cost stays proportional to force-reboots, never to fleet size.
        // DON'T re-probe on every 20s pass: that churns a fresh WinRM shell per
        // online box each pass (which can poison a degraded target). Instead probe every box — pending
        // or not — on a single slow cadence (RebootPendingRecheckInterval, ~5 min); the 20s loop above
        // does only the cheap ping. The brief post-boot recheck window and a degraded-retry still probe
        // promptly every pass as overrides. A degraded host is backed off (re-tested only every
        // DegradedRetryInterval) but DOES get retried so we notice it recovered.
        bool degraded = _degradedHosts.TryGetValue(computer.Name, out DateTime retryAt);
        bool backoffActive = degraded && DateTime.UtcNow < retryAt;
        bool degradedRetryDue = degraded && !backoffActive;
        // A Kerberos-rejected box can never answer a WinRM probe (its SPN is broken by design) — don't
        // probe it at all, or it spams "Reboot probe failing" every cycle. Its reboot state comes from
        // the 2016 lane's DCOM Verify instead.
        bool winRmUnsupported = _winRmRebootProbeUnsupported.ContainsKey(computer.Name);
        // Read the post-boot recheck budget BEFORE the gate: it is both a prompt override inside the block
        // (as always) AND the BOUND on the force-reboot admission below. Plain ConcurrentDictionary reads,
        // no side effects, so hoisting past the old short-circuit changes nothing but evaluation order.
        bool recheck = _rebootRecheckBudget.TryGetValue(computer.Name, out int budget) && budget > 0;
        // Closes the row-became-held-mid-pass race for the one expensive WinRM write: if an op claimed
        // this row after the whole-pass snapshot was taken, don't fire the reboot-pending probe on it.
        // The second admission is the Force-reboot verify arc: Force reboot is NOT mode-gated, so an
        // operator on a Health tab arms ForceRebootAwaitingVerify on a row the old patching-only gate then
        // never probed — leaving the arc dead exactly where it's used. Admit that row on EITHER tab, but
        // PER ROW (read off this computer) and only while its recheck budget lasts, so the cost scales with
        // how many boxes were force-rebooted, never with fleet size.
        if (RebootProbeAdmission.ShouldProbeRebootPending(
                online, IsUpdateMode, computer.ForceRebootAwaitingVerify, recheck, backoffActive, winRmUnsupported,
                _heldRows.ContainsKey(computer.Name) || _monitorSkipRows.ContainsKey(computer.Name)))
        {
            // Every box — pending or not — is re-probed on a single slow cadence (RebootPendingRecheckInterval,
            // ~5 min) rather than on every 20s pass. A not-pending box notices it became pending; a pending box
            // self-clears if it rebooted out-of-band — both without churning a fresh WinRM shell each pass.
            bool cadenceDue = !_lastRebootProbeAt.TryGetValue(computer.Name, out DateTime lastProbe)
                || DateTime.UtcNow - lastProbe >= RebootPendingRecheckInterval;
            // The post-boot recheck window and a degraded-retry are prompt overrides — they probe every pass
            // (the latter's job is to re-test WinRM) until they resolve, regardless of the slow cadence.
            if (recheck || degradedRetryDue || cadenceDue)
            {
                // No ConfigureAwait(false): this method mutates data-bound Computer state after the
                // await (and below), so keep the continuation on the captured UI context.
                await ProbeRebootPendingAsync(computer, token);
                _lastRebootProbeAt[computer.Name] = DateTime.UtcNow;

                if (recheck)
                {
                    // Stop the post-boot rechecks once we get a clean (not-pending) read; otherwise
                    // spend down the budget so a stuck-pending box doesn't get probed forever. When the
                    // last recheck is spent (budget would hit 0), drop the entry rather than leaving a
                    // stale zero in the map — a genuine reboot reopens the window via the offline→online
                    // reset above.
                    if (computer.RebootRequired == false || budget <= 1)
                    {
                        _rebootRecheckBudget.TryRemove(computer.Name, out _);
                    }
                    else
                    {
                        _rebootRecheckBudget[computer.Name] = budget - 1;
                    }
                }
            }
        }

        if (previous == effectiveOnline)
        {
            return; // unchanged — leave LastStatus as-is
        }

        computer.LastStatus = effectiveOnline ? "Online" : kind == PingErrorKind.NameResolution ? OfflineNameNoResolveStatus : "Offline";
        if (effectiveOnline)
        {
            // Came back from a known-offline state (a reboot/shutdown) — the BatchPatch-style
            // "it's back" signal. Include the down-time when we caught the moment it went down;
            // otherwise still announce the return (don't depend on having seen the down start).
            if (previous == false)
            {
                // Don't bake the reboot-pending state into this static string — right after boot
                // the probe often still reports "pending" for a moment, and the text would then go
                // stale once it clears. The live Pending-Reboot dot + the amber status chip show
                // pending state; this message just reports the return (with down-time if we caught
                // the moment it went down).
                string back = computer.WentOfflineAt is { } downAt
                    ? $"Back online {DateTime.Now:HH:mm} (down {FormatDownDuration(DateTime.Now - downAt)})"
                    : $"Back online {DateTime.Now:HH:mm}";

                computer.RebootMessage = back;
                _activity.Info(computer.Name, back, InstanceTag);
            }
            else
            {
                _activity.Info(computer.Name, previous is null ? "Online" : "Came online", InstanceTag);
            }

            computer.WentOfflineAt = null;
        }
        else
        {
            // Was up, now unreachable — most often a reboot/shutdown. Start the "waiting" clock so the
            // return trip can be timed. Gate on WasConfirmedOnline so a box that only ever answered ICMP
            // ping (a powered-off server's BMC/iDRAC) reads a calm "Offline" — not a false went-offline
            // event — while a genuinely-managed box that dropped (a reboot for patching) keeps its tracking.
            bool trackReturn = ReachabilityGating.ShouldTrackOfflineReturn(previous, computer.WasConfirmedOnline);
            if (trackReturn)
            {
                computer.WentOfflineAt = DateTime.Now;
                computer.RebootMessage = $"Offline since {DateTime.Now:HH:mm} — waiting for it to come back…";
                if (computer.ForceRebootAwaitingRestartEvidence)
                {
                    ForceRebootDispatchEvidence.RecordRestartEvidence(computer);
                }
            }

            _activity.Warn(computer.Name, trackReturn ? $"Went offline — {error}" : $"Offline — {error}", InstanceTag);
        }
    }

    /// <summary>Compact down-time for the reboot message: "45s", "3m 12s", "1h 4m".</summary>
    private static string FormatDownDuration(TimeSpan d)
    {
        if (d.TotalMinutes < 1)
        {
            return $"{(int)d.TotalSeconds}s";
        }

        if (d.TotalHours < 1)
        {
            return $"{(int)d.TotalMinutes}m {d.Seconds}s";
        }

        return $"{(int)d.TotalHours}h {d.Minutes}m";
    }

    /// <summary>
    /// Re-reads the grid's "Last reboot" value for a row the monitor has just watched come back
    /// (offline → online), throttled so a whole returning cohort can't open one CIM session per row at
    /// once. A failed read blanks the cell — <see cref="BootTimeRefresh"/> owns that rule (and its test).
    /// </summary>
    private async Task RefreshLastBootTimeAsync(Computer computer, CancellationToken token)
    {
        // No ConfigureAwait(false) on either await: BootTimeRefresh.RefreshAsync writes the data-bound
        // Computer.LastBootTime after ITS await, so the continuation must stay on the captured UI context
        // (losing it at the throttle wait would strand that write off-thread just the same). Unlike
        // RebootRequired/UpdatePhase, an off-thread LastBootTime write trips no DEBUG assert — it would
        // fail silently, so this is a comment AND a rule, not a preference.
        await _bootTimeThrottle.WaitAsync(token);
        try
        {
            await BootTimeRefresh.RefreshAsync(
                _bootTime,
                computer,
                token,
                ex => _activity.Warn(computer.Name, $"Couldn't re-read the last boot time — {ex.Message}", InstanceTag),
                () => _activity.Warn(computer.Name, "Couldn't re-read the last boot time (host unreadable over DCOM — offline, still booting, or access denied) — \"Last reboot\" left blank.", InstanceTag));
        }
        finally
        {
            _bootTimeThrottle.Release();
        }
    }

    /// <summary>
    /// One pending-reboot pass against an online row, throttled so a big fleet doesn't open
    /// dozens of runspaces at once. Best-effort: a probe failure leaves the row's previous
    /// <see cref="Computer.RebootRequired"/> in place and the next tick will retry.
    /// </summary>
    private async Task ProbeRebootPendingAsync(Computer computer, CancellationToken token)
    {
        // No ConfigureAwait(false) on either await: the result-application below mutates data-bound
        // Computer state (RebootRequired/RebootMessage/UpdateMessage/WentOfflineAt), so the
        // continuation must stay on the captured UI context (losing it at the throttle wait would
        // also strand the probe continuation off-thread).
        await _rebootProbeThrottle.WaitAsync(token);
        // Per-host deadline: declared BEFORE the try so the timeout catch's `when` filter below can see
        // it. The linked token goes INTO the probe (not just around the await) so the deadline reaches
        // the WinRM invoke itself — that is what unblocks a hung CCM provider and releases the gate slots.
        using var perHost = SweepPrimitives.PerHostBudget(token, TimeSpan.FromSeconds(RebootProbeTimeoutSeconds));
        try
        {
            bool? was = computer.RebootRequired;
            // background: true — this is the monitor's low-priority reboot-pending poll, so it yields
            // to operator actions on the per-host WinRM shell gate. The operator-triggered reboot-verify
            // (ReportPostRebootOutcomeAsync) calls IsRebootPendingAsync directly at the default
            // (background: false) so it keeps operator priority.
            bool? pending = await _rebootProbe.IsRebootPendingAsync(computer.Name, CurrentPsCredential(), perHost.Token, background: true);
            computer.WasConfirmedOnline = true; // reaching here means WinRM answered — genuinely managed

            // We got here with no shell-init failure → WinRM is healthy. If this host was flagged
            // degraded, it has recovered: clear the flag + the stale "WinRM temporarily unavailable"
            // message so the user sees it's working again (this is the path that self-heals once the
            // probe starts answering again).
            if (_degradedHosts.TryRemove(computer.Name, out _))
            {
                if (computer.RebootMessage is { } stale && stale.StartsWith("WinRM temporarily unavailable", StringComparison.Ordinal))
                {
                    computer.RebootMessage = null;
                }

                _activity.Info(computer.Name, "WinRM healthy again — resuming reboot probes.", InstanceTag);
            }

            if (pending.HasValue)
            {
                computer.RebootRequired = pending.Value;
                // A newer answer than anything a detached verify arc is still carrying — see ArcResultFreshness.
                BumpRebootGeneration(computer.Name);

                // A confirmed NEW pending reboot invalidates the self-heal marker: the box has changed
                // since the clean rescan that armed it, so its "only the reboot was unconfirmed" premise
                // no longer holds — a later clean probe must not lift this row to green on those stale
                // rescan facts. The row re-verifies through a real rescan instead (review advisory).
                if (pending.Value)
                {
                    computer.UnverifiedRebootProbeOnly = false;
                }

                // Reboot just resolved (was pending, now clear) — the reliable "it's back, reboot
                // done" signal (this transition is what turns the dot green, so it always runs even
                // if the monitor never caught the brief offline window). Narrate it and strip the
                // now-stale reboot-required tail the install left on the update message.
                if (was == true && !pending.Value && !computer.ForceRebootAwaitingRestartEvidence)
                {
                    computer.RebootMessage = $"Reboot complete — back online {DateTime.Now:HH:mm}";
                    computer.WentOfflineAt = null;
                    // The reboot the box was staged for has completed: RebootRequired WAS true and the probe now
                    // answers DEFINITELY not-pending (pending.Value == false, not null), so clear the
                    // staged-awaiting-reboot flag too. Honest-unknown rule: only a definite not-pending PROBE
                    // answer clears this — NEVER a scan result alone, which can't prove a reboot completed.
                    computer.StagedThisSession = false;

                    // Message-only (state derivation untouched here): a row still reading Unverified under a
                    // grey chip would otherwise show a contradictory reboot-required tail, so say the reboot
                    // is confirmed and prompt a rescan; otherwise strip the now-stale reboot-required tail the
                    // install left (separator-agnostic — the agent uses a middot, older builds a comma).
                    computer.UpdateMessage = string.Equals(computer.UpdatePhase, PatchPhase.Unverified.ToString(), StringComparison.Ordinal)
                        ? "Reboot confirmed complete — rescan to confirm updates"
                        : UpdateMessageText.WithoutRebootRequiredTail(computer.UpdateMessage);

                    _activity.Info(computer.Name, "Reboot complete — back online, no reboot pending", InstanceTag);
                }
                else if (!pending.Value
                    && !computer.ForceRebootAwaitingRestartEvidence
                    && MonitorSelfHeal.ShouldSelfHeal(computer.UpdatePhase, computer.UnverifiedRebootProbeOnly, pending))
                {
                    // Variant-A self-heal: the post-reboot verify wrote RebootRequired=null (so the was==true
                    // guard above can't fire), leaving a probe-only Unverified row. The probe has now answered
                    // definitively clean — RebootRequired=false was just written at :5063, so PatchState derives
                    // green Done. Lift the row and clear the marker. Every write here is on the monitor's UI
                    // context chain (this block already writes assert-guarded RebootRequired) — no ConfigureAwait.
                    computer.UpdatePhase = PatchPhase.Done.ToString();
                    computer.UpdateMessage = RebootOutcomeMessages.BackOnlineUpToDate(null);
                    computer.RebootMessage = $"Reboot complete — back online {DateTime.Now:HH:mm}";
                    computer.WentOfflineAt = null;
                    computer.UnverifiedRebootProbeOnly = false;
                    _activity.Info(computer.Name, "Post-reboot verify self-healed — reboot confirmed clean, up to date.", InstanceTag);
                }

                // A hand Force reboot rejoins the verify arc. The operator's standalone Force reboot armed
                // ForceRebootAwaitingVerify; now the box has returned and the probe answered DEFINITIVELY clean
                // (pending.HasValue && pending.Value == false — true/null never qualify), so run the SAME
                // post-reboot recheck the wave's Done arm runs, giving a hand reboot the same verified/Unverified
                // outcome. Single-shot: clear the marker BEFORE the await so a concurrent monitor tick can't
                // double-enter. If a sweep owns the row (IsPatching), ShouldRunVerify is false → skip WITHOUT
                // clearing, so a later clean transition retries. This site already writes Computer state on the
                // monitor's UI context (see the method header), and ReportPostRebootOutcomeAsync keeps that
                // context (no ConfigureAwait) so its data-bound writes stay UI-thread-safe.
                if (ForceRebootVerifyGate.ShouldRunVerify(computer.ForceRebootAwaitingVerify, computer.IsPatching, pending))
                {
                    bool is2016 = LcuRouting.RebootVerifyLaneFor(computer.OsBuild, computer.RequiresStagedPatching) == RebootVerifyLane.Lcu2016;
                    // The arc gets its OWN deadline, and it MUST be a token the arc actually receives. It
                    // previously got the raw monitor token, so `perHost`'s 120s covered nothing (cancelling a
                    // linked source never cancels its parent) — and because this await sits inside the pass's
                    // Task.WhenAll, an arc that never returned froze EVERY row on the tab, silently. Sizing
                    // argument (and why NOT 120s) lives on VerifyArcTimeout.
                    // STARTED, NOT AWAITED. This call sits inside the pass's Task.WhenAll, so awaiting it made
                    // one slow verify freeze EVERY row on the tab (field-reproduced: 7 rows, 2m52s of total
                    // log silence, green pills over boxes that were down). Detaching keeps the 20s cadence.
                    // NOT Task.Run and NOT ConfigureAwait(false): an un-awaited async method started here
                    // still captures THIS UI SynchronizationContext at each of its own awaits, so every
                    // data-bound write inside the arc stays on the UI thread. Same shape as the other
                    // `_ = ...Async()` starts in this file. arcCts is deliberately NOT a `using` — that would
                    // dispose it at this brace and cancel the arc instantly; the runner disposes it instead.
                    // One arc per host at a time. A second Force reboot mid-arc re-arms the marker, and without
                    // this claim that would start a concurrent arc writing the same row. The claim is taken
                    // BEFORE the marker is consumed on purpose: if an arc is already running we leave the
                    // marker ARMED, so the second reboot still gets verified once the first arc finishes,
                    // rather than losing its verification silently. The claim is released in the runner's
                    // finally; it gates only the arc — never the operator's reboot.
                    if (!_verifyArcsInFlight.TryAdd(computer.Name, 0))
                    {
                        _activity.Info(computer.Name, ArcResultFreshness.AlreadyRunningLine(computer.Name), InstanceTag);
                    }
                    else
                    {
                        // Single-shot: consume the marker only now that this pass owns the arc, and before the
                        // start, so a later pass can't double-enter while this arc runs.
                        computer.ForceRebootAwaitingVerify = false;
                        // The linked CTS is created INSIDE the runner: nothing may throw between the claim
                        // above and the try/finally that releases it, or the host keeps a claim it can never
                        // shed and never gets another verify arc for the tab's lifetime.
                        RunDetachedVerifyArcAsync(computer, is2016, token, RebootGeneration(computer.Name)).Forget(_activity, "Post-reboot verify");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (perHost.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Per-host timeout, not a Stop (!token at filter time proves it). Quiet backoff, swallowed —
            // it must never abort the monitor pass. No row-state write: RebootRequired keeps its
            // last-known value per this method's contract, and a merely-slow box is never painted failed.
            bool firstTime = !_degradedHosts.ContainsKey(computer.Name);
            _degradedHosts[computer.Name] = DateTime.UtcNow + DegradedRetryInterval;
            if (firstTime)
            {
                _activity.Warn(computer.Name,
                    $"Reboot probe timed out after {RebootProbeTimeoutSeconds}s — backing off (retry every {DegradedRetryInterval.TotalMinutes:N0} min).", InstanceTag);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (KerberosWrongPrincipalException)
        {
            // 0x80090322 — this box rejects Kerberos by design (its http SPN is the SSRS service account),
            // so a WinRM reboot probe will NEVER succeed. Mark it unsupported and stop probing it this
            // session (logged once); the 2016 lane's DCOM Verify covers its reboot state. This is what
            // ends the "Reboot probe failing every 5 min" spam on the Vision boxes.
            if (_winRmRebootProbeUnsupported.TryAdd(computer.Name, 0))
            {
                _activity.Info(computer.Name, "WinRM reboot probe not supported here (Kerberos) — using the 2016 lane's Verify instead; stopping reboot probes for this host.", InstanceTag);
            }
        }
        catch (Exception ex)
        {
            // ANY remote failure means this host's probe isn't working — including a lost session or
            // a persistent error, which previously fell into a bare catch and left no trace at all.
            // Back off (don't hammer a sick box with fresh shells every tick) but keep retrying every
            // DegradedRetryInterval so we notice recovery, and surface it ONCE so a stuck monitor is
            // diagnosable instead of silently dark. The actionable reboot-pending case gets a specific
            // row message; other failures just get the back-off + a single activity-log line.
            bool firstTime = !_degradedHosts.ContainsKey(computer.Name);
            _degradedHosts[computer.Name] = DateTime.UtcNow + DegradedRetryInterval;
            if (firstTime)
            {
                if (ex is RemoteShellInitException)
                {
                    // A shell-init failure is usually a transient WinRM hiccup (a busy box / too many open
                    // shells under load), NOT proof of a pending reboot — so we never tell the user to
                    // "reboot the target" (the old message did, even on healthy boxes — that was the noise).
                    // Consult the KNOWN reboot state only to note an already-pending box; neither branch
                    // prescribes a reboot. Both start with "WinRM temporarily unavailable" so the recovery
                    // path above clears whichever was set.
                    computer.RebootMessage = computer.RebootRequired == true
                        ? $"WinRM temporarily unavailable on {computer.Name} (reboot still pending) — backing off."
                        : $"WinRM temporarily unavailable on {computer.Name} — backing off, will retry.";
                }

                _activity.Warn(computer.Name, $"Reboot probe failing — backing off (retry every {DegradedRetryInterval.TotalMinutes:N0} min). {ex.Message}", InstanceTag);
            }
        }
        finally
        {
            _rebootProbeThrottle.Release();
        }
    }

    /// <summary>Standalone "Check All" per-row work: pings + pulls SCCM client health under one shared-throttle
    /// slot. The combined Check Vitals calls <see cref="CheckRowCoreAsync"/> directly so it can hold a single
    /// slot across both health and vitals.</summary>
    private async Task CheckRowAsync(Computer computer, CancellationToken token)
    {
        computer.LastStatus = "Checking…"; // immediate pending state before queueing, so a waiting row never looks idle
        await _remoteSweepThrottle.Active.WaitAsync(token);
        try
        {
            await CheckRowCoreAsync(computer, token);
        }
        finally
        {
            _remoteSweepThrottle.Active.Release();
        }
    }

    /// <summary>Fresh per-sweep reachability verdict for the Health-grid doomed-probe skip: true when the host
    /// is unreachable by BOTH ICMP ping AND an ambient DCOM/WMI probe (the identity/channel the DCOM vitals
    /// fallback uses). Ambient (credential: null), NOT IsOnline/ProbeReachabilityAsync — whose DCOM leg is
    /// credential-gated and would false-negative a DCOM-reachable box on the ambient login. Recomputed each
    /// call — never latched — so a box that answers on a later sweep recovers.</summary>
    private async Task<bool> IsGenuinelyOfflineAsync(string host, CancellationToken token)
    {
        bool ping;
        try
        {
            ping = (await _pinger.PingAsync(host, PingTimeoutMs, token)).IsOnline;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _activity.Trace(host, $"Ping threw, treating as no reply: {ex.Message}");
            ping = false;
        }

        if (ping)
        {
            return false;
        }

        bool dcom = (await _hostProbe.CanReachAsync(host, credential: null, cancellationToken: token)).Reachable;
        return ReachabilityGating.ShouldSkipAsOffline(pingReachable: ping, dcomReachable: dcom);
    }

    // Ping + SCCM client-health pull for one row — the un-throttled core: the CALLER owns the shared
    // _remoteSweepThrottle slot (so Check Vitals holds one slot across health+vitals, and Check All holds one
    // per row). Clears stale fields only once the work actually starts, so a queued row keeps its last-known
    // values until it's refreshed.
    private async Task<bool> CheckRowCoreAsync(Computer computer, CancellationToken token)
    {
        computer.LastError = null;
        computer.SiteCode = null;
        computer.AgentVersion = null;
        computer.RebootRequired = null;
        // Check All / Check Vitals is newer knowledge than any arc still in flight — see ArcResultFreshness.
        BumpRebootGeneration(computer.Name);
        computer.MissingUpdates = null;
        computer.RunningUpdates = null;
        computer.UserLoggedOn = null;
        computer.LastBootTime = null;
        computer.LastStatus = "Checking…";

        bool pingOnline;
        try
        {
            pingOnline = (await _pinger.PingAsync(computer.Name, PingTimeoutMs, token)).IsOnline;
        }
        catch (OperationCanceledException)
        {
            computer.IsOnline = false;
            computer.LastStatus = "Cancelled";
            throw;
        }
        catch (Exception ex)
        {
            _activity.Trace(computer.Name, $"Ping threw, treating as no reply: {ex.Message}");
            pingOnline = false;
        }

        // Skip the doomed WinRM health + vitals on a box unreachable by BOTH ping AND an AMBIENT DCOM/WMI
        // probe (the same identity the DCOM vitals fallback uses). Such a box would only burn a ~20s WinRM
        // open-timeout (then a vitals DCOM-fallback timeout) before failing — mark it Offline and skip. A box
        // reachable by ping OR ambient DCOM (e.g. a Kerberos-broken box still readable over DCOM) is NOT
        // skipped, so it still gets its health/vitals. Ambient (credential: null), NOT IsOnline (whose DCOM
        // leg is credential-gated and would false-negative a DCOM-reachable box on the ambient login).
        // Recomputed every sweep, so a box that answers on a later pass recovers.
        if (!pingOnline)
        {
            bool dcomReachable = (await _hostProbe.CanReachAsync(computer.Name, credential: null, cancellationToken: token)).Reachable;
            if (ReachabilityGating.ShouldSkipAsOffline(pingReachable: pingOnline, dcomReachable: dcomReachable))
            {
                ResetVitals(computer);   // drop any stale vitals numbers a prior sweep left in the cells
                computer.IsOnline = false;
                computer.VitalityScore = null;
                computer.VitalityBand = VitalityBand.Offline;
                computer.VitalityReasons = ["Offline"];
                computer.LastStatus = "Offline";
                return false;            // tell the caller (CheckHealthAndVitalsRowAsync) to skip the vitals half
            }
        }

        // Always attempt health, regardless of ping — many servers block ICMP but
        // answer WinRM. "Online" means it responded (ICMP or WinRM), using the
        // active credential.
        using var healthPerHost = SweepPrimitives.PerHostBudget(token, TimeSpan.FromSeconds(HealthPerHostTimeoutSeconds));
        try
        {
            SccmClientInfo health = await _configMgr.GetClientHealthAsync(computer.Name, CurrentPsCredential(), healthPerHost.Token);
            computer.IsOnline = true;
            computer.WasConfirmedOnline = true; // WinRM/ConfigMgr answered — genuinely managed, not just pingable
            computer.SiteCode = health.SiteCode;
            computer.AgentVersion = health.ClientVersion;
            computer.RebootRequired = health.RebootRequired;
            BumpRebootGeneration(computer.Name);
            if (health.ClientSdkFailed)
            {
                // The ClientSDK namespace didn't answer (corrupt/denied WMI): Missing/Running
                // updates are UNKNOWN, not compliant — null renders the grey "?" instead of a
                // false green check on exactly the damaged client this check exists to catch.
                // RebootRequired above still carries the registry CBS/WU legs (the same
                // degradation the reboot probe has on a broken ClientSDK).
                computer.MissingUpdates = null;
                computer.RunningUpdates = null;
                computer.UserLoggedOn = health.UserLoggedOn;
                computer.LastBootTime = health.LastBootTime;
                computer.LastStatus = "SCCM ClientSDK unavailable — updates state unknown";
                computer.LastError = "SCCM ClientSDK didn't answer — Missing/Running updates unknown; the client likely needs repair.";
                _activity.Warn(computer.Name, computer.LastError);
            }
            else
            {
                computer.MissingUpdates = health.MissingUpdates;
                computer.RunningUpdates = health.RunningUpdates;
                computer.UserLoggedOn = health.UserLoggedOn;
                computer.LastBootTime = health.LastBootTime;
                computer.LastStatus = SummarizeHealth(health);
                _activity.Info(computer.Name, $"Health: {computer.LastStatus}");
            }
        }
        catch (OperationCanceledException) when (healthPerHost.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Per-host timeout (not a user Stop): leave IsOnline as the ping result and let
            // the combined pass proceed to the vitals half — a box with hung SCCM WMI may
            // still answer OS vitals (which has its own 120s cap).
            computer.IsOnline = pingOnline;
            computer.LastError = $"Health check timed out after {HealthPerHostTimeoutSeconds}s";
            computer.LastStatus = "Health timed out";
            _activity.Warn(computer.Name, computer.LastError);
        }
        catch (OperationCanceledException)
        {
            computer.IsOnline = false;
            computer.LastStatus = "Cancelled";
            throw;
        }
        catch (SccmQueryException ex)
        {
            // WinRM reached the box but it isn't a ConfigMgr client (or the query was
            // denied) — it's still up.
            computer.IsOnline = true;
            computer.WasConfirmedOnline = true; // WinRM answered — genuinely managed, not just pingable
            computer.LastStatus = "Online · no ConfigMgr client";
            computer.LastError = ex.Message;
            _activity.Warn(computer.Name, $"No ConfigMgr client — {ex.Message}");
        }
        catch (Exception ex) when (ex.IsWinRmUnavailable())
        {
            // WinRM is broken on this box (Kerberos/SPN or service down). The ConfigMgr health read can't
            // run over WinRM here — keep the ping reachability and show a plain message instead of raw SSPI
            // text. (Vitals still reads over DCOM; the detail Connection callout explains the specifics.)
            computer.IsOnline = pingOnline;
            computer.LastStatus = pingOnline ? "Online · WinRM unavailable" : "Offline";
            (string rowError, string logLine) = WinRmDeadEnd.Describe("the health check", "Health check", ex);
            computer.LastError = rowError;
            _activity.Warn(computer.Name, logLine);
        }
        catch (Exception ex)
        {
            // Couldn't reach it over WinRM — fall back to the ping result.
            computer.IsOnline = pingOnline;
            computer.LastStatus = pingOnline ? "Online · health unavailable" : "Offline";
            computer.LastError = ex.Message;
            _activity.Warn(computer.Name, $"Check failed — {ex.Message}");
        }

        return true; // reachable by ping or ambient DCOM — the caller runs the vitals half
    }

    /// <summary>Standalone vitals triage per-row work (right-click ▸ Triage): reads vitals under one
    /// shared-throttle slot. The combined Check Vitals calls <see cref="CheckVitalsCoreAsync"/> directly
    /// so it can hold a single slot across both health and vitals.</summary>
    private async Task CheckVitalsRowAsync(Computer computer, CancellationToken token)
    {
        computer.LastStatus = "Checking…"; // immediate pending state before queueing, so a waiting row never looks idle
        await _remoteSweepThrottle.Active.WaitAsync(token);
        try
        {
            await CheckVitalsCoreAsync(computer, token);
        }
        finally
        {
            _remoteSweepThrottle.Active.Release();
        }
    }

    // Reads deep OS vitals for one row and scores it — the un-throttled core: the CALLER owns the shared
    // _remoteSweepThrottle slot. Mirrors CheckRowCoreAsync's clear→pull→catch-ladder shape; stays on the UI
    // context (no ConfigureAwait(false)) so the row-property writes that drive the grid are marshalled
    // correctly. A per-host timeout stops a hung box stalling it.
    private async Task CheckVitalsCoreAsync(Computer computer, CancellationToken token)
    {
        ResetVitals(computer);
        computer.LastStatus = "Reading vitals…";

        using var perHost = SweepPrimitives.PerHostBudget(token, TimeSpan.FromSeconds(VitalsPerHostTimeoutSeconds));
        try
        {
            MachineVitals v = await _vitals.GetVitalsAsync(computer.Name, CurrentPsCredential(), perHost.Token);
            ApplyVitals(computer, v);
        }
        catch (OperationCanceledException) when (perHost.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Per-host timeout (not a user Stop): mark it unknown and let the rest of the sweep run.
            computer.LastError = $"Vitals read timed out after {VitalsPerHostTimeoutSeconds}s";
            computer.LastStatus = "Vitals timed out";
            computer.VitalityScore = null;
            computer.VitalityBand = VitalityBand.Unknown;
            _activity.Warn(computer.Name, computer.LastError);
        }
        catch (OperationCanceledException)
        {
            computer.LastStatus = "Cancelled";
            throw;
        }
        catch (VitalsProbeException ex)
        {
            // Reached (or tried) the box but couldn't read it — score Offline if ping says down,
            // else Unknown. Surface the reason; never an empty catch.
            computer.VitalityScore = null;
            computer.VitalityBand = computer.IsOnline == false ? VitalityBand.Offline : VitalityBand.Unknown;
            computer.VitalityReasons = [ex.Message];
            computer.LastError = ex.Message;
            computer.LastStatus = "Vitals unavailable";
            _activity.Warn(computer.Name, $"Vitals unavailable — {ex.Message}");
        }
        catch (Exception ex)
        {
            computer.VitalityScore = null;
            computer.VitalityBand = VitalityBand.Unknown;
            computer.LastError = ex.Message;
            computer.LastStatus = "Vitals failed";
            _activity.Warn(computer.Name, $"Vitals failed — {ex.Message}");
        }
    }

    /// <summary>Clears a row's vitals before a (re-)read so a failure can't leave stale numbers showing.</summary>
    private static void ResetVitals(Computer computer)
    {
        computer.LastError = null;
        computer.SystemDriveFreePercent = null;
        computer.MemoryUsedPercent = null;
        computer.CpuLoadPercent = null;
        computer.StoppedAutoServiceCount = null;
        computer.Vitals = null;
        computer.VitalityReasons = [];
    }

    /// <summary>Copies a vitals snapshot onto the row and runs the scorer (the one source of truth).</summary>
    private void ApplyVitals(Computer computer, MachineVitals v)
    {
        // Mark the row reached/managed ONLY when the snapshot actually carried data. A blank flagged
        // snapshot (WinRM rejected Kerberos AND the DCOM fallback also failed → IsEmpty) is a FAILED read,
        // not a reach — marking it online/managed off an empty read wrongly re-triggers the monitor's
        // "Offline since… waiting" message on a genuinely-offline box. A partial DCOM read (some data) still
        // counts as a reach. The rest of this method runs regardless, so a Kerberos-broken box still
        // surfaces its degraded state (WinRmDegraded/caption below).
        if (v.IsGenuineReach)
        {
            computer.IsOnline = true; // it answered the remoting pull
            computer.WasConfirmedOnline = true; // genuinely reached over remoting, not just pingable
        }

        computer.SystemDriveFreePercent = v.SystemDriveFreePercent;
        computer.MemoryUsedPercent = v.MemoryUsedPercent;
        computer.CpuLoadPercent = v.CpuLoadPercent;
        computer.StoppedAutoServiceCount = v.StoppedAutoServiceCount;
        // Promote the logged-on signal too (the grid's "Users Online" column), guarded so a partial
        // DCOM-fallback read that couldn't see it doesn't blank a value a health check confirmed.
        if (v.UserLoggedOn is { } user)
        {
            computer.UserLoggedOn = user;
        }

        if (v.LastBootTime is { } boot)
        {
            computer.LastBootTime = boot;
        }

        if (v.RebootPending is { } pending)
        {
            computer.RebootRequired = pending;
            BumpRebootGeneration(computer.Name);
        }

        // OS comes free with the vitals CIM pull — set it now so Details/grid don't lazy-load it later.
        if (!string.IsNullOrWhiteSpace(v.OperatingSystem))
        {
            computer.OperatingSystem = v.OperatingSystem;
        }

        // Classify the OS build (e.g. 14393 = Server 2016) so the 2016 panel self-populates and "Install
        // all" auto-routes. Only update when this read actually carried an OS — a partial read must never
        // clear a build we already confirmed (an unread box stays unclassified, never mis-routed).
        if (LcuRouting.ParseBuild(v.OperatingSystem) is { } osBuild)
        {
            computer.OsBuild = osBuild;
        }

        computer.Vitals = v;
        computer.VitalsCheckedAt = DateTime.Now;

        VitalityResult r = VitalityScorer.Score(v, computer.IsOnline);
        computer.VitalityScore = r.Score;
        computer.VitalityBand = r.Band;
        computer.VitalityReasons = r.Reasons;
        computer.VitalityNeedsAttention = r.NeedsAttention;

        // Connection callout (Machine Details): when WinRM was unusable and we fell back to SMB/DCOM,
        // surface WHAT failed + how to fix. Cleared when WinRM is healthy so the callout hides.
        computer.WinRmStateCaption = WinRmHealthGuidance.Caption(v.WinRmHealth);
        computer.WinRmFix = WinRmHealthGuidance.FixBullets(v.WinRmHealth);
        computer.WinRmFailureDetail = v.WinRmFailureDetail;
        computer.WinRmDegraded = computer.WinRmStateCaption is not null;

        computer.LastStatus = r.Score is { } s
            ? $"Vitality {s} ({r.Band})"
            : r.Band.ToString();
        _activity.Info(computer.Name,
            $"Vitals: {r.Band}{(r.Score is { } sc ? $" {sc}" : string.Empty)}"
            + (r.Reasons.Count > 0 ? " — " + string.Join(", ", r.Reasons) : string.Empty));
    }

    /// <summary>Removes the currently-selected rows from the grid (Delete key / menu).</summary>
    public void RemoveSelected()
    {
        var removed = SelectedComputers.ToList();
        foreach (Computer computer in removed)
        {
            Computers.Remove(computer);
            ForgetHostState(computer.Name);
        }

        SelectedComputers.Clear();

        if (FocusedComputer is { } focused && !Computers.Contains(focused))
        {
            FocusedComputer = null;
        }

        if (removed.Count > 0)
        {
            _activity.Info(null, $"Removed {removed.Count} machine(s) from this tab.");
        }

        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedComputerCount));
        OnPropertyChanged(nameof(ScanButtonLabel));
        OnPropertyChanged(nameof(InstallButtonLabel));
        OnPropertyChanged(nameof(CuTargetSummary));
    }

    /// <summary>Drops a removed machine's per-host monitor state so stale name-keyed entries don't
    /// linger for the tab's lifetime (and can't prematurely clear a re-added machine's columns).</summary>
    private void ForgetHostState(string name)
    {
        _degradedHosts.TryRemove(name, out _);
        _rebootRecheckBudget.TryRemove(name, out _);
        _scheduledTasks.Remove(name);
        _winRmRebootProbeUnsupported.TryRemove(name, out _);
        _lastRebootProbeAt.TryRemove(name, out _);
        _consecutiveProbeFailures.TryRemove(name, out _);
    }

    /// <summary>Mirrors the grid's selection into <see cref="SelectedComputers"/> (called from code-behind).</summary>
    public void SetSelection(IEnumerable<Computer> selected)
    {
        SelectedComputers.Clear();
        foreach (Computer computer in selected)
        {
            SelectedComputers.Add(computer);
        }

        // Toolbar Scan/Install labels reflect the current target (selected count, or "all").
        OnPropertyChanged(nameof(ScanButtonLabel));
        OnPropertyChanged(nameof(InstallButtonLabel));
        OnPropertyChanged(nameof(CuTargetSummary));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedComputerCount));
        OnPropertyChanged(nameof(CanActOnSelection));
    }
}
