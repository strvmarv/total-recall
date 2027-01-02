using System.Text;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using static TotalRecall.Infrastructure.Tests.GitSync.ApplyRig;
using SyncRecordModule = TotalRecall.Core.SyncRecord;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>#183, D6: the counted pre-read, the visit in group order (removed, pins, hot, warm, cold, rest) and the summary's id order.</summary>
public sealed class GitSyncApplierOrderTests : IDisposable
{
    // Ordinal order is A..F; the group order of the tests differs from it on purpose.
    private const string A = "3f9c2a7e-0000-4000-8000-0000000000a1";
    private const string B = "3f9c2a7e-0000-4000-8000-0000000000b2";
    private const string C = "3f9c2a7e-0000-4000-8000-0000000000c3";
    private const string D = "3f9c2a7e-0000-4000-8000-0000000000d4";
    private const string E = "3f9c2a7e-0000-4000-8000-0000000000e5";
    private const string F = "3f9c2a7e-0000-4000-8000-0000000000f6";

    private readonly PullRig _rig = new();
    private readonly CountingEmbedder _embedder = new();
    private readonly GitSyncApplier _applier;
    private readonly List<string> _visits = [];
    private readonly List<string> _transactions = [];
    private long _now = 1_780_000_000_000L;

    public GitSyncApplierOrderTests()
    {
        _applier = new GitSyncApplier(_rig.Client, _rig.Store, _embedder, new ApplyOptions(0), () => _now);
        _applier.BeforeEntry = _visits.Add;
        _applier.BeforeTransaction = _transactions.Add;
        _rig.Join();
        _rig.PutManifest();
        _rig.Commit("manifest");
        _rig.Clone();
    }

    public void Dispose() => _rig.Dispose();

    private static SyncRecordModule.SyncRecord Cold(string id) => Rec(id, "Text of " + id + ".", Tier.Cold);
    private static SyncRecordModule.SyncRecord Warm(string id) => Rec(id, "Text of " + id + ".", Tier.Warm);
    private static SyncRecordModule.SyncRecord Hot(string id) => Rec(id, "Text of " + id + ".", Tier.Hot);
    private static SyncRecordModule.SyncRecord Pin(string id) => Rec(id, "Text of " + id + ".", sticky: true);

    private void Push(params SyncRecordModule.SyncRecord[] records)
    {
        foreach (var r in records)
            _rig.PutRecord(r);
        _rig.Commit("records");
    }

    private static string PathOf(string id) => SyncValidation.recordPath(id);

    private void Remove(string id)
    {
        _rig.Remove(PathOf(id));
        _rig.Commit("remove " + id);
    }

    private ScanSummary Scan() => Assert.IsType<ScanOutcome.Done>(new GitSyncScanner(_rig.Connection, () => _now).Scan()).Summary;

    private async Task<FetchResult> Fetch() =>
        await _rig.Fetcher().FetchAsync() switch
        {
            FetchOutcome.Fetched f => f.Result,
            FetchOutcome.NothingNew n => n.Result,
            var other => throw new Xunit.Sdk.XunitException("the fetch did not succeed: " + other),
        };

    private async Task<ApplySummary> Pull(CancellationToken cancel = default)
    {
        var fetched = await Fetch();
        return Assert.IsType<ApplyOutcome.Done>(await _applier.ApplyAsync(fetched, Scan(), cancel)).Summary;
    }

    private void Forget()
    {
        _visits.Clear();
        _transactions.Clear();
    }

    private string BlobOf(string id) => _rig.Source.Git("rev-parse", "HEAD:" + PathOf(id)).Trim();

    private int ReadsOf(string blob) => _rig.Count(c => c is SyncGit.GitCommand.CatBlob cb && cb.sha == blob);

    private void FailBlob(string blob, SyncGit.FailureKind kind)
    {
        var first = true; // only the first read fails: a second read would hide the fault
        _rig.Fault = c =>
        {
            if (c is not SyncGit.GitCommand.CatBlob cb || cb.sha != blob || !first)
                return null;
            first = false;
            return FaultingGitProcess.Failure(kind, "bad object");
        };
    }

    private bool Has(string id) =>
        new[] { Tier.Hot, Tier.Warm, Tier.Cold }.Any(t => _rig.Store.Get(t, ContentType.Memory, id) is not null);

    // ---- a removed record replaced by one with the same origin hash ----

    [GitFact]
    public Task RecordReplacedUnderAHigherId_SameOrigin_DeletesTheOldAndInsertsTheNew() => ReplacedRecord(old: A, replacement: D);

