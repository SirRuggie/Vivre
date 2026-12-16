using Vivre.Core.Logging;

namespace Vivre.Desktop;

/// <summary>
/// The one way Vivre starts work it does not wait for. A fire-and-forget task that faults with anything other than
/// cancellation is logged with its full exception (file log) and a short line in the activity panel, instead of the
/// fault vanishing until a garbage-collection-time unobserved-task event — or never.
/// </summary>
internal static class TaskForget
{
    /// <summary>Lets <paramref name="task"/> run on; if it faults, logs "<paramref name="what"/> failed unexpectedly".
    /// With no log available the fault is left unobserved so the app-wide UnobservedTaskException handler still
    /// records it.</summary>
    public static void Forget(this Task task, IActivityLog? log, string what)
    {
        if (log is null)
        {
            return;
        }

        task.ContinueWith(
            t => Report(t, log, what),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void Report(Task task, IActivityLog log, string what)
    {
        if (!task.IsFaulted || task.Exception is not { } aggregate)
        {
            return; // completed or cancelled: normal
        }

        Exception ex = aggregate.InnerExceptions.Count == 1 ? aggregate.InnerExceptions[0] : aggregate;
        if (ex is OperationCanceledException)
        {
            return;
        }

        log.ErrorWithDetail(null, $"{what} failed unexpectedly: {ex.Message}", ex);
    }
}
