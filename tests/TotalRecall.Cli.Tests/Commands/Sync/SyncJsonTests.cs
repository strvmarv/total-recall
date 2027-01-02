using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Sync;
using TotalRecall.Cli.Tests.Commands;
using TotalRecall.Cli.Tests.Commands.Transcripts;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Tests.GitSync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Cli.Tests.Commands.Sync;

/// <summary><c>--json</c> on every <c>sync</c> command (#401): one object, the fields of the table, the exit code.</summary>
[Collection("ConsoleCapture")]
public sealed class SyncJsonTests : SyncCommandRig
{
    private static readonly string[] CommonFields = ["status", "command", "next", "message"];

    // ---- helpers --------------------------------------------------------------------------------------------------

    /// <summary>Standard output as one object on one line, with the four common fields.</summary>
    private JsonElement JsonOf()
    {
        var lines = Out.Replace("\r\n", "\n").Split('\n');
        Assert.True(lines.Length == 2 && lines[1].Length == 0, $"not one line: {Out}\nerr: {Err}");
        var element = JsonDocument.Parse(lines[0]).RootElement.Clone();
        Assert.Equal(JsonValueKind.Object, element.ValueKind);
        foreach (var field in CommonFields)
            Assert.True(element.TryGetProperty(field, out _), $"no {field}: {Out}");
        return element;
    }

    private static string? Text(JsonElement element, string name) => element.GetProperty(name).GetString();

    private static string[] Names(JsonElement element) => [.. element.EnumerateObject().Select(p => p.Name)];

    private static void AssertFields(JsonElement element, params string[] fields) =>
        Assert.Equal(CommonFields.Concat(fields).Order(StringComparer.Ordinal), Names(element).Order(StringComparer.Ordinal));

    private static void AssertNull(JsonElement element, params string[] fields)
    {
        foreach (var field in fields)
            Assert.Equal(JsonValueKind.Null, element.GetProperty(field).ValueKind);
    }

    private static string[] FieldsOf(string command) => command switch
    {
        "init" or "join" => ["account", "repository", "branch", "machineId", "warnings", "firstSync"],
        "now" => NowFieldNames,
        "status" =>
        [
            "mode", "git", "configuredRemote", "configuredBranch", "recordedRemote", "repositoryId", "machineId",
            "hostCheck", "joinState", "clone", "blocked", "sync",
        ],
        "leave" => ["changed"],
        "unblock" => ["id", "secretsFound", "warnings"],
        "review list" or "review show" or "review accept-deletions" or "review restore-deletions" => ["items"],
        "review" => [],
        "doctor" => ["git", "gh", "mode", "join", "host", "repository", "auth", "lock", "clone"],
        _ => ["id", "kind", "outcome", "warnings"],
    };

    private static readonly string[] NowFieldNames =
    [
        "counts", "cloned", "nothingNew", "push", "pushedCommit", "guardTripped", "historyProven", "mayBePublished",
        "clonedAgain", "waiting",
    ];

    /// <summary>The registry with <c>init</c> and <c>join</c> given a <c>gh</c>, an embedder and a token.</summary>
    private static void UseSetup(IGhClient? gh = null, CancellationToken token = default)
    {
        Func<IGhClient?> look = () => gh;
        CliApp.SetRegistryForTestsInternal(CliApp.GetRegistryForTestsInternal()
            .Select(c => c switch
            {
                InitCommand => new InitCommand(() => new FakeEmbedder(), token) { Gh = look },
                JoinCommand => new JoinCommand(() => new FakeEmbedder(), token) { Gh = look },
                _ => c,
            })
            .ToList());
    }

    private static void UseNow(CancellationToken token = default) =>
        CliApp.SetRegistryForTestsInternal(CliApp.GetRegistryForTestsInternal()
            .Select(c => c is NowCommand ? new NowCommand(() => new FakeEmbedder(), token) : c)
            .ToList());

    private static void UseReview(bool terminal) =>
        CliApp.SetRegistryForTestsInternal(CliApp.GetRegistryForTestsInternal()
            .Select(c => c is ReviewCommand ? new ReviewCommand(() => terminal) : c)
            .ToList());

