// The export is written one entry at a time (#258); its bytes are what they were before.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using TotalRecall.Cli.Commands.Memory;
using TotalRecall.Cli.Tests.TestSupport;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Memory;

public sealed class ExportStreamingTests
{
    private static FakeStore TwoEntries()
    {
        var store = new FakeStore();
        store.Seed(Tier.Hot, ContentType.Memory, EntryFactory.Make(
            id: "a", content: "al\"pha\nline", summary: "sum", source: "src", project: "proj",
            tags: new[] { "t1", "t2" }, accessCount: 3, decayScore: 0.5,
            metadataJson: "{\"k\":\"v\"}", parentId: "p", collectionId: "c"));
        store.SetSticky(ContentType.Memory, "a", true);
        store.Seed(Tier.Cold, ContentType.Knowledge, EntryFactory.Make(id: "b", content: "beta"));
        return store;
    }

    private static async Task<string> Export(FakeStore store, params string[] args)
    {
        var sw = new StringWriter();
        Assert.Equal(0, await new ExportCommand(store, sw).RunAsync(args));
        return Regex.Replace(sw.ToString(), "(\"exported_at\": ?)[0-9]+", "${1}0");
    }

    [Fact]
    public async Task Output_Compact_IsUnchanged()
    {
        var expected =
            "{\"version\":1,\"exported_at\":0,\"entries\":[" +
            "{\"id\":\"a\",\"content\":\"al\\\"pha\\nline\",\"summary\":\"sum\",\"source\":\"src\",\"source_tool\":null," +
            "\"project\":\"proj\",\"tags\":[\"t1\",\"t2\"],\"created_at\":1700000000000,\"updated_at\":1700000000000," +
            "\"last_accessed_at\":1700000000000,\"access_count\":3,\"decay_score\":0.5,\"parent_id\":\"p\"," +
            "\"collection_id\":\"c\",\"metadata\":{\"k\":\"v\"},\"tier\":\"hot\",\"content_type\":\"memory\",\"sticky\":true}," +
            "{\"id\":\"b\",\"content\":\"beta\",\"summary\":null,\"source\":null,\"source_tool\":null," +
            "\"project\":null,\"tags\":[],\"created_at\":1700000000000,\"updated_at\":1700000000000," +
            "\"last_accessed_at\":1700000000000,\"access_count\":0,\"decay_score\":1,\"parent_id\":null," +
            "\"collection_id\":null,\"metadata\":{},\"tier\":\"cold\",\"content_type\":\"knowledge\",\"sticky\":false}" +
            "]}" + Environment.NewLine;

        Assert.Equal(expected, await Export(TwoEntries()));
    }

    [Fact]
    public async Task Output_Pretty_IsUnchanged()
    {
        var expected = string.Join("\n",
            "{",
            "  \"version\": 1,",
            "  \"exported_at\": 0,",
            "  \"entries\": [",
            "    {",
            "      \"id\": \"a\",",
            "      \"content\": \"al\\\"pha\\nline\",",
            "      \"summary\": \"sum\",",
            "      \"source\": \"src\",",
            "      \"source_tool\": null,",
            "      \"project\": \"proj\",",
            "      \"tags\": [\"t1\", \"t2\"],",
            "      \"created_at\": 1700000000000,",
            "      \"updated_at\": 1700000000000,",
            "      \"last_accessed_at\": 1700000000000,",
            "      \"access_count\": 3,",
            "      \"decay_score\": 0.5,",
            "      \"parent_id\": \"p\",",
            "      \"collection_id\": \"c\",",
            "      \"metadata\": {\"k\":\"v\"},",
            "      \"tier\": \"hot\",",
            "      \"content_type\": \"memory\",",
            "      \"sticky\": true",
            "    },",
            "    {",
            "      \"id\": \"b\",",
            "      \"content\": \"beta\",",
            "      \"summary\": null,",
            "      \"source\": null,",
            "      \"source_tool\": null,",
            "      \"project\": null,",
            "      \"tags\": [],",
            "      \"created_at\": 1700000000000,",
            "      \"updated_at\": 1700000000000,",
            "      \"last_accessed_at\": 1700000000000,",
            "      \"access_count\": 0,",
            "      \"decay_score\": 1,",
            "      \"parent_id\": null,",
            "      \"collection_id\": null,",
            "      \"metadata\": {},",
            "      \"tier\": \"cold\",",
            "      \"content_type\": \"knowledge\",",
            "      \"sticky\": false",
            "    }",
            "  ]",
            "}") + Environment.NewLine;

        Assert.Equal(expected, await Export(TwoEntries(), "--pretty"));
    }

    [Fact]
    public async Task Output_Empty_IsUnchanged()
    {
        Assert.Equal(
            "{\"version\":1,\"exported_at\":0,\"entries\":[]}" + Environment.NewLine,
            await Export(new FakeStore()));
        Assert.Equal(
            "{\n  \"version\": 1,\n  \"exported_at\": 0,\n  \"entries\": []\n}" + Environment.NewLine,
            await Export(new FakeStore(), "--pretty"));
    }

