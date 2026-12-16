# Vivre best-practices audit — 2026-12-16

> Point-in-time record, never edited after the fact. Live status belongs in vivre-backlog.md.
> Baseline: master 802051c (release 1.22.1). Review only: no application code, settings, or remote machines were changed.

## Verdict

Vivre's foundations are sound: no sync-over-async on UI paths, consistent CommunityToolkit.Mvvm use, grid virtualization on, theme brushes via DynamicResource, LDAP/WQL inputs escaped, credentials kept out of shared settings, and broad Core test coverage (1,650 tests). The main weaknesses are **structural**: copy-pasted per-machine operation code, a 7,554-line `WorkspaceViewModel`, workflow logic in window code-behind, and no CI or analyzer policy. The audit also found **four behaviour defects** (W1, R7, R6, X4) and **three security issues worth fixing** (S1, S3, S2).

Totals: about 65 findings across six lanes (some overlap between lanes; cross-references are noted). Items already recorded in vivre-backlog.md, the 2026-10-14 comprehensive/performance audits, the 2026-10-20 UI/UX review and vivre-review-decisions.md were excluded unless the current code still showed a new problem.

## Method and evidence limits

- Six read-only review lanes: .NET/async (A), WPF/MVVM/XAML (W), security (S), tests/tech debt (T), reuse/architecture (R), UX of Health/Cross-Domain RDP/People (X). Checklists from the installed engineering code-review, security-review, tech-debt, testing-strategy and architecture skills, Microsoft WPF/.NET guidance, WPF-UI docs, and the WPF skill checklists the operator supplied (MVVM boundaries, Dispatcher use, virtualization, DynamicResource theme brushes, AutomationProperties).
- WinUI 3 guidance (microsoft/win-dev-skills `winui`) does not apply to a WPF app. Only its `winappcli` packaging skill would apply, and only if MSIX replaces the ZIP.
- Coordinator checks on Linux (Ubuntu SDK 10.0.116, global.json pin overridden in a scratch copy): Core and Desktop (`-r win-x64`) build with 0 errors; only NU1902 warnings (known). Core tests: 1,497 passed, 153 failed, 1,650 total — the same Windows-only failures as the master baseline. `tools/reboot-primitive-gate.sh`: PASS. An opt-in `AnalysisLevel=latest-recommended` build of Core reports ~70 CA warnings (CA1305 culture ×17, CA1068 token position ×14, CA1859 ×6, CA1001 disposable owners ×4, CA2016 token not forwarded ×2, others).
- Not performed: running the WPF app, screen-reader/DPI checks, live WinRM/WUA/RDP, a dependency vulnerability scan with restore against the advisory feed.
- "Verified" below means the coordinator re-read the cited code. Others were read and traced by a lane reviewer only and are listed under *Not independently re-verified*.

## Top priorities

| # | ID | Sev | Finding |
|---|----|-----|---------|
| 1 | W1 | High | Updates dock filter hides rows but All/Uninstall act on the hidden ones; the filter leaks to other machines and the Details window. |
| 2 | R7/T1 | High | Shipped `Restart - if reboot pending.ps1` counts PendingFileRenameOperations, which the app deliberately excludes — it force-reboots boxes the grid shows as not pending. |
| 3 | S1 | High | WUG lane accepts any TLS certificate while sending the WUG admin password. |
| 4 | R1/R2 | High | Sweep engine and per-machine remote-call skeleton are copy-pasted (4 Stop-race copies, 14 per-host timeout budgets, 4 copies of the WinRM-broken catch arm). |
| 5 | X1 | High | Cross-Domain RDP failures (no address, credential read failure, save failure) go only to the Activity log, which the RDP page hides. |
| 6 | T2 | High | ~160 Windows-only tests are not marked or skipped; one returns early and passes on Linux without asserting. |
| 7 | A1/W2 | Med | No exception stack trace is written anywhere; global handlers log type + message only. |
| 8 | R6 | Med | `DcomVitalsProbe` turns a StdRegProv access-denied return into a definite "no reboot pending". |
| 9 | S3/R5 | Med | Six copies of the PowerShell single-quote escaper miss curly quotes (U+2018–U+201B); package names flow into remote scripts. |
| 10 | T3/A10 | Med | No CI, no `Directory.Build.props`, `.editorconfig`, analyzers or warning policy. |

