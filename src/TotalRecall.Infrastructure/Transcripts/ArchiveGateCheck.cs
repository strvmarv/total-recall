using System;
using TotalRecall.Infrastructure.Embedding;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>The gate's verdict over one archive with what it read of the stored vectors.</summary>
/// <param name="Fingerprint">The fingerprint state against the running embedder; null when it was not read.</param>
/// <param name="Stored">The stored fingerprint when <paramref name="Fingerprint"/> is a mismatch.</param>
public sealed record ArchiveGate(EmbedGateResult Gate, FingerprintState? Fingerprint, ArchiveFingerprint? Stored);

/// <summary>
/// <see cref="EmbedGate"/> for a look at an archive from outside the server pass (<c>ServerPass = false</c>), as the
/// <c>transcripts</c> commands and the panel read it.
/// </summary>
public static class ArchiveGateCheck
{
    /// <summary>
    /// Rules 1 and 2 from config alone; no embedder is needed. A result that can embed only means those rules passed,
    /// and an embedder may be built.
    /// </summary>
    public static EmbedGateResult Preliminary(string provider, bool allowRemote, bool archiveActive, bool postgres) =>
        EmbedGate.Evaluate(new EmbedGateInput(
            ArchiveActive: archiveActive, Postgres: postgres, Provider: provider, AllowRemoteEmbedding: allowRemote,
            Dimensions: null, Fingerprint: null, Stored: null, Current: null,
            Readiness: new EmbedderReadiness(true, null), MemoryReindexRunning: false, ServerPass: false));

    /// <summary>
    /// The gate over an inspected embedder. Store reads may throw. The embedder stays the caller's to dispose.
    /// </summary>
    public static ArchiveGate Evaluate(ITranscriptStore store, string provider, bool allowRemote, bool archiveActive,
        bool postgres, EmbedderInspectionResult inspected)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(inspected);

        var current = inspected.Current;
        FingerprintState? state = null;
        ArchiveFingerprint? stored = null;
        if (current is not null)
        {
            state = store.CheckFingerprint(current);
            if (state == FingerprintState.Mismatch)
                stored = store.ReadEmbedFingerprint();
        }

        var gate = EmbedGate.Evaluate(new EmbedGateInput(
            ArchiveActive: archiveActive,
            Postgres: postgres,
            Provider: provider,
            AllowRemoteEmbedding: allowRemote,
            Dimensions: current?.Dimensions,
            Fingerprint: state,
            Stored: stored,
            Current: current,
            Readiness: inspected.Readiness,
            MemoryReindexRunning: false,
            ServerPass: false));
        if (gate.CanEmbed && (inspected.Embedder is null || current is null))
            gate = EmbedGate.NotReady(inspected.Error ?? "no embedder");
        return new ArchiveGate(gate, state, stored);
    }

    /// <summary>
    /// A probe-time dimension refusal (the service ignored the configured dimensions) is not visible from config: it
    /// holds while the recorded run refused this very provider and model. Otherwise <paramref name="gate"/> as it is.
    /// </summary>
    public static EmbedGateResult WithRecordedRefusal(
        EmbedGateResult gate, ArchiveFingerprint? current, EmbedRunRecord? record)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return gate.CanEmbed && current is not null && record is not null
            && record.StateKind == nameof(EmbedState.DimensionRefused)
            && string.Equals(record.Provider, current.Provider, StringComparison.Ordinal)
            && string.Equals(record.Model, current.Model, StringComparison.Ordinal)
                ? new EmbedGateResult(EmbedState.DimensionRefused, record.State)
                : gate;
    }
}
