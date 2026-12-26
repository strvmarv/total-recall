using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Panel;
using TotalRecall.Infrastructure.Tests.GitSync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Panel;

/// <summary>Runs git with the test's own home and configuration and records each call's limit.</summary>
internal sealed class IsolatedGitProcess(IReadOnlyDictionary<string, string?> isolation) : IGitProcess
{
    private readonly GitProcess _inner = new();

    public List<(SyncGit.GitCommand Command, TimeSpan Timeout)> Calls { get; } = [];
    public List<CancellationToken> Tokens { get; } = [];

    /// <summary>When set, every call ends this way and no git is started.</summary>
    public SyncGit.FailureKind? Ending { get; set; }

    public Task<GitResult> RunAsync(
        SyncGit.GitCommand command, GitContext context, GitRunOptions options, CancellationToken cancellationToken)
    {
        Calls.Add((command, options.Timeout));
        Tokens.Add(cancellationToken);
        if (Ending is { } ending)
            return Task.FromResult(new GitResult(null, [], "", ending, TimeSpan.Zero));
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in options.EnvironmentOverrides ?? new Dictionary<string, string?>())
            environment[name] = value;
        foreach (var (name, value) in isolation)
            environment[name] = value;
        return _inner.RunAsync(command, context, options with { EnvironmentOverrides = environment }, cancellationToken);
    }
}

public sealed class PanelSyncReaderTests
{
    /// <summary>A machine that ran <c>sync init</c> against a local bare repository, so it has a clone and helper files.</summary>
    internal sealed class JoinedMachine : IDisposable
    {
        private readonly BareRemote _remote = BareRemote.Create(0);

        public SetupRig Rig { get; } = new();
        public IsolatedGitProcess Git { get; }

        private JoinedMachine() => Git = new IsolatedGitProcess(Rig.GitEnv.EnvironmentOverrides);

        public static async Task<JoinedMachine> CreateAsync()
        {
            var machine = new JoinedMachine();
            var result = await machine.Rig.Service().InitAsync(machine.Url, null);
            Assert.Equal(0, result.ExitCode);
            MsSqliteConnection.ClearAllPools();
            return machine;
        }

        public string Url => _remote.Url;
        public string DataDirectory => Path.GetDirectoryName(Rig.DbPath)!;
        public GitSyncPaths Paths => Rig.PathsFor(Url);

        public PanelSyncEnvironment Environment(string? pathVariable = null, string machine = "machine-one") => new(
            pathVariable,
            Git,
            path => new HostIdentity(() => new MachineIdResult(MachineIdKind.Found, machine), path, false),
            CaseInsensitive: false);

        public PanelSync? Read(PanelSyncEnvironment? environment = null, Core.Config.GitSyncConfig? settings = null)
        {
            var open = ReadOnlyDatabase.Open(Rig.DbPath);
            Assert.Null(open.Unknown);
            using var connection = open.Connection!;
            return PanelSyncReader.Read(
                connection, settings ?? GuardSettings.For(Url), Rig.DbPath, environment ?? Environment());
        }

        public SyncCheck Check()
        {
            var open = ReadOnlyDatabase.Open(Rig.DbPath);
            Assert.Null(open.Unknown);
            using var connection = open.Connection!;
            return PanelSyncReader.Check(connection, GuardSettings.For(Url), Rig.DbPath, Environment());
        }

        public PanelStatus ReadStatus(string mode = "git")
        {
            var config = Path.Combine(Rig.Root, "panel-config.toml");
            File.WriteAllText(config, $"[storage]\nmode = \"{mode}\"\n[git_sync]\nremote = \"{Url}\"\n");
            return PanelStatusReader.Read(
                () => new ConfigLoader().LoadEffectiveConfig(config), () => Rig.DbPath, Rig.Root, sync: Environment());
        }

        public void Sql(Action<MsSqliteConnection> act)
        {
            using (var connection = SyncDb.OpenMigrated(Rig.DbPath))
                act(connection);
            MsSqliteConnection.ClearAllPools();
        }

        public void Meta(string key, string value) => Sql(c => SyncDb.Exec(
            c, "INSERT OR REPLACE INTO _meta (key, value) VALUES ($k, $v)", ("$k", key), ("$v", value)));

        public void LastError(SyncIdentity.NotJoinedReason reason) => Meta(
            SyncIdentity.MetaKeys.LastError,
            SyncCycle.errorLine(Rig.Now, "fetch", "Refused", SyncIdentity.reasonText(reason)));

