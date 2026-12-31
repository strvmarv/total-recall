// panel act: one memory action for a panel that has no running server. These tests run it as the command does, on a
// database made and stamped as a server would leave it.

namespace TotalRecall.Server.Tests;

using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;

public sealed class PanelActTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-panelact-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingFakeEmbedder _embedder = new();

    public PanelActTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private string Db => Path.Combine(_root, "total-recall.db");

    private PanelActOptions Options(string toml = "", string? pathVariable = "")
    {
        var path = Path.Combine(_root, "config.toml");
        File.WriteAllText(path, toml);
        return new PanelActOptions(
            () => new ConfigLoader().LoadEffectiveConfig(path), () => Db, _ => _embedder, pathVariable);
    }

    private async Task<string> Run(string request, PanelActOptions? options = null)
    {
        var output = new StringWriter();
        Assert.Equal(0, await PanelAct.RunAsync(new StringReader(request), output, options ?? Options()));
        return Assert.Single(output.ToString().Split(output.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    private void Seed(Action<SqliteStore>? more = null, bool stamp = true)
    {
        using var conn = SqliteConnection.Open(Db, pooling: false);
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        if (stamp) EmbedderFingerprint.Restamp(store, _embedder);
        more?.Invoke(store);
    }

    private void Sql(string statement)
    {
        using var conn = SqliteConnection.Open(Db, pooling: false);
        using var command = conn.CreateCommand();
        command.CommandText = statement;
        command.ExecuteNonQuery();
    }

    private static string Refused(string reason) => $$"""{"state":"refused","reason":"{{reason}}"}""";

    private async Task RefusedAndUntouched(string reason, PanelActOptions? options = null)
    {
        var before = File.ReadAllBytes(Db);
        var sidecars = (File.Exists(Db + "-wal"), File.Exists(Db + "-shm"));

        Assert.Equal(Refused(reason), await Run("{}", options));

        Assert.Equal(before, File.ReadAllBytes(Db));
        Assert.Equal(sidecars, (File.Exists(Db + "-wal"), File.Exists(Db + "-shm")));
    }

    [Fact]
    public async Task Check_ReadyDatabase_AnswersReadyWithThePinLimit()
    {
        Seed();

        Assert.Equal("""{"state":"ready","pinMaxChars":1200}""", await Run("{}"));
    }

    [Fact]
    public async Task NoDatabase_IsRefused_AndNoneIsCreated()
    {
        Assert.Equal(Refused("noDatabase"), await Run("{}"));
        Assert.False(File.Exists(Db));
    }

    [Fact]
    public async Task OlderSchema_IsRefused()
    {
        Seed();
        Sql("DELETE FROM _schema_version WHERE version = (SELECT MAX(version) FROM _schema_version)");

        await RefusedAndUntouched("version");
    }

    [Fact]
    public async Task NewerSchema_IsRefused()
    {
        Seed();
        Sql("INSERT INTO _schema_version (version, applied_at) VALUES (999, 0)");

        await RefusedAndUntouched("version");
    }

    [Fact]
    public async Task OtherEmbedder_IsRefused()
    {
        Seed();
        Sql("UPDATE _meta SET value = 'another' WHERE value = 'fake'");

        await RefusedAndUntouched("embedder");
    }

    [Fact]
    public async Task NoStamp_IsRefused()
    {
        Seed(stamp: false);

        await RefusedAndUntouched("embedder");
    }

    [Theory]
    [InlineData("[storage]\nmode = \"postgres\"\nconnection_string = \"Host=nowhere\"\n", "postgres")]
    [InlineData("[storage]\nmode = \"cortex\"\n", "fallback")]
    [InlineData("[storage]\nmode = \"git\"\n[git_sync]\nremote = \"git@example.com:a/b.git\"\n", "fallback")]
    public async Task AStorageThatCannotBeWritten_IsRefused(string toml, string reason)
    {
        Seed();

        await RefusedAndUntouched(reason, Options(toml));
    }

    [Fact]
    public async Task PendingWal_IsLocked()
    {
        Seed();
        File.WriteAllBytes(Db + "-wal", [1, 2, 3]);

        await RefusedAndUntouched("locked");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"tool":"config_set","arguments":{}}""")]
    [InlineData("""{"tool":"memory_delete"}""")]
    [InlineData("""{"tool":7,"arguments":{}}""")]
    [InlineData("""{"arguments":{}}""")]
    public async Task ARequestThatIsNone_IsBad(string request)
    {
        Seed();

        Assert.Equal(Refused("badRequest"), await Run(request));
    }
}
