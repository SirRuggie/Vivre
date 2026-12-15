using System.Globalization;
using System.Management.Automation;
using System.Text.Json;
using Vivre.Core.Credentials;
using Vivre.Core.Logging;
using Vivre.Core.PowerShell;

namespace Vivre.Core.Updates;

/// <summary>
/// The Windows Update Agent (WUA) lane: the engine behind <see cref="PatchService"/>.
///
/// <para><b>Scan</b> runs a search script over WinRM (read-only) and returns the
/// applicable-update list for the chosen <see cref="UpdateSource"/>.</para>
///
/// <para><b>Install</b> can't run inside a WinRM network-logon session (WUA returns
/// <c>WU_E_NO_INTERACTIVE_USER</c>), so the lane writes a worker script to
/// <c>C:\Windows\Temp</c> on the target and runs it from a <b>one-time SYSTEM
/// scheduled task</b>. The worker does search → download → install locally as SYSTEM
/// and writes a progress JSON after each state change; the controller polls that JSON
/// over WinRM, then deletes the task + files. Registering/starting the task is WinRM-first
/// with a <b>DCOM <c>Win32_Process.Create</c> fallback</b> (the same channel
/// <c>WinRmEnabler</c> uses). Polling/cleanup require WinRM.</para>
/// </summary>
public sealed class WuaUpdateLane
{
    private readonly IPowerShellHost _powerShell;
    private readonly TimeSpan _watchdogPollInterval;
    private readonly Func<byte[]> _agentBytes;
    private readonly ISmbAgentLane _smb;

    // MEASUREMENT ONLY (Trace is file-only — never the UI activity panel). A successful SMB-lane scan
    // used to be indistinguishable in the log from a successful WinRM scan, so how often the scan path
    // actually leaves WinRM — and how often that reaches remote service creation — was unknowable after
    // the fact. Kept as a field purely so the two scan fall-throughs below can say so; it changes no
    // decision and gates nothing.
    private readonly IActivityLog? _activity;

    /// <param name="powerShell">The remoting host all transport goes through.</param>
    /// <param name="watchdogPollInterval">How often the liveness watchdog wakes to check for total
    /// silence. Defaults to 15s; overridden only by tests so the watchdog can be exercised without a
    /// real-time wait.</param>
    /// <param name="agentBytesProvider">Supplies the compiled agent EXE bytes to drop on the target.
    /// Defaults to reading <c>Vivre.UpdateAgent.exe</c> from the app directory; overridden only by
    /// tests (which have no bundled agent) so the install/uninstall streaming path can be tested.</param>
    /// <param name="smbLane">The SMB + SCM fallback lane used when a host rejects WinRM/Kerberos
    /// (0x80090322). Defaults to a real <see cref="SmbAgentLane"/> over the same agent bytes; overridden
    /// by tests to assert the lane selection delegates on the typed Kerberos exception.</param>
    /// <param name="activityLog">Optional sink forwarded to the default <see cref="SmbAgentLane"/> so a
    /// failed best-effort helper-service teardown is logged rather than swallowed. Null in tests.</param>
    public WuaUpdateLane(
        IPowerShellHost powerShell,
        TimeSpan? watchdogPollInterval = null,
        Func<byte[]>? agentBytesProvider = null,
        ISmbAgentLane? smbLane = null,
        IActivityLog? activityLog = null)
    {
        _powerShell = powerShell;
        _watchdogPollInterval = watchdogPollInterval ?? TimeSpan.FromSeconds(15);
        _agentBytes = agentBytesProvider ?? ReadAgentBytes;
        _smb = smbLane ?? new SmbAgentLane(_agentBytes, activityLog: activityLog);
        _activity = activityLog;
    }

    /// <summary>The SMB/DCOM lane this WUA lane uses, exposed so the sibling 2016 full-package lane
    /// (<see cref="FullPackageLcuLane"/>, owned by <see cref="PatchService"/>) rides the exact same
    /// transport + agent bytes rather than standing up a second one.</summary>
    internal ISmbAgentLane Smb => _smb;

    // --- scan -------------------------------------------------------------

    public async Task<HostPatchStatus> ScanAsync(
        string host,
        PatchOptions options,
        ConnectionCredential? credential,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentNullException.ThrowIfNull(options);

        string script = BuildScanScript(options.Source, options.IncludeDrivers, options.Scope);

        PSExecutionResult result;
        try
        {
            result = await RunScriptAsync(host, script, credential, cancellationToken).ConfigureAwait(false);
        }
        catch (KerberosWrongPrincipalException)
        {
            // WinRM rejects Kerberos on this host — scan over the SMB + SCM agent lane instead. Same
            // result shape; the degradation is surfaced only through Vitals, never on this result.
            _activity?.Trace(host, "scan lane: WinRM rejected Kerberos — SMB/SCM fallback ALWAYS PERMITTED here (never gated by AllowSmbScanFallback); falling back to the agent lane");
            HostPatchStatus viaSmbKerberos = await _smb.ScanAsync(host, options, cancellationToken).ConfigureAwait(false);
            _activity?.Trace(host, $"scan lane: SMB/SCM agent scan returned {viaSmbKerberos.Phase} (lane entered; a Vivre_WUA_* service is created only once the agent drop succeeds)");
            return viaSmbKerberos;
        }
        catch (RemoteSessionLostException)
        {
            // WinRM is down for a NON-Kerberos reason (service stopped/misconfigured, the box unreachable
            // over WinRM, or the session dropped mid-scan). A scan is READ-ONLY, so it is always safe to
            // retry over the SMB + SCM agent on any session loss — there is no install to double-apply.
            // Per-attempt only: unlike the stable Kerberos condition (which RoutingPowerShellHost caches as
            // SmbDcom), a generic WinRM drop is often transient and is deliberately NOT cached, so the host
            // returns to the fast WinRM path automatically once WinRM recovers (mirrors VitalsProbe).
            //
            // ONE EXCEPTION, and it is a CALLER decision, never a guess made here: a caller that knows WinRM
            // is merely still starting — the post-reboot rescan, which fires the instant TCP 445 answers —
            // sets AllowSmbScanFallback=false on its NON-FINAL attempts so it doesn't drop an agent EXE and
            // create a remote service on a healthy box for a result it will retry anyway. Branching INSIDE the
            // catch rather than adding a `when` filter is deliberate: a filter would let
            // RemoteSessionLostException escape ScanAsync to its callers for the first time and silently change
            // this method's exception contract. Default is TRUE, so a caller that forgets keeps the fallback.
            if (!options.AllowSmbScanFallback)
            {
                _activity?.Trace(host, "scan lane: WinRM session lost (NOT Kerberos) — SMB/SCM fallback SUPPRESSED by caller (no agent drop, no service created); surfacing the reach failure instead");
                return HostPatchStatus.Failed(
                    "Can't reach over WinRM yet — not retried over SMB on this attempt.");
            }

            _activity?.Trace(host, "scan lane: WinRM session lost (NOT Kerberos) — SMB/SCM fallback PERMITTED; falling back to the agent lane");
            HostPatchStatus viaSmb = await _smb.ScanAsync(host, options, cancellationToken).ConfigureAwait(false);
            _activity?.Trace(host, $"scan lane: SMB/SCM agent scan returned {viaSmb.Phase} (lane entered; a Vivre_WUA_* service is created only once the agent drop succeeds)");
            return viaSmb.Phase == PatchPhase.Error
                ? HostPatchStatus.Failed(
                    $"Can't reach over WinRM or SMB — not manageable right now ({viaSmb.Message}).")
                : viaSmb;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && TransientWuaError.TransientToken(ex) is not null)
        {
            // The FIRST face of the transient failure as it really arrives over WinRM: the scan script runs
            // with $ErrorActionPreference='Stop', so a Search() that hits the SLS timeout (0x80072EE2) is a
            // terminating error and surfaces here as a THROWN RuntimeException, not a returned status. Left
            // to escape, it bypassed TransientRetryRunner (which only inspects returned statuses) and landed
            // in the VM's generic "Scan failed" catch with no retry. Return it as a transient status instead
            // so the lane-level retry runs. Terminal (non-transient) throws keep their existing contract.
            string token = TransientWuaError.TransientToken(ex)!;
            string detail = TransientWuaError.IsTransient(ex.Message) ? ex.Message : $"{ex.Message} ({token})";
            return HostPatchStatus.Failed($"Scan failed: {detail}");
        }

        if (result.HadErrors && result.Output.Count == 0)
        {
            string detail = result.Errors.Count > 0 ? result.Errors[0] : "scan returned no data";
            return HostPatchStatus.Failed($"Scan failed: {detail}");
        }

        // The SECOND face of the transient failure: the search returned WITHOUT throwing (no PS error)
        // but its ResultCode is not orcSucceeded — SucceededWithErrors / Failed / Aborted. Its update list
        // is then INCOMPLETE, so it must NEVER render as "up to date" (the BatchPatch fake-green). Surface
        // it as a transient reach failure (anchored on 0x80240438) so the lane-level retry re-runs it and,
        // if it persists, it resolves to the honest "couldn't reach WU" state — never zero-applicable.
        if (TryGetSearchResultCode(result.Output, out int searchResultCode)
            && SearchDidNotCleanlySucceed(searchResultCode))
        {
            return HostPatchStatus.Failed(BuildSearchIncompleteMessage(searchResultCode));
        }

        IReadOnlyList<SoftwareUpdate> updates = ParseScan(result.Output);
        updates = ApplyExclude(updates, options.ExcludeNameContains);

        string message = options.Scope == UpdateScope.Installed
            ? (updates.Count == 0 ? "No installed updates" : $"{updates.Count} installed update{(updates.Count == 1 ? "" : "s")}")
            : (updates.Count == 0 ? "Up to date" : $"{updates.Count} update{(updates.Count == 1 ? "" : "s")} available");

        return new HostPatchStatus(PatchPhase.Available, message, AvailableCount: updates.Count)
        {
            Updates = updates,
        };
    }

