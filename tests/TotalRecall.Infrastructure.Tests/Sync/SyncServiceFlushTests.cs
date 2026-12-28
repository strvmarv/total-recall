using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TotalRecall.Infrastructure.Skills;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Sync;

/// <summary>What a flush reports, and the gate that keeps two of them apart.</summary>
public sealed class SyncServiceFlushTests : IDisposable
{
    private readonly MsSqliteConnection _conn;
    private readonly SyncQueue _queue;
    private readonly IRemoteBackend _remote = Substitute.For<IRemoteBackend>();

    public SyncServiceFlushTests()
    {
        _conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _queue = new SyncQueue(_conn);
    }

    public void Dispose() => _conn.Dispose();

    private SyncService Service(SemaphoreSlim? gate = null, ISkillCache? skills = null) =>
        new(Substitute.For<IStore>(), _remote, _queue, _conn, skills, gate);

    private void EnqueueUpserts(int count)
    {
        for (var i = 0; i < count; i++)
            _queue.Enqueue("memory", "upsert", "m" + i, JsonSerializer.Serialize(new { id = "m" + i, content = "c" }));
    }

    private void EnqueueTelemetry()
    {
        _queue.Enqueue("usage", "push", null, "[]");
        _queue.Enqueue("retrieval", "push", null, "[]");
        _queue.Enqueue("compaction", "push", null, "[]");
    }

    private async Task<SqliteSkillCache> SkillUsageAsync(int count)
    {
        var cache = new SqliteSkillCache(_conn);
        await cache.UpsertScannedAsync(
            new ImportedSkill(
                Name: "s", Description: null, Content: "b", FrontmatterJson: "{}",
                Files: Array.Empty<ImportedSkillFile>(), SourcePath: "/v/s.md",
                SuggestedScope: "user", SuggestedScopeId: "u1", SuggestedTags: Array.Empty<string>()),
            "h", null, null, CancellationToken.None);
        var skill = await cache.GetByNaturalKeyAsync("s", "user", "u1", CancellationToken.None);
        for (var i = 0; i < count; i++)
            await cache.RecordInvocationAsync(skill!.Id, "claude-code", "s1", DateTime.UtcNow, CancellationToken.None);
        return cache;
    }