## Findings by lane

### Reuse and architecture (R) — the operator's "built like a professional app" ask

- **R1 High — Two sweep engines.** `RunSweepAsync` (WorkspaceViewModel.cs:2944) and `RunPatchSweepAsync` (:3090) repeat ~50 lines (busy-skip split, narration, BeginOperation, Stop race). The `Task.WhenAny(work, Task.Delay(Timeout.Infinite, token))` race appears 4 times. Redesign: one `RunRowsAsync(SweepSpec)`; replace the race with `work.WaitAsync(token)`. ~120 lines removed. Effort M.
- **R2 High — Per-row remote-call skeleton copied.** 14 `CancelAfter` per-host budgets, 8 copies of the timeout-vs-Stop filter, 4 copies of the "WinRM is broken on this box" arm (WorkspaceViewModel and ScriptRunnerViewModel). Redesign: `RemoteRowCall.RunAsync<T>` returning a closed `RowOutcome<T>`; each row keeps its own wording. ~200–250 lines. Effort M–L. The schedule-reboot script literal (gate SITE 4) must stay in WorkspaceViewModel.cs.
- **R3 Med — "local? RunLocal : RunRemote" written 11 times**, plus 5 `IsLocal` wrappers. Redesign: `IPowerShellHost.RunOnHostAsync` default method routing into PSRunspaceHost. Effort S. ForceRebootRunner.cs is gate-manifested: change dispatch lines only.
- **R4 Med — PSObject/JSON property readers copied into 8 classes** (`GetString` byte-identical 7×). Redesign: `PSObjectReader` / `JsonElementReader` extension methods. ~120 lines. Effort S.
- **R5 Med — Single-quote escaper copied 6×** (see S3). Redesign: `PsLiteral.Quote` on `CodeGeneration.EscapeSingleQuotedStringContent`. Effort S.
- **R6 Med — DCOM/CIM session boilerplate in 9 classes; StdRegProv handling in 4.** Bug: `DcomVitalsProbe.cs:214,236` `rv is not null && Convert.ToUInt32(rv) == 0` maps access-denied (rv=5, no exception) to `false` instead of unknown. Redesign: `DcomSession.RunAsync<T>` and a `StdRegProv` helper returning Present/Absent/Unknown. Effort M. Leave DcomRebootTrigger.cs (gate) last or untouched.
- **R7 Med (High impact via T1) — Pending-reboot rule implemented 8 times and the copies disagree.** HostRebootProbe also checks a pending rename; ConfigMgrClient/VitalsProbe don't; the two shipped scripts add PendingFileRenameOperations. Redesign: `PendingRebootSignals` constants/fragment shared by Core scripts; align the shipped scripts by hand (operator sign-off — reboot path).
- **R8 Med — Shared settings re-read from disk in bound getters and per row.** `MonthlyCuDisplay`/`LcuPackagesFolder` (WorkspaceViewModel.cs:3876/3879) call `_shared.Load()` (uncached file read) on each binding refresh; 11 `_shared.Load()` calls in the file, three per row during sweeps, so one wave can mix `TargetUbr` values if another operator saves mid-wave. Redesign: snapshot once per sweep; back getters with the existing cache. Effort S. (Same as W7.)
- **R9 Med — Optional dependencies silently fall back to private instances.** `WorkspaceViewModel` (:970–973) does `?? new AppSettingsStore()`, `?? new SharedSettingsStore()`, `?? new HostOperationCoordinator()`; `App.xaml.cs` `NewWorkspace` never passes the two stores, so every tab builds its own. Five windows field-initialize `new SharedSettingsStore()`. Same pattern in PatchService, DeploymentService, ScriptRunnerViewModel. A forgotten coordinator argument would silently split the app-wide coordinator CLAUDE.md requires. Redesign: required parameters plus a `WorkspaceServices` record (25-parameter constructor). Generic Host is **not** recommended: small static graph and load-bearing startup code. Effort M.
- **R10 Med — God classes and view-to-view casts.** WorkspaceViewModel.cs 7,554 lines (~9 concerns); MainWindow.xaml.cs 2,030 (install flow, ~450 lines of saved-list management, layout probe). Views cast to MainWindow in 8 places; MainWindow walks the visual tree to find views. Redesign: partial-class split by lane first (reboot methods stay in the original file — gate), then extract controllers and an `IShellNavigator`. Effort L.
- **R11 Low–Med — No dialog service.** 27 `MessageBox.Show` calls mixed with WPF-UI `MessageBox` blocks in 8 files. Redesign: `IDialogService` (Confirm/Inform/Error, all WPF-UI) — also makes confirm flows testable. Effort M.
- **R12 Low — Clipboard handled three ways** (see W5). Redesign: `ClipboardText.TryCopy`.
- **R13 Low — Small duplicates:** LDAP escape + signed/sealed connection setup twice; two powershell.exe 5.1 launchers in WugMaintenance; WinRM→DCOM vitals rescue twice in one method; ~20 full-list fleet scans per timer tick (`CuLaneProgress.From` computed twice).
- **Already well factored (keep):** SCCM client actions are table-driven (`ScheduleAction`), CSV escaping is shared, reboot confirm/execute uses `RebootApproval`, `WorkspaceActions` shares toolbar/right-click entry points.

