using System;
using System.IO;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Transcripts;

namespace TotalRecall.Cli.Commands.Transcripts;

/// <summary>
/// <c>total-recall transcripts rescan</c> (sub-spec section 4): applies the current redaction to the stored chunks
/// written under an older redaction version and to every session title, then truncates the write-ahead log. Needs no
/// terminal (it only ever removes secrets). With no archive it creates nothing and says nothing is stored. When the
/// write-ahead log could not be truncated it prints its lines, then the warning, and exits 1.
/// </summary>
public sealed class RescanCommand : TranscriptsCommandBase
{
    public RescanCommand() { }

    public RescanCommand(
        Func<TranscriptsSettings> settings,
        string mainDbPath,
        Func<string> storageMode,
        TranscriptSentinel sentinel,
        Func<bool> isInteractive,
        Func<string, bool> confirm,
        TextWriter output,
        TextWriter error,
        string userConfigPath)
        : base(settings, mainDbPath, storageMode, sentinel, isInteractive, confirm, output, error, userConfigPath)
    {
    }

    public override string Name => "rescan";
    public override string Description => "Apply the current redaction to the archived text and session titles";
    protected override string Usage => "Usage: total-recall transcripts rescan";

    protected override int Execute(string[] args)
    {
        if (RejectArguments(args) is { } usage)
            return usage;

        var location = ResolveLocation(ReadSettings());
        if (location is null)
            return 1;

        var store = OpenExisting(location, "there is nothing to rescan", out var openExit);
        if (store is null)
            return openExit;

        using (store)
        {
            try
            {
                var result = store.Rescan();
                // Raw numbers, not Plural, so the pinned output holds for any count.
                var summary =
                    $"rescanned {N(result.Chunks)} chunks ({N(result.Changed)} changed), {N(result.TitlesChanged)} titles changed";
                // Every line the run owes comes before a truncation failure: a repeat finds nothing left to report.
                Out.WriteLine(summary);
                if (result.Changed > 0)
                    Out.WriteLine($"{N(result.Changed)} chunks will be embedded again in the background");
                if (result.Unparsed > 0)
                    Out.WriteLine($"{N(result.Unparsed)} chunks could not be read and were left as they are");

                if (!result.WalTruncated)
                {
                    return Fail($"{summary}, but the write-ahead log could not be truncated: " +
                                (result.Warning ?? "run the command again"));
                }
                return 0;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Fail($"failed: {ex.Message}");
            }
        }
    }
}
