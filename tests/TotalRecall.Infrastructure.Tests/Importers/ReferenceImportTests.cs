using System;
using System.Collections.Generic;
using System.IO;
using NSubstitute;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Importers;

/// <summary>
/// A host file is stored once and whole, whatever its type: an interrupted or
/// doubled import of a reference file leaves one entry. No Integration trait:
/// CI runs these.
/// </summary>
public sealed class ReferenceImportTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "tr-refimport-" + Guid.NewGuid().ToString("N"));
    private readonly List<MsSqliteConnection> _connections = new();

    public ReferenceImportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var conn in _connections) conn.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private sealed class CallbackEmbedder(Action callback) : IEmbedder
    {
        private readonly FakeEmbedder _inner = new();
        public EmbedderDescriptor Descriptor => _inner.Descriptor;

        public float[] Embed(string text)
        {
            callback();
            return _inner.Embed(text);
        }
    }

    private MsSqliteConnection Open()
    {
        var conn = SqliteConnection.Open(Path.Combine(_dir, "total-recall.db"), pooling: false);
        MigrationRunner.RunMigrations(conn);
        _connections.Add(conn);
        return conn;
    }

    private string ClaudeHome(string type)
    {
        var home = Path.Combine(_dir, "claude");
        var memory = Path.Combine(home, "projects", "-home-user-myproj", "memory");
        Directory.CreateDirectory(memory);
        File.WriteAllText(
            Path.Combine(memory, "notes.md"),
            $"---\nname: notes\ntype: {type}\n---\nArchitecture notes.");
        return home;
    }

    private static long Scalar(MsSqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static (long Rows, long Vectors, long Logged) Cold(MsSqliteConnection conn) => (
        Scalar(conn, "SELECT COUNT(*) FROM cold_knowledge"),
        Scalar(conn, "SELECT COUNT(*) FROM cold_knowledge_vec"),
        Scalar(conn, "SELECT COUNT(*) FROM import_log"));

    [Fact]
    public void TwoServersImportingOneReferenceFile_StoreOneEntry()
    {
        var home = ClaudeHome("reference");
        var first = Open();
        var second = Open();

        ClaudeCodeImporter Importer(MsSqliteConnection conn, IEmbedder embedder)
        {
            var store = new SqliteStore(conn);
            return new ClaudeCodeImporter(
                store, embedder, new VectorSearch(conn), new ImportLog(conn), home,
                new SqliteImportWriter(store));
        }

        // The second server imports the file while the first one embeds it.
        ImportResult? raced = null;
        var result = Importer(first, new CallbackEmbedder(
            () => raced = Importer(second, new FakeEmbedder()).ImportMemories())).ImportMemories();

        Assert.Equal((1, 0), (raced!.Imported, raced.Skipped));
        Assert.Equal((0, 1), (result.Imported, result.Skipped));
        Assert.Empty(result.Errors);
        Assert.Equal((1, 1, 1), Cold(first));
    }

    [Fact]
    public void AReferenceFileCutOffAfterItsRow_IsCompletedNotRepeated()
    {
        var home = ClaudeHome("reference");
        var conn = Open();
        var real = new VectorSearch(conn);
        var vectors = Substitute.For<IVectorSearch>();
        var calls = 0;
        vectors
            .When(v => v.InsertEmbedding(
                Arg.Any<Tier>(), Arg.Any<ContentType>(), Arg.Any<string>(), Arg.Any<ReadOnlyMemory<float>>()))
            .Do(c =>
            {
                if (calls++ == 0) throw new IOException("killed");
                real.InsertEmbedding(
                    c.ArgAt<Tier>(0), c.ArgAt<ContentType>(1), c.ArgAt<string>(2),
                    c.ArgAt<ReadOnlyMemory<float>>(3));
            });
        var importer = new ClaudeCodeImporter(
            new SqliteStore(conn), new FakeEmbedder(), vectors, new ImportLog(conn), home);

        Assert.Single(importer.ImportMemories().Errors);
        Assert.Equal((1, 0, 0), Cold(conn));

        Assert.Equal(1, importer.ImportMemories().Imported);
        Assert.Equal((1, 1, 1), Cold(conn));
    }

    [Fact]
    public void AFailedEmbed_LeavesNoRow_ForAMemoryToo()
    {
        var conn = Open();
        var embedder = new FlakyEmbedder { Left = 0 };
        var importer = new ClaudeCodeImporter(
            new SqliteStore(conn), embedder, new VectorSearch(conn), new ImportLog(conn),
            ClaudeHome("user"));

        Assert.Single(importer.ImportMemories().Errors);
        Assert.Equal(0, Scalar(conn, "SELECT COUNT(*) FROM warm_memories"));

        embedder.Left = int.MaxValue;
        Assert.Equal(1, importer.ImportMemories().Imported);
        Assert.Equal(1, Scalar(conn, "SELECT COUNT(*) FROM warm_memories"));
    }
}
