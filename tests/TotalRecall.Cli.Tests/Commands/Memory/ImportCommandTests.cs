// tests/TotalRecall.Cli.Tests/Commands/Memory/ImportCommandTests.cs
//
// Plan 5 Task 5.6 — coverage for the memory import CLI verb.

using System;
using System.IO;
using System.Threading.Tasks;
using TotalRecall.Cli.Commands.Memory;
using TotalRecall.Cli.Tests.TestSupport;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Memory;

[Collection("ConsoleCapture")]
public sealed class ImportCommandTests : IDisposable
{
    private readonly TextWriter _origOut;
    private readonly TextWriter _origErr;
    private readonly StringWriter _outWriter = new();
    private readonly StringWriter _errWriter = new();

    public ImportCommandTests()
    {
        _origOut = Console.Out;
        _origErr = Console.Error;
        Console.SetOut(_outWriter);
        Console.SetError(_errWriter);
    }

    public void Dispose()
    {
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
    }

    private static (ImportCommand Cmd, FakeStore Store, FakeVectorSearch Vec, RecordingEmbedder Emb, StringWriter Out) MakeCmd()
    {
        var store = new FakeStore();
        var vec = new FakeVectorSearch();
        var emb = new RecordingEmbedder();
        var sw = new StringWriter();
        var cmd = new ImportCommand(store, vec, emb, sw);
        return (cmd, store, vec, emb, sw);
    }

    private static string WriteTempFile(string content)
    {
        var p = Path.Combine(Path.GetTempPath(), $"tr-import-{Guid.NewGuid():N}.json");
        File.WriteAllText(p, content);
        return p;
    }

