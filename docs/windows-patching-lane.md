# Windows patching lane (WUA)

How Vivre patches machines — the deep-dive that complements **[README.md](../README.md)** (overview)
and **[CLAUDE.md](../CLAUDE.md)** (architecture + conventions).

---

## What it is

A built-in Windows Update manager — the BatchPatch-equivalent. It scans, installs, uninstalls, and
schedules updates directly on each target via the **Windows Update Agent (WUA)** COM API — **no SCCM
deployment required** (an SCCM-deployment lane would only install updates an admin has deployed, and
this environment deploys none, so it would install nothing). The **Update Source** choice (Windows
Update / Microsoft Update / Managed-WSUS) and the **exclude-by-name** list live here.
Each tab owns its source, drivers, exclusions, and applicable/installed scope for the session.
New tabs start with Windows Update; the source is visible in each Patching header and the active toolbar.
Compact toolbar mode hides button text; the tab-header source remains visible. Each dispatched scan
uses a settings snapshot through retries, fallback, and result processing, so later edits affect subsequent scans.

Open **Fleet ▸ Patching** in the left nav to get the update grid + patch actions over the same machine
list. The **Fleet ▸ Health** features (SCCM health, client actions, Run Script) are untouched.

---

## Two operations, two transports

- **Scan** — a read-only WUA search script run over WinRM (`PSRunspaceHost.RunRemoteAsync`). Fast;
  returns the applicable (or already-installed) update list + count for the chosen source.
- **Install / Uninstall** — WUA install will **not** run inside a WinRM network-logon session
  (`WU_E_NO_INTERACTIVE_USER`). So the lane drops a compiled agent + a JSON config onto the target,
  runs it from a **one-time SYSTEM scheduled task**, and streams the agent's progress back over a
  **single persistent WinRM session**.

For the local Vivre host, the controller uses the embedded runspace with live output callbacks,
including heartbeat delivery to the same timeout monitor. Task commands load from the Windows
inbox ScheduledTasks manifest explicitly; this does not depend on a separate interactive shell's
module discovery. Bootstrap and cleanup each initialize their own runspace dependencies. The internal
`IWuaLocalControllerHost` capability accepts only app-generated controller tokens and uses a
separate authorization manager so the inbox CDXML module can load. Effective script policy is
not enforced inside that controller runspace; process, user and machine policy settings remain
unchanged, and the arbitrary script runner retains its normal authorization manager.

The SYSTEM task principal explicitly uses ServiceAccount logon with SID S-1-5-18 and Highest run level. This avoids relying on target-provider inference; task triggers, execution ceilings and servicing guards are unchanged. The Server 2012 R2 registration incident and the remaining target-validation limit are documented in [SYSTEM task logon validation](wua-system-task-logon-validation.md).

The drop directory is the **Administrators/SYSTEM-only** `C:\ProgramData\Vivre\agent` (the WinRM
bootstrap creates + ACL-hardens it on the target), not the old world-writable `C:\Windows\Temp` —
so a non-privileged local user can't plant or swap the binary that then runs as SYSTEM. Per-run
filenames (`Vivre_WUA_<runId>.*`) isolate concurrent runs.

---

## Kerberos-broken hosts: the SMB + SCM fallback lane

CU staging resolution/hash checks and the AddPackage drop/copy/verification step share `CuPackageIo`, a process-wide adjustable admission limit. Personal `MaxSimultaneousCuTransfers` defaults to 2 and is clamped to 1–200 on startup; the Settings control rejects invalid edits. Limit changes keep the same active-holder count: increases wake waiting work, decreases admit new jobs only after enough active jobs finish. The queue waits asynchronously and keeps file I/O off the dispatcher. Slots are released before remote service launch/install/tailing. Normal WUA/SMB operations retain their existing concurrency. Queued cancellations do not attempt remote cleanup; once copying has started, the existing cancellation checks prevent a canceled transfer from launching the agent. The current synchronous `File.Copy` cannot be interrupted mid-call. This limits simultaneous large-file work, not bandwidth, separate app instances, or interactive package preflight checks. See [settings validation](cu-transfer-settings-validation.md) and [incident evidence](cu-transfer-load-validation.md).

Cached Kerberos rejections are scoped to the host, WinRM port/TLS settings, and session credential
identity. **Retry WinRM** in the machine context menu performs a bounded, harmless connection check;
only verified success restores that connection to WinRM. Replacing credentials permits a fresh
attempt, while ordinary polling still fast-fails known rejected connections. Old in-flight attempts
cannot overwrite a newer retry verdict. This action never replays a scan, install, or reboot; fallback
selection and the existing per-host shell gate remain in place.

A growing set of domain servers reject WinRM with Kerberos `0x80090322` (SEC_E_WRONG_PRINCIPAL). For
those, both transports above are dead, so Vivre falls back to the **BatchPatch/PsExec model**, driven
entirely from the operator's machine on the **current Windows login** (NTLM SSO — no Kerberos, no
credential prompt): `Vivre.Core/Updates/SmbAgentLane.cs` + `Remoting/RemoteServiceController.cs`.

1. **Drop** the signed agent + config to `\\host\C$\ProgramData\Vivre\agent` over the admin share
   (ACL-hardened to SYSTEM + Administrators) and **SHA-256-verify** the dropped EXE.
2. **Launch** it as a one-shot **LocalSystem service** through the SCM over the SMB `svcctl` named
   pipe (`RemoteServiceController`, P/Invoke advapi32). The agent runs in `--service` mode and reports
   RUNNING immediately, so `StartService` never trips the SCM's **1053** start-timeout.
3. **Tail** the agent's progress JSONL over SMB (same shape the WinRM lane streams); an agent
   heartbeat + a silence watchdog detect a dead/hung agent. A **Scan** also reads back the agent's
   JSON update array.
4. **Teardown:** stop → wait for stopped → `DeleteService` → delete the per-run drop files.

The **reboot fallback** rides the same channel: when the DCOM `Win32Shutdown` call comes back with ANY
non-zero code other than 1115, with NO result code at all, with no `Win32_OperatingSystem` instance to
call on, or throws, `DcomRebootTrigger.RebootViaSmbScm` creates a one-shot
demand-start `Vivre_Reboot_<guid>` service whose image is
`cmd /c shutdown /r [/f] /t 5 /c "Vivre Reboot Wave"` — i.e. **cmd.exe with `shutdown` as a child
process**, not `shutdown.exe` directly; that two-process remote creation is what EDR scores. **A 1191
(`ERROR_SHUTDOWN_USERS_LOGGED_ON`) refusal on a GRACEFUL call no longer takes that path** (`5f6d437`):
the channel is healthy, so the trigger re-sends the FORCED form on the SAME session and reports
`RebootDispatch.EscalatedToForced`, and the wave applies the FORCED go-offline window without ever
re-dispatching. The fallback is reached only when DCOM THROWS (connect/auth/timeout — the
Kerberos-broken boxes), when the escalated send itself fails or throws, or on any other
non-zero/missing code — and after a 1191 on a GRACEFUL call it sends `/f` and likewise reports
`EscalatedToForced` when the service start is accepted, or `EscalatedToForcedUncertain` when its
start cannot be confirmed, so the forced attempt is never timed on the graceful window (see
docs/dcom-1191-reboot-fallback-findings.md). Its best-effort delete can lose the race with the reboot,
leaving a Stopped orphan behind — the **list-load reaper** (`Remoting/OrphanRebootServiceReaper`,
gated by *auto-check on load*) enumerates each loaded host once per session over the same SCM channel
and deletes exact `Vivre_Reboot_*` matches that are fully stopped (never anything running, never
`Vivre_WUA_*`; it binds no start primitive at all, so it cannot fire anything).

The reboot fallback distinguishes accepted service starts, definite start failures, and uncertain
starts (including timeout or ambiguous transport loss). Creating the service alone is not evidence
that the command ran. An uncertain start stays visible as “Reboot not confirmed” while existing
network-return and clock-immune uptime checks seek evidence. If that evidence cannot establish a
restart, the uncertain attempt ends Unverified. Uncertainty adds no send; the existing graceful-to-
forced escalation schedule, force flags, and target set remain unchanged. Start diagnostics include
the Win32 code in the rolling Release log; service cleanup diagnostics are separate.

