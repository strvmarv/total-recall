using System;
using System.IO;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Ingestion;

public sealed class FileIngesterFailureTests : IngestFailureTestBase
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void IngestFile_WhenTheEmbedderFails_LeavesNothing_NotEvenACollection(int embeds)
    {
        var file = Markdown();
        Embedder.Left = embeds;

        Assert.ThrowsAny<Exception>(() => Ingester.IngestFile(file));

        Assert.Equal(0, Rows());
    }

    [Fact]
    public void IngestFile_WhenOnlyTheCheckFails_ReportsAStoredFileWithAFailedCheck()
    {
        var file = Markdown();
        var clean = Ingester.IngestFile(file);
        var stored = clean.ChunkCount;
        Embedder.Left = stored + 2; // collection, document and every chunk embed; the probe does not

        var result = Ingester.IngestFile(file);

        Assert.False(result.ValidationPassed);
        Assert.Equal(stored, result.ChunkCount);
        Assert.Equal(2, Documents());
    }

    [Fact]
    public void IngestDirectory_ReportsAFolderItCannotList()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        Markdown();
        var locked = Path.GetDirectoryName(Markdown("locked/b.md"))!;
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            var result = Ingester.IngestDirectory(Dir);

            Assert.Contains(result.Errors, e => e.StartsWith(locked, StringComparison.Ordinal));
            Assert.Equal(1, result.DocumentCount);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void IngestDirectory_ReportsAFolderItCanListButNotEnter()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        var noEntry = Path.GetDirectoryName(Markdown("noentry/b.md"))!;
        File.SetUnixFileMode(noEntry, UnixFileMode.UserRead);
        try
        {
            var result = Ingester.IngestDirectory(Dir);

            Assert.Contains(result.Errors, e => e.Contains("b.md", StringComparison.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(noEntry, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void IngestDirectory_SkipsADanglingLinkWithoutAnError()
    {
        if (OperatingSystem.IsWindows()) return;
        Markdown();
        File.CreateSymbolicLink(Path.Combine(Dir, "gone.md"), Path.Combine(Dir, "no-such-file"));

        var result = Ingester.IngestDirectory(Dir);

        Assert.Empty(result.Errors);
    }

    [Fact]
    public void IngestDirectory_ReportsALinkIntoAFolderItCannotEnter()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        var target = Markdown(".hidden/b.md");
        var closed = Path.GetDirectoryName(target)!;
        File.CreateSymbolicLink(Path.Combine(Dir, "linked.md"), target);
        File.SetUnixFileMode(closed, UnixFileMode.None);
        try
        {
            var result = Ingester.IngestDirectory(Dir);

            Assert.Contains(result.Errors, e => e.Contains("linked.md", StringComparison.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void IngestDirectory_FollowsARelativeLinkAsTheSystemDoes()
    {
        if (OperatingSystem.IsWindows()) return;
        // source/sub -> ../real/deep, which holds a link to ../note.md, that is real/note.md.
        Markdown("real/note.md");
        Directory.CreateDirectory(Path.Combine(Dir, "real", "deep"));
        File.CreateSymbolicLink(Path.Combine(Dir, "real", "deep", "up.md"), "../note.md");
        var source = Directory.CreateDirectory(Path.Combine(Dir, "source")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(source, "sub"), "../real/deep");

        var result = Ingester.IngestDirectory(source);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.DocumentCount);
    }

    [Fact]
    public void ProjectDocsImport_RetriedUntilItSucceeds_StoresTheFileOnce()
    {
        Markdown();
        var importer = new ProjectDocsImporter(Ingester, Index, new ImportLog(Conn), Dir);
        Embedder.Left = 2;
        Assert.NotEmpty(importer.ImportKnowledge().Errors);
        Embedder.Left = 2;
        Assert.NotEmpty(importer.ImportKnowledge().Errors);
        Embedder.Left = int.MaxValue;

        importer.ImportKnowledge();

        Assert.Equal(1, Documents());
    }
}