### WPF / MVVM / XAML (W)

- **W1 High — Updates dock filter.** `MainWindow.xaml.cs:974–989` sets a filter on `CollectionViewSource.GetDefaultView(...)` of the machine's update collections — the default view is shared by every binding, including the Details window. It is applied to the newly focused machine only and never cleared from the previous one. `SetAllUpdatesSelected` (WorkspaceViewModel.cs:2520) ticks the full list and `OnUninstallChecked` (:996) counts the full list, so All → Uninstall checked includes updates the filter hides. Fix: a dock-owned `CollectionViewSource`; All/None act on visible rows; state any hidden ticked count in the confirm. Needs a test that a hidden ticked update is never dispatched.
- **W2 Med — Crash handlers** (same as A1): wire first in `OnStartup` (currently after ~30 services are constructed) and log `ex.ToString()`.
- **W3 Med — Windows high-contrast and "System" theme not followed.** No use of `ApplicationThemeManager.IsSystemHighContrast()` or `SystemThemeWatcher`. Needs a real high-contrast check.
- **W4 Low — Status brushes from converters** (`StatusBrushConverter`) are snapshots and go stale on a live Light↔Dark switch; use DataTriggers with DynamicResource setters.
- **W5 Low — Clipboard:** `WorkspaceView.xaml.cs:709,734,753` unguarded (`COMException` when RDP clipboard redirection locks it); `MainWindow.xaml.cs:1041` empty catch; "Copy all" copies the filtered Activity view; Help says three columns, four are produced.
- **W6 Low (measure first) — Every selection change forces two synchronous toolbar re-layouts** in compact mode (`AdaptiveLayoutController.RefreshToolbar`).
- **W7 Low** — same as R8.
- **W8 Low–Med — Safety-critical install flow (`RunInstallFlowAsync`, MainWindow.xaml.cs:1153) lives in window code-behind**, untestable except for static helpers. Move behind an interaction class with an `IDialogService` seam (the `StagedInstallInteraction` pattern).
- **Checked and fine:** virtualization with recycling on Computer/Update grids; no synchronous `Dispatcher.Invoke`/`.Result` in Desktop; timers and event subscriptions symmetric; XAML theme brushes DynamicResource; icon buttons named; consistent `[ObservableProperty]`/`[RelayCommand]`. **DPI:** no app.manifest (System-aware) is deliberate — the RDP/FCM findings depend on it; do not switch to PerMonitorV2 without an RDP regression pass.