Classification reference: [Microsoft StartServiceW documentation](https://learn.microsoft.com/en-us/windows/win32/api/winsvc/nf-winsvc-startservicew).
A 1053 response can occur when the process started without registering a service dispatcher or when
SCM is busy with another control handler. It therefore cannot establish whether the reboot ran.
Local fake-service tests do not validate the real SCM/RPC lifecycle; no live F03 canary is recorded.

**Selection lives in `WuaUpdateLane`** (not the routing decorator): Scan / Install / Uninstall try
WinRM first and, on the typed `KerberosWrongPrincipalException`, transparently route here. **Scan
additionally** falls back to this lane on a `RemoteSessionLostException` (any WinRM session drop, not
just Kerberos) — per-attempt, never cached; if the SMB scan also fails it surfaces a dual-transport
failure. Install / Uninstall fall back only on a *connect-time* `RemoteSessionLostException` with no
progress yet (a mid-run drop does not re-route, to avoid a double-install). The
operation result is **deliberately indistinguishable** from a WinRM run — the Kerberos degradation is
surfaced only through Vitals, never on an operation result. The lane runs on the **ambient identity
only** (an alternate credential is ignored — the whole point is that the current login works over
SMB/DCOM where Kerberos doesn't). **Not yet supported:** *Schedule* over this lane (it surfaces a
neutral "scheduling isn't available — run now" message; scheduling rides the WinRM scheduled task).

---

## The compiled agent (`Vivre.UpdateAgent`)

A small **net48** EXE (net48 runs on every modern Windows target with no runtime to deploy). It does
search → download → install/uninstall locally as SYSTEM and writes append-only progress JSONL that
the controller tails.

- **Two launch modes.** `Vivre.UpdateAgent.exe <config.json>` is plain console mode (the WinRM lane's
  SYSTEM scheduled task). `Vivre.UpdateAgent.exe --service <config.json>` hosts the same work under a
  `ServiceBase` so the SMB lane can run it as a LocalSystem service: `OnStart` returns immediately (the
  SCM "I'm running" check-in that avoids error 1053), the work runs on a thread, and the agent
  self-stops when done. Service mode also writes a periodic **heartbeat** line (console mode does not —
  so the WinRM stream is byte-identical to before).
- **Five operations.** `Mode` is Install (default), Uninstall, **Scan** (the SMB lane's read-only
  WUA search, mirroring the WinRM scan script; it writes the update array to `ResultPath` for the
  controller to read back over SMB), **AddPackage** (the Server 2016 full-package CU lane — expand the
  `.msu` to `.cab`s with `expand.exe` because online DISM rejects `.msu` on 2016, check an 8 GB disk
  floor, `dism /add-package` each cab SSU-first, then confirm CBS `RebootPending` before reporting
  "staged"), and **Cleanup** (`dism /Online /Cleanup-Image /StartComponentCleanup` to reclaim
  component-store space before staging).

- It uses WUA's own `IDownloadProgressChangedCallback` / `IInstallationProgressChangedCallback` for
  **ground-truth percent** — the thing PowerShell can't supply.
- WUA COM is referenced via a **committed `Interop.WUApiLib.dll`** (generated once with `tlbimp.exe`).
  `COMReference` / `ResolveComReference` do **not** work under `dotnet`'s .NET-Core MSBuild, so the
  committed tlbimp output is what keeps `dotnet build` headless.
- The Desktop csproj copy targets bundle `Vivre.UpdateAgent.exe` beside `Vivre.exe`.

---

## Scan / Install / Uninstall / Schedule

- **Scan** fills the per-machine checklist (Applicable scope) or the installed-updates list
  (Installed scope). The exclude-by-name list filters titles fleet-wide; `Type='Software'` hides
  drivers unless **Include drivers** is on.
- **Install** installs the ticked KBs (or all applicable when no checklist exists); a nonempty
  checklist with nothing ticked is skipped. Successful installation unticks its completed snapshot.
  A fresh Applicable scan selects those results again if Windows still reports them applicable,
  while deliberately unchecked updates remain unchecked; Installed-scope removal remains opt-in.
  Installation has live progress
  (download maps to 0–50% of the bar, install 50–100%). Reboot is **reported, not forced** by
  default (`RebootBehavior.ReportOnly`).
- **OS routing** reads the existing Windows vitals caption/version, including Server 2012
  (`6.2.9200`) and 2012 R2 (`6.3.9600`). Only build 14393 can use the opted-in CU lane;
  unknown builds still require Check Vitals. Recognition adds no remote probe and is not a
  guarantee of update availability or end-to-end compatibility on a legacy OS.
- **Uninstall** = **WUA then DISM**. WUA `BeginUninstall` (live %) when WUA can remove the update,
  otherwise **`dism /Online /Remove-Package`** (the supported path — `wusa /uninstall` is deprecated
  for cumulative updates). The Installed scan only marks a row removable when **WUA reports
  `IsUninstallable`**. **Note:** modern cumulative updates are **non-removable by design** — Windows
  refuses with `0x800F0825` (permanent SSU/package). That's expected, not a tool bug; the per-KB
  reason is surfaced to the user.
- **Schedule** (right-click → *Schedule ▸*) — runs a one-time SYSTEM task at a chosen time:
  - **Install updates…** — `RunBehavior.ScheduleAt`; registers the agent task with a one-time trigger.
  - **Reboot…** — registers a `Vivre_Reboot` task that runs `shutdown /r /f` (no agent needed).
  - **Cancel scheduled task** — unregisters any pending `Vivre_*` task on the host.
  What's queued and when now reads inline in the update message; it clears once the trigger time has
  passed (client-side — no per-tick polling of the target).

---

## Transient WUA reach failures — silent retry + no false-green (load-bearing)

**Root cause (proven, not inferred).** `0x80072EE2` (WININET/WinHTTP timeout, Win32 12002) is a
**transient** failure of the on-box WUA's **first** network call — the **SLS (Service Locator Service)**
lookup during *"Processing auto/pending service registrations"*, which happens **before** search,
download, or install. Proven from `APVWUG`'s `WindowsUpdate.log`: the SLS call to
`sls.update.microsoft.com/SLS/{9482F4B4-…}` completed with `[80072EE2]` and **http status code [0]** (no
response at all) during the failed run, and the **identical URL** returned `[00000000]` / http `200` in
~0.5s an hour later. Windows' own internal 3 retries (Retry Counter 0,1,2) were exhausted inside a
~2m38s blind window. So it is a brief network blip, **idempotent to retry** — nothing was searched,
downloaded, or installed when it fires.

**The BatchPatch trap (the rule we enforce, never to be re-litigated).** BatchPatch masks this exact
failure as a fake-green *"no applicable updates."* Vivre must not. **A non-clean search NEVER reads as
up-to-date** — "0 updates" means *"Up to date"* **only** on a CLEAN success (WUA
`ResultCode == orcSucceeded`). A box that couldn't be scanned must read as a reach failure, never as
patched.

**Two faces.** The transient failure surfaces two ways; the classifier triggers on the **HRESULT, not
the phase**:
1. the search **throws** a transient HRESULT (the `0x80072EE2` hard-fail), OR
2. the search **returns without throwing** but did not cleanly succeed — `SucceededWithErrors` / `Failed`
   / `Aborted`, i.e. 0 updates carrying a non-success result code (e.g. `0x80240438`).

**Transient family** (`TransientWuaError` — pure, host-free, unit-tested): `0x80072EE2` + `0x80240438`
plus the documented WININET/WinHTTP transport and WU_E_PT (HTTP protocol-talker) timeout / 5xx siblings.
Auth/config (`0x8024401B` 407 proxy-auth, `0x80244017` 401 denied), HTTP-4xx, and real install failures
are **deliberately excluded** so they surface immediately without a pointless retry.

**Retry** (`TransientRetryRunner` — pure, unit-tested; wired at the **VM/lane level by re-dispatching the
whole operation**, so the protected on-box agent is untouched for the retry itself):
- Wraps the **entire** operation (service-registration → search → download → install) — the failure is at
  service-registration, so a download-only retry would miss it.
- **3 retries, ~60s backoff, jittered** (up to +15s via `Random.Shared.Next` — the same pattern as the
  reboot-trigger gate) so a fleet-wide SLS outage doesn't retry in lockstep against the recovering service.
- During retries the row shows a calm *"Couldn't reach Windows Update — retrying (n/3)…"* (a working
  state, never an error). Exhaustion → `PatchPhase.Unreachable`, which reduces to `PatchState.Error` (red;
  counted/filtered as a failure everywhere) with a distinct **"Can't reach WU"** chip label and an honest
  *"(0x…) after N tries — try again"* message. Never up-to-date, never zero-applicable. Locked by tests.

**(a) Fresh per-attempt timeout — load-bearing.** The scan's timeout is **per-attempt**
(`ScanAttemptTimeoutSeconds` = 300s, applied via a linked CTS *inside* each retry attempt), **NOT** one
budget shared across all attempts + backoffs. The shared form (the original bug) killed attempt 2 before
attempt 3 ran. A per-attempt timeout — distinguished from a user Stop by the linked-CTS check — is itself
treated as a transient → retry. **Worst case for a fully-stuck box ≈ 24 min** (4 × 300s + 3 × ~75s
backoffs), showing *"retrying…"* throughout, then *"Can't reach WU."* Install is unaffected — it runs
with **no client-side wall clock at all** (the old 3h per-host budget was removed; the silence
watchdog + agent-death probe are its safety nets — see the reliability constraints below).

**(c) Install re-entry guard.** Once install has **begun** (`Installing`/`PendingReboot`/`Done` or
`InstalledCount > 0`), a late transient does **not** re-run — a re-search would find 0 applicable, report
a false *"up to date"*/zero, and drop the installed count + reboot-pending. It surfaces a terminal
*"install was interrupted after it began — re-scan to confirm"* instead. Search/download transients
(install never began) still retry.

**(d) The thrown face must become a status.** The WinRM scan script runs with
`$ErrorActionPreference = 'Stop'`, so a transient `Search()` failure arrives as a **thrown**
`RuntimeException`, not a returned status. `TransientRetryRunner` only inspects returned statuses, so a
thrown transient bypassed it entirely (live Dec 2026: 16 boxes showed "Scan failed — Exception from
HRESULT: 0x80072EE2" with no retry). `WuaUpdateLane.ScanAsync` now converts any thrown exception whose
chain carries a transient code (`TransientWuaError.TransientToken`, typed `HResult` or message token)
into `HostPatchStatus.Failed`; non-transient throws keep their existing contract.

**Coverage — all four paths:** WinRM scan, WinRM install, SMB-agent scan, SMB-agent install. The WinRM
scan emits the search `ResultCode` as a status row that `ScanAsync` checks before the up-to-date path; the
SMB-agent `RunScan`/`RunInstall` write a terminal Error line on a non-clean `ResultCode` (a **read-only**
check — no install/reboot behavior added), which `SmbAgentLane` surfaces as a `Failed` status the VM retry
runner re-dispatches. So Kerberos-broken boxes (which hit this failure most) get the **same** retry as
WinRM boxes. **No auto-reboot:** the entire feature is classify/retry/timeout/status plumbing.

### Install/uninstall failures are never green either (`10defc4`)

The same no-false-green doctrine now covers the **install-failed** path, not just unreachable boxes. **A
completed install/uninstall with `FailedCount > 0` forces `PatchState.Error` (red pill) — never green "Up to
date", never amber reboot-pending.** Precedence is **ERROR > REBOOT-PENDING > UP-TO-DATE**: a failure
outranks a pending reboot (a failed update is still applicable, so the box is not patched). The reboot **dot**
still lights independently when a reboot is also pending — `DerivePatchState` maps `Error → PatchState.Error`
regardless of `RebootRequired`, and `RebootRequired` is set separately.

**How it's enforced (so it can't regress to phase-only).** `ApplyStatus` (WorkspaceViewModel) takes a
`failuresAreErrors` flag passed `true` at **exactly two call sites — install-final and uninstall-final**. When
set **and** `FailedCount > 0`, the phase is forced to Error *before* it's written to `UpdatePhase`. The flag
**defaults to false**, so scan / cleanup / reboot-verify / every progress callback are **structurally** unable
to reach the override — they cannot paint a box red regardless of what count they carry. This is the
load-bearing point: the guard is scoped **by structure, not by assuming those paths carry `FailedCount = 0`**.

**Two layers.** (1) The VM funnel above is the live fix and covers **all transports** — it also catches a
**partial** failure (`installed > 0 && failed > 0`), which the agent still emits as Done/PendingReboot and the
VM overrides to Error. (2) The agent's install `Summarize` mirrors the uninstall path's all-failed guard
(`installed == 0 && failed > 0 → Error`) so an all-failed run is classified at the source
(`Vivre.UpdateAgent/Program.cs`).

**No-reboot note.** An all-failed install that WUA flagged reboot-required no longer returns "reboot required"
from the agent (consistent with the uninstall guard and the existing no-update early-returns) — don't reboot a
box where nothing installed. The cardinal no-auto-reboot rule is intact; no reboot path was added.

**Reusable pattern.** The `failuresAreErrors` opt-in flag is the template for safely scoping a guard to
specific call sites in **shared** completion code (`ApplyStatus` is shared across scan/install/uninstall/
cleanup/reboot-verify) without touching the paths you didn't mean to.

---

## 2016 staged patching toggle (opt-in)

Server 2016 (build 14393) patching is **opt-in per box**. By default a 2016 box patches through the normal
WUA lane like a 2019/2022 box; only a box the operator has **flagged** (`Computer.RequiresStagedPatching`,
persisted in `AppSettings.StagedHosts` — OrdinalIgnoreCase, normalized after every load) routes to the
full-package DISM lane. The lane exists for the boxes whose Express-delta CU genuinely fails through Windows
Update, not for every 2016 box — so the operator declares which ones, instead of all 14393 boxes auto-routing.

- **Routing** (`InstallRowAsync`): a non-flagged 2016 box → WUA. A flagged box that's already staged → skip
  ("CU staged — run Reboot Wave"); already verified this session → WUA for its remaining minor updates; not
  yet staged → the decision dialog owns it (the row is never silently auto-staged or WUA-installed — reaching
  it directly skips with guidance). `Server2016Targets()` (the panel's Install CU / Verify) is
  selection-first, then flagged-only: any nonempty selection is the whole allowed scope, even when none qualify.
  Only no selection uses all flagged 2016 rows in the tab. The CU bar displays the eligible target count.
  Clean up uses its separate Server 2016 selection helper, and `LcuRouting.RebootVerifyLaneFor(osBuild, requiresStaging)` is override-aware: a non-flagged
  2016 box verifies via the WUA lane, not UBR.
- **Decision dialog** (`StagedInstallDecisionDialog`, gated by the View-layer `StagedInstallInteraction`):
  when Install / Install all hits a flagged box whose CU isn't staged, the operator chooses **Install CU (no reboot)**
  (the chip Stage workflow, scoped to those boxes), **Install minor updates only** (WUA with **every**
  CU-titled KB excluded so the broken Express-delta CU never goes via WUA — requires this month's CU set in
  Settings as a floor), or **Skip CU — install other N** (skip the flagged boxes and install the counted remainder).
  **Cancel**, Escape, and window close dispatch no installations from this pending batch, including from the
  minor-update confirmation step; work already running elsewhere is unaffected. A
  Settings-vs-scan CU KB mismatch warns at the top. The partition (`StagedInstallPlanner`) and CU-title
  matching (`Lcu2016CuMatcher` — `FindCuKb` for the single-confident warning, `CuKbs` for the conservative
  exclude set) are pure + unit-tested.
- **Cleanup display:** generic SMB bootstrap `Scanning` does not replace the active `Cleaning` phase.
  The grid and details show Cleaning up, then the actual result. Cleanup progress callbacks are ignored
  after cancellation, an observed terminal status, or final result application; the elapsed updater cannot
  overwrite the terminal message. DISM, servicing guards, transport and reboot policy are unchanged.
- **Already-current pre-check** (`WorkspaceViewModel.ResolveAlreadyCurrentAsync` → `StagedInstallPlanner.PartitionByCurrency`):
  before prompting, each flagged box's UBR is read over the **same** `VerifyLcuAsync` → `DcomLcuBuildReader`
  path the Stage lane's pre-stage check uses; a box already at the target UBR (or verified this session) is
  dropped from the dialog and installs its minor updates via WUA ("Already current — skipped"). **Fail-open** —
  a null/unreadable read (`Unreachable`), a `WrongBuild`, or any error keeps the box in the dialog; only a
  definitive `Verified` excludes it. All flagged boxes current → no dialog at all. Reads are bounded by the
  shared remote throttle and the reader self-times-out (8s), so a dead box can't hang the prompt.
- **Operator surface:** right-click a 2016 row ▸ **Use CU lane** / **Remove CU lane flag** (2016 +
  Patching mode only); a narrow **CU lane** configuration column in the grid (`StagedColumn`, code-behind visibility
  driven by `WorkspaceViewModel.HasStagedServer2016` — hidden entirely when nothing is flagged); **Settings ▸
  CU lane machines** lists / removes / clears flagged hosts, and a remove/clear re-syncs loaded rows
  (`MainWindow.ResyncStagedPatchingFlags`) so routing never goes stale. Nothing here reboots or stages on its
  own — every CU-committing action stays operator-driven.

---

## Reliability & safety (load-bearing — don't regress)

These mechanisms exist because of real production failures. Don't undo them without understanding why.

- **SYSTEM scheduled task, not a direct WinRM call** — WUA install dies in a network-logon
  (`WU_E_NO_INTERACTIVE_USER`); the one-time SYSTEM task is the workaround.
- **One persistent streaming WinRM session per install — NOT per-poll shells.** The old per-poll
  pattern opened a fresh shell every progress poll and hit `MaxShellsPerUser` (default 30), which
  surfaced as silent stalls and the `InitialSessionState` type-initializer error. Don't go back to it.
- **Don't reintroduce the Add-Type WUA COM-callback shims.** That path was tried and reverted (it
  hung `$searcher.Search()` after the managed CCW registration). The compiled agent is the answer.
- **WinRM shell churn is bounded, and a flaky shell isn't assumed reboot-pending** — the monitor
  must not hammer hosts:
  - **~5-min reboot-pending re-probe cadence for every box** — the 20s loop does only the cheap
    ping, never a fresh shell every 20s.
  - **A flaky shell is NOT assumed reboot-pending** — a shell-init failure (the
    `InitialSessionState` error) is usually transient (box momentarily busy, or too many WinRM
    shells open — `MaxShellsPerUser`); occasionally a genuinely reboot-pending box fails this way
    persistently. The message says it's a temporary hiccup that's been backed off — it never tells
    the user to reboot a box that isn't actually reboot-pending (the known `RebootRequired` flag is
    the only authority).
  - **Degraded back-off** — hosts hitting the shell-init error are backed off and re-tested so they
    self-heal.
  - **Per-host shell cap** — `HostWinRmGate`: ≤4 concurrent shells/host, slots reserved for
    operator-initiated work over background probes, so several ops can't stack shells on one box.
  - **120s probe cap** (`RebootProbeTimeoutSeconds`, vitals-style linked CTS) — the CCM
    `DetermineIfRebootPending` provider can hang forever on a broken client, and an unbounded probe
    froze the whole monitor pass fleet-wide (one hung box stalled the pass's `Task.WhenAll`
    indefinitely); a timeout is swallowed as a quiet degraded back-off — no row-state write,
    `RebootRequired` keeps its last-known value.
