using System.Collections.ObjectModel;
using Vivre.Core.Logging;
using Xunit;

namespace Vivre.Core.Tests.Logging;

public class ErrorWithDetailTests
{
    private sealed class PlainLog : IActivityLog
    {
        public List<string> Errors { get; } = [];
        public ObservableCollection<LogEntry> Entries { get; } = [];
        public void Info(string? machine, string message) { }
        public void Warn(string? machine, string message) { }
        public void Error(string? machine, string message) => Errors.Add(message);
        public void Clear() { }
    }

    private sealed class DetailLog : IActivityLog
    {
        public List<(string Message, Exception Exception)> Details { get; } = [];
        public ObservableCollection<LogEntry> Entries { get; } = [];
        public void Info(string? machine, string message) { }
        public void Warn(string? machine, string message) { }
        public void Error(string? machine, string message) { }
        public void ErrorWithDetail(string? machine, string message, Exception exception) => Details.Add((message, exception));
        public void Clear() { }
    }

    [Fact]
    public void Default_implementation_still_records_the_short_error()
    {
        IActivityLog log = new PlainLog();
        log.ErrorWithDetail(null, "Unexpected error: X", new InvalidOperationException("x"));
        Assert.Equal(["Unexpected error: X"], ((PlainLog)log).Errors);
    }

    [Fact]
    public void Workspace_log_forwards_the_exception_to_the_shared_log()
    {
        var inner = new DetailLog();
        IActivityLog workspace = new WorkspaceActivityLog(inner, () => "Tab 1");
        var ex = new InvalidOperationException("boom");

        workspace.ErrorWithDetail("H1", "Unexpected error: boom", ex);

        (string message, Exception forwarded) = Assert.Single(inner.Details);
        Assert.Equal("Unexpected error: boom", message);
        Assert.Same(ex, forwarded);
    }
}
