using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.TestSupport;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// One machine for the <see cref="SyncNowService"/> tests (milestone 1b-iii part 6): a <see cref="SetupRig"/> over a bare
/// remote that several rigs may share (give each a different <see cref="Seed"/> so their machine ids differ), with
/// <c>init</c>/<c>join</c> through the setup service, the review environment the service takes, and small helpers over
/// the database file. Only the rig that made the remote disposes it.
/// </summary>
internal class NowRig : IDisposable
{
    private readonly bool _ownsRemote;

    public SetupRig Rig { get; } = new();
    public BareRemote Remote { get; }

    /// <param name="sharedRemote">Another rig's remote; none: an empty remote of this rig's own.</param>
    public NowRig(BareRemote? sharedRemote = null)
    {
        _ownsRemote = sharedRemote is null;
        Remote = sharedRemote ?? BareRemote.Create(commits: 0);
    }

    /// <summary>Makes the injected random bytes (and so the machine id <c>init</c>/<c>join</c> pick) differ from another rig's.</summary>
    public int Seed { set => Rig.Seed = value; }

    public string DbPath => Rig.DbPath;

    /// <summary>The configured remote, or the bare remote's address when none is configured.</summary>
    private string ConfiguredRemote =>
        Microsoft.FSharp.Core.FSharpOption<string>.get_IsSome(Rig.Settings.Remote) ? Rig.Settings.Remote.Value : Remote.Url;

    private GitSyncPaths Paths => GitSyncPaths.For(DbPath, ConfiguredRemote, Rig.Env().CaseInsensitive);

    public string ClonePath => Paths.CloneDirectory;

    public string LockPath => Paths.LockPath;