    [Fact]
    public async Task CliImport_NonDefaultScope()
    {
        using var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn, "team:x");
        var cmd = new ImportCommand(store, new FakeVectorSearch(), new RecordingEmbedder(), new StringWriter());
        var p = WriteTempFile("{\"entries\":[{\"content\":\"scoped\"}]}");
        try
        {
            Assert.Equal(0, await cmd.RunAsync(new[] { p }));
            Assert.Equal("team:x", Assert.Single(store.List(Tier.Warm, ContentType.Memory)).Scope);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task MissingPath_ReturnsExit2()
    {
        var (cmd, _, _, _, _) = MakeCmd();
        var code = await cmd.RunAsync(Array.Empty<string>());
        Assert.Equal(2, code);
        Assert.Contains("<path>", _errWriter.ToString());
    }

    [Fact]
    public async Task NonexistentFile_ReturnsExit1()
    {
        var (cmd, _, _, _, _) = MakeCmd();
        var code = await cmd.RunAsync(new[] { "/nonexistent/path/abc.json" });
        Assert.Equal(1, code);
        Assert.Contains("Failed to read file", _errWriter.ToString());
    }

    [Fact]
    public async Task InvalidJson_ReturnsExit1()
    {
        var (cmd, _, _, _, _) = MakeCmd();
        var p = WriteTempFile("{ not valid json");
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(1, code);
            Assert.Contains("Invalid JSON", _errWriter.ToString());
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task MissingEntriesArray_ReturnsExit1()
    {
        var (cmd, _, _, _, _) = MakeCmd();
        var p = WriteTempFile("{\"version\":1}");
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(1, code);
            Assert.Contains("missing entries", _errWriter.ToString());
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task HappyPath_ImportsThree()
    {
        var (cmd, store, vec, emb, sw) = MakeCmd();
        var body = "{\"version\":1,\"exported_at\":123,\"entries\":[" +
            "{\"id\":\"x1\",\"content\":\"alpha\",\"tier\":\"hot\",\"content_type\":\"memory\",\"tags\":[\"t1\"]}," +
            "{\"id\":\"x2\",\"content\":\"beta\",\"tier\":\"warm\",\"content_type\":\"memory\",\"tags\":[]}," +
            "{\"id\":\"x3\",\"content\":\"gamma\",\"tier\":\"cold\",\"content_type\":\"knowledge\",\"tags\":[]}" +
            "]}";
        var p = WriteTempFile(body);
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            Assert.Equal(3, store.InsertCalls.Count);
            Assert.Equal(3, vec.Inserts.Count);
            Assert.Equal(3, emb.Calls.Count);
            Assert.Contains("imported 3, skipped 0", sw.ToString());
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task DedupById_SkipsExisting()
    {
        var (cmd, store, _, _, sw) = MakeCmd();
        store.Seed(Tier.Hot, ContentType.Memory, EntryFactory.Make(id: "X", content: "preexisting"));
        var body = "{\"entries\":[{\"id\":\"X\",\"content\":\"brand new content\",\"tier\":\"hot\",\"content_type\":\"memory\"}]}";
        var p = WriteTempFile(body);
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            // Only the seeded insert happened; no new insert calls.
            Assert.Empty(store.InsertCalls);
            Assert.Contains("imported 0, skipped 1", sw.ToString());
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task DedupByContent_SkipsDuplicate()
    {
        var (cmd, store, _, _, sw) = MakeCmd();
        store.Seed(Tier.Hot, ContentType.Memory, EntryFactory.Make(id: "X", content: "hello"));
        var body = "{\"entries\":[{\"id\":\"other\",\"content\":\"hello\",\"tier\":\"hot\",\"content_type\":\"memory\"}]}";
        var p = WriteTempFile(body);
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            Assert.Empty(store.InsertCalls);
            Assert.Contains("imported 0, skipped 1", sw.ToString());
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task InvalidContent_Skipped()
    {
        var (cmd, store, _, _, sw) = MakeCmd();
        var body = "{\"entries\":[" +
            "{\"id\":\"a\",\"content\":123}," + // non-string content
            "{\"id\":\"b\",\"content\":\"\"}," + // empty content
            "{\"id\":\"c\",\"content\":\"ok\",\"tier\":\"hot\",\"content_type\":\"memory\"}" +
            "]}";
        var p = WriteTempFile(body);
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            Assert.Single(store.InsertCalls);
            Assert.Contains("imported 1, skipped 2", sw.ToString());
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task DryRun_DoesNotTouchStoreOrEmbedder()
    {
        var (cmd, store, vec, emb, sw) = MakeCmd();
        var body = "{\"entries\":[{\"id\":\"a\",\"content\":\"alpha\",\"tier\":\"hot\",\"content_type\":\"memory\"}]}";
        var p = WriteTempFile(body);
        try
        {
            var code = await cmd.RunAsync(new[] { p, "--dry-run" });
            Assert.Equal(0, code);
            Assert.Empty(store.InsertCalls);
            Assert.Empty(vec.Inserts);
            Assert.Empty(emb.Calls);
            Assert.Contains("DRY RUN", sw.ToString());
            Assert.Contains("would import 1", sw.ToString());
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task InvalidTier_FallsBackToWarm()
    {
        var (cmd, store, _, _, _) = MakeCmd();
        var body = "{\"entries\":[{\"id\":\"a\",\"content\":\"alpha\",\"tier\":\"bogus\",\"content_type\":\"memory\"}]}";
        var p = WriteTempFile(body);
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            Assert.Single(store.InsertCalls);
            Assert.Equal(Tier.Warm, store.InsertCalls[0].Tier);
        }
        finally { File.Delete(p); }
    }

    [Theory]
    [InlineData("{\"id\":\"a\",\"content\":\"alpha\"}", false)]
    [InlineData("{\"id\":\"a\",\"content\":\"alpha\",\"content_type\":\"knowledge\"}", true)]
    public async Task MissingTier_DefaultsToWarm(string entryJson, bool isKnowledge)
    {
        var (cmd, store, _, _, _) = MakeCmd();
        var p = WriteTempFile("{\"entries\":[" + entryJson + "]}");
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            var call = Assert.Single(store.InsertCalls);
            Assert.Equal(Tier.Warm, call.Tier);
            Assert.Equal(isKnowledge ? ContentType.Knowledge : ContentType.Memory, call.Type);
        }
        finally { File.Delete(p); }
    }

    [Theory]
    [InlineData("{\"id\":\"a\",\"content\":\"alpha\",\"tier\":\"cold\"}", true)]
    [InlineData("{\"id\":\"a\",\"content\":\"alpha\",\"tier\":\"hot\"}", false)]
    public async Task ExplicitTier_IsKept(string entryJson, bool isCold)
    {
        var (cmd, store, _, _, _) = MakeCmd();
        var p = WriteTempFile("{\"entries\":[" + entryJson + "]}");
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            var call = Assert.Single(store.InsertCalls);
            Assert.Equal(isCold, call.Tier.IsCold);
            Assert.Equal(!isCold, call.Tier.IsHot);
        }
        finally { File.Delete(p); }
    }

    [Theory]
    [InlineData("{\"id\":\"a\",\"content\":\"alpha\",\"tier\":\"pinned\"}")]
    [InlineData("{\"id\":\"a\",\"content\":\"alpha\",\"tier\":\"warm\",\"sticky\":true}")]
    public async Task PinnedOrSticky_StillLandsInHot(string entryJson)
    {
        var (cmd, store, _, _, _) = MakeCmd();
        var p = WriteTempFile("{\"entries\":[" + entryJson + "]}");
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            Assert.True(Assert.Single(store.InsertCalls).Tier.IsHot);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task SourceTool_RoundTripsFromImportFile()
    {
        // Task 5.10 item 3: source_tool in the import envelope must be
        // parsed and threaded through to InsertEntryOpts.
        var (cmd, store, _, _, _) = MakeCmd();
        var body = "{\"entries\":[" +
            "{\"id\":\"a\",\"content\":\"alpha\",\"tier\":\"hot\",\"content_type\":\"memory\",\"source_tool\":\"claude-code\"}" +
            "]}";
        var p = WriteTempFile(body);
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            Assert.Single(store.InsertCalls);
            var opts = store.InsertCalls[0].Opts;
            Assert.NotNull(opts.SourceTool);
            Assert.True(opts.SourceTool!.IsClaudeCode);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task InvalidContentType_FallsBackToMemory()
    {
        var (cmd, store, _, _, _) = MakeCmd();
        var body = "{\"entries\":[{\"id\":\"a\",\"content\":\"alpha\",\"tier\":\"hot\",\"content_type\":\"bogus\"}]}";
        var p = WriteTempFile(body);
        try
        {
            var code = await cmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            Assert.Single(store.InsertCalls);
            Assert.Equal(ContentType.Memory, store.InsertCalls[0].Type);
        }
        finally { File.Delete(p); }
    }

    private const string TwoGoodEntries = "{\"entries\":[{\"content\":\"alpha\"},{\"content\":\"beta\"}";

    private async Task AssertRejectedWithoutWrites(string body, string message)
    {
        var (cmd, store, vec, emb, _) = MakeCmd();
        var p = WriteTempFile(body);
        try
        {
            Assert.Equal(1, await cmd.RunAsync(new[] { p }));
            Assert.Contains(message, _errWriter.ToString());
            Assert.Empty(store.InsertCalls);
            Assert.Empty(vec.Inserts);
            Assert.Empty(emb.Calls);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public Task LateInvalidJson_ImportsNothing()
        => AssertRejectedWithoutWrites(TwoGoodEntries + ",{\"content\":\"gam", "Invalid JSON in export file");

    [Theory]
    [InlineData("{\"content\":\"\\ud800\"}")]
    [InlineData("{\"content\":\"gamma\",\"summary\":\"\\ud800\"}")]
    [InlineData("{\"content\":\"gamma\",\"tags\":[\"\\ud800\"]}")]
    public Task LateLoneSurrogate_ImportsNothing(string lastEntry)
        => AssertRejectedWithoutWrites(TwoGoodEntries + "," + lastEntry + "]}", "Invalid JSON in export file");

    [Fact]
    public Task EmptyFile_ReturnsExit1()
        => AssertRejectedWithoutWrites("", "Invalid JSON in export file");

    [Fact]
    public async Task NeverCallsList()
    {
        using var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var sqlite = new SqliteStore(conn);
        sqlite.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts("one", Id: "a"));
        var sw = new StringWriter();
        var cmd = new ImportCommand(new HookStore(sqlite), new FakeVectorSearch(), new RecordingEmbedder(), sw);
        var p = WriteTempFile("{\"entries\":[{\"id\":\"a\",\"content\":\"new\"},{\"content\":\"one\"}]}");
        try
        {
            // HookStore throws from List and Insert; both entries are duplicates.
            Assert.Equal(0, await cmd.RunAsync(new[] { p }));
            Assert.Contains("imported 0, skipped 2", sw.ToString());
        }
        finally { File.Delete(p); }
    }

    // A running server moves rows between tiers. A row moved into a table already scanned, out of one
    // not yet scanned, must still be seen as a duplicate.
    [Fact]
    public async Task RowMovedDuringDuplicateScan_IsStillSkipped()
    {
        var dir = Directory.CreateTempSubdirectory("tr-import-").FullName;
        try
        {
            var db = Path.Combine(dir, "db.sqlite");
            using var conn = SqliteConnection.Open(db);
            MigrationRunner.RunMigrations(conn);
            var store = new SqliteStore(conn);
            store.Insert(Tier.Cold, ContentType.Memory, new InsertEntryOpts("one", Id: "a"));

            using var serverConn = SqliteConnection.Open(db);
            var server = new SqliteStore(serverConn);
            var tables = 0;
            var hook = new HookStore(store)
            {
                OnTable = (_, _) =>
                {
                    if (++tables == 2)
                        server.Move(Tier.Cold, ContentType.Memory, Tier.Hot, ContentType.Memory, "a");
                },
            };
            var sw = new StringWriter();
            var cmd = new ImportCommand(hook, new FakeVectorSearch(), new RecordingEmbedder(), sw);
            var p = Path.Combine(dir, "in.json");
            File.WriteAllText(p, "{\"entries\":[{\"id\":\"a\",\"content\":\"one\"}]}");

            // HookStore throws from Insert, so a missed row fails the run.
            Assert.Equal(0, await cmd.RunAsync(new[] { p }));
            Assert.Contains("imported 0, skipped 1", sw.ToString());
            Assert.NotNull(server.Get(Tier.Hot, ContentType.Memory, "a"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task EmbedsBeforeInsert()
    {
        var store = new FakeStore();
        var cmd = new ImportCommand(store, new FakeVectorSearch(), new ThrowingEmbedder(), new StringWriter());
        var p = WriteTempFile("{\"entries\":[{\"content\":\"alpha\"}]}");
        try
        {
            Assert.Equal(1, await cmd.RunAsync(new[] { p }));
            Assert.Empty(store.InsertCalls);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public async Task Utf16File_Imports()
    {
        var (cmd, store, _, _, _) = MakeCmd();
        var p = WriteTempFile("");
        try
        {
            File.WriteAllText(p, "{\"entries\":[{\"content\":\"h\u00e9llo\"}]}", System.Text.Encoding.Unicode);
            Assert.Equal(0, await cmd.RunAsync(new[] { p }));
            Assert.Equal("h\u00e9llo", Assert.Single(store.InsertCalls).Opts.Content);
        }
        finally { File.Delete(p); }
    }

    private sealed class ThrowingEmbedder : IEmbedder
    {
        public EmbedderDescriptor Descriptor { get; } = new("test", "fake", "", 384);
        public float[] Embed(string text) => throw new InvalidOperationException("embed failed");
    }

    [Fact]
    public async Task ExportImport_RoundTrips_CurrentStickyHotPin()
    {
        // Tier model v2 (Task 9): a CURRENT pin is a sticky-hot entry. The CLI
        // export hand-rolled writer must emit `sticky:true` (tier "hot"), and
        // import must re-apply sticky-hot — otherwise the pin is dropped on
        // round-trip. Exercises the real ExportCommand -> ImportCommand path.
        var exportStore = new FakeStore();
        exportStore.Seed(Tier.Hot, ContentType.Memory, EntryFactory.Make("h1", "pinned rule"));
        exportStore.SetSticky(ContentType.Memory, "h1", true);

        var exportOut = new StringWriter();
        var exportCode = await new ExportCommand(exportStore, exportOut).RunAsync(Array.Empty<string>());
        Assert.Equal(0, exportCode);
        var json = exportOut.ToString();
        Assert.Contains("\"sticky\":true", json);
        Assert.Contains("\"tier\":\"hot\"", json);

        var (importCmd, importStore, _, _, _) = MakeCmd();
        var p = WriteTempFile(json);
        try
        {
            var code = await importCmd.RunAsync(new[] { p });
            Assert.Equal(0, code);
            var call = Assert.Single(importStore.InsertCalls);
            Assert.True(call.Tier.IsHot, "sticky-hot import should land in hot");
            // Release-critical: the pin survives the CLI round-trip.
            Assert.True(importStore.IsSticky(ContentType.Memory, call.NewId));
        }
        finally { File.Delete(p); }
    }
}
