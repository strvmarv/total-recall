using System;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>The embed gate over an archive, shared by the CLI commands and the panel.</summary>
public sealed class ArchiveGateCheckTests : IDisposable
{
    private static readonly ArchiveFingerprint A = new("local", "model-a", "1", 384);
    private static readonly ArchiveFingerprint B = new("local", "model-b", "1", 384);
    private static readonly DateTimeOffset T0 = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly EmbedderReadiness Ready = new(true, null);

    private readonly TranscriptTestDb _db = new();

    public void Dispose() => _db.Dispose();

    private void EmbedOne(ArchiveFingerprint fp)
    {
        var session = _db.AddSession("pi", "s1");
        var chunk = _db.AddChunk(session, "one");
        var holder = new EmbedLeaseHolder("m", 100, "run");
        Assert.True(_db.Store.TryAcquireEmbedLease(holder, T0, (_, _) => true));
        var vector = new float[384];
        vector[0] = 1;
        _db.Store.StoreEmbeddings(new[] { new ChunkEmbedding(chunk, "one", vector) }, fp, holder, T0);
        _db.Store.ReleaseEmbedLease(holder);
    }

    private ArchiveGate Evaluate(EmbedderInspectionResult inspected) =>
        ArchiveGateCheck.Evaluate(_db.Store, "local", false, archiveActive: true, postgres: false, inspected);

    private static EmbedderInspectionResult Inspected(ArchiveFingerprint current) =>
        new(new ThrowingDescriptorEmbedder(), current, Ready, null);

    private static EmbedRunRecord Refused(ArchiveFingerprint f) =>
        new(T0, 0, 1, 0, "words only: 768 dimensions", nameof(EmbedState.DimensionRefused), f.Provider, f.Model, "gate");

    [Fact]
    public void Evaluate_OtherModelVectors_IsFingerprintMismatch()
    {
        EmbedOne(A);

        var check = Evaluate(Inspected(B));

        Assert.Equal(EmbedState.FingerprintMismatch, check.Gate.State);
        Assert.Equal(FingerprintState.Mismatch, check.Fingerprint);
        Assert.Equal(A, check.Stored);
    }

    [Fact]
    public void Evaluate_SameModel_IsReady()
    {
        EmbedOne(A);

        var check = Evaluate(Inspected(A));

        Assert.True(check.Gate.CanEmbed);
        Assert.Equal(FingerprintState.Match, check.Fingerprint);
        Assert.Null(check.Stored);
    }

    [Fact]
    public void Evaluate_NoEmbedder_IsNotReady()
    {
        var check = Evaluate(new EmbedderInspectionResult(null, A, Ready, "boom"));

        Assert.Equal(EmbedState.ModelNotReady, check.Gate.State);
        Assert.Contains("boom", check.Gate.Text);
    }

    [Fact]
    public void Preliminary_RemoteNotAllowed_IsRemoteNotAllowed()
    {
        Assert.Equal(EmbedState.RemoteNotAllowed,
            ArchiveGateCheck.Preliminary("openai", false, archiveActive: true, postgres: false).State);
        Assert.True(ArchiveGateCheck.Preliminary("openai", true, archiveActive: true, postgres: false).CanEmbed);
        Assert.Equal(EmbedState.NotApplicable,
            ArchiveGateCheck.Preliminary("local", false, archiveActive: false, postgres: false).State);
    }

    [Fact]
    public void WithRecordedRefusal_SameProviderAndModel_IsDimensionRefused()
    {
        var ready = new EmbedGateResult(EmbedState.Ready, "ready");

        var refused = ArchiveGateCheck.WithRecordedRefusal(ready, A, Refused(A));

        Assert.Equal(new EmbedGateResult(EmbedState.DimensionRefused, "words only: 768 dimensions"), refused);
        Assert.Equal(ready, ArchiveGateCheck.WithRecordedRefusal(ready, B, Refused(A)));
        Assert.Equal(ready, ArchiveGateCheck.WithRecordedRefusal(ready, A, null));
        Assert.Equal(ready, ArchiveGateCheck.WithRecordedRefusal(ready, null, Refused(A)));
    }
}
