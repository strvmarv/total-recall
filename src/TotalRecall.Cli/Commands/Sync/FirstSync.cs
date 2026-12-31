// The first sync after `sync init` and `sync join` (#400): one `sync now` over a fresh environment, so the configuration
// just written is read again. The machine is already set up, so nothing here changes the command's exit code.

using System;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

internal static class FirstSync
{
    private const string NoteStart = "note: the first sync did not finish cleanly";
    private const string NoteEnd = ": run `total-recall sync now`";

    public static async Task RunAsync(Func<IEmbedder>? embedder, CancellationToken? cancellation)
    {
        try
        {
            var env = SyncSetupFactory.CreateReview(line => Console.Error.WriteLine(line), out var probe);
            using (probe)
            {
                if (embedder is not null)
                    env = env with { Embedder = embedder };
                var service = new SyncNowService(env);
                var result = cancellation is { } token
                    ? await service.RunAsync(token).ConfigureAwait(false)
                    : await CancelKeyScope.RunAsync(service.RunAsync).ConfigureAwait(false);

                // no `refused:` line: the command succeeded. Held deletions (exit 3) have the report's own advice.
                SyncCommandBase.Print(result with { Refusal = null });
                if (result.ExitCode is not (0 or 3))
                {
                    var reason = result.Refusal is { } refusal ? $" ({SyncSetup.refusalName(refusal)}: {result.RefusalText})" : "";
                    Console.Error.WriteLine(NoteStart + reason + NoteEnd);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain(Console.Error, "sync first sync", ex);
            Console.Error.WriteLine($"{NoteStart} (failed: {ex.Message}){NoteEnd}");
        }
    }
}
