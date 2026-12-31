using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>#401: the typed facts, the status and the next step of <c>sync now</c>, <c>sync status</c> and the review answers.</summary>
public sealed class SyncReportFactsTests
{
    private const string Remote = "git@host:o/r.git";
    private const string Id = "3f9c2a7e-0000-4000-8000-000000000001";

    private static FSharpOption<string> Some(string value) => FSharpOption<string>.Some(value);

    // ---- now -----------------------------------------------------------------------------------------------------

    private static SyncReport.Block WithWaiting(SyncReport.Block b, int pins, int held) =>
        new(b.Remote, b.Branch, b.LastSuccess, b.LastError, b.FormatTooNew, b.Blocked, b.Rejected, b.Ineligible, b.ApplyFailed,
            b.ApplyFailedMaxAttempts, pins, b.Conflicts, held, b.HeldDeletionsAccepted, b.ClockWarnings, b.SidelinedClones,
            b.NewestSidelinedClone, b.Unreadable);

    [GitFact]
    public async Task Now_CarriesItsFacts()
    {
        using var now = new NowRig();
        await now.InitAsync();

        var result = await now.Now();

        var facts = Assert.IsType<NowSyncFacts>(result.Facts);
        Assert.Equal("ok", SyncReport.nowStatus(facts.Now));
        Assert.Equal(result.Lines, SyncReport.renderNow(facts.Now));
        Assert.Null(result.Next);
    }

    [GitTheory]
    [InlineData("ok", "ok")]
    [InlineData("ok-waiting-pin", "ok")]
    [InlineData("deletions-held", "deletions-held")]
    [InlineData("not-joined-remote", "not-joined")]
    [InlineData("not-joined-no-remote", "not-joined")]
    [InlineData("needs-auth", "needs-auth")]
    [InlineData("format-too-new", "format-too-new")]
    [InlineData("no-git", "no-git")]
    [InlineData("git-too-old", "git-too-old")]
    [InlineData("wrong-mode", "wrong-mode")]
    [InlineData("unreachable", "unreachable")]
    [InlineData("public-repo", "public-repo")]
    public async Task Now_EachStatus_HasItsNext(string name, string status)
    {
        using var now = new NowRig();
        Action<SyncNowService>? configure = null;
        string? next = null;
        if (name.StartsWith("not-joined", StringComparison.Ordinal))
        {
            SyncDb.CreateMigrated(now.DbPath);
            now.Rig.Mode = "git";
            now.Rig.Settings = GuardSettings.For(name == "not-joined-remote" ? now.Remote.Url : null);
            next = name == "not-joined-remote"
                ? SyncOutcome.joinNext(now.Remote.Url, FSharpOption<string>.None)
                : "total-recall sync leave";
        }
        else
        {
            await now.InitAsync();
            Assert.Equal(0, (await now.Now()).ExitCode);
        }

        switch (name)
        {
            case "ok-waiting-pin":
                configure = s => s.ReadStatus = (c, src) => WithWaiting(GitSyncStatusReader.Read(c, src), pins: 1, held: 0);
                next = SyncOutcome.ReviewList;
                break;
            case "deletions-held":
                configure = s => s.ReadStatus = (c, src) => WithWaiting(GitSyncStatusReader.Read(c, src), pins: 0, held: 1);
                next = SyncOutcome.ReviewList;
                break;
            case "needs-auth":
                now.Rig.Fault = c => c.IsFetch || c.IsLsRemote ? FaultingGitProcess.Failure(SyncGit.FailureKind.Auth) : null;
                next = SyncOutcome.gitAuth;
                break;
            case "format-too-new":
                now.ReplaceManifestOnRemote("{\"format\":\"total-recall/v2\"}"u8.ToArray());
                next = SyncOutcome.updateTotalRecall;
                break;
            case "no-git":
                now.Rig.PathVariable = Path.Combine(now.Rig.Root, "no-git-here");
                next = SyncOutcome.installGit;
                break;
            case "git-too-old":
                now.Rig.Fault = c => c.IsVersion ? FaultingGitProcess.Text("git version 2.20.0\n") : null;
                next = SyncOutcome.updateGit;
                break;
            case "wrong-mode":
                now.Rig.Mode = "local";
                break;
            case "unreachable":
                now.MoveRemoteAway();
                break;
            case "public-repo":
                // only a github.com remote is asked about, and the stub answers for it: no network
                const string gitHub = "https://github.com/owner/repo.git";
                now.SeedJoinedIdentity(gitHub);
                now.Rig.Settings = GuardSettings.For(gitHub);
                GitSyncPaths.For(now.DbPath, gitHub, false).EnsureCreated();
                now.Rig.Probe = new StubProbe(() => 200);
                break;
        }

        var result = await now.Now(configure: configure);

        Assert.Equal(status, result.Status);
        Assert.Equal(next, result.Next);
        var facts = Assert.IsType<NowSyncFacts>(result.Facts);
        Assert.Equal(status, SyncReport.nowStatus(facts.Now));
    }

