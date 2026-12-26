using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using static TotalRecall.Infrastructure.Tests.GitSync.ApplyRig;
using SyncRecordModule = TotalRecall.Core.SyncRecord;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>#183, D7: each pass adds what it applied to <c>_meta git_sync_arrivals</c>.</summary>
[Collection("process-environment")] // some tests redirect standard error
public sealed class GitSyncApplierArrivalsTests : IDisposable
{
    private const string A = "3f9c2a7e-0000-4000-8000-0000000000a1";
    private const string C = "3f9c2a7e-0000-4000-8000-0000000000a3";
    private const string B = "3f9c2a7e-0000-4000-8000-0000000000b2";
    private const string X = "3f9c2a7e-0000-4000-8000-0000000000c1";

    private const string Marker = "[total-recall] sync arrivals";

    private readonly PullRig _rig = new();
    private GitSyncApplier _applier;
    private long _now = 1_800_000_000_000L;

    public GitSyncApplierArrivalsTests()
    {
        _applier = NewApplier(0);
        _rig.Join();
        _rig.PutManifest();
        _rig.Commit("manifest");
        _rig.Clone();
    }

    public void Dispose() => _rig.Dispose();

    private GitSyncApplier NewApplier(int hotMaxContentChars) =>
        new(_rig.Client, _rig.Store, new CountingEmbedder(), new ApplyOptions(hotMaxContentChars), () => _now);

    private void Push(params SyncRecordModule.SyncRecord[] records)
    {
        foreach (var record in records)
            _rig.PutRecord(record);
        _rig.Commit("records");
    }

    private void Remove(string id)
    {
        _rig.Remove(SyncValidation.recordPath(id));
        _rig.Commit("remove");
    }

    private static SyncRecordModule.SyncRecord From(
        string id, string text = "Use bun.", Tier? tier = null, bool sticky = false, int minute = 10,
        string? project = null, string? originHash = null, string? writtenBy = OtherMachine) =>
        Rec(id, text, tier: tier, sticky: sticky, minute: minute, project: project, originHash: originHash, writtenBy: writtenBy);

    private async Task<ApplyOutcome> Apply(CancellationToken token = default)
    {
        var fetched = await _rig.Fetcher().FetchAsync() switch
        {
            FetchOutcome.Fetched f => f.Result,
            FetchOutcome.NothingNew n => n.Result,
            var other => throw new Xunit.Sdk.XunitException("the fetch did not succeed: " + other),
        };
        var scan = Assert.IsType<ScanOutcome.Done>(new GitSyncScanner(_rig.Connection, () => _now).Scan()).Summary;
        return await _applier.ApplyAsync(fetched, scan, token);
    }

    private async Task<ApplySummary> Pull(CancellationToken token = default) =>
        Assert.IsType<ApplyOutcome.Done>(await Apply(token)).Summary;

    private string? Raw => _rig.Store.GetMeta(SyncIdentity.MetaKeys.Arrivals);

    private SyncArrivals.Arrivals Stored => GitSyncArrivals.Read(_rig.Connection);

    private static (int Hot, int Warm, int Cold, int Updated, int Removed) Counts(SyncArrivals.Arrivals a) =>
        (a.Hot, a.Warm, a.Cold, a.Updated, a.Removed);

