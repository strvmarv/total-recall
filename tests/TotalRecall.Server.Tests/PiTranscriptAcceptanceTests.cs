// The pi acceptance tests (sub-spec 2026-11-27, section 7 tests 4, 5, 7 and the acceptance table) on the real path: pi
// session files generated with PiFixtureHome are backfilled, grow, and the transcript tools are called through the
// registry of a server composition built with ServerComposition.OpenLocalForCatalog. As in TranscriptSyncAcceptanceTests
// the sync's seams are REAL ones (this file is exempt from TranscriptToolHermeticGuardTests on purpose): a pi marker
// <dataDir>/live/pi-<pid>.json is written by hand in the shape pi/liveMarker.js writes, the engine's ancestors are a fake
// engine -> shim -> host chain, and the adapters are a Claude Code adapter over an empty fixture home and a pi adapter
// over the pi fixture home. HOME, USERPROFILE, CLAUDE_CONFIG_DIR and the PI_* variables point into the test's temporary
// tree, so the session_start pass (which builds its adapters from the environment) reads the same fixture homes and
// never the developer's real ones. The process start check is skipped (ProcessStart: _ => null).

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using SqliteOpener = TotalRecall.Infrastructure.Storage.SqliteConnection;

[Collection("process-environment-console")]
public sealed class PiTranscriptAcceptanceTests : IDisposable
{
    private const string Pi = PiAdapter.HostName;

    // Fake pids: the engine's ancestors are engine -> shim -> host.
    private const int ShimA = 1_999_999_801;
    private const int HostA = 1_999_999_811;
    private const int ShimB = 1_999_999_802;
    private const int NoMarkerPid = 1_999_999_833;

    /// <summary>A remote provider the composition can build (no call at construction) and no allow_remote_embedding.</summary>
    private const string OpenAiEmbedding =
        "[embedding]\nprovider = \"openai\"\nendpoint = \"http://127.0.0.1:1\"\napi_key = \"x\"\n";

    private readonly Dictionary<string, string?> _saved = new();
    private readonly List<IDisposable> _compositions = new();
    private readonly ClaudeFixtureHome _claude = new();
    private readonly PiFixtureHome _pi = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-pi-accept-" + Guid.NewGuid().ToString("N"));
    private bool _flat;

    private string DataDir => Path.Combine(_dir, "data");
    private string Db => Path.Combine(DataDir, "total-recall.db");
    private string UserHome => Path.Combine(_dir, "userhome");
    private string Outside => Path.Combine(_dir, "outside-any-repo");
    private TranscriptLocation MainLocation => new(Db, IsMainDatabase: true);
    private string Alpha => Path.Combine(_dir, "work", "alpha");
    private string Beta => Path.Combine(_dir, "work", "beta");

    public void Dispose()
    {
        foreach (var c in _compositions) c.Dispose();
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        _pi.Dispose();
        _claude.Dispose();
    }

