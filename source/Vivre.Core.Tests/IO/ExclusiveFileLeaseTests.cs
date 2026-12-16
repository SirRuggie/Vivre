using System.Diagnostics;
using Vivre.Core.IO;
using Xunit;

namespace Vivre.Core.Tests.IO;

/// <summary>The settings/list persistence lease: a held lease makes a second writer retry, then fail
/// with a clear timeout; releasing it lets the waiter in; any failure that is not a sharing violation
/// propagates at once instead of being retried.</summary>
public sealed class ExclusiveFileLeaseTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "VivreExclusiveFileLeaseTests_" + Guid.NewGuid().ToString("N"))).FullName;

    private string LeasePath => Path.Combine(_root, "settings.json.lock");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [WindowsFact]
    public void A_held_lease_times_out_a_second_writer_with_a_clear_message()
    {
        using FileStream held = ExclusiveFileLease.Acquire(LeasePath);

        var elapsed = Stopwatch.StartNew();
        IOException ex = Assert.Throws<IOException>(() => ExclusiveFileLease.Acquire(LeasePath, TimeSpan.FromMilliseconds(150)));

        Assert.Contains("Timed out", ex.Message);
        Assert.Contains(LeasePath, ex.Message);
        Assert.NotNull(ex.InnerException);
        Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(150));
    }

    [WindowsFact]
    public void A_zero_timeout_fails_at_once_while_held()
    {
        using FileStream held = ExclusiveFileLease.Acquire(LeasePath);

        Assert.Throws<IOException>(() => ExclusiveFileLease.Acquire(LeasePath, TimeSpan.Zero));
    }

    [WindowsFact]
    public void Releasing_the_lease_lets_the_next_writer_in()
    {
        ExclusiveFileLease.Acquire(LeasePath).Dispose();

        using FileStream again = ExclusiveFileLease.Acquire(LeasePath, TimeSpan.Zero);
        Assert.True(again.CanWrite);
    }

    [WindowsFact]
    public async Task A_waiting_writer_gets_in_when_the_holder_releases()
    {
        FileStream held = ExclusiveFileLease.Acquire(LeasePath);
        Task<FileStream> waiter = Task.Run(() => ExclusiveFileLease.Acquire(LeasePath, TimeSpan.FromSeconds(10)));

        await Task.Delay(100);
        Assert.False(waiter.IsCompleted);
        held.Dispose();

        using FileStream acquired = await waiter.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(acquired.CanWrite);
    }

    [Fact]
    public void A_missing_folder_fails_at_once_instead_of_retrying()
    {
        string path = Path.Combine(_root, "missing", "x.lock");

        var elapsed = Stopwatch.StartNew();
        Assert.Throws<DirectoryNotFoundException>(() => ExclusiveFileLease.Acquire(path, TimeSpan.FromSeconds(10)));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Rejects_a_negative_timeout_and_a_blank_path()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ExclusiveFileLease.Acquire(LeasePath, TimeSpan.FromMilliseconds(-1)));
        Assert.Throws<ArgumentException>(() => ExclusiveFileLease.Acquire(" ", TimeSpan.Zero));
    }
}