    [Fact]
    public async Task WritesEachEntrySeparately()
    {
        var store = new FakeStore();
        foreach (var id in new[] { "a", "b", "c" })
            store.Seed(Tier.Warm, ContentType.Memory, EntryFactory.Make(id: id, content: new string('x', 10_000)));
        var writer = new RecordingWriter();

        Assert.Equal(0, await new ExportCommand(store, writer).RunAsync(Array.Empty<string>()));

        Assert.True(writer.Writes.Sum(w => w.Length) > 30_000);
        Assert.InRange(writer.Writes.Max(w => w.Length), 1, 11_000);
    }

    [Fact]
    public async Task NeverCallsList()
    {
        using var db = new TempDb();
        using var sqlite = new SqliteStore(db.Path);
        sqlite.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("one", Id: "a"));
        sqlite.Insert(Tier.Warm, ContentType.Memory, new InsertEntryOpts("two", Id: "b"));
        sqlite.Insert(Tier.Cold, ContentType.Knowledge, new InsertEntryOpts("three", Id: "c"));
        var output = new StringWriter();

        var code = await new ExportCommand(new NoListStore(sqlite), output).RunAsync(Array.Empty<string>());

        Assert.Equal(0, code);
        Assert.Equal(new[] { "a", "b", "c" }, Ids(output.ToString()).Order());
    }

    [Fact]
    public async Task RowsMovedDuringExport_AppearExactlyOnce()
    {
        using var db = new TempDb();
        using var reading = new SqliteStore(db.Path);
        using var other = new SqliteStore(db.Path);
        other.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts("in hot", Id: "was-hot"));
        other.Insert(Tier.Cold, ContentType.Memory, new InsertEntryOpts("in cold", Id: "was-cold"));
        var moved = false;
        var writer = new RecordingWriter
        {
            OnWrite = text =>
            {
                if (moved || !text.Contains("was-hot", StringComparison.Ordinal)) return;
                moved = true;
                other.Move(Tier.Hot, ContentType.Memory, Tier.Warm, ContentType.Memory, "was-hot");
                other.Move(Tier.Cold, ContentType.Memory, Tier.Hot, ContentType.Memory, "was-cold");
            },
        };

        var code = await new ExportCommand(reading, writer).RunAsync(Array.Empty<string>());

        Assert.Equal(0, code);
        Assert.True(moved);
        Assert.Equal(new[] { "was-cold", "was-hot" }, Ids(string.Concat(writer.Writes)).Order());
    }

    private static List<string> Ids(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("id").GetString()!).ToList();
    }

    private sealed class RecordingWriter : TextWriter
    {
        public List<string> Writes { get; } = new();
        public Action<string>? OnWrite { get; init; }
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => Record(value.ToString());
        public override void Write(string? value) => Record(value ?? "");
        public override void Write(char[] buffer, int index, int count) => Record(new string(buffer, index, count));

        private void Record(string text)
        {
            Writes.Add(text);
            OnWrite?.Invoke(text);
        }
    }

    private sealed class TempDb : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("tr-export-").FullName;
        public string Path => System.IO.Path.Combine(_dir, "test.db");

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_dir, recursive: true);
        }
    }

    // Only what a streaming export may call; List and everything else throws.
    private sealed class NoListStore(SqliteStore inner) : IStore
    {
        public IEnumerable<Entry> Enumerate(Tier tier, ContentType type) => inner.Enumerate(tier, type);
        public IDisposable? BeginReadSnapshot() => inner.BeginReadSnapshot();
        public bool IsSticky(ContentType type, string id) => inner.IsSticky(type, id);

        public IReadOnlyList<Entry> List(Tier tier, ContentType type, ListEntriesOpts? opts = null) => throw new NotSupportedException("List");
        public string Insert(Tier tier, ContentType type, InsertEntryOpts opts) => throw new NotSupportedException();
        public string InsertWithEmbedding(Tier tier, ContentType type, InsertEntryOpts opts, ReadOnlyMemory<float> embedding) => throw new NotSupportedException();
        public Entry? Get(Tier tier, ContentType type, string id) => throw new NotSupportedException();
        public long? GetInternalKey(Tier tier, ContentType type, string id) => throw new NotSupportedException();
        public void Update(Tier tier, ContentType type, string id, UpdateEntryOpts opts) => throw new NotSupportedException();
        public void Delete(Tier tier, ContentType type, string id) => throw new NotSupportedException();
        public int Count(Tier tier, ContentType type) => throw new NotSupportedException();
        public int CountKnowledgeCollections() => throw new NotSupportedException();
        public IReadOnlyList<Entry> ListByMetadata(Tier tier, ContentType type, IReadOnlyDictionary<string, string> metadataFilter, ListEntriesOpts? opts = null) => throw new NotSupportedException();
        public void Move(Tier fromTier, ContentType fromType, Tier toTier, ContentType toType, string id) => throw new NotSupportedException();
        public string? FindByContent(Tier tier, ContentType type, string content) => throw new NotSupportedException();
        public void UpdateInjectionCounts(IReadOnlyList<(Tier tier, ContentType type, string id)> entries) => throw new NotSupportedException();
        public void SetSticky(ContentType type, string id, bool sticky) => throw new NotSupportedException();
    }
}