    [GitFact]
    public Task RecordReplacedUnderALowerId_SameOrigin_DeletesTheOldAndInsertsTheNew() => ReplacedRecord(old: D, replacement: A);

    private async Task ReplacedRecord(string old, string replacement)
    {
        var hash = AliasTestSupport.Hash("host file");
        Push(Rec(old, "Use bun.", originHash: hash));
        await Pull();
        Assert.True(Has(old));
        Assert.Equal([hash], GitSyncAliases.HashesOf(_rig.Connection, old));
        Forget();

        _rig.Remove(PathOf(old));
        Push(Rec(replacement, "Use bun.", originHash: hash));

        var first = await Pull();
        var visits = string.Join(",", _visits.Select(i => i[^2..]));
        var afterFirst = $"old={Has(old)} new={Has(replacement)}";
        var second = await Pull();

        var state =
            $"visits=[{visits}] first: {afterFirst} inserted={first.Inserted} updated={first.Updated} unchanged={first.Unchanged} " +
            $"deleted=[{string.Join(",", first.Deleted.Select(i => i[^2..]))}] complete={first.Complete} " +
            $"L==head:{_rig.Last == _rig.Head}; second: old={Has(old)} new={Has(replacement)} inserted={second.Inserted}; " +
            $"aliases=[{string.Join(";", AliasTestSupport.AliasRows(_rig.Connection).Select(r => r.Replace(hash, "H").Replace("3f9c2a7e-0000-4000-8000-0000000000", "")))}]";
        Assert.True(!Has(old) && Has(replacement), state);
    }

    [GitFact]
    public async Task Visits_RemovedPinsHotWarmCold_OrdinalInsideEachGroup()
    {
        Push(Warm(A));
        await Pull();
        Forget();
        _rig.Remove(PathOf(A)); // the tree no longer holds it: removed
        Push(Cold(B), Warm(C), Hot(D), Pin(E), Hot(F));

        var summary = await Pull();

        Assert.True(summary.Complete);
        Assert.Equal([A, E, D, F, C, B], _transactions);
        Assert.Equal([A, E, D, F, C, B], _visits);
    }

    [GitFact]
    public async Task ARejectedButPresentRecord_IsNotInTheRemovedGroup_AndARemovedIdWithAPinItemIs()
    {
        Push(Pin(C), Pin(E));
        await Pull();
        Assert.Equal([C, E], GitSyncReviews.ReadPinItems(_rig.Connection).Select(i => i.EntryId).Order(StringComparer.Ordinal));
        Forget();
        // An approved held item gives C, which reaches neither seam, a step to be seen by.
        GitSyncReviews.UpsertHeld(_rig.Connection, new HeldItem(C, "local", BlobOf(C), "unproven", _now));
        GitSyncReviews.ApproveHeld(_rig.Connection, C);
        _applier.BeforeEntryStep = (id, step) =>
        {
            if (id == C && step == "close")
                _visits.Add(id);
        };
        var bytes = RecordWriter.Write(Pin(C)).Bytes!;
        _rig.Remove(PathOf(C));
        _rig.PutRaw(PathOf(C), bytes, "120000"); // present, and rejected by the listing
        _rig.Remove(PathOf(E));
        Push(Hot(A));

        var summary = await Pull();

        Assert.Equal(PathOf(C), Assert.Single(summary.Rejected).Key);
        Assert.Equal([E, C, A], _visits);
    }

    [GitFact]
    public async Task AConvergingIdWithAPinItem_StaysInThePinGroup_AfterTheRemovedIds()
    {
        var hash = AliasTestSupport.Hash("host file");
        Push(Rec(D, "Use bun.", sticky: true, originHash: hash), Warm(E));
        await Pull();
        Assert.Equal(D, Assert.Single(GitSyncReviews.ReadPinItems(_rig.Connection)).EntryId);
        Forget();
        // D's record vanishes under an alias of A's, so D converges onto A: the alias pass handles it, not the removal.
        _rig.Remove(PathOf(D));
        _rig.Remove(PathOf(E));
        Push(Rec(A, "Use bun.", originHash: hash), Hot(B));

        await Pull();

        Assert.False(Has(D));
        Assert.True(Has(A));
        Assert.Equal([E, D, B, A], _visits);
    }

    [GitFact]
    public async Task StickyIncomingRecord_IsInThePinGroup()
    {
        Push(Hot(A), Pin(B));

        await Pull();

        Assert.Equal([B, A], _visits);
    }

