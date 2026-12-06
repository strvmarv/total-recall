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
        // an exception on a raw thread (a spin that timed out inside the loader) would crash the test host: it is kept
        // here and rethrown on the test thread after the joins
        Exception? ea = null, eb = null;
        var a = new Thread(() =>
        {
            try { ra = embedder.EnsureLoaded(); }
            catch (Exception ex) { ea = ex; }
        }) { IsBackground = true };
        b = new Thread(() =>
        {
            try { rb = embedder.EnsureLoaded(); }
            catch (Exception ex) { eb = ex; }
        }) { IsBackground = true };
        a.Start();
        SpinUntil(() => Volatile.Read(ref calls) == 1);
        b.Start();

        Assert.True(a.Join(TimeSpan.FromSeconds(20)));
        Assert.True(b.Join(TimeSpan.FromSeconds(20)));
        Assert.True(ea is null, $"thread A threw: {ea}");
        Assert.True(eb is null, $"thread B threw: {eb}");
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
