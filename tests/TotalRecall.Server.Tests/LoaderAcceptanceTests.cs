using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Skills;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Usage;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Server.Tests;

/// <summary>
/// The background loader with everything the composition gives it (the real importers, stores and docs lock) over one
/// database file that two servers share, that one of them leaves in the middle of an import, or whose collection is
/// removed meanwhile. The home directory is a temporary one. Embeddings come from a loopback service that a test can
/// stop inside a chosen text, and only the test moves the lock's clock and ends the loader's delays.
/// </summary>
[Collection("process-environment-console")]
public sealed class LoaderAcceptanceTests : IDisposable
{
    private readonly string _dir;
    private readonly Dictionary<string, string?> _saved = new();
    private readonly string _savedCwd = Directory.GetCurrentDirectory();
    private readonly List<Server> _servers = new();
    private readonly HashSet<int> _deadPids = new();
    private readonly MsSqliteConnection _conn;

    public LoaderAcceptanceTests()
    {
        // The importers record paths under the process's working directory, which the system gives with symlinks
        // resolved (macOS: /var is /private/var). Ask it the same way, so that expected paths are spelled alike.
        var temp = Directory.CreateTempSubdirectory("tr-load-acc-").FullName;
        Directory.SetCurrentDirectory(temp);
        _dir = Directory.GetCurrentDirectory();
        foreach (var d in new[] { Data, Home, Repo }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(_dir, ".git"), ""); // no repository above, whatever TMPDIR is
        Set("TOTAL_RECALL_HOME", Data);
        Set("TOTAL_RECALL_DB_PATH", null);
        Set("HOME", Home);
        Set("USERPROFILE", Home);
        Set("APPDATA", Path.Combine(_dir, "appdata"));
        Set("CLAUDE_CONFIG_DIR", Path.Combine(_dir, "claude"));
        Set("PI_CODING_AGENT_DIR", Path.Combine(_dir, "pi-agent"));
        Set("PI_CODING_AGENT_SESSION_DIR", Path.Combine(_dir, "pi-sessions"));
        Set("XDG_CONFIG_HOME", Path.Combine(_dir, "xdg-config"));
        Set("XDG_DATA_HOME", Path.Combine(_dir, "xdg-data"));
        Set("HERMES_HOME", Path.Combine(_dir, "hermes"));
        Directory.SetCurrentDirectory(Repo);
        _conn = SqliteConnection.Open(Db, pooling: false);
        MigrationRunner.RunMigrations(_conn);
    }

    private string Data => Path.Combine(_dir, "data");
    private string Home => Path.Combine(_dir, "userhome");
    private string Repo => Path.Combine(_dir, "repo");
    private string Db => Path.Combine(Data, "total-recall.db");