        public void Dispose()
        {
            Rig.Dispose();
            _remote.Dispose();
        }
    }

    private static readonly PanelSync NotJoined = new(false, null, false, 0, 0, 0);

    [GitFact]
    public async Task NotGitMode_IsNull()
    {
        using var machine = await JoinedMachine.CreateAsync();

        Assert.NotNull(machine.ReadStatus("git").Sync);
        Assert.Null(machine.ReadStatus("local").Sync);
        Assert.Null(machine.ReadStatus("cortex").Sync);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(SyncIdentity.MetaKeys.Remote)]
    [InlineData(SyncIdentity.MetaKeys.RepoId)]
    public void NoRepositoryRecorded_IsNull(string? onlyKey)
    {
        var root = Path.Combine(Path.GetTempPath(), "tr-panelsync-" + Guid.NewGuid().ToString("N"));
        var db = Path.Combine(root, "total-recall.db");
        try
        {
            using (var connection = SyncDb.OpenMigrated(db))
            {
                if (onlyKey is not null)
                    SyncDb.Exec(connection, "INSERT INTO _meta (key, value) VALUES ($k, 'x')", ("$k", onlyKey));
            }
            var environment = new PanelSyncEnvironment(
                null,
                new IsolatedGitProcess(new Dictionary<string, string?>()),
                _ => throw new InvalidOperationException("the host is not asked about"),
                CaseInsensitive: false);
            using var open = ReadOnlyDatabase.Open(db).Connection!;

            Assert.Null(PanelSyncReader.Read(open, GuardSettings.For("https://host/o/r"), db, environment));
        }
        finally
        {
            MsSqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [GitFact]
    public async Task Joined_ReportsSuccessErrorIntervalAndCounts()
    {
        using var machine = await JoinedMachine.CreateAsync();
        var settings = Core.Config.GitSyncSettings.normalise(new Core.Config.RawGitSync(
            Core.Config.GitRawValue.NewRawStr(machine.Url), Core.Config.GitRawValue.RawAbsent,
            Core.Config.GitRawValue.NewRawInt(90), Core.Config.GitRawValue.RawAbsent, Core.Config.GitRawValue.RawAbsent,
            Core.Config.GitRawValue.RawAbsent, Core.Config.GitRawValue.RawAbsent, Core.Config.GitRawValue.RawAbsent,
            Core.Config.GitRawValue.RawAbsent, Core.Config.GitRawValue.RawAbsent));

        Assert.Equal(new PanelSync(true, null, false, 90, 0, 0), machine.Read(settings: settings));

        var at = new DateTimeOffset(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);
        machine.Meta(SyncIdentity.MetaKeys.LastOk, SyncCycle.okValue(at));
        machine.Meta(SyncIdentity.MetaKeys.LastError, SyncCycle.errorLine(at, "push", "Failed", "no network"));
        machine.Sql(c =>
        {
            SyncDb.Exec(c, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES "
                + "('a','new-pin','open',1), ('b','conflict','unseen',1), ('c','held-delete','open',1), "
                + "('d','held-delete','approved',1)");
            SyncDb.Exec(c, "INSERT INTO git_sync_entry (entry_id, state, blocked_reason) VALUES "
                + "('e','active','token'), ('f','active',NULL)");
        });

        Assert.Equal(
            new PanelSync(true, at.ToUnixTimeMilliseconds(), true, 90, 3, 1), machine.Read(settings: settings));
    }

    [GitFact]
    public async Task ChangedRemote_IsNotJoined()
    {
        using var machine = await JoinedMachine.CreateAsync();

        Assert.Equal(NotJoined, machine.Read(settings: GuardSettings.For(machine.Url + "-elsewhere")));
    }

    [GitFact]
    public async Task MovedDataDirectory_IsNotJoined()
    {
        using var machine = await JoinedMachine.CreateAsync();

        Assert.Equal(NotJoined, machine.Read(machine.Environment(machine: "machine-two")));
    }

    [GitFact]
    public async Task RecreatedRepositoryError_IsNotJoined()
    {
        using var machine = await JoinedMachine.CreateAsync();
        machine.LastError(SyncIdentity.NotJoinedReason.RepositoryReplaced);

        Assert.Equal(NotJoined, machine.Read());
    }

    [GitFact]
    public async Task StoredRemoteChangedOrMovedError_StaysJoined()
    {
        using var machine = await JoinedMachine.CreateAsync();
        foreach (var reason in new[]
                 {
                     SyncIdentity.NotJoinedReason.RemoteChanged, SyncIdentity.NotJoinedReason.DataDirectoryMoved,
                 })
        {
            machine.LastError(reason);

            var sync = machine.Read()!;

            Assert.True(sync.Joined);
            Assert.True(sync.LastError);
        }
    }

    [GitFact]
    public async Task GitNotFound_StillAnswersJoined()
    {
        using var machine = await JoinedMachine.CreateAsync();
        var empty = Path.Combine(machine.Rig.Root, "empty-path");
        Directory.CreateDirectory(empty);

        Assert.True(machine.Read(machine.Environment(pathVariable: empty))!.Joined);
        Assert.Empty(machine.Git.Calls);
    }

    [GitFact]
    public async Task NoRemoteConfigured_IsNotJoined()
    {
        using var machine = await JoinedMachine.CreateAsync();

        Assert.Equal(NotJoined, machine.Read(settings: GuardSettings.For(null)));
    }

    [GitFact]
    public async Task GitCalls_AreLimitedToThreeSeconds()
    {
        using var machine = await JoinedMachine.CreateAsync();

        Assert.True(machine.Read()!.Joined);

        Assert.NotEmpty(machine.Git.Calls);
        Assert.All(machine.Git.Calls, call => Assert.Equal(TimeSpan.FromSeconds(3), call.Timeout));
    }

    [GitFact]
    public async Task GitCalls_ShareOneDeadline()
    {
        using var machine = await JoinedMachine.CreateAsync();

        Assert.True(machine.Read()!.Joined);

        Assert.True(machine.Git.Tokens.Count > 1);
        var deadline = Assert.Single(machine.Git.Tokens.Distinct());
        Assert.True(deadline.CanBeCanceled);
    }

    [GitTheory]
    [InlineData(true)] // the call's own limit
    [InlineData(false)] // the limit of the whole check
    public async Task AGitCallThatDoesNotFinish_LeavesTheAnswerToTheLocalFacts(bool timedOut)
    {
        using var machine = await JoinedMachine.CreateAsync();
        var at = new DateTimeOffset(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);
        machine.Meta(SyncIdentity.MetaKeys.LastOk, SyncCycle.okValue(at));
        machine.Sql(c => SyncDb.Exec(
            c, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ('a','new-pin','open',1)"));
        machine.Git.Ending = timedOut ? SyncGit.FailureKind.TimedOut : SyncGit.FailureKind.Cancelled;

        Assert.Equal(new PanelSync(true, at.ToUnixTimeMilliseconds(), false, 300, 1, 0), machine.Read());
        Assert.Single(machine.Git.Calls);
    }

    [GitFact]
    public async Task HelperFilesMissing_CreatesNothing()
    {
        using var machine = await JoinedMachine.CreateAsync();
        var paths = machine.Paths;
        foreach (var helper in new[] { paths.NoHooksDirectory, paths.EmptyFile })
        {
            if (Directory.Exists(helper))
                Directory.Delete(helper);
            else
                File.Delete(helper);
            var before = SyncDb.Snapshot(machine.DataDirectory);

            Assert.True(machine.Read()!.Joined);

            SyncDb.AssertUnchanged(before, machine.DataDirectory);
            Assert.Empty(machine.Git.Calls);
            paths.EnsureCreated();
        }
    }

    [GitFact]
    public async Task Read_WritesNothing()
    {
        using var machine = await JoinedMachine.CreateAsync();
        var before = SyncDb.Snapshot(machine.DataDirectory);

        var status = machine.ReadStatus();

        Assert.True(status.Sync!.Joined);
        Assert.NotEmpty(machine.Git.Calls); // the join check did read the clone
        SyncDb.AssertUnchanged(before, machine.DataDirectory);
    }

    [GitFact]
    public async Task UnreadableState_IsNull()
    {
        using var machine = await JoinedMachine.CreateAsync();
        machine.Sql(c =>
        {
            foreach (var table in new[] { "git_sync_entry", "git_sync_issue", "git_sync_review" })
                SyncDb.Exec(c, $"DROP TABLE {table}");
        });

        Assert.Null(machine.Read());
    }

    /// <summary>A migrated database with the given <c>_meta</c> keys and a machine that has no clone.</summary>
    private static (SyncCheck Check, PanelSync? Read) ReadSeeded(params string[] keys)
    {
        var root = Path.Combine(Path.GetTempPath(), "tr-panelsync-" + Guid.NewGuid().ToString("N"));
        var db = Path.Combine(root, "total-recall.db");
        try
        {
            using (var connection = SyncDb.OpenMigrated(db))
            {
                foreach (var key in keys)
                    SyncDb.Exec(connection, "INSERT INTO _meta (key, value) VALUES ($k, 'x')", ("$k", key));
            }
            var environment = new PanelSyncEnvironment(
                null,
                new IsolatedGitProcess(new Dictionary<string, string?>()),
                path => new HostIdentity(() => new MachineIdResult(MachineIdKind.Found, "machine-one"), path, false),
                CaseInsensitive: false);
            using var open = ReadOnlyDatabase.Open(db).Connection!;
            var settings = GuardSettings.For("https://host/o/r");
            return (PanelSyncReader.Check(open, settings, db, environment),
                PanelSyncReader.Read(open, settings, db, environment));
        }
        finally
        {
            MsSqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Check_NoRepositoryRecorded_IsNoRepository()
    {
        var (check, read) = ReadSeeded();

        Assert.Equal(new SyncCheck(SyncCheckKind.NoRepository, null), check);
        Assert.Null(read);
    }

    [Fact]
    public void Check_UnjoinedRecord_IsNotJoined()
    {
        var (check, read) = ReadSeeded(SyncIdentity.MetaKeys.Remote, SyncIdentity.MetaKeys.RepoId);

        Assert.Equal(new SyncCheck(SyncCheckKind.NotJoined, null), check);
        Assert.Equal(NotJoined, read);
    }

    [GitFact]
    public async Task Check_JoinedWithoutGitSyncTables_IsUnreadable()
    {
        using var machine = await JoinedMachine.CreateAsync();
        machine.Sql(c =>
        {
            foreach (var table in new[] { "git_sync_entry", "git_sync_issue", "git_sync_review" })
                SyncDb.Exec(c, $"DROP TABLE {table}");
        });

        Assert.Equal(new SyncCheck(SyncCheckKind.Unreadable, null), machine.Check());
    }

    [GitFact]
    public async Task Check_Joined_CarriesTheCounts()
    {
        using var machine = await JoinedMachine.CreateAsync();
        machine.Sql(c =>
        {
            SyncDb.Exec(c, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES "
                + "('a','conflict','unseen',1), ('b','conflict','open',1)");
            SyncDb.Exec(c, "INSERT INTO git_sync_entry (entry_id, state, blocked_reason) VALUES "
                + "('e','active','token')");
        });

        var check = machine.Check();

        Assert.Equal(SyncCheckKind.Joined, check.Kind);
        Assert.Equal(1, check.Block!.Blocked);
        Assert.Equal(2, check.Block.Conflicts);
    }

    /// <summary>Answers every call with one result and starts nothing.</summary>
    private sealed class VersionGitProcess(string? version) : IGitProcess
    {
        public List<TimeSpan> Timeouts { get; } = [];

        public Task<GitResult> RunAsync(
            SyncGit.GitCommand command, GitContext context, GitRunOptions options, CancellationToken cancellationToken)
        {
            Timeouts.Add(options.Timeout);
            return Task.FromResult(version is null
                ? new GitResult(1, [], "", SyncGit.FailureKind.Other, TimeSpan.Zero)
                : new GitResult(0, System.Text.Encoding.UTF8.GetBytes($"git version {version}\n"), "", null, TimeSpan.Zero));
        }
    }

    private static bool GitTooOld(VersionGitProcess git)
    {
        var root = Path.Combine(Path.GetTempPath(), "tr-panelsync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, OperatingSystem.IsWindows() ? "git.exe" : "git"), "");
            var environment = new PanelSyncEnvironment(
                root, git, _ => throw new InvalidOperationException("the host is not asked about"), CaseInsensitive: false);
            var answer = PanelSyncReader.GitTooOld(
                GuardSettings.For("https://host/o/r"), Path.Combine(root, "total-recall.db"), environment);
            Assert.False(Directory.Exists(Path.Combine(root, "sync"))); // asking the version creates nothing
            Assert.Equal(TimeSpan.FromSeconds(3), Assert.Single(git.Timeouts));
            return answer;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GitTooOld_Git220_IsTrue() => Assert.True(GitTooOld(new VersionGitProcess("2.20.0")));

    [Fact]
    public void GitTooOld_Git240_IsFalse() => Assert.False(GitTooOld(new VersionGitProcess("2.40.0")));

    [Fact]
    public void GitTooOld_FailedCall_IsFalse() => Assert.False(GitTooOld(new VersionGitProcess(null)));
}
