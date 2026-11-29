using System;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Cli.Commands.Sync;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Sync;

/// <summary>The Ctrl-C scope of <c>sync now</c> (D12): the handler lives exactly as long as the awaited run.</summary>
public sealed class CancelKeyScopeTests
{
    [Fact]
    public async Task TheHandler_StaysSubscribedUntilTheAwaitedRunEnds_AndIsRemovedAfter()
    {
        var subscribed = false;
        var unsubscribed = false;
        var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var scope = CancelKeyScope.RunAsync(_ => source.Task, _ => subscribed = true, _ => unsubscribed = true);

        Assert.True(subscribed);
        Assert.False(unsubscribed);
        Assert.False(scope.IsCompleted);

        source.SetResult(7);
        Assert.Equal(7, await scope);
        Assert.True(unsubscribed);
    }

    [Fact]
    public async Task OnlyOneOfSubscribeAndUnsubscribe_IsAnArgumentException_AndRunsNothing()
    {
        var ran = false;
        Func<CancellationToken, Task<int>> run = _ => { ran = true; return Task.FromResult(1); };

        await Assert.ThrowsAsync<ArgumentException>(() => CancelKeyScope.RunAsync(run, _ => { }, null));
        await Assert.ThrowsAsync<ArgumentException>(() => CancelKeyScope.RunAsync(run, null, _ => { }));
        Assert.False(ran);
    }

    [Fact]
    public async Task TheHandler_IsRemovedWhenTheRunThrows()
    {
        var unsubscribed = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CancelKeyScope.RunAsync<int>(
                async _ => { await Task.Yield(); throw new InvalidOperationException("boom"); },
                _ => { },
                _ => unsubscribed = true));

        Assert.True(unsubscribed);
    }

    [Fact]
    public async Task TheFirstPress_CancelsTheToken_AndKeepsTheProcess_ASecondEndsIt()
    {
        Func<bool>? press = null;
        var token = CancellationToken.None;
        var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var scope = CancelKeyScope.RunAsync(ct => { token = ct; return source.Task; }, p => press = p, _ => { });

        Assert.NotNull(press);
        Assert.False(token.IsCancellationRequested);
        Assert.True(press!());
        Assert.True(token.IsCancellationRequested);
        Assert.False(press());

        source.SetResult(0);
        await scope;
    }
}