    [GitFact]
    public async Task EachBlobIsReadOnce()
    {
        Push(Cold(A), Warm(B), Hot(C));
        var blobs = new[] { BlobOf(A), BlobOf(B), BlobOf(C) };

        await Pull();

        Assert.All(blobs, blob => Assert.Equal(1, ReadsOf(blob)));
    }

    [GitFact]
    public async Task PreReadBound_RestIsVisitedOrdinal_ReadInTheLoop_AndApplied()
    {
        Push(Cold(A), Warm(B), Hot(C));
        var blobs = new[] { BlobOf(A), BlobOf(B), BlobOf(C) };
        _applier.PreReadBoundBytes = 1; // the first blob crosses it and is kept

        var summary = await Pull();

        Assert.Equal([A, B, C], _visits); // A is cold, B and C were not read ahead: the rest
        Assert.Equal(3, summary.Inserted);
        Assert.All(blobs, blob => Assert.Equal(1, ReadsOf(blob)));
    }

    [GitFact]
    public async Task FailedBlobRead_IsStoredAndRecordedAsToday()
    {
        Push(Warm(A), Warm(B));
        var blob = BlobOf(A);
        FailBlob(blob, SyncGit.FailureKind.Other);

        var summary = await Pull();

        var failure = Assert.Single(summary.Failed);
        Assert.Equal(A, failure.Id);
        Assert.Contains("could not be read", failure.Detail);
        Assert.Equal(1, summary.Inserted);
        Assert.True(summary.Complete);
        Assert.Equal(1, ReadsOf(blob));
        Assert.Equal(blob, GitSyncIssues.ReadOpen(_rig.Connection, GitSyncIssues.ApplyFailed)[A].RecordHash);
    }

    [GitFact]
    public async Task UnparseableAndOversizeRecords_AreRecordedAsToday()
    {
        _rig.PutText(PathOf(A), "{ not a record");
        _rig.PutRaw(PathOf(B), Encoding.UTF8.GetBytes(new string('x', SyncValidation.maxFileBytes + 1)));
        Push(Hot(C));
        var bad = BlobOf(A);

        var summary = await Pull();

        Assert.Equal(1, summary.Inserted);
        Assert.True(summary.Complete);
        Assert.Equal([PathOf(A), PathOf(B)], summary.Rejected.Select(r => r.Key));
        Assert.Equal(2, GitSyncIssues.ReadOpen(_rig.Connection, GitSyncIssues.RejectedRecord).Count);
        Assert.Empty(summary.Failed);
        Assert.Equal(1, ReadsOf(bad));
    }

    [GitFact]
    public async Task CancelledPreReadRead_SkipsTheLoop_LikeACancelledLoopRead()
    {
        Push(Warm(A), Warm(B));
        FailBlob(BlobOf(B), SyncGit.FailureKind.Cancelled); // A was already read

        var summary = await Pull();

        Assert.False(summary.Complete);
        Assert.Empty(_visits);
        Assert.False(Has(A) || Has(B));
        Assert.Empty(summary.Failed);
        Assert.Empty(GitSyncIssues.ReadOpen(_rig.Connection, GitSyncIssues.ApplyFailed));
        Assert.Null(_rig.Last);
    }

    [GitFact]
    public async Task NothingNewAndNothingWaiting_ReadsNoBlob()
    {
        Push(Warm(A));
        var blob = BlobOf(A);
        await Pull();
        var before = ReadsOf(blob);

        var summary = await Pull();

        Assert.True(summary.Proven);
        Assert.Equal(before, ReadsOf(blob));
    }

    [GitFact]
    public async Task NothingNewWithAnEntryWaiting_ReadsItsBlobOnce()
    {
        Push(Warm(A), Warm(B));
        var (first, second) = (BlobOf(A), BlobOf(B));
        _embedder.Fails = text => text.Contains(A);
        Assert.Equal(A, Assert.Single((await Pull()).Failed).Id);
        _embedder.Fails = _ => false;
        var (beforeA, beforeB) = (ReadsOf(first), ReadsOf(second));

        var summary = await Pull();

        Assert.Equal(1, summary.Inserted);
        Assert.Equal(beforeA + 1, ReadsOf(first));
        Assert.Equal(beforeB, ReadsOf(second));
    }

