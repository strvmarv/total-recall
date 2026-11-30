// Git sync now (spec D12): the Ctrl-C scope of an async command. TranscriptsCommandBase.WithCancelKey is synchronous, so for
// an async run its handler would be removed when the task is created, not when it ends; this scope awaits the run first.

using System;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Cli.Commands.Transcripts;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary>
/// Runs an async operation with a Ctrl-C handler that lives exactly as long as the awaited run: the first press cancels the
/// token and keeps the process, a second press ends it (<see cref="TranscriptsCommandBase.KeepProcessOnCancelKey"/>).
/// Known limit: through the npm launcher (<c>bin/shim/direct.js</c>) the terminal's SIGINT reaches the whole process group
/// and node forwards a second SIGINT to the engine, so one Ctrl-C may count as the second press and end the process at once
/// instead of printing <c>refused: cancelled</c>. This is safe by design: the lock is released by the operating system and
/// SQLite rolls back.
/// </summary>
public static class CancelKeyScope
{
    /// <summary>
    /// Subscribes the handler (by default to <see cref="Console.CancelKeyPress"/>; a test passes both
    /// <paramref name="subscribe"/> and <paramref name="unsubscribe"/>, which receive the press decision), awaits
    /// <paramref name="run"/>, then removes the handler and disposes the token source, also when the run throws. Passing
    /// only one of <paramref name="subscribe"/> and <paramref name="unsubscribe"/> is an <see cref="ArgumentException"/>.
    /// </summary>
    public static async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> run,
        Action<Func<bool>>? subscribe = null,
        Action<Func<bool>>? unsubscribe = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        if ((subscribe is null) != (unsubscribe is null))
            throw new ArgumentException("pass both subscribe and unsubscribe, or neither", subscribe is null ? nameof(subscribe) : nameof(unsubscribe));
        var cts = new CancellationTokenSource();
        Func<bool> press = () => TranscriptsCommandBase.KeepProcessOnCancelKey(cts);
        Action remove;
        if (subscribe is not null && unsubscribe is not null)
        {
            subscribe(press);
            remove = () => unsubscribe(press);
        }
        else
        {
            ConsoleCancelEventHandler handler = (_, e) => e.Cancel = press();
            Console.CancelKeyPress += handler;
            remove = () => Console.CancelKeyPress -= handler;
        }
        try
        {
            return await run(cts.Token).ConfigureAwait(false);
        }
        finally
        {
            remove();
            cts.Dispose();
        }
    }
}