    // ---- setup -----------------------------------------------------------------------------------------------------

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    /// <summary>
    /// The archive on in the main database; HOME and USERPROFILE an empty folder, Claude Code's directory the (empty)
    /// Claude fixture home, pi's the pi fixture home: nested (<c>PI_CODING_AGENT_DIR</c>, no session directory) or, with
    /// <paramref name="flat"/>, the flat <c>PI_CODING_AGENT_SESSION_DIR</c>. No inherited host. <paramref name="keepAutomated"/>
    /// writes <c>automated = "keep"</c> (else the default, "skip").
    /// </summary>
    private void Setup(bool flat = false, bool keepAutomated = false)
    {
        _flat = flat;
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(UserHome);
        Directory.CreateDirectory(Outside);
        File.WriteAllText(Path.Combine(_dir, ".git"), ""); // alpha, beta and outside: no repository, even when TMPDIR is inside one
        Directory.CreateDirectory(Alpha);
        Directory.CreateDirectory(Beta);
        Set("TOTAL_RECALL_HOME", DataDir);
        Set("TOTAL_RECALL_DB_PATH", null);
        Set("HOME", UserHome);
        Set("USERPROFILE", UserHome);
        Set("CLAUDE_CONFIG_DIR", _claude.Root);
        Set("PI_CODING_AGENT_DIR", _pi.Root);
        Set("PI_CODING_AGENT_SESSION_DIR", flat ? _pi.FlatDir : null);
        Set("TOTAL_RECALL_HOST", null);
        Set("XDG_CONFIG_HOME", Path.Combine(_dir, "xdg-config"));
        Set("XDG_DATA_HOME", Path.Combine(_dir, "xdg-data"));
        Set("HERMES_HOME", Path.Combine(_dir, "hermes"));
        File.WriteAllText(Path.Combine(DataDir, "config.toml"), "[transcripts]\nenabled = true\n" + (keepAutomated ? "automated = \"keep\"\n" : "") + OpenAiEmbedding);
        new TranscriptSentinel(DataDir).Write();
        var open = TranscriptStore.Open(MainLocation, create: true, UserHome);
        Assert.Equal(TranscriptOpenStatus.Opened, open.Status);
        open.Store!.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private PiAdapter PiSessions() => _flat ? new PiAdapter(_pi.FlatDir, 1) : new PiAdapter(_pi.SessionsDir, 2);

    private PlacedSession Place(string fixture, string cwd, string? id = null, string? parentPath = null) =>
        _pi.Place(fixture, cwd, id, parentPath, _flat);

    /// <summary>The sync's seams: the fake ancestors, both hosts' adapters, no process start check, the given host and working directory.</summary>
    private TranscriptSyncOptions Sync(int[] chain, Func<string?>? host = null, string? workingDirectory = null) =>
        new(Ancestors: () => chain,
            ProcessStart: _ => null,
            Adapters: () => new ITranscriptAdapter[] { new ClaudeCodeAdapter(_claude.ProjectsDir), PiSessions() },
            Host: host,
            WorkingDirectory: () => workingDirectory ?? Outside);

    private ServerCompositionHandles Compose(TranscriptSyncOptions sync)
    {
        var handles = ServerComposition.OpenLocalForCatalog(Db, new ArchivePassOptions(MinInterval: TimeSpan.Zero, Sync: sync));
        _compositions.Add(handles);
        return handles;
    }

    /// <summary>Backfills every placed pi session into the main database (ingest only).</summary>
    private BackfillSummary Backfill()
    {
        var open = TranscriptStore.Open(MainLocation, create: true, UserHome);
        Assert.Equal(TranscriptOpenStatus.Opened, open.Status);
        BackfillSummary summary;
        using (var store = open.Store!)
            summary = new TranscriptBackfill(store, PiSessions(), resolver: null, userHome: UserHome).Run(CancellationToken.None);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(0, summary.Retry);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return summary;
    }

    private void WithStore(Action<ITranscriptStore> act)
    {
        var open = TranscriptStore.Open(MainLocation, create: false, UserHome);
        Assert.Equal(TranscriptOpenStatus.Opened, open.Status);
        using var store = open.Store!;
        act(store);
    }

    /// <summary>
    /// Writes <c>&lt;data&gt;/live/pi-&lt;pid&gt;.json</c> in the shape pi/liveMarker.js writes, naming <paramref name="s"/>
    /// unless a field is overridden.
    /// </summary>
    private string Marker(PlacedSession s, int pid, string? path = null, string? id = null, string host = Pi)
    {
        var live = Path.Combine(DataDir, "live");
        Directory.CreateDirectory(live);
        var marker = new JsonObject
        {
            ["v"] = 1,
            ["host"] = host,
            ["host_pid"] = pid,
            ["session_id"] = id ?? s.Id,
            ["transcript_path"] = path ?? s.Path,
            ["cwd"] = s.Cwd,
            ["at"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        };
        var file = Path.Combine(live, Pi + "-" + pid.ToString(CultureInfo.InvariantCulture) + ".json");
        File.WriteAllText(file, marker.ToJsonString());
        return file;
    }

    /// <summary>A directory that the project rule reads as a repository with an <c>origin</c> remote.</summary>
    private static void SetRemote(string repo, string remoteUrl)
    {
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, ".git", "config"),
            $"[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = {remoteUrl}\n");
    }

