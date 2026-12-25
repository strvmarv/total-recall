using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Startup;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands;

[Collection("ConsoleCapture")] // the command registry and Console.Error are process-wide
public sealed class StartupContextCommandTests : IDisposable
{
    private const int Limit = 10_000;
    private const string CallFirst =
        "Before you reply or do anything else, whatever the user's message asks, call the total-recall tool ";
    private const string Loaded =
        "Memory from earlier sessions, loaded by total-recall. " + CallFirst + "`session_start` with `skip_memory: true`. "
        + "It runs maintenance that nothing else does, and leaves this memory out of its result because you already have it.";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-startup-" + Guid.NewGuid().ToString("N"));
    private readonly string _db;
    private readonly string _repo;
    private readonly TextWriter _origErr = Console.Error;

    public StartupContextCommandTests()
    {
        _db = Path.Combine(_root, "data", "total-recall.db");
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.GetDirectoryName(_db)!);
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        File.WriteAllText(
            Path.Combine(_repo, ".git", "config"),
            "[remote \"origin\"]\n\turl = https://github.com/acme/widgets.git\n");
        Console.SetError(TextWriter.Null);
    }

    public void Dispose()
    {
        Console.SetError(_origErr);
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Seed(Action<SqliteStore> write)
    {
        using var conn = SqliteConnection.Open(_db, pooling: false);
        MigrationRunner.RunMigrations(conn);
        write(new SqliteStore(conn));
    }

    private static void Pin(IStore store, string content, string? project = null, ContentType? type = null)
    {
        type ??= ContentType.Memory;
        store.SetSticky(type, store.Insert(Tier.Hot, type, new InsertEntryOpts(content, Project: project)), true);
    }

    private static void Hot(IStore store, string content) =>
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content));

    private sealed record Printed(string Raw, string? Context, string? Message);

    private async Task<Printed> Run(
        string source = "startup", string? config = null, string? input = null, Func<string>? dbPath = null,
        TimeSpan retryFor = default)
    {
        var configPath = Path.Combine(_root, "config.toml");
        File.WriteAllText(configPath, config ?? "");
        var output = new StringWriter();
        input ??= $$"""{"session_id":"s","cwd":{{JsonSerializer.Serialize(_repo)}},"source":"{{source}}"}""";
        var command = new StartupContextCommand(
            () => new ConfigLoader().LoadEffectiveConfig(configPath), dbPath ?? (() => _db), new StringReader(input),
            output, retryFor);

        Assert.Equal(0, await command.RunAsync(["--host", "claude-code"]));

        using var doc = JsonDocument.Parse(output.ToString());
        var root = doc.RootElement;
        string? context = null;
        if (root.TryGetProperty("hookSpecificOutput", out var hook))
        {
            Assert.Equal("SessionStart", hook.GetProperty("hookEventName").GetString());
            context = hook.GetProperty("additionalContext").GetString();
        }
        var message = root.TryGetProperty("systemMessage", out var m) ? m.GetString() : null;
        Assert.True((context?.Length ?? 0) <= Limit, $"{context?.Length} characters");
        Assert.True((message?.Length ?? 0) <= Limit);
        return new Printed(output.ToString().Trim(), context, message);
    }

    private static void AssertReported(Printed printed, string reason, string tool = "session_start")
    {
        Assert.Equal(
            $"total-recall could not load the pinned directives and memories into this session: {reason}. "
            + $"{CallFirst}`{tool}`. It returns them, and runs maintenance that nothing else does.",
            printed.Context);
        Assert.Equal($"total-recall: your memory was not loaded into this session: {reason}.", printed.Message);
    }

    [Theory]
    [InlineData("startup")]
    [InlineData("clear")]
    [InlineData("compact")]
    public async Task PrintsTheProjectsPinsThenTheHotMemories(string source)
    {
        Seed(store =>
        {
            Pin(store, "global \"rule\" →");
            Pin(store, "widgets rule", "acme/widgets");
            Pin(store, "another project's rule", "acme/other");
            Pin(store, "pinned knowledge", type: ContentType.Knowledge);
            Hot(store, "a hot memory");
            store.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts("a warm memory"));
        });

        var printed = await Run(source);

        Assert.Null(printed.Message);
        Assert.StartsWith(Loaded + "\n\n" + PinnedBlockRenderer.Header + "\n", printed.Context);
        Assert.EndsWith("\n- pinned knowledge\n\n## Hot memories\n- a hot memory", printed.Context);
        Assert.Contains("\n- global \"rule\" →\n", printed.Context);
        Assert.Contains("\n- widgets rule\n", printed.Context);
        Assert.DoesNotContain("another project", printed.Context);
        Assert.DoesNotContain("warm", printed.Context);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("git")]
    [InlineData("cortex")]
    [InlineData("something else")]
    public async Task EveryModeButPostgres_ReadsTheSqliteFile(string mode)
    {
        Seed(store => Pin(store, "a rule"));

        Assert.Contains("\n- a rule", (await Run(config: $"[storage]\nmode = \"{mode}\"\n")).Context);
    }

    [Fact]
    public async Task ProjectScopingOff_PrintsEveryPin()
    {
        Seed(store => Pin(store, "another project's rule", "acme/other"));

        Assert.Equal("{}", (await Run()).Raw);
        Assert.Contains("another project's rule", (await Run(config: "[tiers.pinned]\nproject_scoping = false\n")).Context);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("fork")]
    public async Task ResumeAndFork_AddOnlyTheRequest_EvenWithoutAReadableStore(string source)
    {
        File.WriteAllText(_db, "not a database");

        var printed = await Run(source);

        Assert.Equal(
            CallFirst + "`session_start`. It runs maintenance that nothing else does. If this conversation holds a message "
            + "that starts with \"Memory from earlier sessions, loaded by total-recall.\" and names no missing pinned directives, "
            + "pass `skip_memory: true`, which leaves that memory out of the result because you already have it. "
            + "Otherwise call it without `skip_memory`.",
            printed.Context);
        Assert.Null(printed.Message);
    }

    [Fact]
    public async Task HotMemoriesAlone_AreNotToComeTwiceEither()
    {
        Seed(store => Hot(store, "a hot memory"));

        Assert.Equal(Loaded + "\n\n## Hot memories\n- a hot memory", (await Run()).Context);
    }

    [Fact]
    public async Task NothingToLoad_IsSilent()
    {
        Assert.Equal("{}", (await Run()).Raw); // no database yet
        File.WriteAllBytes(_db, []);
        Assert.Equal("{}", (await Run()).Raw); // created, not filled yet
        Seed(_ => { });
        Assert.Equal("{}", (await Run()).Raw); // an empty store
    }

    [Fact]
    public async Task PinsThatDoNotFit_AreLeftOutWhole_AndBothAreTold()
    {
        // 12 pins of 1,000 to 1,011 characters: 9 fit under the limit, with the notice
        var pins = Enumerable.Range(0, 12).Select(i => $"pin{i:00} " + new string('x', 989 + i) + " end").ToList();
        Seed(store =>
        {
            foreach (var pin in pins) Pin(store, pin);
            Hot(store, "a hot memory");
        });

        var printed = await Run();

        var sent = pins.Where(pin => printed.Context!.Contains("\n- " + pin, StringComparison.Ordinal)).ToList();
        Assert.Equal(pins.Take(9), sent);
        Assert.Equal(9, printed.Context!.Split("\n- pin").Length - 1); // none is there in part
        var notice = printed.Context.IndexOf(
            "Incomplete: 3 of 12 pinned directives did not fit and are missing here. "
            + CallFirst + "`session_start`. It returns all of them, and runs maintenance that nothing else does.",
            StringComparison.Ordinal);
        Assert.InRange(notice, 0, printed.Context.IndexOf(PinnedBlockRenderer.Header, StringComparison.Ordinal));
        Assert.Equal(
            "total-recall: 9 of 12 pinned memories were loaded into this session, the rest did not fit. Shorten or unpin some to load them all.",
            printed.Message);
        Assert.Contains("`session_refresh`. It returns all of them", (await Run("clear")).Context);
        Assert.DoesNotContain("skip_memory", printed.Context);
    }

    [Fact]
    public async Task ALongPin_DoesNotKeepShorterOnesOut()
    {
        Seed(store =>
        {
            Pin(store, new string('x', Limit));
            Pin(store, "a short rule");
        });

        var printed = await Run();

        Assert.Contains("Incomplete: 1 of 2 pinned directives", printed.Context);
        Assert.EndsWith("\n- a short rule", printed.Context);
    }

    [Fact]
    public async Task NoPinFits_TheNoticeCountsThemAll_AndHotMemoriesStillLoad()
    {
        Seed(store =>
        {
            Pin(store, new string('x', Limit));
            Pin(store, new string('y', Limit));
            Hot(store, "a hot memory");
        });

        var printed = await Run();

        Assert.Contains("Incomplete: 2 of 2 pinned directives", printed.Context);
        Assert.DoesNotContain(PinnedBlockRenderer.Header, printed.Context);
        Assert.EndsWith("\n- a hot memory", printed.Context);
        Assert.StartsWith("total-recall: 0 of 2 pinned memories", printed.Message);
    }

    /// <summary>The last pin that fits fills the context to exactly the limit; one character more leaves it out.</summary>
    [Fact]
    public async Task TheLimitCountsTheWholeText_NotItsJson()
    {
        Seed(store => Pin(store, "\"\""));
        var frame = (await Run()).Context!.Length - 2;
        File.Delete(_db);
        var pin = new string('"', Limit - frame); // each takes two characters in the JSON
        Seed(store => Pin(store, pin));

        var printed = await Run();

        Assert.Equal(Limit, printed.Context!.Length);
        Assert.Null(printed.Message);

        File.Delete(_db);
        Seed(store => Pin(store, pin + '"'));
        Assert.Contains("Incomplete: 1 of 1 pinned directives", (await Run()).Context);
    }

    [Fact]
    public async Task HotMemories_FillTheRestOfTheLimit_WithoutANotice()
    {
        Seed(store =>
        {
            Pin(store, "a rule");
            for (var i = 0; i < 50; i++) Hot(store, $"memory {i} " + string.Concat(Enumerable.Repeat("some words. ", 60)));
        });

        var printed = await Run();

        Assert.StartsWith(Loaded, printed.Context);
        Assert.Null(printed.Message);
        Assert.DoesNotContain("Incomplete", printed.Context);
        Assert.InRange(printed.Context!.Length, Limit - 800, Limit);
    }

    /// <summary>Among these pins is one that leaves room for exactly the shortened line, without its line break.</summary>
    [Fact]
    public async Task AShortenedHotMemory_NeverPassesTheLimit()
    {
        Seed(store =>
        {
            Pin(store, "a rule");
            // its project makes the compact form longer than the line shortened to one sentence
            store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(
                "Use tabs in Go. Format every file with gofmt before you commit it.", Project: "acme/customer-portal-frontend"));
            Hot(store, "The API runs on port 8080.");
        });
        using (var conn = SqliteConnection.Open(_db, pooling: false))
            Exec(conn, "UPDATE hot_memories SET decay_score = 2 WHERE content LIKE 'The API%'");

        var shortened = new List<int>();
        for (var length = Limit - Loaded.Length - 147; length <= Limit - Loaded.Length - 97; length++)
        {
            using (var conn = SqliteConnection.Open(_db, pooling: false))
                Exec(conn, $"UPDATE hot_memories SET content = '{new string('p', length)}' WHERE sticky = 1");

            var context = (await Run()).Context!; // checks the limit

            Assert.Contains("\n- The API runs on port 8080.", context);
            if (context.EndsWith("8080.\n- Use tabs in Go. [...]", StringComparison.Ordinal))
                shortened.Add(context.Length);
        }
        Assert.Equal(Limit, shortened.Max());
    }

    [Fact]
    public async Task HotMemories_KeepToTheConfiguredTokenBudget()
    {
        Seed(store =>
        {
            for (var i = 0; i < 20; i++) Hot(store, $"memory {i} " + string.Concat(Enumerable.Repeat("word ", 40)));
        });

        var hot = (await Run(config: "[tiers.hot]\ntoken_budget = 100\n")).Context!.Split("## Hot memories\n")[1];

        Assert.InRange(HotContextBuilder.HeuristicEstimateTokens(hot), 30, 100);
    }

    [Fact]
    public async Task OldPinnedTables_CountAsNotMigrated()
    {
        Seed(store => Pin(store, "a rule"));
        using (var conn = SqliteConnection.Open(_db, pooling: false))
        {
            Exec(conn, "INSERT INTO pinned_memories (id, content, created_at, updated_at, last_accessed_at) VALUES ('p', 'old', 1, 1, 1)");
        }

        AssertReported(await Run(), "the database has not been migrated to this version yet");
    }

    [Fact]
    public async Task AnOlderSchema_CountsAsNotMigrated()
    {
        Seed(store => Pin(store, "a rule"));
        using (var conn = SqliteConnection.Open(_db, pooling: false))
            Exec(conn, "DELETE FROM _schema_version WHERE version = (SELECT MAX(version) FROM _schema_version)");

        AssertReported(await Run("compact"), "the database has not been migrated to this version yet", "session_refresh");
    }

    [Fact]
    public async Task ADatabaseMigratedWhileTheCommandWaits_IsLoaded()
    {
        Seed(store => Pin(store, "a rule"));
        using var conn = SqliteConnection.Open(_db, pooling: false);
        Exec(conn, "INSERT INTO pinned_memories (id, content, created_at, updated_at, last_accessed_at) VALUES ('p', 'old', 1, 1, 1)");

        var printed = await Run(retryFor: TimeSpan.FromSeconds(30), dbPath: () =>
        {
            new Thread(() => { Thread.Sleep(500); Exec(conn, "DELETE FROM pinned_memories"); }).Start();
            return _db;
        });

        Assert.Contains("\n- a rule", printed.Context);
        Assert.Null(printed.Message);
    }

    [Fact]
    public async Task ALockedOrBrokenDatabase_IsReported()
    {
        Seed(store => Pin(store, "a rule"));
        using (var conn = SqliteConnection.Open(_db, pooling: false))
        {
            Exec(conn, "PRAGMA locking_mode=EXCLUSIVE; CREATE TABLE held (x)");
            AssertReported(await Run(), "the database is locked or can't be read");
        }

        File.Delete(_db);
        File.WriteAllText(_db, new string('x', 5000));
        AssertReported(await Run(), "the database is locked or can't be read");
    }

    [Fact]
    public async Task AnUnreadableConfigOrPayload_IsReported_WithoutItsErrorMessage()
    {
        AssertReported(await Run(config: "[storage\nconnection_string = \"Password=hunter2\""), "the configuration can't be read");
        AssertReported(await Run(dbPath: () => throw new InvalidOperationException("hunter2")), "the configuration can't be read");
        AssertReported(await Run(input: "{\"source\":"), "the hook's input can't be read");
        AssertReported(await Run(input: "[]"), "the hook's input can't be read");
    }

    [Fact]
    public async Task ChangesNothing()
    {
        Seed(store => { Pin(store, "a rule"); Hot(store, "a hot memory"); });
        var before = File.ReadAllBytes(_db);

        await Run();

        Assert.Equal(before, File.ReadAllBytes(_db));
        Assert.Equal([_db], Directory.GetFiles(Path.GetDirectoryName(_db)!));
    }

    // A server that takes the connection and never answers, and one that isn't there. The SQLite file is not read instead.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APostgresServerThatDoesNotAnswer_IsReportedInTime(bool listening)
    {
        Seed(store => Pin(store, "a rule"));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        if (!listening) server.Stop();

        var clock = Stopwatch.StartNew();
        var printed = await Run(config: Postgres($"Host=127.0.0.1;Port={port};Username=me;Password=hunter2;Timeout=60"));

        AssertReported(printed, "the database server can't be reached or refused the connection");
        // the command retries for 4 seconds and the hook script ends it after 8
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 3.5);
    }

    [Theory]
    [InlineData("[storage]\nmode = \"postgres\"\n")]
    [InlineData("[storage]\nconnection_string = \"postgresql://me:hunter2@db/recall\"\n")]
    [InlineData("[storage]\nconnection_string = \"Password=hunter2\"\n")] // no host
    public async Task AnUnusablePostgresConnectionString_IsReported_WithoutRepeatingIt(string config)
    {
        AssertReported(await Run(config: config), "the Postgres connection string is missing or not valid");
    }

    [PgFact]
    public async Task Postgres_PrintsTheSameTextAsSqlite_AndChangesNothing()
    {
        void Write(IStore store)
        {
            Pin(store, "global \"rule\" →");
            Thread.Sleep(2); // entries are listed by the millisecond they were stored in
            Pin(store, "widgets rule", "acme/widgets");
            Thread.Sleep(2);
            Pin(store, "another project's rule", "acme/other");
            Pin(store, "pinned knowledge", type: ContentType.Knowledge);
            for (var i = 0; i < 40; i++)
            {
                Hot(store, $"memory {i} " + string.Concat(Enumerable.Repeat("some words. ", 60)));
                Thread.Sleep(2);
            }
            var last = store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("a memory with a low score"));
            store.Update(Tier.Hot, ContentType.Memory, last, new UpdateEntryOpts { DecayScore = 0.5 });
            store.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts("a warm memory"));
        }

        using var pg = new PgSchema();
        PostgresMigrationRunner.RunMigrations(pg.DataSource, 384);
        Write(new PostgresStore(pg.DataSource, "somebody", hotMaxEntries: 100));
        Seed(Write);
        var before = pg.Scalar("SELECT string_agg(t::text, '|' ORDER BY t.id) FROM memories t");

        foreach (var scoping in new[] { "true", "false" })
        {
            var settings = $"[tiers.pinned]\nproject_scoping = {scoping}\n";
            var printed = await Run(config: Postgres(pg.ConnectionString) + settings);

            Assert.Equal((await Run(config: settings)).Raw, printed.Raw);
            Assert.Contains("\n- memory 39 ", printed.Context);
            Assert.Contains("\n- widgets rule\n", printed.Context);
            Assert.Equal(scoping == "false", printed.Context!.Contains("another project's rule", StringComparison.Ordinal));
        }
        Assert.Equal(before, pg.Scalar("SELECT string_agg(t::text, '|' ORDER BY t.id) FROM memories t"));
    }

    [PgFact]
    public async Task APostgresDatabaseThatIsNotMigrated_IsReported_AndLeftAsItIs()
    {
        const string reason = "the database has not been migrated to this version yet";
        using var pg = new PgSchema();
        var config = Postgres(pg.ConnectionString);

        AssertReported(await Run(config: config), reason); // the server never set it up
        Assert.Equal(0L, pg.Scalar("SELECT count(*) FROM pg_tables WHERE schemaname = current_schema()"));

        PostgresMigrationRunner.RunMigrations(pg.DataSource, 384);
        Assert.Equal("{}", (await Run(config: config)).Raw); // an empty store

        pg.Scalar("DELETE FROM _schema_version WHERE version = (SELECT MAX(version) FROM _schema_version)");
        AssertReported(await Run("clear", config: config), reason, "session_refresh");
    }

    [PgFact]
    public async Task ALockedPostgresTable_IsReported()
    {
        using var pg = new PgSchema();
        PostgresMigrationRunner.RunMigrations(pg.DataSource, 384);
        using (var conn = pg.DataSource.OpenConnection())
        using (var held = conn.BeginTransaction())
        {
            using var cmd = new NpgsqlCommand("LOCK TABLE memories IN ACCESS EXCLUSIVE MODE", conn, held);
            cmd.ExecuteNonQuery();
            AssertReported(await Run(config: Postgres(pg.ConnectionString)), "the database is locked or can't be read");
        }
    }

    [PgFact]
    public async Task ARefusedPostgresLogin_IsReportedWithoutARetry_AndAMissingDatabaseIsRetried()
    {
        var retryFor = TimeSpan.FromSeconds(3);
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")!);

        settings.Password = "wrong";
        var clock = Stopwatch.StartNew();
        AssertReported(
            await Run(config: Postgres(settings.ConnectionString), retryFor: retryFor), "the database server refused the login");
        Assert.True(clock.Elapsed < retryFor, $"{clock.Elapsed}");

        settings = new(Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")!) { Database = "tr_no_such_database" };
        clock.Restart();
        AssertReported(
            await Run(config: Postgres(settings.ConnectionString), retryFor: retryFor),
            "the database server can't be reached or refused the connection");
        Assert.True(clock.Elapsed >= retryFor, $"{clock.Elapsed}");
    }

    private static string Postgres(string connectionString) =>
        $"[storage]\nconnection_string = '{connectionString}'\n";

    private sealed class PgFactAttribute : FactAttribute
    {
        public PgFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")))
                Skip = "Set TOTAL_RECALL_TEST_PG_CONN to run Postgres integration tests.";
        }
    }

    /// <summary>A schema of the test's own, dropped at the end.</summary>
    private sealed class PgSchema : IDisposable
    {
        private readonly string _name = $"tr_startup_{Guid.NewGuid():N}";

        public PgSchema()
        {
            var admin = Environment.GetEnvironmentVariable("TOTAL_RECALL_TEST_PG_CONN")!;
            using (var dataSource = NpgsqlDataSource.Create(admin))
            using (var cmd = dataSource.CreateCommand(
                $"CREATE EXTENSION IF NOT EXISTS vector SCHEMA public; CREATE SCHEMA {_name}"))
                cmd.ExecuteNonQuery();
            ConnectionString = new NpgsqlConnectionStringBuilder(admin) { SearchPath = $"{_name},public" }.ConnectionString;
            DataSource = NpgsqlDataSource.Create(ConnectionString);
        }

        public string ConnectionString { get; }

        public NpgsqlDataSource DataSource { get; }

        public object? Scalar(string sql)
        {
            using var cmd = DataSource.CreateCommand(sql);
            return cmd.ExecuteScalar();
        }

        public void Dispose()
        {
            Scalar($"DROP SCHEMA {_name} CASCADE");
            DataSource.Dispose();
        }
    }

    [Theory]
    [InlineData()]
    [InlineData("--host")]
    [InlineData("--host", "another-host")]
    public async Task WithoutAKnownHost_IsAUsageError(params string[] args)
    {
        Assert.Equal(2, await CliApp.RunAsync(["startup-context", .. args]));
    }

    private static void Exec(Microsoft.Data.Sqlite.SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