    // ---- status --------------------------------------------------------------------------------------------------

    private static void SeedIdentity(SetupRig rig, string remote)
    {
        using var conn = SyncDb.OpenMigrated(rig.DbPath);
        foreach (var (key, value) in new[]
                 {
                     (SyncIdentity.MetaKeys.Remote, remote), (SyncIdentity.MetaKeys.RepoId, "aaaa"),
                     (SyncIdentity.MetaKeys.Host, rig.Host.Fingerprint ?? "somehost"), (SyncIdentity.MetaKeys.Machine, "01234567"),
                 })
            SyncDb.Exec(conn, "INSERT OR REPLACE INTO _meta (key, value) VALUES ($k, $v)", ("$k", key), ("$v", value));
    }

    /// <summary>The host identity is computed once, so a machine that cannot be identified is so from the start.</summary>
    private static SetupRig Joined(MachineIdKind kind = MachineIdKind.Found)
    {
        var rig = new SetupRig { Mode = "git", Settings = GuardSettings.For(Remote), MachineIdKind = kind };
        SeedIdentity(rig, Remote);
        MsSqliteConnection.ClearAllPools();
        return rig;
    }

    private static void Exec(SetupRig rig, string sql, params (string, object?)[] args)
    {
        using (var conn = SyncDb.OpenMigrated(rig.DbPath))
            SyncDb.Exec(conn, sql, args);
        MsSqliteConnection.ClearAllPools();
    }

    private static void StoreNewerFormatError(SetupRig rig) =>
        Exec(rig, "INSERT OR REPLACE INTO _meta (key, value) VALUES ('git_sync_last_error', $v)",
            ("$v", SyncCycle.errorLine(rig.Now, "fetch", "Refused", SyncCycle.newerFormatReason(2))));