    [GitFact]
    public async Task CutOffPass_ThenResume_SecondPassTransactionsAreTheRemainderInGroupOrder()
    {
        Push(Cold(A), Warm(B), Hot(C), Pin(D));
        using var cancel = new CancellationTokenSource();
        _applier.BeforeTransaction = id =>
        {
            _transactions.Add(id);
            if (_transactions.Count == 2)
                cancel.Cancel(); // the entry in hand still commits
        };

        var first = await Pull(cancel.Token);

        Assert.False(first.Complete);
        Assert.Equal([D, C], _transactions);
        Assert.Equal(2, first.Inserted);
        Forget();

        var second = await Pull();

        Assert.True(second.Complete);
        Assert.Equal([B, A], _transactions);
        Assert.Equal(2, second.Inserted);
    }

    [GitFact]
    public async Task SummaryLists_AreOrderedById_AndRejectedRecordsDeferredStaysLast()
    {
        _rig.PutText(PathOf(F), "{ not a record");
        // Visited B, D (hot), then A, C (cold): neither list of two is visited in id order.
        Push(Cold(A), Hot(B), Cold(C), Hot(D));
        _embedder.Fails = text => text.Contains(A) || text.Contains(B);
        _applier.BeforeTransaction = id =>
        {
            _transactions.Add(id);
            if (id == C || id == D) // the entry appears between the decision and the transaction: deferred
                _rig.Store.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts(Content: "Edited here.", Id: id));
        };
        _applier.BeforeEntryStep = (id, _) =>
        {
            if (id == "(rejected records)")
                throw new InvalidOperationException("synthetic");
        };

        var summary = await Pull();

        Assert.Equal([B, D, A, C], _visits.Take(4));
        Assert.Equal([A, B], summary.Failed.Select(f => f.Id));
        Assert.Equal([C, D, "(rejected records)"], summary.Deferred.Select(d => d.Id));
    }

    [GitFact]
    public async Task SummaryDeletedAndPushDeletions_AreOrderedById()
    {
        Push(Warm(A), Warm(B), Warm(C), Warm(D));
        await Pull();
        _rig.Store.Delete(Tier.Warm, ContentType.Memory, C); // local deletions: pushed
        _rig.Store.Delete(Tier.Warm, ContentType.Memory, D);
        _rig.Remove(PathOf(A)); // remote deletions, visited before the records' ids
        _rig.Remove(PathOf(B));
        Push(Hot(C), Cold(D)); // only the placement differs, so the deletions stand; D is visited after C
        Forget();

        var summary = await Pull();

        Assert.Equal([A, B], summary.Deleted);
        Assert.Equal(summary.PushDeletions.Order(StringComparer.Ordinal), summary.PushDeletions);
        Assert.NotEmpty(summary.PushDeletions);
    }

    [GitFact]
    public async Task Progress_CountsEachPreReadBlob_AndEachAppliedEntry()
    {
        Push(Cold(A), Warm(B), Hot(C));
        var lines = new List<string>();
        var progress = new SyncProgress(() => DateTimeOffset.UnixEpoch, lines.Add, TimeSpan.Zero);
        _applier.Progress = progress;

        await Pull();

        Assert.Equal(
            ["reading records 1/3", "reading records 2/3", "reading records 3/3",
             "applying entries 1/3", "applying entries 2/3", "applying entries 3/3"],
            lines);
        Assert.Equal(SyncPhase.Apply, progress.Snapshot().Phase);
    }

    [GitFact]
    public async Task Progress_TheEntriesLoopIsTheCountedStep_TheRecordReadingIsNot()
    {
        Push(Cold(A), Warm(B), Hot(C));
        var reading = new List<TotalRecall.Core.SyncEta.SyncStep>();
        var applying = new List<TotalRecall.Core.SyncEta.SyncStep>();
        SyncProgress progress = null!;
        progress = new SyncProgress(
            () => DateTimeOffset.UnixEpoch,
            line =>
            {
                if (line.StartsWith("reading records", StringComparison.Ordinal))
                    reading.Add(progress.Snapshot().Step);
            },
            TimeSpan.Zero);
        _applier.Progress = progress;
        _applier.Pacing = _ =>
        {
            applying.Add(progress.Snapshot().Step);
            return Task.CompletedTask;
        };

        await Pull();

        Assert.Equal(Enumerable.Repeat(TotalRecall.Core.SyncEta.SyncStep.Uncounted, 3), reading);
        Assert.Equal(Enumerable.Repeat(TotalRecall.Core.SyncEta.SyncStep.ApplyEntries, 3), applying);
    }
}
