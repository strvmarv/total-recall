using System;
using System.IO;
using System.Linq;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary><see cref="TranscriptStore.OpenReadOnly"/>: reads an archive without writing, migrating or creating anything.</summary>
public sealed class TranscriptStoreReadOnlyTests : IDisposable
{
    private static readonly ArchiveFingerprint Fp = new("local", "model-a", "1", 384);
    private static readonly DateTimeOffset T0 = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-ro-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "archive.db");

    public TranscriptStoreReadOnlyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private TranscriptLocation Location => new(DbPath, IsMainDatabase: false);

    private string[] Listing() =>
        Directory.GetFileSystemEntries(_dir).Select(p => Path.GetFileName(p)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    /// <summary>A separate archive with one session and two chunks, closed cleanly.</summary>
    private void Seed()
    {
        using var db = new TranscriptTestDb();
        var session = db.AddSession("pi", "s1");
        db.AddChunk(session, "one");
        db.AddChunk(session, "two", exchangeStart: 1);
        db.Store.Dispose();
        File.Copy(db.Path, DbPath);
    }

    private TranscriptOpenResult OpenRo() => TranscriptStore.OpenReadOnly(Location);

    [Fact]
    public void OpenReadOnly_NoFile_IsAbsentAndCreatesNothing()
    {
        var before = Listing();

        var result = OpenRo();

        Assert.Equal(TranscriptOpenStatus.Absent, result.Status);
        Assert.Null(result.Store);
        Assert.Equal(before, Listing());
    }

    [Fact]
    public void OpenReadOnly_CleanlyClosedArchive_CountsAndLeavesBytesAlone()
    {
        Seed();
        var listing = Listing();
        var bytes = File.ReadAllBytes(DbPath);
        Assert.Equal(new[] { "archive.db" }, listing);

        var result = OpenRo();
        Assert.Equal(TranscriptOpenStatus.Opened, result.Status);
        using (var store = result.Store!)
        {
            var status = store.Status();
            Assert.Equal(1, status.Sessions);
            Assert.Equal(2, status.Chunks);
            Assert.Equal(2, store.CountEmbedding().Waiting);
            Assert.Null(store.ReadEmbedRun());
            Assert.Null(store.ReadEmbedFingerprint());
            Assert.Equal(listing, Listing());
        }

        Assert.Equal(listing, Listing());
        Assert.Equal(bytes, File.ReadAllBytes(DbPath));
    }

    [Fact]
    public void OpenReadOnly_LiveWriter_CountsAndAddsNoFile()
    {
        using var db = new TranscriptTestDb();
        var session = db.AddSession("pi", "s1");
        db.AddChunk(session, "one");
        using var writer = db.Connect();
        var listing = Directory.GetFileSystemEntries(db.Dir).OrderBy(p => p, StringComparer.Ordinal).ToArray();

        var result = TranscriptStore.OpenReadOnly(new TranscriptLocation(db.Path, IsMainDatabase: false));

        Assert.Equal(TranscriptOpenStatus.Opened, result.Status);
        using (var store = result.Store!)
        {
            var status = store.Status();
            Assert.Equal(1, status.Sessions);
            Assert.Equal(1, status.Chunks);
        }
        Assert.Equal(listing, Directory.GetFileSystemEntries(db.Dir).OrderBy(p => p, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void OpenReadOnly_OneSidecar_IsFailed()
    {
        Seed();
        File.WriteAllBytes(DbPath + "-wal", new byte[] { 1 });
        var listing = Listing();

        var result = OpenRo();

        Assert.Equal(TranscriptOpenStatus.Failed, result.Status);
        Assert.Equal(ReadOnlyDatabase.PendingWalText, result.Message);
        Assert.Equal(listing, Listing());
    }

    [Fact]
    public void OpenReadOnly_OlderVersion_IsOutdatedAndNotMigrated()
    {
        using var db = new TranscriptTestDb();
        db.Exec("DELETE FROM tx_schema_version WHERE version > 1");

        var result = TranscriptStore.OpenReadOnly(new TranscriptLocation(db.Path, IsMainDatabase: false));

        Assert.Equal(TranscriptOpenStatus.Outdated, result.Status);
        Assert.Null(result.Store);
        Assert.Equal(
            "the transcript archive is at schema version 1 and this total-recall needs " +
            TranscriptMigrationRunner.LatestVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            result.Message);
        Assert.Equal(1, db.Scalar("SELECT max(version) FROM tx_schema_version"));
    }

    [Fact]
    public void OpenReadOnly_ArchiveOnlyFileAtMainPath_IsRefused()
    {
        Seed();

        var result = TranscriptStore.OpenReadOnly(new TranscriptLocation(DbPath, IsMainDatabase: true));

        Assert.Equal(TranscriptOpenStatus.Refused, result.Status);
        Assert.Contains("holds only a transcript archive", result.Message);
    }

    [Fact]
    public void OpenReadOnly_WithVectors_AnswersCheckFingerprint()
    {
        using var db = new TranscriptTestDb();
        var session = db.AddSession("pi", "s1");
        var chunk = db.AddChunk(session, "one");
        var holder = new EmbedLeaseHolder("m", 100, "run");
        Assert.True(db.Store.TryAcquireEmbedLease(holder, T0, (_, _) => true));
        var vector = new float[384];
        vector[0] = 1;
        db.Store.StoreEmbeddings(new[] { new ChunkEmbedding(chunk, "one", vector) }, Fp, holder, T0);
        db.Store.ReleaseEmbedLease(holder);
        db.Store.Dispose();

        var result = TranscriptStore.OpenReadOnly(new TranscriptLocation(db.Path, IsMainDatabase: false));

        Assert.Equal(TranscriptOpenStatus.Opened, result.Status);
        using var store = result.Store!;
        Assert.Equal(FingerprintState.Match, store.CheckFingerprint(Fp));
    }

    [Fact]
    public void OpenReadOnly_Writing_Throws()
    {
        Seed();
        using var store = OpenRo().Store!;

        Assert.ThrowsAny<Exception>(() => store.ForgetAll(T0));
        Assert.Equal(1, store.Status().Sessions);
    }
}