    /// <summary>Starts the sync repository on the remote and puts the rig in git mode on it.</summary>
    public async Task InitAsync()
    {
        var result = await Rig.Service().InitAsync(Remote.Url, null);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"init failed: {FSharpText.Of(result.Refusal)} {result.RefusalText}");
        GitMode();
    }

    /// <summary>Joins the remote another rig started and puts the rig in git mode on it.</summary>
    public async Task JoinAsync()
    {
        var result = await Rig.Service().JoinAsync(Remote.Url, null);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"join failed: {FSharpText.Of(result.Refusal)} {result.RefusalText}");
        GitMode();
    }

    private void GitMode()
    {
        Rig.Mode = "git";
        Rig.Settings = GuardSettings.For(Remote.Url);
    }

    public ReviewEnvironment Env(IEmbedder? embedder = null, int hotMax = 0) =>
        new(Rig.Env(), () => embedder ?? new FakeEmbedder(), hotMax, 500);

    public Task<SetupResult> Now(CancellationToken ct = default, Action<SyncNowService>? configure = null)
    {
        var service = new SyncNowService(Env());
        configure?.Invoke(service);
        return service.RunAsync(ct);
    }

    /// <summary>A runner over this rig (long-lived unless told; a 1 s cycle lock wait unless told) with the label <c>test sync</c>.</summary>
    public GitSyncRunner Runner(
        GitSyncRunnerLifetime lifetime = GitSyncRunnerLifetime.LongLived,
        ReviewEnvironment? env = null,
        TimeSpan? lockWait = null,
        TextWriter? errors = null,
        IDisposable? probe = null) =>
        new(env ?? Env(), new GitSyncRunnerOptions(lifetime, lockWait ?? TimeSpan.FromSeconds(1), "test sync", null, probe, errors));

    /// <summary>Stores a last-error line as the cycle writes it, through a borrowed store over the migrated database file.</summary>
    public void StoreLastError(DateTimeOffset at, string step, string kind, string message) =>
        StoreRawLastError(SyncCycle.errorLine(at, step, kind, message));

    /// <summary>Stores <paramref name="raw"/> as the last-error line, as it is, through a borrowed store over the migrated database file.</summary>
    public void StoreRawLastError(string raw)
    {
        using var conn = SyncDb.OpenMigrated(DbPath);
        new SqliteStore(conn).SetMeta(SyncIdentity.MetaKeys.LastError, raw);
    }

    /// <summary>Every id <see cref="Insert"/> wrote, so a test can check that none reaches a report (spec D3).</summary>
    public List<string> Inserted { get; } = [];

    /// <summary>Adds a memory through a borrowed store over the migrated database file (warm unless told).</summary>
    public void Insert(string id, string text, Tier? tier = null)
    {
        Inserted.Add(id);
        using var conn = SyncDb.OpenMigrated(DbPath);
        // Through a transaction: it stores no scope as '', the shape of a legacy row.
        using var tx = new SqliteStore(conn).BeginTransaction();
        tx.Insert(tier ?? Tier.Warm, ContentType.Memory, new InsertEntryOpts(Content: text, Id: id));
        tx.Commit();
    }

    public bool Has(string id)
    {
        using var conn = SyncDb.OpenMigrated(DbPath);
        var store = new SqliteStore(conn);
        return new[] { Tier.Hot, Tier.Warm, Tier.Cold }.Any(t => store.Get(t, ContentType.Memory, id) is not null);
    }

    public string? Meta(string key)
    {
        using var conn = SyncDb.OpenMigrated(DbPath);
        return SyncDb.Meta(conn, key);
    }

    /// <summary>
    /// The four identity keys of a joined machine, as <see cref="PullRig.Join"/> sets them, through a borrowed store and
    /// with no network call: the remote, a repository id, the host fingerprint (<paramref name="host"/>, or this rig's
    /// fingerprint as it is with the machine id found, computed apart from <see cref="SetupRig.Host"/>, whose value is
    /// computed once, so a test may still make that one fail) and a machine id.
    /// </summary>
    public void SeedJoinedIdentity(string remote, string? host = null)
    {
        using var conn = SyncDb.OpenMigrated(DbPath);
        var store = new SqliteStore(conn);
        host ??= new HostIdentity(() => new MachineIdResult(MachineIdKind.Found, Rig.MachineIdText), DbPath, Rig.CaseInsensitive).Fingerprint!;
        store.SetMeta(SyncIdentity.MetaKeys.Remote, remote);
        store.SetMeta(SyncIdentity.MetaKeys.RepoId, PullRig.RepoId);
        store.SetMeta(SyncIdentity.MetaKeys.Host, host);
        store.SetMeta(SyncIdentity.MetaKeys.Machine, PullRig.MachineId);
    }

    /// <summary>Damages the sync clone as <see cref="CycleRig.CorruptClone"/> does: a garbage <c>HEAD</c>, no objects, no refs.</summary>
    public void CorruptClone()
    {
        var git = Path.Combine(ClonePath, ".git");
        File.WriteAllText(Path.Combine(git, "HEAD"), "garbage, not a ref\n");
        foreach (var name in new[] { "objects", "refs" })
        {
            var directory = Path.Combine(git, name);
            if (Directory.Exists(directory))
                GitTestEnvironment.ForceDelete(directory);
        }
    }

    /// <summary>
    /// Another machine replaces <c>manifest.json</c> on the remote (<paramref name="bytes"/>; null: removes it): a scratch
    /// clone under the rig root, one commit on top of <c>main</c>, pushed.
    /// </summary>
    public void ReplaceManifestOnRemote(byte[]? bytes)
    {
        var scratch = Path.Combine(Rig.Root, "manifest-" + Guid.NewGuid().ToString("N"));
        var env = Rig.GitEnv;
        env.RunGit(Rig.Root, "clone", "--branch", "main", Remote.Url, scratch);
        if (bytes is null)
        {
            env.RunGit(scratch, "rm", "--quiet", "manifest.json");
        }
        else
        {
            File.WriteAllBytes(Path.Combine(scratch, "manifest.json"), bytes);
            env.RunGit(scratch, "add", "manifest.json");
        }
        env.RunGit(
            scratch,
            "-c", "user.name=Other", "-c", "user.email=other@example.com", "-c", "commit.gpgsign=false",
            "commit", "--quiet", "-m", "another machine replaces the manifest");
        env.RunGit(scratch, "push", "--quiet", "origin", "HEAD:main");
    }

    private string AwayPath => Remote.Path + ".away";

    /// <summary>Moves the bare repository aside, so a fetch fails while the configured address stays the same.</summary>
    public void MoveRemoteAway() => Directory.Move(Remote.Path, AwayPath);

    /// <summary>Puts the bare repository back where <see cref="MoveRemoteAway"/> took it from.</summary>
    public void RestoreRemote() => Directory.Move(AwayPath, Remote.Path);

    public void Dispose()
    {
        try
        {
            Rig.Dispose();
        }
        finally
        {
            if (_ownsRemote)
                Remote.Dispose();
        }
    }
}

/// <summary>Cycle outcomes shared by the runner tests.</summary>
internal static class RunnerOutcomes
{
    public static CycleOutcome ZeroDone() =>
        new CycleOutcome.Done(new CycleSummary(1, new ScanSummary(0, 0, 0, 0, 0, 0, 0, 0, [], [], [], []), null, null, null, null, false, null));
}