    private void WriteConfig(string text)
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(ConfigPath, text);
    }

    private void GitModeConfig(string remote) =>
        WriteConfig($"[storage]\nmode = \"git\"\n\n[git_sync]\nremote = \"{remote.Replace("\\", "\\\\")}\"\nbranch = \"main\"\n");

    /// <summary>A bare repository whose <c>main</c> holds one commit with these files.</summary>
    private string RepositoryWith(params (string Path, string Text)[] files)
    {
        var remote = MakeBareRepository();
        var work = CloneOf(remote);
        foreach (var (path, text) in files)
            File.WriteAllText(Path.Combine(work, path), text);
        Commit(work);
        return remote;
    }

    private string CloneOf(string remote)
    {
        var work = Path.Combine(Root, "work-" + Guid.NewGuid().ToString("N"));
        Git("clone", "-q", remote, work);
        return work;
    }

    private static void Commit(string work)
    {
        Git("-C", work, "add", "-A");
        Git("-C", work, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "seed");
        Git("-C", work, "push", "-q", "origin", "HEAD:main");
    }

    private static void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using (var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(ConfigLoader.GetDbPath(), pooling: false))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
                cmd.Parameters.AddWithValue(name, value);
            cmd.ExecuteNonQuery();
        }
        MsSqliteConnection.ClearAllPools();
    }

    private static void Edit(string id, Tier tier, string text)
    {
        using (var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(ConfigLoader.GetDbPath(), pooling: false))
            new SqliteStore(conn).Update(tier, ContentType.Memory, id, new UpdateEntryOpts { Content = text });
        MsSqliteConnection.ClearAllPools();
    }

    // ---- usage --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("init", "init", "--url")]
    [InlineData("init", "init", "--url=https://user:SECRET@host/o/r")]
    [InlineData("join", "join")]
    [InlineData("join", "join", "a", "https://SECRET@host/o/r")]
    [InlineData("leave", "leave", "SECRET")]
    [InlineData("now", "now", "SECRET")]
    [InlineData("status", "status", "SECRET")]
    [InlineData("unblock", "unblock")]
    [InlineData("unblock", "unblock", "a", "SECRET")]
    [InlineData("review", "review")]
    [InlineData("doctor", "doctor", "--name")]
    [InlineData("doctor", "doctor", "SECRET")]
    [InlineData("review", "review", "SECRET")]
    [InlineData("review list", "review", "list", "SECRET")]
    [InlineData("review show", "review", "show")]
    [InlineData("review accept", "review", "accept")]
    [InlineData("review restore", "review", "restore")]
    [InlineData("review approve", "review", "approve", "a")]
    [InlineData("review decline", "review", "decline", "a")]
    [InlineData("review keep", "review", "keep", "a")]
    [InlineData("review swap", "review", "swap", "a")]
    [InlineData("review merge", "review", "merge", "a")]
    [InlineData("review accept-deletions", "review", "accept-deletions")]
    [InlineData("review restore-deletions", "review", "restore-deletions")]
    [InlineData("review accept-deletions", "review", "accept-deletions", "--all")]
    [InlineData("review restore-deletions", "review", "restore-deletions", "--all")]
    public async Task EveryCommand_OnAUsageError_WritesOneObject_ExitTwo(string command, params string[] args)
    {
        UseReview(terminal: false);

        var code = await Run([.. args, "--json"]);

        Assert.Equal(2, code);
        var json = JsonOf();
        Assert.Equal("usage", Text(json, "status"));
        Assert.Equal(command, Text(json, "command"));
        AssertFields(json, FieldsOf(command));
        AssertNull(json, [.. FieldsOf(command), "next"]);
        Assert.False(string.IsNullOrEmpty(Text(json, "message")));
        Assert.Contains("Usage: total-recall sync", Err);
        Assert.Contains("--json", Err);
        Assert.DoesNotContain("SECRET", Out + Err);
        Assert.False(Directory.Exists(DataDir));
    }

    // ---- refusals -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("cortex", "init", "wrong-mode", "init", "--url", "git@example.invalid:o/r")]
    [InlineData("cortex", "join", "wrong-mode", "join", "git@example.invalid:o/r")]
    [InlineData("cortex", "now", "wrong-mode", "now")]
    [InlineData("broken", "leave", "failed", "leave")]
    [InlineData("broken", "unblock", "failed", "unblock", "3f9c2a7e")]
    [InlineData("", "unblock", "unknown-entry", "unblock", "3f9c2a7e")]
    [InlineData("broken", "review list", "failed", "review", "list")]
    [InlineData("broken", "review show", "failed", "review", "show", "a")]
    [InlineData("broken", "review accept", "failed", "review", "accept", "a")]
    [InlineData("broken", "review restore", "failed", "review", "restore", "a")]
    [InlineData("", "review approve", "no-pin-item", "review", "approve", "a", "--shown", "deadbeef")]
    [InlineData("", "review decline", "no-pin-item", "review", "decline", "a", "--shown", "deadbeef")]
    [InlineData("", "review keep", "no-conflict-item", "review", "keep", "a", "--shown", "deadbeef")]
    [InlineData("", "review swap", "no-conflict-item", "review", "swap", "a", "--shown", "deadbeef")]
    [InlineData("broken", "review accept-deletions", "failed", "review", "accept-deletions", "--all")]
    [InlineData("broken", "review restore-deletions", "failed", "review", "restore-deletions", "--all")]
    public async Task EveryCommand_OnARefusal_WritesOneObject_WithTheTextExitCode(
        string config, string command, string status, params string[] args)
    {
        UseReview(terminal: true);
        if (config == "cortex")
            WriteConfig("[storage]\nmode = \"cortex\"\n");
        if (config == "broken")
            WriteConfig("[storage\nmode = ");
        var textCode = await Run(args);
        var textErr = Err;

        var code = await Run([.. args, "--json"]);

        Assert.NotEqual(0, code);
        Assert.Equal(textCode, code);
        var json = JsonOf();
        Assert.Equal(status, Text(json, "status"));
        Assert.Equal(command, Text(json, "command"));
        AssertFields(json, FieldsOf(command));
        Assert.Contains($"refused: {status}: {Text(json, "message")}", Err);
        Assert.Contains($"refused: {status}: ", textErr);
        if (command == "unblock")
        {
            Assert.Equal("3f9c2a7e", Text(json, "id"));
            AssertNull(json, "secretsFound", "warnings");
        }
        else if (command == "now")
        {
            AssertNull(json, NowFieldNames);
        }
        else if (command is "init" or "join")
        {
            AssertNull(json, "account", "warnings", "firstSync");
        }
        else
        {
            AssertNull(json, FieldsOf(command));
        }
    }

    // ---- each status ----------------------------------------------------------------------------------------------

    [GitAvailableTheory]
    [InlineData("ok", 0)]
    [InlineData("deletions-held", 3)]
    [InlineData("usage", 2)]
    [InlineData("wrong-mode", 1)]
    [InlineData("bad-remote", 1)]
    [InlineData("bad-branch", 1)]
    [InlineData("repo-exists", 6)]
    [InlineData("not-empty", 1)]
    [InlineData("nothing-to-join", 1)]
    [InlineData("not-a-sync-repo", 1)]
    [InlineData("invalid-manifest", 1)]
    [InlineData("format-too-new", 4)]
    [InlineData("not-joined", 5)]
    [InlineData("already-set-up", 1)]
    [InlineData("no-gh", 1)]
    [InlineData("needs-auth", 7)]
    [InlineData("unreachable", 1)]
    [InlineData("cancelled", 1)]
    [InlineData("busy", 1)]
    [InlineData("failed", 1)]
    [InlineData("unknown-entry", 1)]
    [InlineData("unreadable-entry", 1)]
    [InlineData("not-blocked", 1)]
    [InlineData("changed-since-blocked", 1)]
    [InlineData("no-held-item", 1)]
    [InlineData("edited-locally", 1)]
    [InlineData("shown-hash-required", 1)]
    [InlineData("no-pin-item", 1)]
    [InlineData("over-pin-cap", 1)]
    [InlineData("unshowable-text", 1)]
    [InlineData("no-conflict-item", 1)]
    [InlineData("unknown-loser", 1)]
    [InlineData("bad-merge-text", 1)]
    [InlineData("stale-item", 1)]
    public async Task EachReachableStatus_HasItsExitCode_AndNext(string status, int exitCode)
    {
        UseSetup();
        UseNow();
        using var held = new CancellationTokenSource();
        IDisposable? heldLock = null;
        string[] args = [];
        string? next = null;
        switch (status)
        {
            case "ok":
                args = ["leave"];
                break;
            case "deletions-held":
                await SetUpWithAPinnedMemoryRemovedRemotely();
                args = ["now"];
                next = SyncOutcome.ReviewList;
                break;
            case "usage":
                args = ["now", "x"];
                break;
            case "wrong-mode":
                WriteConfig("[storage]\nmode = \"cortex\"\n");
                args = ["now"];
                break;
            case "bad-remote":
                args = ["init", "--url", "https://user:pw@host/o/r"];
                break;
            case "bad-branch":
                args = ["init", "--url", MakeBareRepository(), "--branch", "a..b"];
                break;
            case "repo-exists":
                UseSetup(new FakeGh().Present(true));
                args = ["init"];
                next = "total-recall sync init --use-existing";
                break;
            case "not-empty":
            {
                var remote = MakeBareRepository();
                var work = CloneOf(remote);
                File.WriteAllText(Path.Combine(work, "a.txt"), "a");
                Git("-C", work, "add", "-A");
                Git("-C", work, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "seed");
                Git("-C", work, "push", "-q", "origin", "HEAD:other");
                args = ["init", "--url", remote];
                next = "use an empty repository with --url";
                break;
            }
            case "nothing-to-join":
            {
                var remote = MakeBareRepository();
                args = ["join", remote];
                next = SyncOutcome.initUrlNext(remote, null);
                break;
            }
            case "not-a-sync-repo":
                args = ["join", RepositoryWith(("a.txt", "a"))];
                break;
            case "invalid-manifest":
                args = ["join", RepositoryWith(("manifest.json", "not json"))];
                break;
            case "format-too-new":
                args = ["join", RepositoryWith(("manifest.json", "{\"format\":\"total-recall/v2\"}"))];
                next = SyncOutcome.updateTotalRecall;
                break;
            case "not-joined":
                GitModeConfig("git@example.invalid:o/r.git");
                args = ["now"];
                next = "total-recall sync join git@example.invalid:o/r.git";
                break;
            case "already-set-up":
                GitModeConfig("git@example.invalid:o/r.git");
                args = ["init", "--name", "other"];
                next = "this machine is already set up for git sync: `total-recall sync status` shows the repository; to set up another one, run `total-recall sync leave` first";
                break;
            case "no-gh":
                args = ["init"];
                next = SyncOutcome.noGhNext(null, null, false);
                break;
            case "needs-auth":
                UseSetup(new FakeGh { Login = FakeGh.Fail<string>(GhFailure.NotSignedIn) });
                args = ["init"];
                next = SyncOutcome.ghSignInNext(null, null, false);
                break;
            case "unreachable":
                args = ["init", "--url", Path.Combine(Root, "nowhere.git")];
                break;
            case "cancelled":
                Assert.Equal(0, await Run("init", "--url", MakeBareRepository(), "--no-sync"));
                held.Cancel();
                UseNow(held.Token);
                args = ["now"];
                break;
            case "busy":
            {
                Assert.Equal(0, await Run("init", "--url", MakeBareRepository(), "--no-sync"));
                var paths = GitSyncPaths.ForDatabase(ConfigLoader.GetDbPath(), OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
                heldLock = await SyncLock.TryAcquireAsync(paths.LockPath, TimeSpan.FromSeconds(1), CancellationToken.None);
                Assert.NotNull(heldLock);
                args = ["leave"];
                break;
            }
            case "failed":
                WriteConfig("[storage\nmode = ");
                args = ["leave"];
                break;
            case "unknown-entry":
                args = ["unblock", "3f9c2a7e"];
                break;
            case "unreadable-entry":
                BlockedMemory("3f9c2a7e");
                using (var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(ConfigLoader.GetDbPath(), pooling: false))
                    new SqliteStore(conn).Insert(Tier.Cold, ContentType.Memory, new InsertEntryOpts(Content: "again", Id: "3f9c2a7e"));
                args = ["unblock", "3f9c2a7e"];
                break;
            case "not-blocked":
                BlockedMemory("3f9c2a7e");
                Assert.Equal(0, await Run("unblock", "3f9c2a7e"));
                args = ["unblock", "3f9c2a7e"];
                break;
            case "changed-since-blocked":
                BlockedMemory("3f9c2a7e");
                Edit("3f9c2a7e", Tier.Warm, "something else");
                args = ["unblock", "3f9c2a7e"];
                break;
            case "no-held-item":
                args = ["review", "accept", "a1111111"];
                break;
            case "edited-locally":
                SeedHolds(Remote("a1111111"));
                Edit("a1111111", Tier.Warm, "edited here");
                args = ["review", "accept", "a1111111"];
                break;
            case "shown-hash-required":
                SeedHolds(Local("b2222222") with { Hash = null });
                args = ["review", "accept", "b2222222"];
                break;
            case "no-pin-item":
                args = ["review", "approve", PinA, "--shown", "deadbeef"];
                break;
            case "over-pin-cap":
            {
                var pin = new Pin(PinA, "new-pin", new string('x', 600));
                SeedPins(pin);
                args = ["review", "approve", PinA, "--shown", pin.Hash];
                break;
            }
            case "unshowable-text":
            {
                var pin = new Pin(PinA, "new-pin", "bell\u0007");
                SeedPins(pin);
                args = ["review", "approve", PinA, "--shown", pin.Hash];
                break;
            }
            case "no-conflict-item":
                args = ["review", "keep", ConflictA, "--shown", "deadbeef"];
                break;
            case "unknown-loser":
            {
                var conflict = TwoLoserConflict();
                SeedConflicts(conflict);
                args = ["review", "swap", ConflictA, "--shown", conflict.Hash];
                break;
            }
            case "bad-merge-text":
            {
                var conflict = TwoLoserConflict();
                SeedConflicts(conflict);
                args = ["review", "merge", ConflictA, "--shown", conflict.Hash, "--text-file", WriteTextFile([])];
                break;
            }
            case "stale-item":
                SeedHolds(Local("b2222222"));
                args = ["review", "accept", "b2222222", "--shown", "deadbeef"];
                break;
            default:
                Assert.Fail("no case for " + status);
                break;
        }

        var code = await Run([.. args, "--json"]);
        heldLock?.Dispose();

        Assert.True(code == exitCode, $"exit {code}; out: {Out}; err: {Err}");
        var json = JsonOf();
        Assert.Equal(status, Text(json, "status"));
        Assert.Equal(next, Text(json, "next"));
        Assert.Equal(exitCode, SyncOutcome.exitCodeOf(status));
    }

    /// <summary>A joined machine whose synced, pinned memory another machine removed: the next sync holds the deletion.</summary>
    private async Task SetUpWithAPinnedMemoryRemovedRemotely()
    {
        var remote = MakeBareRepository();
        StoreAMemory();
        Assert.Equal(0, await Run("init", "--url", remote));
        Execute("UPDATE warm_memories SET id = id"); // the memory is in the warm tier
        using (var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(ConfigLoader.GetDbPath(), pooling: false))
        {
            var store = new SqliteStore(conn);
            var id = Assert.Single(store.List(Tier.Warm, ContentType.Memory)).Id;
            store.Move(Tier.Warm, ContentType.Memory, Tier.Hot, ContentType.Memory, id);
            store.SetSticky(ContentType.Memory, id, true);
        }
        MsSqliteConnection.ClearAllPools();
        Assert.Equal(0, await Run("now"));
        var work = CloneOf(remote);
        var records = Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar)
                        && Path.GetFileName(f) is not ("manifest.json" or ".gitattributes" or "README.md" or ".gitignore"))
            .ToList();
        File.Delete(Assert.Single(records));
        Commit(work);
    }

    // ---- where --json may stand ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("init", "--json", "init", "--url", "relative")]
    [InlineData("init", "init", "--url", "--json", "relative")]
    [InlineData("init", "init", "--url", "relative", "--json", "--json")]
    [InlineData("review list", "review", "--json", "list")]
    public async Task Json_IsAcceptedAnywhere(string command, params string[] args)
    {
        WriteConfig("[storage]\nmode = \"cortex\"\n");

        await Run(args);

        var json = JsonOf();
        Assert.Equal(command, Text(json, "command"));
        // the relative address is refused before the mode is looked at
        Assert.Equal(command == "init" ? "bad-remote" : "ok", Text(json, "status"));
    }

    [Theory]
    [InlineData("status", "--json", "--help")]
    [InlineData("review", "list", "--help", "--json")]
    public async Task Help_WithJson_PrintsText(params string[] args)
    {
        var code = await Run(args);

        Assert.Equal(0, code);
        Assert.DoesNotContain("{\"", Out);
        Assert.Contains("sync", Out);
    }

    [Theory]
    [InlineData("sync", "--json", "--help")]
    [InlineData("sync", "--json", "--json", "-h")]
    public async Task HelpForTheGroup_AfterJson_PrintsText(params string[] args)
    {
        Assert.Equal(0, await CliApp.RunAsync(args));
        Assert.Contains("sync", Out);
        Assert.DoesNotContain("{\"", Out);
        Assert.Equal("", Err);
    }

    [Fact]
    public async Task JsonTwice_BeforeTheVerb_IsAccepted()
    {
        WriteConfig("[storage]\nmode = \"cortex\"\n");

        Assert.Equal(1, await CliApp.RunAsync(["sync", "--json", "--json", "init"]));

        var json = JsonOf();
        Assert.Equal("init", Text(json, "command"));
        Assert.Equal("wrong-mode", Text(json, "status"));
    }

    [Theory]
    [InlineData("sync", "--json")]
    [InlineData("sync", "--json", "--json")]
    [InlineData("sync", "--json", "SECRET")]
    [InlineData("sync", "SECRET", "--json")]
    [InlineData("sync", "--json", "SECRET", "--help")]
    public async Task AMissingOrUnknownVerb_WithJson_WritesOneUsageObject(params string[] args)
    {
        var code = await CliApp.RunAsync(args);

        Assert.Equal(2, code);
        var json = JsonOf();
        AssertFields(json);
        Assert.Equal("usage", Text(json, "status"));
        Assert.Equal("sync", Text(json, "command"));
        AssertNull(json, "next");
        Assert.DoesNotContain("SECRET", Out);
        Assert.NotEqual("", Err);
    }

    [Theory]
    [InlineData("tokenSECRET")]
    [InlineData("https://user:pwSECRET@host/o/r")]
    public async Task ARefusedUnblock_DoesNotEchoAnArgumentThatIsNoId(string argument)
    {
        Assert.Equal(1, await Run("unblock", argument, "--json"));

        AssertNull(JsonOf(), "id");
        Assert.DoesNotContain("SECRET", Out);
    }

    [Fact]
    public async Task ADatabasePathFailure_PrintsTheSameLineAsWithoutJson_ThenTheFailedObject()
    {
        static Task<int> Throw(SyncOutput output, string[] args) => throw new SqliteDbPathException("names two places");

        var code = await SyncOutput.RunAsync("now", "usage", ["--json"], Throw);

        Assert.Equal(1, code);
        Assert.Equal("total-recall: names two places" + Environment.NewLine, Err);
        var json = JsonOf();
        Assert.Equal("failed", Text(json, "status"));
        Assert.Equal("names two places", Text(json, "message"));
    }

    [GitAvailableFact]
    public async Task Join_WhoseFirstSyncLeavesItemsWaiting_NamesTheReviewList()
    {
        UseSetup();
        var remote = MakeBareRepository();
        StoreAMemory();
        using (var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(ConfigLoader.GetDbPath(), pooling: false))
        {
            var store = new SqliteStore(conn);
            var id = Assert.Single(store.List(Tier.Warm, ContentType.Memory)).Id;
            store.Move(Tier.Warm, ContentType.Memory, Tier.Hot, ContentType.Memory, id);
            store.SetSticky(ContentType.Memory, id, true);
        }
        MsSqliteConnection.ClearAllPools();
        Assert.Equal(0, await Run("init", "--url", remote));
        // a second machine: its own data directory, where the pin from the first one waits for review
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", Path.Combine(Root, "second"));

        Assert.Equal(0, await Run("join", remote, "--json"));

        var json = JsonOf();
        Assert.Equal("ok", Text(json, "status"));
        Assert.Equal(1, json.GetProperty("firstSync").GetProperty("waiting").GetProperty("pins").GetInt32());
        Assert.Equal(SyncOutcome.ReviewList, Text(json, "next"));
    }

    [Fact]
    public void NowCounts_CarryTheMergedDuplicates()
    {
        var counts = NowCountsJson.Of(new SyncReport.NowSummary(
            cloned: false, sidelinedClone: FSharpOption<string>.None, localNew: 0, localContent: 0, localTags: 0,
            localSticky: 0, localTier: 0, localDeleted: 0, newlyBlocked: 0, nothingNew: true, pulledNew: 0,
            pulledUpdated: 0, pulledDeleted: 0, pulledColder: 0, merged: 2, held: 0, guardTripped: false, proven: true,
            applyFailed: 0, rejected: 0, pullDeferred: 0, push: SyncReport.PushReport.NothingPushed, pushedNew: 0,
            pushedChanged: 0, pushedRemoved: 0, pushBlocked: 0, pushDeferred: 0, attempts: 1,
            removalPushed: false, pushSkipped: false));

        Assert.Equal(2, counts.Merged);
    }

    // ---- the fields -----------------------------------------------------------------------------------------------

    private static void AssertNowFields(JsonElement now)
    {
        var counts = now.GetProperty("counts");
        Assert.Equal(
            [
                "applyFailed", "attempts", "held", "localContent", "localDeleted", "localNew", "localSticky", "localTags",
                "localTier", "merged", "newlyBlocked", "pullDeferred", "pulledColder", "pulledDeleted", "pulledNew", "pulledUpdated",
                "pushBlocked", "pushDeferred", "pushedChanged", "pushedNew", "pushedRemoved", "rejected",
            ],
            Names(counts).Order(StringComparer.Ordinal));
        Assert.Equal(1, counts.GetProperty("localNew").GetInt32());
        Assert.Equal(1, counts.GetProperty("pushedNew").GetInt32());
        Assert.Equal(0, counts.GetProperty("held").GetInt32());
        Assert.False(now.GetProperty("cloned").GetBoolean());
        Assert.Equal(JsonValueKind.False, now.GetProperty("nothingNew").ValueKind);
        Assert.Equal("pushed", now.GetProperty("push").GetString());
        Assert.Matches("^[0-9a-f]{40,64}$", now.GetProperty("pushedCommit").GetString());
        Assert.False(now.GetProperty("guardTripped").GetBoolean());
        Assert.True(now.GetProperty("historyProven").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.False(now.GetProperty("mayBePublished").GetBoolean());
        AssertNull(now, "clonedAgain");
        var waiting = now.GetProperty("waiting");
        Assert.Equal(["conflicts", "heldDeletions", "pins"], Names(waiting).Order(StringComparer.Ordinal));
    }

    [GitAvailableFact]
    public async Task Init_WithAFirstSync_HasEveryField()
    {
        UseSetup();
        var remote = MakeBareRepository();
        StoreAMemory();

        Assert.Equal(0, await Run("init", "--url", remote, "--json"));

        var json = JsonOf();
        AssertFields(json, FieldsOf("init"));
        Assert.Equal("ok", Text(json, "status"));
        AssertNull(json, "next", "message", "account");
        Assert.Equal("main", Text(json, "branch"));
        Assert.Matches("^[0-9a-f]{8}$", Text(json, "machineId"));
        Assert.Equal(JsonValueKind.Array, json.GetProperty("warnings").ValueKind);
        var repository = json.GetProperty("repository");
        Assert.Equal(
            ["address", "created", "empty", "lastCommit", "manifest", "name", "owner", "visibility"],
            Names(repository).Order(StringComparer.Ordinal));
        Assert.Equal(SyncSetup.displayRemote(remote), Text(repository, "address"));
        Assert.Equal("unknown", Text(repository, "visibility"));
        Assert.True(repository.GetProperty("empty").GetBoolean());
        var first = json.GetProperty("firstSync");
        Assert.Equal(
            NowFieldNames.Concat(["status", "message"]).Order(StringComparer.Ordinal),
            Names(first).Order(StringComparer.Ordinal));
        Assert.Equal("ok", Text(first, "status"));
        AssertNowFields(first);
        Assert.Contains("syncing with", Err);
    }

    [GitAvailableFact]
    public async Task Init_WithNoSync_NextIsSyncNow()
    {
        UseSetup();

        Assert.Equal(0, await Run("init", "--url", MakeBareRepository(), "--no-sync", "--json"));

        var json = JsonOf();
        Assert.Equal(SyncOutcome.SyncNow, Text(json, "next"));
        AssertNull(json, "firstSync");
    }

    [GitAvailableFact]
    public async Task Init_WhoseFirstSyncFails_IsOk_AndNamesTheFailure()
    {
        CliApp.SetRegistryForTestsInternal(CliApp.GetRegistryForTestsInternal()
            .Select(c => c is InitCommand
                ? new InitCommand(() => throw new InvalidOperationException("no model here"), CancellationToken.None) { Gh = () => null }
                : c)
            .ToList());

        Assert.Equal(0, await Run("init", "--url", MakeBareRepository(), "--json"));

        var json = JsonOf();
        Assert.Equal("ok", Text(json, "status"));
        Assert.Equal(SyncOutcome.SyncNow, Text(json, "next"));
        var first = json.GetProperty("firstSync");
        Assert.Equal("failed", Text(first, "status"));
        Assert.Contains("no model here", Text(first, "message"));
        AssertNull(first, "counts", "push");
    }

    [GitAvailableFact]
    public async Task Join_WithAFirstSync_HasEveryField()
    {
        UseSetup();
        var remote = MakeBareRepository();
        Assert.Equal(0, await Run("init", "--url", remote, "--no-sync"));
        Assert.Equal(0, await Run("leave"));
        StoreAMemory();

        Assert.Equal(0, await Run("join", remote, "--json"));

        var json = JsonOf();
        AssertFields(json, FieldsOf("join"));
        Assert.Equal("join", Text(json, "command"));
        AssertNull(json, "next");
        var repository = json.GetProperty("repository");
        Assert.True(repository.GetProperty("manifest").GetProperty("present").GetBoolean());
        Assert.Equal(1, repository.GetProperty("manifest").GetProperty("format").GetInt32());
        AssertNowFields(json.GetProperty("firstSync"));
    }

    [GitAvailableFact]
    public async Task ACancelledFirstSync_IsCancelled_AndNextIsSyncNow()
    {
        using var cancel = new CancellationTokenSource();
        // the press lands after the setup's last step that would notice it: between the database and config writes
        CliApp.SetRegistryForTestsInternal(CliApp.GetRegistryForTestsInternal()
            .Select(c => c is InitCommand
                ? new InitCommand(() => new FakeEmbedder(), cancel.Token)
                {
                    Gh = () => null,
                    Environment = env => env with
                    {
                        Fault = step =>
                        {
                            if (step == "after-database")
                                cancel.Cancel();
                            return Task.CompletedTask;
                        },
                    },
                }
                : c)
            .ToList());
        var remote = MakeBareRepository();

        Assert.Equal(0, await Run("init", "--url", remote, "--json"));

        var json = JsonOf();
        Assert.Equal("ok", Text(json, "status"));
        Assert.Equal(SyncOutcome.SyncNow, Text(json, "next"));
        Assert.Equal("cancelled", Text(json.GetProperty("firstSync"), "status"));
    }

    [GitAvailableFact]
    public async Task Now_HasEveryCount()
    {
        UseSetup();
        UseNow();
        Assert.Equal(0, await Run("init", "--url", MakeBareRepository(), "--no-sync"));
        StoreAMemory();

        Assert.Equal(0, await Run("now", "--json"));

        var json = JsonOf();
        AssertFields(json, FieldsOf("now"));
        AssertNull(json, "next", "message");
        AssertNowFields(json);
    }

    [GitAvailableFact]
    public async Task Now_Cancelled_IsCancelled()
    {
        UseSetup();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Equal(0, await Run("init", "--url", MakeBareRepository(), "--no-sync"));
        UseNow(cancel.Token);

        Assert.Equal(1, await Run("now", "--json"));

        var json = JsonOf();
        Assert.Equal("cancelled", Text(json, "status"));
        AssertNull(json, "counts", "next");
    }

    [GitAvailableFact]
    public async Task Leave_HasEveryField()
    {
        UseSetup();
        Assert.Equal(0, await Run("init", "--url", MakeBareRepository(), "--no-sync"));

        Assert.Equal(0, await Run("leave", "--json"));
        var json = JsonOf();
        AssertFields(json, "changed");
        Assert.True(json.GetProperty("changed").GetBoolean());

        Assert.Equal(0, await Run("leave", "--json"));
        Assert.False(JsonOf().GetProperty("changed").GetBoolean());
    }

    [Fact]
    public async Task Unblock_HasEveryField()
    {
        var token = BlockedMemory("3f9c2a7e");

        Assert.Equal(0, await Run("unblock", "3f9c2a7e", "--json"));

        var json = JsonOf();
        AssertFields(json, FieldsOf("unblock"));
        Assert.Equal("3f9c2a7e", Text(json, "id"));
        Assert.Equal("API token or secret", Assert.Single(json.GetProperty("secretsFound").EnumerateArray()).GetString());
        Assert.Empty(json.GetProperty("warnings").EnumerateArray());
        Assert.DoesNotContain(token[4..20], Out + Err);
    }

    [GitAvailableFact]
    public async Task Status_HasEveryField()
    {
        UseSetup();
        var remote = MakeBareRepository();
        StoreAMemory();
        Assert.Equal(0, await Run("init", "--url", remote));

        Assert.Equal(0, await Run("status", "--json"));

        var json = JsonOf();
        AssertFields(json, FieldsOf("status"));
        Assert.Equal("ok", Text(json, "status"));
        Assert.Equal("git", Text(json, "mode"));
        Assert.Matches(@"^\d+\.\d+$", Text(json, "git"));
        Assert.Equal(SyncSetup.displayRemote(remote), Text(json, "configuredRemote"));
        Assert.Equal(SyncSetup.displayRemote(remote), Text(json, "recordedRemote"));
        Assert.Equal("main", Text(json, "configuredBranch"));
        Assert.Matches("^[0-9a-f]{32}$", Text(json, "repositoryId"));
        Assert.Matches("^[0-9a-f]{8}$", Text(json, "machineId"));
        Assert.Equal("matches", Text(json, "hostCheck"));
        Assert.Equal("joined", Text(json, "joinState"));
        Assert.False(string.IsNullOrEmpty(Text(json, "clone")));
        Assert.Equal(0, json.GetProperty("blocked").GetProperty("count").GetInt32());
        Assert.Empty(json.GetProperty("blocked").GetProperty("items").EnumerateArray());
        var sync = json.GetProperty("sync");
        Assert.Equal(
            [
                "applyFailed", "applyFailedMaxAttempts", "clockWarnings", "conflicts", "formatTooNew", "heldDeletions",
                "heldDeletionsAccepted", "ineligible", "lastError", "lastSuccess", "newestSidelinedClone",
                "pinsAwaitingReview", "rejected", "sidelinedClones",
            ],
            Names(sync).Order(StringComparer.Ordinal));
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", Text(sync, "lastSuccess"));
        AssertNull(sync, "lastError", "newestSidelinedClone");
    }

    [Fact]
    public async Task Status_ListsTheBlockedMemories()
    {
        BlockedMemory("3f9c2a7e");

        Assert.Equal(0, await Run("status", "--json"));

        var blocked = JsonOf().GetProperty("blocked");
        var item = Assert.Single(blocked.GetProperty("items").EnumerateArray());
        Assert.Equal("3f9c2a7e", Text(item, "id"));
        Assert.Equal("secret-detected", Text(item, "reason"));
    }

    [Fact]
    public async Task Status_WithAnUnreadableConfig_WritesUnknownObjects()
    {
        WriteConfig("[storage\nmode = ");

        Assert.Equal(0, await Run("status", "--json"));

        var json = JsonOf();
        foreach (var field in new[] { "mode", "configuredRemote", "recordedRemote", "hostCheck", "joinState", "clone", "blocked", "sync" })
        {
            var fact = json.GetProperty(field);
            Assert.Equal(["unknown"], Names(fact));
            Assert.False(string.IsNullOrEmpty(Text(fact, "unknown")));
        }
    }

    // ---- review ---------------------------------------------------------------------------------------------------

    private static readonly string[] ItemFields =
    [
        "arrivedAt", "cause", "currentText", "currentTextCut", "direction", "entryId", "kind", "losers", "machine", "project",
        "scope", "shownHash", "state", "text", "textCut", "textSource",
    ];

    [Fact]
    public async Task ReviewList_HasEveryField()
    {
        var conflict = TwoLoserConflict();
        SeedConflicts(conflict);
        SeedHolds(Remote("a1111111", new string('x', 600)));

        Assert.Equal(0, await Run("review", "list", "--json"));

        var json = JsonOf();
        AssertFields(json, "items");
        var items = json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["a1111111", ConflictA], items.Select(i => Text(i, "entryId")));
        foreach (var item in items)
            Assert.Equal(ItemFields, Names(item).Order(StringComparer.Ordinal));
        Assert.Equal(500, Text(items[0], "text")!.Length);
        Assert.True(items[0].GetProperty("textCut").GetBoolean());
        Assert.Equal("2027-01-15T08:00:00Z", Text(items[1], "arrivedAt"));
        Assert.Equal(conflict.Hash, Text(items[1], "shownHash"));
        var losers = items[1].GetProperty("losers").EnumerateArray().ToList();
        Assert.Equal(2, losers.Count);
        Assert.Equal(["machine", "side", "stamp", "text", "textCut"], Names(losers[0]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReviewShow_IsUncut_AndReviewShowLoser_HoldsOneLoser()
    {
        var conflict = TwoLoserConflict();
        SeedConflicts(conflict);

        Assert.Equal(0, await Run("review", "show", ConflictA, "--json"));
        Assert.Equal(2, Assert.Single(JsonOf().GetProperty("items").EnumerateArray()).GetProperty("losers").GetArrayLength());

        Assert.Equal(0, await Run("review", "show", ConflictA, "--loser", "2", "--json"));
        var json = JsonOf();
        Assert.Equal("review show", Text(json, "command"));
        var loser = Assert.Single(Assert.Single(json.GetProperty("items").EnumerateArray()).GetProperty("losers").EnumerateArray());
        Assert.Equal("Older remote text.", Text(loser, "text"));
    }

    [Fact]
    public async Task ReviewShow_OfAnUnknownId_IsEmpty()
    {
        Assert.Equal(0, await Run("review", "show", "nothing", "--json"));

        var json = JsonOf();
        Assert.Equal("ok", Text(json, "status"));
        Assert.Empty(json.GetProperty("items").EnumerateArray());
    }

    [Theory]
    [InlineData("approve", "new-pin")]
    [InlineData("decline", "pin-edit")]
    [InlineData("keep", "conflict")]
    [InlineData("swap", "conflict")]
    [InlineData("merge", "conflict")]
    [InlineData("accept", "held-delete")]
    [InlineData("restore", "held-delete")]
    public async Task EachReviewAnswer_HasEveryField(string verb, string kind)
    {
        const string id = "c0ffee09";
        string[] args = ["review", verb, id];
        if (kind == "conflict")
        {
            var conflict = TwoLoserConflict(id);
            SeedConflicts(conflict);
            args = verb switch
            {
                "swap" => [.. args, "--shown", conflict.Hash, "--loser", "1"],
                "merge" => [.. args, "--shown", conflict.Hash, "--text-file", WriteTextFile(Encoding.UTF8.GetBytes("Merged."))],
                _ => [.. args, "--shown", conflict.Hash],
            };
        }
        else if (kind == "held-delete")
        {
            SeedHolds(Remote(id));
        }
        else
        {
            var pin = new Pin(id, kind, "Pinned here.", HeldText: kind == "pin-edit" ? "Held." : null);
            SeedPins(pin);
            args = [.. args, "--shown", pin.Hash];
        }

        var code = await Run([.. args, "--json"]);

        Assert.True(code == 0, $"exit {code}; out: {Out}; err: {Err}");
        var json = JsonOf();
        AssertFields(json, "id", "kind", "outcome", "warnings");
        Assert.Equal("review " + verb, Text(json, "command"));
        Assert.Equal(id, Text(json, "id"));
        Assert.Equal(kind, Text(json, "kind"));
        Assert.Equal("applied", Text(json, "outcome"));
        Assert.Equal(JsonValueKind.Array, json.GetProperty("warnings").ValueKind);
        if (verb == "decline")
            Assert.Contains(Warning, json.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
    }

    [Fact]
    public async Task ReviewBulk_HasOneItemEach_AndTheFirstFailuresStatus()
    {
        UseReview(terminal: true);
        SeedHolds(Remote("a1111111"), Remote("b2222222", baseJson: "{\"not\": \"a record\"}"), Remote("c3333333"));

        var code = await Run("review", "accept-deletions", "--all", "--json");

        Assert.Equal(1, code);
        var json = JsonOf();
        AssertFields(json, "items");
        Assert.Equal("failed", Text(json, "status"));
        var items = json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["ok", "failed", "ok"], items.Select(i => Text(i, "status")));
        foreach (var item in items)
            Assert.Equal(["id", "message", "status"], Names(item).Order(StringComparer.Ordinal));
        Assert.Equal(Text(items[1], "message"), Text(json, "message"));
    }

    // ---- hostile input and failures --------------------------------------------------------------------------------

    [Fact]
    public async Task HostileText_StaysOneValidLine()
    {
        const string hostile = "one\ntwo\u001b[2J \" é 😀 end";
        SeedHolds(Remote("a1111111", hostile));
        Assert.Equal(0, await Run("review", "list"));
        var shown = OutLines.Where(l => l.StartsWith("| ", StringComparison.Ordinal)).Select(l => l[2..]);

        Assert.Equal(0, await Run("review", "list", "--json"));

        var item = Assert.Single(JsonOf().GetProperty("items").EnumerateArray());
        Assert.Equal(string.Join('\n', shown), Text(item, "text"));
        Assert.DoesNotContain('\u001b', Out);
        Assert.All(Out, c => Assert.True(c < 128, "not escaped: " + (int)c));
    }

    [Fact]
    public async Task AClosedPipe_KeepsTheExitCode()
    {
        Console.SetOut(new ClosedPipe());

        Assert.Equal(2, await CliApp.RunAsync(["sync", "now", "x", "--json"]));
        Assert.Equal(1, await CliApp.RunAsync(["sync", "now", "--json"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnexpectedFailure_WritesOneFailedObject_ExitOne(bool afterAnAwait)
    {
        async Task<int> Throw(SyncOutput output, string[] args)
        {
            if (afterAnAwait)
                await Task.Yield();
            throw new InvalidOperationException("boom");
        }

        var code = await SyncOutput.RunAsync("now", "usage", ["--json"], Throw);

        Assert.Equal(1, code);
        var json = JsonOf();
        Assert.Equal("failed", Text(json, "status"));
        Assert.Equal("now", Text(json, "command"));
        Assert.Equal("boom", Text(json, "message"));
        AssertNull(json, NowFieldNames);
        Assert.Contains("boom", Err);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SyncOutput.RunAsync("now", "usage", [], Throw));
    }

    [GitAvailableTheory]
    [InlineData("status")]
    [InlineData("now")]
    public async Task AConfiguredCredential_IsNeverWritten(string command)
    {
        UseNow();
        GitModeConfig("https://user:pw@example.invalid/r");

        await Run(command, "--json");

        JsonOf();
        Assert.DoesNotContain("pw@", Out + Err);
        Assert.DoesNotContain(":pw", Out + Err);
    }

    private sealed class ClosedPipe : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value) => throw new IOException("the pipe is closed");
        public override void Write(char value) => throw new IOException("the pipe is closed");
    }
}
