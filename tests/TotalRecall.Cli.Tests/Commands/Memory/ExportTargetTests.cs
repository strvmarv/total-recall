// `--out` replaces its target only after a whole export (#258). Every file here is under a fresh temporary directory.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Cli.Commands.Memory;
using TotalRecall.Cli.Tests.TestSupport;
using TotalRecall.Core;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Memory;

// The bare-file-name test changes the process's working directory.
[CollectionDefinition("ExportTarget", DisableParallelization = true)]
public sealed class ExportTargetCollection;

[Collection("ExportTarget")]
public sealed class ExportTargetTests : IDisposable
{
    private const string Old = "the old backup, which is much longer than what an export of nothing produces ........................................................................................................";

    private readonly string _dir = Directory.CreateTempSubdirectory("tr-target-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string In(string name) => Path.Combine(_dir, name);

    private string[] Names() => Directory.GetFileSystemEntries(_dir).Select(p => Path.GetFileName(p)).Order().ToArray();

    private static FakeStore TwoHot()
    {
        var store = new FakeStore();
        store.Seed(Tier.Hot, ContentType.Memory, EntryFactory.Make(id: "a", content: "alpha"));
        store.Seed(Tier.Hot, ContentType.Memory, EntryFactory.Make(id: "b", content: "beta"));
        return store;
    }

    private static Task<int> Export(string path, CancellationToken ct = default) =>
        new ExportCommand(TwoHot(), new StringWriter()).RunAsync(new[] { "--out", path }, ct);

    private static void AssertExport(string text)
    {
        Assert.StartsWith("{\"version\":1,", text, StringComparison.Ordinal);
        Assert.EndsWith("]}", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Out_Bytes_HaveNoBomAndNoTrailingNewline()
    {
        var store = new FakeStore();
        Assert.Equal(0, await new ExportCommand(store, new StringWriter()).RunAsync(new[] { "--out", In("x.json") }));

        var text = Encoding.Latin1.GetString(File.ReadAllBytes(In("x.json")));

        Assert.Equal(
            "{\"version\":1,\"exported_at\":0,\"entries\":[]}",
            Regex.Replace(text, "(\"exported_at\":)[0-9]+", "${1}0"));
    }

    [Fact]
    public async Task FailedExport_LeavesExistingFileUnchanged_AndNoTempFile()
    {
        File.WriteAllText(In("x.json"), Old);
        var store = new HookStore(TwoHot())
        {
            OnIsSticky = id => { if (id == "b") throw new IOException("boom"); },
        };

        var code = await new ExportCommand(store, new StringWriter()).RunAsync(new[] { "--out", In("x.json") });

        Assert.Equal(1, code);
        Assert.Equal(Old, File.ReadAllText(In("x.json")));
        Assert.Equal(new[] { "x.json" }, Names());
    }

    [Fact]
    public async Task CancelledExport_LeavesExistingFileUnchanged()
    {
        File.WriteAllText(In("x.json"), Old);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Equal(1, await Export(In("x.json"), cts.Token));

        Assert.Equal(Old, File.ReadAllText(In("x.json")));
        Assert.Equal(new[] { "x.json" }, Names());
    }

    [Fact]
    public async Task Cancel_DeletesTheTempFileImmediately()
    {
        File.WriteAllText(In("x.json"), Old);
        using var cts = new CancellationTokenSource();
        string[]? before = null, after = null;
        var store = new HookStore(TwoHot())
        {
            OnRow = e =>
            {
                if (e.Id != "b") return;
                before = Names();
                cts.Cancel();
                after = Names();
            },
        };

        var code = await new ExportCommand(store, new StringWriter())
            .RunAsync(new[] { "--out", In("x.json") }, cts.Token);

        Assert.Equal(1, code);
        Assert.Equal(2, before!.Length);
        Assert.Equal(new[] { "x.json" }, after);
        Assert.Equal(Old, File.ReadAllText(In("x.json")));
    }

    [Fact]
    public void Abandon_Twice_IsSafe_AndCommitThenFails()
    {
        File.WriteAllText(In("x.json"), Old);
        using var target = ExportTarget.Open(In("x.json"));
        target.Writer.Write("new");
        target.Abandon();
        target.Abandon();

        Assert.ThrowsAny<IOException>(target.Commit);
        Assert.Equal(Old, File.ReadAllText(In("x.json")));
    }

    [Fact]
    public void LoneSurrogate_FailsAndKeepsTheExistingFile()
    {
        File.WriteAllText(In("x.json"), Old);
        using (var target = ExportTarget.Open(In("x.json")))
        {
            Assert.ThrowsAny<ArgumentException>(() =>
            {
                target.Writer.Write('\ud800');
                target.Commit();
            });
        }

        Assert.Equal(Old, File.ReadAllText(In("x.json")));
        Assert.Equal(new[] { "x.json" }, Names());
    }

    [Fact]
    public async Task SymlinkIntoDev_IsWrittenDirectly()
    {
        if (OperatingSystem.IsWindows()) return;
        File.CreateSymbolicLink(In("null"), "/dev/null");

        Assert.Equal(0, await Export(In("null")));

        Assert.Equal("/dev/null", new FileInfo(In("null")).LinkTarget);
        Assert.Equal(new[] { "null" }, Names());
    }

    [Fact]
    public async Task DevPathToAFile_IsTruncated()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(In("x.json"), Old + Old + Old + Old);
        using var held = new FileStream(In("x.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var path = "/dev/fd/" + held.SafeFileHandle.DangerousGetHandle();
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        Assert.Equal(0, await Export(path));

        AssertExport(File.ReadAllText(In("x.json")));
        Assert.Equal(new[] { "x.json" }, Names());
    }

    [Fact]
    public async Task Symlink_StaysASymlink_AndTargetIsReplaced()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(In("real.json"), Old);
        File.CreateSymbolicLink(In("link.json"), "real.json");

        Assert.Equal(0, await Export(In("link.json")));

        Assert.Equal("real.json", new FileInfo(In("link.json")).LinkTarget);
        AssertExport(File.ReadAllText(In("real.json")));
        Assert.Equal(new[] { "link.json", "real.json" }, Names());
    }

    [Fact]
    public async Task DanglingSymlink_CreatesItsTarget()
    {
        if (OperatingSystem.IsWindows()) return;
        File.CreateSymbolicLink(In("link.json"), "real.json");

        Assert.Equal(0, await Export(In("link.json")));

        Assert.Equal("real.json", new FileInfo(In("link.json")).LinkTarget);
        AssertExport(File.ReadAllText(In("real.json")));
    }

    // The kernel resolves "../x.json" from where the link really is, not from the path that led to it.
    [Fact]
    public async Task RelativeSymlinkUnderASymlinkedDirectory_ReplacesTheRightFile()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(In("a"));
        Directory.CreateDirectory(In("b/c"));
        Directory.CreateSymbolicLink(In("a/dirlink"), In("b/c"));
        File.CreateSymbolicLink(In("b/c/link.json"), "../x.json");
        File.WriteAllText(In("a/x.json"), Old);
        File.WriteAllText(In("b/x.json"), Old);

        Assert.Equal(0, await Export(In("a/dirlink/link.json")));

        Assert.Equal(Old, File.ReadAllText(In("a/x.json")));
        AssertExport(File.ReadAllText(In("b/x.json")));
    }

    // The kernel refuses `..` after something that is not a directory; so must we.
    [Theory]
    [InlineData("missing/../x.json")]
    [InlineData("afile/../x.json")]
    public async Task SymlinkWithDotDotAfterANonDirectory_Exit1_NothingReplaced(string linkTarget)
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(In("x.json"), Old);
        File.WriteAllText(In("afile"), "");
        File.CreateSymbolicLink(In("link.json"), linkTarget);

        Assert.Equal(1, await Export(In("link.json")));

        Assert.Equal(Old, File.ReadAllText(In("x.json")));
        Assert.Equal(new[] { "afile", "link.json", "x.json" }, Names());
    }

    [Fact]
    public async Task SymlinkCycle_Exit1()
    {
        if (OperatingSystem.IsWindows()) return;
        File.CreateSymbolicLink(In("one"), "two");
        File.CreateSymbolicLink(In("two"), "one");

        Assert.Equal(1, await Export(In("one")));

        Assert.Equal(new[] { "one", "two" }, Names());
    }

    [Fact]
    public async Task LongFileName_CanBeExportedTo()
    {
        var name = new string('a', 245) + ".json";

        Assert.Equal(0, await Export(In(name)));

        AssertExport(File.ReadAllText(In(name)));
        Assert.Equal(new[] { name }, Names());
    }

    // The probe judges the link as it is when it opens it, so a link changed since it was read is refused.
    [Theory]
    [InlineData("removed")]
    [InlineData("regular file")]
    [InlineData("dangling")]
    public void SymlinkChangedBeforeTheProbe_Fails_NothingReplaced(string change)
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(In("real.json"), Old);
        File.CreateSymbolicLink(In("link.json"), "real.json");

        Assert.Throws<IOException>(() => ExportTarget.Open(In("link.json"), beforeProbe: () =>
        {
            File.Delete(In("link.json"));
            if (change == "regular file") File.WriteAllText(In("link.json"), "other");
            if (change == "dangling") File.CreateSymbolicLink(In("link.json"), "gone.json");
        }));

        Assert.Equal(Old, File.ReadAllText(In("real.json")));
        Assert.DoesNotContain(Names(), n => n.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    public async Task ExistingMode_IsKept(UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(In("x.json"), Old);
        File.SetUnixFileMode(In("x.json"), mode);

        Assert.Equal(0, await Export(In("x.json")));

        Assert.Equal(mode, File.GetUnixFileMode(In("x.json")));
        AssertExport(File.ReadAllText(In("x.json")));
    }

    [Fact]
    public void TempFile_IsOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;
        using var target = ExportTarget.Open(In("x.json"));

        var temp = Assert.Single(Directory.GetFiles(_dir));

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(temp));
    }

