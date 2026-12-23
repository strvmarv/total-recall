using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests;

/// <summary>Idle, never-searched warm memories move to cold (#257).</summary>
public sealed class WarmColdSweepTests : IDisposable
{
    private const long Day = 24L * 60 * 60 * 1000;
    private const long Now = 1000 * Day;

    private readonly FakeEmbedder _embedder = new();
    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;
    private readonly CompactionLog _log;
    private long _now = Now;

    public WarmColdSweepTests()
    {
        _conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn, "user:local");
        _log = new CompactionLog(_conn);
    }

    public void Dispose() => _conn.Dispose();

    private bool _reembedding;

    private WarmColdSweep Sweep(VectorRepair? repair = null) => new(
        _store, _store, _store, _log.LogEvent,
        new Core.Config.CompactionConfig(
            168.0, 0.3, 0.7, 7,
            FSharpOption<double>.None, FSharpOption<double>.None,
            FSharpOption<double>.None, FSharpOption<double>.None, 10, 5),
        coldDecayDays: 30, nowMs: () => _now, repair: repair, reembedUnfinished: () => _reembedding);

    private string Warm(string content, int idleDays, int accessCount = 0)
    {
        var id = _store.InsertWithEmbedding(Tier.Warm, ContentType.Memory,
            new InsertEntryOpts(Content: content), _embedder.Embed(content));
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE warm_memories SET last_accessed_at = $at, updated_at = 5, access_count = $n WHERE id = $id";
        cmd.Parameters.AddWithValue("$at", Now - idleDays * Day);
        cmd.Parameters.AddWithValue("$n", accessCount);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
        return id;
    }

    private Entry? In(Tier tier, string id) => _store.Get(tier, ContentType.Memory, id);

    [Fact]
    public void Run_MovesOnlyIdleNeverSearchedEntries()
    {
        var idle = Warm("idle and unused", idleDays: 40);
        var recent = Warm("recent", idleDays: 10);
        var used = Warm("idle but once searched", idleDays: 40, accessCount: 1);

        Assert.Equal(1, Sweep().Run("s", "c"));

        Assert.NotNull(In(Tier.Cold, idle));
        Assert.Equal(5, In(Tier.Cold, idle)!.UpdatedAt);
        Assert.NotNull(In(Tier.Warm, recent));
        Assert.NotNull(In(Tier.Warm, used));
    }

    [Fact]
    public void Run_SavesScores_WithoutTouchingUpdatedAt()
    {
        var recent = Warm("recent", idleDays: 10);

        Sweep().Run("s", "c");

        var e = In(Tier.Warm, recent)!;
        Assert.InRange(e.DecayScore, 0.0001, 0.9999);
        Assert.Equal(5, e.UpdatedAt);
    }

    [Fact]
    public void Run_LogsEachMove()
    {
        var idle = Warm("idle and unused", idleDays: 40);

        Sweep().Run("s", "c");

        var row = Assert.Single(_log.GetRecentMovements(10));
        Assert.Equal("warm_sweep_decay", row.Reason);
        Assert.Equal("warm", row.SourceTier);
        Assert.Equal("cold", row.TargetTier);
        Assert.Equal(idle, Assert.Single(row.SourceEntryIds));
    }

    [Fact]
    public void Run_WaitsForTheInterval()
    {
        Assert.Equal(0, Sweep().Run("s", "c"));
        var idle = Warm("idle and unused", idleDays: 40);

        _now = Now + 6 * Day;
        Assert.Equal(0, Sweep().Run("s", "c"));
        Assert.NotNull(In(Tier.Warm, idle));

        _now = Now + 7 * Day;
        Assert.Equal(1, Sweep().Run("s", "c"));
    }

    private VectorRepair Repair(int limit = 50) =>
        new(_store, _store, _embedder, limit);

    private long Vectorless()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText =
            "SELECT count(*) FROM warm_memories WHERE rowid NOT IN (SELECT rowid FROM warm_memories_vec)";
        return (long)cmd.ExecuteScalar()!;
    }

    private void LoseVectors(params string[] contents)
    {
        EmbedderFingerprint.EnsureMatches(_store, _embedder);
        foreach (var c in contents) Warm(c, idleDays: 1);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM warm_memories_vec";
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Run_RestoresMissingVectors_ALimitedNumberPerCall_EvenWhenNotDue()
    {
        Sweep().Run("s", "c"); // records a run, so the next call is not due
        LoseVectors("one", "two", "three");

        Sweep(Repair(limit: 2)).Run("s", "c");
        Assert.Equal(1, Vectorless());

        Sweep(Repair(limit: 2)).Run("s", "c");
        Assert.Equal(0, Vectorless());
    }

    [Fact]
    public void Repair_DoesNothing_WhenTheStoredEmbedderDiffers()
    {
        LoseVectors("one");
        _store.SetMeta("embed.model", "some-other-model");

        Assert.Equal(0, Repair().Run());
        Assert.Equal(1, Vectorless());
    }

    [Fact]
    public void Run_DoesNothing_WhileAReembedIsUnfinished()
    {
        LoseVectors("one");
        var idle = Warm("idle and unused", idleDays: 40);
        _reembedding = true;

        Assert.Equal(0, Sweep(Repair()).Run("s", "c"));

        Assert.NotNull(In(Tier.Warm, idle));
        Assert.True(Vectorless() > 0);
    }

    /// <summary>Runs <paramref name="onEmbed"/> and fails when it says to.</summary>
    private sealed class HookEmbedder(Action onEmbed) : IEmbedder
    {
        private readonly FakeEmbedder _inner = new();
        public int Calls;
        public float[] Embed(string text)
        {
            Calls++;
            onEmbed();
            return _inner.Embed(text);
        }
        public EmbedderDescriptor Descriptor => _inner.Descriptor;
    }

    [Fact]
    public void Repair_StopsWhenItsTimeBudgetIsSpent()
    {
        LoseVectors("one", "two", "three");
        long clock = 0;
        var embedder = new HookEmbedder(() => { clock += 90_000; throw new TimeoutException("no answer"); });

        Assert.Equal(0, new VectorRepair(_store, _store, embedder, clockMs: () => clock).Run());

        Assert.Equal(1, embedder.Calls);
    }

    [Fact]
    public void Repair_DoesNotWriteAVectorForTextThatChangedMeanwhile()
    {
        LoseVectors("one");
        var embedder = new HookEmbedder(() =>
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE warm_memories SET content = 'edited by another writer'";
            cmd.ExecuteNonQuery();
        });

        Assert.Equal(0, new VectorRepair(_store, _store, embedder).Run());

        Assert.Equal(1, Vectorless());
    }

    [Fact]
    public void MoveForMaintenance_SkipsAnEntryUsedSinceItWasRead()
    {
        var id = Warm("idle and unused", idleDays: 40, accessCount: 1);

        Assert.False(_store.MoveForMaintenance(Tier.Warm, Tier.Cold, ContentType.Memory, id, 0, Now - 40 * Day));
        Assert.NotNull(In(Tier.Warm, id));
        Assert.True(_store.MoveForMaintenance(Tier.Warm, Tier.Cold, ContentType.Memory, id, 1, Now - 40 * Day));
        Assert.False(_store.MoveForMaintenance(Tier.Warm, Tier.Cold, ContentType.Memory, id, 1, Now - 40 * Day));
    }

    [Fact]
    public void Run_StillSweeps_WhenTheRepairItselfFails()
    {
        var idle = Warm("idle and unused", idleDays: 40);
        var repair = new VectorRepair(new BrokenRows(), _store, _embedder);

        Assert.Equal(1, Sweep(repair).Run("s", "c"));
        Assert.NotNull(In(Tier.Cold, idle));
    }

    private sealed class BrokenRows : ITierMaintenance
    {
        public IReadOnlyList<MemoryWithoutVector> ListMemoriesWithoutVector(int limit) =>
            throw new InvalidOperationException("database is busy");
        public void SetDecayScore(Tier tier, ContentType type, string id, double score) { }
        public bool MoveForMaintenance(Tier from, Tier to, ContentType type, string id, int accessCount, long lastAccessedAt) => false;
        public bool TryRestoreVector(Tier tier, string id, string content, ReadOnlyMemory<float> embedding) => false;
    }
}
