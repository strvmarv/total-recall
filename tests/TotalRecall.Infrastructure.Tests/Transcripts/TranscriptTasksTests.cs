using System;
using System.IO;
using System.Linq;
using System.Threading;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// <c>backgroundTasks.transcripts</c> (sub-spec section 7, test 10): what <see cref="TranscriptTasks.Compute"/> reports
/// for each state of the archive, and how <see cref="TranscriptTasks.Read"/> gathers its inputs. In the
/// <c>process-environment</c> collection because one test captures stderr. Not <c>Integration</c>-trait.
/// </summary>
[Collection("process-environment")]
public sealed class TranscriptTasksTests : IDisposable
{
    private static readonly ArchiveFingerprint Recording = new("local", "recording-model", "1", 384);
    private static readonly ArchiveFingerprint Other = new("local", "other-model", "1", 384);
    private static readonly ArchiveFingerprint Third = new("local", "third-model", "1", 384);
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private readonly TranscriptTestDb _db = new();

    public void Dispose() => _db.Dispose();

    private ITranscriptStore Store => _db.Store;

    private static TranscriptsSettings Settings(bool enabled = true, bool allowRemote = false) =>
        new(enabled, "", null, 0, allowRemote);

    /// <summary>An archive of <paramref name="chunks"/> chunks embedded by <see cref="RecordingEmbedder"/> (fingerprint <see cref="Recording"/>).</summary>
    private void Embedded(int chunks = 5)
    {
        var s = _db.AddSession("pi", "s1");
        for (var i = 0; i < chunks; i++)
            _db.AddChunk(s, "chunk number " + i, i);
        var run = new TranscriptEmbedWorker(Store, new RecordingEmbedder("local", 384))
            .Run(new EmbedGateResult(EmbedState.Ready, "ready"), Recording, new EmbedBudget(null, null), CancellationToken.None);
        Assert.Equal(EmbedStopReason.Done, run.StoppedBy);
        Assert.Equal(Recording, Store.ReadEmbedFingerprint());
    }

    private static TranscriptTaskInputs Inputs(
        ArchiveFingerprint? current = null,
        bool modelReady = true,
        OnModelChange mode = OnModelChange.Auto,
        bool configCurrent = true,
        bool migrated = false,
        string provider = "local",
        bool enabled = true,
        bool allowRemote = false,
        string storageMode = "sqlite") =>
        new(Settings(enabled, allowRemote), storageMode, provider, current ?? Other, modelReady, mode, configCurrent,
            _ => migrated);

    private TranscriptTaskState? Compute(TranscriptTaskInputs i) => TranscriptTasks.Compute(Store, i);

    // ---------------- Compute ----------------

    [Fact]
    public void Idle_Null()
    {
        Embedded();
        Assert.Null(Compute(Inputs(current: Recording)));
    }

    [Fact]
    public void Warn_Mismatch_Null()
    {
        Embedded();
        Assert.Null(Compute(Inputs(mode: OnModelChange.Warn)));
        Assert.Null(Compute(Inputs(mode: OnModelChange.Block, migrated: true)));
    }

    [Fact]
    public void ModelNotReady_Null()
    {
        Embedded();
        Assert.Null(Compute(Inputs(modelReady: false)));
    }

    [Fact]
    public void StaleConfig_Null()
    {
        Embedded();
        Assert.Null(Compute(Inputs(configCurrent: false)));
    }

    [Fact]
    public void AutoUnmigrated_Waiting()
    {
        Embedded();
        Assert.Equal(new TranscriptTaskState("waiting", 0, 5), Compute(Inputs(migrated: false)));
    }

    [Fact]
    public void AutoMigrated_NoMarkers_ReembeddingZeroOfTotal()
    {
        Embedded();
        Assert.Equal(new TranscriptTaskState("reembedding", 0, 5), Compute(Inputs(migrated: true)));
        Assert.Null(Store.ReadRebuildMarkers()); // Compute only reads
    }

    [Fact]
    public void Markers_SameTarget_ReembeddingDoneLeTotal()
    {
        Embedded();
        Assert.Equal(RebuildResetKind.Reset, Store.ResetVectorsForRebuild(Other, "m", T0, (_, _) => false));
        _db.Exec("UPDATE tx_chunk SET embedded = 1 WHERE id IN (SELECT id FROM tx_chunk ORDER BY id LIMIT 2)");

        var state = Compute(Inputs(current: Other, migrated: true));

        Assert.NotNull(state);
        Assert.Equal("reembedding", state!.State);
        Assert.Equal(2, state.Done);
        Assert.Equal(5, state.Total);
        Assert.True(state.Done <= state.Total);
    }

