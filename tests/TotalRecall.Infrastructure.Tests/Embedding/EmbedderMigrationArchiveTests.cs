using System;
using System.Collections.Generic;
using System.IO;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.GitSync;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using ArchiveState = TotalRecall.Infrastructure.Transcripts.FingerprintState;

namespace TotalRecall.Infrastructure.Tests.Embedding;

/// <summary>
/// The archive's rebuild decision (sub-spec section 6, "The decision") and the main store's stamp readers it compares
/// with (Ruling 1). Not <c>Integration</c>-trait.
/// </summary>
public sealed class EmbedderMigrationArchiveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-archive-decide-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        MsSqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static IEnumerable<object[]> EveryCombination()
    {
        foreach (var state in new[] { ArchiveState.Unstamped, ArchiveState.Match, ArchiveState.Mismatch })
        foreach (var mode in new[] { OnModelChange.Auto, OnModelChange.Warn, OnModelChange.Block })
        foreach (var ready in new[] { false, true })
        foreach (var current in new[] { false, true })
        foreach (var migrated in new[] { false, true })
            yield return new object[] { state, mode, ready, current, migrated };
    }

    [Theory]
    [MemberData(nameof(EveryCombination))]
    public void DecideArchive_EveryCombination(
        ArchiveState state, OnModelChange mode, bool modelReady, bool configCurrent, bool memoriesMigrated)
    {
        ArchiveRebuild expected;
        if (state != ArchiveState.Mismatch)
            expected = ArchiveRebuild.NotNeeded;
        else if (mode != OnModelChange.Auto || !modelReady || !configCurrent)
            expected = ArchiveRebuild.WordsOnly;
        else if (!memoriesMigrated)
            expected = ArchiveRebuild.WaitForMemories;
        else
            expected = ArchiveRebuild.Rebuild;

        Assert.Equal(expected, EmbedderMigration.DecideArchive(state, mode, modelReady, configCurrent, memoriesMigrated));
    }

    [Fact]
    public void WordsOnlyReason_Texts()
    {
        Assert.Equal("on_model_change is warn", EmbedderMigration.ArchiveWordsOnlyReason(OnModelChange.Warn, true, true));
        Assert.Equal("on_model_change is block", EmbedderMigration.ArchiveWordsOnlyReason(OnModelChange.Block, true, true));
        Assert.Equal("the embedding model is not ready", EmbedderMigration.ArchiveWordsOnlyReason(OnModelChange.Auto, false, true));
        Assert.Equal(
            "the configuration changed after the server started; restart it",
            EmbedderMigration.ArchiveWordsOnlyReason(OnModelChange.Auto, true, false));
        // the policy is named first, then readiness
        Assert.Equal("on_model_change is warn", EmbedderMigration.ArchiveWordsOnlyReason(OnModelChange.Warn, false, false));
    }

    [Fact]
    public void ReadStamp_And_ReadStampReadOnly()
    {
        var stub = new StubEmbedder("local", "bge-small-en-v1.5", "rev1", 384);

        // ReadStamp over any meta store
        var meta = new InMemoryMetaStore();
        Assert.Null(EmbedderFingerprint.ReadStamp(meta));
        EmbedderFingerprint.Restamp(meta, stub);
        Assert.Equal(stub.Descriptor, EmbedderFingerprint.ReadStamp(meta));

        // a missing file
        var path = Path.Combine(_root, "main", "total-recall.db");
        Assert.Null(EmbedderFingerprint.ReadStampReadOnly(path));

        // a migrated, unstamped database
        SyncDb.CreateMigrated(path);
        Assert.Null(EmbedderFingerprint.ReadStampReadOnly(path));

        // stamped, read while a write connection is open
        using (var conn = SyncDb.OpenMigrated(path))
        {
            var store = new SqliteStore(conn);
            EmbedderFingerprint.Restamp(store, stub);
            Assert.Equal(stub.Descriptor, EmbedderFingerprint.ReadStamp(store));
            Assert.Equal(stub.Descriptor, EmbedderFingerprint.ReadStampReadOnly(path));
        }
        MsSqliteConnection.ClearAllPools();

        // and after it closed
        Assert.Equal(stub.Descriptor, EmbedderFingerprint.ReadStampReadOnly(path));

        // a file that is not a database reads as no stamp, never throws
        var junk = Path.Combine(_root, "junk.db");
        File.WriteAllText(junk, "not a database");
        Assert.Null(EmbedderFingerprint.ReadStampReadOnly(junk));
    }
}
