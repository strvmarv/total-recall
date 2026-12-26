// The archive tools report an unopenable archive in their own answer, never through ErrorTranslator, so each must
// say "restart" itself when the engine's installed files are gone (#302).

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.Server.Handlers;
using Xunit;

namespace TotalRecall.Server.Tests;

public sealed class TranscriptInstallGoneTests
{
    private static TranscriptReadService Reads() =>
        new(() => throw new IOException("library not found at /secret/path"));

    private static TranscriptSearchService Search() =>
        new(() => throw new IOException("library not found at /secret/path"));

    private static IToolHandler Handler(string tool, Func<bool> installGone) => tool switch
    {
        "transcript_get" => new TranscriptGetHandler(() => true, Reads(), installGone: installGone),
        "transcript_sessions" => new TranscriptSessionsHandler(() => true, Reads(), installGone: installGone),
        _ => new TranscriptSearchHandler(() => true, Search(), installGone: installGone),
    };

    private static async Task<string> ErrorText(string tool, bool gone)
    {
        var args = JsonDocument.Parse(tool switch
        {
            "transcript_get" => "{\"id\":1}",
            "transcript_sessions" => "{}",
            _ => "{\"query\":\"x\"}",
        }).RootElement.Clone();
        var result = await Handler(tool, () => gone).ExecuteAsync(args, CancellationToken.None);
        Assert.True(result.IsError);
        return Assert.Single(result.Content).Text;
    }

    [Theory]
    [InlineData("transcript_search")]
    [InlineData("transcript_get")]
    [InlineData("transcript_sessions")]
    public async Task SaysRestart_WhenTheInstalledFilesAreGone(string tool)
    {
        Assert.Equal(InstallFiles.RestartMessage, await ErrorText(tool, gone: true));
    }

    [Theory]
    [InlineData("transcript_search")]
    [InlineData("transcript_get")]
    [InlineData("transcript_sessions")]
    public async Task KeepsTheArchiveError_WhenTheInstalledFilesArePresent(string tool)
    {
        Assert.StartsWith("the transcript archive cannot be located", await ErrorText(tool, gone: false));
    }
}
