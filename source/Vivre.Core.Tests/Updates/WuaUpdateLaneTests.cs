using Vivre.Core.Operations;
using System.Linq;
using System.Management.Automation;
using System.Text.Json;
using Vivre.Core.PowerShell;
using Vivre.Core.Updates;
using Xunit;

namespace Vivre.Core.Tests.Updates;

public class WuaUpdateLaneTests
{
    // --- source → WUA ServerSelection mapping ---

    [Theory]
    [InlineData(UpdateSource.WindowsUpdate, 2, null)]
    [InlineData(UpdateSource.Managed, 1, null)]
    public void Source_maps_to_server_selection(UpdateSource source, int expected, string? expectedServiceId)
    {
        WuaServerSelection sel = WuaServerSelection.For(source);

        Assert.Equal(expected, sel.ServerSelection);
        Assert.Equal(expectedServiceId, sel.ServiceId);
    }

    [Fact]
    public void Microsoft_update_uses_server_selection_3_and_the_mu_service_id()
    {
        WuaServerSelection sel = WuaServerSelection.For(UpdateSource.MicrosoftUpdate);

        Assert.Equal(3, sel.ServerSelection);
        Assert.Equal(WuaServerSelection.MicrosoftUpdateServiceId, sel.ServiceId);
    }

    // --- exclude filter ---

    [Fact]
    public void ApplyExclude_drops_titles_containing_any_term_case_insensitively()
    {
        IReadOnlyList<SoftwareUpdate> updates =
        [
            Update("2024-05 Cumulative Update for Windows Server"),
            Update("Security Update for SQL Server 2019"),
            Update("Microsoft Silverlight"),
        ];

        IReadOnlyList<SoftwareUpdate> kept = WuaUpdateLane.ApplyExclude(updates, ["sql", "Silverlight"]);

        Assert.Single(kept);
        Assert.StartsWith("2024-05 Cumulative", kept[0].Title);
    }

    [Fact]
    public void ApplyExclude_with_no_terms_returns_everything()
    {
        IReadOnlyList<SoftwareUpdate> updates = [Update("A"), Update("B")];

        Assert.Equal(2, WuaUpdateLane.ApplyExclude(updates, []).Count);
        Assert.Equal(2, WuaUpdateLane.ApplyExclude(updates, ["   "]).Count);
    }

    // --- scan output parsing ---

    [Fact]
    public void ParseScan_reads_typed_updates_and_skips_blank_titles()
    {
        // Distinct Min/Max bytes prove ParseScan reads each field independently (not one value duplicated).
        var rows = new List<PSObject>
        {
            ScanRow("Update A", "5037782", downloaded: true, minBytes: 1048576, maxBytes: 537001984),
            ScanRow("", null, false, 0, 0),
        };

        IReadOnlyList<SoftwareUpdate> updates = WuaUpdateLane.ParseScan(rows);

        Assert.Single(updates);
        Assert.Equal("Update A", updates[0].Title);
        Assert.Equal("5037782", updates[0].ArticleId);
        Assert.True(updates[0].IsDownloaded);
        Assert.Equal(1048576L, updates[0].MinDownloadSizeBytes);
        Assert.Equal(537001984L, updates[0].MaxDownloadSizeBytes);
    }

    // --- progress JSON parsing ---

    [Fact]
    public void TryParseProgress_parses_an_installing_snapshot()
    {
        const string json = """
            {"phase":"Installing","message":"Installing 3 of 8","percent":42,"available":8,"installed":3,"failed":0,"rebootPending":false}
            """;

        Assert.True(WuaUpdateLane.TryParseProgress(json, out HostPatchStatus status));
        Assert.Equal(PatchPhase.Installing, status.Phase);
        Assert.Equal(42, status.Percent);
        Assert.Equal(8, status.AvailableCount);
        Assert.Equal(3, status.InstalledCount);
        Assert.Equal("Installing 3 of 8", status.Message);
    }

