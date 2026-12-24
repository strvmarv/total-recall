using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Cli.Commands.Memory;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Memory;

public sealed class EnvelopeReaderTests : IDisposable
{
    private const string Missing = "Export file missing entries array";

    private readonly string _dir = Directory.CreateTempSubdirectory("tr-envelope-").FullName;
    private int _n;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string NewPath() => Path.Combine(_dir, $"f{_n++}.json");

    private string File_(byte[] bytes)
    {
        var path = NewPath();
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string File_(string text) => File_(Encoding.UTF8.GetBytes(text));

    private static List<string> Read(string path, int bufferSize = 16)
    {
        using var reader = EnvelopeReader.Open(path, bufferSize);
        return reader.ReadEntries().Select(e => e.GetRawText()).ToList();
    }

    private static string[] Contents(string path, int bufferSize = 16)
    {
        using var reader = EnvelopeReader.Open(path, bufferSize);
        return reader.ReadEntries().Select(e => e.GetProperty("content").GetString()!).ToArray();
    }

    private const string Compact =
        "{\"version\":1,\"exported_at\":1700000000000,\"entries\":[" +
        "{\"id\":\"a\",\"content\":\"h\u00e9\u20ac\ud83d\ude00 \\u00e9\\ud83d\\ude00 \\\"q\\\" \\\\ \\n\",\"n\":-12.5e+3,\"b\":true,\"z\":null}," +
        "123456789,\"str\",[1,[2]],false,null," +
        "{\"id\":\"b\",\"content\":\"two\"}],\"after\":{\"entries\":[9]}}";

    private static List<string> Expected(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetRawText()).ToList();
    }

    [Fact]
    public void EveryBufferSize_AndEveryOffset_YieldsTheSameEntries()
    {
        var expected = Expected(Compact);
        for (var pad = 0; pad < 16; pad++)
        {
            var path = File_(new string(' ', pad) + Compact + "\n  \n");
            for (var size = 1; size <= 80; size++)
                Assert.Equal(expected, Read(path, size));
        }
    }

    [Fact]
    public void PrettyEnvelope_Reads()
    {
        var pretty = "{\n  \"version\": 1,\n  \"entries\": [\n    {\n      \"content\": \"one\"\n    },\n    {\n      \"content\": \"two\"\n    }\n  ]\n}\n";
        Assert.Equal(new[] { "one", "two" }, Contents(File_(pretty)));
    }

    [Theory]
    [InlineData("{\"entries\":[]}")]
    [InlineData("{ \"entries\" : [ ] , \"version\" : 1 }")]
    public void EmptyArray_YieldsNothing(string json) => Assert.Empty(Read(File_(json)));

    [Fact]
    public void EntryFarLargerThanTheBuffer_RoundTrips()
    {
        var content = new StringBuilder();
        var escaped = new StringBuilder();
        while (content.Length < 1_000_000)
        {
            content.Append("a\u00e9\u20ac\ud83d\ude00\u00e9\ud83d\ude00\n");
            escaped.Append("a\u00e9\u20ac\ud83d\ude00\\u00e9\\ud83d\\ude00\\n");
        }
        var path = File_($"{{\"entries\":[{{\"content\":\"{escaped}\"}},{{\"content\":\"next\"}}]}}");
        Assert.Equal(new[] { content.ToString(), "next" }, Contents(path));
    }

    [Theory]
    [InlineData("{\"entries\":[{\"content\":\"x\"}],\"version\":1,\"other\":[{}]}")]
    [InlineData("{\"version\":1,\"other\":{\"a\":[1,2,3]},\"entries\":[{\"content\":\"x\"}]}")]
    [InlineData("{\"entr\\u0069es\":[{\"content\":\"x\"}]}")]
    public void EntriesAnywhereAmongProperties(string json) => Assert.Equal(new[] { "x" }, Contents(File_(json)));