- **Heartbeat watchdog** — the on-target controller heartbeats every ~15s while the session is alive.
  The client fails a session that goes **fully silent** (no progress **and** no heartbeat) for
  `PatchOptions.NoResponseTimeout` (90s) so a dead/hung session surfaces instead of freezing on stale
  progress. It keys off heartbeat **liveness**, not percent, so it never trips on a slow-but-working
  update. **This watchdog (plus the agent-death probe below) is now the ONLY Install/Uninstall safety
  net** — the old 3-hour client-side wall clock was REMOVED: it tore down actively-progressing installs
  mid-run, and its cleanup deleted the progress file under the live watcher, mislabeling a cancelled
  mid-run install as a startup failure. Install/Uninstall sweeps pass an infinite per-host timeout
  (like 2016 Clean up and, since Dec 2026, 2016 Install CU — the 3-hour cap also counted the CU transfer
  queue/copy and stopped the agent mid-DISM, leaving the outcome unknown); Scan/Schedule/Verify keep their bounds. The watcher's own 2-minute
  startup check is latched behind `$progressSeen`, so "did not start" can only fire before any
  progress was ever relayed.
- **Servicing-child quiet guidance** — DISM install/remove/query, package expansion and read-only
  component analysis now sample the exact child plus DISM/TiWorker/TrustedInstaller CPU and CBS-log
  activity every 20 seconds. After 45 quiet minutes, repeat at most every five minutes with advice
  to inspect DISM.log/CBS.log and verify host work before conflicting servicing. This is advisory:
  no child kill, automatic retry, terminal failure or released operation ownership. Elapsed time is
  monotonic; per-process CPU baselines tolerate process exit/reuse. Disposal is bounded and queued
  advisory writes check closure under the progress writer lock so they cannot overwrite terminal status.