### .NET / async (A)

- **A1 Med — No stack traces anywhere.** `App.xaml.cs:97,107,112` log `GetType().Name: Message`; `IActivityLog` has no `Exception` overload. Fix: `Error(machine, message, Exception)` writing the exception to the Serilog file sink; UI keeps the short line.
- **A2 Med — Fire-and-forget tasks without fault logging.** `_ = RunInstallFlowAsync(...)` (MainWindow.xaml.cs:1117) has no try/catch; `_ = MonitorRowsAsync(...)` (WorkspaceViewModel.cs:1469,1575) catches only cancellation. Fix: one `Forget(activity, context)` helper for the ~27 `_ = …Async()` sites.
- **A3 Med — Install silence watchdogs use the wall clock.** `WuaUpdateLane.cs:241,252` and `SmbAgentLane.cs:325,408` use `DateTime.UtcNow`; a forward clock step >90 s (VM resume, NTP step) falsely fails a running install and the SMB lane then stops the agent service. Fix: `Stopwatch.GetTimestamp()` / `TimeProvider` (the controller-side twin of the reboot-monitor clock-immunity rule).
- **A4 Low–Med — Local runspace `Open()` is synchronous on the caller's (UI) thread** and leaks the runspace if it throws (`PSRunspaceHost.cs:32,47,68,90`).
- **A5 Low — Bare catches that drop diagnostics** (WorkspaceViewModel.cs:4326, 5004, 7521; SoftwareCheckWindow.xaml.cs:158 swallows a settings-save failure, against F10).
- **A6 Med** — god class (see R10). **A7 Low** — optional coordinator (see R9).
- **A8 Low — `async void` on non-handlers:** `CloseTabWithGuard`, `CloseTabs`, `ConfirmDeleteList` (MainWindow), `Edit` (PeopleView).
- **A9 Low — `null!` on genuinely null values** (SmbAgentLane.cs:208,215); UpdateAgent has nullable disabled; `Process.Start` results not disposed in LcuPackageNeededDialog.
- **A10 Low–Med — No analyzers** (see T3). `Microsoft.VisualStudio.Threading.Analyzers` would catch A2/A8 automatically.
- **A11 Low (measure first) — Per-host WinRM slot released while an abandoned `Open()` may still be connecting** (PSRunspaceHost.cs:112/166–176).

### Security (S)