    [Fact]
    public void TryParseProgress_parses_an_uninstalling_snapshot()
    {
        // The agent emits "Uninstalling" during RunUninstall — verify it maps to PatchPhase.Uninstalling
        // so the grid chip shows "Uninstalling" rather than the old "Installing" label.
        const string json = """
            {"phase":"Uninstalling","message":"Uninstalling 1 of 2 (KB5037782) — 50%","percent":25,"available":2,"installed":0,"failed":0,"rebootPending":false}
            """;

        Assert.True(WuaUpdateLane.TryParseProgress(json, out HostPatchStatus status));
        Assert.Equal(PatchPhase.Uninstalling, status.Phase);
        Assert.Equal(25, status.Percent);
        Assert.Equal("Uninstalling 1 of 2 (KB5037782) — 50%", status.Message);
    }

    [Fact]
    public void TryParseProgress_maps_pendingreboot_and_reboot_flag()
    {
        const string json = """{"phase":"PendingReboot","message":"Installed 5, reboot required","installed":5,"rebootPending":true}""";

        Assert.True(WuaUpdateLane.TryParseProgress(json, out HostPatchStatus status));
        Assert.Equal(PatchPhase.PendingReboot, status.Phase);
        Assert.True(status.RebootPending);
    }

    [Fact]
    public void TryParseProgress_maps_deferred_to_a_distinct_reboot_pending_phase()
    {
        // The agent's servicing-busy refusal (mirrors Program.cs's Write("Deferred", …, rebootPending:true)).
        // It must map to its OWN phase — never PendingReboot — so the host can keep it from reading as "staged".
        const string json =
            """{"phase":"Deferred","message":"Deferred — a reboot is already pending. Reboot the machine, then re-run.","rebootPending":true}""";

        Assert.True(WuaUpdateLane.TryParseProgress(json, out HostPatchStatus status));
        Assert.Equal(PatchPhase.Deferred, status.Phase);
        Assert.NotEqual(PatchPhase.PendingReboot, status.Phase);
        Assert.True(status.RebootPending);
    }

    [Fact]
    public void TryParseProgress_reads_component_cleanup_access_denied_facts()
    {
        // The agent's access-denied (locked-files) cleanup terminal: a normal "Done" phase carrying the raw
        // facts so the controller's ComponentCleanupClassifier — not the agent — decides the outcome.
        const string json =
            """{"phase":"Done","message":"StartComponentCleanup exit 0x00000005 (access denied); analyzeOk=True reclaimable=0","percent":100,"available":1,"installed":1,"failed":0,"rebootPending":false,"cleanupExit":5,"analyzeOk":true,"reclaimable":0}""";

        Assert.True(WuaUpdateLane.TryParseProgress(json, out HostPatchStatus status));
        Assert.NotNull(status.CleanupFacts);
        Assert.Equal(5, status.CleanupFacts!.ExitCode);
        Assert.True(status.CleanupFacts.AnalyzeOk);
        Assert.Equal(0, status.CleanupFacts.ReclaimablePackages);
    }

    [Fact]
    public void TryParseProgress_leaves_cleanup_facts_null_when_count_absent()
    {
        // analyze couldn't parse: the agent omits "reclaimable", so the count is unknown (null), not 0.
        const string json =
            """{"phase":"Done","message":"locked","cleanupExit":5,"analyzeOk":false}""";

        Assert.True(WuaUpdateLane.TryParseProgress(json, out HostPatchStatus status));
        Assert.NotNull(status.CleanupFacts);
        Assert.Equal(5, status.CleanupFacts!.ExitCode);
        Assert.False(status.CleanupFacts.AnalyzeOk);
        Assert.Null(status.CleanupFacts.ReclaimablePackages);
    }

    [Fact]
    public void TryParseProgress_leaves_cleanup_facts_null_on_an_ordinary_line()
    {
        const string json =
            """{"phase":"Done","message":"Component cleanup complete.","percent":100,"available":1,"installed":1,"failed":0,"rebootPending":false}""";

        Assert.True(WuaUpdateLane.TryParseProgress(json, out HostPatchStatus status));
        Assert.Null(status.CleanupFacts);
    }

    [Theory]
    [InlineData("")]
    [InlineData("__VIVRE_TASK_GONE__")]
    [InlineData("not json")]
    public void TryParseProgress_rejects_non_json(string raw)
    {
        Assert.False(WuaUpdateLane.TryParseProgress(raw, out _));
    }