    private long Scalar(string sql, params (string Name, object Value)[] args)
    {
        using var conn = SqliteOpener.Open(Db, pooling: false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private long ChunksWith(string word) => Scalar("SELECT count(*) FROM tx_chunk WHERE content LIKE $p", ("$p", "%" + word + "%"));

    private long SessionRows(string id) =>
        Scalar("SELECT count(*) FROM tx_session WHERE host = 'pi' AND host_session_id = $h", ("$h", id));

    private static string Key(PlacedSession s) => Pi + ":" + s.Id;

    // ---- calls -----------------------------------------------------------------------------------------------------

    private static async Task<JsonElement> Call(ServerCompositionHandles h, string tool, string? args)
    {
        Assert.True(h.Registry.TryGet(tool, out var handler), tool);
        using var doc = args is null ? null : JsonDocument.Parse(args);
        var r = await handler!.ExecuteAsync(doc?.RootElement.Clone(), CancellationToken.None);
        var content = Assert.Single(r.Content);
        Assert.True(r.IsError != true, $"{tool} {args} answered an error: {content.Text}");
        return JsonDocument.Parse(content.Text).RootElement.Clone();
    }

    private static string SearchArgs(string query, string? scope = null, bool includeAutomated = false)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("query", query);
            if (scope is not null) w.WriteString("scope", scope);
            if (includeAutomated) w.WriteBoolean("include_automated", true);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static Task<JsonElement> Search(ServerCompositionHandles h, string query, string? scope = null, bool includeAutomated = false) =>
        Call(h, "transcript_search", SearchArgs(query, scope, includeAutomated));

    private static JsonElement[] Hits(JsonElement r) => r.GetProperty("results").EnumerateArray().ToArray();
    private static string[] HitSessions(JsonElement r) => Hits(r).Select(x => x.GetProperty("session").GetString()!).ToArray();
    private static bool Finds(JsonElement r, string word) =>
        Hits(r).Any(x => x.GetProperty("text").GetString()!.Contains(word, StringComparison.Ordinal));
    private static string? Opt(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void AssertMarker(JsonElement r, PlacedSession s)
    {
        Assert.Equal("marker", r.GetProperty("currentSession").GetString());
        Assert.Equal(Key(s), Opt(r, "currentSessionRef"));
    }

    // ---- 1: text added to a running pi session, both layouts -------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppendedText_RunningPiSession_FoundBySearch_NoPass(bool flat)
    {
        Setup(flat);
        var s = Place("compaction", Alpha);
        Assert.Equal(1, Backfill().New); // the last pass
        _pi.AppendExchange(s, "zqpbefore1 what about the queue depth?", "zqpbefore2 the queue depth is fine.", 2000);
        _pi.AppendCompaction(s, "Kept: the queue depth alarm fires at five thousand. zqplatesummary", 2010);
        _pi.AppendExchange(s, "zqpafter1 now add the alarm.", "zqpafter2 the alarm is added.", 2020);
        Marker(s, HostA);
        foreach (var word in new[] { "zqpbefore1", "zqplatesummary", "zqpafter1" })
            Assert.Equal(0, ChunksWith(word)); // not archived by anything yet

        var h = Compose(Sync(new[] { ShimA, HostA }, host: () => Pi));

        foreach (var (word, chunkType) in new[]
                 {
                     ("zqpafter1", "dialogue"), ("zqpafter2", "dialogue"), ("zqplatesummary", "compaction-summary"),
                     ("zqpbefore1", "dialogue"), ("zqpratelimit", "dialogue"),
                 })
        {
            var r = await Search(h, word);
            AssertMarker(r, s);
            Assert.Null(Opt(r, "syncNote"));
            Assert.Equal("project", r.GetProperty("scope").GetString());
            Assert.Equal("defaulted to the current project (alpha)", Opt(r, "scopeNote"));
            var hit = Hits(r).FirstOrDefault(x => x.GetProperty("text").GetString()!.Contains(word, StringComparison.Ordinal));
            Assert.True(hit.ValueKind == JsonValueKind.Object, $"{word} was not found: {r}");
            Assert.Equal(Key(s), hit.GetProperty("session").GetString());
            Assert.Equal(chunkType, hit.GetProperty("chunkType").GetString());
        }

        // No pass ran, and the archive holds each new text once, under the one session.
        Assert.Null(h.ArchivePass!.Last);
        Assert.Equal(1, ChunksWith("zqpafter1"));
        Assert.Equal(1, ChunksWith("zqplatesummary"));
        Assert.Equal(1, SessionRows(s.Id));
    }

    // ---- 2: a user session and its child in one pi process -----------------------------------------------------------

    [Fact]
    public async Task UserAndChild_OnePid_BothResolveToTheUsersSession()
    {
        Setup();
        var user = Place("fork-parent", Alpha);
        var child = Place("child", Alpha, parentPath: user.Path);
        Assert.Equal(2, Backfill().New);
        _pi.AppendExchange(user, "zqpusertail what about the contrast ratio?", "The contrast ratio passes.", 2000);
        _pi.AppendExchange(child, "zqpchildtail and the second list?", "The second list is clear.", 2010);
        _pi.SetMtime(user, DateTimeOffset.UtcNow.AddMinutes(-2));
        _pi.SetMtime(child, DateTimeOffset.UtcNow); // the newest file: a guess would pick the child
        Marker(user, HostA); // one marker for the shared pid, written by the user's extension instance only
        Assert.Single(Directory.GetFiles(Path.Combine(DataDir, "live"), "pi-*.json"));

        // The user's engine and the child's engine (separate MCP processes under the same pi process) see one chain.
        var asUser = Compose(Sync(new[] { ShimA, HostA }, host: () => Pi));
        var asChild = Compose(Sync(new[] { ShimB, HostA }, host: () => Pi));

        foreach (var h in new[] { asUser, asChild })
        {
            var r = await Search(h, "zqpusertail", scope: "session");
            AssertMarker(r, user);
            Assert.True(Finds(r, "zqpusertail"), r.ToString());
            Assert.All(HitSessions(r), x => Assert.Equal(Key(user), x));
        }

        // The child's tail was not synced by either: only the marker's session is.
        Assert.Equal(0, ChunksWith("zqpchildtail"));
        Assert.Equal(1, ChunksWith("zqpusertail"));
    }

    // ---- 3: markers the finder refuses ---------------------------------------------------------------------------------

    [Fact]
    public async Task PiMarker_RefusedPaths()
    {
        Setup();
        var s = Place("compaction", Alpha);
        Assert.Equal(1, Backfill().New);
        var projectDir = Path.GetDirectoryName(s.Path)!;

        // The control: the same marker with nothing changed is accepted.
        Marker(s, HostA);
        AssertMarker(await Search(Compose(Sync(new[] { ShimA, HostA }, host: () => Pi)), "zqpratelimit"), s);

        var cases = new List<(string What, Action Write)>
        {
            ("a path outside the root", () =>
            {
                var outsideDir = Path.Combine(_dir, "elsewhere", PiFixtureHome.EncodeDir(Alpha));
                Directory.CreateDirectory(outsideDir);
                var copy = Path.Combine(outsideDir, Path.GetFileName(s.Path));
                File.Copy(s.Path, copy, overwrite: true);
                Marker(s, HostA, path: copy);
            }),
            ("a name that is not <timestamp>_<id>.jsonl", () =>
            {
                var copy = Path.Combine(projectDir, s.Id + ".jsonl");
                File.Copy(s.Path, copy, overwrite: true);
                Marker(s, HostA, path: copy);
            }),
            ("host claude-code in a pi marker", () => Marker(s, HostA, host: ClaudeCodeAdapter.HostName)),
        };
        if (!OperatingSystem.IsWindows()) // a symbolic link needs a privilege on Windows
        {
            cases.Add(("a link", () =>
            {
                var otherId = Guid.NewGuid().ToString();
                var link = Path.Combine(projectDir, PiFixtureHome.FileName(_pi.BaseTime.AddSeconds(PiFixtureHome.HeaderSeconds), otherId));
                File.CreateSymbolicLink(link, s.Path);
                Marker(s, HostA, path: link, id: otherId);
            }));
        }

        foreach (var (what, write) in cases)
        {
            write();
            var r = await Search(Compose(Sync(new[] { ShimA, HostA }, host: () => Pi)), "zqpratelimit");
            var kind = r.GetProperty("currentSession").GetString();
            Assert.True(kind is "guessed" or "none", $"{what}: the marker was accepted ({kind}): {r}");
        }
    }

    // ---- 4: forgotten pi sessions and projects stay out of the pass and the sync ----------------------------------------

    [Fact]
    public async Task ForgottenPiSessionAndProject_StayOut_ThroughThePassAndTheSync()
    {
        Setup();
        var repo = Path.Combine(_dir, "repos", "proj");
        SetRemote(repo, "https://github.com/Owner/Repo.git");
        var sub = Path.Combine(repo, "sub");
        Directory.CreateDirectory(sub);
        var gone = Place("compaction", Alpha);
        var proj = Place("error", sub);
        var keep = Place("branch", Beta);
        Assert.Equal(3, Backfill().New);
        Assert.Equal(1, Scalar("SELECT count(*) FROM tx_session WHERE host = 'pi' AND host_session_id = $h AND project_key = 'owner/repo'",
            ("$h", proj.Id)));

        WithStore(store =>
        {
            Assert.Equal(1, store.ForgetSession(Pi, gone.Id).Sessions);
            Assert.Equal(1, store.ForgetProject("owner/repo").Sessions);
        });
        _pi.AppendExchange(gone, "zqpgonetail more", "Gone tail answer.", 2000);
        _pi.AppendExchange(proj, "zqpprojtail more", "Project tail answer.", 2000);
        _pi.AppendExchange(keep, "zqpkeeppass more", "Keep answer, for the pass.", 2000);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var h = Compose(Sync(new[] { ShimA, HostA }, host: () => Pi));

        // The session_start pass reads pi's directory from the environment: it brings in the kept session's tail only.
        await Call(h, "session_start", "{\"host\":\"pi\"}");
        await h.ArchivePass!.WaitIdleAsync().WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(ArchivePass.OutcomeDone, h.ArchivePass.Last?.Outcome);
        Assert.Equal(1, ChunksWith("zqpkeeppass")); // the control: the pass read the pi sessions
        foreach (var word in new[] { "zqpratelimit", "zqpgonetail", "zqpauditcheck", "zqpprojtail" })
            Assert.Equal(0, ChunksWith(word));
        Assert.Equal(0, SessionRows(gone.Id));
        Assert.Equal(0, SessionRows(proj.Id));

        // The sync of a forgotten current session stores nothing either.
        foreach (var (current, words) in new[]
                 {
                     (gone, new[] { "zqpratelimit", "zqpgonetail" }),
                     (proj, new[] { "zqpauditcheck", "zqpprojtail" }),
                 })
        {
            Marker(current, HostA);
            foreach (var word in words)
            {
                var r = await Search(h, word, scope: "all");
                AssertMarker(r, current);
                Assert.Null(Opt(r, "syncNote")); // an excluded session is a complete sync
                Assert.Empty(Hits(r));
                Assert.Equal(0, ChunksWith(word));
            }
        }
        Assert.Equal(0, SessionRows(gone.Id));
        Assert.Equal(0, SessionRows(proj.Id));

        // The control: the kept session is synced through the same composition.
        _pi.AppendExchange(keep, "zqpkeepsync more", "Keep answer, for the sync.", 2010);
        Marker(keep, HostA);
        var kept = await Search(h, "zqpkeepsync", scope: "all");
        AssertMarker(kept, keep);
        Assert.True(Finds(kept, "zqpkeepsync"), kept.ToString());
    }

    // ---- 5: a subagent child is automated and hidden unless asked for ---------------------------------------------------

    [Fact]
    public async Task ChildAutomated_HiddenUnlessIncludeAutomated()
    {
        Setup(keepAutomated: true);   // the child is stored only under keep
        var user = Place("fork-parent", Alpha);
        Assert.Equal(1, Backfill().New);
        _pi.SetMtime(user, DateTimeOffset.UtcNow.AddHours(-2));

        // The child is not backfilled: with no marker the sync guesses it (the newest file) and ingests it.
        var child = Place("child", Alpha, parentPath: user.Path);
        var h = Compose(Sync(new[] { NoMarkerPid }, host: () => Pi));

        var hidden = await Search(h, "zqpchildtask", scope: "all");
        Assert.Equal("guessed", hidden.GetProperty("currentSession").GetString());
        Assert.Equal(Key(child), Opt(hidden, "currentSessionRef"));
        Assert.Empty(Hits(hidden));
        Assert.True(ChunksWith("zqpchildtask") > 0, "the guessed child was not ingested");
        Assert.Equal(1, Scalar("SELECT count(*) FROM tx_session WHERE host = 'pi' AND host_session_id = $h AND kind = 'automated'",
            ("$h", child.Id)));

        var shown = await Search(h, "zqpchildtask", scope: "all", includeAutomated: true);
        var hit = Assert.Single(Hits(shown), x => x.GetProperty("session").GetString() == Key(child));
        Assert.Equal("automated", hit.GetProperty("kind").GetString());

        var sessions = await Call(h, "transcript_sessions", "{}");
        Assert.DoesNotContain(Key(child),
            sessions.GetProperty("sessions").EnumerateArray().Select(x => x.GetProperty("session").GetString()));
        var all = await Call(h, "transcript_sessions", "{\"include_automated\":true}");
        Assert.Contains(Key(child), all.GetProperty("sessions").EnumerateArray().Select(x => x.GetProperty("session").GetString()));
    }

    [Fact]
    public async Task ChildAutomated_DefaultSettings_NotStored_NotFoundEvenWithFlag()
    {
        Setup();   // automated = "skip" by default
        var user = Place("fork-parent", Alpha);
        Assert.Equal(1, Backfill().New);
        _pi.SetMtime(user, DateTimeOffset.UtcNow.AddHours(-2));

        var child = Place("child", Alpha, parentPath: user.Path);
        var h = Compose(Sync(new[] { NoMarkerPid }, host: () => Pi));

        var shown = await Search(h, "zqpchildtask", scope: "all", includeAutomated: true);
        Assert.Equal("guessed", shown.GetProperty("currentSession").GetString());
        Assert.Equal(Key(child), Opt(shown, "currentSessionRef"));
        Assert.Empty(Hits(shown));
        Assert.Equal(0, ChunksWith("zqpchildtask"));
        Assert.Equal(0, Scalar("SELECT count(*) FROM tx_session WHERE host = 'pi' AND host_session_id = $h", ("$h", child.Id)));
        Assert.Equal(1, Scalar("SELECT count(*) FROM tx_skipped WHERE host = 'pi' AND host_session_id = $h", ("$h", child.Id)));
    }

    // ---- 6: no marker, host pi: the working directory's project -------------------------------------------------------

    [Fact]
    public async Task NoMarker_HostPi_DefaultsToTheWorkingDirectoryProject_ThroughTheRegistry()
    {
        Setup();
        var repo = Path.Combine(_dir, "repos", "proj");
        SetRemote(repo, "https://github.com/O/R.git");
        var sessionDir = Path.Combine(repo, "src");
        var engineDir = Path.Combine(repo, "docs", "deeper");
        Directory.CreateDirectory(sessionDir);
        Directory.CreateDirectory(engineDir);
        var inRepo = Place("compaction", sessionDir);
        var other = Place("branch", Beta);
        _pi.AppendExchange(inRepo, "zqpshared in the repository", "Repository answer.", 2000);
        _pi.AppendExchange(other, "zqpshared elsewhere", "Elsewhere answer.", 2000);
        Assert.Equal(2, Backfill().New);
        foreach (var s in new[] { inRepo, other }) _pi.SetMtime(s, DateTimeOffset.UtcNow.AddHours(-2)); // nothing to guess

        // The host comes from session_start, as the shim passes pi's client name.
        var h = Compose(Sync(new[] { NoMarkerPid }, workingDirectory: engineDir));
        var before = await Search(h, "zqpshared");
        Assert.Equal("all", before.GetProperty("scope").GetString()); // the host is not known yet

        await Call(h, "session_start", "{\"host\":\"pi\"}");
        await h.ArchivePass!.WaitIdleAsync().WaitAsync(TimeSpan.FromMinutes(2));

        var r = await Search(h, "zqpshared");
        Assert.Equal("none", r.GetProperty("currentSession").GetString());
        Assert.Equal("project", r.GetProperty("scope").GetString());
        Assert.Equal("defaulted to the current project (o/r)", Opt(r, "scopeNote"));
        Assert.NotEmpty(Hits(r));
        Assert.All(HitSessions(r), x => Assert.Equal(Key(inRepo), x));

        // An explicit scope wins.
        var all = await Search(h, "zqpshared", scope: "all");
        Assert.Equal("all", all.GetProperty("scope").GetString());
        Assert.Contains(Key(other), HitSessions(all));

        // Outside any repository: every project.
        var outside = Compose(Sync(new[] { NoMarkerPid }, workingDirectory: Outside));
        await Call(outside, "session_start", "{\"host\":\"pi\"}");
        await outside.ArchivePass!.WaitIdleAsync().WaitAsync(TimeSpan.FromMinutes(2));
        var everywhere = await Search(outside, "zqpshared");
        Assert.Equal("all", everywhere.GetProperty("scope").GetString());
        Assert.Contains(Key(inRepo), HitSessions(everywhere));
        Assert.Contains(Key(other), HitSessions(everywhere));
    }
}
