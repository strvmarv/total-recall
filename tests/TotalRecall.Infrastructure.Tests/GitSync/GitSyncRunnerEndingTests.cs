using System.Data;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Git sync milestone 2 part 1 (#182), D1, D2 and D5: the endings of a <see cref="GitSyncRunner"/> run over a real bare
/// remote.
/// </summary>
public sealed class GitSyncRunnerEndingTests
{
    [GitFact]
    public async Task AOneShotRun_EndsDone_RunsTheHookOnItsConnection_AndClosesIt()
    {
        using var now = new NowRig();
        await now.InitAsync();

        MsSqliteConnection? captured = null;
        var open = false;
        SyncStatusSource? source = null;
        using var runner = now.Runner(GitSyncRunnerLifetime.OneShot);
        var result = await runner.RunAsync(GitSyncRunKind.Manual, default, (c, s) =>
        {
            captured = c;
            open = c.State == ConnectionState.Open;
            source = s;
        });

        Assert.True(result.Ending.IsDone);
        Assert.IsType<CycleOutcome.Done>(result.Cycle);
        Assert.Null(result.Stop);
        Assert.Null(result.RetryNotBefore);
        Assert.True(FSharpOption<string>.get_IsNone(SyncRunner.lineOf(result.Ending)));
        Assert.True(open);
        Assert.NotNull(source);
        Assert.Equal(now.Remote.Url, source!.Remote);
        Assert.NotNull(captured);
        Assert.Equal(ConnectionState.Closed, captured!.State);
        using var handle = await SyncLock.TryAcquireAsync(now.LockPath, TimeSpan.Zero);
        Assert.NotNull(handle);
    }
}
