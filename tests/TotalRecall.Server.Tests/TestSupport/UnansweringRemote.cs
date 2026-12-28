using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Skills;
using TotalRecall.Infrastructure.Sync;

namespace TotalRecall.Server.Tests.TestSupport;

/// <summary>A remote that takes every call and answers none, and remembers which calls it got.</summary>
internal sealed class UnansweringRemote : IRemoteBackend
{
    private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> Calls { get; } = new();

    /// <summary>Completes at the first call.</summary>
    public Task Called => _called.Task;

    private Task<T> Take<T>(string name)
    {
        lock (Calls) Calls.Add(name);
        _called.TrySetResult();
        return new TaskCompletionSource<T>().Task;
    }

    public Task<SyncSearchResult[]> SearchKnowledgeAsync(string query, int topK, IReadOnlyList<string>? scopes, CancellationToken ct) => Take<SyncSearchResult[]>("search_knowledge");
    public Task<SyncSearchResult[]> SearchMemoriesAsync(string query, string scope, int topK, CancellationToken ct) => Take<SyncSearchResult[]>("search_memories");
    public Task<SyncStatusResult> GetStatusAsync(CancellationToken ct) => Take<SyncStatusResult>("status");
    public Task UpsertMemoriesAsync(SyncEntry[] entries, CancellationToken ct) => Take<bool>("upsert");
    public Task DeleteMemoryAsync(string id, CancellationToken ct) => Take<bool>("delete");
    public Task<SyncPullResult> GetUserMemoriesModifiedSinceAsync(DateTimeOffset since, CancellationToken ct) => Take<SyncPullResult>("pull");
    public Task PushUsageEventsAsync(SyncUsageEvent[] events, CancellationToken ct) => Take<bool>("usage");
    public Task PushRetrievalEventsAsync(SyncRetrievalEvent[] events, CancellationToken ct) => Take<bool>("retrieval");
    public Task PushCompactionEntriesAsync(SyncCompactionEntry[] entries, CancellationToken ct) => Take<bool>("compaction");
    public Task PushSkillUsageAsync(PluginSyncSkillUsageEvent[] events, CancellationToken ct) => Take<bool>("skill_usage");
    public Task<PluginSyncSkillDto[]> GetSkillsModifiedSinceAsync(DateTime? since, CancellationToken ct) => Take<PluginSyncSkillDto[]>("skills");
}