    [GitTheory]
    [InlineData("ok", "ok")]
    [InlineData("ok-waiting-pin", "ok")]
    [InlineData("not-joined-local", "not-joined")]
    [InlineData("not-joined-git", "not-joined")]
    [InlineData("no-git", "no-git")]
    [InlineData("git-too-old", "git-too-old")]
    [InlineData("format-too-new", "format-too-new")]
    [InlineData("wrong-mode", "wrong-mode")]
    [InlineData("host-unverified", "host-unverified")]
    public async Task Status_EachFinding_HasItsNext(string name, string status)
    {
        using var rig = Joined(name == "host-unverified" ? MachineIdKind.Failed : MachineIdKind.Found);
        string? next = null;
        switch (name)
        {
            case "ok-waiting-pin":
                Exec(rig, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ('r1', 'new-pin', 'open', 1)");
                next = SyncOutcome.ReviewList;
                break;
            case "not-joined-local":
                rig.Mode = "local";
                rig.Settings = GuardSettings.For(null);
                next = "total-recall sync init";
                break;
            case "not-joined-git":
                rig.Settings = GuardSettings.For("git@other:o/r.git");
                next = "total-recall sync join git@other:o/r.git";
                break;
            case "no-git":
                rig.PathVariable = Path.Combine(rig.Root, "no-git-here");
                next = SyncOutcome.installGit;
                break;
            case "git-too-old":
                rig.Fault = c => c.IsVersion ? FaultingGitProcess.Text("git version 2.20.0\n") : null;
                next = SyncOutcome.updateGit;
                break;
            case "format-too-new":
                StoreNewerFormatError(rig);
                next = SyncOutcome.updateTotalRecall;
                break;
            case "wrong-mode":
                rig.Mode = "cortex";
                break;
        }

        var result = await rig.Service().StatusAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(status, result.Status);
        Assert.Equal(next, result.Next);
        var facts = Assert.IsType<StatusSyncFacts>(result.Facts);
        Assert.Equal(result.Lines, SyncSetup.renderStatus(facts.Status));
        Assert.Equal(facts.Status.Sync, SyncReport.renderBlock(rig.Now, facts.Block));
    }

    [GitFact]
    public async Task Status_AfterLeave_IsNotJoined_ExitZero()
    {
        using var rig = Joined();
        Assert.Equal(0, (await rig.Service().LeaveAsync()).ExitCode);
        rig.Mode = "local";

        var result = await rig.Service().StatusAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("not-joined", result.Status);
        Assert.Equal("total-recall sync join " + Remote, result.Next);
        var facts = Assert.IsType<StatusSyncFacts>(result.Facts);
        Assert.True(facts.Status.Join.IsJoined); // the join state still says what it said
    }

    [GitFact]
    public async Task Status_WithAnUnreadableConfig_IsWrongMode_ExitZero()
    {
        using var rig = new SetupRig { LoadError = "config.toml is malformed" };

        var result = await rig.Service().StatusAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("wrong-mode", result.Status);
        Assert.Null(result.Next);
        rig.AssertNothingCreated();
    }

    [GitFact]
    public async Task Status_AfterANewerFormatStop_IsFormatTooNew()
    {
        using var rig = Joined();
        StoreNewerFormatError(rig);

        var result = await rig.Service().StatusAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("format-too-new", result.Status);
        Assert.Equal(SyncOutcome.updateTotalRecall, result.Next);
    }

    [GitFact]
    public async Task Status_Facts_HoldOnlyDisplayAddresses()
    {
        using var rig = new SetupRig { Mode = "git", Settings = GuardSettings.For("https://user:secretAAA@host/r") };
        SeedIdentity(rig, "https://user:secretBBB@host/r");
        MsSqliteConnection.ClearAllPools();

        var result = await rig.Service().StatusAsync();
        var facts = Assert.IsType<StatusSyncFacts>(result.Facts);

        Assert.Equal("not-joined", result.Status);
        Assert.NotNull(result.Next);
        Assert.DoesNotContain("secretAAA", result.Next);
        Assert.DoesNotContain("secretBBB", result.Next);
        var shown = SyncSetup.Fact.NewKnown("https://***@host/r");
        Assert.Equal(shown, facts.Status.ConfiguredRemote);
        Assert.Equal(shown, facts.Status.StoredRemote);
        Assert.Equal("https://***@host/r", facts.Block.Remote!.Value);
    }

    [GitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFacts_WithNoManifestRead_HoldNone(bool cloneWithoutGit)
    {
        using var rig = Joined();
        if (cloneWithoutGit)
        {
            var paths = rig.PathsFor(Remote);
            paths.EnsureCreated();
            Directory.CreateDirectory(Path.Combine(paths.CloneDirectory, ".git"));
            rig.PathVariable = Path.Combine(rig.Root, "no-git-here");
        }

        var local = await rig.Service().ReadLocalAsync(CancellationToken.None);

        Assert.Equal(cloneWithoutGit, local.Status.Clone.IsKnown);
        Assert.Null(local.Manifest);
    }

    // ---- review --------------------------------------------------------------------------------------------------

    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    private static void NewPin(ApplyRig rig) => rig.Apply(ApplyRig.Rec(Id, "Pin this.", sticky: true));

    private static void PinEdit(ApplyRig rig)
    {
        rig.Apply(ApplyRig.Rec(Id, "Pinned text.", minute: 10));
        rig.Scan.Store.Move(Tier.Warm, ContentType.Memory, Tier.Hot, ContentType.Memory, Id);
        rig.Scan.Pin(Id);
        rig.RunScan();
        rig.Apply(ApplyRig.Rec(Id, "A remote edit.", tier: Tier.Hot, minute: 20, stickyMinute: 10));
    }

    private static void Conflict(ApplyRig rig)
    {
        rig.Apply(ApplyRig.Rec(Id, "Base.", minute: 10));
        rig.Now = 1_780_000_000_000L; // earlier than the record stamps, so the local edit loses
        rig.Scan.Store.Update(Tier.Warm, ContentType.Memory, Id, new UpdateEntryOpts { Content = "Local edit." });
        rig.RunScan();
        rig.Apply(ApplyRig.Rec(Id, "Their edit.", minute: 20));
    }

    private static string Shown(string text) => SyncPin.shownHash(text, FSharpOption<string>.None, FSharpOption<string>.None);

    private static string ConflictShown() =>
        SyncConflict.shownHash(Some("Their edit."), Microsoft.FSharp.Collections.ListModule.OfSeq(new[] { "Local edit." }));

    [Theory]
    [InlineData("approve", "new-pin")]
    [InlineData("decline", "new-pin")]
    [InlineData("approve", "pin-edit")]
    [InlineData("decline", "pin-edit")]
    [InlineData("keep", "conflict")]
    [InlineData("swap", "conflict")]
    [InlineData("merge", "conflict")]
    [InlineData("accept", "held-delete")]
    [InlineData("restore", "held-delete")]
    public async Task Review_EachVerb_CarriesIdKindAndOutcome(string verb, string kind)
    {
        using var rig = new ApplyRig();
        var shown = "";
        switch (kind)
        {
            case "new-pin":
                NewPin(rig);
                shown = Shown("Pin this.");
                break;
            case "pin-edit":
                PinEdit(rig);
                shown = GitSyncReviews.ReadPinItem(rig.Scan.Connection, Id, "pin-edit")!.RecordHash!;
                break;
            case "conflict":
                Conflict(rig);
                shown = ConflictShown();
                break;
            default:
                rig.LocalHold(Id, Sha);
                shown = Sha;
                break;
        }

        using var service = ReviewServices.For(rig.Scan.DbPath, () => rig.Now);
        var result = verb switch
        {
            "approve" => await service.ApproveAsync(Id, kind, shown),
            "decline" => await service.DeclineAsync(Id, kind, shown),
            "keep" => await service.KeepAsync(Id, shown),
            "swap" => await service.SwapAsync(Id, shown, null),
            "merge" => await service.MergeAsync(Id, shown, "Both edits."),
            "accept" => await service.AcceptAsync(Id, shown),
            _ => await service.RestoreAsync(Id, shown),
        };

        Assert.True(result.ExitCode == 0, result.RefusalText);
        var facts = Assert.IsType<ReviewFacts>(result.Facts);
        Assert.Equal((Id, kind, false), (facts.Id, facts.Kind, facts.AlreadyDone));
        Assert.Equal(result.Lines.Skip(1), facts.Warnings);
    }

    [Fact]
    public async Task Accept_Twice_IsAlreadyDone()
    {
        using var rig = new ApplyRig();
        rig.LocalHold(Id, Sha);
        using var service = ReviewServices.For(rig.Scan.DbPath, () => rig.Now);
        Assert.False(Assert.IsType<ReviewFacts>((await service.AcceptAsync(Id, Sha)).Facts).AlreadyDone);

        var result = await service.AcceptAsync(Id, Sha);

        var facts = Assert.IsType<ReviewFacts>(result.Facts);
        Assert.Equal((Id, "held-delete", true), (facts.Id, facts.Kind, facts.AlreadyDone));
        Assert.Empty(facts.Warnings);
    }
}