    [Fact]
    public void Markers_SameTarget_AllDone_Null()
    {
        Embedded();
        Assert.Equal(RebuildResetKind.Reset, Store.ResetVectorsForRebuild(Other, "m", T0, (_, _) => false));
        _db.Exec("UPDATE tx_chunk SET embed_attempts = 3"); // every chunk gave up: nothing is waiting
        Assert.NotNull(Store.ReadRebuildMarkers());

        Assert.Null(Compute(Inputs(current: Other, migrated: true)));
    }

    [Fact]
    public void Markers_OtherTarget_Warn_Null()
    {
        // a half-finished rebuild towards Other; then the policy changed to warn and the model to Third
        Embedded();
        Assert.Equal(RebuildResetKind.Reset, Store.ResetVectorsForRebuild(Other, "m", T0, (_, _) => false));

        Assert.Null(Compute(Inputs(current: Third, mode: OnModelChange.Warn, migrated: true)));
        Assert.Equal(new TranscriptTaskState("waiting", 0, 5), Compute(Inputs(current: Third, migrated: false)));
    }

    [Fact]
    public void RemoteWithoutOptIn_Suspended_MarkersKept()
    {
        Embedded();
        var remote = new ArchiveFingerprint("openai", "text-embedding-3-small", "", 384);
        Assert.Equal(RebuildResetKind.Reset, Store.ResetVectorsForRebuild(remote, "m", T0, (_, _) => false));

        Assert.Null(Compute(Inputs(current: remote, provider: "openai", migrated: true)));
        Assert.Equal(new RebuildMarkers(remote, Store.ReadRebuildMarkers()!.MaxId), Store.ReadRebuildMarkers());

        var withOptIn = Compute(Inputs(current: remote, provider: "openai", allowRemote: true, migrated: true));
        Assert.Equal("reembedding", withOptIn!.State);
    }

    [Fact]
    public void Dimensions768_Null()
    {
        Embedded();
        var wide = new ArchiveFingerprint("local", "wide-model", "1", 768);
        Assert.Null(Compute(Inputs(current: wide, migrated: true)));
    }

    [Fact]
    public void ArchiveOffOrPostgres_Null()
    {
        Embedded();
        Assert.Null(Compute(Inputs(enabled: false, migrated: true)));
        Assert.Null(Compute(Inputs(storageMode: "postgres", migrated: true)));
        Assert.Null(TranscriptTasks.Compute(Store, Inputs(migrated: true) with { Current = null }));
    }

    // ---------------- Read ----------------

    private sealed class FakeEmbedder : IEmbedder
    {
        public FakeEmbedder(ArchiveFingerprint fp) => Descriptor = new EmbedderDescriptor(fp.Provider, fp.Model, fp.Revision, fp.Dimensions);
        public EmbedderDescriptor Descriptor { get; }
        public float[] Embed(string text) => throw new InvalidOperationException("never embeds");
        public float[] EmbedQuery(string text) => throw new InvalidOperationException("never embeds");
    }

    private TranscriptTasks Tasks(
        Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult>? inspect,
        Func<EmbedderDescriptor?>? memoryStamp = null,
        TranscriptLocation? location = null) =>
        new(() => Settings(),
            () => location ?? new TranscriptLocation(_db.Path, IsMainDatabase: false),
            "sqlite",
            new ConfigLoader().LoadDefaults().Embedding,
            () => true,
            memoryStamp ?? (() => new EmbedderDescriptor(Third.Provider, Third.Model, Third.Revision, Third.Dimensions)),
            () => true,
            inspect);

    [Fact]
    public void Read_OlderArchive_HasNoTask_AndLeavesItAlone()
    {
        Embedded();
        _db.Exec("DROP TABLE tx_skipped; DELETE FROM tx_schema_version WHERE version = 5");
        var tasks = Tasks(_ => new EmbedderInspectionResult(
            new FakeEmbedder(Other), Other, new EmbedderReadiness(true, null), null));

        Assert.Null(tasks.Read());
        Assert.Equal(4, _db.Scalar("SELECT max(version) FROM tx_schema_version"));
    }

    [Fact]
    public void Read_UsesInjectedInspect()
    {
        Embedded();
        var calls = 0;
        var tasks = Tasks(_ =>
        {
            Interlocked.Increment(ref calls);
            return new EmbedderInspectionResult(new FakeEmbedder(Other), Other, new EmbedderReadiness(true, null), null);
        });

        Assert.Equal(new TranscriptTaskState("waiting", 0, 5), tasks.Read());
        Assert.Equal(1, calls);
        Assert.Equal(new TranscriptTaskState("waiting", 0, 5), tasks.Read());
        Assert.Equal(2, calls);

        // the memories migrated to Other: the rebuild is due
        var migrated = Tasks(_ => new EmbedderInspectionResult(new FakeEmbedder(Other), Other, new EmbedderReadiness(true, null), null),
            () => new EmbedderDescriptor(Other.Provider, Other.Model, Other.Revision, Other.Dimensions));
        Assert.Equal(new TranscriptTaskState("reembedding", 0, 5), migrated.Read());
    }