    private static async Task<string> CaptureError(Func<Task> action)
    {
        var original = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            await action();
        }
        finally
        {
            Console.SetError(original);
        }
        return captured.ToString();
    }

    private static int Occurrences(string text, string part) => text.Split(part).Length - 1;

    private static SyncArrivals.Arrivals OneUpdate => SyncArrivals.updated(null, SyncArrivals.empty);

    [GitFact]
    public async Task TwoPulls_AccumulateCountsMachinesAndPreviews()
    {
        static string Id(int i) => $"3f9c2a7e-0000-4000-8000-0000000002{i:x2}";
        Push(Enumerable.Range(0, 30).Select(i => From(Id(i), "Text " + i)).ToArray());
        await Pull();

        Assert.Equal((0, 30, 0, 0, 0), Counts(Stored));
        Assert.Equal(30, Stored.Previews.Length);
        Assert.Equal([OtherMachine], Stored.Machines);
        Assert.Equal(new SyncArrivals.Preview(Id(0), "warm", "", "Text 0"), Stored.Previews.Head);

        Push(
            Enumerable.Range(30, 25).Select(i => From(Id(i), "Text " + i, tier: Tier.Cold, writtenBy: "11112222"))
                .Append(From(Id(0), "Text 0 changed.", minute: 20, writtenBy: "33334444"))
                .ToArray());
        await Pull();

        var stored = Stored;
        Assert.Equal((0, 30, 25, 1, 0), Counts(stored));
        Assert.Equal(50, stored.Previews.Length);
        Assert.Equal(5, stored.PreviewsOmitted);
        Assert.Equal(["11112222", "33334444", OtherMachine], stored.Machines.Order(StringComparer.Ordinal));
    }

    [GitFact]
    public async Task InsertedColderEntry_CountsAsWarm_StickyIncomingAsHot()
    {
        _applier = NewApplier(10);
        Push(
            From(A, "A text well over the hot limit.", tier: Tier.Hot),
            From(B, "Short.", tier: Tier.Hot, sticky: true));
        var summary = await Pull();

        Assert.Equal([A], summary.ColderTier);
        Assert.Equal((1, 1, 0, 0, 0), Counts(Stored));
        Assert.Equal(["hot", "warm"], Stored.Previews.Select(p => p.Tier)); // the sticky record is visited first
    }

    [GitFact]
    public async Task DeleteResult_CountsOnlyAsRemoved()
    {
        Push(From(A), From(B));
        await Pull();
        _rig.Store.DeleteMeta(SyncIdentity.MetaKeys.Arrivals);

        Remove(A);
        var summary = await Pull();

        Assert.Equal([A], summary.Deleted);
        Assert.Equal((0, 0, 0, 0, 1), Counts(Stored));
        Assert.Empty(Stored.Previews);
    }

    [GitFact]
    public async Task HeldRemoteDeletion_CountsNothing()
    {
        Push(From(A, tier: Tier.Hot));
        await Pull();
        _rig.Store.SetSticky(ContentType.Memory, A, true);
        _rig.Store.DeleteMeta(SyncIdentity.MetaKeys.Arrivals);

        Remove(A);
        var summary = await Pull();

        Assert.Equal([new HeldEntry(A, "remote", "sticky")], summary.Held);
        Assert.Equal(1, summary.Updated); // the hold is a write, not a change of the memory
        Assert.Null(Raw);
    }

    [GitFact]
    public async Task LocalEditOfAConflictedMemory_RepositoryUnchanged_CountsNothing()
    {
        void Edit(string text) => _rig.Store.Update(Tier.Warm, ContentType.Memory, A, new UpdateEntryOpts { Content = text });
        Push(From(A));
        await Pull();
        Edit("Local A.");
        Push(From(A, "Remote A.", minute: 20));
        await Pull();
        Assert.NotNull(GitSyncReviews.ReadConflictItem(_rig.Connection, A));
        _rig.Store.DeleteMeta(SyncIdentity.MetaKeys.Arrivals);

        Edit("Local again.");
        var summary = await Pull();

        Assert.Equal(1, summary.Updated); // the conflict item and the row follow the edit
        Assert.Null(Raw);
    }

    /// <summary>Syncs X, skips its alias C, then removes X: the next pull converges X onto C.</summary>
    private async Task<ApplySummary> Converge(string localText, string canonicalText)
    {
        var hash = AliasTestSupport.Hash("host file");
        Push(From(X, localText, originHash: hash));
        await Pull();
        Push(From(C, canonicalText, originHash: hash));
        await Pull();
        _rig.Store.DeleteMeta(SyncIdentity.MetaKeys.Arrivals);
        Remove(X);
        var summary = await Pull();
        Assert.NotNull(_rig.Store.Get(Tier.Warm, ContentType.Memory, C));
        Assert.Null(_rig.Store.Get(Tier.Warm, ContentType.Memory, X));
        return summary;
    }

    [GitFact]
    public async Task ConvergenceThatChangedTheEntry_CountsAsUpdated()
    {
        await Converge("Use bun.", "Use pnpm.");

        Assert.Equal((0, 0, 0, 1, 0), Counts(Stored));
        Assert.Equal([OtherMachine], Stored.Machines);
        Assert.Empty(Stored.Previews);
    }

    [GitFact]
    public async Task ConvergenceThatLeftTheEntryAsItWas_CountsNothing()
    {
        var summary = await Converge("Use bun.", "Use bun.");

        Assert.Equal(1, summary.Updated);
        Assert.Null(Raw);
    }

    [GitFact]
    public async Task Preview_IsOneLine_At200Chars_AndMachineNameSanitised()
    {
        var text = "one\ntwo\tthree\u202Efour\u2028five " + new string('x', 300);
        Push(From(A, text, project: "owner/re\u202Epo", writtenBy: "lap\ntop\u202E\u200B" + new string('m', 100)));
        var summary = await Pull();
        Assert.Equal(1, summary.Inserted);

        var preview = Assert.Single(Stored.Previews);
        Assert.Equal(("one two threefourfive " + new string('x', 300))[..200], preview.Text);
        Assert.Equal("owner/repo", preview.Project);
        var machine = Assert.Single(Stored.Machines);
        Assert.Equal(("lap top " + new string('m', 100))[..64], machine);
    }

    [GitFact]
    public async Task CancelledPassMidWay_RecordsTheEntriesItApplied()
    {
        Push(From(A), From(B));
        using var cancel = new CancellationTokenSource();
        var calls = 0;
        _applier.Pacing = _ =>
        {
            if (++calls == 2)
                cancel.Cancel();
            return Task.CompletedTask;
        };

        var summary = await Pull(cancel.Token);

        Assert.False(summary.Complete);
        Assert.Equal(1, summary.Inserted);
        Assert.Equal((0, 1, 0, 0, 0), Counts(Stored));
        Assert.Equal(A, Assert.Single(Stored.Previews).Id);
    }

    [GitFact]
    public async Task ThrownPass_StillWritesInTheFinally()
    {
        Push(From(A), From(B));
        // A cancellation that is not the run's is one of the two exceptions an entry does not absorb.
        _applier.BeforeEntryStep = (id, _) =>
        {
            if (id == B)
                throw new OperationCanceledException("thrown inside the second entry");
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() => Apply());

        Assert.Equal((0, 1, 0, 0, 0), Counts(Stored));
        Assert.Equal(A, Assert.Single(Stored.Previews).Id);
    }

    [GitFact]
    public async Task NothingNewPull_WritesNoValue()
    {
        Push(From(A));
        await Pull();
        _rig.Store.DeleteMeta(SyncIdentity.MetaKeys.Arrivals);

        await Pull();

        Assert.Null(Raw);
    }

    [GitTheory]
    [InlineData("corrupt")]
    [InlineData("oversize")]
    [InlineData("future")]
    public async Task CorruptOversizeOrFutureVersionStoredValue_IsReplaced_PassSucceeds(string kind)
    {
        _rig.Store.SetMeta(SyncIdentity.MetaKeys.Arrivals, kind switch
        {
            "corrupt" => "{not json",
            "oversize" => """{"v":1,"warm":7,"pad":" """ + new string('x', SyncArrivals.readCap) + "\"}",
            _ => """{"v":2,"warm":7}""",
        });
        Push(From(A));

        var summary = await Pull();

        Assert.True(summary.Complete);
        Assert.Equal((0, 1, 0, 0, 0), Counts(Stored));
        Assert.Contains("\"v\":1", Raw);
    }

    [GitFact]
    public async Task ConcurrentWriter_IsNeverSilentlyLost()
    {
        _rig.Connection.DefaultTimeout = 1;
        using var other = SyncDb.OpenMigrated(_rig.DbPath);
        Microsoft.Data.Sqlite.SqliteTransaction? held = null;
        // The last git call of a complete pass, after its last entry and before the arrivals are written.
        _rig.Fault = command =>
        {
            if (command.IsUpdateLastSynced && held is null)
            {
                held = other.BeginTransaction(deferred: false);
                using var write = other.CreateCommand();
                write.Transaction = held;
                write.CommandText = "INSERT INTO _meta (key, value) VALUES ($k, $v)";
                write.Parameters.AddWithValue("$k", SyncIdentity.MetaKeys.Arrivals);
                write.Parameters.AddWithValue("$v", SyncArrivals.toJson(OneUpdate));
                write.ExecuteNonQuery();
            }
            return null;
        };
        Push(From(A));
        ApplySummary summary = null!;

        var error = await CaptureError(async () => summary = await Pull());

        Assert.NotNull(held);
        Assert.True(summary.Complete);
        Assert.Equal(1, summary.Inserted);
        Assert.Equal(1, Occurrences(error, Marker));
        held.Commit();
        held.Dispose();

        GitSyncArrivals.Add(_rig.Connection, SyncArrivals.removed(SyncArrivals.empty));

        Assert.Equal((0, 0, 0, 1, 1), Counts(Stored));
    }

    [GitFact]
    public async Task WriteFailure_IsLoggedOnce_AndDoesNotChangeTheResult()
    {
        SyncDb.Exec(_rig.Connection,
            "CREATE TRIGGER no_arrivals BEFORE INSERT ON _meta WHEN new.key = 'git_sync_arrivals' BEGIN SELECT RAISE(ABORT, 'no arrivals'); END");
        Push(From(A), From(B));
        ApplySummary summary = null!;

        var error = await CaptureError(async () => summary = await Pull());

        Assert.True(summary.Complete);
        Assert.Equal(2, summary.Inserted);
        Assert.Equal(_rig.Head, _rig.Last);
        Assert.Equal(1, Occurrences(error, Marker));
        Assert.Null(Raw);
    }
}
