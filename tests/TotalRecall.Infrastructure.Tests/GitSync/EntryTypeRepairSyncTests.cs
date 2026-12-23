using System.Text;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;
using SyncRecordModule = TotalRecall.Core.SyncRecord;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// The entry type repair (migration 19, #256) over two machines on one local bare repository
/// (<see cref="TwoMachineRig"/>): no text edit is lost, the repaired type reaches both machines and the repository, and a
/// held pin edit stays held. A machine's memory starts as the old <c>memory_store</c> left it (column
/// <c>Preference</c>, the given type only in <c>metadata.entry_type</c>) and is repaired by running the real migration
/// again.
/// </summary>
public sealed class EntryTypeRepairSyncTests : IDisposable
{
    private const string Id = "3f9c2a7e";
    private const string SharedText = "Use bun, not npm.";
    private const string EditedText = "Use pnpm, not npm.";
    private const long Minute = 60_000;

    private readonly TwoMachineRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // ---- helpers ----

    private static CycleSummary Done(CycleOutcome outcome)
    {
        var summary = Assert.IsType<CycleOutcome.Done>(outcome).Summary;
        Assert.True(summary.Apply!.Complete);
        return summary;
    }

    private static PushSummary Pushed(CycleSummary summary) => Assert.IsType<PushOutcome.Pushed>(summary.Push).Summary;

    private static (Tier Tier, Entry Entry) Found(CycleRig machine)
    {
        foreach (var tier in new[] { Tier.Hot, Tier.Warm, Tier.Cold })
            if (machine.Pull.Store.Get(tier, ContentType.Memory, Id) is { } entry)
                return (tier, entry);
        throw new Xunit.Sdk.XunitException("the memory is not stored");
    }

    private static (string Text, string Type) Local(CycleRig machine)
    {
        var entry = Found(machine).Entry;
        return (entry.Content, SyncRecordModule.entryTypeName(entry.EntryType));
    }

    private (string Text, string Type) Remote()
    {
        var path = SyncValidation.recordPath(Id);
        var record = RecordReader.Parse(Encoding.UTF8.GetBytes(_rig.A.Push.RemoteFile(path)), path).Parsed!.Record;
        return (record.Content, SyncRecordModule.entryTypeName(record.EntryType));
    }

    private void AssertEverywhere(string text, string type)
    {
        Assert.Equal((text, type), Local(_rig.A));
        Assert.Equal((text, type), Local(_rig.B));
        Assert.Equal((text, type), Remote());
    }

    /// <summary>Puts the row back the way the old <c>memory_store</c> wrote a decision, then migrates again.</summary>
    private static void Repair(CycleRig machine)
    {
        SyncDb.Exec(machine.Pull.Connection,
            "UPDATE " + Table(machine) + " SET entry_type = 'Preference' WHERE id = '" + Id + "'");
        MigrateAgain(machine);
    }

    private static string Table(CycleRig machine)
    {
        var tier = Found(machine).Tier;
        return tier.IsHot ? "hot_memories" : tier.IsWarm ? "warm_memories" : "cold_memories";
    }

    /// <summary>Gives the row the old <c>memory_store</c>'s metadata, leaving its type column as it is, and migrates again.</summary>
    private static void MigrateAgain(CycleRig machine)
    {
        SyncDb.Exec(machine.Pull.Connection,
            "UPDATE " + Table(machine) + " SET metadata = '{\"entry_type\":\"decision\"}' WHERE id = '" + Id + "'");
        SyncDb.Exec(machine.Pull.Connection, "DELETE FROM _schema_version WHERE version >= 19");
        MigrationRunner.RunMigrations(machine.Pull.Connection);
    }

    /// <summary>The memory, still <c>preference</c>, added on A and synced to B.</summary>
    private async Task SyncedOnBoth()
    {
        _rig.Seed();
        _rig.A.Push.AddMemory(Tier.Warm, Id, SharedText);
        Done(await _rig.RunA());
        _rig.JoinB();
        Done(await _rig.RunB());
        AssertEverywhere(SharedText, "preference");
    }

    /// <summary>One more cycle of each machine pushes nothing and leaves the repository where it was.</summary>
    private async Task AssertSettled()
    {
        var head = _rig.A.Push.Remote.Head();
        _rig.A.Push.Now += Minute;
        _rig.B.Push.Now += Minute;
        Assert.IsType<PushOutcome.NothingToPush>(Done(await _rig.RunA()).Push);
        Assert.IsType<PushOutcome.NothingToPush>(Done(await _rig.RunB()).Push);
        Assert.Equal(head, _rig.A.Push.Remote.Head());
        foreach (var machine in new[] { _rig.A, _rig.B })
            Assert.Null(GitSyncRows.ReadAll(machine.Pull.Connection)[Id].ContentStamp);
    }

