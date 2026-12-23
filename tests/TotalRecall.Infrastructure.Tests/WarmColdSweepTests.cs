using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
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

    private WarmColdSweep Sweep() => new(
        _store, _store, _store, _log.LogEvent,
        new Core.Config.CompactionConfig(
            168.0, 0.3, 0.7, 7,
            FSharpOption<double>.None, FSharpOption<double>.None,
            FSharpOption<double>.None, FSharpOption<double>.None, 10, 5),
        coldDecayDays: 30, nowMs: () => _now);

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
}
