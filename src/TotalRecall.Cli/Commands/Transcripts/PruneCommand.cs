using System;
using System.Globalization;
using System.IO;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Transcripts;

namespace TotalRecall.Cli.Commands.Transcripts;

/// <summary>
/// <c>total-recall transcripts prune --older-than &lt;age&gt;</c> (sub-spec section 2): removes the archived sessions whose
/// last activity is before now minus the age, and records a cutoff for each so their older records are not archived
/// again. Needs a terminal; prints what would go, asks, prunes and prints the counts. With no archive it creates nothing
/// and says nothing is stored. When the write-ahead log could not be truncated it prints the warning and exits 1.
/// </summary>
public sealed class PruneCommand : TranscriptsCommandBase
{
    private readonly TimeProvider? _time;

    public PruneCommand() { }

    public PruneCommand(
        Func<TranscriptsSettings> settings,
        string mainDbPath,
        Func<string> storageMode,
        TranscriptSentinel sentinel,
        Func<bool> isInteractive,
        Func<string, bool> confirm,
        TextWriter output,
        TextWriter error,
        string userConfigPath,
        TimeProvider? time = null)
        : base(settings, mainDbPath, storageMode, sentinel, isInteractive, confirm, output, error, userConfigPath)
    {
        _time = time;
    }

    public override string Name => "prune";
    public override string Description =>
        "Delete archived sessions whose last activity is older than an age: prune --older-than <n>d|w|m|y";
    protected override string Usage => "Usage: total-recall transcripts prune --older-than <age>";

    protected override int Execute(string[] args)
    {
        if (args.Length != 2 || args[0] != "--older-than")
            return UsageError("exactly --older-than <age> is required");
        if (!TranscriptRetention.TryParseAge(args[1], out var age))
            return UsageError($"invalid age '{args[1]}'; use <n>d, <n>w, <n>m or <n>y");

        if (RequireTerminal() is { } noTerminal)
            return noTerminal;

        var location = ResolveLocation(ReadSettings());
        if (location is null)
            return 1;

        var store = OpenExisting(location, "there is nothing to prune", out var openExit);
        if (store is null)
            return openExit;

        using (store)
        {
            try
            {
                var olderThan = TranscriptRetention.OlderThan((_time ?? TimeProvider.System).GetUtcNow(), age);
                // The same text TranscriptTime.Iso stores as the pruned rows' cutoff.
                var iso = olderThan.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);

                var count = store.CountOlderThan(olderThan);
                if (count.Sessions == 0)
                {
                    Out.WriteLine($"nothing to prune: no archived session's last activity is before {iso}");
                    return 0;
                }

                Out.WriteLine($"would remove {N(count.Sessions)} sessions ({N(count.Chunks)} chunks) whose last activity is before {iso}");
                Out.WriteLine($"{N(count.Interactive)} of them are interactive");
                Out.Flush();

                if (!Confirm("This cannot be undone. Continue?"))
                {
                    Out.WriteLine("aborted; nothing was changed");
                    return 0;
                }

                var result = store.PruneOlderThan(olderThan, null);
                var removed = $"removed {N(result.Sessions)} sessions ({N(result.Chunks)} chunks)";
                if (!result.WalTruncated)
                {
                    return Fail($"{removed}, but the write-ahead log could not be truncated: " +
                                (result.Warning ?? "run the command again"));
                }
                Out.WriteLine(removed);
                return 0;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Fail($"failed: {ex.Message}");
            }
        }
    }
}