    // ---- tests ----

    /// <param name="repairMinutes">
    /// When B's repair is stamped, in minutes after A's text edit: a later stamp is the one that would beat the edit.
    /// </param>
    [GitTheory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task AnUnpulledRemoteTextEdit_SurvivesTheLocalRepair(int repairMinutes)
    {
        await SyncedOnBoth();
        _rig.A.Push.Now += 10 * Minute;
        _rig.A.Push.Edit(Tier.Warm, Id, new UpdateEntryOpts { Content = EditedText });
        Done(await _rig.RunA());
        Assert.Equal((EditedText, "preference"), Remote());

        Repair(_rig.B);
        Assert.Equal((SharedText, "decision"), Local(_rig.B));
        _rig.B.Push.Now = _rig.A.Push.Now + repairMinutes * Minute;
        var b = Done(await _rig.RunB());

        Assert.Equal((EditedText, "decision"), Local(_rig.B));
        Assert.Equal([Id], Pushed(b).Written);
        Assert.Null(GitSyncReviews.ReadConflictItem(_rig.B.Pull.Connection, Id));
        _rig.A.Push.Now += 20 * Minute;
        _rig.B.Push.Now += 20 * Minute;
        Done(await _rig.RunA());
        AssertEverywhere(EditedText, "decision");
        await AssertSettled();
    }

    /// <param name="editMinutes">When B's unpushed edit is stamped, in minutes after A's repair.</param>
    [GitTheory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task AnUnpushedLocalTextEdit_SurvivesAPulledRepair(int editMinutes)
    {
        await SyncedOnBoth();
        _rig.B.Push.Edit(Tier.Warm, Id, new UpdateEntryOpts { Content = EditedText });
        _rig.A.Push.Now += 10 * Minute;
        Repair(_rig.A);
        Assert.Equal([Id], Pushed(Done(await _rig.RunA())).Written);
        Assert.Equal((SharedText, "decision"), Remote());

        _rig.B.Push.Now = _rig.A.Push.Now + editMinutes * Minute;
        var b = Done(await _rig.RunB());

        Assert.Equal((EditedText, "decision"), Local(_rig.B));
        Assert.Equal([Id], Pushed(b).Written);
        Assert.Null(GitSyncReviews.ReadConflictItem(_rig.B.Pull.Connection, Id));
        _rig.A.Push.Now += 20 * Minute;
        _rig.B.Push.Now += 20 * Minute;
        Done(await _rig.RunA());
        AssertEverywhere(EditedText, "decision");
        await AssertSettled();
    }

    [GitFact]
    public async Task BothRepair_ThenAFurtherSyncOnEachPushesNothing()
    {
        await SyncedOnBoth();
        Repair(_rig.A);
        Repair(_rig.B);
        _rig.A.Push.Now += 10 * Minute;
        _rig.B.Push.Now += 11 * Minute;
        Done(await _rig.RunA());
        Done(await _rig.RunB());

        AssertEverywhere(SharedText, "decision");
        await AssertSettled();
    }

    /// <param name="remoteRepaired">Whether A's repair has reached the repository by the time B holds the edit.</param>
    [GitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHeldPinEdit_StaysHeldAndInTheRepository_AfterTheRepair(bool remoteRepaired)
    {
        var remoteType = remoteRepaired ? "decision" : "preference";
        await SyncedOnBoth();
        _rig.B.Push.Now += Minute;
        _rig.B.Push.Pin(Id);
        Assert.Equal([Id], Pushed(Done(await _rig.RunB())).Written);
        Done(await _rig.RunA());
        _rig.A.Push.Now += 2 * Minute;
        _rig.A.Push.Edit(Found(_rig.A).Tier, Id, new UpdateEntryOpts { Content = EditedText });
        Done(await _rig.RunA());
        if (remoteRepaired)
        {
            Repair(_rig.A);
            _rig.A.Push.Now += Minute;
            Done(await _rig.RunA());
        }
        Assert.Equal((EditedText, remoteType), Remote());
        _rig.B.Push.Now = _rig.A.Push.Now + Minute;
        Done(await _rig.RunB());
        Assert.Equal("open", GitSyncReviews.ReadPinItem(_rig.B.Pull.Connection, Id, "pin-edit")!.State);
        // The hold keeps the text and takes a specific type over the local preference
        Assert.Equal((SharedText, remoteType), Local(_rig.B));
        var head = _rig.A.Push.Remote.Head();

        // Deliberately a no-op on the pinned held entry: the migration skips it, so a preference stays one
        MigrateAgain(_rig.B);
        _rig.B.Push.Now += 10 * Minute;
        var b = Done(await _rig.RunB());

        Assert.IsType<PushOutcome.NothingToPush>(b.Push);
        Assert.Equal(head, _rig.A.Push.Remote.Head());
        Assert.Equal((EditedText, remoteType), Remote());
        Assert.Equal((SharedText, remoteType), Local(_rig.B));
        Assert.True(_rig.B.Pull.Store.IsSticky(ContentType.Memory, Id));
        var item = GitSyncReviews.ReadPinItem(_rig.B.Pull.Connection, Id, "pin-edit")!;
        Assert.Equal("open", item.State);

        var approved = await ReviewServices.For(_rig.B.Pull.DbPath, () => _rig.B.Push.Now).ApproveAsync(Id, "pin-edit", item.RecordHash);
        Assert.Equal(0, approved.ExitCode);
        Assert.Equal((EditedText, remoteType), Local(_rig.B));
        _rig.B.Push.Now += Minute;
        Done(await _rig.RunB());
        _rig.A.Push.Now = _rig.B.Push.Now + Minute;
        Done(await _rig.RunA());
        AssertEverywhere(EditedText, remoteType);
    }

    /// <param name="declined">Whether B declines the held edit, else B edits its pinned text while the edit is held.</param>
    [GitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APinnedTextPushedOverAHeldRepair_KeepsTheSpecificType(bool declined)
    {
        await SyncedOnBoth();
        _rig.B.Push.Now += Minute;
        _rig.B.Push.Pin(Id);
        Done(await _rig.RunB());
        Done(await _rig.RunA());
        _rig.A.Push.Now += 2 * Minute;
        _rig.A.Push.Edit(Found(_rig.A).Tier, Id, new UpdateEntryOpts { Content = EditedText });
        Repair(_rig.A);
        Done(await _rig.RunA());
        Assert.Equal((EditedText, "decision"), Remote());
        _rig.B.Push.Now = _rig.A.Push.Now + Minute;
        Done(await _rig.RunB());
        var item = GitSyncReviews.ReadPinItem(_rig.B.Pull.Connection, Id, "pin-edit")!;

        var pinned = declined ? SharedText : "Use yarn, not npm.";
        if (declined)
        {
            var answer = await ReviewServices.For(_rig.B.Pull.DbPath, () => _rig.B.Push.Now).DeclineAsync(Id, "pin-edit", item.RecordHash);
            Assert.Equal(0, answer.ExitCode);
        }
        else
        {
            _rig.B.Push.Edit(Found(_rig.B).Tier, Id, new UpdateEntryOpts { Content = pinned });
        }
        _rig.B.Push.Now += Minute;

        Assert.Equal([Id], Pushed(Done(await _rig.RunB())).Written);
        Assert.Equal((pinned, "decision"), Remote());
        Assert.Equal((pinned, "decision"), Local(_rig.B));
    }

    /// <param name="joinMinutes">When B's first sync runs, in minutes after A published the unrepaired record.</param>
    [GitTheory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task JoinAgainstUnrepairedRecords_KeepsTheRepairedType_AndPublishesIt(int joinMinutes)
    {
        _rig.Seed();
        _rig.A.Push.AddMemory(Tier.Warm, Id, SharedText);
        Done(await _rig.RunA());
        Assert.Equal((SharedText, "preference"), Remote());
        // B has the same memory already (the same id, text and creation time), and repairs it before it joins
        _rig.B.Push.AddMemory(Tier.Warm, Id, SharedText);
        Repair(_rig.B);
        Assert.Equal((SharedText, "decision"), Local(_rig.B));

        _rig.JoinB();
        _rig.B.Push.Now = _rig.A.Push.Now + joinMinutes * Minute;
        var b = Done(await _rig.RunB());

        Assert.Equal((SharedText, "decision"), Local(_rig.B));
        Assert.Equal([Id], Pushed(b).Written);
        _rig.A.Push.Now += 10 * Minute;
        _rig.B.Push.Now += 10 * Minute;
        Done(await _rig.RunA());
        AssertEverywhere(SharedText, "decision");
        await AssertSettled();
    }
}
