using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Panel;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Panel;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Usage;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands;

// in the non-parallel collection: the working directory and the command registry are process-wide
[Collection("ConsoleCapture")]
public sealed class PanelStatusCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-panelcmd-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly string _repo;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    // restored after each test; the home variables are redirected for all of them, because the default
    // embedder description looks under HOME
    private readonly Dictionary<string, string?> _environment = new[]
    {
        "HOME", "USERPROFILE", "TOTAL_RECALL_HOME", "TOTAL_RECALL_DB_PATH", "TOTAL_RECALL_NO_UPDATE_CHECK",
    }.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    public PanelStatusCommandTests()
    {
        _db = Path.Combine(_root, "data", "total-recall.db");
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.GetDirectoryName(_db)!);
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        File.WriteAllText(
            Path.Combine(_repo, ".git", "config"),
            "[remote \"origin\"]\n\turl = https://github.com/acme/widgets.git\n");

        // one global pin and one of the repo's project
        using var conn = SqliteConnection.Open(_db, pooling: false);
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        foreach (var (content, project) in new[] { ("never delete prod", (string?)null), ("widgets rule", "acme/widgets") })
        {
            var id = store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content, Project: project));
            store.SetSticky(ContentType.Memory, id, true);
        }

        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        Environment.SetEnvironmentVariable("HOME", home);
        Environment.SetEnvironmentVariable("USERPROFILE", home);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _environment)
            Environment.SetEnvironmentVariable(name, value);
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private Core.Config.TotalRecallConfig LoadConfig() =>
        new ConfigLoader().LoadEffectiveConfig(Path.Combine(_root, "config.toml")); // absent: the defaults

    private PanelStatusCommand Command(Func<string>? dbPath = null, Func<string?>? update = null) =>
        new(LoadConfig, dbPath ?? (() => _db), _out, _err, update);

    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("utc+2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");

    /// <summary>Stamps the database with the configured local embedder, its model replaced when one is given.</summary>
    private void Stamp(string? model = null)
    {
        var embedder = EmbedderFactory.CreateFromConfigWithoutSideEffects(LoadConfig().Embedding);
        var d = embedder.Descriptor;
        (embedder as IDisposable)?.Dispose();

        using var conn = SqliteConnection.Open(_db, pooling: false);
        foreach (var (key, value) in new[]
        {
            ("embed.provider", d.Provider), ("embed.model", model ?? d.Model), ("embed.revision", d.Revision),
            ("embed.dimensions", d.Dimensions.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO _meta (key, value) VALUES ($k, $v)";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
    }

    private string[] Lines() => _out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.TrimEnd('\r')).ToArray();

    private int PinCount()
    {
        using var doc = JsonDocument.Parse(_out.ToString());
        return doc.RootElement.GetProperty("pins").GetProperty("count").GetInt32();
    }

    [Fact]
    public async Task Json_PrintsOneLine()
    {
        var code = await Command().RunAsync(["--json", "--project-dir", _repo]);

        Assert.Equal(0, code);
        Assert.Single(Lines());
        using var doc = JsonDocument.Parse(_out.ToString());
        Assert.Equal("sqlite", doc.RootElement.GetProperty("storage").GetString());
        Assert.Equal(2, PinCount());
    }

    /// <summary>Adds to the two pins: 1 hot, 3 warm and 4 cold memories, 2 collections and 5 chunks.</summary>
    private void SeedMemoryAndKnowledge()
    {
        using var conn = SqliteConnection.Open(_db, pooling: false);
        var store = new SqliteStore(conn);
        foreach (var (tier, type, count, metadata) in new (Tier, ContentType, int, string?)[]
        {
            (Tier.Hot, ContentType.Memory, 1, null),
            (Tier.Warm, ContentType.Memory, 3, null),
            (Tier.Cold, ContentType.Memory, 4, null),
            (Tier.Cold, ContentType.Knowledge, 2, """{"type":"collection","name":"c"}"""),
            (Tier.Cold, ContentType.Knowledge, 5, null),
        })
        {
            for (var i = 0; i < count; i++)
                store.Insert(tier, type, new InsertEntryOpts($"row {i}", MetadataJson: metadata));
        }
    }

    [Fact]
    public async Task Plain_PrintsEveryValue()
    {
        SeedMemoryAndKnowledge();

        var code = await Command().RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        var lines = Lines();
        Assert.Equal(7, lines.Length);
        Assert.Equal("storage: sqlite", lines[0]);
        Assert.Matches(@"^pins: 2 \(~[1-9][0-9]* tokens each injection\)$", lines[1]);
        Assert.Equal("memory: 1 hot, 3 warm, 4 cold", lines[2]);
        Assert.Equal("knowledge: 2 collections, 5 chunks", lines[3]);
        Assert.Equal("embeddings: unavailable", lines[4]); // no stamp
        Assert.Equal("tokens: unavailable", lines[5]); // never counted
        Assert.Equal("update: none", lines[6]);
    }

    [Theory]
    [InlineData(null, null, "embeddings: current", "update: none")]
    [InlineData("another-model", "4.10.0", "embeddings: out of date", "update: 4.10.0 is available")]
    public async Task Plain_PrintsTheEmbeddingsAndTheUpdate(
        string? stampedModel, string? update, string embeddingsLine, string updateLine)
    {
        Stamp(stampedModel);

        var code = await Command(update: () => update).RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        Assert.Equal([embeddingsLine, "tokens: unavailable", updateLine], Lines()[4..]);
    }

    [Theory]
    [InlineData("claude-code", "tokens counted: 2026-06-14 23:30", "unknown in, unknown out")]
    [InlineData("copilot-cli", "tokens counted: never", "unknown in, unknown out")]
    public async Task Plain_PrintsTheTokenLines(string countedHost, string countedLine, string today)
    {
        using (var conn = SqliteConnection.Open(_db, pooling: false))
        {
            // counted at 21:30 UTC, before the local midnight that starts today
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO usage_watermarks (host, last_indexed_ts, last_scan_at) VALUES ($h, 0, $at)";
            cmd.Parameters.AddWithValue("$h", countedHost);
            cmd.Parameters.AddWithValue("$at", new DateTimeOffset(2026, 6, 14, 21, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();

            var log = new UsageEventLog(conn);
            Spend(log, "week", Now.AddDays(-2), input: 40, output: 2);
            Spend(log, "month", Now.AddDays(-20), input: null, output: 3);
        }
        var command = new PanelStatusCommand(
            LoadConfig, () => _db, _out, _err, now: () => Now, zone: Zone);

        var code = await command.RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        Assert.Equal(
            [
                "embeddings: unavailable",
                $"tokens today: {today}",
                "tokens 7 days: 40 in, 2 out",
                "tokens 30 days: 40 in, 5 out",
                countedLine,
                "update: none",
            ],
            Lines()[4..]);
    }

    private static void Spend(UsageEventLog log, string id, DateTimeOffset at, int? input, int? output) =>
        log.InsertOrIgnore(new UsageEvent(
            "claude-code", id, "session", at.ToUnixTimeMilliseconds(), null, null, null, null, null, null, null,
            input, null, null, null, output, null, null, null));

    [Fact]
    public async Task Json_CarriesTheEmbeddingsAndTheUpdate()
    {
        Stamp("another-model");

        var code = await Command(update: () => "4.10.0").RunAsync(["--json", "--project-dir", _repo]);

        Assert.Equal(0, code);
        using var doc = JsonDocument.Parse(_out.ToString());
        Assert.True(doc.RootElement.GetProperty("reembed").GetBoolean());
        Assert.Equal("4.10.0", doc.RootElement.GetProperty("update").GetString());
    }

    [Fact]
    public async Task AnUpdateThatCannotBeRead_IsNullAlone()
    {
        Stamp();

        var stderr = await Stderr(Command(update: () => throw new IOException("state unreadable")));

        Assert.Contains("IOException: state unreadable", stderr);
        using var doc = JsonDocument.Parse(_out.ToString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("update").ValueKind);
        Assert.False(doc.RootElement.GetProperty("reembed").GetBoolean());
        Assert.Equal("sqlite", doc.RootElement.GetProperty("storage").GetString());
    }

    [Fact]
    public async Task Plain_CountsOfOneReadSingular()
    {
        using (var conn = SqliteConnection.Open(_db, pooling: false))
        {
            var store = new SqliteStore(conn);
            store.Insert(Tier.Cold, ContentType.Knowledge,
                new InsertEntryOpts("c", MetadataJson: """{"type":"collection","name":"c"}"""));
            store.Insert(Tier.Cold, ContentType.Knowledge, new InsertEntryOpts("chunk"));
        }

        var code = await Command().RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        Assert.Equal("knowledge: 1 collection, 1 chunk", Lines()[3]);
    }

    [Fact]
    public async Task Unreadable_SaysUnavailable_AndExitsZero()
    {
        var command = new PanelStatusCommand(
            () => throw new InvalidDataException("bad toml"), () => _db, _out, _err);

        var code = await command.RunAsync([]);

        Assert.Equal(0, code);
        Assert.Equal(
            [
                "storage: unavailable", "pins: unavailable", "memory: unavailable", "knowledge: unavailable",
                "embeddings: unavailable", "tokens: unavailable", "update: none",
            ],
            Lines());
    }

    [Fact]
    public async Task ProjectDir_SelectsThePins()
    {
        // a repository the working directory is not in, with a pin of its own
        var gadgets = Path.Combine(_root, "gadgets");
        Directory.CreateDirectory(Path.Combine(gadgets, ".git"));
        File.WriteAllText(
            Path.Combine(gadgets, ".git", "config"),
            "[remote \"origin\"]\n\turl = https://github.com/acme/gadgets.git\n");
        using (var conn = SqliteConnection.Open(_db, pooling: false))
        {
            var store = new SqliteStore(conn);
            var id = store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("gadgets rule", Project: "acme/gadgets"));
            store.SetSticky(ContentType.Memory, id, true);
        }

        var code = await Command().RunAsync(["--json", "--project-dir", gadgets]);

        Assert.Equal(0, code);
        Assert.Equal(2, PinCount()); // the global pin and gadgets'; an ignored flag would count the global one only
    }

    [Fact]
    public async Task ProjectDir_DefaultsToTheWorkingDirectory()
    {
        var before = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = _repo;

            var code = await Command().RunAsync(["--json"]);

            Assert.Equal(0, code);
            Assert.Equal(2, PinCount());
        }
        finally
        {
            Environment.CurrentDirectory = before;
        }
    }

    private const string SyncRemote = "https://example.invalid/o/r.git";

    /// <summary>
    /// The command in git mode over a database that records a repository. There is no clone and no git on the path
    /// given, so no git process is ever started.
    /// </summary>
    private PanelStatusCommand SyncCommand(string configuredRemote, int intervalSeconds)
    {
        var host = new HostIdentity(() => new MachineIdResult(MachineIdKind.Found, "machine-one"), _db, false);
        using (var conn = SqliteConnection.Open(_db, pooling: false))
        {
            foreach (var (key, value) in new[]
            {
                ("git_sync_remote", SyncRemote), ("git_sync_repo_id", "repo"), ("git_sync_host", host.Fingerprint!),
            })
                Execute(conn, "INSERT OR REPLACE INTO _meta (key, value) VALUES ($a, $b)", key, value);
        }

        var config = Path.Combine(_root, "sync-config.toml");
        File.WriteAllText(
            config,
            "[storage]\nmode = \"git\"\n[git_sync]\n"
            + $"remote = \"{configuredRemote}\"\ninterval_seconds = {intervalSeconds}\n");
        var noGit = Path.Combine(_root, "no-git");
        Directory.CreateDirectory(noGit);
        var environment = new PanelSyncEnvironment(noGit, new GitProcess(), _ => host, CaseInsensitive: false);

        return new PanelStatusCommand(
            () => new ConfigLoader().LoadEffectiveConfig(config), () => _db, _out, _err, zone: Zone, sync: environment);
    }

    private static void Execute(Microsoft.Data.Sqlite.SqliteConnection conn, string sql, object a, object b)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$a", a);
        cmd.Parameters.AddWithValue("$b", b);
        cmd.ExecuteNonQuery();
    }

    private string[] SyncLines() => Lines().Where(l => l.StartsWith("sync:", StringComparison.Ordinal)).ToArray();

    [Theory]
    [InlineData(false, false, 300, "sync: last success never, no run recorded, 1 to review, 1 held back, every 300s")]
    [InlineData(false, false, 0, "sync: last success never, no run recorded, 1 to review, 1 held back, background off")]
    [InlineData(false, true, 300, "sync: last success never, last run failed, 1 to review, 1 held back, every 300s")]
    [InlineData(true, false, 300, "sync: last success 2026-06-15 14:00, last run ok, 1 to review, 1 held back, every 300s")]
    [InlineData(true, true, 0, "sync: last success 2026-06-15 14:00, last run failed, 1 to review, 1 held back, background off")]
    public async Task Plain_PrintsTheSyncLine(bool succeeded, bool failed, int intervalSeconds, string expected)
    {
        var command = SyncCommand(SyncRemote, intervalSeconds);
        using (var conn = SqliteConnection.Open(_db, pooling: false))
        {
            if (succeeded)
                Execute(conn, "INSERT INTO _meta (key, value) VALUES ($a, $b)", "git_sync_last_ok", SyncCycle.okValue(Now));
            if (failed)
                Execute(conn, "INSERT INTO _meta (key, value) VALUES ($a, $b)", "git_sync_last_error", "an error");
            Execute(conn, "INSERT INTO git_sync_review (entry_id, kind, state, arrived_at) VALUES ($a, $b, 'open', 1)", "a", "new-pin");
            Execute(conn, "INSERT INTO git_sync_entry (entry_id, state, blocked_reason) VALUES ($a, 'active', $b)", "b", "token");
        }

        var code = await command.RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        Assert.Equal([expected], SyncLines());
        Assert.Equal(expected, Lines()[^2]); // after the token lines, before the update line
    }

    [Fact]
    public async Task Plain_PrintsThatSyncStopped()
    {
        var code = await SyncCommand("https://example.invalid/o/other.git", 300).RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        Assert.Equal(["sync: stopped (this machine is not joined)"], SyncLines());
    }

    [Fact]
    public async Task Plain_HasNoSyncLineWithoutAValue()
    {
        var code = await Command().RunAsync(["--project-dir", _repo]);

        Assert.Equal(0, code);
        Assert.Empty(SyncLines());
        Assert.Equal(7, Lines().Length);
    }

    [Fact]
    public async Task Json_CarriesTheSyncValue()
    {
        var code = await SyncCommand(SyncRemote, 300).RunAsync(["--json", "--project-dir", _repo]);

        Assert.Equal(0, code);
        using var doc = JsonDocument.Parse(_out.ToString());
        Assert.True(doc.RootElement.GetProperty("sync").GetProperty("joined").GetBoolean());
    }

    /// <summary>Runs <paramref name="command"/> and returns what it wrote to the process's stderr.</summary>
    private static async Task<string> Stderr(PanelStatusCommand command)
    {
        var before = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            Assert.Equal(0, await command.RunAsync(["--json"]));
        }
        finally
        {
            Console.SetError(before);
        }

        return captured.ToString();
    }

    [Fact]
    public async Task UnreadableConfig_NamesTheCauseOnStderrOnly()
    {
        var stderr = await Stderr(new PanelStatusCommand(
            () => throw new InvalidDataException("bad toml"), () => _db, _out, _err));

        Assert.Contains("InvalidDataException: bad toml", stderr);
        Assert.Equal(["{\"storage\":null,\"pins\":null,\"memory\":null,\"knowledge\":null,\"reembed\":null,\"update\":null,\"tokens\":null,\"sync\":null}"], Lines());
    }

    [Fact]
    public async Task BadDatabasePath_NamesTheCauseOnStderrOnly()
    {
        var stderr = await Stderr(Command(() => throw new SqliteDbPathException("bad database path")));

        Assert.Contains("SqliteDbPathException: bad database path", stderr);
        Assert.Equal(["{\"storage\":\"sqlite\",\"pins\":null,\"memory\":null,\"knowledge\":null,\"reembed\":null,\"update\":null,\"tokens\":null,\"sync\":null}"], Lines());
    }

    [Fact]
    public async Task DatabaseLeftUnopened_NamesTheReasonOnStderrOnly()
    {
        File.WriteAllText(_db + "-wal", "pending");

        var stderr = await Stderr(Command());

        Assert.Contains(ReadOnlyDatabase.PendingWalText, stderr);
        Assert.Equal(["{\"storage\":\"sqlite\",\"pins\":null,\"memory\":null,\"knowledge\":null,\"reembed\":null,\"update\":null,\"tokens\":null,\"sync\":null}"], Lines());
    }

    /// <summary>Runs the command as the registry builds it and returns the last line of its plain output.</summary>
    private static async Task<string> ProductionUpdateLine()
    {
        var before = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            Assert.Equal(0, await new PanelStatusCommand().RunAsync(["--project-dir", "."]));
        }
        finally
        {
            Console.SetOut(before);
        }

        return captured.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1].TrimEnd('\r');
    }

    [Fact]
    public async Task TheProductionCommand_ReadsTheRecordedUpdate_AndHonoursItsSwitches()
    {
        var data = Path.GetDirectoryName(_db)!;
        Environment.SetEnvironmentVariable("TOTAL_RECALL_HOME", data);
        Environment.SetEnvironmentVariable("TOTAL_RECALL_DB_PATH", null);
        Environment.SetEnvironmentVariable("TOTAL_RECALL_NO_UPDATE_CHECK", null);
        // both channels, and higher than any version the test host can report as its own
        var state = Path.Combine(data, "whats-new");
        Directory.CreateDirectory(state);
        foreach (var channel in new[] { "stable", "pre" })
            File.WriteAllText(Path.Combine(state, $"latest-{channel}.json"), """{"version":"999.0.0"}""");
        var config = Path.Combine(data, "config.toml");

        Assert.Equal("update: 999.0.0 is available", await ProductionUpdateLine());

        File.WriteAllText(config, "[updates]\ncheck = false\n");
        Assert.Equal("update: none", await ProductionUpdateLine());

        File.WriteAllText(config, "[updates]\nnotice = false\n");
        Assert.Equal("update: none", await ProductionUpdateLine());
    }

    [Theory]
    [InlineData("--nope")]
    [InlineData("extra")]
    [InlineData("--project-dir")]
    public async Task UnknownArgument_ExitsTwo(string argument)
    {
        var asked = false;

        var code = await Command(() => { asked = true; return _db; }).RunAsync(["--json", argument]);

        Assert.Equal(2, code);
        Assert.Contains("Usage: total-recall panel status", _err.ToString());
        Assert.Empty(_out.ToString());
        Assert.False(asked);
    }

    [Fact]
    public void IsRegistered_AndHiddenFromTopLevelHelp()
    {
        var command = Assert.Single(
            CliApp.GetRegistryForTestsInternal(), c => c.Group == "panel" && c.Name == "status");

        Assert.IsType<PanelStatusCommand>(command);
        Assert.True(command.Hidden);
    }
}
