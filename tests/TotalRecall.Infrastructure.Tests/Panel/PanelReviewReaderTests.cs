using System.Text.Json;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Panel;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.GitSync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.Panel;

public sealed class PanelReviewReaderTests : IDisposable
{
    private const string Id = "3f9c2a7e-0000-4000-8000-000000000001";
    private const string Id2 = "3f9c2a7e-0000-4000-8000-000000000002";
    private const string Id3 = "3f9c2a7e-0000-4000-8000-000000000003";
    private const string Id4 = "3f9c2a7e-0000-4000-8000-000000000004";
    private const string Sha = "1111111111111111111111111111111111111111";

    private readonly ApplyRig _rig = new();

    public void Dispose()
    {
        _rig.Dispose();
        MsSqliteConnection.ClearAllPools();
    }

    // ---- seeding ----

    private ReviewEnvironment Env(string? dbPath = null, string? loadError = null)
    {
        var path = dbPath ?? _rig.Scan.DbPath;
        var setup = new SyncSetupEnvironment(
            path, CaseInsensitive: false, GuardSettings.For(null), "git", PathVariable: null, new GitProcess(), GitOptions: null,
            new StubProbe(() => 404), new FakeUserConfig(Path.Combine(Path.GetDirectoryName(path)!, "config.toml")),
            new HostIdentity(() => new MachineIdResult(MachineIdKind.Found, "machine-one"), path, false),
            () => DateTimeOffset.FromUnixTimeMilliseconds(_rig.Now), n => new byte[n], "9.9.9", _ => { }, Fault: null, Move: null, loadError);
        return new ReviewEnvironment(setup, () => new CountingEmbedder(), 0, 500);
    }

    private PanelReviewReader Reader(ReviewEnvironment? env = null) => new(env ?? Env());

    private void NewPin(string id = Id, string text = "Pin this.") =>
        _rig.Apply(ApplyRig.Rec(id, text, sticky: true, project: "o/r", scope: "s", writtenBy: "machine-a"));

    private void PinEdit(string id = Id, string text = "A remote edit, held.")
    {
        _rig.Apply(ApplyRig.Rec(id, "Pinned text.", minute: 10));
        _rig.Scan.Store.Move(Tier.Warm, ContentType.Memory, Tier.Hot, ContentType.Memory, id);
        _rig.Scan.Pin(id);
        _rig.RunScan();
        _rig.Apply(ApplyRig.Rec(id, text, tier: Tier.Hot, project: "o/r", scope: "s", minute: 20, stickyMinute: 10, writtenBy: "machine-a"));
    }

    private void Conflict(string id = Id, string theirs = "Their edit.", string mine = "My edit.")
    {
        _rig.Apply(ApplyRig.Rec(id, "Use bun, not npm.", minute: 10, writtenBy: ApplyRig.OtherMachine));
        _rig.Now = 1_800_000_000_000L;
        _rig.Scan.Store.Update(Tier.Warm, ContentType.Memory, id, new UpdateEntryOpts { Content = mine });
        _rig.RunScan();
        _rig.Apply(ApplyRig.Rec(id, theirs, minute: 20, writtenBy: ApplyRig.OtherMachine));
    }

    /// <summary>An active row marked as held back; the row is made when the id has none.</summary>
    private void Block(string id, string reason = "secret-detected")
    {
        var rows = _rig.Scan.Rows();
        var row = rows.TryGetValue(id, out var existing)
            ? existing
            : new GitSyncRow(id, SyncMerge.RowState.Active, null, null, null, null, null, null, null, null, null, null, null, null, null);
        GitSyncRows.Write(_rig.Scan.Connection, row with { BlockedReason = reason, BlockedHash = "x" });
    }

    private void Add(string id, string content, IReadOnlyList<string>? tags = null, Tier? tier = null) =>
        _rig.Scan.Store.Insert(tier ?? Tier.Warm, ContentType.Memory,
            new InsertEntryOpts(Content: content, Tags: tags, Id: id, CreatedAt: 1_700_000_000_000L));