    public void Dispose()
    {
        foreach (var server in _servers) server.Dispose();
        _conn.Dispose();
        Directory.SetCurrentDirectory(_savedCwd);
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        MsSqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Set(string name, string? value)
    {
        _saved.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    // ---- the servers ----

    /// <summary>One server process, as far as its loader goes.</summary>
    private sealed class Server(LoopbackEmbeddings embeddings) : IDisposable
    {
        private readonly SemaphoreSlim _waits = new(0);
        private readonly SemaphoreSlim _ticks = new(0);

        public LoopbackEmbeddings Embeddings { get; } = embeddings;
        public ManualClock Clock { get; } = new();
        public StringWriter Errors { get; } = new();
        public BackgroundLoader Loader { get; set; } = null!;

        /// <summary>How often it asked for the docs lock.</summary>
        public int Asked;

        /// <summary>Ends when the loader starts to wait before it asks for the docs lock again.</summary>
        public async Task Waits()
        {
            var waits = _waits.WaitAsync();
            await Task.WhenAny(waits, Loader.Completion).Soon();
            Assert.True(waits.IsCompleted, "the loader ended and never waited for the docs lock\n" + Errors);
            Assert.Equal(LoadState.Waiting, Loader.Snapshot().State);
        }

        /// <summary>Thirty seconds are over: it asks again.</summary>
        public void AskAgain() => _ticks.Release();

        public async Task Delay(TimeSpan time, CancellationToken ct)
        {
            if (time != BackgroundLoader.LockRetry)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return;
            }
            _waits.Release();
            await _ticks.WaitAsync(ct);
        }

        /// <param name="lostLock">For the old holder of a takeover, which says that it was taken over.</param>
        public async Task EndsWithoutError(bool lostLock = false)
        {
            await Loader.Completion.Soon();
            var errors = Errors.ToString();
            Assert.Equal("", lostLock ? errors.Replace(LostLock + Environment.NewLine, "") : errors);
            Assert.Equal(new LoadSnapshot(LoadState.Completed, LoadStep.SelfTest, null, null, 0), Loader.Snapshot());
        }

        public void Dispose()
        {
            Loader.Dispose();
            Embeddings.Dispose();
            Loader.Completion.Wait(TimeSpan.FromSeconds(60));
        }
    }

    private const string LostLock =
        "[total-recall] background loading: another server took over the knowledge import; waiting for it";

    /// <summary>Its timers never fire: the holder of a lock with this clock never renews it, like a sleeping machine.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ms = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref _ms));
        public void Advance(TimeSpan time) => Interlocked.Add(ref _ms, (long)time.TotalMilliseconds);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new NoTimer();

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>A server that has not started yet. Its process id is its place in the list, from 1.</summary>
    private Server NewServer(
        string? repo = null, IRemoteBackend? cortex = null, Func<LoaderWork, LoaderWork>? change = null)
    {
        var server = new Server(new LoopbackEmbeddings());
        _servers.Add(server);
        var pid = _servers.Count;
        File.WriteAllText(Path.Combine(Data, "config.toml"),
            "[embedding]\nprovider = \"openai\"\nendpoint = \"" + server.Embeddings.Url + "\"\napi_key = \"x\"\n");
        var cfg = new ConfigLoader().LoadEffectiveConfig();
        server.Loader = new BackgroundLoader(
            ct =>
            {
                LoaderWork work;
                lock (_servers) // the importers take the working directory of the process
                {
                    Directory.SetCurrentDirectory(repo ?? Repo);
                    work = ServerComposition.OpenLocalLoaderWork(
                        cfg, Db, new UsageScanGate(), reindexProgress: null,
                        cortex is null ? null : (cortex, new SemaphoreSlim(1, 1)), ct);
                }
                work = Changed(work, acquire: () =>
                {
                    Interlocked.Increment(ref server.Asked);
                    return DocsLock.TryAcquire(Db, new DocsLockOptions("here", pid, IsAlive, server.Clock));
                });
                return change is null ? work : change(work);
            },
            new BackgroundLoaderOptions(server.Delay, server.Errors));
        return server;
    }

    private bool IsAlive(string machine, int pid)
    {
        lock (_deadPids) return !_deadPids.Contains(pid);
    }

    private static LoaderWork Changed(
        LoaderWork work, Func<DocsLock?>? acquire = null, IReadOnlyList<IImporter>? importers = null,
        Func<CancellationToken, Task>? flush = null) =>
        new()
        {
            Importers = importers ?? work.Importers,
            ScanUsage = work.ScanUsage,
            AcquireDocsLock = acquire ?? work.AcquireDocsLock,
            UseDocsLock = work.UseDocsLock,
            RunSelfTest = work.RunSelfTest,
            Flush = flush ?? work.Flush,
            OnDispose = work.Dispose,
        };

    // ---- the files ----

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>A file of several chunks, of which the last one is embedded as "{word}-end".</summary>
    private static string Doc(string word) =>
        $"# {word}-title\n\n{word}-start {Filler(word)}\n\n## {word}-section\n\n{Filler(word)} {word}-end\n";

    private static string Filler(string word) =>
        string.Join(' ', Enumerable.Range(0, 300).Select(i => word + i));

    private static readonly string[] Names = ["README.md", "CONTRIBUTING.md", "CLAUDE.md", "AGENTS.md"];

    /// <summary>Four files, imported in this order.</summary>
    private static string[] WriteRepository(string repo, string words = "")
    {
        foreach (var name in Names) Write(Path.Combine(repo, name), Doc(words + Path.GetFileNameWithoutExtension(name)));
        return Names.Select(n => Path.Combine(repo, n)).ToArray();
    }

    private static bool IsLastChunkOf(string word, string text) =>
        text.Contains(word + "-end") && !text.Contains(word + "-start");

    // ---- the database ----

    private List<string> Rows(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i).ToString())));
        return rows;
    }

    private void AssertNoLockRow() =>
        Assert.Empty(Rows($"SELECT value FROM _meta WHERE key = '{DocsLock.MetaKey}'"));

    /// <summary>
    /// The project docs in the database are these files, once each and whole, under one collection per repository;
    /// nothing else refers to a document or collection that is not there, and no vector is missing or left over.
    /// </summary>
    private void AssertDocs(params (string Repo, string[] Files)[] expected)
    {
        Assert.Equal(
            expected.Select(e => $"{Path.GetFileName(e.Repo)}-project-docs").Order(StringComparer.Ordinal),
            Rows("SELECT json_extract(metadata, '$.name') FROM cold_knowledge "
                + "WHERE json_extract(metadata, '$.type') = 'collection' ORDER BY 1"));
        Assert.Equal(
            expected.SelectMany(e => e.Files.Select(f => $"{Path.GetFileName(e.Repo)}-project-docs|{f}"))
                .Order(StringComparer.Ordinal),
            Rows("SELECT json_extract(c.metadata, '$.name'), d.source FROM cold_knowledge d "
                + "JOIN cold_knowledge c ON c.id = d.collection_id "
                + "WHERE json_extract(d.metadata, '$.type') = 'document'").Order(StringComparer.Ordinal));
        Assert.Empty(Rows(
            "SELECT d.source FROM cold_knowledge d WHERE json_extract(d.metadata, '$.type') = 'document' "
            + "AND (json_extract(d.metadata, '$.chunk_count') < 2 OR json_extract(d.metadata, '$.chunk_count') <> "
            + "(SELECT count(*) FROM cold_knowledge c WHERE c.parent_id = d.id))"));
        Assert.Equal(
            expected.SelectMany(e => e.Files).Order(StringComparer.Ordinal),
            Rows("SELECT source_path FROM import_log WHERE source_tool = 'project-docs'").Order(StringComparer.Ordinal));
        AssertNoOrphans();
    }

    private void AssertNoOrphans()
    {
        Assert.Empty(Rows(
            "SELECT k.id FROM cold_knowledge k "
            + "WHERE (k.collection_id IS NOT NULL AND k.collection_id NOT IN (SELECT id FROM cold_knowledge)) "
            + "OR (k.parent_id IS NOT NULL AND k.parent_id NOT IN (SELECT id FROM cold_knowledge))"));
        Assert.Equal(
            Rows("SELECT rowid FROM cold_knowledge ORDER BY rowid"),
            Rows("SELECT rowid FROM cold_knowledge_vec ORDER BY rowid"));
    }

    // ---- two servers ----

    [Fact]
    public async Task TwoServersStartedTogether_OneCollection_EveryFileOnce()
    {
        var files = WriteRepository(Repo);
        var memories = Path.Combine(Home, ".claude", "projects", "p", "memory");
        Write(Path.Combine(memories, "note.md"), "---\nname: note\n---\nA note.\n");
        Write(Path.Combine(memories, "ref.md"), "---\nname: ref\ntype: reference\n---\nA reference.\n");
        Server a = NewServer(), b = NewServer();
        // Both have found the reference missing before either stores it: memories are imported outside the lock.
        var inReference = new[] { a, b }.Select(s => s.Embeddings.HoldAt(t => t.Contains("A reference."))).ToArray();
        var inCollection = new[] { a, b }.Select(s => s.Embeddings.HoldAt(t => t.StartsWith("Collection: "))).ToArray();

        a.Loader.Start();
        b.Loader.Start();
        await Task.WhenAll(inReference.Select(h => h.Reached)).Soon();
        foreach (var hold in inReference) hold.Release();

        await Task.WhenAny(inCollection.Select(h => h.Reached)).Soon();
        var (first, second) = inCollection[0].Reached.IsCompleted ? (a, b) : (b, a);
        await second.Waits();
        foreach (var hold in inCollection) hold.Release();
        await first.EndsWithoutError();
        second.AskAgain();
        await second.EndsWithoutError();

        AssertDocs((Repo, files));
        Assert.Equal(["A note.\n"], Rows("SELECT content FROM warm_memories"));
        Assert.Equal(["A reference.\n"], Rows("SELECT content FROM cold_knowledge WHERE source LIKE '%ref.md'"));
        Assert.Equal(["claude-code|2"], Rows(
            "SELECT source_tool, count(*) FROM import_log WHERE source_tool <> 'project-docs' GROUP BY 1"));
        AssertNoLockRow();
    }

    [Fact]
    public async Task TheWaitingServer_ThenImportsItsOwnRepository()
    {
        var other = Path.Combine(_dir, "other");
        var files = WriteRepository(Repo);
        var otherFiles = WriteRepository(other, "other-");
        Server a = NewServer(), b = NewServer(other);
        var hold = a.Embeddings.HoldAt(t => IsLastChunkOf("CLAUDE", t));
        a.Loader.Start();
        await hold.Reached.Soon();

        b.Loader.Start();
        await b.Waits();
        Assert.Empty(b.Embeddings.Texts);
        b.AskAgain();
        await b.Waits(); // the first is still at it
        hold.Release();
        await a.EndsWithoutError();
        b.AskAgain();
        await b.EndsWithoutError();

        AssertDocs((Repo, files), (other, otherFiles));
        AssertNoLockRow();
    }

    // ---- takeovers ----

    /// <summary>What makes the lock of a holder free to take: ten minutes without a renewal, or its process is gone.</summary>
    private void LoseLock(Server next, bool killed)
    {
        if (killed)
            lock (_deadPids) _deadPids.Add(1);
        else
            next.Clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// The old holder comes back while the new one is inside the same embedding, so that neither has stored it. With
    /// "Collection" a second one would be made; with a file, it would be there twice.
    /// </summary>
    [Theory]
    [InlineData("Collection", false)]
    [InlineData("Collection", true)]
    [InlineData("CONTRIBUTING", false)]
    [InlineData("CONTRIBUTING", true)]
    public async Task ATakeoverInTheMiddleOfAFile_StoresTheFileOnce(string at, bool killed)
    {
        var files = WriteRepository(Repo);
        bool There(string text) => at == "Collection" ? text.StartsWith("Collection: ") : IsLastChunkOf(at, text);
        Server old = NewServer(), next = NewServer();
        var oldHold = old.Embeddings.HoldAt(There);
        var nextHold = next.Embeddings.HoldAt(There);
        old.Loader.Start();
        await oldHold.Reached.Soon();
        next.Loader.Start();
        await next.Waits();

        LoseLock(next, killed);
        next.AskAgain();
        await nextHold.Reached.Soon();
        var before = Rows("SELECT id FROM cold_knowledge ORDER BY id");
        oldHold.Release();
        await old.Waits();
        Assert.Equal(before, Rows("SELECT id FROM cold_knowledge ORDER BY id"));

        nextHold.Release();
        await next.EndsWithoutError();
        AssertDocs((Repo, files));
        old.AskAgain();
        await old.EndsWithoutError(lostLock: true);
        AssertDocs((Repo, files));
        AssertNoLockRow();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ATakeoverDuringAnotherImportersKnowledge_StoresItOnce(bool killed, bool oldComesBackFirst)
    {
        Write(Path.Combine(Home, ".copilot", "session-state", "s1", "plan.md"), "The plan.\n");
        Server old = NewServer(), next = NewServer();
        var oldHold = old.Embeddings.HoldAt(t => t.Contains("The plan."));
        var nextHold = next.Embeddings.HoldAt(t => t.Contains("The plan."));
        old.Loader.Start();
        await oldHold.Reached.Soon();
        next.Loader.Start();
        await next.Waits();
        LoseLock(next, killed);
        next.AskAgain();
        await nextHold.Reached.Soon();

        if (oldComesBackFirst)
        {
            oldHold.Release();
            await old.Waits();
            Assert.Empty(Rows("SELECT id FROM cold_knowledge"));
            nextHold.Release();
            await next.EndsWithoutError();
        }
        else
        {
            nextHold.Release();
            await next.EndsWithoutError();
            oldHold.Release();
            await old.Waits();
        }
        old.AskAgain();
        await old.EndsWithoutError(lostLock: true);

        Assert.Equal(["The plan.\n"], Rows("SELECT content FROM cold_knowledge"));
        Assert.Equal(["copilot-cli"], Rows("SELECT source_tool FROM import_log"));
        AssertNoOrphans();
        AssertNoLockRow();
    }

    // ---- removals ----

    public enum Removal { BetweenTwoFiles, DuringAFile, WhileAFileIsStored }

    /// <summary>Tells the test, on the loader's thread, how many files were looked at.</summary>
    private sealed class Watched(IImporter inner, Action<int> looked) : IImporter, IReportsProgress
    {
        public Action<int, int>? Progress
        {
            set => ((IReportsProgress)inner).Progress = (done, total) => { value?.Invoke(done, total); looked(done); };
        }

        public string Name => inner.Name;
        public bool Detect() => inner.Detect();
        public ImporterScanResult Scan() => inner.Scan();
        public ImportResult ImportMemories(string? project = null) => inner.ImportMemories(project);
        public ImportResult ImportKnowledge() => inner.ImportKnowledge();
    }

    /// <summary>Runs an action before the first delete of <c>kb_remove</c>, which has listed the members by then.</summary>
    private sealed class BeforeFirstDelete(IVectorSearch inner, Action action) : IVectorSearch
    {
        private bool _done;

        public void DeleteEmbedding(Tier tier, ContentType type, long rowid)
        {
            if (!_done)
            {
                _done = true;
                action();
            }
            inner.DeleteEmbedding(tier, type, rowid);
        }

        public void InsertEmbedding(Tier tier, ContentType type, string entryId, ReadOnlyMemory<float> embedding) =>
            inner.InsertEmbedding(tier, type, entryId, embedding);

        public IReadOnlyList<VectorSearchResult> SearchByVector(
            Tier tier, ContentType type, ReadOnlyMemory<float> queryVec, VectorSearchOpts opts) =>
            inner.SearchByVector(tier, type, queryVec, opts);

        public IReadOnlyList<VectorSearchResult> SearchMultipleTiers(
            IReadOnlyList<(Tier Tier, ContentType Type)> targets, ReadOnlyMemory<float> queryVec, VectorSearchOpts opts) =>
            inner.SearchMultipleTiers(targets, queryVec, opts);
    }

    /// <summary>Calls the real <c>kb_remove</c> for the one collection there is, over a connection of its own.</summary>
    private int RemoveCollection(Action? beforeFirstDelete = null)
    {
        using var conn = SqliteConnection.Open(Db, pooling: false);
        var store = new SqliteStore(conn);
        var collection = Assert.Single(store.ListByMetadata(
            Tier.Cold, ContentType.Knowledge, new Dictionary<string, string> { ["type"] = "collection" }));
        var remove = new KbRemoveHandler(
            store, new BeforeFirstDelete(new VectorSearch(conn), beforeFirstDelete ?? (() => { })));
        using var args = JsonDocument.Parse($$"""{"id":"{{collection.Id}}"}""");
        // It works synchronously.
        var answer = remove.ExecuteAsync(args.RootElement, CancellationToken.None).GetAwaiter().GetResult();
        using var json = JsonDocument.Parse(answer.Content[0].Text);
        return json.RootElement.EnumerateObject()
            .Single(p => p.Name.Contains("cascaded", StringComparison.OrdinalIgnoreCase)).Value.GetInt32();
    }

    [Theory]
    [InlineData(Removal.BetweenTwoFiles)]
    [InlineData(Removal.DuringAFile)]
    [InlineData(Removal.WhileAFileIsStored)]
    public async Task RemovingTheCollectionDuringTheImport_LeavesNoOrphan_AndDoesNotRecreateIt(Removal when)
    {
        WriteRepository(Repo);
        var removedBetween = 0;
        using var secondStored = new ManualResetEventSlim();
        var server = NewServer(change: work => Changed(work, importers:
        [
            .. work.Importers.SkipLast(1),
            new Watched(work.Importers[^1], done =>
            {
                if (done == 1 && when == Removal.BetweenTwoFiles) removedBetween = RemoveCollection();
                if (done == 2) secondStored.Set();
            }),
        ]));
        var inSecond = server.Embeddings.HoldAt(t => IsLastChunkOf("CONTRIBUTING", t));
        var inThird = server.Embeddings.HoldAt(t => IsLastChunkOf("CLAUDE", t));
        server.Loader.Start();
        await inSecond.Reached.Soon();

        switch (when)
        {
            case Removal.BetweenTwoFiles:
                Assert.True(removedBetween > 1); // the first file was stored
                break;
            case Removal.DuringAFile:
                Assert.True(RemoveCollection() > 1);
                break;
            case Removal.WhileAFileIsStored:
                var firstOnly = Rows("SELECT id FROM cold_knowledge WHERE collection_id IS NOT NULL").Count;
                var removed = await Task.Run(() => RemoveCollection(beforeFirstDelete: () =>
                {
                    inSecond.Release();
                    Assert.True(secondStored.Wait(TimeSpan.FromSeconds(60)));
                })).Soon();
                Assert.True(removed > firstOnly); // the second file came in between, and went too
                break;
        }
        inSecond.Release();
        inThird.Release();
        await server.Loader.Completion.Soon();

        Assert.Empty(Rows("SELECT id FROM cold_knowledge"));
        Assert.Empty(Rows("SELECT rowid FROM cold_knowledge_vec"));
        AssertNoLockRow();
        Assert.Equal(new LoadSnapshot(LoadState.Completed, LoadStep.SelfTest, null, null, 0), server.Loader.Snapshot());
        Assert.Contains("the collection of project-docs was removed", server.Errors.ToString());
        Assert.Single(server.Embeddings.Texts, t => t.StartsWith("Collection: "));
        Assert.DoesNotContain(server.Embeddings.Texts, t => t.Contains("AGENTS-start"));
    }

    // ---- a closed server ----

    public enum Inside { FirstEmbedding, LastEmbedding, IngestCheck }

    /// <summary>
    /// The close is noticed before the next embedding. After a file's last one there is none before the file is stored,
    /// and the check of the ingest runs after that, so there the file is whole and stays.
    /// </summary>
    [Theory]
    [InlineData(Inside.FirstEmbedding, 1)]
    [InlineData(Inside.LastEmbedding, 2)]
    [InlineData(Inside.IngestCheck, 2)]
    public async Task ServerClosedMidFile_ThenStartedAgain_EveryFileOnce_AndNoErrorCounted(Inside inside, int stored)
    {
        var files = WriteRepository(Repo);
        var closed = NewServer();
        var lastChunks = 0;
        var hold = closed.Embeddings.HoldAt(t => inside switch
        {
            Inside.FirstEmbedding => t.Contains("CONTRIBUTING-start"),
            Inside.LastEmbedding => IsLastChunkOf("CONTRIBUTING", t),
            _ => IsLastChunkOf("CONTRIBUTING", t) && ++lastChunks == 2, // the check embeds it again
        });
        closed.Loader.Start();
        await hold.Reached.Soon();

        closed.Loader.Dispose();
        hold.Release();
        await closed.Loader.Completion.Soon();

        Assert.Equal(LoadState.Cancelled, closed.Loader.Snapshot().State);
        Assert.Equal(0, closed.Loader.Snapshot().Errors);
        Assert.Equal("", closed.Errors.ToString());
        AssertDocs((Repo, files[..stored]));
        AssertNoLockRow();

        var again = NewServer();
        again.Loader.Start();
        await again.EndsWithoutError();

        AssertDocs((Repo, files));
        AssertNoLockRow();
        foreach (var file in files[..stored])
            Assert.DoesNotContain(again.Embeddings.Texts, t => t.Contains(Path.GetFileNameWithoutExtension(file)));
    }

    // ---- nothing to do ----

    [Fact]
    public async Task NothingToImport_NoLoading_NoHint_NoEmbed_NoLockRow()
    {
        using var embeddings = new LoopbackEmbeddings();
        Write(Path.Combine(Data, "config.toml"),
            "[embedding]\nprovider = \"openai\"\nendpoint = \"" + embeddings.Url + "\"\napi_key = \"x\"\n");
        var asked = 0;
        using var handles = ServerComposition.OpenConfigured(
            new ConfigLoader().LoadEffectiveConfig(), Db, "assistant", pathVariable: null,
            loaderWorkForTests: work => Changed(work, acquire: () =>
            {
                Interlocked.Increment(ref asked);
                return work.AcquireDocsLock!();
            }),
            // session_start then waits for the loader itself, however slow the machine
            loaderOptionsForTests: new BackgroundLoaderOptions(Delay: (_, ct) => Task.Delay(Timeout.Infinite, ct)));

        var start = await Call(handles, "session_start");
        await handles.Loader!.Completion.Soon();

        Assert.Equal(JsonValueKind.Null, start.GetProperty("backgroundTasks").ValueKind);
        Assert.DoesNotContain(
            start.GetProperty("hints").EnumerateArray(), h => h.GetRawText().Contains("loading_in_progress"));
        Assert.Equal(LoadState.Completed, handles.Loader.Snapshot().State);
        Assert.Empty(embeddings.Texts);
        Assert.Equal(0, asked);
        AssertNoLockRow();
    }

    /// <summary>The usual start: everything there is was imported by an earlier session.</summary>
    [Fact]
    public async Task EverythingImportedBefore_EmbedsNothing_AndLeavesNoLockRow()
    {
        var files = WriteRepository(Repo);
        Write(Path.Combine(Home, ".copilot", "session-state", "s1", "plan.md"), "The plan.\n");
        var first = NewServer();
        first.Loader.Start();
        await first.EndsWithoutError();

        var second = NewServer();
        second.Loader.Start();
        await second.EndsWithoutError();

        Assert.Empty(second.Embeddings.Texts);
        Assert.Equal(1, second.Asked);
        AssertDocs((Repo, files));
        AssertNoLockRow();
    }

    private static async Task<JsonElement> Call(ServerCompositionHandles handles, string tool)
    {
        Assert.True(handles.Registry.TryGet(tool, out var handler), tool);
        var result = await handler!.ExecuteAsync(null, CancellationToken.None).Soon();
        Assert.NotEqual(true, result.IsError);
        using var json = JsonDocument.Parse(result.Content[0].Text);
        return json.RootElement.Clone();
    }

    // ---- import_host ----

    public enum Mode { Cortex, Sqlite, CortexFallback }

    /// <summary>
    /// import_host comes first here, so the loader finds everything imported and queues nothing itself: what is not
    /// queued by import_host never reaches Cortex.
    /// </summary>
    [Theory]
    [InlineData(Mode.Cortex)]
    [InlineData(Mode.Sqlite)]
    [InlineData(Mode.CortexFallback)] // no [cortex] section
    public async Task ImportHostBeforeTheLoader_QueuesForCortexAsTheLoaderWould(Mode mode)
    {
        var files = WriteRepository(Repo);
        var memories = Path.Combine(Home, ".claude", "projects", "p", "memory");
        Write(Path.Combine(memories, "note.md"), "---\nname: note\n---\nA note.\n");
        Write(Path.Combine(memories, "ref.md"), "---\nname: ref\ntype: reference\n---\nA reference.\n");
        foreach (var name in new[] { "TOTAL_RECALL_CORTEX_URL", "TOTAL_RECALL_CORTEX_PAT" }) Set(name, null);
        using var embeddings = new LoopbackEmbeddings();
        Write(Path.Combine(Data, "config.toml"),
            "[embedding]\nprovider = \"openai\"\nendpoint = \"" + embeddings.Url + "\"\napi_key = \"x\"\n"
            + (mode == Mode.Sqlite ? "" : "[storage]\nmode = \"cortex\"\n")
            + (mode == Mode.Cortex ? "[cortex]\nurl = \"http://127.0.0.1:1/\"\npat = \"x\"\n" : ""));
        using var handles = ServerComposition.OpenConfigured(
            new ConfigLoader().LoadEffectiveConfig(), Db, "assistant", pathVariable: null,
            // nothing is sent, so the queue rows stay
            loaderWorkForTests: work => Changed(work, flush: _ => Task.CompletedTask));

        await Call(handles, "import_host");

        // the configured provider made the vectors
        Assert.Contains(embeddings.Texts, t => t.Contains("A note."));
        Assert.Contains(embeddings.Texts, t => t.Contains("AGENTS-start"));
        AssertDocs((Repo, files));
        var stored = Rows("SELECT id FROM warm_memories UNION ALL SELECT id FROM cold_knowledge ORDER BY id");
        List<string> Queued() => Rows(
            "SELECT entity_id FROM sync_queue WHERE entity_type = 'memory' AND operation = 'upsert' ORDER BY entity_id");
        var expected = mode == Mode.Cortex ? stored.Order(StringComparer.Ordinal).ToList() : [];
        Assert.Equal(expected, Queued());

        handles.Loader!.Start();
        await handles.Loader.Completion.Soon();

        Assert.Equal(0, handles.Loader.Snapshot().Errors);
        Assert.Equal(stored, Rows("SELECT id FROM warm_memories UNION ALL SELECT id FROM cold_knowledge ORDER BY id"));
        Assert.Equal(expected, Queued());
    }

    // ---- cortex ----

    /// <summary>A remote that takes everything and remembers the ids of each batch of entries.</summary>
    private sealed class TakingRemote : IRemoteBackend
    {
        public List<string[]> Batches { get; } = new();

        public Task UpsertMemoriesAsync(SyncEntry[] entries, CancellationToken ct)
        {
            Batches.Add(entries.Select(e => e.Id).ToArray());
            return Task.CompletedTask;
        }

        public Task DeleteMemoryAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SyncSearchResult[]> SearchKnowledgeAsync(string query, int topK, IReadOnlyList<string>? scopes, CancellationToken ct) => throw new NotSupportedException();
        public Task<SyncSearchResult[]> SearchMemoriesAsync(string query, string scope, int topK, CancellationToken ct) => throw new NotSupportedException();
        public Task<SyncStatusResult> GetStatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SyncPullResult> GetUserMemoriesModifiedSinceAsync(DateTimeOffset since, CancellationToken ct) => throw new NotSupportedException();
        public Task PushUsageEventsAsync(SyncUsageEvent[] events, CancellationToken ct) => Task.CompletedTask;
        public Task PushRetrievalEventsAsync(SyncRetrievalEvent[] events, CancellationToken ct) => Task.CompletedTask;
        public Task PushCompactionEntriesAsync(SyncCompactionEntry[] entries, CancellationToken ct) => Task.CompletedTask;
        public Task PushSkillUsageAsync(PluginSyncSkillUsageEvent[] events, CancellationToken ct) => Task.CompletedTask;
        public Task<PluginSyncSkillDto[]> GetSkillsModifiedSinceAsync(DateTime? since, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task InCortexMode_EveryStoredRowHasOneQueueRow_AndTheLoaderSendsThemAll()
    {
        var files = WriteRepository(Repo);
        var memories = Path.Combine(Home, ".claude", "projects", "p", "memory");
        for (var i = 0; i < 60; i++)
        {
            var type = i % 6 == 0 ? "type: reference\n" : "";
            Write(Path.Combine(memories, $"m{i}.md"), $"---\nname: m{i}\n{type}---\nMemory number {i}.\n");
        }
        var remote = new TakingRemote();
        List<string> queued = [];
        var server = NewServer(cortex: remote, change: work => Changed(work, flush: ct =>
        {
            queued = Rows("SELECT entity_id FROM sync_queue WHERE entity_type = 'memory' AND operation = 'upsert'");
            return work.Flush!(ct);
        }));

        server.Loader.Start();
        await server.EndsWithoutError();

        AssertDocs((Repo, files));
        Assert.Equal(["50"], Rows("SELECT count(*) FROM warm_memories"));
        Assert.Equal(["10"], Rows("SELECT count(*) FROM cold_knowledge WHERE collection_id IS NULL AND source LIKE '%/m%.md'"));
        var stored = Rows("SELECT id FROM warm_memories UNION ALL SELECT id FROM cold_knowledge ORDER BY id");
        Assert.Equal(stored, queued.Order(StringComparer.Ordinal));
        Assert.True(remote.Batches.Count > 1);
        Assert.Equal(stored, remote.Batches.SelectMany(b => b).Order(StringComparer.Ordinal));
        Assert.Empty(Rows("SELECT id FROM sync_queue"));
    }
}
