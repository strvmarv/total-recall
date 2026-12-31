// panel act: one memory action for a panel that has no running server. These tests run it as the command does, on a
// database made and stamped as a server would leave it.

namespace TotalRecall.Server.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Core;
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

    private static string Request(string tool, object arguments, string? projectDir = null) =>
        JsonSerializer.Serialize(projectDir is null
            ? new { tool, arguments }
            : (object)new { tool, arguments, projectDir });

    /// <summary>The tool's own answer, which must be a result and not a refusal.</summary>
    private async Task<(string Text, bool IsError)> Act(string request, PanelActOptions? options = null)
    {
        using var answer = JsonDocument.Parse(await Run(request, options));
        Assert.Equal("done", answer.RootElement.GetProperty("state").GetString());
        var result = answer.RootElement.GetProperty("result");
        return (result.GetProperty("content")[0].GetProperty("text").GetString()!,
            result.TryGetProperty("isError", out var error) && error.GetBoolean());
    }

    private async Task<string> Add(string content, PanelActOptions? options = null, string? projectDir = null)
    {
        var (text, isError) = await Act(Request("memory_store", new { content }, projectDir), options);
        Assert.False(isError, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetString()!;
    }

    private T Read<T>(Func<SqliteStore, T> read)
    {
        using var conn = SqliteConnection.Open(Db, pooling: false);
        return read(new SqliteStore(conn));
    }

    private Entry? Warm(string id) => Read(s => s.Get(Tier.Warm, ContentType.Memory, id));
    private Entry? Hot(string id) => Read(s => s.Get(Tier.Hot, ContentType.Memory, id));

    [Fact]
    public async Task Store_AddsTheMemory()
    {
        Seed();

        var id = await Add("tabs, not spaces");

        Assert.Equal("tabs, not spaces", Warm(id)!.Content);
    }

    [Fact]
    public async Task Update_ChangesTheText()
    {
        Seed();
        var id = await Add("tabs");

        var (_, isError) = await Act(Request("memory_update", new { id, content = "spaces" }));

        Assert.False(isError);
        Assert.Equal("spaces", Warm(id)!.Content);
    }

    [Fact]
    public async Task Delete_Removes()
    {
        Seed();
        var id = await Add("tabs");

        var (text, _) = await Act(Request("memory_delete", new { id }));

        Assert.Contains("\"deleted\":true", text, StringComparison.Ordinal);
        Assert.Null(Warm(id));
    }

    [Fact]
    public async Task PinThenUnpin_MovesItToHotAndReleasesIt()
    {
        Seed();
        var id = await Add("tabs");

        await Act(Request("memory_pin", new { id }));
        Assert.True(Read(s => s.IsSticky(ContentType.Memory, id)));

        await Act(Request("memory_unpin", new { id }));
        // released, not moved: it stays in hot as any earned resident does
        Assert.False(Read(s => s.IsSticky(ContentType.Memory, id)));
        Assert.NotNull(Hot(id));
    }

    [Fact]
    public async Task PinTooLong_IsAnErrorResultNamingTheLimit()
    {
        Seed();
        var id = await Add(new string('x', 1201));

        var (text, isError) = await Act(Request("memory_pin", new { id }));

        Assert.True(isError);
        Assert.Contains("hot entries are limited to", text, StringComparison.Ordinal);
        Assert.NotNull(Warm(id));
    }

    [Fact]
    public async Task Search_FindsIt()
    {
        Seed();
        var id = await Add("tabs, not spaces");

        var (text, isError) = await Act(Request("panel_search", new { kind = "memory", query = "tabs" }));

        Assert.False(isError, text);
        Assert.Contains(id, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Insights_AnswersNearDuplicates()
    {
        Seed();
        var first = await Add("tabs, not spaces");
        var second = await Add("spaces, never tabs");

        var (text, isError) = await Act(Request("insights", new { }));

        Assert.False(isError, text);
        var group = JsonDocument.Parse(text).RootElement.GetProperty("nearDuplicates")[0];
        Assert.Equal(
            new[] { first, second }.Order(),
            group.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("id").GetString()).Order());
    }

    [Fact]
    public async Task Store_WithProjectDir_UsesItsProject()
    {
        Seed();
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, ".git", "config"), "[remote \"origin\"]\n\turl = git@github.com:Some/Thing.git\n");

        var id = await Add("here", projectDir: repo);

        Assert.Equal("some/thing", Warm(id)!.Project.Value);
    }

    [Fact]
    public async Task Store_WithAFolderThatIsNoProject_StoresNothing()
    {
        Seed();

        var answer = await Run(Request("memory_store", new { content = "x" }, Path.Combine(_root, "none")));

        Assert.Equal(Refused("noProject"), answer);
        Assert.Equal(0, Read(s => s.Count(Tier.Warm, ContentType.Memory)));
    }

    [Fact]
    public async Task Cortex_QueuesTheChange()
    {
        Seed();
        var cortex = Options("[storage]\nmode = \"cortex\"\n[cortex]\nurl = \"http://127.0.0.1:1\"\npat = \"p\"\n");

        await Add("tabs", cortex);

        using var conn = SqliteConnection.Open(Db, pooling: false);
        using var command = conn.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sync_queue";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public async Task ADatabaseThatIsNotReady_RunsNoTool()
    {
        Seed(stamp: false);

        Assert.Equal(Refused("embedder"), await Run(Request("memory_store", new { content = "x" })));
        Assert.Equal(0, Read(s => s.Count(Tier.Warm, ContentType.Memory)));
    }
}