    [Fact]
    public void TryParseProgress_reads_the_failed_count_on_an_uninstall_summary()
    {
        // The by-design "N could not be removed" (0x800F0825) outcome rides on FailedCount being parsed.
        const string json =
            """{"phase":"Error","message":"Uninstalled 0, 2 could not be removed","percent":null,"failed":2,"rebootPending":false}""";

        Assert.True(WuaUpdateLane.TryParseProgress(json, out HostPatchStatus status));
        Assert.Equal(2, status.FailedCount);
        Assert.Null(status.Percent); // percent:null must map to null, not throw
    }

    [Theory]
    [InlineData("""{"phase":"Installing","percent":"oops"}""")]   // non-integer
    [InlineData("""{"phase":"Installing","percent":99999999999}""")] // overflows Int32
    public void TryParseProgress_tolerates_a_garbled_percent(string json)
    {
        Assert.True(WuaUpdateLane.TryParseProgress(json, out HostPatchStatus status));
        Assert.Null(status.Percent);
    }

    [Fact]
    public void ParseScan_reads_InstalledAt_when_present_and_null_when_absent()
    {
        var withDate = ScanRow("Cumulative (installed)", "5031234", downloaded: true, minBytes: 0, maxBytes: 0);
        var when = new DateTime(2026, 5, 1, 9, 30, 0, DateTimeKind.Local);
        withDate.Properties.Add(new PSNoteProperty("InstalledAt", when));
        var noDate = ScanRow("Optional (installed)", "5045678", downloaded: true, minBytes: 0, maxBytes: 0);

        IReadOnlyList<SoftwareUpdate> updates = WuaUpdateLane.ParseScan([withDate, noDate]);

        Assert.Equal(when, updates[0].InstalledAt);
        Assert.Null(updates[1].InstalledAt);
    }

    [Fact]
    public async Task ScanAsync_reports_installed_count_for_the_installed_scope()
    {
        var result = new PSExecutionResult(
            [ScanRow("Installed cumulative", "5037782", downloaded: true, minBytes: 0, maxBytes: 0)], [], [], HadErrors: false);
        var service = new PatchService(new FakeHost(result), new HostOperationCoordinator());
        var options = new PatchOptions { Scope = UpdateScope.Installed };

        HostPatchStatus status = await service.ScanAsync("NYC-SRV1", options, credential: null);

        Assert.Equal(PatchPhase.Available, status.Phase);
        Assert.Equal(1, status.AvailableCount);
        Assert.Contains("1 installed update", status.Message, StringComparison.OrdinalIgnoreCase);
    }

    // --- scan over the (fake) host ---

    [Fact]
    public async Task ScanAsync_returns_available_count_after_exclude()
    {
        var result = new PSExecutionResult(
            [ScanRow("Cumulative Update", "5037782", false, 0, 0), ScanRow("SQL Server patch", "1234567", false, 0, 0)],
            [], [], HadErrors: false);
        var service = new PatchService(new FakeHost(result), new HostOperationCoordinator());
        var options = new PatchOptions { ExcludeNameContains = ["SQL"] };

        HostPatchStatus status = await service.ScanAsync("NYC-SRV1", options, credential: null);

        Assert.Equal(PatchPhase.Available, status.Phase);
        Assert.Equal(1, status.AvailableCount);
        Assert.Single(status.Updates);
        Assert.Equal("Cumulative Update", status.Updates[0].Title);
    }

    [Fact]
    public async Task ScanAsync_surfaces_an_error_when_the_host_fails()
    {
        var result = new PSExecutionResult([], ["Search failed: 0x80240438"], [], HadErrors: true);
        var service = new PatchService(new FakeHost(result), new HostOperationCoordinator());

        HostPatchStatus status = await service.ScanAsync("NYC-SRV1", new PatchOptions(), credential: null);

        Assert.Equal(PatchPhase.Error, status.Phase);
        Assert.Contains("0x80240438", status.Message);
    }

    // --- the FIRST face as it really arrives over WinRM: Search() THROWS (ErrorActionPreference=Stop) ---

