using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Microsoft.FSharp.Collections;
using TotalRecall.Infrastructure.Embedding;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Embedding;

public sealed class OnnxEmbedderPublishTests
{
    private static readonly EmbedderDescriptor Desc = new("local", "fake", "r1", 384);

    private static OnnxEmbedder.LoadedModel Fake() => new(
        null!,
        MapModule.Empty<string, int>(),
        new ModelSpec("fake", 384, "", 0, "", new Dictionary<string, string>()),
        ["input_ids", "attention_mask"],
        "last_hidden_state");

    private static void SpinUntil(Func<bool> cond)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("spin timed out");
            Thread.SpinWait(100);
        }
    }

    [Fact]
    public void TwoThreadsRacingTheFirstLoad_LoadOnce_AndGetTheSameInstance()
    {
        int calls = 0;
        Thread? b = null;
        var embedder = new OnnxEmbedder(() =>
        {
            Interlocked.Increment(ref calls);
            // Assumption: while A loads, the only place B can be in WaitSleepJoin is the
            // Monitor wait on _loadLock inside EnsureLoaded, so this state means B is blocked there.
            SpinUntil(() => b is not null && b.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin));
            return Fake();
        }, Desc);

        OnnxEmbedder.LoadedModel? ra = null, rb = null;
        var a = new Thread(() => ra = embedder.EnsureLoaded());
        b = new Thread(() => rb = embedder.EnsureLoaded());
        a.Start();
        SpinUntil(() => Volatile.Read(ref calls) == 1);
        b.Start();

        Assert.True(a.Join(TimeSpan.FromSeconds(20)));
        Assert.True(b.Join(TimeSpan.FromSeconds(20)));
        Assert.Equal(1, calls);
        Assert.Same(ra, rb);
        Assert.True(embedder.IsLoaded);
    }

    [Fact]
    public void Dispose_Unpublishes_AndTheNextUseLoadsAgain()
    {
        int calls = 0;
        var embedder = new OnnxEmbedder(() => { calls++; return Fake(); }, Desc);
        embedder.EnsureLoaded();
        embedder.Dispose();
        Assert.False(embedder.IsLoaded);
        embedder.EnsureLoaded();
        Assert.Equal(2, calls);
    }

    [Fact]
    public void TheSeam_ReportsReady_AndItsDescriptor()
    {
        int calls = 0;
        var embedder = new OnnxEmbedder(() => { calls++; return Fake(); }, Desc);
        Assert.True(embedder.CheckReady().Ready);
        Assert.Equal(Desc, embedder.Descriptor);
        Assert.Equal(0, calls);
    }
}