    private int UpsertCalls() =>
        _remote.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IRemoteBackend.UpsertMemoriesAsync));

    private SyncEntry[] Upserted() =>
        _remote.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IRemoteBackend.UpsertMemoriesAsync))
            .SelectMany(c => (SyncEntry[])c.GetArguments()[0]!)
            .ToArray();

    // Makes the upsert answer only when its token is cancelled or the returned source is completed, and says
    // when it was reached.
    private (Task Entered, TaskCompletionSource Answer) HoldUpserts()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _remote.UpsertMemoriesAsync(Arg.Any<SyncEntry[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                entered.TrySetResult();
                return answer.Task.WaitAsync(call.Arg<CancellationToken>());
            });
        return (entered.Task, answer);
    }

    [Fact]
    public async Task Flush_CountsEveryRowTheRemoteAccepted()
    {
        EnqueueUpserts(2);
        _queue.Enqueue("memory", "delete", "gone", SyncPayload.Delete("gone"));
        EnqueueTelemetry();
        var skills = await SkillUsageAsync(2);

        var result = await Service(skills: skills).FlushAsync(CancellationToken.None);

        Assert.Equal(new FlushResult(8, Unreachable: false, Skipped: false), result);
    }

    [Theory]
    [InlineData("upsert")]
    [InlineData("delete")]
    [InlineData("usage")]
    [InlineData("retrieval")]
    [InlineData("compaction")]
    [InlineData("skill")]
    public async Task Flush_AnyUnreachableCall_IsReported(string failing)
    {
        var down = new CortexUnreachableException("down");
        ISkillCache? skills = null;
        switch (failing)
        {
            case "upsert":
                EnqueueUpserts(1);
                _remote.UpsertMemoriesAsync(default!, default).ThrowsAsyncForAnyArgs(down);
                break;
            case "delete":
                _queue.Enqueue("memory", "delete", "gone", SyncPayload.Delete("gone"));
                _remote.DeleteMemoryAsync(default!, default).ThrowsAsyncForAnyArgs(down);
                break;
            case "usage":
                _queue.Enqueue("usage", "push", null, "[]");
                _remote.PushUsageEventsAsync(default!, default).ThrowsAsyncForAnyArgs(down);
                break;
            case "retrieval":
                _queue.Enqueue("retrieval", "push", null, "[]");
                _remote.PushRetrievalEventsAsync(default!, default).ThrowsAsyncForAnyArgs(down);
                break;
            case "compaction":
                _queue.Enqueue("compaction", "push", null, "[]");
                _remote.PushCompactionEntriesAsync(default!, default).ThrowsAsyncForAnyArgs(down);
                break;
            default:
                skills = await SkillUsageAsync(1);
                _remote.PushSkillUsageAsync(default!, default).ThrowsAsyncForAnyArgs(down);
                break;
        }

        var result = await Service(skills: skills).FlushAsync(CancellationToken.None);

        Assert.Equal(new FlushResult(0, Unreachable: true, Skipped: false), result);
    }

    [Fact]
    public async Task FlushAll_SendsAQueueLongerThanOneBatch()
    {
        EnqueueUpserts(60);

        await Service().FlushAllAsync(CancellationToken.None);

        Assert.Equal(3, UpsertCalls());
        Assert.Equal(60, Upserted().Length);
        Assert.Equal(0, _queue.PendingCount());
    }

    [Fact]
    public async Task FlushAll_EndsWhenARowCannotBeSent()
    {
        _queue.Enqueue("memory", "upsert", "bad", "not json");
        EnqueueUpserts(29);

        await Service().FlushAllAsync(CancellationToken.None);

        Assert.Equal(29, Upserted().Length);
        Assert.Equal(1, _queue.PendingCount());
    }

    [Fact]
    public async Task FlushAll_EndsWhenCortexIsUnreachable()
    {
        // Accepted, so the first flush counts something sent and only the unreachable upsert can end the loop.
        _queue.Enqueue("memory", "delete", "gone", SyncPayload.Delete("gone"));
        EnqueueUpserts(60);
        _remote.UpsertMemoriesAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new CortexUnreachableException("down"));

        await Service().FlushAllAsync(CancellationToken.None);

        // The rows of the failed batch wait for their retry time, so a second flush would have tried the next ones.
        Assert.Equal(1, UpsertCalls());
        Assert.Equal(60, _queue.PendingCount());
    }

    [Fact]
    public async Task ASecondFlushOnTheSharedGate_IsSkipped()
    {
        EnqueueUpserts(1);
        var gate = new SemaphoreSlim(1, 1);
        var (entered, answer) = HoldUpserts();
        var first = Service(gate).FlushAsync(CancellationToken.None);
        await entered;

        var second = await Service(gate).FlushAsync(CancellationToken.None);

        Assert.Equal(new FlushResult(0, Unreachable: false, Skipped: true), second);
        Assert.Equal(1, UpsertCalls());
        answer.SetResult();
        Assert.Equal(1, (await first).Sent);
        Assert.False((await Service(gate).FlushAsync(CancellationToken.None)).Skipped);
    }

    [Fact]
    public async Task FlushAll_WaitsForTheGate()
    {
        EnqueueUpserts(1);
        var gate = new SemaphoreSlim(0, 1);

        var all = Service(gate).FlushAllAsync(CancellationToken.None);

        Assert.False(all.IsCompleted);
        Assert.Equal(0, UpsertCalls());
        gate.Release();
        await all;
        Assert.Equal(0, _queue.PendingCount());
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledFlush_ReleasesTheGate(bool all)
    {
        EnqueueUpserts(1);
        var gate = new SemaphoreSlim(1, 1);
        var (entered, _) = HoldUpserts();
        using var cts = new CancellationTokenSource();
        var service = Service(gate);
        Task flush = all ? service.FlushAllAsync(cts.Token) : service.FlushAsync(cts.Token);
        await entered;

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flush);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(1, _queue.PendingCount());
    }
}
