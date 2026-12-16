using Vivre.Core.Models;
using Vivre.Core.PowerShell;
using Vivre.Desktop.ViewModels;
using Xunit;

namespace Vivre.Core.Tests.Desktop;

public class SweepPrimitivesTests
{
    [Fact]
    public async Task Completed_work_returns_true()
    {
        using var stop = new CancellationTokenSource();
        Assert.True(await SweepPrimitives.AwaitUnlessStoppedAsync(Task.CompletedTask, stop.Token));
    }

    [Fact]
    public async Task Completed_work_fault_is_rethrown()
    {
        using var stop = new CancellationTokenSource();
        Task failed = Task.FromException(new InvalidOperationException("boom"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SweepPrimitives.AwaitUnlessStoppedAsync(failed, stop.Token));
    }

    [Fact]
    public async Task Cancelled_work_surfaces_cancellation_like_a_plain_await()
    {
        using var stop = new CancellationTokenSource();
        Task cancelled = Task.FromCanceled(new CancellationToken(canceled: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SweepPrimitives.AwaitUnlessStoppedAsync(cancelled, stop.Token));
    }

    [Fact]
    public async Task Stop_returns_false_without_waiting_for_the_work()
    {
        using var stop = new CancellationTokenSource();
        var never = new TaskCompletionSource();
        Task<bool> waiting = SweepPrimitives.AwaitUnlessStoppedAsync(never.Task, stop.Token);
        Assert.False(waiting.IsCompleted);

        stop.Cancel();
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(never.Task.IsCompleted); // returned while the work was still running
    }

    [Fact]
    public void Invalid_budget_throws_and_does_not_hand_back_a_source()
    {
        using var stop = new CancellationTokenSource();
        Assert.Throws<ArgumentOutOfRangeException>(() => SweepPrimitives.PerHostBudget(stop.Token, TimeSpan.FromMilliseconds(-5)));
    }

    [Fact]
    public async Task Per_host_budget_times_out_without_stopping_the_sweep()
    {
        using var stop = new CancellationTokenSource();
        using CancellationTokenSource perHost = SweepPrimitives.PerHostBudget(stop.Token, TimeSpan.FromMilliseconds(1));
        await Task.Delay(TimeSpan.FromSeconds(5), perHost.Token).ContinueWith(_ => { }, TaskScheduler.Default);

        Assert.True(perHost.IsCancellationRequested);
        Assert.False(stop.IsCancellationRequested);
    }

    [Fact]
    public void Per_host_budget_follows_stop()
    {
        using var stop = new CancellationTokenSource();
        using CancellationTokenSource perHost = SweepPrimitives.PerHostBudget(stop.Token, Timeout.InfiniteTimeSpan);
        Assert.False(perHost.IsCancellationRequested);
        stop.Cancel();
        Assert.True(perHost.IsCancellationRequested);
    }

    [Fact]
    public void Admission_splits_busy_rows_in_grid_order_with_existing_wording()
    {
        Computer a = new("A"), b = new("B"), c = new("C");
        SweepPrimitives.Admission admission = SweepPrimitives.Admit(
            [a, b, c], name => name == "B" ? "Checking vitals" : null);

        Assert.Equal([a, c], admission.Eligible);
        (Computer row, string label) = Assert.Single(admission.Skipped);
        Assert.Same(b, row);
        Assert.Equal("Checking vitals", label);
        Assert.Equal("Skipped — busy (Checking vitals running)", SweepPrimitives.Admission.SkipMessage(label));
        Assert.Equal("Started Scan on 2 (1 skipped — busy)", admission.StartedMessage("Scan"));
    }

    [Fact]
    public void Admission_with_nothing_busy_logs_plain_start()
    {
        Computer a = new("A");
        SweepPrimitives.Admission admission = SweepPrimitives.Admit([a], _ => null);
        Assert.Equal("Started sweep on 1", admission.StartedMessage("sweep"));
        Assert.Empty(admission.Skipped);
    }

    [Theory]
    [InlineData(1, "Nothing started — the targeted machine is busy")]
    [InlineData(3, "Nothing started — all 3 targeted machines are busy")]
    public void Admission_all_busy_message(int count, string expected)
    {
        Computer[] rows = Enumerable.Range(0, count).Select(i => new Computer($"H{i}")).ToArray();
        SweepPrimitives.Admission admission = SweepPrimitives.Admit(rows, _ => "Installing updates");
        Assert.Empty(admission.Eligible);
        Assert.Equal(expected, admission.NothingStartedMessage);
    }

    [Fact]
    public void WinRm_dead_end_wording_matches_the_previous_inline_text()
    {
        (string row, string log) = WinRmDeadEnd.Describe("the health check", "Health check", new InvalidOperationException());
        Assert.Equal("WinRM is broken on this box, so the health check can't run remotely here.", row);
        Assert.Equal("Health check skipped — WinRM unavailable on this box.", log);
    }

    [Fact]
    public void WinRm_dead_end_adds_software_redirect_only_on_kerberos_rejection()
    {
        var kerberos = new KerberosWrongPrincipalException("H1", new InvalidOperationException());
        (string row, string log) = WinRmDeadEnd.Describe("custom columns", "Custom columns", kerberos);
        Assert.EndsWith(WinRmDeadEnd.SoftwareRedirect, row, StringComparison.Ordinal);
        Assert.EndsWith(WinRmDeadEnd.SoftwareRedirect, log, StringComparison.Ordinal);
    }
}
