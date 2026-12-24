using System;
using System.IO;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Transcripts;

namespace TotalRecall.Cli.Commands.Transcripts;

/// <summary>
/// <c>total-recall transcripts reproject</c> (sub-spec section 5): adds today's spelling of each forgotten project's key,
/// then derives every session's project again and moves the sessions whose key, key source or root changed, rewriting
/// their chunk headers (those chunks are embedded again in the background). Sessions under a forgotten project are left
/// and reported. Needs no terminal (it removes nothing). With no archive it creates nothing. When the write-ahead log
/// could not be truncated it prints the warning and exits 1.
/// </summary>
public sealed class ReprojectCommand : TranscriptsCommandBase
{
    public ReprojectCommand() { }

    public ReprojectCommand(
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

    public override string Name => "reproject";
    public override string Description => "Recompute the archived sessions' project keys, headers and exclusions";
    protected override string Usage => "Usage: total-recall transcripts reproject";

    protected override int Execute(string[] args)
    {
        if (RejectArguments(args) is { } usage)
            return usage;

        var location = ResolveLocation(ReadSettings());
        if (location is null)
            return 1;

        var store = OpenExisting(location, "there is nothing to reproject", out var openExit);
        if (store is null)
            return openExit;

        using (store)
        {
            try
            {
                // A fresh resolver: it memoises, and the repositories on disk are what is read now.
                var result = store.Reproject(new ProjectResolver(), TranscriptAdapters.Create);
                // Raw numbers, not Plural, so the pinned output holds for any count.
                var summary =
                    $"reprojected {N(result.Sessions)} sessions ({N(result.Moved)} moved, {N(result.Left)} left), " +
                    $"{N(result.ChunksReembed)} chunks will be embedded again in the background, " +
                    $"{N(result.ExclusionsAdded)} exclusions added";
                // Every line the run owes comes before a truncation failure: a repeat no longer counts what this run moved.
                Out.WriteLine(summary);
                if (result.Left > 0)
                {
                    Out.WriteLine($"{N(result.Left)} sessions belong to a forgotten project and were left; " +
                                  "forget them with 'transcripts forget --session'");
                }
                if (result.Skipped > 0)
                    Out.WriteLine($"{N(result.Skipped)} sessions were skipped (unknown host or a failed derivation)");
                if (result.LineBreak > 0)
                {
                    Out.WriteLine($"{N(result.LineBreak)} sessions were not moved: their new project key holds a line break, " +
                                  "which a chunk header cannot carry");
                }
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