    private PanelReviewDetail Show(string id) => Reader().Show(id);

    private PanelHeldBack HeldBack(string id) => Show(id).HeldBack!;

    private PanelReviewItem Single() => Assert.Single(Reader().List()!);

    // ---- the list ----

    [Fact]
    public void List_NewPin_HasTheFactsAndThePreview()
    {
        NewPin(text: "\n\nPin this.\nMore.");

        var item = Single();

        var listed = Assert.Single(new ReviewService(Env()).List().Items);
        Assert.Equal(new PanelReviewItem("new-pin", Id, "open", null, listed.ArrivedAt, null, "Pin this."), item);
    }

    [Theory]
    [InlineData("remote")]
    [InlineData("local")]
    public void List_HeldDelete_HasItsDirection(string direction)
    {
        if (direction == "remote")
            _rig.RemoteHold(Id, "Kept here.");
        else
            _rig.LocalHold(Id, Sha, "Deleted here.");

        var item = Single();

        Assert.Equal(("held-delete", direction, direction == "remote" ? "Kept here." : "Deleted here."),
            (item.Kind, item.Direction, item.Preview));
    }

    [Fact]
    public void List_ReviewItemsFirstInReviewListOrder_ThenHeldBackById()
    {
        NewPin(Id2);
        Conflict(Id);
        Add(Id4, "Four.");
        Add(Id3, "Three.");
        Block(Id4);
        Block(Id3, "too-large");

        var items = Reader().List()!;

        Assert.Equal(
            [("conflict", Id), ("new-pin", Id2), ("held-back", Id3), ("held-back", Id4)],
            items.Select(i => (i.Kind, i.Id)));
        Assert.Equal(new PanelReviewItem("held-back", Id3, null, null, null, "too-large", "Three."), items[2]);
    }

    [Fact]
    public void List_TwoRowsForOneId()
    {
        Conflict();
        Block(Id);

        Assert.Equal([("conflict", Id), ("held-back", Id)], Reader().List()!.Select(i => (i.Kind, i.Id)));
        var detail = Show(Id);
        Assert.Equal("conflict", Assert.Single(detail.Reviews!).Kind);
        Assert.Equal("My edit.", detail.HeldBack!.Text);
    }

    [Fact]
    public void List_PinEditAndConflict_HaveTheStateAndThePreview()
    {
        PinEdit(Id);
        Conflict(Id2);

        var items = Reader().List()!;

        Assert.Equal(
            [("pin-edit", Id, "open", "A remote edit, held."), ("conflict", Id2, "open", "My edit.")],
            items.Select(i => (i.Kind, i.Id, i.State!, i.Preview!)));
    }

    [Fact]
    public void CorruptDatabase_IsNotRead()
    {
        var dir = Path.Combine(_rig.Scan.Dir, "corrupt");
        Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "total-recall.db");
        File.WriteAllText(db, "this is not a database, only some text that is long enough to be read as a header\n");
        var reader = Reader(Env(db));

