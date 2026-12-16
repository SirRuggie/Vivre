using Vivre.Desktop.ViewModels;
using Xunit;

namespace Vivre.Core.Tests.Desktop;

/// <summary>The wave's burst limiter: never admits more than its width, and no exit path (normal
/// release, double release, cancel while waiting, cancel during jitter) may leak or over-release a slot.</summary>
public class RebootTriggerGateTests
{
    [Fact]
    public async Task Never_admits_more_than_the_semaphore_width()
    {
        using var semaphore = new SemaphoreSlim(2);
        var gate = new RebootTriggerGate(semaphore);

        IDisposable first = await gate.EnterAsync(CancellationToken.None);
        IDisposable second = await gate.EnterAsync(CancellationToken.None);
        Task<IDisposable> third = gate.EnterAsync(CancellationToken.None);

        await Task.Delay(50);
        Assert.False(third.IsCompleted);

        first.Dispose();
        using IDisposable admitted = await third.WaitAsync(TimeSpan.FromSeconds(5));
        second.Dispose();
        Assert.Equal(1, semaphore.CurrentCount);
    }

    [Fact]
    public async Task Disposing_a_slot_twice_releases_it_once()
    {
        using var semaphore = new SemaphoreSlim(1);
        var gate = new RebootTriggerGate(semaphore);

        IDisposable slot = await gate.EnterAsync(CancellationToken.None);
        slot.Dispose();
        slot.Dispose();

        Assert.Equal(1, semaphore.CurrentCount);
    }

    [Fact]
    public async Task Cancel_while_waiting_takes_no_slot()
    {
        using var semaphore = new SemaphoreSlim(1);
        var gate = new RebootTriggerGate(semaphore);
        using IDisposable held = await gate.EnterAsync(CancellationToken.None);

        using var cts = new CancellationTokenSource();
        Task<IDisposable> waiting = gate.EnterAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, semaphore.CurrentCount);
        held.Dispose();
        Assert.Equal(1, semaphore.CurrentCount);
    }

    [Fact]
    public async Task Cancel_during_jitter_returns_the_slot()
    {
        using var semaphore = new SemaphoreSlim(1);
        var gate = new RebootTriggerGate(semaphore, jitterMs: 60_000);

        using var cts = new CancellationTokenSource();
        Task<IDisposable> entering = gate.EnterAsync(cts.Token);
        // Either the slot is held in jitter (count 0) or Random picked 0 ms and it already completed.
        if (!entering.IsCompleted)
        {
            Assert.Equal(0, semaphore.CurrentCount);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => entering);
        }
        else
        {
            (await entering).Dispose();
        }

        Assert.Equal(1, semaphore.CurrentCount);
    }

    [Fact]
    public void Requires_a_semaphore()
    {
        Assert.Throws<ArgumentNullException>(() => new RebootTriggerGate(null!));
    }
}
