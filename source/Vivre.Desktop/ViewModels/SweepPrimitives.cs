using Vivre.Core.Models;

namespace Vivre.Desktop.ViewModels;

/// <summary>
/// Shared building blocks for WorkspaceViewModel's sweeps (Ping/Vitals/Health, Scan/Install, client
/// actions, Enable WinRM). Each sweep used to hand-write these; they live here once so a fix reaches
/// every sweep. Free of WPF types so Vivre.Core.Tests links and tests this file directly.
/// </summary>
internal static class SweepPrimitives
{
    /// <summary>
    /// Awaits <paramref name="work"/> unless <paramref name="stop"/> fires first. Stop must free the UI
    /// immediately, even while a row's remote call is still unwinding (a rebooting host on a WinRM
    /// connect, a CIM call on a background thread), so the work is raced against cancellation rather
    /// than blocked on.
    /// </summary>
    /// <returns><see langword="true"/> when the work finished (its result/fault is observed and rethrown
    /// here, exactly as a plain <c>await work</c>); <see langword="false"/> when Stop won — the orphaned
    /// work then tears down on its own and its eventual fault is observed so it can never surface as an
    /// unobserved-task error.</returns>
    public static async Task<bool> AwaitUnlessStoppedAsync(Task work, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(work);
        Task cancelled = Task.Delay(Timeout.Infinite, stop);
        if (await Task.WhenAny(work, cancelled) == work)
        {
            await work; // completed normally — observe results/exceptions
            return true;
        }

        _ = work.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        return false;
    }

    /// <summary>A per-host time budget linked to the sweep's Stop token. Catch filters tell the two
    /// apart with <c>when (perHost.IsCancellationRequested &amp;&amp; !stop.IsCancellationRequested)</c>
    /// (timed out) versus <c>stop.IsCancellationRequested</c> (Stop). Caller disposes.</summary>
    public static CancellationTokenSource PerHostBudget(CancellationToken stop, TimeSpan budget)
    {
        var perHost = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            perHost.CancelAfter(budget);
            return perHost;
        }
        catch
        {
            perHost.Dispose(); // an invalid budget must not leak the linked registration
            throw;
        }
    }

    /// <summary>The busy-row admission split shared by the Health and Patching sweeps.</summary>
    /// <param name="rows">Targets in grid order.</param>
    /// <param name="holderLabel">Returns the label of the running operation that holds a row, or
    /// <see langword="null"/> when the row is free.</param>
    public static Admission Admit(IReadOnlyList<Computer> rows, Func<string, string?> holderLabel)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(holderLabel);
        var eligible = new List<Computer>();
        var skipped = new List<(Computer Row, string BlockingLabel)>();
        foreach (Computer row in rows)
        {
            if (holderLabel(row.Name) is { } blocking)
            {
                skipped.Add((row, blocking));
            }
            else
            {
                eligible.Add(row);
            }
        }

        return new Admission(rows.Count, eligible, skipped);
    }

    /// <summary>Result of <see cref="Admit"/>, with the exact row/log wording both sweeps use.</summary>
    public sealed record Admission(int TargetCount, IReadOnlyList<Computer> Eligible, IReadOnlyList<(Computer Row, string BlockingLabel)> Skipped)
    {
        /// <summary>Text written to a skipped row's result column.</summary>
        public static string SkipMessage(string blockingLabel) => $"Skipped — busy ({blockingLabel} running)";

        /// <summary>Warn line when every target is busy (nothing is started).</summary>
        public string NothingStartedMessage => TargetCount == 1
            ? "Nothing started — the targeted machine is busy"
            : $"Nothing started — all {TargetCount} targeted machines are busy";

        /// <summary>Info line logged when the sweep starts.</summary>
        public string StartedMessage(string label) => Skipped.Count > 0
            ? $"Started {label} on {Eligible.Count} ({Skipped.Count} skipped — busy)"
            : $"Started {label} on {Eligible.Count}";
    }
}
