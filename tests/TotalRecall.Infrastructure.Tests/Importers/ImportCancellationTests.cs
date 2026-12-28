using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests;

/// <summary>
/// A cancelled import leaves every importer as <see cref="ImportStoppedException"/>;
/// it is never recorded as a file's error.
/// </summary>
public sealed class ImportCancellationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tr-cancel-{Guid.NewGuid():N}");
    private readonly MsSqliteConnection _conn;
    private readonly SqliteStore _store;
    private readonly VectorSearch _vec;
    private readonly ImportLog _log;

    public ImportCancellationTests()
    {
        Directory.CreateDirectory(_root);
        _conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(_conn);
        _store = new SqliteStore(_conn);
        _vec = new VectorSearch(_conn);
        _log = new ImportLog(_conn);
    }

    public void Dispose()
    {
        _store.Dispose();
        _conn.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    public sealed record ImporterCase(string Name, Func<ImportCancellationTests, IEmbedder, ImportResult> Run)
    {
        public override string ToString() => Name;
    }

    public static TheoryData<ImporterCase> Hosts() => new()
    {
        new ImporterCase("claude-code memory", (t, e) =>
        {
            t.Write("projects/p/memory/a.md", "A memory.");
            return new ClaudeCodeImporter(t._store, e, t._vec, t._log, t._root).ImportMemories();
        }),
        new ImporterCase("claude-code reference", (t, e) =>
        {
            t.Write("projects/p/memory/r.md", "---\ntype: reference\n---\nA reference.");
            return new ClaudeCodeImporter(t._store, e, t._vec, t._log, t._root).ImportMemories();
        }),
        new ImporterCase("copilot plan", (t, e) =>
        {
            t.Write("session-state/s1/plan.md", "A plan.");
            return new CopilotCliImporter(t._store, e, t._vec, t._log, t._root).ImportKnowledge();
        }),
        new ImporterCase("cursor global rules", (t, e) =>
        {
            t.WriteCursorGlobalRules("Be brief.");
            return t.Cursor(e).ImportKnowledge();
        }),
        new ImporterCase("cursor rule file", (t, e) =>
        {
            var project = Path.Combine(t._root, "proj");
            t.Write("proj/.cursorrules", "A rule.");
            t.Write("config/User/workspaceStorage/ws/workspace.json",
                $$"""{"folder":"{{new Uri(project).AbsoluteUri}}"}""");
            return t.Cursor(e).ImportKnowledge();
        }),
        new ImporterCase("cline rule", (t, e) =>
        {
            t.Write("rules/a.md", "A rule.");
            return t.Cline(e).ImportKnowledge();
        }),
        new ImporterCase("cline task", (t, e) =>
        {
            t.Write("data/state/taskHistory.json", """[{"id":"1","task":"Do it"}]""");
            return t.Cline(e).ImportKnowledge();
        }),
        new ImporterCase("opencode", (t, e) =>
        {
            t.Write("config/AGENTS.md", "Agents.");
            return new OpenCodeImporter(
                t._store, e, t._vec, t._log,
                dataPath: Path.Combine(t._root, "data"),
                configPath: Path.Combine(t._root, "config")).ImportKnowledge();
        }),
        new ImporterCase("hermes piece", (t, e) =>
        {
            t.Write("memories/MEMORY.md", "A piece.");
            return new HermesImporter(t._store, e, t._vec, t._log, t._root).ImportMemories();
        }),
        new ImporterCase("project docs", (t, e) =>
        {
            t.Write("repo/README.md", "# Readme\n\nText.");
            var cwd = Path.Combine(t._root, "repo");
            // The collection already exists, so the first embed is the file's own.
            new HierarchicalIndex(t._store, new FakeEmbedder(), t._vec)
                .CreateCollection(new CreateCollectionOpts("repo-project-docs", cwd));
            var index = new HierarchicalIndex(
                t._store, e, t._vec, new PlainImportWriter(t._store, t._vec, t._log));
            var ingester = new FileIngester(index, new IngestValidator(e, t._vec, t._store));
            return new ProjectDocsImporter(ingester, index, t._log, cwd).ImportKnowledge();
        }),
    };

    [Theory]
    [MemberData(nameof(Hosts))]
    public void ACancelledEmbed_LeavesTheImporter(ImporterCase c)
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var ex = Assert.Throws<ImportStoppedException>(
            () => c.Run(this, new CancellableEmbedder(new FakeEmbedder(), cts.Token)));

        Assert.Equal(ImportStopReason.Cancelled, ex.Reason);
    }

    [Fact]
    public void AnEmbedderTimeout_IsOneFilesError()
    {
        Write("session-state/s1/plan.md", "Times out.");
        Write("session-state/s2/plan.md", "Works.");
        var inner = new ScriptedEmbedder().Throw("Times out.", new TaskCanceledException("timed out"));

        var r = new CopilotCliImporter(
            _store, new CancellableEmbedder(inner, CancellationToken.None), _vec, _log, _root).ImportKnowledge();

        Assert.Equal((1, 1), (r.Imported, r.Errors.Count));
    }

    [Fact]
    public void ACancelDuringTheIngestCheck_IsNotSwallowed()
    {
        Write("repo/notes.md", "# Notes\n\nOne chunk.");
        var index = new HierarchicalIndex(_store, new FakeEmbedder(), _vec);
        var collectionId = index.CreateCollection(new CreateCollectionOpts("c", _root));
        using var cts = new CancellationTokenSource();
        var inner = new ScriptedEmbedder();
        // Document and one chunk are embedded; the check's probe is the third call.
        inner.OnCall = _ => { if (inner.Calls.Count == 2) cts.Cancel(); };
        var ingester = NewIngester(new CancellableEmbedder(inner, cts.Token));

        Assert.Throws<ImportStoppedException>(
            () => ingester.IngestFile(Path.Combine(_root, "repo", "notes.md"), collectionId));

        Assert.Equal(2, inner.Calls.Count);
        // The collection, the document and its chunk.
        Assert.Equal(3, _store.List(Tier.Cold, ContentType.Knowledge).Count);
    }

    [Fact]
    public void ACancelDuringADirectoryIngest_IsNotOneFilesError()
    {
        Write("repo/notes.md", "# Notes\n\nText.");
        using var cts = new CancellationTokenSource();
        var inner = new ScriptedEmbedder();
        // The collection is embedded; the first file's embed is cancelled.
        inner.OnCall = _ => cts.Cancel();
        var ingester = NewIngester(new CancellableEmbedder(inner, cts.Token));

        Assert.Throws<ImportStoppedException>(
            () => ingester.IngestDirectory(Path.Combine(_root, "repo")));
    }

    [Fact]
    public void CancellableEmbedder_PassesThroughAndDisposesTheInner()
    {
        var inner = new QueryEmbedder();
        var embedder = new CancellableEmbedder(inner, CancellationToken.None);

        Assert.Same(inner.Descriptor, embedder.Descriptor);
        // Not the interface default, which would drop the inner query prefix.
        Assert.Equal(2f, ((IEmbedder)embedder).EmbedQuery("q")[0]);
        embedder.Dispose();
        Assert.True(inner.Disposed);
    }

    [Fact]
    public void CancellableEmbedder_Cancelled_DoesNotCallTheInnerForAQuery()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var inner = new QueryEmbedder();
        var embedder = new CancellableEmbedder(inner, cts.Token);

        Assert.Throws<ImportStoppedException>(() => embedder.EmbedQuery("q"));
        Assert.Equal(0, inner.Queries);
    }

    private sealed class QueryEmbedder : IEmbedder, IDisposable
    {
        public bool Disposed { get; private set; }
        public EmbedderDescriptor Descriptor { get; } = new("test", "query", "", 1);
        public float[] Embed(string text) => new[] { 1f };
        public int Queries { get; private set; }
        public float[] EmbedQuery(string text)
        {
            Queries++;
            return new[] { 2f };
        }
        public void Dispose() => Disposed = true;
    }

    private FileIngester NewIngester(IEmbedder e) =>
        new(new HierarchicalIndex(_store, e, _vec), new IngestValidator(e, _vec, _store));

    private CursorImporter Cursor(IEmbedder e) =>
        new(_store, e, _vec, _log, Path.Combine(_root, "config"), Path.Combine(_root, "ext"));

    private ClineImporter Cline(IEmbedder e) =>
        new(_store, e, _vec, _log,
            dataPath: Path.Combine(_root, "data"),
            legacyPath: Path.Combine(_root, "legacy"),
            globalRulesPath: Path.Combine(_root, "rules"),
            globalRulesFallback: Path.Combine(_root, "rules-fallback"));

    private void Write(string relative, string contents)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    private void WriteCursorGlobalRules(string rules)
    {
        var dir = Path.Combine(_root, "config", "User", "globalStorage");
        Directory.CreateDirectory(dir);
        using var conn = new MsSqliteConnection($"Data Source={Path.Combine(dir, "state.vscdb")};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE ItemTable (key TEXT, value TEXT);" +
            "INSERT INTO ItemTable VALUES ('aicontext.personalContext', $v)";
        cmd.Parameters.AddWithValue("$v", rules);
        cmd.ExecuteNonQuery();
    }
}