    [Fact]
    public async Task ScanAsync_thrown_transient_search_error_returns_a_transient_status_not_an_exception()
    {
        // Live capture (Dec 2026): 16 boxes showed "Scan failed — Exception from HRESULT: 0x80072EE2" with no
        // retry, because the terminating Search() error was THROWN past TransientRetryRunner.
        var service = new PatchService(new ThrowingHost(new RuntimeException("Exception from HRESULT: 0x80072EE2")), new HostOperationCoordinator());

        HostPatchStatus status = await service.ScanAsync("NYC-SRV1", new PatchOptions(), credential: null);

        Assert.Equal(PatchPhase.Error, status.Phase);
        Assert.True(TransientWuaError.IsTransient(status.Message));
        Assert.Contains("0x80072EE2", status.Message);
        Assert.DoesNotContain("up to date", status.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScanAsync_thrown_error_with_transient_hresult_only_on_inner_exception_is_transient()
    {
        // The code may ride only on the typed HResult of an inner COMException, not in any message text.
        var inner = new System.Runtime.InteropServices.COMException("The operation timed out", unchecked((int)0x80072EE2));
        var service = new PatchService(new ThrowingHost(new RuntimeException("Search failed", inner)), new HostOperationCoordinator());

        HostPatchStatus status = await service.ScanAsync("NYC-SRV1", new PatchOptions(), credential: null);

        Assert.Equal(PatchPhase.Error, status.Phase);
        Assert.True(TransientWuaError.IsTransient(status.Message));
        Assert.Contains("0x80072EE2", status.Message);
    }

    [Fact]
    public async Task ScanAsync_thrown_non_transient_error_still_throws()
    {
        // Terminal throws keep their existing contract (the VM's catch surfaces them at once, no retry).
        var service = new PatchService(new ThrowingHost(new RuntimeException("Exception from HRESULT: 0x80070005")), new HostOperationCoordinator());

        await Assert.ThrowsAsync<RuntimeException>(() => service.ScanAsync("NYC-SRV1", new PatchOptions(), credential: null));
    }

    [Fact]
    public async Task Thrown_transient_scan_error_is_retried_by_the_runner_and_recovers()
    {
        // End to end through the real retry runner: first attempt throws 0x80072EE2, second succeeds.
        var host = new ThrowingHost(new RuntimeException("Exception from HRESULT: 0x80072EE2"))
        {
            AfterThrow = new PSExecutionResult([SearchStatusRow(2)], [], [], HadErrors: false),
        };
        var service = new PatchService(host, new HostOperationCoordinator());
        int retries = 0;

        HostPatchStatus status = await TransientRetryRunner.RunAsync(
            attempt: ct => service.ScanAsync("NYC-SRV1", new PatchOptions(), credential: null, ct),
            maxRetries: 3,
            delay: (_, _) => Task.CompletedTask,
            onRetrying: _ => retries++,
            buildExhausted: HostPatchStatus.Unreachable,
            CancellationToken.None);

        Assert.Equal(1, retries);
        Assert.Equal(PatchPhase.Available, status.Phase);
        Assert.Equal(2, host.Calls);
    }

    // --- the SECOND face: a search that returns without throwing but did not cleanly succeed ---

    [Fact]
    public async Task ScanAsync_clean_success_with_zero_updates_reads_up_to_date()
    {
        // orcSucceeded (2) + no updates → the box is genuinely up to date.
        var result = new PSExecutionResult([SearchStatusRow(2)], [], [], HadErrors: false);
        var service = new PatchService(new FakeHost(result), new HostOperationCoordinator());

        HostPatchStatus status = await service.ScanAsync("NYC-SRV1", new PatchOptions(), credential: null);

        Assert.Equal(PatchPhase.Available, status.Phase);
        Assert.Equal(0, status.AvailableCount);
        Assert.Contains("up to date", status.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScanAsync_succeeded_with_errors_and_zero_updates_is_transient_not_up_to_date()
    {
        // orcSucceededWithErrors (3) + 0 updates: the list is INCOMPLETE, so it must be a transient reach
        // failure (the lane retries it), NEVER a false "up to date". This is the BatchPatch bug we fix.
        var result = new PSExecutionResult([SearchStatusRow(3)], [], [], HadErrors: false);
        var service = new PatchService(new FakeHost(result), new HostOperationCoordinator());

        HostPatchStatus status = await service.ScanAsync("NYC-SRV1", new PatchOptions(), credential: null);

        Assert.Equal(PatchPhase.Error, status.Phase);
        Assert.True(TransientWuaError.IsTransient(status.Message));
        Assert.DoesNotContain("up to date", status.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScanAsync_non_clean_search_ignores_any_partial_updates_it_returned()
    {
        // Even when a non-clean search returned some rows, the result is incomplete and untrustworthy —
        // surface the reach failure, not a misleadingly-short "N updates available" list.
        var result = new PSExecutionResult(
            [SearchStatusRow(3), ScanRow("Cumulative Update", "5037782", false, 0, 0)], [], [], HadErrors: false);
        var service = new PatchService(new FakeHost(result), new HostOperationCoordinator());

        HostPatchStatus status = await service.ScanAsync("NYC-SRV1", new PatchOptions(), credential: null);

        Assert.Equal(PatchPhase.Error, status.Phase);
        Assert.True(TransientWuaError.IsTransient(status.Message));
    }

    [Theory]
    [InlineData(2, false)]  // orcSucceeded — clean, complete
    [InlineData(3, true)]   // orcSucceededWithErrors
    [InlineData(4, true)]   // orcFailed
    [InlineData(5, true)]   // orcAborted
    [InlineData(0, true)]   // orcNotStarted
    public void SearchDidNotCleanlySucceed_is_true_for_anything_but_orcSucceeded(int rc, bool expected) =>
        Assert.Equal(expected, WuaUpdateLane.SearchDidNotCleanlySucceed(rc));

    [Fact]
    public void BuildSearchIncompleteMessage_is_transient_and_never_says_up_to_date()
    {
        string msg = WuaUpdateLane.BuildSearchIncompleteMessage(3);
        Assert.True(TransientWuaError.IsTransient(msg));
        Assert.DoesNotContain("up to date", msg, StringComparison.OrdinalIgnoreCase);
    }

    // --- PatchOptions defaults ---

    [Fact]
    public void PatchOptions_defaults_are_safe()
    {
        var options = new PatchOptions();

        Assert.Equal(UpdateSource.WindowsUpdate, options.Source);
        Assert.Equal(RunBehavior.InstallNow, options.RunBehavior);
        Assert.Empty(options.ExcludeNameContains);
        Assert.True(options.MaxConcurrentHosts >= 1);
        Assert.True(options.PerHostTimeout > TimeSpan.Zero);
        Assert.Null(options.IncludeKbArticleIds);
        Assert.False(options.IncludeDrivers);
        Assert.Equal(UpdateScope.Applicable, options.Scope);
    }

    [Fact]
    public void ParseScan_defaults_IsUninstallable_to_true_when_property_absent()
    {
        // Older rows without the IsUninstallable field default to true so the checklist's
        // checkboxes stay enabled (Applicable-scope assumption).
        var rows = new List<PSObject> { ScanRow("Update A", "5037782", downloaded: true, minBytes: 0, maxBytes: 0) };

        IReadOnlyList<SoftwareUpdate> updates = WuaUpdateLane.ParseScan(rows);

        Assert.True(updates[0].IsUninstallable);
    }

    [Fact]
    public void ParseScan_reads_IsUninstallable_when_emitted_by_the_scan()
    {
        var row = ScanRow("Servicing Stack Update", "5036893", downloaded: true, minBytes: 0, maxBytes: 0);
        row.Properties.Add(new PSNoteProperty("IsUninstallable", false));
        var rows = new List<PSObject> { row };

        IReadOnlyList<SoftwareUpdate> updates = WuaUpdateLane.ParseScan(rows);

        Assert.False(updates[0].IsUninstallable);
    }

    [Fact]
    public void PatchOptions_clone_copies_fields_and_is_independent()
    {
        var original = new PatchOptions
        {
            Source = UpdateSource.MicrosoftUpdate,
            ExcludeNameContains = ["SQL"],
            MaxConcurrentHosts = 9,
        };

        PatchOptions clone = original.Clone();
        clone.IncludeKbArticleIds = ["5037782"];

        Assert.Equal(UpdateSource.MicrosoftUpdate, clone.Source);
        Assert.Equal(9, clone.MaxConcurrentHosts);
        Assert.Equal(new[] { "SQL" }, clone.ExcludeNameContains);

        // A per-host include list set on the clone must not leak back to the shared original.
        Assert.Null(original.IncludeKbArticleIds);
    }

    // --- agent config JSON (the settings the on-target Vivre.UpdateAgent.exe reads) ---

    [Fact]
    public void BuildAgentConfigJson_maps_options_to_agent_keys()
    {
        var options = new PatchOptions
        {
            Source = UpdateSource.MicrosoftUpdate,
            IncludeDrivers = true,
            ExcludeNameContains = ["SQL", " Silverlight "],
            IncludeKbArticleIds = ["5037782", " 5040442 "],
        };

        using JsonDocument doc = JsonDocument.Parse(
            WuaUpdateLane.BuildAgentConfigJson(options, @"C:\Windows\Temp\p.json", "Install"));
        JsonElement root = doc.RootElement;

        Assert.Equal("Install", root.GetProperty("Mode").GetString());
        Assert.Equal(3, root.GetProperty("ServerSelection").GetInt32());
        Assert.Equal(WuaServerSelection.MicrosoftUpdateServiceId, root.GetProperty("ServiceId").GetString());
        Assert.True(root.GetProperty("IncludeDrivers").GetBoolean());
        Assert.Equal(@"C:\Windows\Temp\p.json", root.GetProperty("ProgressPath").GetString());
        Assert.Equal(["SQL", "Silverlight"], [.. root.GetProperty("Excludes").EnumerateArray().Select(e => e.GetString()!)]);
        Assert.Equal(["5037782", "5040442"], [.. root.GetProperty("IncludeKbs").EnumerateArray().Select(e => e.GetString()!)]);
    }

    [Fact]
    public void BuildAgentConfigJson_emits_empty_arrays_and_null_serviceid_for_windows_update()
    {
        var options = new PatchOptions { Source = UpdateSource.WindowsUpdate, IncludeKbArticleIds = null };

        using JsonDocument doc = JsonDocument.Parse(
            WuaUpdateLane.BuildAgentConfigJson(options, "p", "Uninstall"));
        JsonElement root = doc.RootElement;

        Assert.Equal("Uninstall", root.GetProperty("Mode").GetString());
        Assert.Equal(2, root.GetProperty("ServerSelection").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("ServiceId").ValueKind);
        Assert.Empty(root.GetProperty("IncludeKbs").EnumerateArray());
        Assert.Empty(root.GetProperty("Excludes").EnumerateArray());
    }

    [Fact]
    public void Bootstrap_imports_inbox_scheduled_tasks_module_by_system_path()
    {
        string script = WuaUpdateLane.BuildBootstrapScript(
            "Vivre_WUA_test",
            @"C:\ProgramData\Vivre\agent\agent.exe",
            @"C:\ProgramData\Vivre\agent\config.json",
            @"C:\ProgramData\Vivre\agent\progress.jsonl",
            "AA==",
            "e30=",
            new string('0', 64),
            new PatchOptions
            {
                RunBehavior = RunBehavior.ScheduleAt,
                ScheduleAt = DateTime.Now.AddHours(1),
            });

        Assert.Contains(@"System32\WindowsPowerShell\v1.0\Modules\ScheduledTasks\ScheduledTasks.psd1", script);
        Assert.Contains("Import-Module -Name $scheduledTasksModule -ErrorAction Stop", script);
        Assert.True(
            script.IndexOf("Import-Module -Name $scheduledTasksModule", StringComparison.Ordinal) <
            script.IndexOf("$trigger = New-ScheduledTaskTrigger", StringComparison.Ordinal));
        Assert.True(
            script.IndexOf("Import-Module -Name $scheduledTasksModule", StringComparison.Ordinal) <
            script.IndexOf("$action    = New-ScheduledTaskAction", StringComparison.Ordinal));
    }

    [Fact]
    public void Safety_cleanup_imports_scheduled_tasks_before_first_cmdlet()
    {
        string script = WuaUpdateLane.BuildSafetyCleanupScript(
            "Vivre_WUA_test",
            @"C:\ProgramData\Vivre\agent\agent.exe",
            @"C:\ProgramData\Vivre\agent\config.json",
            @"C:\ProgramData\Vivre\agent\progress.jsonl");

        Assert.True(
            script.IndexOf("Import-Module -Name $scheduledTasksModule", StringComparison.Ordinal) <
            script.IndexOf("Get-ScheduledTask", StringComparison.Ordinal));
    }

    // --- helpers ---

    private static SoftwareUpdate Update(string title) => new(title, null, false, 0, 0);

    private static PSObject ScanRow(string title, string? kb, bool downloaded, long minBytes, long maxBytes)
    {
        var o = new PSObject();
        o.Properties.Add(new PSNoteProperty("Title", title));
        o.Properties.Add(new PSNoteProperty("KB", kb));
        o.Properties.Add(new PSNoteProperty("IsDownloaded", downloaded));
        o.Properties.Add(new PSNoteProperty("MinSizeBytes", minBytes));
        o.Properties.Add(new PSNoteProperty("MaxSizeBytes", maxBytes));
        return o;
    }

    // The search-outcome status row the scan script emits ahead of the update rows (no Title, so ParseScan
    // skips it; only ScanAsync's result-code check reads it). resultCode 2 = orcSucceeded (clean).
    private static PSObject SearchStatusRow(int resultCode)
    {
        var o = new PSObject();
        o.Properties.Add(new PSNoteProperty("SearchResultCode", resultCode));
        return o;
    }

    /// <summary>Throws <see cref="Error"/> on the first remote run (as a terminating remote-script error
    /// does), then returns <see cref="AfterThrow"/> if set, otherwise throws again.</summary>
    private sealed class ThrowingHost : IPowerShellHost
    {
        public ThrowingHost(Exception error) => Error = error;

        public Exception Error { get; }

        public PSExecutionResult? AfterThrow { get; init; }

        public int Calls { get; private set; }

        private Task<PSExecutionResult> Next()
        {
            Calls++;
            return Calls > 1 && AfterThrow is not null ? Task.FromResult(AfterThrow) : Task.FromException<PSExecutionResult>(Error);
        }

        public Task<PSExecutionResult> RunLocalAsync(string script, CancellationToken cancellationToken = default) => Next();

        public Task<PSExecutionResult> RunRemoteAsync(
            string host,
            string script,
            PSCredential? credential = null,
            int port = 5985,
            bool useSsl = false,
            CancellationToken cancellationToken = default,
            bool background = false) => Next();

        public Task<PSExecutionResult> RunRemoteStreamingAsync(
            string host,
            string script,
            Action<PSObject> onOutput,
            PSCredential? credential = null,
            int port = 5985,
            bool useSsl = false,
            CancellationToken cancellationToken = default,
            bool background = false) => Next();
    }

    private sealed class FakeHost : IPowerShellHost
    {
        private readonly PSExecutionResult _result;

        public FakeHost(PSExecutionResult result) => _result = result;

        public string LastScript { get; private set; } = string.Empty;

        public Task<PSExecutionResult> RunLocalAsync(string script, CancellationToken cancellationToken = default)
        {
            LastScript = script;
            return Task.FromResult(_result);
        }

        public Task<PSExecutionResult> RunRemoteAsync(
            string host,
            string script,
            PSCredential? credential = null,
            int port = 5985,
            bool useSsl = false,
            CancellationToken cancellationToken = default,
            bool background = false)
        {
            LastScript = script;
            return Task.FromResult(_result);
        }

        public Task<PSExecutionResult> RunRemoteStreamingAsync(
            string host,
            string script,
            Action<PSObject> onOutput,
            PSCredential? credential = null,
            int port = 5985,
            bool useSsl = false,
            CancellationToken cancellationToken = default,
            bool background = false)
        {
            // Replay the fake result as a synthetic stream so install/uninstall tests can
            // exercise the streaming-controller path the same way they used to for polling.
            LastScript = script;
            foreach (PSObject row in _result.Output)
            {
                onOutput(row);
            }
            return Task.FromResult(_result);
        }
    }
}
