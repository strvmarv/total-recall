using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Importers;

namespace TotalRecall.Server.Tests.TestSupport;

/// <summary>
/// A real <see cref="BackgroundLoader"/> over fakes. Its delays never end by themselves, so what a test sees does not
/// depend on time.
/// </summary>
internal static class TestLoader
{
    public static BackgroundLoader Over(params IImporter[] importers) => Over(new LoaderWork { Importers = importers });

    /// <param name="delay">Stands in for the three seconds <c>session_start</c> waits, and for the lock retry.</param>
    public static BackgroundLoader Over(LoaderWork work, Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(_ => work, new BackgroundLoaderOptions(delay ?? ((_, ct) => Task.Delay(Timeout.Infinite, ct)), TextWriter.Null));

    /// <summary>A loader that has run to its end, for a test that is about what was imported.</summary>
    public static async Task<BackgroundLoader> FinishedOver(params IImporter[] importers)
    {
        var loader = Over(importers);
        await loader.RunToEnd();
        return loader;
    }

    public static async Task RunToEnd(this BackgroundLoader loader)
    {
        loader.Start();
        await Soon(loader.Completion);
    }

    /// <summary>Only a hang reaches the limit.</summary>
    public static Task Soon(this Task task) => task.WaitAsync(TimeSpan.FromSeconds(60));

    public static Task<T> Soon<T>(this Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(60));
}
