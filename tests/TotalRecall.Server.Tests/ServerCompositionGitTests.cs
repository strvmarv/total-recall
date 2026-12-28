// Milestone 1a-2 — the `git` storage mode: opens as the local store with no git command and no network, and falls
// back with `sqlite (git failed)` when a sync cannot work.

namespace TotalRecall.Server.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

[CollectionDefinition("process-environment-console", DisableParallelization = true)]
public sealed class ProcessEnvironmentConsoleCollection;

[Collection("process-environment-console")]
public sealed class ServerCompositionGitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-open-git-" + Guid.NewGuid().ToString("N"));
    private readonly string? _prevHome = Environment.GetEnvironmentVariable("TOTAL_RECALL_HOME");
    private readonly System.Collections.Generic.Dictionary<string, string?> _prevHostDirs = new();
    private readonly TextWriter _prevErr = Console.Error;
    private readonly StringWriter _err = new();
    private readonly string _gitDir;

    public ServerCompositionGitTests()
    {
        Directory.CreateDirectory(_root);
        // OpenSqlite creates the data directory even when a database path is given: keep it out of the real home.
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", Path.Combine(_root, "home"));
        // session_start imports from the host tools' directories: keep them out of the real home.
        var userHome = Path.Combine(_root, "user");
        Directory.CreateDirectory(userHome);
        foreach (var name in new[]
        {
            "HOME", "USERPROFILE", "APPDATA", "CLAUDE_CONFIG_DIR", "PI_CODING_AGENT_DIR", "PI_CODING_AGENT_SESSION_DIR",
            "XDG_CONFIG_HOME", "XDG_DATA_HOME", "HERMES_HOME",
        })
        {
            _prevHostDirs[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, userHome);
        }
        Console.SetError(_err);
        _gitDir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(_gitDir);
        File.WriteAllText(Path.Combine(_gitDir, OperatingSystem.IsWindows() ? "git.exe" : "git"), "");
    }

    public void Dispose()
    {
        Console.SetError(_prevErr);
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", _prevHome);
        foreach (var (name, value) in _prevHostDirs) Environment.SetEnvironmentVariable(name, value);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Db(string name) => Path.Combine(_root, name + ".db");

    private Core.Config.TotalRecallConfig Config(string toml)
    {
        var path = Path.Combine(_root, "config-" + Guid.NewGuid().ToString("N") + ".toml");
        File.WriteAllText(path, toml);
        return new ConfigLoader().LoadEffectiveConfig(path);
    }

    private ServerCompositionHandles Open(string toml, string? pathVariable = null, string? dbPath = null) =>
        ServerComposition.OpenConfigured(Config(toml), dbPath ?? Db(Guid.NewGuid().ToString("N")), "assistant", pathVariable ?? _gitDir);

    private static JsonElement CallStatus(ServerCompositionHandles handles)
    {
        Assert.True(handles.Registry.TryGet("status", out var handler));
        var result = handler!.ExecuteAsync(null, CancellationToken.None).GetAwaiter().GetResult();
        Assert.False(result.IsError ?? false);
        return JsonDocument.Parse(result.Content[0].Text).RootElement.Clone();
    }

    private static void Exec(Microsoft.Data.Sqlite.SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private const string GitMode = "[storage]\nmode = \"git\"\n";
    private const string Remote = GitMode + "[git_sync]\nremote = \"git@github.com:o/r.git\"\n";

    [Fact]
    public void GitMode_BuildsTheTimer_WithoutRunningIt()
    {
        using var handles = Open(Remote);

        Assert.Equal("git", handles.StorageMode);
        Assert.IsType<GitSyncScheduler>(Follower(handles).Scheduler);
        // nothing ran: no line, and no sync directory (the clone's home) beside the database
        Assert.Equal("", _err.ToString());
        Assert.False(Directory.Exists(Path.Combine(_root, "sync")));

        var w = handles.GitSyncEmbedderFactory!();
        Assert.IsType<NonOwningEmbedder>(w);
        var descriptor = w.Descriptor;
        ((IDisposable)w).Dispose();
        Assert.Equal(descriptor, handles.GitSyncEmbedderFactory!().Descriptor);
        Assert.Equal(descriptor, handles.GitSyncSharedEmbedder!.Descriptor);
    }

    [BgeModelFact]
    public void GitMode_TheRunnersEmbedder_ReachesTheCompositionsInstance()
    {
        BgeModel.Require(); // the composition builds its own embedder: a missing model must still fail under CI
        using var handles = Open(Remote);

        // OpenSqlite builds its embedder from the configuration with no injection seam, so the model-backed IsLoaded
        // flip stands in for a counting fake: only the composition's own instance can flip its own flag.
        var shared = Assert.IsType<OnnxEmbedder>(handles.GitSyncSharedEmbedder);
        Assert.False(shared.IsLoaded);
        var w = handles.GitSyncEmbedderFactory!();
        w.Embed("probe");
        Assert.True(shared.IsLoaded);
        ((IDisposable)w).Dispose();
        Assert.True(shared.IsLoaded);
        Assert.NotEmpty(shared.Embed("probe"));
    }

    private static GitSyncFollower Follower(ServerCompositionHandles handles) => Assert.IsType<GitSyncFollower>(handles.GitSync);

    [Fact]
    public void LocalComposition_HasAFollower_NoScheduler()
    {
        using (var local = Open("[storage]\nmode = \"local\"\n"))
        {
            Assert.Null(Follower(local).Scheduler);
            Assert.Null(local.GitSyncEmbedderFactory);
            Assert.Null(local.GitSyncSharedEmbedder);
        }

        var emptyDir = Path.Combine(_root, "empty");
        Directory.CreateDirectory(emptyDir);
        using (var fallback = Open(Remote, pathVariable: emptyDir))
        {
            Assert.Equal("sqlite (git failed)", fallback.StorageMode);
            Assert.Equal("sqlite (git failed)", Follower(fallback).StorageName);
            Assert.Null(Follower(fallback).Scheduler);
            Assert.Null(fallback.GitSyncEmbedderFactory);
            Assert.Null(fallback.GitSyncSharedEmbedder);
        }

        using (var catalog = ServerComposition.OpenLocalForCatalog(Db("catalog")))
        {
            Assert.Null(Follower(catalog).Scheduler);
            Assert.Null(catalog.GitSyncEmbedderFactory);
            Assert.Null(catalog.GitSyncSharedEmbedder);
        }
    }

    [Fact]
    public void CortexFallback_HasNoFollower()
    {
        using var handles = Open("[storage]\nmode = \"cortex\"\n");

        Assert.Equal("sqlite (cortex failed)", handles.StorageMode);
        Assert.Null(handles.GitSync);
    }

    [Fact]
    public void IntervalZero_BuildsAFollowerWithATimerWhoseStartIsNull()
    {
        using var handles = Open(Remote + "interval_seconds = 0\n");

        Assert.Null(Follower(handles).Scheduler!.Start());
    }

    [Theory]
    [InlineData("")]
    [InlineData("interval_seconds = 0\n")]
    public void GitMode_HasASessionSync(string extra)
    {
        using var handles = Open(Remote + extra);

        Assert.NotNull(Follower(handles).Session);
        Assert.Same(Follower(handles).Scheduler!.Session, Follower(handles).Session);
        Assert.Equal("", _err.ToString());
        Assert.False(Directory.Exists(Path.Combine(_root, "sync")));
    }

    [Fact]
    public async Task GitMode_SessionStartReportsTheSync_OfAMachineThatNeverJoined()
    {
        using var handles = Open(Remote);
        Assert.True(handles.Registry.TryGet("session_start", out var handler));

        var result = await handler!.ExecuteAsync(null, CancellationToken.None);

        Assert.False(result.IsError ?? false);
        var sync = JsonDocument.Parse(result.Content[0].Text).RootElement.GetProperty("sync");
        Assert.Equal("not-joined", sync.GetProperty("state").GetString());
    }

    [Fact]
    public async Task GitMode_SessionEndReportsTheSync_OfAMachineThatNeverJoined()
    {
        using var handles = Open(Remote);
        Assert.True(handles.Registry.TryGet("session_end", out var handler));

        var result = await handler!.ExecuteAsync(null, CancellationToken.None);

        Assert.False(result.IsError ?? false);
        var sync = JsonDocument.Parse(result.Content[0].Text).RootElement.GetProperty("sync");
        Assert.Equal("not-joined", sync.GetProperty("state").GetString());
    }

    [Fact]
    public async Task GitMode_SessionEndDoesNotWait_OnTheKiroHostSessionStartRecorded()
    {
        // session_start imports from the host tools' directories: keep them out of the real home.
        var names = new[]
        {
            "HOME", "USERPROFILE", "CLAUDE_CONFIG_DIR", "PI_CODING_AGENT_DIR", "PI_CODING_AGENT_SESSION_DIR",
            "XDG_CONFIG_HOME", "XDG_DATA_HOME", "HERMES_HOME", "TOTAL_RECALL_HOST",
        };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            var userHome = Path.Combine(_root, "user");
            Directory.CreateDirectory(userHome);
            foreach (var name in names)
                Environment.SetEnvironmentVariable(name, name == "TOTAL_RECALL_HOST" ? null : userHome);

            using var handles = Open(Remote);
            Assert.True(handles.Registry.TryGet("session_start", out var start));
            Assert.True(handles.Registry.TryGet("session_end", out var end));
            using var arguments = JsonDocument.Parse("""{"host":"kiro"}""");
            await start!.ExecuteAsync(arguments.RootElement, CancellationToken.None);

            var result = await end!.ExecuteAsync(null, CancellationToken.None);

            // a waited call on this never-joined machine reports not-joined
            var sync = JsonDocument.Parse(result.Content[0].Text).RootElement.GetProperty("sync");
            Assert.Equal("continuing", sync.GetProperty("state").GetString());
        }
        finally
        {
            foreach (var (name, value) in saved)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Theory]
    [InlineData(Remote, true)]
    [InlineData("[storage]\nmode = \"local\"\n", false)]
    public async Task SyncReviewList_IsActiveOnlyInGitMode(string toml, bool active)
    {
        using var handles = Open(toml);
        Assert.True(handles.Registry.TryGet("sync_review", out var handler));
        using var arguments = JsonDocument.Parse("""{"action":"list"}""");

        var result = await handler!.ExecuteAsync(arguments.RootElement, CancellationToken.None);

        Assert.False(result.IsError ?? false);
        var answer = JsonDocument.Parse(result.Content[0].Text).RootElement;
        Assert.Equal(active, answer.GetProperty("active").GetBoolean());
        if (!active)
            Assert.Contains("storage: sqlite)", answer.GetProperty("notice").GetString());
    }

    [Theory]
    [InlineData(Remote, true)]
    [InlineData("[storage]\nmode = \"local\"\n", false)]
    public async Task MemoryDemote_NotesOtherMachinesOnlyInGitMode(string toml, bool noted)
    {
        using var handles = Open(toml);
        var stored = await Call(handles, "memory_store", """{"content":"demote me"}""");
        var id = JsonDocument.Parse(stored).RootElement.GetProperty("id").GetString();

        var demoted = await Call(handles, "memory_demote", $$"""{"id":"{{id}}"}""");

        Assert.Equal(noted, demoted.Contains("other machines keep their own tier"));
    }

    private static async Task<string> Call(ServerCompositionHandles handles, string tool, string json)
    {
        Assert.True(handles.Registry.TryGet(tool, out var handler));
        using var arguments = JsonDocument.Parse(json);
        var result = await handler!.ExecuteAsync(arguments.RootElement, CancellationToken.None);
        Assert.False(result.IsError ?? false);
        return result.Content[0].Text;
    }

    [Fact]
    public void LocalModeAndTheGitFallback_HaveNoSessionSync()
    {
        using (var local = Open("[storage]\nmode = \"local\"\n"))
            Assert.Null(Follower(local).Session);

        var emptyDir = Path.Combine(_root, "empty");
        Directory.CreateDirectory(emptyDir);
        using var fallback = Open(Remote, pathVariable: emptyDir);
        Assert.Equal("sqlite (git failed)", fallback.StorageMode);
        Assert.Null(Follower(fallback).Session);
    }

    // The follower's delay, driven by hand: each Check lets one look at config.toml run and returns when it is done.
    private sealed class Ticks
    {
        private readonly SemaphoreSlim _waiting = new(0);
        private TaskCompletionSource _tick = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Delay(TimeSpan time, CancellationToken ct)
        {
            // the shutdown wait also comes through here, with no token
            if (!ct.CanBeCanceled)
                return Task.Delay(time, ct);
            var tick = _tick = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Release();
            return tick.Task.WaitAsync(ct);
        }

        public async Task StartedAsync()
        {
            Assert.True(await _waiting.WaitAsync(TimeSpan.FromSeconds(30)), "the follower did not wait");
            _waiting.Release();
        }

        public async Task CheckAsync()
        {
            Assert.True(await _waiting.WaitAsync(TimeSpan.FromSeconds(30)), "the follower did not wait");
            _tick.SetResult();
            await StartedAsync();
        }
    }

    private void WriteUserConfig(string toml)
    {
        Directory.CreateDirectory(ConfigLoader.GetDataDir());
        File.WriteAllText(Path.Combine(ConfigLoader.GetDataDir(), "config.toml"), toml);
    }

    private ServerCompositionHandles OpenFollowing(string toml, Ticks ticks)
    {
        WriteUserConfig(toml);
        return ServerComposition.OpenConfigured(
            new ConfigLoader().LoadEffectiveConfig(), Db(Guid.NewGuid().ToString("N")), "assistant", _gitDir,
            followDelay: ticks.Delay);
    }

    private static string CallSessionStartStorage(ServerCompositionHandles handles)
    {
        Assert.True(handles.Registry.TryGet("session_start", out var handler));
        var result = handler!.ExecuteAsync(null, CancellationToken.None).GetAwaiter().GetResult();
        Assert.False(result.IsError ?? false);
        return JsonDocument.Parse(result.Content[0].Text).RootElement.GetProperty("storage").GetString()!;
    }

    [Fact]
    public async Task RewritingTheSameGitSettings_KeepsTheScheduler()
    {
        var ticks = new Ticks();
        using var handles = OpenFollowing(Remote, ticks);
        var follower = Follower(handles);
        var first = follower.Scheduler;
        Assert.IsType<GitSyncScheduler>(first);
        using var run = follower.Start();
        await ticks.StartedAsync();

        WriteUserConfig(Remote + "# written again\n");
        await ticks.CheckAsync();
        await ticks.CheckAsync();
        Assert.Same(first, follower.Scheduler);

        WriteUserConfig(Remote + "interval_seconds = 600\n");
        await ticks.CheckAsync();
        await ticks.CheckAsync();
        Assert.NotSame(first, follower.Scheduler);
        Assert.IsType<GitSyncScheduler>(follower.Scheduler);
        Assert.Equal("", _err.ToString());
    }

    [Fact]
    public async Task StatusAndSessionStart_FollowAConfigChange()
    {
        // session_start imports from the host tools' directories: keep them out of the real home.
        var names = new[]
        {
            "HOME", "USERPROFILE", "CLAUDE_CONFIG_DIR", "PI_CODING_AGENT_DIR", "PI_CODING_AGENT_SESSION_DIR",
            "XDG_CONFIG_HOME", "XDG_DATA_HOME", "HERMES_HOME",
        };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            var userHome = Path.Combine(_root, "user");
            Directory.CreateDirectory(userHome);
            foreach (var name in names)
                Environment.SetEnvironmentVariable(name, userHome);

            const string local = "[storage]\nmode = \"local\"\n";
            var ticks = new Ticks();
            using var handles = OpenFollowing(local, ticks);
            using var run = Follower(handles).Start();
            await ticks.StartedAsync();
            Assert.Equal("sqlite", CallSessionStartStorage(handles));

            WriteUserConfig(Remote);
            await ticks.CheckAsync();
            await ticks.CheckAsync();
            var status = CallStatus(handles);
            Assert.Equal("git", status.GetProperty("storage").GetString());
            Assert.Equal("git@github.com:o/r.git", status.GetProperty("sync").GetProperty("remote").GetString());
            Assert.Equal("git", CallSessionStartStorage(handles));

            WriteUserConfig(local);
            await ticks.CheckAsync();
            await ticks.CheckAsync();
            status = CallStatus(handles);
            Assert.Equal("sqlite", status.GetProperty("storage").GetString());
            Assert.Equal(JsonValueKind.Null, status.GetProperty("sync").ValueKind);
            Assert.Equal("sqlite", CallSessionStartStorage(handles));
            Assert.Null(Follower(handles).Scheduler);
        }
        finally
        {
            foreach (var (name, value) in saved)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public void AUsableConfiguration_OpensAsTheLocalStoreWithTheLabelGit()
    {
        using var git = Open(GitMode + "[git_sync]\nremote = \"git@github.com:o/r.git\"\n");
        using var local = Open("[storage]\nmode = \"local\"\n");

        Assert.Equal("git", git.StorageMode);
        Assert.Equal(
            local.Registry.ListTools().Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal),
            git.Registry.ListTools().Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal("", _err.ToString());
    }

    [Fact]
    public void ACorrectedSetting_IsWrittenOnceToTheErrorOutput()
    {
        using var git = Open(GitMode + "[git_sync]\nremote = \"git@github.com:o/r.git\"\ninterval_seconds = 5\n");

        Assert.Equal("git", git.StorageMode);
        var lines = _err.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.Contains("interval_seconds", lines[0]);
    }

    [Theory]
    [InlineData("[storage]\nmode = \"git\"\n", "remote")]
    [InlineData("[storage]\nmode = \"git\"\n[git_sync]\nremote = \"ext::sh\"\n", "repository address")]
    [InlineData("[storage]\nmode = \"git\"\n[git_sync]\nremote = \"git@github.com:o/r.git\"\nbranch = \".bad\"\n", "branch")]
    public void AnUnusableConfiguration_FallsBackWithTheReason(string toml, string reasonFragment)
    {
        using var handles = Open(toml);

        Assert.Equal("sqlite (git failed)", handles.StorageMode);
        var text = _err.ToString();
        Assert.Contains("[total-recall] git storage failed, falling back to sqlite:", text);
        Assert.Contains(reasonFragment, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NoGitOnThePath_FallsBack()
    {
        var emptyDir = Path.Combine(_root, "empty");
        Directory.CreateDirectory(emptyDir);

        using var handles = Open(GitMode + "[git_sync]\nremote = \"git@github.com:o/r.git\"\n", pathVariable: emptyDir);

        Assert.Equal("sqlite (git failed)", handles.StorageMode);
        Assert.Contains("git executable", _err.ToString());
    }

    [Fact]
    public void TheMessageForARefusedRemote_CarriesNoPartOfTheAddress()
    {
        using var handles = Open(GitMode + "[git_sync]\nremote = \"ext::https://user:tok3n12345@h/x\"\n");

        Assert.Equal("sqlite (git failed)", handles.StorageMode);
        Assert.DoesNotContain("tok3n12345", _err.ToString());
        Assert.DoesNotContain("user:", _err.ToString());
    }

    [Fact]
    public void ALocalMode_IsUnchanged()
    {
        using var handles = Open("[storage]\nmode = \"local\"\n");

        Assert.Equal("sqlite", handles.StorageMode);
    }

    [Fact]
    public void GitMode_WiresTheSyncBlock_AndTheFallbackDoesNot()
    {
        const string remote = "git@github.com:o/r.git";
        var dbPath = Db("git-status");
        using (var git = Open(GitMode + "[git_sync]\nremote = \"" + remote + "\"\n", dbPath: dbPath))
        {
            // one row of each counted kind, seeded on a second connection to the server's own database
            using (var seed = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + dbPath + ";Pooling=False"))
            {
                seed.Open();
                Exec(seed, "INSERT INTO git_sync_entry (entry_id, state, blocked_reason) VALUES ('b1', 'active', 'secret')");
                Exec(seed, "INSERT INTO git_sync_issue (entry_id, kind, attempts) VALUES ('i1', 'rejected-record', 1)");
                Exec(seed, "INSERT INTO git_sync_issue (entry_id, kind, attempts) VALUES ('i2', 'ineligible-id', 1)");
                Exec(seed, "INSERT INTO git_sync_issue (entry_id, kind, attempts) VALUES ('i3', 'apply-failed', 2)");
                Exec(seed, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ('r1', 'new-pin', 'open', 1)");
                Exec(seed, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ('r2', 'conflict', 'open', 1)");
                Exec(seed, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ('r3', 'held-delete', 'open', 1)");
                Exec(seed, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ('r4', 'held-delete', 'approved', 1)");
            }

            var root = CallStatus(git);
            Assert.Equal("git", root.GetProperty("storage").GetString());
            var sync = root.GetProperty("sync");
            Assert.Equal(JsonValueKind.Object, sync.ValueKind);
            Assert.Equal(remote, sync.GetProperty("remote").GetString());
            Assert.Equal("main", sync.GetProperty("branch").GetString());
            Assert.Equal(JsonValueKind.Null, sync.GetProperty("error").ValueKind);
            // count-only: the seeded blocked_reason text never reaches the status JSON
            Assert.DoesNotContain("secret", root.GetRawText(), StringComparison.OrdinalIgnoreCase);

            // one reader: the MCP counts equal those of the reader on a read-only connection to the same database
            var open = ReadOnlyDatabase.Open(dbPath);
            Assert.Null(open.Unknown);
            Core.SyncReport.Block expected;
            using (var ro = open.Connection!)
                expected = GitSyncStatusReader.Read(ro, new SyncStatusSource(remote, "main", null));
            Assert.Null(expected.Unreadable);
            var pairs = new (string Name, int Value)[]
            {
                ("blocked", expected.Blocked), ("rejected", expected.Rejected), ("ineligible", expected.Ineligible),
                ("applyFailed", expected.ApplyFailed), ("applyFailedMaxAttempts", expected.ApplyFailedMaxAttempts),
                ("pinsAwaitingReview", expected.PinsAwaitingReview), ("conflicts", expected.Conflicts),
                ("heldDeletions", expected.HeldDeletions), ("heldDeletionsAccepted", expected.HeldDeletionsAccepted),
            };
            foreach (var (name, value) in pairs)
            {
                Assert.Equal(name == "applyFailedMaxAttempts" ? 2 : 1, value);
                Assert.Equal(value, sync.GetProperty(name).GetInt32());
            }
        }

        var emptyDir = Path.Combine(_root, "empty");
        Directory.CreateDirectory(emptyDir);
        using (var fallback = Open(GitMode + "[git_sync]\nremote = \"" + remote + "\"\n", pathVariable: emptyDir))
        {
            var root = CallStatus(fallback);
            Assert.Equal("sqlite (git failed)", root.GetProperty("storage").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("sync").ValueKind);
        }

        using (var local = Open("[storage]\nmode = \"local\"\n"))
        {
            var root = CallStatus(local);
            Assert.Equal("sqlite", root.GetProperty("storage").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("sync").ValueKind);
        }
    }

    [Fact]
    public void Postgres_RejectedConnectionString_IsNotRepeatedOnStderr()
    {
        using var handles = Open("[storage]\nconnection_string = \"postgresql://me:hunter2@db/tr?sslmode=require\"\n");

        Assert.Equal("sqlite (postgres failed)", handles.StorageMode);
        Assert.Contains("postgres storage failed", _err.ToString());
        Assert.DoesNotContain("hunter2", _err.ToString(), StringComparison.OrdinalIgnoreCase);
    }
}
