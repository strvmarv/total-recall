using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Panel;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands;

// in the non-parallel collection, as the other panel commands' tests: the command registry is process-wide
[Collection("ConsoleCapture")]
public sealed class PanelReviewCommandTests : IDisposable
{
    private const string Usage = "Usage: total-recall panel review [show <id>] [--json]";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-reviewcmd-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public PanelReviewCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private string Db => Path.Combine(_root, "total-recall.db");

    private PanelReviewCommand Command() => new(
        () => SyncEnvironmentFactory.CreateReview(
            ConfigLoader.ConfigFrom(new ConfigLoader().LoadEffectiveTable(Path.Combine(_root, "config.toml"))), // absent: the defaults
            null, Db, Path.Combine(_root, "config.toml"), "9.9.9", _ => { }, pathVariable: null, embedder: null, out _),
        _out, _err);

    private void Seed(string id, string content)
    {
        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(Db, pooling: false);
        MigrationRunner.RunMigrations(conn);
        new SqliteStore(conn).Insert(Tier.Warm, ContentType.Memory,
            new InsertEntryOpts(Content: content, Id: id, CreatedAt: 1_700_000_000_000L));
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO git_sync_entry (entry_id, state, blocked_hash, blocked_reason) VALUES ($id, 'active', 'x', 'secret-detected')";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private string[] Lines() => _out.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task List_Json_PrintsOneLineAndExits0()
    {
        Seed("abc", "Held.");

        Assert.Equal(0, await Command().RunAsync(["--json"]));

        Assert.Equal(
            "{\"items\":[{\"kind\":\"held-back\",\"id\":\"abc\",\"state\":null,\"direction\":null,\"arrivedAt\":null,\"reason\":\"secret-detected\",\"preview\":\"Held.\"}]}",
            Assert.Single(Lines()));
    }

    [Fact]
    public async Task List_Plain_PrintsOneFactPerLine()
    {
        Seed("abc", "Held.");

        Assert.Equal(0, await Command().RunAsync([]));

        Assert.Equal(
            ["kind: held-back", "  id: abc", "  state: -", "  direction: -", "  arrived at: -", "  reason: secret-detected", "  preview: Held."],
            Lines());
    }

    [Fact]
    public async Task Show_Json_TakesADashedId()
    {
        Seed("--json", "Held.");

        Assert.Equal(0, await Command().RunAsync(["show", "--json", "--json"]));

        var line = Assert.Single(Lines());
        Assert.StartsWith("{\"reviews\":[],\"heldBack\":{\"reason\":\"secret-detected\",\"state\":\"shown\",\"text\":\"Held.\",", line);
    }

    [Fact]
    public async Task Show_Plain_PrintsTheTextBehindABar()
    {
        Seed("-x", "one\ntwo");

        Assert.Equal(0, await Command().RunAsync(["show", "-x"]));

        var lines = Lines();
        Assert.Equal(["held back: secret-detected", "  state: shown", "  tags: -", "  project: -", "  scope: user:local"], lines.Take(5));
        Assert.StartsWith("  hash: ", lines[5]);
        Assert.Equal(["  | one", "  | two"], lines.Skip(6));
    }

    [Fact]
    public async Task MissingDatabase_IsEmpty()
    {
        Assert.Equal(0, await Command().RunAsync(["--json"]));

        Assert.Equal("{\"items\":[]}", Assert.Single(Lines()));
        Assert.False(File.Exists(Db));
    }

    [Fact]
    public async Task EnvironmentThatCannotBeBuilt_IsNull_AndExits0()
    {
        var command = new PanelReviewCommand(() => throw new InvalidOperationException("boom"), _out, _err);

        Assert.Equal(0, await command.RunAsync(["--json"]));
        Assert.Equal(0, await command.RunAsync(["show", "a", "--json"]));

        Assert.Equal(["{\"items\":null}", "{\"reviews\":null,\"heldBack\":null}"], Lines());
    }

    [Theory]
    [InlineData("--nope")]
    [InlineData("show")]
    [InlineData("list")]
    public async Task UsageError_Returns2(string argument)
    {
        Assert.Equal(2, await Command().RunAsync([argument]));
        Assert.Contains(Usage, _err.ToString());
    }

    [Fact]
    public async Task ASecondShow_Returns2() => Assert.Equal(2, await Command().RunAsync(["show", "a", "show", "b"]));

    [Fact]
    public void IsRegisteredAsPanelReview() =>
        Assert.Contains(CliApp.GetRegistryForTestsInternal(), c => c.Group == "panel" && c.Name == "review");
}