- **Agent-death probe** — the heartbeat proves the **session**, not the agent (the controller
  synthesizes it even if the agent process is gone). Agent death is caught separately:
  - **Probe mechanics** — during a quiet stretch the controller also probes the scheduled task's
    state (`Get-ScheduledTask`, in-session — no extra WinRM shell) and, once the task has left
    `Running` with no terminal line written, emits a terminal "stopped without reporting a result"
    error (~16s after the agent's last output; mirrors the SMB lane's `service.Query()` guard).
  - **Fail-open** — a failed/null state query is never treated as death; any drained progress line
    disarms a pending alarm.
  - **Schedule vs run-now** — covers **immediate** install/uninstall runs only: a ScheduleAt task
    fires later with no watcher attached, so it keeps the tighter 6h task `ExecutionTimeLimit`
    (run-now uses 12h, purely as the wedged-WUA backstop).
  - **Client-side belt** — if the stream ever ends WITHOUT a terminal status (progress log vanished
    mid-run, or the agent's final line dropped), the lane converts the mid-run last status into an
    honest *"ended without a final result — re-scan to confirm"* failure — a mid-run phase is never
    presented as the final outcome, and the message is pinned non-transient so the retry runner
    can't re-dispatch the install.
- **Typed remoting exceptions** — `PSRunspaceHost.TranslateRemotingException` maps raw failures to
  `RemoteSessionLostException` / `RemoteShellInitException` (at both the connect and invoke phases),
  so the UI shows actionable messages, never "The pipeline has been stopped." or the raw
  InitialSessionState text. A user Stop still maps to "Cancelled"; genuine in-script errors pass through.
- **Servicing-collision guards** — default agent behavior defers on CBS `RebootInProgress`,
  `pending.xml`, `PackagesPending`, CBS `RebootPending` or Windows Update `RebootRequired`.
  An explicit **Install anyway** approval for the captured immediate WUA install can bypass only
  the last two pending-reboot flags. Active/staged transactions still defer; Stage CU, cleanup,
  uninstall and scheduled operations retain the default guard. `PendingFileRenameOperations`
  is not a servicing signal. Nothing here reboots a machine. The task omits `StartWhenAvailable`
  so a missed trigger cannot unexpectedly re-fire at boot.
- **Per-host serialization** — `PatchService` refuses two CBS/DISM ops (install / uninstall /
  Installed-scope scan) on the same host at once, which also catches the cross-tab "same host in two
  tabs" case the per-row UI guard can't see.
- **Server 2016 Stage preconditions** — the Stage step is gated by a scan-this-session check
  (`LastScannedApplicable != null`; a post-reboot rescan satisfies it) and short-circuits boxes that
  are already staged (RebootRequired && StagedThisSession → "Already staged — run Reboot Wave") or
  already current (a pre-Stage UBR read — the same call Verify makes — returns Verified → "Already
  current — skipped"). The already-current check **fails OPEN**: if the UBR can't be read the box is
  staged anyway, so an unreachable read never silently skips a box that needs the patch. Decision
  logic lives in the pure, unit-tested `StagePreconditions` (Vivre.Core/Updates).

---

## UI surfaces

- **Windows Update grid** — Name · Ping · **Status chip** · Reboot message · Windows-update message ·
  **Progress** · Pending reboot · Command result (what's scheduled now reads inline in the update
  message — the dedicated Scheduled-task columns were retired).
- **Unified bottom dock** (shared, full width) — one tabbed panel with a **Close** button that hands
  the height back to the grid. Tabs:
  - **Activity** (always present) — the searchable activity log (right-click a line to Copy / Copy all).
  - **Updates** (focused machine; shown only in Patching with a row focused) — **Applicable |
    Installed** sub-tabs (each grid carries only its relevant columns: Applicable shows download Size,
    Installed shows the install date), a KB/title **filter box**, All/None, a "scanned HH:mm" freshness
    stamp, and Install / Uninstall buttons.
  Opening: the status-bar Activity-log toggle lands on Activity; clicking a machine in Patching opens +
  lands on Updates. Resizable via the splitter.
- **Command bar** (Patching) — Scan and Install, labelled for the current target ("…selected (N)" vs
  "…all"). Source / Include-drivers / Exclude live under the **source-labelled options** toolbar button.
- **Right-click** — Scan / Install selected · **Reboot (force now)** · **Schedule ▸** (Install
  updates / Reboot / Cancel) · **Details…** · **Show messages** · Run script… · Client actions ▸ ·
  Enable WinRM.
- **Per-machine detail window** (Details…) — live state (chip, messages, progress, reboot, scheduled)
  + tabs for Applicable / Installed updates / that machine's Messages.

---

## Reboot-and-verify

A fleet-wide reboot-with-confirmation flow accessible from the right-click menu as **Reboot & verify…**.

### Entry point and confirm gate

`WorkspaceViewModel.RebootAndVerifyAsync` (the `[RelayCommand]`) acts only on the
operator-selected rows. The UI shows a confirm dialog naming each machine before any reboot is
issued — nothing fires autonomously. Cancelling the dialog is a no-op.

### Per-box wave (`RebootWaveRowAsync` → `PatchService.RebootWaveLcuAsync` / `RebootWaveWuaAsync`)

Routing is by `LcuRouting.RebootVerifyLaneFor(computer.OsBuild, computer.RequiresStagedPatching)`:

- **Server 2016 (build 14393) flagged for staged patching** → `RebootWaveLcuAsync` → `DcomRebootReadinessProbe` +
  `UbrConfirmation`. Pre-reboot guard checks TrustedInstaller-stopped + CBS RebootPending to
  avoid rebooting into the 2-hour Stopping hang. Post-reboot UBR is read via `DcomLcuBuildReader`
  and compared to the operator's target UBR; a rolled-back build is caught as Failed (red).
- **All other boxes (incl. a non-flagged Server 2016 box)** → `RebootWaveWuaAsync` → `BasicReachabilityReadinessProbe` +
  `ReadyConfirmation`. Pre-reboot gate is unconditionally ready (no 2016-specific signals to
  check). `ReadyConfirmation` captures the box's `LastBootUpTime` over DCOM/CIM BEFORE the reboot and,
  once it returns, is Confirmed only when the box reports a **newer** boot time (a genuine reboot) —
  NotReady (retry) while it still reads the same/older boot time or can't be reached yet. It never returns
  Failed; whether updates took is determined by the WUA rescan below.

### Reboot execution (`RebootWave.RebootAndCommitAsync`)

`DcomRebootTrigger` holds the **sole shutdown primitive** — it lives in exactly one file
(`DcomRebootTrigger.cs`), enforced by a gate grep. It now has **two callers**, both fired only inside an
operator's explicit, confirmed per-box click (nothing reboots autonomously): the Reboot Wave
(`RebootWave.RebootAndCommitAsync`) and `ForceRebootRunner`'s narrow Kerberos-auth fallback
(**Force reboot**, via `WorkspaceViewModel.RebootForceSelectedAsync` — since e016c4f, when WinRM
shutdown is rejected on a Kerberos-broken box the runner falls back to the same DCOM→SMB/SCM trigger).

**Clock-immune uptime proof.** The wave captures a `BootTimeReading` (the target's own `LocalDateTime` and
`LastBootUpTime`, read in ONE `Win32_OperatingSystem` query via `DcomBootTimeReader`) just before the
graceful reboot, and again while watching. Their difference — the **uptime** — is immune to a clock step:
a uniform shift moves `LocalDateTime` and `LastBootUpTime` equally, so `LocalDateTime − LastBootUpTime`
is invariant. Combined with the wave's own monotonic `Stopwatch`, a reboot is *proven* only when the
current uptime has collapsed by more than a **2-minute margin** (which just absorbs read jitter — a real
reboot shifts the expectation by the whole pre-reboot session uptime plus downtime, always minutes to
days). Any unreadable read returns null and is **never** a false success.

Flow per box:
1. Pre-reboot readiness check — it does **not** fail fast (`945a4cb`): if servicing is still in
   progress the wave **waits it out** on a bounded settle poll (default **20 min**, operator-configurable
   in Settings) and reboots the moment servicing finishes; on window expiry it stops **without rebooting**
   and the row says so.
2. Graceful reboot issued; the since-**ordered** stopwatch starts here (it drives the HardCap/Overdue
   bounds and the "N min since the reboot was ordered" messages). If the graceful DCOM reboot call is refused
   because a session is logged on (**1191** — Active *or* merely disconnected), the FORCED form goes out
   **immediately** on the SAME DCOM session (`5f6d437`) and that box is timed on the forced window from
   the start — it never waits out the graceful window in step 3.
3. Wait up to the go-offline window for the box to drop off TCP-445 — `GoOfflineWindow` = **8 min**
   (`RebootWaveOptions.Default`, the WUA lane) or **20 min** (`ForSlowCommit`, the staged-2016 LCU
   lane — a CBS-heavy box can hold port 445 for 15-20+ min while flushing patches). If it doesn't
   drop, the wave first checks the **uptime proof**: if it proves the graceful reboot already completed
   (the drop just fell between polls), the forced escalation is **suppressed** and it goes straight to
   the commit-watch. Otherwise it **escalates to a forced reboot** (completion of the operator-ordered
   reboot, not an autonomous decision — the proof only ever *suppresses* a force, never adds one), then
   waits `ForcedGoOfflineWindow` — deliberately **2× the graceful window** (16 min / 40 min), since a box
   mid-CBS-commit can hold the network well past the graceful wait. A "shutdown already in progress"
   answer at either step means the box IS going down (slow, not hung) — no escalation, straight to the
   commit-watch. Still up after both windows: red, with an honest "may still be committing (slow), or
   stuck — check console/iLO, or Verify once it's back".
4. Offline watch — `OfflineCeiling` only flags "Overdue — N min since the reboot was ordered" once; the
   clock never stops watching and never fails a box just for being slow. **Confirmation is gated on
   drop-OR-proof:** it runs only after the box was seen leaving the network, or the clock-immune uptime
   proof shows it rebooted — so a box that merely answers slowly on its OLD boot can't be read and
   false-failed as "rolled back" (the 2016 guard, now strengthened by the step-immune proof).
5. When TCP-445 comes back: confirmation strategy runs. `NotReady` → retry (still coming up);
   `Confirmed` → green (Done); `Failed` → red (e.g. rolled-back UBR).
6. **`PostReturnConfirmWindow` (default 30 min):** a box that is back on the network but stays
   *unconfirmable* (unreadable UBR, or never-seen-offline-and-unprovable) for this long ends as the
   **neutral `Unverified` terminal** ("couldn't confirm — use Verify"), not a hang and not a false green.
   The window RESETS every time a poll sees the box offline, so a box that flaps (returns, drops again,
   returns) re-arms it and can still confirm.
7. `HardCap` (default 4.5 h — `RebootWaveOptions.Default`, IRebootWave.cs), measured **since the reboot was
   ordered**: if the box hasn't returned by then, the live loop exits red with "no longer tracking it
   live — use Verify once it's back up". The standalone Verify action is the durable net past the live wave.

**Wave trace.** The wave leaves a permanent, file-only diagnostic breadcrumb (`IActivityLog.Trace` →
`%LOCALAPPDATA%\Vivre\logs\`, never mirrored to the UI panel): reboot dispatches (incl. the channel DCOM
vs SMB/SCM took), each offline-wait entry/exit, one line per commit-watch beat, the proof decisions, and
the terminal result — for post-hoc diagnosis of a box that behaved oddly.

### WHAT IS ACTUALLY REFUSED — the 1191 refusal is a property of the WMI primitive, not of Windows

**Read this before repeating "Windows refuses a graceful reboot when a session exists."** That sentence is
over-broad and appears in several places written before 2026-07-29. What follows supersedes the general
claim; it does **not** change any code, and the DCOM/WMI behaviour it corrects is itself unchanged.

Four distinct facts, each with its evidence:

1. **The WMI/DCOM shutdown call Vivre sends IS refused when any session exists.** Error **1191**
   (`ERROR_SHUTDOWN_USERS_LOGGED_ON`), returned for the graceful flag; the force flag bypasses it.
   **Evidence:** live operator tests plus **38-of-38** DCOM failures across six Vivre log files
   (2026-07-22 → 07-24) being code 1191 with zero other codes — Active **and** disconnected sessions both
   tested directly. **Unchanged and still true.** Full record: docs/dcom-1191-reboot-fallback-findings.md
   § 2.1–2.2 (frozen case file). Everything the 1191 escalation does — `ShutdownReturnCode.Classify`,
   `DcomRebootTrigger`'s same-session escalation, `FallbackForced` — rests on this fact and is unaffected.

2. **`shutdown.exe /r` WITHOUT `/f` is NOT refused.** **Evidence:** 2026-07-29, NYC-FP1, a disconnected
   session confirmed present by `quser`, the call returned **exit 0**. So the refusal belongs to the **WMI
   primitive**, not to Windows: two different shutdown primitives aimed at the same occupied box answer
   differently. Vivre's Force reboot already uses `shutdown.exe` (over WinRM) and has never depended on the
   general claim.

3. **A warned countdown COMPLETES on an occupied box.** **Evidence:** 2026-07-29, NYC-FP1, an **Active RDP
   session**, `/r /t 60` with no `/f` — the box went offline at **69 s** and came back with uptime collapsed.
   Repeated with **Notepad holding UNSAVED text**: offline at **77 s**, rebooted. Unsaved data did not block
   the shutdown. This is the fact that makes a warned-reboot option worth designing at all — the shipped
   `scripts/Reboot/Restart - warn users (5 min).ps1` (`/r /t 300`, no `/f`) both arms **and** completes.

4. **The target box had NO shutdown-timeout tuning.** `AutoEndTasks`, `HungAppTimeout` and
   `WaitToKillAppTimeout` were all **unset** under `HKU\<sid>\Control Panel\Desktop`. Completion therefore
   happened under **stock configuration**, not because the box was configured to auto-kill applications.
   This is recorded because "it only worked because that box was tuned" is the first thing a sceptical reader
   would assume, and it is not the case.

**LIMITS — recorded here so no future reader overstates the above.** One box, one OS version, one blocker
class. **Notepad is a WEAK blocker**: a modal save dialog, a `WM_QUERYENDSESSION` veto, or a slow-stopping
service is **untested**, and any of those could hold or fail a countdown that Notepad did not. Nothing here
establishes a general Windows guarantee — it establishes what one stock box did, twice. And the plainest
limit of all: **the unsaved data was still LOST.** The gain from a warned countdown is *warning time* — a
chance for a person who is present to react — **not data safety**. Do not describe it as protecting work.

**WARN-THEN-FORCE — EVALUATED 2026-07-29, DECLINED. Do not re-chase; build no part of it.** The field
evidence above proves a warned countdown *works*; the operator decision is that it is not wanted. Reboots
here happen inside an **agreed maintenance window**, so a per-box countdown buys a notification the window
already provides, and costs two things: **latency** (every box waits out its countdown before it can go
down) and a **new Abort surface** (a countdown already sent lives in the target's own Windows session —
Vivre cannot recall it by closing a tab or pressing Stop, so shipping one would oblige us to ship an abort
action and an honest-failure story for it). Two further findings from the same spike, recorded so the
reasoning is not re-derived: the standalone Force reboot path has **no escalation to inherit** (see below),
and routing a warned reboot through the trigger's graceful form would get it **silently escalated to forced
by the 1191 path** on exactly the occupied boxes it targets — the opposite of warning anyone.

### Scale model — two throttles, one gate per wave

`_waveThrottle` (static `SemaphoreSlim(256)`) is the concurrency width for the per-box watch
loops. It is effectively unbounded so ALL selected boxes start their offline watch simultaneously
— a slow Server 2016 commit (45 min typical) never blocks a fast box from completing and
reporting.

`_rebootTriggerThrottle` (static `SemaphoreSlim(12)`) caps the burst rate of simultaneous reboot
*issuance* to protect DCs/DNS/auth services from too many boxes dropping off the network at the
same instant. Both throttles are shared across tabs (static fields on the VM) so a multi-tab
fleet scenario doesn't multiply the burst.

`RebootTriggerGate` wraps the trigger throttle semaphore and adds an optional jitter delay
(500 ms default) spread across slots to further stagger reboot commands when many boxes become
eligible at once. The gate is acquired only around the reboot call and released immediately
after — never held through the offline watch — so it never serializes the per-box verify step.

### Post-reboot rescan (read-only)

After `RebootWave.RebootAndCommitAsync` returns `Done`, `ReportPostRebootOutcomeAsync` runs:

1. **Applicable rescan** — `PatchService.ScanAsync(scope=Applicable)` only. This is
   **strictly read-only**: no Install, no Uninstall, no further Reboot is ever called here.
2. **Reboot-still-pending probe** — `IHostRebootProbe.IsRebootPendingAsync`, bounded at **120s**
   (`RebootProbeTimeoutSeconds`, same linked-CTS pattern as the monitor's probe — a wedged CCM
   provider costs ~2 min, not the wave's 4h45m per-host cap). The result is a genuine
   **tri-state**: true = confirmed pending, false = confirmed clean, and unknown (a probe failure,
   Kerberos rejection, or the 120s timeout) renders an honest *"couldn't confirm reboot state —
   re-check"* with a grey "?" reboot dot — NEVER a green "up to date". A probe timeout is swallowed
   into the unknown state (never rethrown — an OCE here would falsely cancel the whole wave).
3. **Outcome selection** — `RebootOutcomeSelector.Select(installed?, failed?, remaining,
   rebootStillPending?, scanFailed)` → one of the `RebootOutcomeMessages` format strings. The
   install counts are nullable and consume-once: stamped only by a REAL install outcome
   (Done/PendingReboot with a nonzero count, never a schedule registration or a failed attempt),
   nulled after the wave reports them, and the *"installed N"* clause is omitted entirely when
   absent — a standalone Reboot & verify never claims "installed 0".

For non-2016 boxes the outcome string replaces `UpdateMessage` as the primary result.
For 2016 boxes the wave's UBR Done message is kept as primary; the rescan appends a
supplementary note (e.g. "· up to date" or "· N update(s) still applicable — run a WUA pass").

**Monitor self-heal of the probe-only Unverified.** The tri-state probe's *unknown* arm leaves the row
`Unverified` (never a false green). Only the `CouldntConfirm` variant — the applicable rescan came back
clean (0 remaining, 0 failed) and the *reboot* alone was left unconfirmed — arms a runtime-only marker
(`Computer.UnverifiedRebootProbeOnly`, set in `ReportPostRebootOutcomeAsync`, cleared by any later
`ApplyStatus`). When the background monitor's reboot-pending probe later answers **definitively clean**
(`false`, not `null`/`true`) on such a row, `MonitorSelfHeal.ShouldSelfHeal` lifts it to green `Done`
(`ProbeRebootPendingAsync`). Every other Unverified variant (couldn't-rescan, scan-failed) leaves the
marker false and can never self-heal; the Kerberos/timeout cohort only ever produces `null`, so it is
structurally unable to reach the heal. Separately, the monitor now skips only **held** rows (an active op)
and **suppressed** rows (a passive op writing `LastStatus`/`LastError`) rather than pausing wholesale — so a
row mid-wave or mid-install keeps its online dot and reboot state live.

### The hand-reboot verify arc runs DETACHED from the monitor pass (load-bearing)

`ReportPostRebootOutcomeAsync` has a second caller: a **hand Force reboot** arms
`Computer.ForceRebootAwaitingVerify`, and when the monitor's reboot-pending probe later answers definitively
clean, `ProbeRebootPendingAsync` runs the same rescan + probe arc so a hand reboot gets the same
verified / *"N remaining"* / Unverified outcome as the wave. **That arc is STARTED, not awaited**
(`_ = RunDetachedVerifyArcAsync`).

**Why detached — don't put it back inline.** It used to be awaited inside the monitor's per-row work, which
runs under `Task.WhenAll` for the whole tab, so one slow verify froze **every row on that tab**. Field-
reproduced 2026-07-28: two force-rebooted rows, ~2m52s of total activity-log silence across ~8 monitor
passes, seven rows holding green Online pills while two boxes were provably down. The arc had also been
handed the raw monitor token, so the caller's 120s deadline covered nothing — cancelling a linked source
never cancels its parent. Fire-and-forget preserves UI-thread affinity **without** `Task.Run` or
`ConfigureAwait(false)`: an un-awaited async method started on the UI thread still captures
`SynchronizationContext.Current` at each of *its own* awaits. Do not add either to this path.

**Ceiling.** `VerifyArcTimeout.Ceiling` = **5 minutes** for the whole arc, sized explicitly rather than
inherited from the probe's 120s (which was sized for one WinRM call). The per-attempt rescan cap
(`ScanAttemptCap`) applies to this arc only — the wave shares the loop and stays uncapped, because a staged
2016 box working through a CU backlog can legitimately exceed it. That per-attempt cap is currently
**inert** on the arc path: it equals the arc ceiling and is armed later, so the ceiling always trips first.

**Three-leg freshness gate.** Detaching means the monitor and operator sweeps keep writing the row while the
arc runs, so before *any* row write the arc re-checks (`ArcResultFreshness`): (1) **generation** — a
per-host counter bumped at all nine non-arc `RebootRequired` writers, so a newer answer supersedes the arc's;
(2) **row-claim** — `_heldRows`/`_monitorSkipRows`, so a Check All / Check Vitals started mid-arc owns the
row; (3) **one-arc-per-host** — `_verifyArcsInFlight`, claimed *before* the awaiting marker is consumed so a
second Force reboot mid-arc is still verified afterwards rather than dropped. The claim gates only the arc —
**never** the operator's reboot.

**What the operator sees.** Timed out → row lands **Unverified** with *"Couldn't rescan after reboot —
re-check"* plus one log line naming the host and tab. Discarded as stale → the arc's own in-progress stamp is
removed and the log says the result was discarded rather than allowed to overwrite fresher state; if the arc
had already written scan results, the row is forced to **Unverified** rather than left on a green
*"Up to date"* it never confirmed. No path here leaves a row green on an unconfirmed reboot, and none leaves
it stuck mid-progress.

### The post-Force-reboot FAST WATCH (1.17.1) — proving a reboot nobody saw

A hand **Force reboot** on a fast-rebooting VM used to leave its row stuck forever. The monitor probes every
20 s and needs `OfflineConfirmThreshold` = 2 CONSECUTIVE misses before it believes a box is down, so its
detection floor is **~40 s** — a VM that reboots in 10–20 s is down and back between two probes and never
flips `IsOnline`. Every downstream write (Last status, Last reboot, the reboot message, the recheck budget,
the degraded flag, the activity-log record) hangs off that offline→online transition, so none of them fired.
Field-reproduced twice on 2026-07-28.

**The fix is observational only** — the reboot the operator ordered is unchanged; only how it is WATCHED
changed. Force reboot captures a `BootTimeReading` baseline before dispatch, then
`StartFastRebootWatch` (`WorkspaceViewModel.cs:6338`) fires a detached per-row watch:

- **`FastRebootWatch.Interval` = 5 s**, **`Window` = 2 min** (`FastRebootWatch.cs:33,38`) — sized to cover
  the monitor's blind spot, not every reboot. Past the window the monitor's own transition is reliable and
  owns the row.
- **Proof is `UptimeRebootProof.IsProven`**, the same clock-immune test the wave uses: uptime
  (`LocalDateTime − LastBootUpTime`, both from ONE query) must have collapsed by more than
  `RebootWave.UptimeProofMargin` = **2 min** (`RebootWave.cs:47`). **Not a boot-time comparison** — a clock
  step (NTP correction on a drifted VM, manual set, DST jump) moves both readings and cancels out, so it
  cannot report a reboot that never happened. An unreadable read returns null and is never a false success.
- **Stand-down beats proof.** `ShouldStandDown(isOnline)` is true the moment the monitor sees the box go
  offline (`FastRebootWatch.cs:71`) — the normal transition then owns the row and a second writer would only
  race it.
- **Give-up is the wave's forced window, not the fast window** (`ShouldGiveUp`, `:79`). Standing down at
  2 min is not the same as giving up: a genuinely slow box must not be called failed while it is still
  legitimately committing. The backstop (`GiveUpUnprovenRebootAsync`, `WorkspaceViewModel.cs:6468`) waits out
  `RebootWaveOptions.Default.ForcedGoOfflineWindow` in **20 s slices**, not one long sleep — a single Delay
  held the per-host watch claim for the whole window even when the monitor resolved the row seconds in, which
  blocked any later Force reboot's watch.
- **Capacity is RESERVED, not jittered.** `FastRebootWatch.MaxConcurrentBulkReads` = **6** of the 8-slot
  shared `_bootTimeThrottle` (`WorkspaceViewModel.cs:208,216`); the remaining 2 are a hard reservation for
  the monitor's own transition read. Jitter only spreads a burst statistically — with 50+ rows the monitor
  can still land behind a wall of waiters. The cap bounds the monitor's worst case to **one read** no matter
  how many rows were force-rebooted.

**What the operator sees.** Proven → the row is written with the transition's OWN strings, so a proven return
is indistinguishable from an observed one. Never proven within the forced window → the row lands
**Unverified** (`VerifyArcTimeout.MarkUnverified`) with a warn line: *"Force reboot: no reboot could be proven
within N min — the box was never seen to go offline and its uptime never reset. Left Unverified."* The
backstop rewrites the row **only** if it is still sitting on the exact status this dispatch wrote (captured at
dispatch, not compared against a literal), so it can never stomp a row another path already resolved. On
cancellation the watch changes nothing at all — *"we learned nothing, so change nothing"*
(`WorkspaceViewModel.cs:6415`).

**BY DESIGN, NOT A DEFECT — the standalone Force reboot path has NO escalation and NO re-dispatch.**
`RebootForceSelectedAsync` (`WorkspaceViewModel.cs:6190-6289`) sends the FORCED form exactly once
(`:6224`) and then only *watches* (`:6249`, `:6271`); it never calls `RebootWave`, so the
graceful→8 min→force escalation described earlier in this section does **not** apply to it. There is nothing
to escalate *to* — the command already carries `/f`. A box that stalls through it is therefore **surfaced,
not retried**: the watch gives up at the forced window and lands the row **Unverified**
(`GiveUpUnprovenRebootAsync` → `VerifyArcTimeout.MarkUnverified`, `:6512`). With warn-then-force declined
(see "WHAT IS ACTUALLY REFUSED" above), that is the correct behaviour — a second unrequested send would be
Vivre deciding to reboot, which the cardinal forbids. **Do not log this as a bug.**

**Known open item (deferred, operator decision 2026-07-28):** neither caller passes a token to
`RebootForceSelectedAsync`, so the watch runs on `CancellationToken.None` — its give-up delay can't be
cancelled by Stop, monitoring-off or tab close, and the per-host claim is held for the whole window. A SECOND
Force reboot on that host inside it gets no watch. See docs/vivre-backlog.md.

### SMB scan fallback on the post-reboot rescan — why it is gated per attempt (2026-07-29)

**The defect.** The post-reboot rescan fires the instant TCP 445 answers — the wave's back-online gate is
`TcpReachabilityProbe` on its default **port 445** — which is by construction **before WinRM is listening**.
A non-Kerberos WinRM failure lands on the scan's `catch (RemoteSessionLostException)`, which fell back to the
SMB/SCM agent lane: an EXE dropped to `\\host\C$\ProgramData\Vivre\agent` and a temporary `Vivre_WUA_*`
LocalSystem service — the pattern SentinelOne scores as Lateral Movement — created on a **healthy** box purely
because WinRM had not finished starting. Field-confirmed 2026-07-28 (eight "couldn't rescan" events, three on
the tagged 1.17.1 build). Note the drop **precedes** service creation, so an event that fails at the UNC path
never reached `CreateService`; "entered the lane" and "created a service" are different counts.

**The fix — a CALL-SITE opt-out, gated per attempt.** `PatchOptions.AllowSmbScanFallback` defaults to
**TRUE**, and only the post-reboot rescan sets it false, and only on its **non-final** attempts. The lane
branches *inside* the catch and returns a `Failed` status. Three deliberate choices:

- **Default TRUE is load-bearing.** The SMB lane is the only way to scan a Kerberos-broken box, so the
  failure polarity is one-way on purpose: a caller that *forgets* the flag re-opens an EDR-noise hole
  (recoverable), never silently strips a cohort's only scan transport (not recoverable).
- **The Kerberos catch is NOT gated.** A host already known to reject Kerberos falls back on attempt 1,
  verifies immediately, and creates exactly one service. That is the intended outcome for that cohort.
- **Branch inside the catch, never a `when` filter.** A filter would let `RemoteSessionLostException` escape
  `ScanAsync` to its callers for the first time and silently change the method's exception contract.

**Why LAST-ATTEMPT-ONLY, and not a blanket suppression.** A red-team pass broke blanket suppression on two
routes, and permitting the fallback on the final attempt closes both:

1. **An unmarked Kerberos box would have lost its rescue.** The wave is all-DCOM (`PatchService` builds it
   with a DCOM trigger, a TCP probe and a DCOM boot-time reader) and makes **no WinRM call**, so nothing has
   marked `HostTransportCache`. A genuine Kerberos rejection requires WinRM to *answer* —
   `PSRunspaceHost.TranslateRemotingException` classifies Kerberos ahead of the transport branch — so a box
   whose listener is not up yet throws **session-lost, not the Kerberos type**, and would have been suppressed
   on every attempt. The final attempt rescues it.
2. **Green rows would have flipped to non-self-healing Unverified.** A successful SMB-lane Applicable scan
   with zero updates maps to `Done` (green); `CouldntRescan` sets `UnverifiedRebootProbeOnly = false`, which
   `MonitorSelfHeal` can never lift. Permitting the last attempt keeps those rows resolvable.

**Why the retry delay went 20s → 60s (attempt count unchanged at 3).** The three attempts now span **~120s**
of delay instead of ~40s, so the final, fallback-permitted attempt lands after the window in which WinRM is
usually still starting. 120s is not a guess — it is the codebase's two existing, independently-reasoned
statements of how long a box may still be coming up after a reboot: `RebootProbeTimeoutSeconds` (120s) and
`FastRebootWatch.Window` (2 min, *"room for a slow-booting VM"*). **The delay was widened rather than the
attempt count** so worst-case scan *work* is unchanged (still 3 attempts at the same per-attempt cap): raising
the count would grow the pathological ceiling on the wave path, where `ScanAttemptCap.For` deliberately
returns null, and could push a row Unverified *later* than it is today. On the detached-arc path
`VerifyArcTimeout.Ceiling` (5 min) is untouched and still trips first, so that deadline is identical, and the
fast-watch clock is not involved.

**Option B — mirroring the install lane's `when` filter onto the scan — is DEAD.** Two independent reasons.
It is locked out by an existing test (`SmbLaneSelectionTests.Scan_falls_back_to_the_smb_lane_on_a_generic_session_loss`
constructs `SessionLostHost(atConnect: false)` and asserts the SMB lane IS called), and `AtConnect` cannot
distinguish the cases anyway: the scan reaches WinRM through `RunRemoteAsync`, whose connect-phase catch sets
`atConnect: true`, so the post-reboot case carries the *same* flag value as the install filter's admitted case.
There is no signal at that layer that separates "WinRM still starting" from "box that needs the lane" — which
is precisely why the decision has to come from the caller.

### Readiness vs offline-detection distinction

- **Readiness probe** (`IRebootReadinessProbe`) — PRE-reboot question: "may we reboot this box
  right now?" For 2016 this guards against rebooting with TrustedInstaller still stopping. For
  other boxes (`BasicReachabilityReadinessProbe`) it always answers Ready — the 2016-specific
  signals don't apply and the reboot was operator-ordered.
- **Offline detection** (`IReachabilityProbe` / `TcpReachabilityProbe`) — POST-reboot question:
  "has the box dropped off the network yet?" Entirely separate from readiness; drives the
  `WaitForOfflineAsync` loop and the online-watch loop in `RebootAndCommitAsync`.

### `RebootOutcomeMessages` — now wired

`RebootOutcomeMessages.cs` defines eight format methods (BackOnlineUpToDate, BackOnlineRemaining,
BackOnlineFailed, InstalledNoReboot, RebootStillPending, BackOnlineRescanFailed,
BackOnlineRebootUnknown, StillRebooting). `RebootOutcomeSelector.Select` calls six of them
(InstalledNoReboot and StillRebooting are excluded — wrong semantic context). The selector is
called from `ReportPostRebootOutcomeAsync` in `WorkspaceViewModel`, closing the full
reboot-and-verify loop.

---

## Deferred

(The done / verified-live status snapshot moved 2026-07-22 to docs/vivre-backlog.md ▸ DONE.)

- Reboot-and-wait as an install option (the agent can reboot; no UI toggle / "waiting…" status yet).
- An SCCM-deployment update lane (only if updates ever get deployed through SCCM here).
- An **update-centric pivot** view — one row per KB across the selected machines ("applies to N,
  install everywhere") for planning a maintenance window by update instead of by machine. Standard in
  fleet patch tools (WSUS/Action1/PDQ); worth building only if by-KB planning becomes a real need.
  The per-machine detail panel covers today's "install all applicable + reboot" workflow.

## General disk cleanup coordination (F01/F09)

Details > Free up disk space is separate from the Server 2016 component-store Clean up.
`PatchService` acquires an app-wide `HostOperationCoordinator` claim before scans, installs,
uninstalls, CU staging, component cleanup, or a wave. Normal patch operations keep their existing
serialization; general disk cleanup is exclusive against these operations and software staging.
Read-only CU verification is unchanged. The shared instance is wired in `App.xaml.cs`.

A cancelled or uncertain operation can outlive the screen that launched it. The coordinator retains
an uncertainty blocker rather than treating cancellation as proof that remote work stopped. Its
message requires checking the host is idle before restarting Vivre. Failed cleanup service recovery
also retains a blocker. This is conservative: some returned patch/staging failures cannot distinguish
confirmed failure from lost observation, so they can require the same check.

Claims coordinate this Vivre process, not other administrators, external scheduled work, or alternate
DNS aliases for the same remote host. Cleanup also checks the target for active servicing processes;
this is an additional check, not a cross-process distributed lock. F12 remains skipped. Use consistent
host names; case, trailing-dot spellings, and known local aliases are normalized.

The protected-path registry at `C:\ProgramData\Vivre\protected-staging-paths.json` records staging
source/destination paths before copy. Stage software also records its temporary candidate and recovery
backup paths before mutation so a retained backup remains protected after a failure. Cleanup refuses
unreadable/corrupt protection data. Built-in
package/work paths are protected independently. Arbitrary custom destinations staged by older builds
or other operator machines cannot be reconstructed automatically; this registry records paths seen
by this installation. No automatic removal of protection entries is included.

## Reboot approval snapshots (F02)

Force reboot and Reboot & verify capture the selected rows before opening their existing confirmation.
The install nudge captures the pending subset of its selected-or-tab install scope. `RebootApproval`
provides concise count/scope wording and retains these rows through approval. Cancellation invokes no
execution callback; a changed row hostname invalidates approval and is reported in Activity. The
force and wave entry methods require explicit rows and cannot fall back to the current selection.

Force prompts disclose forced application closure and unsaved-work loss. The wave prompt preserves
its conditional escalation and existing 8-minute / staged-2016 20-minute wording. Dispatch primitives,
servicing checks, wave timing, scheduled reboot, and arbitrary scripts are unchanged. Local-host
warnings still refer to the captured targets. No new confirmation step is added.

## Software staging transfer lifecycle (F11)

The separate Stage software WinRM fallback creates a temporary local ZIP on disk and streams it in
1 MiB raw chunks. ZIP SHA-256 and the existing package manifest must both pass before replacement.
Payload memory is bounded; manifest metadata and ZIP entry bookkeeping still depend on file count.
Local temporary disk space must accommodate the compressed package.

Each remote transfer has an exact random id/token-owned directory beside the destination. Chunk,
publication, and cleanup scripts check ownership and use an exclusive transfer lock. Cleanup deletes
only known regular files, via a deterministic ownership-coded tombstone that remains retryable after
interruption. Unknown files, reparse points, conflicting paths, and busy locks cause refusal.

The local per-user transfer journal is saved before remote initialization; an exclusive file lease
excludes active transfers and concurrent cleanup retries. Cleanup after failure/cancellation has a
10-second wait budget. Failures retain the exact directory/id and report pending cleanup; a later
explicit staging request to that host retries it. An absent path after unacknowledged initialization
retains the record because a late initializer may still appear; manual record clearance requires
verification that remote execution stopped. Remote initialization runs independently of caller cancellation, but its local wait is capped at
30 seconds and can be cancelled; an abandoned initializer retains its journal without immediate
cleanup. Publication preserves the existing non-cancellable replacement/recovery transaction. Local fixture tests do not establish live server
behavior. Server 2016 CU staging and SMB-first routing are unchanged.

If local archive deletion fails, the result reports its exact path for manual cleanup after local
file handles are released. Its protected-path entry is durable; automatic local-archive retry is not
implemented.


## Stage-only performance boundaries (October 2026)

Stage software remains copy-only and separate from patch installation. Package preparation now checks cancellation between hash reads; the verified replacement/recovery transaction retains its non-cancellable boundary. WinRM manifests above 32 KiB of UTF-8 JSON are sent in 64 KiB raw chunks through the existing owned transfer directory, verified with SHA256, then read under its exclusive lock. SMB uses a bound JSON parameter. Metadata still scales with file count; this does not establish a whole-process memory ceiling or live WinRM/EDR validation.

Protected-path persistence skips duplicate writes and batches each host's temporary paths. Only an explicit confirmed-cleanup verdict retires their exact entries. Recovery paths, uncertain outcomes, final destinations and source protections remain protected. F12 Server 2016 concurrency is unchanged and remains skipped.

## Release 1.17.2 CU copy verification

The Server 2016 AddPackage SMB copy now hashes the source and copied destination with SHA-256 before agent launch, in addition to checking length. It holds the source read-locked during the operation and reuses the staging bounded-buffer hash helper. This adds full source and destination reads; hashing checks cancellation between reads, while a filesystem call or File.Copy can still block. Dummy mapped-share tests cover corruption rejection and copy success, not DISM or server servicing.

## CU staging responsiveness

Package-directory reads and optional full-file SHA-256 validation run in background work, both before the Stage workflow and inside each FullPackageLcuLane stage. The preflight uses the existing workspace operation tracker so Stop can cancel waiting without dispatching staging; repeated clicks in one workspace share the guarded workflow. Per-host cancellation is checked again after validation and before the SMB lane. Row updates retain the UI synchronization context. Validation is not cached or skipped; this fixes dispatcher blocking without changing transfer concurrency, DISM, reboot behavior or hash guarantees.

## Release 1.19.0 operator wording

Install CU (no reboot) copies and installs the CU through DISM and may affect server performance; a later operator-approved reboot completes it. CU lane is a configuration label, not a completion state. Health/Patching paste can create a fresh tab in the same section, and each grid remembers column widths/order independently. These UI changes do not change patch execution or reboot guards.
