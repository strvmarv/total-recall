using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Tests.TestSupport;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// The archive's rebuild in the <c>session_start</c> pass and the forced kick (sub-spec section 6, "Where it runs" and
/// "Ordering and promptness", call 8, test 9): an archive embedded by model <c>a</c>, then passes whose inspection
/// hands out another model. The rebuild runs only after the memories carry the running embedder's stamp, under the
/// <c>auto</c> policy, with the model ready and the configuration current; a forced kick bypasses the minimum interval
/// and, while a pass runs, runs exactly one more right after it. Fake embedders, no model. In the process-environment
/// collection because the passes log through <see cref="Console.Error"/>, which these tests silence.
/// </summary>
[Collection("process-environment")]
public sealed class ArchivePassRebuildTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly EmbedBudget NoBudget = new(null, null);
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private readonly TranscriptTestDb _db = new();
    private readonly List<ArchivePass> _passes = new();
    private readonly TextWriter _stderr = Console.Error;

    public ArchivePassRebuildTests() => Console.SetError(new StringWriter());

    public void Dispose()
    {
        foreach (var p in _passes)
        {
            p.Dispose();
            try { p.WaitIdleAsync().Wait(Wait); } catch { /* best effort */ }
        }
        Console.SetError(_stderr);
        _db.Dispose();
    }

    // ---- fakes and helpers ---------------------------------------------------------------------------------------

    /// <summary>A local embedder of a given model and revision; deterministic vectors; records every call.</summary>
    private sealed class ModelEmbedder : IEmbedder, IEmbedderReadiness
    {
        private readonly RecordingEmbedder _inner = new("local", 384);
        private readonly bool _ready;

        public ModelEmbedder(string model, string revision = "1", bool ready = true)
        {
            Descriptor = new EmbedderDescriptor("local", model, revision, 384);
            _ready = ready;
        }

        public EmbedderDescriptor Descriptor { get; }
        public ArchiveFingerprint Fingerprint => new(Descriptor.Provider, Descriptor.Model, Descriptor.Revision, Descriptor.Dimensions);
        public IReadOnlyList<string> Calls => _inner.Calls;
        public EmbedderReadiness CheckReady() => _ready ? new EmbedderReadiness(true, null) : new EmbedderReadiness(false, "model.onnx is missing");
        public float[] Embed(string text) => _inner.Embed(text);
        public float[] EmbedQuery(string text) => _inner.EmbedQuery(text);
    }

    private static Core.Config.EmbeddingConfig Embedding() => new(
        "bge-small-en-v1.5", 384,
        FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None,
        FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None, FSharpOption<string>.None);

    private static TranscriptsSettings Settings() => new(true, string.Empty, null, 0, false);

    private TranscriptLocation Location => new(_db.Path, IsMainDatabase: false);

    private static EmbedderInspectionResult Inspected(ModelEmbedder e) =>
        new(e, e.Fingerprint, e.CheckReady(), null);

    private ArchivePassContext Context(
        ModelEmbedder e,
        OnModelChange mode = OnModelChange.Auto,
        Func<ArchiveFingerprint, bool>? migrated = null,
        Func<bool>? configCurrent = null,
        Func<IReadOnlyList<ITranscriptAdapter>>? adapters = null) =>
        new(Settings(), Location, "sqlite", Embedding(),
            (_, _) => Inspected(e),
            () => false,
            adapters ?? (() => Array.Empty<ITranscriptAdapter>()),
            mode,
            migrated ?? (_ => true),
            configCurrent ?? (() => true));

    private ArchivePass Pass(Func<ArchivePassContext?> context, TimeSpan? minInterval = null, TimeProvider? time = null)
    {
        var p = new ArchivePass(
            context, () => true,
            new ArchivePassOptions(EmbedBudget: NoBudget, MinInterval: minInterval ?? TimeSpan.Zero),
            time);
        _passes.Add(p);
        return p;
    }

    private static async Task<ArchivePassResult> Run(ArchivePass p)
    {
        p.Kick();
        await p.WaitIdleAsync().WaitAsync(Wait);
        Assert.NotNull(p.Last);
        return p.Last!;
    }

    /// <summary>Three interactive sessions of one chunk each, embedded by <paramref name="a"/>; returns the contents.</summary>
    private List<string> SeedEmbedded(ModelEmbedder a)
    {
        var contents = new List<string>();
        string[] topics = { "staging deploy pipeline", "database migration rollback", "flaky integration test" };
        for (var i = 0; i < topics.Length; i++)
        {
            var s = _db.AddSession("claude-code", "rebuild-" + i);
            var content = $"proj | 2026-03-0{i + 1} | interactive\n\nwe talked about the {topics[i]} zqxrebuild number {i}";
            _db.AddChunk(s, content);
            contents.Add(content);
        }

        var run = new TranscriptEmbedWorker(_db.Store, a)
            .Run(new EmbedGateResult(EmbedState.Ready, "ready"), a.Fingerprint, NoBudget, CancellationToken.None);
        Assert.Equal(3, run.Embedded);
        Assert.Equal(a.Fingerprint, _db.Store.ReadEmbedFingerprint());
        Assert.Equal(FingerprintState.Match, _db.Store.CheckFingerprint(a.Fingerprint));
        return contents;
    }

    private long Vectors => _db.Scalar("SELECT count(*) FROM tx_chunk_vec");
    private long Embedded => _db.Scalar("SELECT count(*) FROM tx_chunk WHERE embedded = 1");
    private long MarkerRows => _db.Scalar("SELECT count(*) FROM tx_state WHERE key IN ('reembed.target', 'reembed.maxid')");

    /// <summary>Every chunk still embedded under <paramref name="stamp"/>, no vector deleted, no rebuild marker.</summary>
    private void AssertVectorsUntouched(ArchiveFingerprint stamp, long count = 3)
    {
        Assert.Equal(count, Vectors);
        Assert.Equal(count, Embedded);
        Assert.Equal(stamp, _db.Store.ReadEmbedFingerprint());
        Assert.Equal(0, MarkerRows);
    }

    private TranscriptSearchResponse Search(IEmbedder embedder, string query = "staging deploy zqxrebuild") =>
        new TranscriptSearchService(
                () => new TranscriptSearchContext(Location, Settings(), "sqlite", Embedding(), embedder),
                new ManualTimeProvider(Now))
            .Search(new TranscriptSearchRequest(query, null, null, null, null, false, 10), CancellationToken.None);

    private static void AssertWordsOnly(TranscriptSearchResponse r)
    {
        Assert.Null(r.Error);
        Assert.False(r.MeaningOn);
        Assert.NotEmpty(r.Results);
        Assert.All(r.Results, h => Assert.DoesNotContain("meaning", h.Via));
    }

    // ---- the rebuild -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task ModelChanged_MemoriesMigrated_Auto_ResetsEmbedsAllClearsMarkers_SearchByMeaning()
    {
        var a = new ModelEmbedder("model-a");
        var contents = SeedEmbedded(a);
        var b = new ModelEmbedder("model-b");
        ArchiveFingerprint? asked = null;
        var p = Pass(() => Context(b, migrated: fp => { asked = fp; return true; }));

        var result = await Run(p);

        Assert.Equal(b.Fingerprint, asked); // the memories were checked against the running embedder
        Assert.Equal(ArchivePass.OutcomeDone, result.Outcome);
        Assert.Equal(EmbedStopReason.Done, result.Embed!.StoppedBy);
        Assert.Equal(3, result.Embed.Embedded);
        Assert.Equal(3, Embedded);
        Assert.Equal(3, Vectors);
        Assert.Equal(b.Fingerprint, _db.Store.ReadEmbedFingerprint());
        Assert.Equal(FingerprintState.Match, _db.Store.CheckFingerprint(b.Fingerprint));
        Assert.Null(_db.Store.ReadRebuildMarkers());
        Assert.Equal(0, MarkerRows);
        Assert.Equal(contents, b.Calls.Skip(1).ToList()); // the probe, then every chunk once

        var search = Search(b);
        Assert.Null(search.Error);
        Assert.True(search.MeaningOn);
        Assert.Contains(search.Results, h => h.Via.Contains("meaning"));
    }

    [Fact]
    public async Task MemoriesNotMigrated_EmbedsNothing_VectorsKept_WordsWork()
    {
        var a = new ModelEmbedder("model-a");
        SeedEmbedded(a);
        var b = new ModelEmbedder("model-b");
        var p = Pass(() => Context(b, migrated: _ => false));

        var result = await Run(p);

        Assert.Equal(EmbedState.FingerprintMismatch, result.Embed!.State.State);
        Assert.Equal(EmbedStopReason.Gate, result.Embed.StoppedBy);
        Assert.Empty(b.Calls);
        AssertVectorsUntouched(a.Fingerprint);
        AssertWordsOnly(Search(b));
    }

    [Fact]
    public async Task Warn_WordsOnly_NothingDeleted()
    {
        var a = new ModelEmbedder("model-a");
        SeedEmbedded(a);
        var b = new ModelEmbedder("model-b");
        foreach (var mode in new[] { OnModelChange.Warn, OnModelChange.Block })
        {
            var p = Pass(() => Context(b, mode: mode));
            var result = await Run(p);
            Assert.Equal(EmbedState.FingerprintMismatch, result.Embed!.State.State);
        }

        Assert.Empty(b.Calls);
        AssertVectorsUntouched(a.Fingerprint);
        AssertWordsOnly(Search(b));
    }

    [Fact]
    public async Task ModelNotReady_WordsOnly()
    {
        var a = new ModelEmbedder("model-a");
        SeedEmbedded(a);
        var b = new ModelEmbedder("model-b", ready: false);
        var p = Pass(() => Context(b));

        var result = await Run(p);

        Assert.Equal(EmbedStopReason.Gate, result.Embed!.StoppedBy);
        Assert.Empty(b.Calls);
        AssertVectorsUntouched(a.Fingerprint);
    }

    [Fact]
    public async Task StaleConfig_NeverDeletes()
    {
        var a = new ModelEmbedder("model-a");
        SeedEmbedded(a);
        var b = new ModelEmbedder("model-b");
        var c = new ModelEmbedder("model-c");

        // b: a server whose configuration is no longer the one on disk (the memories even carry b's stamp)
        var stale = Pass(() => Context(b, migrated: _ => true, configCurrent: () => false));
        await Run(stale);
        Assert.Empty(b.Calls);
        AssertVectorsUntouched(a.Fingerprint);

        // c: the current configuration, with the memories migrated to it: one reset
        var current = Pass(() => Context(c, migrated: fp => fp == c.Fingerprint, configCurrent: () => true));
        await Run(current);
        Assert.Equal(c.Fingerprint, _db.Store.ReadEmbedFingerprint());
        Assert.Equal(3, Embedded);

        // the stale server again: never a second reset
        await Run(stale);
        Assert.Empty(b.Calls);
        AssertVectorsUntouched(c.Fingerprint);
        var cCalls = c.Calls.Count;
        await Run(current); // matching: nothing waits, nothing reset
        Assert.Equal(cCalls, c.Calls.Count);
        AssertVectorsUntouched(c.Fingerprint);
    }

    [Fact]
    public async Task TwoRevisionsRunningTogether_NoMutualDeletion()
    {
        var a = new ModelEmbedder("model-a");
        SeedEmbedded(a);
        var rev1 = new ModelEmbedder("bge-small-en-v1.5", "rev1");
        var rev2 = new ModelEmbedder("bge-small-en-v1.5", "rev2");
        // the main store's stamp is rev1: only that binary's memories were migrated
        Func<ArchiveFingerprint, bool> migrated = fp => fp == rev1.Fingerprint;
        var p1 = Pass(() => Context(rev1, migrated: migrated));
        var p2 = Pass(() => Context(rev2, migrated: migrated));

        await Run(p1);
        Assert.Equal(rev1.Fingerprint, _db.Store.ReadEmbedFingerprint());
        var rev1Calls = rev1.Calls.Count;
        Assert.Equal(4, rev1Calls); // the probe and the three chunks: one rebuild

        await Run(p2);
        await Run(p1);
        await Run(p2);

        Assert.Empty(rev2.Calls);
        Assert.Equal(rev1Calls, rev1.Calls.Count); // never a second rebuild
        AssertVectorsUntouched(rev1.Fingerprint);
    }

    [Fact]
    public async Task NullContextMembers_NoRebuild()
    {
        var a = new ModelEmbedder("model-a");
        SeedEmbedded(a);
        var b = new ModelEmbedder("model-b");
        // the construction of the earlier tests: the trailing members keep their defaults
        var p = Pass(() => new ArchivePassContext(
            Settings(), Location, "sqlite", Embedding(), (_, _) => Inspected(b), () => false,
            () => Array.Empty<ITranscriptAdapter>()));

        var result = await Run(p);

        Assert.Equal(EmbedState.FingerprintMismatch, result.Embed!.State.State);
        Assert.Empty(b.Calls);
        AssertVectorsUntouched(a.Fingerprint);
    }

    [Fact]
    public async Task DelegatesThrow_CountAsFalse_NothingDeleted()
    {
        var a = new ModelEmbedder("model-a");
        SeedEmbedded(a);
        var b = new ModelEmbedder("model-b");
        var p = Pass(() => Context(b,
            migrated: _ => throw new IOException("main store unreadable"),
            configCurrent: () => throw new IOException("config unreadable")));

        var result = await Run(p);

        Assert.Equal(ArchivePass.OutcomeDone, result.Outcome);
        Assert.Empty(b.Calls);
        AssertVectorsUntouched(a.Fingerprint);
    }

    // ---- the forced kick -------------------------------------------------------------------------------------------

    [Fact]
    public async Task ForcedKick_WithinInterval_StartsAPass()
    {
        var clock = new ManualTimeProvider(Now);
        var passes = 0;
        var e = new ModelEmbedder("model-a");
        var p = Pass(() => { Interlocked.Increment(ref passes); return Context(e); }, TimeSpan.FromMinutes(10), clock);

        await Run(p);
        Assert.Equal(1, passes);

        clock.Advance(TimeSpan.FromMinutes(1));
        p.Kick(force: true);
        await p.WaitIdleAsync().WaitAsync(Wait);
        Assert.Equal(2, passes);
    }

    [Fact]
    public async Task ForcedKick_DuringPass_RunsOneMore()
    {
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var adapterCalls = 0;
        var inspections = 0;
        var e = new ModelEmbedder("model-a");
        var p = Pass(() => new ArchivePassContext(
            Settings(), Location, "sqlite", Embedding(),
            (_, _) => { Interlocked.Increment(ref inspections); return Inspected(e); },
            () => false,
            () =>
            {
                if (Interlocked.Increment(ref adapterCalls) == 1)
                {
                    entered.Set();
                    gate.Wait(Wait);
                }
                return Array.Empty<ITranscriptAdapter>();
            }), TimeSpan.FromMinutes(10));

        p.Kick();
        Assert.True(entered.Wait(Wait));
        p.Kick(force: true);
        p.Kick(force: true); // one flag: still one more pass, not two
        gate.Set();
        await p.WaitIdleAsync().WaitAsync(Wait);

        Assert.Equal(2, Volatile.Read(ref adapterCalls));
        Assert.Equal(2, Volatile.Read(ref inspections)); // WaitIdleAsync returned after the second pass ended
    }

    [Fact]
    public async Task ForcedKick_AtPassEnd_NotLost()
    {
        var passes = 0;
        var kicked = 0;
        var e = new ModelEmbedder("model-a");
        var p = Pass(() => { Interlocked.Increment(ref passes); return Context(e); }, TimeSpan.FromMinutes(10));
        // the forced kick lands after the pass decided it was done, before it cleared its running flag
        p.BeforePassEndForTests = () =>
        {
            if (Interlocked.Exchange(ref kicked, 1) == 0)
                p.Kick(force: true);
        };

        p.Kick();
        await p.WaitIdleAsync().WaitAsync(Wait);

        Assert.Equal(1, Volatile.Read(ref kicked));
        Assert.Equal(2, Volatile.Read(ref passes));
    }

    [Fact]
    public async Task PlainKick_DuringPass_NoRerun()
    {
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var adapterCalls = 0;
        var e = new ModelEmbedder("model-a");
        var p = Pass(() => Context(e, adapters: () =>
        {
            if (Interlocked.Increment(ref adapterCalls) == 1)
            {
                entered.Set();
                gate.Wait(Wait);
            }
            return Array.Empty<ITranscriptAdapter>();
        }));

        p.Kick();
        Assert.True(entered.Wait(Wait));
        p.Kick();
        gate.Set();
        await p.WaitIdleAsync().WaitAsync(Wait);

        Assert.Equal(1, Volatile.Read(ref adapterCalls));
    }

    [Fact]
    public async Task PlainKick_WithinInterval_StillSkipped()
    {
        var clock = new ManualTimeProvider(Now);
        var passes = 0;
        var e = new ModelEmbedder("model-a");
        var p = Pass(() => { Interlocked.Increment(ref passes); return Context(e); }, TimeSpan.FromMinutes(10), clock);

        await Run(p);
        clock.Advance(TimeSpan.FromMinutes(9));
        p.Kick();
        await p.WaitIdleAsync().WaitAsync(Wait);

        Assert.Equal(1, passes);
    }

    [Fact]
    public async Task ForcedKick_Disposed_OrArchiveOff_StartsNothing()
    {
        var passes = 0;
        var e = new ModelEmbedder("model-a");
        var off = new ArchivePass(() => { Interlocked.Increment(ref passes); return Context(e); }, () => false,
            new ArchivePassOptions(EmbedBudget: NoBudget, MinInterval: TimeSpan.Zero));
        _passes.Add(off);
        off.Kick(force: true);
        await off.WaitIdleAsync().WaitAsync(Wait);

        var disposed = Pass(() => { Interlocked.Increment(ref passes); return Context(e); });
        disposed.Dispose();
        disposed.Kick(force: true);
        await disposed.WaitIdleAsync().WaitAsync(Wait);

        Assert.Equal(0, passes);
    }
}