    [Fact]
    public void Read_WithCache_ReusesTheLastReadUntilItExpires()
    {
        Embedded();
        var calls = 0;
        var clock = new TotalRecall.Infrastructure.Tests.TestSupport.ManualTimeProvider(DateTimeOffset.Parse("2026-12-05T10:00:00Z"));
        var tasks = new TranscriptTasks(() => Settings(),
            () => new TranscriptLocation(_db.Path, IsMainDatabase: false),
            "sqlite",
            new ConfigLoader().LoadDefaults().Embedding,
            () => true,
            () => new EmbedderDescriptor(Third.Provider, Third.Model, Third.Revision, Third.Dimensions),
            () => true,
            _ =>
            {
                Interlocked.Increment(ref calls);
                return new EmbedderInspectionResult(new FakeEmbedder(Other), Other, new EmbedderReadiness(true, null), null);
            },
            cacheFor: TimeSpan.FromSeconds(3), time: clock);

        Assert.Equal(new TranscriptTaskState("waiting", 0, 5), tasks.Read());
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(new TranscriptTaskState("waiting", 0, 5), tasks.Read());
        Assert.Equal(1, calls);                       // served from the cache

        clock.Advance(TimeSpan.FromSeconds(2));       // 4 s after the first read: expired
        Assert.Equal(new TranscriptTaskState("waiting", 0, 5), tasks.Read());
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Read_MarkerOff_Null_AtOnceEvenWithACachedState()
    {
        Embedded();
        var on = true;
        var tasks = new TranscriptTasks(() => Settings(),
            () => new TranscriptLocation(_db.Path, IsMainDatabase: false),
            "sqlite",
            new ConfigLoader().LoadDefaults().Embedding,
            () => true,
            () => new EmbedderDescriptor(Third.Provider, Third.Model, Third.Revision, Third.Dimensions),
            () => on,
            _ => new EmbedderInspectionResult(new FakeEmbedder(Other), Other, new EmbedderReadiness(true, null), null),
            cacheFor: TimeSpan.FromMinutes(1));

        Assert.Equal(new TranscriptTaskState("waiting", 0, 5), tasks.Read());
        on = false;
        Assert.Null(tasks.Read());
        on = true;
        Assert.Equal(new TranscriptTaskState("waiting", 0, 5), tasks.Read());
    }

    [Fact]
    public void Read_InspectThrows_Null()
    {
        Embedded();
        var original = Console.Error;
        var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            var tasks = Tasks(_ => throw new InvalidOperationException("inspection exploded"));

            Assert.Null(tasks.Read());
            Assert.Null(tasks.Read());
        }
        finally
        {
            Console.SetError(original);
        }

        var log = captured.ToString();
        Assert.Contains("inspection exploded", log);
        Assert.Equal(1, CountOf(log, "inspection exploded")); // logged once
    }

    [Fact]
    public void Read_MissingArchive_CreatesNoFile()
    {
        var missing = Path.Combine(_db.Dir, "nowhere", "archive.db");
        var calls = 0;
        var tasks = Tasks(_ =>
            {
                calls++;
                return new EmbedderInspectionResult(new FakeEmbedder(Other), Other, new EmbedderReadiness(true, null), null);
            },
            location: new TranscriptLocation(missing, IsMainDatabase: false));

        Assert.Null(tasks.Read());
        Assert.False(File.Exists(missing));
        Assert.False(Directory.Exists(Path.GetDirectoryName(missing)));
    }

    [Fact]
    public void Read_DisposesTheInspectedEmbedder()
    {
        Embedded();
        var embedder = new DisposableEmbedder(Other);
        var tasks = Tasks(_ => new EmbedderInspectionResult(embedder, Other, new EmbedderReadiness(true, null), null));

        Assert.NotNull(tasks.Read());
        Assert.Equal(1, embedder.Disposed);
    }

    private sealed class DisposableEmbedder : IEmbedder, IDisposable
    {
        public DisposableEmbedder(ArchiveFingerprint fp) => Descriptor = new EmbedderDescriptor(fp.Provider, fp.Model, fp.Revision, fp.Dimensions);
        public EmbedderDescriptor Descriptor { get; }
        public int Disposed { get; private set; }
        public float[] Embed(string text) => throw new InvalidOperationException("never embeds");
        public float[] EmbedQuery(string text) => throw new InvalidOperationException("never embeds");
        public void Dispose() => Disposed++;
    }

    private static int CountOf(string text, string what)
    {
        var n = 0;
        for (var at = text.IndexOf(what, StringComparison.Ordinal); at >= 0; at = text.IndexOf(what, at + what.Length, StringComparison.Ordinal))
            n++;
        return n;
    }
}
