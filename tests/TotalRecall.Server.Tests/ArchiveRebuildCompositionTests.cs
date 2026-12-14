// The archive's rebuild as the sqlite and cortex compositions wire it (sub-spec 2026-11-30, section 6, "Where it runs"
// and "Ordering and promptness", test 9): the memory re-embed's completion kicks the archive pass with force, a memory
// re-embed that another process holds leaves the archive words-only (nothing deleted, nothing embedded), and the
// sync-on-read of a transcript tool never resets the archive's vectors. The sync test passes real sync seams (a fake
// ancestor chain, a marker for a fake host pid and the fixture adapter), as TranscriptSyncAcceptanceTests does.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using SqliteOpener = TotalRecall.Infrastructure.Storage.SqliteConnection;

[Collection("process-environment-console")]
public sealed class ArchiveRebuildCompositionTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private const string Host = "claude-code";
    private const int ShimA = 1_999_999_941;
    private const int HostA = 1_999_999_951;

    private readonly Dictionary<string, string?> _saved = new();
    private readonly List<IDisposable> _disposables = new();
    private readonly ClaudeFixtureHome _home = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-rebuild-comp-" + Guid.NewGuid().ToString("N"));
    private readonly TextWriter _stderr = Console.Error;
    private readonly StringWriter _log = new();
    private readonly TextWriter _syncLog;

    public ArchiveRebuildCompositionTests()
    {
        _syncLog = TextWriter.Synchronized(_log);
        Console.SetError(_syncLog);
    }

    private string DataDir => Path.Combine(_dir, "data");
    private string Db => Path.Combine(DataDir, "total-recall.db");
    private string UserHome => Path.Combine(_dir, "userhome");
    private TranscriptLocation MainLocation => new(Db, IsMainDatabase: true);

    public void Dispose()
    {
        foreach (var d in Enumerable.Reverse(_disposables))
        {
            try { d.Dispose(); } catch { /* best effort */ }
        }
        Console.SetError(_stderr);
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        MsSqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        _home.Dispose();
    }

    // ---- fakes -----------------------------------------------------------------------------------------------------

    /// <summary>A local embedder of a given model; deterministic vectors through <see cref="RecordingEmbedder"/>; records calls.</summary>
    private sealed class ModelEmbedder : IEmbedder
    {
        private readonly RecordingEmbedder _inner = new("local", 384);

        public ModelEmbedder(string model) => Descriptor = new EmbedderDescriptor("local", model, "1", 384);

        public EmbedderDescriptor Descriptor { get; }
        public ArchiveFingerprint Fingerprint => new(Descriptor.Provider, Descriptor.Model, Descriptor.Revision, Descriptor.Dimensions);
        public IReadOnlyList<string> Calls => _inner.Calls;
        public float[] Embed(string text) => _inner.Embed(text);
        public float[] EmbedQuery(string text) => _inner.EmbedQuery(text);
    }

    private static ArchiveFingerprint Fp(IEmbedder e) =>
        new(e.Descriptor.Provider, e.Descriptor.Model, e.Descriptor.Revision, e.Descriptor.Dimensions);

    private static EmbedderInspectionResult Inspected(IEmbedder e) => new(e, Fp(e), new EmbedderReadiness(true, null), null);

    // ---- setup -----------------------------------------------------------------------------------------------------

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    /// <summary>The archive on in the main database of a redirected data directory; Claude Code's and pi's directories redirected.</summary>
    private void Setup()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(UserHome);
        Set("TOTAL_RECALL_HOME", DataDir);
        Set("TOTAL_RECALL_DB_PATH", null);
        Set("HOME", UserHome);
        Set("USERPROFILE", UserHome);
        Set("CLAUDE_CONFIG_DIR", _home.Root);
        Set("PI_CODING_AGENT_DIR", Path.Combine(_dir, "pi-agent"));
        Set("PI_CODING_AGENT_SESSION_DIR", Path.Combine(_dir, "pi-sessions"));
        Set("TOTAL_RECALL_HOST", null);
        Set("XDG_CONFIG_HOME", Path.Combine(_dir, "xdg-config"));
        Set("XDG_DATA_HOME", Path.Combine(_dir, "xdg-data"));
        Set("HERMES_HOME", Path.Combine(_dir, "hermes"));
        File.WriteAllText(Path.Combine(DataDir, "config.toml"), "[transcripts]\nenabled = true\n");
        new TranscriptSentinel(DataDir).Write();
        var open = TranscriptStore.Open(MainLocation, create: true, UserHome);
        Assert.Equal(TranscriptOpenStatus.Opened, open.Status);
        open.Store!.Dispose();
        MsSqliteConnection.ClearAllPools();
    }

    private void WithStore(Action<ITranscriptStore> act)
    {
        var open = TranscriptStore.Open(MainLocation, create: false, UserHome);
        Assert.Equal(TranscriptOpenStatus.Opened, open.Status);
        using var store = open.Store!;
        act(store);
    }

    private static void EmbedAll(ITranscriptStore store, ModelEmbedder e)
    {
        var run = new TranscriptEmbedWorker(store, e)
            .Run(new EmbedGateResult(EmbedState.Ready, "ready"), e.Fingerprint, new EmbedBudget(null, null), CancellationToken.None);
        Assert.Equal(EmbedStopReason.Done, run.StoppedBy);
    }

    private long Scalar(string sql)
    {
        using var conn = SqliteOpener.Open(Db, pooling: false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private string? Text(string sql)
    {
        using var conn = SqliteOpener.Open(Db, pooling: false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() as string;
    }

    private long Vectors => Scalar("SELECT count(*) FROM tx_chunk_vec");
    private long MarkerRows => Scalar("SELECT count(*) FROM tx_state WHERE key IN ('reembed.target', 'reembed.maxid')");

    private ArchiveFingerprint? ArchiveStamp()
    {
        ArchiveFingerprint? fp = null;
        WithStore(s => fp = s.ReadEmbedFingerprint());
        return fp;
    }

    /// <summary>The main store: migrated, one warm memory, stamped with <paramref name="stamp"/>, and <c>_meta</c> rows to add.</summary>
    private void MainStore(IEmbedder stamp, params (string Key, string Value)[] meta)
    {
        using var conn = SqliteOpener.Open(Db);
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        store.InsertWithEmbedding(Tier.Warm, ContentType.Memory, new InsertEntryOpts("a memory zqxmemory"), stamp.Embed("a memory zqxmemory"));
        EmbedderFingerprint.Restamp(store, stamp);
        foreach (var (k, v) in meta) store.SetMeta(k, v);
        MsSqliteConnection.ClearAllPools();
    }

    private Process LiveChild()
    {
        var psi = new ProcessStartInfo("node") { UseShellExecute = false };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("setTimeout(()=>{},300000)");
        var proc = Process.Start(psi)!;
        _disposables.Add(new Killer(proc));
        return proc;
    }

    private sealed class Killer(Process p) : IDisposable
    {
        public void Dispose()
        {
            try { p.Kill(); } catch { /* gone */ }
            try { p.WaitForExit(5000); } catch { /* gone */ }
            p.Dispose();
        }
    }

    private void WaitForLog(string text)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < Wait)
        {
            if (Logged().Contains(text, StringComparison.Ordinal)) return;
            Thread.Sleep(25);
        }
        throw new Xunit.Sdk.XunitException($"'{text}' was never logged: {Logged()}");
    }

    private string Logged()
    {
        lock (_syncLog) return _log.ToString();
    }

    // ---- the coordinator's completion kicks the pass ---------------------------------------------------------------

    [Fact]
    public async Task MaybeStartBackgroundReindex_OnCompleted_KicksTheArchivePass()
    {
        Directory.CreateDirectory(_dir);
        var db = Path.Combine(_dir, "reindex.db");
        var old = new ModelEmbedder("old-model");
        using (var conn = SqliteOpener.Open(db))
        {
            MigrationRunner.RunMigrations(conn);
            var store = new SqliteStore(conn);
            store.InsertWithEmbedding(Tier.Warm, ContentType.Memory, new InsertEntryOpts("one memory"), old.Embed("one memory"));
            EmbedderFingerprint.Restamp(store, old);
        }
        MsSqliteConnection.ClearAllPools();

        // a pass that already ran inside its ten-minute interval: a plain kick would do nothing
        var passes = 0;
        var pass = new ArchivePass(() => { Interlocked.Increment(ref passes); return null; }, () => true,
            new ArchivePassOptions(MinInterval: TimeSpan.FromMinutes(10)));
        _disposables.Add(pass);
        pass.Kick();
        await pass.WaitIdleAsync().WaitAsync(Wait);
        Assert.Equal(1, passes);
        pass.Kick();
        await pass.WaitIdleAsync().WaitAsync(Wait);
        Assert.Equal(1, passes);

        using var completed = new ManualResetEventSlim(false);
        var embedder = new ModelEmbedder("new-model");
        var (progress, cts, _) = ServerComposition.MaybeStartBackgroundReindex(
            EmbedderCompatibility.ReindexInBackground, db, new ConfigLoader().LoadDefaults().Embedding,
            embedderFactory: () => embedder,
            onCompleted: () =>
            {
                pass.Kick(force: true);
                completed.Set();
            });
        using (cts)
        {
            Assert.True(completed.Wait(Wait), "onCompleted was never called");
            Assert.Equal(ReindexProgress.Phase.Completed, progress!.State); // completed before the callback
            await pass.WaitIdleAsync().WaitAsync(Wait);
        }

        Assert.Equal(2, passes); // the forced kick ran a pass inside the interval
        Assert.Contains("one memory", embedder.Calls);
        MsSqliteConnection.ClearAllPools();
    }

    [Fact]
    public void Compositions_WireTheForcedKick_AndTheRebuildContext()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "src", "TotalRecall.Server", "ServerComposition.cs")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var text = File.ReadAllText(Path.Combine(dir!, "src", "TotalRecall.Server", "ServerComposition.cs"));

        foreach (var header in new[] { "private static ServerCompositionHandles OpenSqlite(", "private static ServerCompositionHandles OpenCortexCore(" })
        {
            var start = text.IndexOf(header, StringComparison.Ordinal);
            Assert.True(start >= 0, header);
            var end = text.IndexOf("\n    private static ", start + header.Length, StringComparison.Ordinal);
            var body = text.Substring(start, (end > 0 ? end : text.Length) - start);
            Assert.Contains("MaybeStartBackgroundReindex(", body);
            Assert.Contains("Kick(force: true)", body);
            Assert.Contains("onCompleted:", body);
        }

        var build = text.Substring(text.IndexOf("private static Infrastructure.Transcripts.ArchivePass BuildArchivePass(", StringComparison.Ordinal));
        build = build.Substring(0, build.IndexOf("\n    private static ", 10, StringComparison.Ordinal));
        Assert.Contains("ResolveOnModelChange(cfg)", build);
        Assert.Contains("EmbedderFingerprint.ReadStampReadOnly(resolvedDbPath)", build);
        Assert.Contains("EmbeddingConfigIsCurrent(cfg)", build);
    }

    [Fact]
    public void EmbeddingConfigIsCurrent_FollowsTheConfigFile()
    {
        Directory.CreateDirectory(DataDir);
        Set("TOTAL_RECALL_HOME", DataDir);
        Set("TOTAL_RECALL_DB_PATH", null);
        var config = Path.Combine(DataDir, "config.toml");
        File.WriteAllText(config, "[transcripts]\nenabled = true\n");
        var loaded = new ConfigLoader().LoadEffectiveConfig();

        Assert.True(ServerComposition.EmbeddingConfigIsCurrent(loaded));

        File.WriteAllText(config, "[embedding]\nprovider = \"openai\"\nendpoint = \"http://127.0.0.1:1\"\napi_key = \"x\"\n");
        Assert.False(ServerComposition.EmbeddingConfigIsCurrent(loaded));

        File.WriteAllText(config, "[embedding\nnot toml");
        Assert.False(ServerComposition.EmbeddingConfigIsCurrent(loaded)); // unreadable: false, never a throw
    }

    // ---- a memory re-embed held by another process -----------------------------------------------------------------

    [Fact]
    public async Task CoordinatorLockHeldElsewhere_ArchiveEmbedsNothing()
    {
        Setup();
        var a = new ModelEmbedder("model-a");
        var b = new ModelEmbedder("model-b");
        var c = new ModelEmbedder("other-model");
        SeedArchive();
        WithStore(store => EmbedAll(store, a));
        Assert.Equal(a.Fingerprint, ArchiveStamp());
        var vectors = Vectors;
        Assert.True(vectors > 0);

        // the memories carry another model's stamp, and a live process of this machine holds the re-embed's lock
        var child = LiveChild();
        var lockValue = child.Id.ToString(CultureInfo.InvariantCulture) + ":" +
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        MainStore(c, ("embed.reindex.lock", lockValue));

        var inspections = 0;
        var handles = ServerComposition.OpenLocalForCatalog(Db, new ArchivePassOptions(
            EmbedBudget: new EmbedBudget(null, null),
            MinInterval: TimeSpan.Zero,
            Inspect: (_, _) => { Interlocked.Increment(ref inspections); return Inspected(b); },
            Sync: HermeticSync.Options));
        _disposables.Add(handles);
        WaitForLog("re-index already running elsewhere; skipping.");

        handles.ArchivePass!.Kick();
        await handles.ArchivePass.WaitIdleAsync().WaitAsync(Wait);

        Assert.Equal(ArchivePass.OutcomeDone, handles.ArchivePass.Last!.Outcome);
        Assert.Equal(EmbedState.FingerprintMismatch, handles.ArchivePass.Last.Embed!.State.State);
        Assert.True(inspections >= 1);
        Assert.Empty(b.Calls);
        Assert.Equal(vectors, Vectors);
        Assert.Equal(a.Fingerprint, ArchiveStamp());
        Assert.Equal(0, MarkerRows);
        Assert.Equal(lockValue, Text("SELECT value FROM _meta WHERE key = 'embed.reindex.lock'"));
        Assert.Equal(c.Descriptor, EmbedderFingerprint.ReadStampReadOnly(Db));

        // the words still find the archive
        var search = new TranscriptSearchService(() => new TranscriptSearchContext(
                MainLocation, ConfigLoader.LoadTranscriptsSettings(), "sqlite", new ConfigLoader().LoadEffectiveConfig().Embedding, b))
            .Search(new TranscriptSearchRequest("zqxarchive", null, null, null, null, false, 10), CancellationToken.None);
        Assert.Null(search.Error);
        Assert.False(search.MeaningOn);
        Assert.NotEmpty(search.Results);
    }

    private void SeedArchive()
    {
        using var conn = SqliteOpener.Open(Db, pooling: false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO tx_session (host, host_session_id, project_key, project_key_source, kind) VALUES ('claude-code', 'abc', 'o/r', 'remote', 'interactive');" +
            "INSERT INTO tx_chunk (session_id, exchange_start, exchange_end, part, chunk_type, redaction_version, content) VALUES (1, 0, 0, 0, 'dialogue', 1, 'one zqxarchive');" +
            "INSERT INTO tx_chunk (session_id, exchange_start, exchange_end, part, chunk_type, redaction_version, content) VALUES (1, 1, 1, 0, 'dialogue', 1, 'two two zqxarchive');" +
            "INSERT INTO tx_chunk (session_id, exchange_start, exchange_end, part, chunk_type, redaction_version, content) VALUES (1, 2, 2, 0, 'dialogue', 1, 'three three three zqxarchive');";
        cmd.ExecuteNonQuery();
    }

    // ---- the sync-on-read never resets -----------------------------------------------------------------------------

    /// <summary>Writes <c>&lt;data&gt;/live/claude-code-&lt;pid&gt;.json</c> naming <paramref name="s"/>, in the shape the hook writes.</summary>
    private void Marker(PlacedSession s, int pid)
    {
        var live = Path.Combine(DataDir, "live");
        Directory.CreateDirectory(live);
        var marker = new JsonObject
        {
            ["v"] = 1,
            ["host"] = Host,
            ["host_pid"] = pid,
            ["session_id"] = s.Id,
            ["transcript_path"] = s.Path,
            ["cwd"] = s.Cwd,
            ["at"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        };
        File.WriteAllText(Path.Combine(live, Host + "-" + pid.ToString(CultureInfo.InvariantCulture) + ".json"), marker.ToJsonString());
    }

    [Fact]
    public async Task SyncOnRead_NeverResets()
    {
        Setup();
        var cwd = Path.Combine(_home.Root, "work", "alpha");
        var s = ReadFixtureHome.Place(_home, cwd, "rebuild-sync",
            ReadFixtureHome.Dialogue(3, n => $"Opening question {n} zqxopen{n}", n => $"Opening answer {n}."));
        WithStore(store =>
        {
            var summary = new TranscriptBackfill(store, new ClaudeCodeAdapter(_home.ProjectsDir), resolver: null, userHome: UserHome)
                .Run(CancellationToken.None);
            Assert.Equal(1, summary.New);
        });
        var a = new ModelEmbedder("model-a");
        WithStore(store => EmbedAll(store, a));
        var vectors = Vectors;
        Assert.True(vectors > 0);
        var vectorIds = Scalar("SELECT sum(rowid) FROM tx_chunk_vec");

        // the session grows by one exchange; the running embedder is another model
        _home.AppendExchange(s, "zqxgrown1 what about the index?", "zqxgrown2 the index is fine.", 50);
        Marker(s, HostA);
        var b = new RecordingEmbedder("local", 384);
        // The memories are already migrated to b: a sync that consulted the rebuild decision would reset, so only
        // "the sync never resets" keeps the vectors.
        MainStore(new RecordingEmbedder("local", 384));

        var sync = new TranscriptSyncOptions(
            Ancestors: () => new[] { ShimA, HostA },
            ProcessStart: _ => null,
            Adapters: () => new ITranscriptAdapter[] { new ClaudeCodeAdapter(_home.ProjectsDir) },
            Embedder: b);
        var handles = ServerComposition.OpenLocalForCatalog(Db, new ArchivePassOptions(
            Inspect: (_, _) => Inspected(b), Sync: sync));
        _disposables.Add(handles);

        Assert.True(handles.Registry.TryGet("transcript_search", out var handler));
        var r = await handler!.ExecuteAsync(
            JsonDocument.Parse("{\"query\":\"zqxgrown1\",\"scope\":\"all\"}").RootElement.Clone(), CancellationToken.None);
        Assert.NotEqual(true, r.IsError);

        Assert.Equal(1, Scalar("SELECT count(*) FROM tx_chunk WHERE content LIKE '%zqxgrown1%'")); // the sync ran
        Assert.Equal(vectors, Vectors);                                                             // every old vector kept
        Assert.Equal(vectorIds, Scalar("SELECT sum(rowid) FROM tx_chunk_vec"));
        Assert.Equal(a.Fingerprint, ArchiveStamp());                                                // the stamp unchanged
        Assert.Equal(0, MarkerRows);                                                                // no reset
        Assert.Empty(b.Calls);                                                                      // nothing embedded
        Assert.Null(handles.ArchivePass!.Last);                                                     // no pass ran
    }
}