    [Fact]
    public async Task NewFile_GetsTheDefaultMode()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(In("reference"), "");

        Assert.Equal(0, await Export(In("x.json")));

        Assert.Equal(File.GetUnixFileMode(In("reference")), File.GetUnixFileMode(In("x.json")));
        Assert.Equal(new[] { "reference", "x.json" }, Names());
    }

    [Fact]
    public async Task Fifo_IsWrittenDirectly()
    {
        if (OperatingSystem.IsWindows()) return;
        using (var mkfifo = Process.Start("mkfifo", new[] { In("pipe") }))
        {
            mkfifo.WaitForExit();
            Assert.Equal(0, mkfifo.ExitCode);
        }
        var reader = Task.Run(() => File.ReadAllText(In("pipe")));

        Assert.Equal(0, await Task.Run(() => Export(In("pipe"))).WaitAsync(TimeSpan.FromSeconds(30)));

        AssertExport(await reader.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(new[] { "pipe" }, Names());
        // Still a FIFO: a regular file has a length.
        Assert.Equal(0, new FileInfo(In("pipe")).Length);
    }

    [Fact]
    public async Task DevNull_Succeeds()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(0, await Export("/dev/null"));
    }

    [Fact]
    public async Task MissingDirectory_IsCreated()
    {
        Assert.Equal(0, await Export(In("one/two/x.json")));

        AssertExport(File.ReadAllText(In("one/two/x.json")));
    }

    [Fact]
    public async Task BareFileName_Works()
    {
        var previous = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(_dir);
        try
        {
            Assert.Equal(0, await Export("x.json"));
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }

        AssertExport(File.ReadAllText(In("x.json")));
        Assert.Equal(new[] { "x.json" }, Names());
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    public async Task DirectoryAsTarget_Exit1_NothingLeft(string suffix)
    {
        Directory.CreateDirectory(In("sub"));
        File.WriteAllText(In("sub/keep"), Old);

        Assert.Equal(1, await Export(In("sub") + suffix));

        Assert.Equal(new[] { "sub" }, Names());
        Assert.Equal(Old, File.ReadAllText(Assert.Single(Directory.GetFiles(In("sub")))));
    }
}
