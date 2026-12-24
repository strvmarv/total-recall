// The export is written one entry at a time (#258); its bytes are what they were before.

using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using TotalRecall.Cli.Commands.Memory;
using TotalRecall.Cli.Tests.TestSupport;
using TotalRecall.Core;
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
}