    // --- install ----------------------------------------------------------

    public Task<HostPatchStatus> InstallAsync(
        string host,
        PatchOptions options,
        ConnectionCredential? credential,
        IProgress<HostPatchStatus> progress,
        CancellationToken cancellationToken) =>
        RunWorkerTaskAsync(host, options, credential, progress, "Install", "Starting update task…", cancellationToken);

    public Task<HostPatchStatus> UninstallAsync(
        string host,
        PatchOptions options,
        ConnectionCredential? credential,
        IProgress<HostPatchStatus> progress,
        CancellationToken cancellationToken) =>
        RunWorkerTaskAsync(host, options, credential, progress, "Uninstall", "Starting uninstall task…", cancellationToken);

    /// <summary>
    /// Shared implementation for install + uninstall. One persistent PSSession from start to
    /// finish: the bootstrap script registers + starts the SYSTEM task on the target, then
    /// tails the worker's append-only progress log, emitting each new JSON line via
    /// <c>Write-Output</c>. We receive those lines live via
    /// <see cref="PSDataCollection{T}.DataAdded"/>, parse them into <see cref="HostPatchStatus"/>,
    /// and forward to <paramref name="progress"/> as they arrive. Cancellation stops the
    /// pipeline; the server-side <c>finally</c> in the bootstrap unregisters the task and
    /// removes the temp files no matter how we leave.
    /// </summary>
    private async Task<HostPatchStatus> RunWorkerTaskAsync(
        string host,
        PatchOptions options,
        ConnectionCredential? credential,
        IProgress<HostPatchStatus> progress,
        string mode,
        string startingMessage,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(progress);

        string runId = Guid.NewGuid().ToString("N");
        string taskName = $"Vivre_WUA_{runId}";
        string exePath = $@"{AgentDropDir}\{taskName}.exe";
        string configPath = $@"{AgentDropDir}\{taskName}_config.json";
        string progressPath = $@"{AgentDropDir}\{taskName}_progress.json";

        progress.Report(new HostPatchStatus(PatchPhase.Scanning, startingMessage));

        // The worker is now the compiled Vivre.UpdateAgent.exe (real WUA progress callbacks),
        // not a generated PowerShell script. Ship it + its config to the target as base64 so the
        // bootstrap can drop both with no here-string quoting concerns; the SYSTEM task runs the
        // EXE and it writes the same progress JSONL the streaming controller below tails.
        byte[] agentBytes = _agentBytes();
        string base64Exe = Convert.ToBase64String(agentBytes);
        // The bootstrap verifies the dropped EXE against this hash before launching it as SYSTEM, so a
        // tampered/replaced binary in the (world-writable) temp dir is caught instead of executed.
        string agentSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(agentBytes));
        string base64Config = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes(BuildAgentConfigJson(options, progressPath, mode)));
        string bootstrap = BuildBootstrapScript(taskName, exePath, configPath, progressPath, base64Exe, base64Config, agentSha256, options);

        HostPatchStatus last = new(PatchPhase.Scanning, startingMessage);
        bool progressSeen = false;

        // Liveness watchdog. The server-side controller heartbeats every ~15s while the session is
        // alive (even during a slow download/install), so total silence — no progress AND no
        // heartbeat — for NoResponseTimeout means the session is dead/hung (e.g. a silently-dropped
        // connection the SDK never threw on). We cancel + report that, while a genuinely slow update
        // keeps heartbeating and is never flagged. lastLineTicks is bumped on EVERY received line.
        long[] lastLineTicks = [DateTime.UtcNow.Ticks];
        bool watchdogStale = false;
        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task watchdog = Task.Run(async () =>
        {
            try
            {
                while (!watchdogCts.IsCancellationRequested)
                {
                    await Task.Delay(_watchdogPollInterval, watchdogCts.Token).ConfigureAwait(false);
                    long idle = DateTime.UtcNow.Ticks - System.Threading.Interlocked.Read(ref lastLineTicks[0]);
                    if (idle > options.NoResponseTimeout.Ticks)
                    {
                        watchdogStale = true;
                        watchdogCts.Cancel(); // stops the streaming pipeline → surfaces as OperationCanceled
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal: the op finished (or was cancelled) and we cancelled the watchdog.
            }
        });

        try
        {
            PSExecutionResult result = await RunStreamingAsync(
                host,
                bootstrap,
                credential,
                onOutput: psObj =>
                {
                    string raw = psObj?.BaseObject?.ToString() ?? psObj?.ToString() ?? string.Empty;
                    if (raw.Length == 0)
                    {
                        return;
                    }

                    // Any line — progress OR heartbeat — proves the session is alive; reset the watchdog.
                    System.Threading.Interlocked.Exchange(ref lastLineTicks[0], DateTime.UtcNow.Ticks);

                    // Heartbeat lines keep the channel visibly alive during long sync-mode
                    // downloads but must NOT change the UI phase (Heartbeat would otherwise
                    // map to Scanning via MapPhase's unknown-phase fallback, regressing the
                    // UI from "Installing 1 of 5 — 50%" back to "Searching…").
                    if (raw.Contains("\"phase\":\"Heartbeat\"", StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (TryParseProgress(raw, out HostPatchStatus parsed))
                    {
                        last = parsed;
                        progressSeen = true;
                        progress.Report(parsed);
                    }
                },
                watchdogCts.Token).ConfigureAwait(false);

            if (!progressSeen)
            {
                // Bootstrap returned without emitting any progress — usually Register-ScheduledTask
                // or Start-ScheduledTask threw before the streaming loop got going. Surface the
                // captured PS error so the user sees the real cause instead of a silent zero.
                string detail = result.Errors.Count > 0
                    ? result.Errors[0]
                    : "Worker task did not emit any progress.";
                var failed = HostPatchStatus.Failed(detail);
                progress.Report(failed);
                return failed;
            }

            if (!IsTerminal(last.Phase))
            {
                // The stream ended cleanly but the last relayed status was still mid-run — the
                // progress log vanished under the watcher (third-party deletion) or the agent's
                // final line was dropped. The outcome is unknown; never present a mid-run phase
                // as the final result.
                var unknown = HostPatchStatus.Failed(
                    "The update stream ended without a final result - the agent outcome is unknown. Re-scan to confirm what was installed.");
                progress.Report(unknown);
                return unknown;
            }

            return options.RunBehavior == RunBehavior.ScheduleAt && last.Phase == PatchPhase.Done
                ? last with { ScheduledTaskName = taskName } : last;
        }
        catch (KerberosWrongPrincipalException)
        {
            // WinRM rejects Kerberos on this host (often a cached fast-fail before anything was dropped).
            // Run the operation over the SMB + SCM agent lane instead — same result shape; the Kerberos
            // degradation surfaces only through Vitals, never on this operation result. Stop the WinRM
            // watchdog first so it can't trip during the (potentially long) SMB run.
            watchdogCts.Cancel();
            return string.Equals(mode, "Uninstall", StringComparison.OrdinalIgnoreCase)
                ? await _smb.UninstallAsync(host, options, progress, cancellationToken).ConfigureAwait(false)
                : await _smb.InstallAsync(host, options, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (watchdogStale && !cancellationToken.IsCancellationRequested)
        {
            // Total silence proves loss of monitoring, not which endpoint stalled or the install outcome.
            var stale = HostPatchStatus.Failed(
                $"No response received from {host} for {options.NoResponseTimeout.TotalSeconds:N0}s — progress monitoring timed out. Update outcome is unknown; the controller, network, or target may be busy. Check status before retrying.");
            progress.Report(stale);
            await SafetyCleanupAsync(host, taskName, exePath, configPath, progressPath, credential).ConfigureAwait(false);
            return stale;
        }
        catch (OperationCanceledException)
        {
            // ScheduleAt: the task was registered and confirmed (progressSeen) before the cancel
            // arrived. SafetyCleanupAsync would run Unregister-ScheduledTask, silently destroying
            // the schedule the user just set up. Skip cleanup and surface the task-left-in-place
            // status so the user sees a clear outcome rather than a silent delete.
            if (options.RunBehavior == RunBehavior.ScheduleAt && progressSeen)
            {
                var preserved = new HostPatchStatus(PatchPhase.Done,
                    $"Scheduled task registered on {host} — cancelled after confirmation; the scheduled task was left in place.") { ScheduledTaskName = taskName };
                progress.Report(preserved);
                return preserved;
            }

            progress.Report(new HostPatchStatus(PatchPhase.Idle, "Cancelled"));
            // Server-side finally usually handles cleanup, but if the pipeline was torn down
            // before that block ran we still want to reap the task + temp files.
            await SafetyCleanupAsync(host, taskName, exePath, configPath, progressPath, credential).ConfigureAwait(false);
            throw;
        }
        catch (RemoteShellInitException ex)
        {
            // The target's WinRM/PSRP shell init is failing — usually a transient WinRM hiccup (a busy
            // box / too many open shells), not necessarily a pending reboot. The exception's own message
            // says so calmly without prescribing a reboot; surface it as-is.
            var failed = HostPatchStatus.Failed(ex.Message);
            progress.Report(failed);
            await SafetyCleanupAsync(host, taskName, exePath, configPath, progressPath, credential).ConfigureAwait(false);
            return failed;
        }
        catch (RemoteSessionLostException ex) when (ex.AtConnect && !progressSeen && options.RunBehavior != RunBehavior.ScheduleAt)
        {
            // CONNECT-TIME WinRM failure on an immediate install/uninstall: the WinRM/PSRP runspace never
            // opened (ex.AtConnect), so the SYSTEM task was never dropped, registered, or started on the
            // box — nothing is in flight. This is the ONLY session-loss it is safe to retry over the SMB +
            // SCM agent for a state-changing op; a mid-run drop (ex.AtConnect == false) falls through to the
            // no-fallback catch below, because re-running could double-apply / collide servicing
            // transactions. !progressSeen is belt-and-suspenders (AtConnect already implies it). Per-attempt
            // only: we do NOT cache the host as SmbDcom (a generic WinRM drop is often transient; only the
            // stable Kerberos condition is cached, by RoutingPowerShellHost), so the box returns to the fast
            // WinRM path once WinRM recovers. Stop the watchdog first so it can't trip during the SMB run.
            watchdogCts.Cancel();
            HostPatchStatus viaSmb = string.Equals(mode, "Uninstall", StringComparison.OrdinalIgnoreCase)
                ? await _smb.UninstallAsync(host, options, progress, cancellationToken).ConfigureAwait(false)
                : await _smb.InstallAsync(host, options, progress, cancellationToken).ConfigureAwait(false);
            if (viaSmb.Phase == PatchPhase.Error)
            {
                // WinRM is down AND the SMB agent fallback failed (e.g. 445 blocked / box offline) —
                // name the dual-transport failure rather than a bare SMB IO string.
                var both = HostPatchStatus.Failed(
                    $"Can't reach over WinRM or SMB — not manageable right now ({viaSmb.Message}).");
                progress.Report(both);
                return both;
            }

            return viaSmb;
        }
        catch (RemoteSessionLostException ex) when (ex.AtConnect && options.RunBehavior == RunBehavior.ScheduleAt)
        {
            // CONNECT-TIME failure on a SCHEDULED install: nothing was registered (the runspace never
            // opened), and the SMB agent lane can't schedule (it runs immediately) — so we must NOT fall
            // back and silently lose the schedule (or turn it into an immediate run). Surface a clear
            // message; no cleanup needed (nothing was created on the box).
            var notScheduled = HostPatchStatus.Failed(
                $"Couldn't reach {host} over WinRM to set up the scheduled update, and scheduling isn't available over the SMB agent fallback. Bring WinRM back to schedule it, or run the update now.");
            progress.Report(notScheduled);
            return notScheduled;
        }
        catch (RemoteSessionLostException)
        {
            // A MID-RUN session drop (ex.AtConnect == false): the install task may already be running on
            // the box, so re-running it over the SMB agent could double-apply / collide servicing
            // transactions — do NOT fall back. (Also defensively covers the impossible AtConnect-but-
            // progress-seen case.) Don't leak the raw "The pipeline has been stopped." SDK string.
            var lost = HostPatchStatus.Failed(
                $"Lost connection to {host} — the remote session ended; the target may have rebooted or WinRM is unhealthy. Re-scan once it's back.");
            progress.Report(lost);
            await SafetyCleanupAsync(host, taskName, exePath, configPath, progressPath, credential).ConfigureAwait(false);
            return lost;
        }
        catch (Exception ex)
        {
            // Defense-in-depth: name the host so even an untranslated failure never shows a bare,
            // context-free SDK sentence in the update-message column.
            var failed = HostPatchStatus.Failed($"Update failed on {host}: {ex.Message}");
            progress.Report(failed);
            await SafetyCleanupAsync(host, taskName, exePath, configPath, progressPath, credential).ConfigureAwait(false);
            return failed;
        }
        finally
        {
            // Stop + observe the watchdog however we left the try (success, cancel, or fault).
            watchdogCts.Cancel();
            try
            {
                await watchdog.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected — cancelling the watchdog's Task.Delay.
            }
        }
    }

    // --- target transport -------------------------------------------------

    /// <summary>Runs a script on the target (local or WinRM), mirroring <c>ConfigMgrClient</c>'s dispatch.</summary>
    private Task<PSExecutionResult> RunScriptAsync(
        string host,
        string script,
        ConnectionCredential? credential,
        CancellationToken cancellationToken) =>
        IsLocal(host)
            ? _powerShell.RunLocalAsync(script, cancellationToken)
            : _powerShell.RunRemoteAsync(host, script, credential?.ToPowerShellCredential(), cancellationToken: cancellationToken);

    /// <summary>
    /// Streaming variant of <see cref="RunScriptAsync"/>: each output object reaches
    /// <paramref name="onOutput"/> the moment the script writes it, not at end-of-script.
    /// Local and remote hosts both stream through their runspace output collection so the
    /// liveness watchdog observes agent progress before the controller finishes.
    /// </summary>
    private async Task<PSExecutionResult> RunStreamingAsync(
        string host,
        string script,
        ConnectionCredential? credential,
        Action<PSObject> onOutput,
        CancellationToken cancellationToken)
    {
        if (IsLocal(host))
        {
            return await RunLocalControllerAsync(script, onOutput, cancellationToken).ConfigureAwait(false);
        }

        return await _powerShell.RunRemoteStreamingAsync(
            host,
            script,
            onOutput,
            credential?.ToPowerShellCredential(),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private Task<PSExecutionResult> RunLocalControllerAsync(
        string script,
        Action<PSObject> onOutput,
        CancellationToken cancellationToken)
    {
        if (_powerShell is not IWuaLocalControllerHost trusted)
        {
            throw new NotSupportedException("The configured PowerShell host does not support the local WUA controller.");
        }

        return trusted.RunWuaControllerAsync(
            WuaControllerScript.FromGenerated(script), onOutput, cancellationToken);
    }

    /// <summary>
    /// Safety net for cleanup when the server-side <c>finally</c> in the bootstrap didn't
    /// get to run (e.g., the WSMan channel was torn down before the worker exited). Best-
    /// effort over a fresh short WinRM call — a leftover task/file is harmless (per-run
    /// name) and a re-scan reflects the true state.
    /// </summary>
    private async Task SafetyCleanupAsync(
        string host,
        string taskName,
        string exePath,
        string configPath,
        string progressPath,
        ConnectionCredential? credential)
    {
        try
        {
            string script = BuildSafetyCleanupScript(taskName, exePath, configPath, progressPath);
            if (IsLocal(host))
            {
                await RunLocalControllerAsync(
                    script, static _ => { }, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await _powerShell.RunRemoteAsync(
                    host,
                    script,
                    credential?.ToPowerShellCredential(),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort.
        }
    }

    // --- search-outcome interpretation (static, unit-tested host-free) ----

    /// <summary>The WUA <c>OperationResultCode.orcSucceeded</c> value — a clean, complete search.</summary>
    public const int OrcSucceeded = 2;

    /// <summary>
    /// True when a search returned WITHOUT throwing yet did not cleanly succeed (anything other than
    /// <see cref="OrcSucceeded"/>: SucceededWithErrors / Failed / Aborted). Its update list is then
    /// INCOMPLETE, so a "0 updates" result must NOT be rendered as "up to date" — it's a reach failure.
    /// </summary>
    public static bool SearchDidNotCleanlySucceed(int resultCode) => resultCode != OrcSucceeded;

    /// <summary>The honest message for a non-clean search: names the result code and anchors on the
    /// transient <c>0x80240438</c> (so the lane-level retry treats it as a reach hiccup, then resolves to
    /// the honest "couldn't reach WU" state if it persists), and never says "up to date".</summary>
    public static string BuildSearchIncompleteMessage(int resultCode) =>
        $"Windows Update search didn't complete cleanly (result code {resultCode}, HRESULT 0x80240438) — the update source wasn't fully reached.";

    /// <summary>Reads the <c>SearchResultCode</c> status row the scan script emits (the WUA
    /// <c>ISearchResult.ResultCode</c>). Returns false when absent (older / synthetic output) so callers
    /// fall back to the prior behaviour rather than mis-flagging a scan.</summary>
    private static bool TryGetSearchResultCode(IReadOnlyList<PSObject> rows, out int resultCode)
    {
        resultCode = 0;
        foreach (PSObject row in rows)
        {
            object? value = row?.Properties["SearchResultCode"]?.Value;
            if (value is null)
            {
                continue;
            }

            try
            {
                resultCode = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    // --- parsing (static, unit-tested host-free) --------------------------

    /// <summary>Turns the scan script's <c>PSCustomObject</c> rows into typed updates.</summary>
    public static IReadOnlyList<SoftwareUpdate> ParseScan(IReadOnlyList<PSObject> rows)
    {
        var list = new List<SoftwareUpdate>(rows.Count);
        foreach (PSObject row in rows)
        {
            // Defensive: a null row or a row that throws while we read its properties shouldn't
            // dynamite the whole parse — just skip it. Pairs with the per-iteration try/catch on
            // the PowerShell side.
            if (row is null)
            {
                continue;
            }

            try
            {
                string? title = Str(row, "Title");
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                list.Add(new SoftwareUpdate(
                    Title: title!,
                    ArticleId: Str(row, "KB"),
                    IsDownloaded: Bool(row, "IsDownloaded"),
                    MinDownloadSizeBytes: Long(row, "MinSizeBytes"),
                    MaxDownloadSizeBytes: Long(row, "MaxSizeBytes"),
                    IsUninstallable: BoolOr(row, "IsUninstallable", fallback: true),
                    InstalledAt: DateTimeOrNull(row, "InstalledAt")));
            }
            catch
            {
                // Skip rows that can't be parsed.
            }
        }

        return list;
    }

    /// <summary>Drops updates whose title contains any exclude substring (case-insensitive).</summary>
    public static IReadOnlyList<SoftwareUpdate> ApplyExclude(
        IReadOnlyList<SoftwareUpdate> updates,
        IReadOnlyList<string> excludeNameContains)
    {
        if (excludeNameContains is null || excludeNameContains.Count == 0)
        {
            return updates;
        }

        string[] terms = [.. excludeNameContains
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())];

        if (terms.Length == 0)
        {
            return updates;
        }

        return [.. updates.Where(u =>
            !terms.Any(t => u.Title.Contains(t, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>Parses one progress-JSON line into a status. Returns false for non-JSON markers.</summary>
    public static bool TryParseProgress(string raw, out HostPatchStatus status)
    {
        status = new HostPatchStatus(PatchPhase.Scanning, "Working…");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        // The task host (Windows PowerShell 5.1) prefixes a UTF-8 BOM and appends a
        // newline — isolate the JSON object by its outer braces (also rejects markers).
        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return false;
        }

        string json = raw[start..(end + 1)];

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            PatchPhase phase = MapPhase(GetString(root, "phase"));
            string message = GetString(root, "message") ?? phase.ToString();
            int? percent = GetInt(root, "percent");
            int available = GetInt(root, "available") ?? 0;
            int installed = GetInt(root, "installed") ?? 0;
            int failed = GetInt(root, "failed") ?? 0;
            bool rebootPending = GetBool(root, "rebootPending");

            // Component-cleanup facts only appear on the agent's access-denied (locked-files) terminal line;
            // absent everywhere else, so CleanupFacts stays null for every other status.
            ComponentCleanupFacts? cleanupFacts = GetInt(root, "cleanupExit") is int cleanupExit
                ? new ComponentCleanupFacts(cleanupExit, GetBool(root, "analyzeOk"), GetInt(root, "reclaimable"))
                : null;

            status = new HostPatchStatus(
                Phase: phase,
                Message: message,
                Percent: percent,
                AvailableCount: available,
                InstalledCount: installed,
                FailedCount: failed,
                RebootPending: rebootPending)
            {
                CleanupFacts = cleanupFacts,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static PatchPhase MapPhase(string? phase) => phase?.ToLowerInvariant() switch
    {
        "searching" or "scanning" => PatchPhase.Scanning,
        "staging" => PatchPhase.Staging,
        "cleaning" => PatchPhase.Cleaning,
        "downloading" => PatchPhase.Downloading,
        "installing" => PatchPhase.Installing,
        "uninstalling" => PatchPhase.Uninstalling,
        "pendingreboot" or "rebootrequired" => PatchPhase.PendingReboot,
        // A servicing-busy REFUSAL: the agent didn't start because a reboot is already pending. Terminal,
        // reboot-pending, but NOT a successful stage — distinct from "pendingreboot" so it never reads "staged".
        "deferred" => PatchPhase.Deferred,
        "rebooting" => PatchPhase.Rebooting,
        "done" or "noupdates" or "complete" => PatchPhase.Done,
        "error" => PatchPhase.Error,
        _ => PatchPhase.Scanning,
    };

    /// <summary>Phases that end a run — mirrors the bootstrap tail loop's terminal set and
    /// <c>SmbAgentLane.IsTerminal</c>. Rebooting is deliberately excluded: the agent never emits
    /// it, so a Rebooting last-line can only be a stray, never a final outcome.</summary>
    private static bool IsTerminal(PatchPhase phase) =>
        phase is PatchPhase.Done or PatchPhase.Error or PatchPhase.PendingReboot or PatchPhase.Deferred;

    // --- embedded scripts -------------------------------------------------

    private static string BuildScanScript(UpdateSource source, bool includeDrivers, UpdateScope scope)
    {
        WuaServerSelection sel = WuaServerSelection.For(source);
        // Default off matches the Windows Update UI and BatchPatch; flip via PatchOptions.IncludeDrivers.
        string typeFilter = includeDrivers ? string.Empty : " and Type='Software'";
        // Applicable → "IsInstalled=0" (default), Installed → "IsInstalled=1" (the uninstall flow).
        string installedFilter = scope == UpdateScope.Installed ? "IsInstalled=1" : "IsInstalled=0";
        // For Applicable, removability isn't meaningful — emit $true so the checklist's checkboxes are
        // enabled for install. For Installed, a row is "removable" only if WUA itself reports
        // IsUninstallable=true — the authoritative "Windows says you can remove this" signal. We do NOT
        // mark a row removable merely because a Package_for_KB exists on disk: modern cumulative/
        // servicing-stack updates always have a package present yet are permanent and refuse removal
        // (0x800F0825), so that test over-promised and let the user tick updates that can never come
        // off. Truly-removable updates (standalone/optional) report IsUninstallable=true. (The agent
        // still tries DISM as a runtime fallback for a ticked update whose WUA uninstall fails.)
        string uninstallableExpr = scope == UpdateScope.Installed
            ? "[bool]$u.IsUninstallable"
            : "$true";
        // For Installed scope, build maps from the WUA history so each row carries its install date.
        // Match primarily by UpdateID (Identity GUID); also keep a KB-keyed fallback because WUSA-
        // installed updates sometimes show different UpdateIDs in history than the current Identity.
        string historyBlock = scope == UpdateScope.Installed
            ? """
                $dates = @{}
                $kbDates = @{}
                try {
                    $histCount = $searcher.GetTotalHistoryCount()
                    if ($histCount -gt 0) {
                        $history = $searcher.QueryHistory(0, $histCount)
                        foreach ($h in $history) {
                            if ($h.Operation -ne 1) { continue }
                            if (-not $h.UpdateIdentity) { continue }
                            $id = $h.UpdateIdentity.UpdateID
                            if ($id) {
                                if (-not $dates.ContainsKey($id) -or $dates[$id] -lt $h.Date) {
                                    $dates[$id] = $h.Date
                                }
                            }
                            if ($h.Title -and $h.Title -match 'KB(\d+)') {
                                $kbKey = $matches[1]
                                if (-not $kbDates.ContainsKey($kbKey) -or $kbDates[$kbKey] -lt $h.Date) {
                                    $kbDates[$kbKey] = $h.Date
                                }
                            }
                        }
                    }
                } catch { }
                """
            : "$dates = @{}; $kbDates = @{}";
        // (Removed: the old DISM/Get-WindowsPackage enumeration that built a "$dismKbs" set of
        // KBs with an installed Package_for_KB. Package existence does NOT mean DISM can remove it —
        // permanent SSU/cumulative packages are present yet refuse removal — so it over-promised
        // removability. Removability is now WUA IsUninstallable alone (see uninstallableExpr), which
        // also drops a slow Get-WindowsPackage call from every Installed scan.)
        string dismBlock = string.Empty;
        // Multi-line block (not inline) so the lookup is wrapped in its own try/catch — a single
        // update with a stale Identity COM proxy can otherwise throw NRE and kill the whole scan
        // foreach.
        string installedAtBlock = scope == UpdateScope.Installed
            ? """
                $installedAt = $null
                try {
                    $uid = $null
                    if ($null -ne $u.Identity) { $uid = $u.Identity.UpdateID }
                    if ($uid -and $dates.ContainsKey($uid)) {
                        $installedAt = $dates[$uid]
                    } elseif ($kb -and $kbDates.ContainsKey($kb)) {
                        $installedAt = $kbDates[$kb]
                    }
                } catch { }
                """
            : "$installedAt = $null";

        return $$"""
            $ErrorActionPreference = 'Stop'
            $session  = New-Object -ComObject Microsoft.Update.Session
            $searcher = $session.CreateUpdateSearcher()
            {{SourceSelectionSnippet(sel)}}
            {{historyBlock}}
            {{dismBlock}}
            $result = $searcher.Search("{{installedFilter}} and IsHidden=0{{typeFilter}}")
            # Surface the search OUTCOME first so the controller can tell a CLEAN "up to date" (ResultCode
            # 2 = orcSucceeded, 0 updates) from a search that did NOT cleanly succeed (SucceededWithErrors /
            # Failed / Aborted) — the latter returns an incomplete list and must never read as "up to date".
            # No Title ⇒ ParseScan skips this row; only ScanAsync's result-code check reads it.
            [PSCustomObject]@{ SearchResultCode = [int]$result.ResultCode }
            foreach ($u in $result.Updates) {
                # Wrap the whole iteration so a single weird update (stale COM proxy, missing
                # property, unusual subtype) just gets skipped instead of killing the scan.
                try {
                    $kb = $null
                    if ($u.KBArticleIDs.Count -gt 0) { $kb = $u.KBArticleIDs.Item(0) }
                    # Emit BOTH WUA sizes as RAW BYTES (no MB rounding here). The controller shows MaxDownloadSize
                    # directly for normal updates (Min when Max is 0) and substitutes the Microsoft Update Catalog
                    # size only when Max is implausibly large (the inflated express-CU aggregate).
                    $minBytes = 0
                    $maxBytes = 0
                    try { $minBytes = [int64]$u.MinDownloadSize } catch { }
                    try { $maxBytes = [int64]$u.MaxDownloadSize } catch { }
                    {{installedAtBlock}}
                    [PSCustomObject]@{
                        Title           = $u.Title
                        KB              = $kb
                        IsDownloaded    = [bool]$u.IsDownloaded
                        MinSizeBytes    = $minBytes
                        MaxSizeBytes    = $maxBytes
                        IsUninstallable = {{uninstallableExpr}}
                        InstalledAt     = $installedAt
                    }
                } catch { }
            }
            """;
    }

    /// <summary>PowerShell that sets the searcher's source (and registers Microsoft Update when needed).</summary>
    private static string SourceSelectionSnippet(WuaServerSelection sel)
    {
        if (sel.ServiceId is null)
        {
            return $"$searcher.ServerSelection = {sel.ServerSelection}";
        }

        // ServerSelection 3 (ssOthers) + a registered ServiceID = Microsoft Update.
        return $$"""
            try {
                $sm = New-Object -ComObject Microsoft.Update.ServiceManager
                $null = $sm.AddService2('{{sel.ServiceId}}', 2, '')
            } catch { }
            $searcher.ServerSelection = {{sel.ServerSelection}}
            $searcher.ServiceID = '{{sel.ServiceId}}'
            """;
    }

    /// <summary>
    /// The settings JSON the on-target <c>Vivre.UpdateAgent.exe</c> reads (its AgentConfig
    /// deserialises this). Keys match AgentConfig's property names. <paramref name="mode"/> is
    /// "Install", "Uninstall", or "Scan"; <paramref name="progressPath"/> is the target path the agent
    /// appends its progress JSONL to (the same file the streaming controller tails). Public so
    /// the shape stays host-free unit-testable.
    /// </summary>
    /// <param name="scope">Scan scope ("Applicable"/"Installed") for <c>mode = "Scan"</c>; null otherwise.</param>
    /// <param name="resultPath">Where a Scan writes its JSON update array (the SMB lane reads it back);
    /// null for Install/Uninstall. Both default to null so the WinRM lane's three-arg callers and the
    /// cross-framework round-trip test are unaffected.</param>
    /// <param name="packagePath">For <c>mode = "AddPackage"</c> (the 2016 LCU lane): the target-local path
    /// to the full CU .msu the controller copied into the drop dir; null otherwise.</param>
    public static string BuildAgentConfigJson(
        PatchOptions options, string progressPath, string mode,
        string? scope = null, string? resultPath = null, string? packagePath = null)
    {
        WuaServerSelection sel = WuaServerSelection.For(options.Source);
        var config = new
        {
            Mode = mode,
            Scope = scope,
            PackagePath = packagePath,
            ServerSelection = sel.ServerSelection,
            ServiceId = sel.ServiceId,
            IncludeDrivers = options.IncludeDrivers,
            AllowPendingRebootInstall =
                string.Equals(mode, "Install", StringComparison.OrdinalIgnoreCase) &&
                options.RunBehavior == RunBehavior.InstallNow &&
                options.AllowPendingRebootInstall,
            Excludes = (options.ExcludeNameContains ?? [])
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToArray(),
            IncludeKbs = (options.IncludeKbArticleIds ?? [])
                .Where(kb => !string.IsNullOrWhiteSpace(kb))
                .Select(kb => kb.Trim())
                .ToArray(),
            // No RebootAfter key: the agent never reboots — it only reports reboot-required, and the reboot
            // is always a separate explicit operator action. (The RebootBehavior auto-reboot path was removed.)
            ProgressPath = progressPath,
            ResultPath = resultPath,
        };

        return JsonSerializer.Serialize(config);
    }

    /// <summary>
    /// Reads the bundled <c>Vivre.UpdateAgent.exe</c> (shipped next to the app) so the bootstrap
    /// can base64-drop it onto the target. Throws a clear error if it's missing from the build
    /// output rather than silently producing a non-working install.
    /// </summary>
    private static byte[] ReadAgentBytes()
    {
        string path = System.IO.Path.Combine(AppContext.BaseDirectory, AgentExeName);
        if (!System.IO.File.Exists(path))
        {
            throw new System.IO.FileNotFoundException(
                $"Update agent '{AgentExeName}' was not found next to the app ({path}). The build/publish must bundle it.",
                path);
        }

        return System.IO.File.ReadAllBytes(path);
    }

    private const string AgentExeName = "Vivre.UpdateAgent.exe";

    /// <summary>
    /// The Administrators/SYSTEM-only directory both lanes drop the agent + its config into, replacing
    /// the old world-writable <c>C:\Windows\Temp</c> so a non-privileged local user can't plant or swap
    /// the binary we run as SYSTEM (defense-in-depth alongside the SHA-256 integrity gate). The WinRM
    /// bootstrap creates + hardens it on the target; the SMB lane creates + hardens it over the admin
    /// share. Per-run filenames keep concurrent runs from colliding.
    /// </summary>
    internal const string AgentDropDir = @"C:\ProgramData\Vivre\agent";

    private const string ScheduledTasksModuleImport = """
        $scheduledTasksModule = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\Modules\ScheduledTasks\ScheduledTasks.psd1'
        Import-Module -Name $scheduledTasksModule -ErrorAction Stop
        """;


    /// <summary>
    /// The whole server-side controller in one script: base64-drop the compiled agent EXE +
    /// its config onto the target, register the SYSTEM scheduled task to run the EXE, start it,
    /// then <b>tail the append-only progress log and emit each new line via <c>Write-Output</c></b>.
    /// The client receives those lines live via <see cref="PSDataCollection{T}.DataAdded"/> —
    /// one persistent PSSession from start to finish, no per-poll WinRM shells. Cleanup
    /// (unregister + delete files) runs in a <c>finally</c> so a client cancel still tears the
    /// task down. For <see cref="RunBehavior.ScheduleAt"/> the script registers the task and
    /// returns immediately; the task fires at its trigger and writes the log file, but with no
    /// live stream the user verifies via a later scan (so the EXE + config are left in place).
    /// </summary>
    internal static string BuildBootstrapScript(
        string taskName,
        string exePath,
        string configPath,
        string progressPath,
        string base64Exe,
        string base64Config,
        string expectedSha256,
        PatchOptions options)
    {
        // The operator's picked time means the Vivre HOST's wall-clock; this bootstrap runs on the
        // REMOTE box, so we convert to an absolute UTC instant and assign it DIRECTLY to StartBoundary
        // (a raw string keeps the Z; -At's [DateTime] cast would strip it). See ScheduleTimeFormatter.
        string trigger = options is { RunBehavior: RunBehavior.ScheduleAt, ScheduleAt: { } at }
            ? $"$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date)\n$trigger.StartBoundary = '{ScheduleTimeFormatter.FormatStartBoundaryUtc(at)}'"
            : "$trigger = $null";

        string registerTrigger = options.RunBehavior == RunBehavior.ScheduleAt
            ? "-Trigger $trigger "
            : string.Empty;

        string runNow = options.RunBehavior == RunBehavior.ScheduleAt ? "$false" : "$true";

        // Run-now installs are watched live and the watcher detects a dead agent, so the task-level
        // ceiling is generous (12h) - it exists only as the backstop against a truly wedged WUA.
        // A ScheduleAt run fires later with NO watcher attached (no death detection), so it keeps
        // the tighter 6h bound on that unobserved window.
        int executionTimeLimitHours = options.RunBehavior == RunBehavior.ScheduleAt ? 6 : 12;

        return $$"""
            $ErrorActionPreference = 'Stop'

            # Drop into an Administrators/SYSTEM-only directory (not world-writable C:\Windows\Temp), so a
            # non-privileged local user can't plant or swap the binary we then run as SYSTEM. Create it if
            # absent and harden the ACL: break inheritance, grant only SYSTEM + Administrators. ACL
            # hardening is best-effort (the SHA-256 gate below is the authoritative integrity control).
            $dropDir = Split-Path -Parent '{{exePath}}'
            if (-not (Test-Path -LiteralPath $dropDir)) {
                New-Item -ItemType Directory -Path $dropDir -Force | Out-Null
            }
            try {
                $acl = New-Object System.Security.AccessControl.DirectorySecurity
                $acl.SetAccessRuleProtection($true, $false)
                $inh = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
                $sys = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'
                $adm = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'
                $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sys, 'FullControl', $inh, 'None', 'Allow')))
                $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adm, 'FullControl', $inh, 'None', 'Allow')))
                Set-Acl -LiteralPath $dropDir -AclObject $acl
            } catch { }

            [System.IO.File]::WriteAllBytes('{{exePath}}', [Convert]::FromBase64String('{{base64Exe}}'))
            [System.IO.File]::WriteAllBytes('{{configPath}}', [Convert]::FromBase64String('{{base64Config}}'))

            # Integrity gate: the EXE runs as SYSTEM, so verify the bytes on disk match the agent we
            # shipped before we launch it. This catches a tampered or replaced binary (closing the
            # drop->run TOCTOU window the hardened ACL above narrows).
            $expectedHash = '{{expectedSha256}}'
            $actualHash = (Get-FileHash -LiteralPath '{{exePath}}' -Algorithm SHA256).Hash
            if ($actualHash -ne $expectedHash) {
                Remove-Item '{{exePath}}' -ErrorAction SilentlyContinue
                Remove-Item '{{configPath}}' -ErrorAction SilentlyContinue
                throw "Vivre agent integrity check failed on the target - the dropped agent did not match the expected SHA-256; aborting to avoid running a tampered binary as SYSTEM."
            }

            Remove-Item '{{progressPath}}' -ErrorAction SilentlyContinue
            # The embedded local PS7 runspace does not necessarily inherit Windows PowerShell's
            # system module discovery path. Import the inbox ScheduledTasks module by its stable
            # Windows path so local and remote bootstraps resolve the same cmdlets.
            {{ScheduledTasksModuleImport}}
            {{trigger}}
            $action    = New-ScheduledTaskAction -Execute '{{exePath}}' -Argument '"{{configPath}}"'
            # Specify SYSTEM's logon method explicitly; do not rely on the target provider to infer it.
            $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
            $settings  = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours {{executionTimeLimitHours}})
            Register-ScheduledTask -TaskName '{{taskName}}' -Action $action -Principal $principal -Settings $settings {{registerTrigger}}-Force | Out-Null

            $runNow = {{runNow}}
            if (-not $runNow) {
                # ScheduleAt: task is registered and will fire at its trigger. There is no live
                # stream to deliver here — emit one terminal-shape line so the client surfaces
                # a status, then exit. No cleanup; the task must survive until it runs.
                $sched = [PSCustomObject]@{
                    phase = 'Done'; message = 'Scheduled — will run at the configured time'
                    percent = 100; available = 0; installed = 0; failed = 0
                    rebootPending = $false; ts = (Get-Date).Ticks
                }
                Write-Output ($sched | ConvertTo-Json -Compress)
                return
            }

            Start-ScheduledTask -TaskName '{{taskName}}'

            # --- Streaming controller -------------------------------------------------
            # Position-tracked tail of the append-only progress log. Read only the new
            # bytes since last iteration (positional FileStream over FileShare.ReadWrite
            # so the worker can keep appending), split on newlines, and emit each line to
            # Write-Output. Loop exits on a terminal phase (Done / Error / PendingReboot).
            try {
                $started = Get-Date
                $lastSeen = Get-Date
                $lastLen = 0L
                $progressSeen = $false
                $taskGone = $false
                $done = $false

                while (-not $done) {
                    Start-Sleep -Milliseconds 500

                    if (Test-Path '{{progressPath}}') {
                        $file = Get-Item '{{progressPath}}'
                        if ($file.Length -gt $lastLen) {
                            $newText = ''
                            try {
                                $fs = [System.IO.File]::Open('{{progressPath}}', 'Open', 'Read', 'ReadWrite')
                                $fs.Seek($lastLen, 'Begin') | Out-Null
                                $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
                                $newText = $sr.ReadToEnd()
                                $lastLen = $fs.Length
                                $sr.Dispose()
                                $fs.Dispose()
                            } catch { }

                            foreach ($line in ($newText -split "`r?`n")) {
                                if ([string]::IsNullOrWhiteSpace($line)) { continue }
                                # Emit the raw JSON line to the client.
                                $line
                                $lastSeen = Get-Date
                                $progressSeen = $true
                                # Any drained line is ironclad proof of life - disarm the death probe.
                                $taskGone = $false
                                # Check for a terminal phase so we know when to stop tailing.
                                try {
                                    $obj = $line | ConvertFrom-Json
                                    if ($obj.phase -eq 'Done' -or $obj.phase -eq 'Error' -or $obj.phase -eq 'PendingReboot' -or $obj.phase -eq 'Deferred') {
                                        $done = $true
                                        break
                                    }
                                } catch { }
                            }
                        }
                    }

                    # Death confirm: armed by the silence-gated probe below when the task left
                    # 'Running'. THIS tick's drain above has already relayed anything the agent
                    # wrote before exiting (the agent flushes its terminal line to disk before
                    # the process ends), so still-armed + still-not-Running + no terminal line
                    # means the agent died without reporting a result (crash, external kill, or
                    # the task time limit). Mirrors the SMB lane's service-stopped guard.
                    if (-not $done -and $taskGone) {
                        $t2 = Get-ScheduledTask -TaskName '{{taskName}}' -ErrorAction SilentlyContinue
                        if ($t2 -and $t2.State -eq 'Running') {
                            $taskGone = $false
                        } elseif ($t2 -and $t2.State -ne 'Running') {
                            $dead = [PSCustomObject]@{
                                phase = 'Error'; message = 'The update agent stopped without reporting a result - it may have crashed, been killed by security software, or hit the scheduled task time limit. Re-scan to confirm what was installed.'
                                percent = $null; available = 0; installed = 0; failed = 0
                                rebootPending = $false; ts = (Get-Date).Ticks
                            }
                            Write-Output ($dead | ConvertTo-Json -Compress)
                            $done = $true
                        }
                        # $t2 null = query error: stay armed and keep waiting (fail open).
                    }

                    # Heartbeat — 15s of silence emits a synthetic line so a quiet stretch (a
                    # long single-update install) never looks identical to a hung channel.
                    if (-not $done -and ((Get-Date) - $lastSeen) -gt [TimeSpan]::FromSeconds(15)) {
                        $hb = [PSCustomObject]@{
                            phase = 'Heartbeat'; message = 'Worker still running…'; percent = $null
                            available = 0; installed = 0; failed = 0; rebootPending = $false
                            ts = (Get-Date).Ticks
                        }
                        Write-Output ($hb | ConvertTo-Json -Compress)
                        $lastSeen = Get-Date

                        # Silence-gated death probe - heartbeat FIRST (above), so a slow Task
                        # Scheduler query can never stall the liveness signal the client's 90s
                        # watchdog depends on. Armed only after progress was seen: pre-start
                        # failures stay owned by the 2-minute startup check below. Fail open:
                        # a $null query result is a query error, never death.
                        if ($progressSeen -and -not $taskGone) {
                            $t = Get-ScheduledTask -TaskName '{{taskName}}' -ErrorAction SilentlyContinue
                            if ($t -and $t.State -ne 'Running') { $taskGone = $true }
                        }
                    }

                    if (-not (Test-Path '{{progressPath}}')) {
                        if ($progressSeen) {
                            # The file vanished AFTER progress was relayed. Only cleanup deletes it
                            # (the client's safety cleanup on cancel) - the worker never does - so
                            # stop tailing quietly; cleanup owns the teardown. Emitting the startup
                            # failure here used to mislabel a cancelled mid-run install as "did not
                            # start".
                            $done = $true
                        } elseif (((Get-Date) - $started) -gt [TimeSpan]::FromMinutes(2)) {
                            # The worker never started writing within 2 min - the task didn't launch
                            # (typically a permission or COM-server issue on the host).
                            $err = [PSCustomObject]@{
                                phase = 'Error'; message = 'Worker did not start writing progress within 2 minutes.'
                                percent = $null; available = 0; installed = 0; failed = 0
                                rebootPending = $false; ts = (Get-Date).Ticks
                            }
                            Write-Output ($err | ConvertTo-Json -Compress)
                            $done = $true
                        }
                    }
                }
            } finally {
                # Always reap the task + temp files, even on a client cancel (which trips
                # PipelineStoppedException — PowerShell still runs the finally block). Wait for the
                # worker to actually stop first: a running EXE is file-locked, so deleting it while
                # the agent is still alive (e.g. the brief pre-reboot window) silently fails and
                # orphans it. Bounded so we never hang the session.
                $deadline = (Get-Date).AddSeconds(10)
                while ((Get-Date) -lt $deadline) {
                    $t = Get-ScheduledTask -TaskName '{{taskName}}' -ErrorAction SilentlyContinue
                    if (-not $t -or $t.State -ne 'Running') { break }
                    Start-Sleep -Milliseconds 500
                }
                Unregister-ScheduledTask -TaskName '{{taskName}}' -Confirm:$false -ErrorAction SilentlyContinue
                Remove-Item '{{exePath}}' -Force -ErrorAction SilentlyContinue
                Remove-Item '{{configPath}}' -Force -ErrorAction SilentlyContinue
                Remove-Item '{{progressPath}}' -Force -ErrorAction SilentlyContinue
            }
            """;
    }

    internal static string BuildSafetyCleanupScript(string taskName, string exePath, string configPath, string progressPath) =>
        $$"""
            {{ScheduledTasksModuleImport}}
            $deadline = (Get-Date).AddSeconds(10)
            while ((Get-Date) -lt $deadline) {
                $t = Get-ScheduledTask -TaskName '{{taskName}}' -ErrorAction SilentlyContinue
                if (-not $t -or $t.State -ne 'Running') { break }
                Start-Sleep -Milliseconds 500
            }
            Unregister-ScheduledTask -TaskName '{{taskName}}' -Confirm:$false -ErrorAction SilentlyContinue
            Remove-Item '{{exePath}}' -Force -ErrorAction SilentlyContinue
            Remove-Item '{{configPath}}' -Force -ErrorAction SilentlyContinue
            Remove-Item '{{progressPath}}' -Force -ErrorAction SilentlyContinue
            """;

    // --- helpers ----------------------------------------------------------

    private static bool IsLocal(string host) => HostName.IsLocal(host);

    private static string? Str(PSObject row, string name)
    {
        object? value = row.Properties[name]?.Value;
        return string.IsNullOrWhiteSpace(value?.ToString()) ? null : value!.ToString();
    }

    private static bool Bool(PSObject row, string name) =>
        row.Properties[name]?.Value is bool b && b;

    /// <summary>Reads a boolean PSObject property, falling back to a default when the property is
    /// absent (older scan rows that pre-date a new field).</summary>
    private static bool BoolOr(PSObject row, string name, bool fallback) =>
        row.Properties[name]?.Value is bool b ? b : fallback;

    /// <summary>Reads a DateTime PSObject property, returning null when absent or not a DateTime
    /// (older scan rows or Applicable-scope rows that don't emit a date).</summary>
    private static DateTime? DateTimeOrNull(PSObject row, string name) =>
        row.Properties[name]?.Value is DateTime dt ? dt : null;

    private static long Long(PSObject row, string name)
    {
        object? value = row.Properties[name]?.Value;
        return value is null ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? GetInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.Number => el.TryGetInt32(out int n) ? n : null,
            _ => null,
        };
    }

    private static bool GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement el)
        && el.ValueKind is JsonValueKind.True or JsonValueKind.False
        && el.GetBoolean();
}
