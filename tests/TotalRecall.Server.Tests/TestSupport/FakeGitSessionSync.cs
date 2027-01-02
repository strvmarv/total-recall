// A git session sync that records the order of its calls and answers what the test sets (#184).

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Server.Tests.TestSupport;

public sealed class FakeGitSessionSync : IGitSessionSync
{
    public List<string> Events { get; } = new();

    public SessionSyncOutcome Outcome { get; set; } = new("done", null, 0.5, 0, null, null);
    public bool WaitedPastSoft { get; set; }
    public SessionSyncReport Report { get; set; } = MakeReport(MakeBlock());
    public List<string?> Cleared { get; } = new();

    public Action? OnStart { get; set; }
    public Action<string>? Progress { get; private set; }
    /// <summary>The pull's own wait: <see cref="StartAsync"/> answers when it ends.</summary>
    public Task Pull { get; set; } = Task.CompletedTask;
    public Action? OnRead { get; set; }
    public Action? OnClear { get; set; }
    public Action? OnDispose { get; set; }
    public Action? OnEnd { get; set; }
    public List<bool> EndWaitAllowed { get; } = new();

    public async Task<ISessionSyncStart> StartAsync(CancellationToken ct, Action<string>? progress = null)
    {
        Events.Add("start");
        Progress = progress;
        OnStart?.Invoke();
        await Pull;
        return new Start(this);
    }

    public Task<SessionSyncOutcome> EndAsync(bool waitAllowed, CancellationToken ct)
    {
        Events.Add("end");
        EndWaitAllowed.Add(waitAllowed);
        OnEnd?.Invoke();
        return Task.FromResult(Outcome);
    }

    public SessionSyncReport ReadReport()
    {
        Events.Add("read");
        OnRead?.Invoke();
        return Report;
    }

    public SyncReport.Block ReadBlock()
    {
        Events.Add("counts");
        OnRead?.Invoke();
        return Report.Block;
    }

    public void ClearArrivals(string? readValue)
    {
        Events.Add("clear");
        Cleared.Add(readValue);
        OnClear?.Invoke();
    }

    public static SyncReport.Block MakeBlock(
        DateTimeOffset? lastSuccess = null, int blocked = 0, int pins = 0, int conflicts = 0, int held = 0,
        bool remote = true) =>
        new(
            remote ? FSharpOption<string>.Some("git@example.com:o/r.git") : null, "main", lastSuccess ?? DateTimeOffset.UtcNow, null, false,
            blocked, 0, 0, 0, 0, pins, conflicts, held, 0, FSharpList<string>.Empty, 0, null, null);

    public static SessionSyncReport MakeReport(
        SyncReport.Block block, IReadOnlyList<ReviewItem>? waiting = null, SyncArrivals.Arrivals? arrivals = null,
        string? raw = null) =>
        new(block, waiting ?? Array.Empty<ReviewItem>(), raw, arrivals ?? SyncArrivals.empty);

    private sealed class Start(FakeGitSessionSync owner) : ISessionSyncStart
    {
        public SessionSyncOutcome Outcome => owner.Outcome;
        public bool WaitedPastSoft => owner.WaitedPastSoft;

        public void Dispose()
        {
            owner.Events.Add("dispose");
            owner.OnDispose?.Invoke();
        }
    }
}