- **S1 High — WUG TLS validation always returns true** (`WugMaintenance.cs:353`) before `Connect-WUGServer -Credential` with the WUG admin password. Attacker: network path or local user (via S2). Fix: keep the compiled runspace-free delegate (cold-start reliability fix depends on it) but accept only `SslPolicyErrors.None` or a pinned SHA-256 thumbprint passed by environment variable. Validate under real PowerShell 5.1; update `WugSslTrustTests`.
- **S2 Med — Shared settings are writable by any authenticated local user** (ProgramData ACL, Authenticated Users Modify) and hold `WugServer`, `PackagesFolder`, `LcuPackagesFolder`. A local user can redirect the WUG dialog's pre-filled server (credential capture with S1) or the packages share (staged fleet-wide). Design decision needed: move WugServer/PackagesFolder to per-user settings, or restrict the ACL to an operators group.
- **S3 Med — Curly-quote injection in remote scripts.** `PackagePublication.cs:255` `Quote` escapes `'` only; PowerShell also treats U+2018–U+201B as single quotes. `package.Name` (folder/file name from the packages folder) reaches a script run on each staging target. Same helper in StagingTransferScripts, DiskCleanupScript, SoftwareProbe, CustomColumnProbe, RemediationService. Fix: `CodeGeneration.EscapeSingleQuotedStringContent` or `AddParameter`; add a U+2019 test.
- **S4 Med — Pre-created agent folder keeps an attacker owner** (owner retains WRITE_DAC after Vivre's DACL is applied), opening a swap window before SYSTEM execution. Set owner to Administrators, refuse reparse points, re-hash before start. Fold into the deferred S-1 decision.
- **S5 Med — Staged installers default to `C:\Windows\Temp\VivrePackages`** with no ACL/owner hardening; a local user can pre-create it and replace an installer the admin later runs elevated.
- **S6 Low — WUG module auto-installed unpinned and PSGallery set to Trusted** persistently for the user.
- **S7 Low — Agent signature checked only at publish; no runtime Authenticode check; `publish.ps1` signs without `-TimestampServer`** (signature invalid once the certificate expires).
- **Checked and fine:** LDAP escaping (RFC 4515) with signing/sealing; constant WQL; no BinaryFormatter/TypeNameHandling; WinRM Negotiate only; session-only SecureString credentials; DPAPI CurrentUser + entropy for RDP; no passwords in logs; CSV formula-injection neutralised; script/list name traversal blocked.

### Tests, build and tech debt (T)

- **T1 High** — see R7 (shipped reboot script disagrees with the grid).
- **T2 High — Windows-only tests are neither marked nor skipped.** ~160 tests in 14 files; no `Trait` anywhere; `PSRunspaceHostTests.cs:107` returns early on non-Windows and reports PASS without asserting. Fix: `[WindowsFact]`/`[WindowsTheory]` that set `Skip` (the `FileSymlinkTheoryAttribute` pattern) and a `Requires=Windows` trait. No assertion changes.
- **T3 Med — No CI or build-quality enforcement.** No `.github/`, `Directory.Build.props`, `.editorconfig`, `TreatWarningsAsErrors` or `AnalysisLevel`; lock files only for Vivre.Core; `InformationalVersion` uses `DateTime.Now`. Fix: windows-latest GitHub Actions job (locked build, test, reboot gate) and analyzers at suggestion severity first.
- **T4 Med — Desktop view-model logic has almost no xUnit coverage.** Pure files with no WPF dependency (`RebootTriggerGate`, `ShellViewModel`, `WorkspaceListActions`, `ScheduledTaskCancellation`, `DeployPackaging`) are untested; PerformanceAudit exercises VMs but is manual. Fix: `Vivre.Desktop.Tests` (net10.0-windows) or link the pure files into Core.Tests.
- **T5 Med — Timing-dependent tests** (e.g. WuaUpdateLaneStreamingTests 40 ms heartbeat vs 70 ms timeout; RebootWaveTests Stopwatch windows). Fix with `TimeProvider`/FakeTimeProvider (read reboot-monitor-arc-findings first).
- **T6 Med** — WorkspaceViewModel grew from ~6,971 (2026-10-05) to 7,554 lines.
- **T7 Med** — see R7.
- **T8 Med — Packages behind on servicing:** Microsoft.PowerShell.SDK 7.6.7 → 7.6.11; System.Security.Cryptography.Xml/Pkcs 10.0.13 → 10.0.16; ProtectedData 10.0.5 → 10.0.16. Majors (xunit v3, Serilog.Sinks.File 8, MMI 4, Test SDK 18) are separate work. Smoke-test remoting after the PowerShell SDK patch.
- **T9 Low** — leftover one-time `migrate-to-src.ps1`. **T10 Low** — commented empty C# catches (ScriptLibrary, ComputerListStore, WugMaintenance) conflict with the "no empty catch" rule. **T11 Low–Med** — DcomVitalsProbe, DcomLcuBuildReader, AdPeopleLookup, ExclusiveFileLease have no direct tests. **T12 Low** — CleanupIntegrationTests builds DeploymentService with the default (real %LOCALAPPDATA%) journal path and leaves a temp dir.
- **Checked and fine:** docs/key-file-path-map.md paths all exist; CLAUDE.md constants and gate counts match; no TODO/HACK/FIXME; tests use temp directories for settings/stores; RebootPrimitiveGateTests refuses an empty scan.

### UX — Health, Cross-Domain RDP, People (X)

- **X1 High — RDP failures are invisible on the RDP page.** `CrossDomainRdpViewModel.ConnectTo` writes "has no server address", credential-read and missing-login failures to Activity and returns true to suppress a dialog; Add/Edit save failures likewise. The Activity dock is not visible in the RDP section. Fix: an InfoBar at the top of the RDP pane with the latest RDP warning/error.
- **X2 Med — SCCM client-action results land in "Last status", the last of 14 columns**, while "Command result" (3rd) stays blank. Write the outcome to Command result too. (Screenshot needed for visibility at normal width.)
- **X3 Med — No selection-scoped Ping / Check vitals / SCCM action on the Health toolbar**; Patching has Scan (N)/Install (N).
- **X4 Med — Health "Done" chip is always empty**: it filters `PatchState == Done`, which Health tabs never set; Help (HelpContent.cs:223) tells users to rely on it. Remove it from Health or redefine as "Healthy".
- **X5 Med — "Remove offline — all in tab" has no count, no undo, no active-work guard**; feedback is log-only. One-batch Undo keeps the friction rule.
- **X6 Med — RDP tabs show no connection state**; a dropped background session looks live.
- **X7 Med — Connecting to an already-open host opens a duplicate tab** (and usually takes over the first session).
- **X8 Med — People "Copy all resolved emails" works mid-lookup** and counts not-yet-checked rows as "unresolved".
- **X9–X14 Low:** Add host doesn't show target folder/inherited login and saves a blank password silently; "Disconnect" closes the tab while a drop keeps it; a confirm on a reversible drag-move and misleading Remove text; RDP empty state names an "Add Host" button that reads "Host"; Health/Patching header vocabulary differs (Online vs Ping, Reboot/Pending vs Pending/Reboot); copied emails are newline-separated (Outlook paste untested).

## Redesign roadmap (incremental, behaviour-preserving)

1. Pure Core helpers: `PsLiteral` (fixes S3), `PSObjectReader`/`JsonElementReader`, `RunOnHostAsync`, shared LDAP setup. Run the reboot gate after touching ForceRebootRunner.
2. Logging: exception overload + `Forget` helper (A1, A2), stack traces in crash handlers.
3. Test hygiene and CI: `[WindowsFact]` skips (T2), GitHub Actions on windows-latest, analyzers at suggestion severity (T3/A10).
4. Settings snapshot per sweep (R8) and required dependencies / `WorkspaceServices` (R9).
5. `DcomSession` + `StdRegProv` helper with the access-denied tri-state fix (R6).
6. `RunRowsAsync(SweepSpec)` then `RemoteRowCall`, one row method per commit (R1, R2).
7. `IDialogService`, clipboard helper, install-flow interaction class (R11, R12, W8).
8. WorkspaceViewModel partial-class split, then controllers and `IShellNavigator` (R10). Reboot-token lines stay in their manifest files.
9. Operator decisions first: R7 script alignment (reboot path), S2 settings ACL/location, S4 with S-1.

## Not independently re-verified by the coordinator

Read and traced by a lane reviewer, not re-read by the coordinator: R3–R5 exact counts, R10 cast sites, R13; W3–W6; A4, A5, A8, A9, A11; S2 data flow, S4, S5, S6, S7; T5, T8 versions (queried from nuget.org by the reviewer), T11, T12; X2, X3, X5–X14. UX items marked as needing a screenshot (X2, X6, X7, X14) are unconfirmed in the running app.
