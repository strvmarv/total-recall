using System.Diagnostics;
using System.Text.Json;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Panel;
using TotalRecall.Infrastructure.Tests.GitSync;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Tests.Transcripts;
using TotalRecall.Infrastructure.Transcripts;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Panel;

public sealed class PanelSyncViewReaderTests : IDisposable
{
    private const string Remote = "https://host/o/r";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-syncview-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly string _archive;
    private readonly string _bin;

    public PanelSyncViewReaderTests()
    {
        var data = Path.Combine(_root, "data");
        _db = Path.Combine(data, "total-recall.db");
        _archive = Path.Combine(_root, "archive", "archive.db");
        _bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Path.GetDirectoryName(_archive)!);
        Directory.CreateDirectory(_bin);
        File.WriteAllText(Path.Combine(_bin, OperatingSystem.IsWindows() ? "git.exe" : "git"), "");
    }

    public void Dispose()
    {
        MsSqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Answers every call with a version and starts nothing.</summary>
    private sealed class VersionOnly(string version) : IGitProcess
    {
        public Task<GitResult> RunAsync(
            Core.SyncGit.GitCommand command, GitContext context, GitRunOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GitResult(
                0, System.Text.Encoding.UTF8.GetBytes($"git version {version}\n"), "", null, TimeSpan.Zero));
    }

    private PanelSyncEnvironment FakeGit(string version = "2.40.0") => new(
        _bin, new VersionOnly(version),
        path => new HostIdentity(() => new MachineIdResult(MachineIdKind.Found, "machine-one"), path, false),
        CaseInsensitive: false);

    private static string Git(string mode = "git", string? remote = Remote) =>
        $"[storage]\nmode = \"{mode}\"\n" + (remote is null ? "" : $"[git_sync]\nremote = \"{remote}\"\n");

    private string Archive(bool enabled, string? path = null) =>
        $"[transcripts]\nenabled = {(enabled ? "true" : "false")}\ndb_path = '{path ?? _archive}'\n";

    private Func<Tomlyn.Model.TomlTable> Table(string toml)
    {
        var file = Path.Combine(_root, "config.toml");
        File.WriteAllText(file, toml);
        return () => new ConfigLoader().LoadEffectiveTable(file);
    }

    private JsonElement Read(
        string toml, PanelSyncEnvironment? sync = null,
        Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult>? inspect = null, string? db = null) =>
        Parse(PanelSyncViewReader.ToJson(PanelSyncViewReader.Read(
            Table(toml), () => db ?? _db, sync ?? FakeGit(), inspect ?? NoInspection)));

    private static EmbedderInspectionResult NoInspection(Core.Config.EmbeddingConfig _) =>
        throw new InvalidOperationException("no embedder is built here");

    private static JsonElement Parse(string json)
    {
        Assert.DoesNotContain("\n", json);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string State(JsonElement view) => view.GetProperty("git").GetProperty("state").GetString()!;

    private static EmbedderInspectionResult Ready(Core.Config.EmbeddingConfig _) => new(
        new FakeEmbedder(), new ArchiveFingerprint("local", "model-a", "1", 384), new EmbedderReadiness(true, null),
        null);

    /// <summary>One session with three chunks, one of them given up, closed cleanly at <paramref name="path"/>.</summary>
    private static void SeedArchive(
        string path, EmbedRunRecord? run = null, (EmbedLeaseHolder Holder, DateTimeOffset At)? lease = null)
    {
        using var db = new TranscriptTestDb();
        var session = db.AddSession("pi", "secret-session", projectKey: "secret/project");
        db.AddChunk(session, "secret-text");
        db.AddChunk(session, "two", exchangeStart: 1);
        db.AddChunk(session, "three", exchangeStart: 2);
        db.Exec("UPDATE tx_chunk SET embed_attempts = 3 WHERE exchange_start = 2");
        if (run is not null)
            db.Store.WriteEmbedRun(run);
        if (lease is { } held)
            Assert.True(db.Store.TryAcquireEmbedLease(held.Holder, held.At, (_, _) => false));
        db.Store.Dispose();
        MsSqliteConnection.ClearAllPools();
        File.Copy(db.Path, path);
    }

    private static EmbedRunRecord Run(string stoppedBy, string state = "ready") => new(
        new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero), 7, 2, 1, state, "Ready", "local", "model-a",
        stoppedBy);

    [Fact]
    public void Cortex_IsUnavailable()
    {
        var git = Read(Git("cortex")).GetProperty("git");

        Assert.Equal("""{"state":"unavailable","storage":"cortex"}""", git.GetRawText());
    }

    [Fact]
    public void Postgres_IsUnavailableAndArchiveUnsupported()
    {
        SeedArchive(_archive);

        var view = Read(Git("postgres") + Archive(true));

        Assert.Equal("""{"state":"unavailable","storage":"postgres"}""", view.GetProperty("git").GetRawText());
        Assert.Equal(
            """{"enabled":true,"supported":false,"running":null,"counts":null,"uncounted":null,"embedder":null,"lastRun":null}""",
            view.GetProperty("archive").GetRawText());
    }

    [Fact]
    public void LocalMode_IsNotSetUp() =>
        Assert.Equal("""{"state":"notSetUp"}""", Read(Git("local")).GetProperty("git").GetRawText());

    [Fact]
    public void GitModeNoRemote_IsBrokenWithStartupText()
    {
        var git = Read(Git(remote: null)).GetProperty("git");

        Assert.Equal("broken", git.GetProperty("state").GetString());
        Assert.Equal(
            "[git_sync] remote is not set or is not a usable repository address",
            git.GetProperty("reason").GetString());
    }

    [Fact]
    public void OldGit_IsBroken()
    {
        var git = Read(Git(), FakeGit("2.20.0")).GetProperty("git");

        Assert.Equal("""{"state":"broken","reason":"git: found, but older than 2.28"}""", git.GetRawText());
    }

    [Fact]
    public void GitModeNoDatabase_IsNotJoined()
    {
        var git = Read(Git()).GetProperty("git");

        Assert.Equal(
            """{"state":"notJoined","remote":"https://host/o/r","branch":"main"}""", git.GetRawText());
        Assert.False(File.Exists(_db));
    }

    [Fact]
    public void GitModeNoRepositoryRecorded_IsNotJoined()
    {
        SyncDb.CreateMigrated(_db);

        Assert.Equal("notJoined", State(Read(Git())));
    }

    [Fact]
    public void GitModeOneSidecar_GitIsNullArchiveUnreadable()
    {
        SyncDb.CreateMigrated(_db);
        MsSqliteConnection.ClearAllPools();
        File.WriteAllBytes(_db + "-wal", [1]);

        var view = Read(Git() + Archive(true, path: ""));

        Assert.Equal(JsonValueKind.Null, view.GetProperty("git").ValueKind);
        Assert.Equal("unreadable", view.GetProperty("archive").GetProperty("uncounted").GetString());
    }

    [Fact]
    public void LockedDatabase_AnswersQuicklyAsUnreadable()
    {
        SyncDb.CreateMigrated(_db);
        SeedArchive(_archive);
        using var gitLock = Lock(_db);
        using var archiveLock = Lock(_archive);
        var watch = Stopwatch.StartNew();

        var view = Read(Git() + Archive(true));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(9), $"took {watch.Elapsed}");
        Assert.Equal(JsonValueKind.Null, view.GetProperty("git").ValueKind);
        Assert.Equal("unreadable", view.GetProperty("archive").GetProperty("uncounted").GetString());
    }

    /// <summary>A writer that shuts readers out: exclusive locking taken on a database already in WAL mode.</summary>
    private static MsSqliteConnection Lock(string path)
    {
        var connection = new MsSqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        SyncDb.Exec(connection, "PRAGMA journal_mode = WAL");
        SyncDb.Exec(connection, "CREATE TABLE IF NOT EXISTS lock_probe (x)");
        SyncDb.Exec(connection, "PRAGMA locking_mode = EXCLUSIVE");
        SyncDb.Exec(connection, "INSERT INTO lock_probe VALUES (1)");
        return connection;
    }

    [Fact]
    public void UnreadableConfig_BothNull() => Assert.Equal(
        """{"git":null,"archive":null}""", PanelSyncViewReader.ToJson(PanelSyncViewReader.Read(
            Table("this is not toml ["), () => _db, FakeGit(), NoInspection)));

    [Fact]
    public void UnreadableArchive_GitStillRead()
    {
        File.WriteAllText(_archive, "not a database, not a database, not a database, not a database");

        var view = Read(Git("local") + Archive(true));

        Assert.Equal("notSetUp", State(view));
        Assert.Equal("unreadable", view.GetProperty("archive").GetProperty("uncounted").GetString());
    }

    [Fact]
    public void ArchiveAbsent_Outdated_Corrupt()
    {
        void Check(string expected)
        {
            var archive = Read(Archive(true)).GetProperty("archive");
            Assert.Equal(expected, archive.GetProperty("uncounted").GetString());
            Assert.Equal(JsonValueKind.Null, archive.GetProperty("counts").ValueKind);
            Assert.Equal(JsonValueKind.Null, archive.GetProperty("running").ValueKind);
            Assert.Equal(JsonValueKind.Null, archive.GetProperty("embedder").ValueKind);
            Assert.Equal(JsonValueKind.Null, archive.GetProperty("lastRun").ValueKind);
        }

        Check("absent");
        SeedArchive(_archive);
        using (var connection = new MsSqliteConnection($"Data Source={_archive};Pooling=False"))
        {
            connection.Open();
            SyncDb.Exec(connection, "DELETE FROM tx_schema_version WHERE version > 1");
        }
        Check("upgrade");
        File.WriteAllText(_archive, "not a database, not a database, not a database, not a database");
        Check("unreadable");
    }

    [Fact]
    public void ArchiveOff_WithRows_HasCountsNoEmbedder()
    {
        SeedArchive(_archive, Run("done"));

        var archive = Read(Archive(false)).GetProperty("archive");

        Assert.False(archive.GetProperty("enabled").GetBoolean());
        Assert.True(archive.GetProperty("supported").GetBoolean());
        Assert.Equal(
            """{"sessions":1,"chunks":3,"waiting":2,"failed":1}""", archive.GetProperty("counts").GetRawText());
        Assert.Equal(JsonValueKind.Null, archive.GetProperty("uncounted").ValueKind);
        Assert.Equal(JsonValueKind.Null, archive.GetProperty("embedder").ValueKind);
        Assert.Equal(
            """{"at":1798200000000,"embedded":7,"remaining":2,"how":"finished"}""",
            archive.GetProperty("lastRun").GetRawText());
    }

    [Fact]
    public void ArchiveOn_Ready()
    {
        SeedArchive(_archive);

        var archive = Read(Archive(true), inspect: Ready).GetProperty("archive");

        Assert.Equal("""{"ready":true,"reason":null}""", archive.GetProperty("embedder").GetRawText());
        Assert.Equal(JsonValueKind.Null, archive.GetProperty("lastRun").ValueKind);
    }

    [Fact]
    public void ArchiveOn_InspectionFails_FixedReason()
    {
        SeedArchive(_archive);

        var view = Read(Archive(true), inspect: _ => throw new InvalidOperationException("boom /secret/path"));

        Assert.Equal(
            """{"ready":false,"reason":"the embedding model is not ready"}""",
            view.GetProperty("archive").GetProperty("embedder").GetRawText());
        var json = view.GetRawText();
        Assert.DoesNotContain("boom", json);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain(_root, json);
    }

    [Fact]
    public void ArchiveOn_RemoteProvider_FixedReason()
    {
        SeedArchive(_archive);

        var archive = Read(Archive(true) + "[embedding]\nprovider = \"openai\"\n").GetProperty("archive");

        Assert.Equal(
            "the embedding provider is remote and allow_remote_embedding is off",
            archive.GetProperty("embedder").GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(128, "the provider's vectors do not fit the archive")]
    [InlineData(384, null)]
    public void ArchiveOn_Dimensions_FixedReason(int dimensions, string? reason)
    {
        SeedArchive(_archive);

        var archive = Read(
            Archive(true),
            inspect: _ => Ready(null!) with { Current = new ArchiveFingerprint("local", "model-a", "1", dimensions) })
            .GetProperty("archive");

        Assert.Equal(reason, archive.GetProperty("embedder").GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("done", "finished")]
    [InlineData("budget", "stopped by budget")]
    [InlineData("cancelled", "cancelled")]
    [InlineData("secret-thing", "stopped")]
    public void LastRun_SaysHow(string stoppedBy, string how)
    {
        SeedArchive(_archive, Run(stoppedBy));

        var archive = Read(Archive(false)).GetProperty("archive");

        Assert.Equal(how, archive.GetProperty("lastRun").GetProperty("how").GetString());
    }

    [Fact]
    public void LastRunFailedState_SaysStopped()
    {
        SeedArchive(_archive, Run("error", state: "embedding failed: /secret/path"));

        var view = Read(Archive(false));

        Assert.Equal("stopped", view.GetProperty("archive").GetProperty("lastRun").GetProperty("how").GetString());
        Assert.DoesNotContain("secret", view.GetRawText());
    }

    [Theory]
    [InlineData("this process", true)]
    [InlineData("dead process", false)]
    [InlineData("stale", false)]
    [InlineData("other machine", true)]
    [InlineData("none", false)]
    public void Running_SaysWhetherAnEmbedRunHoldsTheLease(string lease, bool running)
    {
        var machine = Environment.MachineName;
        var now = DateTimeOffset.UtcNow;
        var mine = new EmbedLeaseHolder(machine, Environment.ProcessId, "run-one");
        SeedArchive(_archive, lease: lease switch
        {
            "this process" => (mine, now),
            "dead process" => (mine with { Pid = int.MaxValue }, now),
            "stale" => (mine, now.AddMinutes(-11)),
            "other machine" => (mine with { Machine = machine + "-other", Pid = int.MaxValue }, now),
            _ => null,
        });
        var directory = Path.GetDirectoryName(_archive)!;
        var before = Snapshot(directory);

        var archive = Read(Archive(false)).GetProperty("archive");

        Assert.Equal(running, archive.GetProperty("running").GetBoolean());
        MsSqliteConnection.ClearAllPools();
        Assert.Equal(before, Snapshot(directory));
    }

    // ---- a joined machine (real git) -------------------------------------------------------------------------------

    private JsonElement Read(PanelSyncReaderTests.JoinedMachine machine, string remote) =>
        Read(Git(remote: remote), machine.Environment(), db: machine.Rig.DbPath);

    private static void SeedCounts(PanelSyncReaderTests.JoinedMachine machine) => machine.Sql(c =>
    {
        SyncDb.Exec(c, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES "
            + "('a','new-pin','open',1), ('b','conflict','unseen',1), ('c','held-delete','open',1), "
            + "('d','held-delete','approved',1)");
        SyncDb.Exec(c, "INSERT INTO git_sync_entry (entry_id, state, blocked_reason) VALUES "
            + "('e','active','token'), ('f','active',NULL)");
    });

    [GitFact]
    public async Task Joined_GivesCounts()
    {
        using var machine = await PanelSyncReaderTests.JoinedMachine.CreateAsync();
        var at = new DateTimeOffset(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);
        SeedCounts(machine);
        machine.Meta(Core.SyncIdentity.MetaKeys.LastOk, Core.SyncCycle.okValue(at));
        machine.Meta(
            Core.SyncIdentity.MetaKeys.LastError, Core.SyncCycle.errorLine(at, "push", "Failed", "secret-error-text"));

        var git = Read(machine, machine.Url).GetProperty("git");

        Assert.Equal("joined", git.GetProperty("state").GetString());
        Assert.Equal(Core.SyncSetup.displayRemote(machine.Url), git.GetProperty("remote").GetString());
        Assert.Equal("main", git.GetProperty("branch").GetString());
        Assert.Equal(at.ToUnixTimeMilliseconds(), git.GetProperty("lastSuccess").GetInt64());
        Assert.True(git.GetProperty("lastError").GetBoolean());
        Assert.Equal(3, git.GetProperty("waiting").GetInt32());
        Assert.Equal(1, git.GetProperty("blocked").GetInt32());
        Assert.DoesNotContain("secret-error-text", git.GetRawText());
    }

    [GitFact]
    public async Task RecreatedRepositoryError_IsNotJoined()
    {
        using var machine = await PanelSyncReaderTests.JoinedMachine.CreateAsync();
        machine.LastError(Core.SyncIdentity.NotJoinedReason.RepositoryReplaced);

        var git = Read(machine, machine.Url).GetProperty("git");

        Assert.Equal("notJoined", git.GetProperty("state").GetString());
        Assert.DoesNotContain(
            Core.SyncIdentity.reasonText(Core.SyncIdentity.NotJoinedReason.RepositoryReplaced), git.GetRawText());
    }

    [GitFact]
    public async Task RemoteWithCredentials_NeverAppears()
    {
        using var machine = await PanelSyncReaderTests.JoinedMachine.CreateAsync();

        var view = Read(machine, "https://user:s3cretToken@host/o/r");

        Assert.Equal("https://***@host/o/r", view.GetProperty("git").GetProperty("remote").GetString());
        Assert.DoesNotContain("s3cretToken", view.GetRawText());
    }

    [GitFact]
    public async Task NothingIsWritten()
    {
        using var machine = await PanelSyncReaderTests.JoinedMachine.CreateAsync();
        SeedCounts(machine);
        SeedArchive(Path.Combine(machine.Rig.Root, "archive.db"), Run("done"));
        var toml = Git(remote: machine.Url) + Archive(true, Path.Combine(machine.Rig.Root, "archive.db"));
        var table = Table(toml);

        void Check()
        {
            var before = Snapshot(machine.Rig.Root);
            var view = Parse(PanelSyncViewReader.ToJson(PanelSyncViewReader.Read(
                table, () => machine.Rig.DbPath, machine.Environment(), Ready)));
            Assert.Equal("joined", State(view));
            Assert.Equal(1, view.GetProperty("archive").GetProperty("counts").GetProperty("sessions").GetInt32());
            Assert.Equal(before, Snapshot(machine.Rig.Root));
        }

        Check();
        var paths = machine.Paths;
        Directory.Delete(paths.NoHooksDirectory);
        File.Delete(paths.EmptyFile);
        Check();
    }

    /// <summary>Every file and directory under <paramref name="root"/> with the files' bytes.</summary>
    private static List<string> Snapshot(string root) => Directory
        .EnumerateFileSystemEntries(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        .Order(StringComparer.Ordinal)
        .Select(p => File.Exists(p) ? p + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p))) : p)
        .ToList();
}