    public static IEnumerable<object[]> Encodings() => new[]
    {
        new object[] { new UTF8Encoding(true) },
        new object[] { new UnicodeEncoding(false, true) },
        new object[] { new UnicodeEncoding(true, true) },
        new object[] { new UTF32Encoding(false, true) },
        new object[] { new UTF32Encoding(true, true) },
    };

    [Theory]
    [MemberData(nameof(Encodings))]
    public void ByteOrderMarkedEncodings_Read(Encoding encoding)
    {
        var json = "{\"entries\":[{\"content\":\"h\u00e9\u20ac\ud83d\ude00\"}]}";
        var path = File_(encoding.GetPreamble().Concat(encoding.GetBytes(json)).ToArray());
        foreach (var size in new[] { 1, 16, 65536 })
            Assert.Equal(new[] { "h\u00e9\u20ac\ud83d\ude00" }, Contents(path, size));
    }

    [Fact]
    public void InvalidUtf8_ReadsAsReplacementCharacter()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"entries\":[{\"content\":\"a?b\"}]}");
        bytes[Array.IndexOf(bytes, (byte)'?')] = 0xFF;
        Assert.Equal(new[] { "a\ufffdb" }, Contents(File_(bytes)));
    }

    [Theory]
    [InlineData(70)]
    [InlineData(125)]
    public void DeeplyNestedMetadata_Reads(int depth)
    {
        var meta = string.Concat(Enumerable.Repeat("{\"a\":", depth)) + "1" + new string('}', depth);
        var path = File_($"{{\"entries\":[{{\"content\":\"x\",\"metadata\":{meta}}}]}}");
        Assert.Equal(new[] { "x" }, Contents(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("{")]
    [InlineData("{\"entries\":")]
    [InlineData("{\"entries\":[{\"content\":\"x\"}")]
    [InlineData("{\"entries\":[{\"content\":\"x")]
    [InlineData("{\"entries\":[{\"content\":\"x\"}]")]
    [InlineData("{\"entries\":[1")]
    [InlineData("{\"entries\":[]} x")]
    [InlineData("{\"entries\":[]}{}")]
    [InlineData("{\"entries\":[],}")]
    [InlineData("{\"entries\":[1,]}")]
    [InlineData("{\"entries\":[1 2]}")]
    [InlineData("[1,")]
    [InlineData("{\"version\":1} x")]
    public void InvalidJson_Throws(string json)
    {
        var path = File_(json);
        foreach (var size in new[] { 1, 16, 65536 })
            Assert.ThrowsAny<JsonException>(() => Read(path, size));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"content\":\"x\"}]")]
    [InlineData("5")]
    [InlineData("\"entries\"")]
    [InlineData("{}")]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"entries\":{}}")]
    [InlineData("{\"entries\":null,\"version\":1}")]
    [InlineData("{\"a\":{\"entries\":[]}}")]
    public void NoEntriesArray_Throws(string json)
    {
        var path = File_(json);
        foreach (var size in new[] { 1, 16, 65536 })
            Assert.Equal(Missing, Assert.Throws<InvalidDataException>(() => Read(path, size)).Message);
    }

    [Theory]
    [InlineData("{\"entries\":[],\"entries\":[]}")]
    [InlineData("{\"entries\":1,\"entries\":[]}")]
    public void SecondEntriesProperty_Throws(string json) =>
        Assert.Throws<InvalidDataException>(() => Read(File_(json)));

    [Fact]
    public void EntriesArriveBeforeTheRestOfTheFileIsRead()
    {
        var path = File_("{\"entries\":[{\"content\":\"x\"}," + new string(' ', 100_000) + "oops");
        using var reader = EnvelopeReader.Open(path, 16);
        using var entries = reader.ReadEntries().GetEnumerator();
        Assert.True(entries.MoveNext());
        Assert.ThrowsAny<JsonException>(() => entries.MoveNext());
    }

    [Fact]
    public void ElementsStayValid_AndASecondReadStartsOver()
    {
        var path = File_(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(Compact)).ToArray());
        List<JsonElement> first, second;
        using (var reader = EnvelopeReader.Open(path, 16))
        {
            first = reader.ReadEntries().ToList();
            second = reader.ReadEntries().ToList();
        }
        Assert.Equal(Expected(Compact), first.Select(e => e.GetRawText()));
        Assert.Equal(Expected(Compact), second.Select(e => e.GetRawText()));
    }

    [Fact]
    public void MissingFile_ThrowsFromOpen() =>
        Assert.Throws<FileNotFoundException>(() => EnvelopeReader.Open(NewPath()));

    private async Task<EnvelopeReader> OpenFifo(byte[] bytes)
    {
        var pipe = NewPath();
        using (var mkfifo = Process.Start("mkfifo", new[] { pipe }))
        {
            mkfifo.WaitForExit();
            Assert.Equal(0, mkfifo.ExitCode);
        }
        var writer = Task.Run(() =>
        {
            using var stream = new FileStream(pipe, FileMode.Open, FileAccess.Write);
            stream.Write(bytes);
        });

        var reader = await Task.Run(() => EnvelopeReader.Open(pipe, 16)).WaitAsync(TimeSpan.FromSeconds(30));
        await writer.WaitAsync(TimeSpan.FromSeconds(30));
        return reader;
    }

    [Fact]
    public async Task Fifo_YieldsItsEntriesTwice_FromAnOwnerOnlyUnlinkedCopy()
    {
        if (OperatingSystem.IsWindows()) return;
        using var reader = await OpenFifo(Encoding.UTF8.GetBytes(Compact));

        Assert.Equal(Expected(Compact), reader.ReadEntries().Select(e => e.GetRawText()));
        Assert.Equal(Expected(Compact), reader.ReadEntries().Select(e => e.GetRawText()));
        var copy = reader.Source;
        Assert.False(File.Exists(copy.Name));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(copy.SafeFileHandle));
    }

    [Theory]
    [MemberData(nameof(Encodings))]
    public async Task Fifo_HonoursAByteOrderMark(Encoding encoding)
    {
        if (OperatingSystem.IsWindows()) return;
        using var reader = await OpenFifo(encoding.GetPreamble().Concat(encoding.GetBytes(Compact)).ToArray());

        Assert.Equal(Expected(Compact), reader.ReadEntries().Select(e => e.GetRawText()));
        Assert.Equal(Expected(Compact), reader.ReadEntries().Select(e => e.GetRawText()));
    }

    // Many small tokens: nothing skipped may be held whole.
    private static readonly string Large =
        "[" + string.Join(",", Enumerable.Repeat("{\"a\":[1,\"bb\",true]},    null", 5_000)) + "]";

    [Theory]
    [InlineData("{\"other\":$,\"entries\":[]}", true)]
    [InlineData("{\"entries\":[],\"other\":{\"x\":$}}", true)]
    [InlineData("{\"entries\":{\"x\":$},\"version\":1}", false)]
    [InlineData("$", false)]
    public void SkippedValues_DoNotGrowTheBuffer(string json, bool valid)
    {
        using var reader = EnvelopeReader.Open(File_(json.Replace("$", Large)), 16);
        if (valid) Assert.Empty(reader.ReadEntries());
        else Assert.Equal(Missing, Assert.Throws<InvalidDataException>(() => reader.ReadEntries().Count()).Message);
        Assert.InRange(reader.LargestBuffer, 16, 64);
    }

    [Theory]
    [InlineData("{\"\\ud800abc\":1,\"entries\":[]}")]
    [InlineData("{\"entries\":[],\"\\ud800\\ud800\":1}")]
    public void LoneSurrogateInAPropertyName_ThrowsJsonException(string json)
    {
        var path = File_(json);
        Assert.ThrowsAny<JsonException>(() => Read(path));
    }
}
