using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.FSharp.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// <see cref="TranscriptStore.Reproject(Func{string?, string, ProjectIdentity}, Func{string, ITranscriptAdapter})"/>
/// (retention spec section 5, test 7): the exclusions are extended first (only with a remote key of the same repository),
/// then every session's project is derived again; a changed key moves the session, its vectors' project and its chunk
/// headers; a session under a forgotten project is left; an unknown host or a failed derivation is skipped.
/// </summary>
public sealed class TranscriptReprojectTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly EmbedGateResult Ready = new(EmbedState.Ready, "ready");
    private static readonly ArchiveFingerprint Fp = new("local", "bge-small-en-v1.5", "rev1", 384);
    private const string At = "2026-01-01T00:00:00.0000000Z";

    private readonly string _root;
    private readonly string _home;
    private readonly TranscriptTestDb _db;

    public TranscriptReprojectTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tr-reproject-" + Guid.NewGuid().ToString("N"));
        _home = Path.Combine(_root, "home", "me");
        Directory.CreateDirectory(_home);
        _db = new TranscriptTestDb(userHome: _home);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private TranscriptStore Store => (TranscriptStore)_db.Store;

    private string MakeRepo(string relative, string? remoteUrl)
    {
        var repo = Path.Combine(_root, relative);
        var git = Path.Combine(repo, ".git");
        Directory.CreateDirectory(git);
        var config = remoteUrl is null
            ? "[core]\n\trepositoryformatversion = 0\n"
            : $"[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = {remoteUrl}\n";
        File.WriteAllText(Path.Combine(git, "config"), config);
        return repo;
    }

    private static string Header(string key) =>
        TranscriptChunker.Header("claude-code", "abcd1234", key, "2026-01-01", "interactive", "dialogue", 0, 0);

    private long AddSession(string id, string key, string? cwd, string source = "remote", string? root = null,
        string host = "claude-code")
    {
        var s = _db.AddSession(host, id, projectKey: key, cwd: cwd, projectRoot: root);
        if (source != "remote")
            _db.Exec($"UPDATE tx_session SET project_key_source = '{source}' WHERE id = {s}");
        return s;
    }

    private long AddChunks(long session, string key, params string[] bodies)
    {
        long last = 0;
        for (var i = 0; i < bodies.Length; i++)
            last = _db.AddChunk(session, Header(key) + "\n\n" + bodies[i], exchangeStart: i);
        return last;
    }

    private void Forgotten(string key, string? rootsJson) =>
        _db.Exec("INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at) VALUES " +
                 $"('project', NULL, NULL, '{key}', {(rootsJson is null ? "NULL" : "'" + rootsJson + "'")}, '{At}')");

    private static string Roots(params string[] roots) =>
        "[" + string.Join(",", roots.Select(r => "\"" + r.Replace("\\", "\\\\") + "\"")) + "]";

    private static ITranscriptAdapter Adapter(string host) => TranscriptAdapters.Create(host);

    private ReprojectResult Real() => _db.Store.Reproject(new ProjectResolver(), Adapter);

    private void Embed(IEmbedder embedder) =>
        new TranscriptEmbedWorker(_db.Store, embedder, new ManualTimeProvider(T0), "host-a", 100, (_, _) => true)
            .Run(Ready, Fp, new EmbedBudget(null, null), CancellationToken.None);

    private (string Key, string Source, string? Root) SessionRow(long id)
    {
        using var conn = _db.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT project_key, project_key_source, project_root FROM tx_session WHERE id = {id}";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        return (r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
    }

    private List<string> Contents(long session)
    {
        using var conn = _db.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT content FROM tx_chunk WHERE session_id = {session} ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private List<(string Key, string? Roots, string At, long Pruned)> ForgottenRows()
    {
        using var conn = _db.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT project_key, roots, at, pruned FROM tx_forgotten ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string?, string, long)>();
        while (r.Read())
            list.Add((r.IsDBNull(0) ? "" : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetInt64(3)));
        return list;
    }

    private static Core.Config.EmbeddingConfig LocalEmbedding() => new(
        "bge-small-en-v1.5", 384, FSharpOption<string>.None,
        FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None,
        FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None);

    private TranscriptSearchResponse Search(IEmbedder embedder, string query, string project) =>
        new TranscriptSearchService(
                () => new TranscriptSearchContext(
                    new TranscriptLocation(_db.Path, IsMainDatabase: false),
                    new TranscriptsSettings(true, string.Empty, null, 0, false),
                    "sqlite", LocalEmbedding(), embedder),
                new ManualTimeProvider(T0))
            .Search(new TranscriptSearchRequest(query, null, project, null, null, false, 10), CancellationToken.None);

    // ------------------------------------------------------------------
    // Moves
    // ------------------------------------------------------------------

    [Fact]
    public void KeyChanges_SessionMoved_VectorsProjectFollows_HeadersSayNewKey()
    {
        var s = AddSession("s1", "old/key", "/x/app", root: "/x/app");
        AddChunks(s, "old/key", "User: first\n\nAssistant: one", "User: second\n\nAssistant: two");
        var other = AddSession("s2", "keep/key", "/y/keep", root: "/y/keep");
        AddChunks(other, "keep/key", "User: stays");
        var embedder = new ScriptedEmbedder();
        Embed(embedder);
        var keptBefore = Contents(other);

        var result = Store.Reproject(
            (cwd, _) => cwd == "/x/app"
                ? new ProjectIdentity("new/key", "remote", "/x/app", cwd)
                : new ProjectIdentity("keep/key", "remote", "/y/keep", cwd),
            Adapter);

        Assert.Equal(2, result.Sessions);
        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Left);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.Unparsed);
        Assert.Equal(2, result.ChunksReembed);
        Assert.True(result.WalTruncated);
        Assert.Equal(("new/key", "remote", (string?)"/x/app"), SessionRow(s));
        Assert.All(Contents(s), c => Assert.StartsWith(Header("new/key") + "\n\n", c));
        Assert.Equal(keptBefore, Contents(other));
        // The moved chunks were queued again; the other session's vector is kept.
        Assert.Equal(0, _db.Scalar($"SELECT count(*) FROM tx_chunk_vec WHERE session_id = {s}"));
        Assert.Equal(1, _db.Scalar($"SELECT count(*) FROM tx_chunk_vec WHERE session_id = {other}"));

        Embed(embedder);
        Assert.Equal(2, _db.Scalar($"SELECT count(*) FROM tx_chunk_vec WHERE session_id = {s} AND project = 'new/key'"));
        Assert.Equal(1, _db.Scalar($"SELECT count(*) FROM tx_chunk_vec WHERE session_id = {other} AND project = 'keep/key'"));
    }

    [Fact]
    public void StoredCwdNowARepository_GetsRemoteKeyAndRoot()
    {
        var cwd = Path.Combine(_root, "work", "app");
        var s = AddSession("s1", "app", cwd, source: "path");
        AddChunks(s, "app", "User: hello");
        var repo = MakeRepo(Path.Combine("work", "app"), "git@host:acme/app.git");

        var result = Real();

        Assert.Equal(1, result.Moved);
        Assert.Equal(("acme/app", "remote", (string?)repo), SessionRow(s));
        Assert.StartsWith(Header("acme/app"), Contents(s)[0]);
    }

    [Fact]
    public void MovedChunks_FoundByWordsAtOnce_ByMeaningAfterReembed()
    {
        var s = AddSession("moving", "old/key", "/x/app");
        AddChunks(s, "old/key", "User: the invoices are late\n\nAssistant: I will chase them");
        var embedder = new ScriptedEmbedder();
        Embed(embedder);

        Store.Reproject((cwd, _) => new ProjectIdentity("new/key", "remote", null, cwd), Adapter);

        var atOnce = Search(embedder, "invoices", "new/key");
        Assert.NotEmpty(atOnce.Results);
        Assert.All(atOnce.Results, h => Assert.Equal("claude-code:moving", h.Session));
        Assert.All(atOnce.Results, h => Assert.DoesNotContain("meaning", h.Via));
        Assert.Contains(atOnce.Results, h => h.Via.Contains("words"));
        Assert.Empty(Search(embedder, "invoices", "old/key").Results);

        Embed(embedder);
        var later = Search(embedder, "invoices", "new/key");
        Assert.Contains(later.Results, h => h.Via.Contains("meaning"));
    }

    [Fact]
    public void StoredRemote_NotReplacedByPath()
    {
        var s = AddSession("s1", "owner/repo", "/gone/repo", root: "/gone/repo");
        AddChunks(s, "owner/repo", "User: hi");
        var before = Contents(s);

        var result = Store.Reproject((cwd, _) => new ProjectIdentity("repo", "path", null, cwd), Adapter);

        Assert.Equal(0, result.Moved);
        Assert.Equal(0, result.ChunksReembed);
        Assert.Equal(("owner/repo", "remote", (string?)"/gone/repo"), SessionRow(s));
        Assert.Equal(before, Contents(s));
    }

    [Fact]
    public void UnknownHost_Or_ThrowingDerive_SkippedAndCounted()
    {
        var unknown = AddSession("s1", "old/key", "/x/a", host: "other-host");
        AddChunks(unknown, "old/key", "User: a");
        var throwing = AddSession("s2", "old/key", "/boom");
        AddChunks(throwing, "old/key", "User: b");
        var newline = AddSession("s3", "old/key", "/nl", source: "path");
        AddChunks(newline, "old/key", "User: c");
        var before = Contents(unknown).Concat(Contents(throwing)).Concat(Contents(newline)).ToList();

        var result = Store.Reproject(
            (cwd, _) => cwd switch
            {
                "/boom" => throw new IOException("unreadable"),
                // A folder name can hold a line break; no one-line header can carry it.
                "/nl" => new ProjectIdentity("two\nlines", "path", null, cwd),
                _ => new ProjectIdentity("new/key", "remote", null, cwd),
            },
            Adapter);

        Assert.Equal(3, result.Sessions);
        Assert.Equal(2, result.Skipped);
        Assert.Equal(1, result.LineBreak);
        Assert.Equal(0, result.Moved);
        Assert.Equal("old/key", SessionRow(unknown).Key);
        Assert.Equal("old/key", SessionRow(throwing).Key);
        Assert.Equal("old/key", SessionRow(newline).Key);
        Assert.Equal(before, Contents(unknown).Concat(Contents(throwing)).Concat(Contents(newline)).ToList());
    }

    [Fact]
    public void NewKeyOrCwdUnderForgottenProject_LeftAndCounted()
    {
        Forgotten("new/key", null);
        Forgotten("gone/proj", Roots("/f/proj"));
        var byKey = AddSession("s1", "old/key", "/x/a");
        AddChunks(byKey, "old/key", "User: a");
        var byCwd = AddSession("s2", "old/two", "/f/proj/sub");
        AddChunks(byCwd, "old/two", "User: b");

        var result = Store.Reproject(
            (cwd, _) => cwd == "/x/a"
                ? new ProjectIdentity("new/key", "remote", null, cwd)
                : new ProjectIdentity("fresh/key", "remote", null, cwd),
            Adapter);

        Assert.Equal(2, result.Left);
        Assert.Equal(0, result.Moved);
        Assert.Equal(0, result.ChunksReembed);
        Assert.Equal("old/key", SessionRow(byKey).Key);
        Assert.Equal("old/two", SessionRow(byCwd).Key);
        Assert.StartsWith(Header("old/key"), Contents(byKey)[0]);
    }

    [Fact]
    public void UnchangedKeyForgotten_LeftReported()
    {
        Forgotten("owner/repo", null);
        var s = AddSession("s1", "owner/repo", "/x/repo");
        AddChunks(s, "owner/repo", "User: a");

        var result = Store.Reproject((cwd, _) => new ProjectIdentity("owner/repo", "remote", null, cwd), Adapter);

        Assert.Equal(1, result.Sessions);
        Assert.Equal(1, result.Left);
        Assert.Equal(0, result.Moved);
    }

    // ------------------------------------------------------------------
    // Exclusions (step 0)
    // ------------------------------------------------------------------

    [Fact]
    public void Exclusions_RecomputedBeforeMoves()
    {
        Forgotten("owner/my-repo", Roots("/f/my-repo"));
        var s = AddSession("s1", "owner/old", "/elsewhere/clone");
        AddChunks(s, "owner/old", "User: a");

        var result = Store.Reproject((cwd, _) => new ProjectIdentity("owner/myrepo", "remote", cwd, cwd), Adapter);

        Assert.Equal(1, result.ExclusionsAdded);
        Assert.Contains(ForgottenRows(), r => r.Key == "owner/myrepo" && r.Roots == Roots("/f/my-repo") && r.At == At && r.Pruned == 0);
        Assert.Equal(1, result.Left);
        Assert.Equal(0, result.Moved);
        Assert.Equal("owner/old", SessionRow(s).Key);
    }

    [Fact]
    public void Exclusions_NormalisationChange_AddsNewSpelling()
    {
        Forgotten("owner/my-repo", Roots("/f/a", "/f/b"));
        Forgotten("owner/myrepo", Roots("/f/a"));

        var result = Store.Reproject((cwd, _) => new ProjectIdentity("owner/myrepo", "remote", cwd, cwd), Adapter);

        // "/f/a" is already in the new spelling's row; "/f/b" is joined to it. The new spelling's own row adds itself nothing.
        Assert.Equal(1, result.ExclusionsAdded);
        var rows = ForgottenRows();
        Assert.Equal(2, rows.Count);
        Assert.Equal(Roots("/f/a", "/f/b"), rows.Single(r => r.Key == "owner/myrepo").Roots);
        Assert.Equal(Roots("/f/a", "/f/b"), rows.Single(r => r.Key == "owner/my-repo").Roots);

        var again = Store.Reproject((cwd, _) => new ProjectIdentity("owner/myrepo", "remote", cwd, cwd), Adapter);
        Assert.Equal(0, again.ExclusionsAdded);
        Assert.Equal(rows, ForgottenRows());
    }

    [Fact]
    public void Exclusions_DeletedDirectory_AddsNothing()
    {
        var root = Path.Combine(_root, "deleted", "app");
        Forgotten("acme/app", Roots(root));
        var before = ForgottenRows();

        var result = Real();

        Assert.Equal(0, result.ExclusionsAdded);
        Assert.Equal(before, ForgottenRows());
    }

    [Fact]
    public void Exclusions_DifferentRepositoryInForgottenDirectory_AddsNothing()
    {
        var reused = MakeRepo(Path.Combine("work", "app"), "git@host:other/thing.git");
        Forgotten("owner/app", Roots(reused));
        var clone = MakeRepo(Path.Combine("elsewhere", "thing"), "git@host:other/thing.git");
        var s = AddSession("s1", "other/thing", clone, root: clone);
        AddChunks(s, "other/thing", "User: a");
        var before = ForgottenRows();
        var contents = Contents(s);

        var result = Real();

        Assert.Equal(0, result.ExclusionsAdded);
        Assert.Equal(before, ForgottenRows());
        Assert.Equal(0, result.Left);
        Assert.Equal(0, result.Moved);
        Assert.Equal(("other/thing", "remote", (string?)clone), SessionRow(s));
        Assert.Equal(contents, Contents(s));
    }

    [Fact]
    public void Exclusions_PathKeyRow_RepositoryClonedIntoItsDirectory_AddsNothing()
    {
        var dir = Path.Combine(_root, "myrepo");
        Forgotten("myrepo", Roots(dir));
        MakeRepo("myrepo", "git@host:acme/myrepo.git");
        var clone = MakeRepo(Path.Combine("other", "place"), "git@host:acme/myrepo.git");
        var s = AddSession("s1", "acme/myrepo", clone, root: clone);
        AddChunks(s, "acme/myrepo", "User: a");
        var before = ForgottenRows();

        var result = Real();

        Assert.Equal(0, result.ExclusionsAdded);
        Assert.Equal(before, ForgottenRows());
        Assert.Equal(0, result.Left);
        Assert.Equal(0, result.Moved);
        Assert.Equal("acme/myrepo", SessionRow(s).Key);
        Assert.Equal(1, _db.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void Exclusions_UnrelatedProjectSameFolderName_StillArchived()
    {
        Forgotten("owner/app", Roots(Path.Combine(_root, "gone", "app")));
        var other = MakeRepo(Path.Combine("mine", "app"), "git@host:other/app.git");
        var s = AddSession("s1", "other/app", other, root: other);
        AddChunks(s, "other/app", "User: a");

        var result = Real();

        Assert.Equal(0, result.ExclusionsAdded);
        Assert.Equal(0, result.Left);
        Assert.Equal(0, result.Moved);
        Assert.Equal("other/app", SessionRow(s).Key);
    }

    [Fact]
    public void Exclusions_EmptyRootsRow_Untouched()
    {
        Forgotten("owner/a", null);
        Forgotten("owner/b", "[]");
        var before = ForgottenRows();
        var calls = 0;

        var result = Store.Reproject((cwd, _) => { calls++; return new ProjectIdentity("owner/x", "remote", cwd, cwd); }, Adapter);

        Assert.Equal(0, calls);
        Assert.Equal(0, result.ExclusionsAdded);
        Assert.Equal(before, ForgottenRows());
    }

    [Fact]
    public void Exclusions_NeverRemoved()
    {
        Forgotten("owner/a", Roots("/f/one", "/f/two"));
        Forgotten("owner/b", Roots("/f/three"));
        var before = ForgottenRows();

        var result = Store.Reproject(
            (cwd, _) => cwd == "/f/one"
                ? new ProjectIdentity("one", "path", null, cwd)
                : cwd == "/f/two" ? throw new IOException("unreadable")
                : new ProjectIdentity("owner/b", "remote", cwd, cwd),
            Adapter);

        Assert.Equal(0, result.ExclusionsAdded);
        Assert.Equal(before, ForgottenRows());
    }

    [Fact]
    public void BlockedCheckpoint_Warning()
    {
        var s = AddSession("s1", "old/key", "/x/app");
        AddChunks(s, "old/key", "User: a");
        using var reader = _db.Connect();
        using var tx = reader.BeginTransaction(deferred: true);
        using (var cmd = reader.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT count(*) FROM tx_chunk";
            cmd.ExecuteScalar(); // a read snapshot that blocks the truncating checkpoint
        }

        var result = Store.Reproject((cwd, _) => new ProjectIdentity("new/key", "remote", null, cwd), Adapter);

        Assert.Equal(1, result.Moved);
        Assert.False(result.WalTruncated);
        Assert.Contains("write-ahead log", result.Warning);
        tx.Rollback();
    }

    [Fact]
    public void ForgottenProject_KeyRuleChange_BackfillAndReproject_ReingestNothing()
    {
        using var h = new IngestHarness();
        var repoA = Path.Combine(h.Home.Root, "work", "a");
        WriteRepo(repoA, "git@host:owner/my-repo.git");
        h.Home.Place("decision", repoA, "first");
        Backfill(h);
        Assert.Equal("owner/my-repo", h.Db.Text("SELECT project_key FROM tx_session"));
        h.Db.Store.ForgetProject("owner/my-repo");
        Assert.Equal(0, h.Db.Scalar("SELECT count(*) FROM tx_session"));

        // The key rule now spells the repository differently (here: its origin URL changed on disk), and a clone in
        // another directory that the forget never saw has a session.
        WriteRepo(repoA, "git@host:owner/myrepo.git");
        var repoB = Path.Combine(h.Home.Root, "work", "b");
        WriteRepo(repoB, "git@host:owner/myrepo.git");
        h.Home.Place("decision", repoB, "second");

        var result = h.Db.Store.Reproject(new ProjectResolver(), _ => h.Adapter());
        Assert.Equal(1, result.ExclusionsAdded);

        Backfill(h);
        Assert.Equal(0, h.Db.Scalar("SELECT count(*) FROM tx_session"));
        Assert.Equal(0, h.Db.Scalar("SELECT count(*) FROM tx_chunk"));
    }

    private static void Backfill(IngestHarness h) =>
        new TranscriptBackfill(h.Db.Store, h.Adapter(), new ProjectResolver(), h.UserHome).Run(CancellationToken.None);

    private static void WriteRepo(string repo, string remoteUrl)
    {
        var git = Path.Combine(repo, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "config"),
            $"[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = {remoteUrl}\n");
    }
}