        Assert.Null(reader.List());
        Assert.Equal(new PanelReviewDetail(null, null), reader.Show(Id));
    }

    [Fact]
    public void LockedDatabase_IsGivenUpInsideThePanelsLimit()
    {
        var dir = Path.Combine(_rig.Scan.Dir, "locked");
        Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "total-recall.db");
        using var writer = SyncDb.OpenMigrated(db);
        Execute(writer, "PRAGMA journal_mode = WAL");
        Execute(writer, "CREATE TABLE lock_probe (x)");
        Execute(writer, "PRAGMA locking_mode = EXCLUSIVE");
        Execute(writer, "INSERT INTO lock_probe VALUES (1)"); // the exclusive lock is taken here and kept
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Assert.Null(Reader(Env(db)).List());

        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(12));
    }

    private static void Execute(MsSqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void List_PreviewIsCutAt60_WithoutSplittingASurrogate()
    {
        Add(Id, new string('a', 59) + "\U0001F600tail");
        Block(Id);

        Assert.Equal(new string('a', 59), Single().Preview);
    }

    [Fact]
    public void List_PreviewPastThePinnedCap()
    {
        Add(Id, new string('\n', 600) + "late line");
        _rig.RemoteHold(Id2, new string('\n', 600) + "held late");
        Block(Id);

        Assert.Equal(["held late", "late line"], Reader().List()!.Select(i => i.Preview));
    }

    [Fact]
    public void List_PreviewOfNewlinesAndControlsOnly_IsEmpty_AndTheMarksAreRemoved()
    {
        Add(Id, "\n\u0007\n\u200E\u200F\u061C\n");
        Add(Id2, "a\u200Eb\u200Fc\u061Cd");
        Block(Id);
        Block(Id2);

        Assert.Equal(["", "abcd"], Reader().List()!.Select(i => i.Preview));
    }

    [Fact]
    public void List_MoreThanTwentyHeldBack_AreAllListed()
    {
        for (var i = 0; i < 25; i++)
        {
            Add($"m{i:00}", "text");
            Block($"m{i:00}");
        }

        Assert.Equal(25, Reader().List()!.Count);
    }

    [Fact]
    public void List_LoadError_IsNotRead()
    {
        var reader = Reader(Env(loadError: "no config"));

        Assert.Null(reader.List());
        Assert.Equal(new PanelReviewDetail(null, null), reader.Show(Id));
        Assert.Equal("{\"items\":null}", PanelReviewReader.ToJson(reader.List()));
        Assert.Equal("{\"reviews\":null,\"heldBack\":null}", PanelReviewReader.ToJson(reader.Show(Id)));
    }

    [Fact]
    public void MissingDatabase_IsEmpty_AndNothingIsCreated()
    {
        var dir = Path.Combine(_rig.Scan.Dir, "none");
        var reader = Reader(Env(Path.Combine(dir, "total-recall.db")));

        Assert.Equal("{\"items\":[]}", PanelReviewReader.ToJson(reader.List()));
        Assert.Equal("{\"reviews\":[],\"heldBack\":null}", PanelReviewReader.ToJson(reader.Show(Id)));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void NeitherForm_CreatesOrChangesAFile()
    {
        var dir = Path.Combine(_rig.Scan.Dir, "closed");
        Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "total-recall.db");
        using (var conn = SyncDb.OpenMigrated(db))
        {
            new SqliteStore(conn).Insert(Tier.Warm, ContentType.Memory,
                new InsertEntryOpts(Content: "held", Id: Id, CreatedAt: 1_700_000_000_000L));
            GitSyncRows.Write(conn, new GitSyncRow(
                Id, SyncMerge.RowState.Active, null, null, null, null, null, null, null, null, null, null, "x", "secret-detected", null));
        }
        MsSqliteConnection.ClearAllPools();
        var before = Files(dir);

        Assert.Single(Reader(Env(db)).List()!);
        Assert.Equal("shown", Reader(Env(db)).Show(Id).HeldBack!.State);

        Assert.Equal(before, Files(dir));
    }

    private static List<string> Files(string dir) =>
        Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(p => p + " " + (File.Exists(p) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p))) : "dir"))
            .ToList();

    // ---- show: review items ----

    [Fact]
    public void Show_NewPin()
    {
        NewPin();
        var listed = Assert.Single(new ReviewService(Env()).List().Items);

        var detail = Show(Id);

        var review = Assert.Single(detail.Reviews!);
        Assert.Null(detail.HeldBack);
        Assert.Equal(("new-pin", "open", listed.ShownHash, "machine-a", "o/r", "s", false, false),
            (review.Kind, review.State, review.Hash, review.Machine, review.Project, review.Scope, review.Unreadable, review.TooLong));
        Assert.NotNull(review.Hash);
        Assert.Equal([new PanelReviewText("local entry", null, null, null, null, "Pin this.")], review.Texts);
    }

    [Fact]
    public void Show_PinEdit_HasTheHeldAndThePinnedText()
    {
        PinEdit();

        var review = Assert.Single(Show(Id).Reviews!);

        Assert.Equal("pin-edit", review.Kind);
        Assert.Equal(Assert.Single(new ReviewService(Env()).List().Items).ShownHash, review.Hash);
        Assert.Equal(
            [("repository record", "A remote edit, held."), ("pinned here", "Pinned text.")],
            review.Texts.Select(t => (t.Source, t.Text!)));
    }

    [Fact]
    public void Show_Conflict_NumbersTheLosers_AndAnswersWithTheHash()
    {
        Conflict();

        var review = Assert.Single(Show(Id).Reviews!);

        Assert.Equal("conflict", review.Kind);
        Assert.False(review.Unreadable);
        Assert.Equal("local entry", review.Texts[0].Source);
        var loser = review.Texts[1];
        Assert.Equal("loser", loser.Source);
        Assert.Equal(1, loser.Loser);
        Assert.NotNull(loser.Side);
        Assert.NotNull(loser.Text);
        Assert.Equal(Assert.Single(new ReviewService(Env()).List().Items).ShownHash, review.Hash);
    }

    [Fact]
    public void Show_ConflictUnderAHeldDeletion_HasNoTextAndIsNotUnreadable()
    {
        Conflict();
        _rig.Scan.Store.Delete(Tier.Warm, ContentType.Memory, Id);
        _rig.SeedHeld(Id, "local", "unproven", Sha);

        var review = Show(Id).Reviews!.Single(r => r.Kind == "conflict");

        Assert.False(review.Unreadable);
        Assert.Equal(("held deletion", (string?)null), (review.Texts[0].Source, review.Texts[0].Text));
        Assert.Null(Reader().List()!.Single(i => i.Kind == "conflict").Preview);
    }

    [Fact]
    public void Show_HeldDeletes()
    {
        _rig.LocalHold(Id, Sha);

        var review = Assert.Single(Show(Id).Reviews!);

        Assert.Equal(("held-delete", "local", "unproven", Sha), (review.Kind, review.Direction, review.Cause, review.Hash));
        Assert.Equal([new PanelReviewText("repository record", null, null, null, null, "Deleted here.")], review.Texts);
    }

    [Fact]
    public void Show_UnreadableText()
    {
        _rig.RemoteHold(Id);
        Add(Id, "twice", tier: Tier.Cold);

        var review = Assert.Single(Show(Id).Reviews!);

        Assert.True(review.Unreadable);
        Assert.Null(Assert.Single(review.Texts).Text);
        Assert.Null(Single().Preview);
    }

    [Fact]
    public void Show_TooLongTexts_AreAllNull()
    {
        Conflict(mine: new string('a', 30_000), theirs: new string('b', 30_001));

        var review = Assert.Single(Show(Id).Reviews!);

        Assert.True(review.TooLong);
        Assert.False(review.Unreadable);
        Assert.All(review.Texts, t => Assert.Null(t.Text));
    }

    [Fact]
    public void Show_CleansTheMarksFromATextAndKeepsOtherLines()
    {
        _rig.RemoteHold(Id, "a\u200Eb\r\nc\u061C");

        Assert.Equal("ab\nc", Assert.Single(Assert.Single(Show(Id).Reviews!).Texts).Text);
    }

    [Fact]
    public void Show_UnknownId_IsEmpty()
    {
        NewPin();

        var detail = Show(Id2);

        Assert.Empty(detail.Reviews!);
        Assert.Null(detail.HeldBack);
    }

    // ---- show: held back ----

    [Fact]
    public void HeldBack_Shown_CarriesTheSecretKey()
    {
        Add(Id, "line one\r\nline two", ["b", "a"]);
        Block(Id);

        var held = HeldBack(Id);

        var view = Assert.IsType<LocalRead.Present>(LocalEntryReader.Read(
            t => _rig.Scan.Store.Get(t, ContentType.Memory, Id), () => false)).View;
        Assert.Equal(("secret-detected", "shown", "line one\nline two"), (held.Reason, held.State, held.Text));
        Assert.Equal(["a", "b"], held.Tags);
        Assert.Equal(SyncSecret.secretKey(view.Content, view.Tags), held.Hash);
    }

    [Theory]
    [InlineData("a text", "ta\u200Eg")]
    [InlineData("be\u0007ll", "tag")]
    [InlineData("LONG", "tag")]
    public void HeldBack_NotShown(string content, string tag)
    {
        Add(Id, content == "LONG" ? new string('a', 60_001) : content, [tag]);
        Block(Id);

        var held = HeldBack(Id);

        Assert.Equal("not-shown", held.State);
        Assert.Null(held.Text);
        Assert.Null(held.Project);
        Assert.Null(held.Scope);
        Assert.Null(held.Hash);
        Assert.Empty(held.Tags);
    }

    [Fact]
    public void HeldBack_AMarkInTheProject_IsNotShown()
    {
        _rig.Scan.Store.Insert(Tier.Warm, ContentType.Memory,
            new InsertEntryOpts(Content: "a text", Id: Id, Project: "o/\u200Er", CreatedAt: 1_700_000_000_000L));
        Block(Id);

        var held = HeldBack(Id);

        Assert.Equal(("not-shown", (string?)null, (string?)null), (held.State, held.Text, held.Project));
    }

    [Fact]
    public void HeldBack_Gone()
    {
        Block(Id);

        Assert.Equal("gone", HeldBack(Id).State);
        Assert.Null(HeldBack(Id).Hash);
        Assert.Null(Single().Preview);
    }

    [Fact]
    public void HeldBack_Unreadable_WhenInTwoTiers()
    {
        Add(Id, "one");
        Add(Id, "two", tier: Tier.Cold);
        Block(Id);

        var held = HeldBack(Id);

        Assert.Equal("unreadable", held.State);
        Assert.Null(held.Text);
        Assert.Null(held.Hash);
        Assert.Null(Single().Preview);
    }

    // ---- answering with what was shown ----

    [Fact]
    public async Task AnsweringWithTheShownHash_RemovesTheItem()
    {
        NewPin();
        var hash = Assert.Single(Show(Id).Reviews!).Hash;
        var service = ReviewServices.For(_rig.Scan.DbPath, () => _rig.Now);

        var result = await service.ApproveAsync(Id, "new-pin", hash);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(Reader().List()!);
    }

    [Fact]
    public void Json_HasTheExactShape()
    {
        var list = PanelReviewReader.ToJson([new PanelReviewItem("held-back", "i\"d", null, null, null, "too-large", "p")]);
        using var doc = JsonDocument.Parse(list);

        Assert.Equal(
            "{\"items\":[{\"kind\":\"held-back\",\"id\":\"i\\\"d\",\"state\":null,\"direction\":null,\"arrivedAt\":null,\"reason\":\"too-large\",\"preview\":\"p\"}]}",
            list);
        Assert.Equal(
            "{\"reviews\":[{\"kind\":\"conflict\",\"state\":\"open\",\"direction\":null,\"cause\":null,\"hash\":\"h\",\"machine\":null,\"project\":null,"
            + "\"scope\":null,\"unreadable\":false,\"tooLong\":false,\"texts\":[{\"source\":\"loser\",\"loser\":1,\"side\":\"local\",\"machine\":\"m\","
            + "\"stamp\":null,\"text\":\"t\"}]}],\"heldBack\":{\"reason\":\"r\",\"state\":\"shown\",\"text\":\"x\",\"tags\":[\"a\",\"b\"],"
            + "\"project\":null,\"scope\":\"s\",\"hash\":\"k\"}}",
            PanelReviewReader.ToJson(new PanelReviewDetail(
                [new PanelReview("conflict", "open", null, null, "h", null, null, null, false, false,
                    [new PanelReviewText("loser", 1, "local", "m", null, "t")])],
                new PanelHeldBack("r", "shown", "x", ["a", "b"], null, "s", "k"))));
    }
}
