// Plan 6 Task 6.0d — ImportHostHandler contract tests.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Server.Handlers;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;
using SqliteConnection = TotalRecall.Infrastructure.Storage.SqliteConnection;

namespace TotalRecall.Server.Tests;

/// <summary>The docs-lock tests change the working directory, which the project-docs importer reads.</summary>
[Collection("process-environment-console")]
public sealed class ImportHostHandlerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-import-host-" + Guid.NewGuid().ToString("N"));
    private readonly string _savedCwd = Directory.GetCurrentDirectory();

    public ImportHostHandlerTests()
    {
        Directory.CreateDirectory(Repo);
        File.WriteAllText(Path.Combine(_dir, ".git"), ""); // no repository above, whatever TMPDIR is
        using var conn = SqliteConnection.Open(Db, pooling: false);
        MigrationRunner.RunMigrations(conn);
    }

    private string Repo => Path.Combine(_dir, "repo");
    private string Db => Path.Combine(_dir, "total-recall.db");

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_savedCwd);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }


    private static JsonElement Args(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static IReadOnlyList<IImporter> TwoFakes(bool claudeDetected = true)
    {
        return new List<IImporter>
        {
            new FakeImporter("claude-code", detect: claudeDetected)
            {
                MemoriesResult = new ImportResult(Imported: 3, Skipped: 1, Errors: Array.Empty<string>()),
                KnowledgeResult = new ImportResult(Imported: 2, Skipped: 0, Errors: Array.Empty<string>()),
            },
            new FakeImporter("copilot-cli", detect: false),
        };
    }

    [Fact]
    public async Task HappyPath_ReturnsPerSourceSummary()
    {
        var handler = new ImportHostHandler(() => TwoFakes());
        var result = await handler.ExecuteAsync(null, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        Assert.Equal(2, doc.RootElement.GetProperty("count").GetInt32());
        var results = doc.RootElement.GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());

        var claude = results[0];
        Assert.Equal("claude-code", claude.GetProperty("source").GetString());
        Assert.True(claude.GetProperty("detected").GetBoolean());
        Assert.Equal(3, claude.GetProperty("memories_imported").GetInt32());
        Assert.Equal(2, claude.GetProperty("knowledge_imported").GetInt32());
        Assert.Equal(1, claude.GetProperty("skipped").GetInt32());

        var copilot = results[1];
        Assert.Equal("copilot-cli", copilot.GetProperty("source").GetString());
        Assert.False(copilot.GetProperty("detected").GetBoolean());
        Assert.Equal(0, copilot.GetProperty("memories_imported").GetInt32());
    }

    [Fact]
    public async Task SourceFilter_RestrictsToNamedImporter()
    {
        IReadOnlyList<IImporter> all = TwoFakes();
        var handler = new ImportHostHandler(() => all);
        var result = await handler.ExecuteAsync(
            Args("""{"source":"claude-code"}"""),
            CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
        Assert.Equal("claude-code", doc.RootElement.GetProperty("results")[0].GetProperty("source").GetString());
    }

    [Fact]
    public async Task DryRun_SkipsImport()
    {
        var fakes = TwoFakes();
        var handler = new ImportHostHandler(() => fakes);
        var result = await handler.ExecuteAsync(
            Args("""{"dry_run":true}"""),
            CancellationToken.None);

        var claude = (FakeImporter)fakes[0];
        Assert.Equal(0, claude.ImportMemoriesCalls);
        Assert.Equal(0, claude.ImportKnowledgeCalls);
        Assert.Equal(1, claude.ScanCalls);

        using var doc = JsonDocument.Parse(result.Content[0].Text);
        var claudeResult = doc.RootElement.GetProperty("results")[0];
        Assert.Equal(0, claudeResult.GetProperty("memories_imported").GetInt32());
        Assert.True(claudeResult.GetProperty("detected").GetBoolean());
    }

    [Fact]
    public async Task InvalidDryRun_Throws()
    {
        var handler = new ImportHostHandler(() => TwoFakes());
        await Assert.ThrowsAsync<ArgumentException>(
            () => handler.ExecuteAsync(Args("""{"dry_run":"yes"}"""), CancellationToken.None));
    }

    [Fact]
    public async Task JsonRoundtrip_DtoShape()
    {
        var handler = new ImportHostHandler(() => TwoFakes());
        var result = await handler.ExecuteAsync(null, CancellationToken.None);
        var dto = JsonSerializer.Deserialize(result.Content[0].Text, JsonContext.Default.ImportHostResultDto);
        Assert.NotNull(dto);
        Assert.Equal(2, dto!.Count);
        Assert.Equal("claude-code", dto.Results[0].Source);
    }

    [Fact]
    public void Name_Is_import_host()
    {
        var handler = new ImportHostHandler(() => TwoFakes());
        Assert.Equal("import_host", handler.Name);
    }

    // ---- the docs lock ----

    private static IReadOnlyList<IImporter> TwoTools(out FakeImporter first, out FakeImporter second)
    {
        first = new FakeImporter("claude-code", detect: true)
        {
            MemoriesResult = new ImportResult(Imported: 3, Skipped: 0, Errors: Array.Empty<string>()),
            KnowledgeResult = new ImportResult(Imported: 2, Skipped: 0, Errors: Array.Empty<string>()),
        };
        second = new FakeImporter("cursor", detect: true)
        {
            MemoriesResult = new ImportResult(Imported: 1, Skipped: 0, Errors: Array.Empty<string>()),
            KnowledgeResult = new ImportResult(Imported: 4, Skipped: 0, Errors: Array.Empty<string>()),
        };
        return [first, second];
    }

    private static async Task<JsonElement> Run(ImportHostHandler handler, string? args = null)
    {
        var result = await handler.ExecuteAsync(args is null ? null : Args(args), CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        return doc.RootElement.Clone();
    }

    private static int[] Counts(JsonElement answer, string field) =>
        answer.GetProperty("results").EnumerateArray().Select(r => r.GetProperty(field).GetInt32()).ToArray();

    private List<string> Rows(string sql)
    {
        using var conn = SqliteConnection.Open(Db, pooling: false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetValue(0).ToString()!);
        return rows;
    }

    private List<string> LockRows() => Rows($"SELECT value FROM _meta WHERE key = '{DocsLock.MetaKey}'");

    /// <summary>The production session over this test's database, for a repository with two docs.</summary>
    private ImportHostHandler OverRepository(HookEmbedder embedder)
    {
        File.WriteAllText(Path.Combine(Repo, "README.md"), "# Readme\n\nThe readme.\n");
        File.WriteAllText(Path.Combine(Repo, "CONTRIBUTING.md"), "# Contributing\n\nThe contributing guide.\n");
        Directory.SetCurrentDirectory(Repo);
        return new ImportHostHandler(() => HostImportSession.Open(Db, embedder));
    }

    private sealed class HookEmbedder : IEmbedder, IDisposable
    {
        private readonly RecordingFakeEmbedder _inner = new();
        public Action<string>? OnEmbed { get; set; }
        public bool Disposed { get; private set; }
        public EmbedderDescriptor Descriptor => _inner.Descriptor;

        public float[] Embed(string text)
        {
            OnEmbed?.Invoke(text);
            return _inner.Embed(text);
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task WhileTheLockIsHeld_MemoriesOnly_AndSaysSo()
    {
        using var held = DocsLock.TryAcquire(Db);
        var tools = TwoTools(out var first, out var second);
        var closed = 0;

        var answer = await Run(new ImportHostHandler(
            () => new HostImportSession(tools, () => DocsLock.TryAcquire(Db), () => closed++)));

        Assert.Equal(HostImportSession.KnowledgeSkippedNote, answer.GetProperty("knowledgeSkipped").GetString());
        Assert.Equal([3, 1], Counts(answer, "memories_imported"));
        Assert.Equal([0, 0], Counts(answer, "knowledge_imported"));
        Assert.Equal(0, first.ImportKnowledgeCalls + second.ImportKnowledgeCalls);
        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task ADatabaseThatStaysBusy_CountsAsAHeldLock()
    {
        var tools = TwoTools(out var first, out _);

        var answer = await Run(new ImportHostHandler(
            () => new HostImportSession(tools, () => throw new SqliteException("database is locked", 5))));

        Assert.Equal(HostImportSession.KnowledgeSkippedNote, answer.GetProperty("knowledgeSkipped").GetString());
        Assert.Equal([3, 1], Counts(answer, "memories_imported"));
        Assert.Equal(0, first.ImportKnowledgeCalls);
    }

    /// <summary>Through the real writer, which asks in every file's transaction whether the lock is still ours.</summary>
    [Fact]
    public async Task ALockLostOnTheWay_IsSaid_NotThrown()
    {
        var embedder = new HookEmbedder
        {
            OnEmbed = text =>
            {
                if (text.Contains("The contributing guide.")) Rows($"DELETE FROM _meta WHERE key = '{DocsLock.MetaKey}'");
            },
        };

        var answer = await Run(OverRepository(embedder), """{"source":"project-docs"}""");

        Assert.Equal(HostImportSession.KnowledgeSkippedNote, answer.GetProperty("knowledgeSkipped").GetString());
        Assert.Equal(["README.md"], Rows("SELECT source_path FROM import_log").Select(Path.GetFileName));
        Assert.True(embedder.Disposed);
    }

    [Fact]
    public async Task WhenFree_KnowledgeIsImported_AndTheLockIsReleased()
    {
        var lockedMeanwhile = false;
        var embedder = new HookEmbedder { OnEmbed = _ => lockedMeanwhile |= LockRows().Count == 1 };

        var answer = await Run(OverRepository(embedder), """{"source":"project-docs"}""");

        Assert.False(answer.TryGetProperty("knowledgeSkipped", out _));
        Assert.Equal([2], Counts(answer, "knowledge_imported"));
        Assert.True(lockedMeanwhile);
        Assert.Empty(LockRows());
        Assert.True(embedder.Disposed);
    }

    [Fact]
    public async Task AFailingKnowledgeImport_ReleasesTheLock_AndClosesTheConnection()
    {
        var tools = TwoTools(out var first, out _);
        var lockedMeanwhile = false;
        first.OnKnowledge = () =>
        {
            lockedMeanwhile = LockRows().Count == 1;
            throw new InvalidOperationException("broken");
        };
        using var conn = SqliteConnection.Open(Db, pooling: false);
        var handler = new ImportHostHandler(
            () => new HostImportSession(tools, () => DocsLock.TryAcquire(Db), conn.Dispose));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(handler));

        Assert.True(lockedMeanwhile);
        Assert.Empty(LockRows());
        Assert.Equal(System.Data.ConnectionState.Closed, conn.State);
    }

    [Fact]
    public async Task ACollectionRemovedOnTheWay_EndsThatImport_NotTheCall()
    {
        var tools = TwoTools(out var first, out _);
        first.OnKnowledge = () => throw new ImportStoppedException(ImportStopReason.CollectionGone);

        var answer = await Run(new ImportHostHandler(() => tools));

        Assert.False(answer.TryGetProperty("knowledgeSkipped", out _));
        Assert.Equal([0, 4], Counts(answer, "knowledge_imported"));
    }

    [Fact]
    public async Task DryRun_TakesNoLock()
    {
        var tools = TwoTools(out _, out _);
        var asked = 0;

        var answer = await Run(
            new ImportHostHandler(() => new HostImportSession(tools, () => { asked++; return null; })),
            """{"dry_run":true}""");

        Assert.Equal(0, asked);
        Assert.False(answer.TryGetProperty("knowledgeSkipped", out _));
    }
}
