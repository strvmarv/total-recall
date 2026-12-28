using System.Collections.Concurrent;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// The injected clock and delay of the <see cref="GitSyncScheduler"/> tests (git sync milestone 2 part 1, D10). A loop
/// delay (a token that can be cancelled) advances <see cref="Now"/> by exactly the delay and completes at once, except the
/// delay at index <see cref="ParkAfter"/>, which parks (signals <see cref="Parked"/> and waits for the token). The
/// shutdown wait (D10 routes it through the injected delay with no token) is told apart by its token and only recorded in
/// <see cref="ShutdownDelays"/>.
/// </summary>
internal sealed class StepClock(DateTimeOffset start)
{
    public DateTimeOffset Now { get; set; } = start;

    /// <summary>Every loop delay, in order (the parked one included).</summary>
    public List<TimeSpan> Delays { get; } = [];

    /// <summary>Every shutdown wait (a delay with a token that cannot be cancelled).</summary>
    public List<TimeSpan> ShutdownDelays { get; } = [];

    /// <summary>The index of the loop delay that parks; none by default.</summary>
    public int ParkAfter { get; set; } = int.MaxValue;

    public TaskCompletionSource Parked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Called with the index and the length of each loop delay, before it parks or advances.</summary>
    public Action<int, TimeSpan>? BeforeDelay { get; set; }

    /// <summary>Called with the new <see cref="Now"/> after a loop delay advanced it.</summary>
    public Action<DateTimeOffset>? OnAdvance { get; set; }

    /// <summary>The shutdown wait completes at once instead of waiting for real.</summary>
    public bool ShutdownImmediately { get; set; }

    public Func<TimeSpan, CancellationToken, Task> Delay => DelayCore;

    private Task DelayCore(TimeSpan t, CancellationToken c)
    {
        if (!c.CanBeCanceled)
        {
            if (t != GitSyncScheduler.ShutdownWait)
                throw new InvalidOperationException($"unexpected shutdown wait {t}");
            ShutdownDelays.Add(t);
            return ShutdownImmediately ? Task.CompletedTask : Task.Delay(t, CancellationToken.None);
        }

        if (c.IsCancellationRequested)
            throw new OperationCanceledException(c);
        var index = Delays.Count;
        Delays.Add(t);
        // a broken loop must fail the test, not spin it
        if (Delays.Count > 1000)
            throw new InvalidOperationException("too many delays");
        BeforeDelay?.Invoke(index, t);
        if (index == ParkAfter)
        {
            Parked.TrySetResult();
            return Task.Delay(Timeout.Infinite, c);
        }
        Now += t;
        OnAdvance?.Invoke(Now);
        return Task.CompletedTask;
    }
}

/// <summary>A fake runner: each call takes the next entry (an entry may throw); null once the queue is empty.</summary>
internal sealed class FakeRunner(params Func<GitSyncRunResult?>[] entries) : IGitSyncRunner
{
    private readonly ConcurrentQueue<Func<GitSyncRunResult?>> _queue = new(entries);
    private int _calls;
    private int _disposed;

    public int Calls => Volatile.Read(ref _calls);

    public int Disposed => Volatile.Read(ref _disposed);

    public ConcurrentQueue<GitSyncRunKind> Kinds { get; } = new();

    public Task<GitSyncRunResult?> TryRunAsync(GitSyncRunKind kind, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        Kinds.Enqueue(kind);
        return Task.FromResult(_queue.TryDequeue(out var next) ? next() : null);
    }

    public void Dispose() => Interlocked.Increment(ref _disposed);

    public void Cancel()
    {
    }

    public Task Idle => Task.CompletedTask;

    public static GitSyncRunResult Result(SyncRunner.RunEnding e, DateTimeOffset? retry = null) =>
        new(e, null, null, null, retry);
}
