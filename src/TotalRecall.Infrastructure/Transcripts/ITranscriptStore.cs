using System;
using System.Collections.Generic;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>A forgotten session's exclusion record: identifiers and the time, no text.</summary>
public sealed record ForgottenSession(string Host, string HostSessionId, string At);

/// <summary>A forgotten project's exclusion record: its key, the directories its removed sessions had, and the time.</summary>
public sealed record ForgottenProject(string ProjectKey, IReadOnlyList<string> Roots, string At);

/// <summary>
/// What <see cref="ITranscriptStore.Status"/> reports. <paramref name="Location"/> is the separate file's path, or
/// <c>main database (&lt;path&gt;)</c>. <paramref name="SessionsByKind"/> always holds <c>interactive</c> and
/// <c>automated</c>. <paramref name="IngestNotBefore"/> is the global cutoff (ISO-8601 UTC), or null.
/// </summary>
public sealed record TranscriptStatus(
    int SchemaVersion,
    string Location,
    long Sessions,
    long Chunks,
    IReadOnlyDictionary<string, long> SessionsByKind,
    IReadOnlyList<ForgottenSession> ForgottenSessions,
    IReadOnlyList<ForgottenProject> ForgottenProjects,
    string? IngestNotBefore)
{
    /// <summary>Sessions and chunks per project key and kind, most chunks first, then key, then kind; returned whole.</summary>
    public IReadOnlyList<ProjectKindCount> ByProjectAndKind { get; init; } = Array.Empty<ProjectKindCount>();

    /// <summary>Sessions and chunks per host, ordered by host; returned whole.</summary>
    public IReadOnlyList<HostCount> ByHost { get; init; } = Array.Empty<HostCount>();

    /// <summary>Pruned session rows (<c>tx_forgotten</c>, <c>pruned = 1</c>); <see cref="ForgottenSessions"/> excludes them.</summary>
    public long PrunedSessions { get; init; }
}

/// <summary>How many sessions and chunks a forget would remove (shown before the command asks).</summary>
public sealed record ForgetCount(long Sessions, long Chunks);

/// <summary>
/// What a forget removed. <paramref name="WalTruncated"/> is false when the write-ahead log could not be checkpointed
/// and truncated (another connection holds the database); then <paramref name="Warning"/> says the rows are deleted
/// but the log may still hold their text, and the caller must not report a clean delete.
/// </summary>
public sealed record ForgetResult(long Sessions, long Chunks, bool WalTruncated, string? Warning);

/// <summary>What a prune would remove: sessions, their chunks, and how many of the sessions are interactive.</summary>
public sealed record PruneCount(long Sessions, long Chunks, long Interactive);

/// <summary>
/// What a prune removed. <paramref name="Left"/> is the number of sessions still older than the cutoff (a budget stopped
/// short of them); <paramref name="Batches"/> counts the batches that removed something; <paramref name="Checkpointed"/>
/// is true when the truncating checkpoint ran (only when something was removed). <paramref name="WalTruncated"/> false
/// means the write-ahead log may still hold the removed text, and <paramref name="Warning"/> says so.
/// </summary>
public sealed record PruneResult(
    long Sessions, long Chunks, long Left, int Batches, bool Checkpointed, bool WalTruncated, string? Warning);

/// <summary>
/// What a rescan did. <paramref name="Chunks"/> counts the chunks below the current redaction version it looked at,
/// <paramref name="Changed"/> those whose text changed (they will be embedded again), <paramref name="Unparsed"/> those
/// it could not parse and left as they are, <paramref name="TitlesChanged"/> the session titles it rewrote.
/// <paramref name="WalTruncated"/> false means the write-ahead log may still hold the old text, and
/// <paramref name="Warning"/> says so.
/// </summary>
public sealed record RescanResult(
    long Chunks, long Changed, long Unparsed, long TitlesChanged, bool WalTruncated, string? Warning);

/// <summary>
/// What a reproject did. <paramref name="Sessions"/> counts every session it looked at; <paramref name="Moved"/> those
/// whose key, key source or root it rewrote; <paramref name="Left"/> those whose key or cwd falls under a forgotten
/// project (never moved); <paramref name="Skipped"/> those of an unknown host or whose derivation threw;
/// <paramref name="LineBreak"/> those whose new key cannot be written into a header because it holds a line break;
/// <paramref name="Unparsed"/> the chunks of a moved session
/// whose header did not parse (left as they are); <paramref name="ChunksReembed"/> the chunks whose header it rewrote
/// (they will be embedded again); <paramref name="ExclusionsAdded"/> the forgotten-project keys or roots it added.
/// <paramref name="WalTruncated"/> false means the write-ahead log may still hold the old header text, and
/// <paramref name="Warning"/> says so.
/// </summary>
public sealed record ReprojectResult(
    long Sessions, long Moved, long Left, long Skipped, long LineBreak, long Unparsed, long ChunksReembed,
    long ExclusionsAdded, bool WalTruncated, string? Warning);

/// <summary>
/// The record of an automated session left out under <c>[transcripts] automated = "skip"</c> (<c>tx_skipped</c>): the
/// file's size and modification time (ms) and the effective cutoff text the decision was made under. No text.
/// </summary>
public sealed record SkippedRecord(long SourceSize, long SourceMtime, string? BuiltUnderCutoff);

/// <summary>What <see cref="ITranscriptStore.RecordSkippedAutomated"/> did.</summary>
public enum SkipWriteOutcome
{
    /// <summary>The record was written (inserted or updated).</summary>
    Written,

    /// <summary>The session, its project key or its cwd is excluded; nothing was written.</summary>
    Excluded,

    /// <summary>The effective cutoff changed or a session row appeared since the decision; nothing was written.</summary>
    Stale,
}

/// <summary>
/// The opt-in transcript archive (spec section 6). Owns its own connection. Every forget is one transaction followed by
/// the delete hygiene of section 7; exclusion records hold identifiers and directories, never conversation text.
/// </summary>
public interface ITranscriptStore : IDisposable
{
    TranscriptStatus Status();

    ForgetCount CountSession(string host, string hostSessionId);
    ForgetCount CountProject(string projectKey);
    ForgetCount CountAll();

    ForgetResult ForgetSession(string host, string hostSessionId);
    ForgetResult ForgetProject(string projectKey);
    ForgetResult ForgetAll(DateTimeOffset now);

    /// <summary>
    /// The sessions whose last activity (<c>COALESCE(ended_at, started_at)</c>, else <c>source_mtime</c>) is strictly
    /// before <paramref name="olderThan"/>, their chunks, and how many of them are interactive. A session with no
    /// activity time and no stored mtime is never counted; <see cref="DateTimeOffset.MinValue"/> counts nothing.
    /// </summary>
    PruneCount CountOlderThan(DateTimeOffset olderThan);

    /// <summary>
    /// Removes the sessions <see cref="CountOlderThan"/> counts, in batches of 50 (one immediate transaction each), and
    /// leaves for each a pruned <c>tx_forgotten</c> row whose <c>at</c> is <paramref name="olderThan"/> (the record
    /// cutoff; an existing forgotten row is kept as it is). Loops until nothing is left or, with
    /// <paramref name="budget"/>, until the budget has passed after a batch (a zero budget runs one batch). Ends with the
    /// truncating checkpoint only when something was removed.
    /// </summary>
    PruneResult PruneOlderThan(DateTimeOffset olderThan, TimeSpan? budget, TimeProvider? time = null);

    /// <summary>
    /// Applies the current redaction to every chunk below <c>SensitiveContentScanner.RedactionVersion</c>, in batches of
    /// 200 by id (one immediate transaction each), span by span through <c>ChunkLayout.TryRedact</c>: a changed text is
    /// written (the triggers re-index it, drop its vector and queue it for embedding), and every parsed chunk gets the
    /// current version; a chunk that does not parse keeps its text and its version and is counted. Then redacts every
    /// session title and writes the ones that changed. Always ends with the truncating checkpoint.
    /// </summary>
    RescanResult Rescan();

    /// <summary>
    /// Recomputes every session's project with today's rule (retention spec section 5). First, in one transaction, each
    /// forgotten project's stored roots are derived again and a <c>remote</c> key that is the same repository
    /// (<c>ProjectIdentityRule.SameRepository</c>) but spelt differently is added (a new row with the row's <c>at</c>
    /// and the root, or the root joined to that key's row); nothing is ever removed. Then, in batches of 100 sessions
    /// (one immediate transaction each), each session's key is derived from its stored cwd and source path through
    /// <paramref name="adapterFor"/> and <paramref name="resolver"/> (a derived <c>path</c> key never replaces a stored
    /// <c>remote</c> one); a session under a forgotten project is left; a changed key, source or root is written, and a
    /// changed key rewrites the chunk headers (their vectors are dropped and the chunks queued for embedding). Ends with
    /// the truncating checkpoint.
    /// </summary>
    ReprojectResult Reproject(Memory.ProjectResolver resolver, Func<string, ITranscriptAdapter> adapterFor);

    bool UnforgetSession(string host, string hostSessionId);
    bool UnforgetProject(string projectKey);
    bool ClearCutoff();

    /// <summary>
    /// True when a <c>session</c> record matches, or a <c>project</c> record matches by key or has a root that
    /// <paramref name="cwd"/> lies under (a directory-boundary prefix test, case-sensitive except on Windows).
    /// </summary>
    bool IsExcluded(string host, string hostSessionId, string? projectKey, string? cwd);

    /// <summary>
    /// The record cutoff of a pruned session (the <c>at</c> of its <c>tx_forgotten</c> row with <c>pruned = 1</c>, as
    /// stored), or null when the session has no pruned row.
    /// </summary>
    string? SessionCutoff(string host, string hostSessionId);

    /// <summary>The stored state of one session, or null when it has no row.</summary>
    SessionIngestState? GetIngestState(string host, string hostSessionId);

    /// <summary>The global ingest cutoff (parsed and as stored), or null when none is set.</summary>
    IngestCutoff? IngestNotBefore();

    /// <summary>
    /// The later of <see cref="IngestNotBefore"/> and <see cref="SessionCutoff"/>, or null when there is neither. An
    /// ingest is built under this text, and a write under another one is stale.
    /// </summary>
    IngestCutoff? EffectiveCutoff(string host, string hostSessionId);

    /// <summary>
    /// Writes one session pass in one immediate transaction after checking, inside it, that the session is not
    /// excluded, the cutoff still equals the one the pass was built under and the session row still equals the pass's
    /// expected prior state. Anything else writes nothing and reports why.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Before any transaction: <c>FirstRebuiltUnit</c> is negative, a chunk lies below it, or two chunks share a unit and part.
    /// </exception>
    IngestOutcome ApplyIngest(SessionIngest ingest);

    /// <summary>True when a cutoff is set and <paramref name="timestamp"/> is earlier than it.</summary>
    bool IsBeforeCutoff(DateTimeOffset timestamp);

    // ------------------------------------------------------------------
    // Skipped automated sessions (tx_skipped)
    // ------------------------------------------------------------------

    /// <summary>The skipped-session record of one session, or null when it has none.</summary>
    SkippedRecord? SkippedAutomated(string host, string hostSessionId);

    /// <summary>
    /// Writes (or updates) the skipped-session record in one immediate transaction after checking, inside it, that the
    /// session, its project key and its cwd are not excluded (<see cref="SkipWriteOutcome.Excluded"/>), and that no
    /// session row exists and the effective cutoff text still equals <paramref name="builtUnderCutoff"/>
    /// (<see cref="SkipWriteOutcome.Stale"/> otherwise). <paramref name="projectKey"/> and <paramref name="cwd"/> are
    /// used for the exclusion check only and are not stored.
    /// </summary>
    SkipWriteOutcome RecordSkippedAutomated(
        string host, string hostSessionId, string? projectKey, string? cwd, long size, long mtime, string? builtUnderCutoff);

    /// <summary>The number of skipped-session records (they can include files the host has since deleted).</summary>
    int CountSkippedAutomated();

    // ------------------------------------------------------------------
    // The embed side (spec sections 2 and 3): queue, one-transaction vector write, lease, fingerprint, counts
    // ------------------------------------------------------------------

    /// <summary>
    /// Up to <paramref name="limit"/> chunks with <c>embedded = 0 AND embed_attempts &lt; 3</c> by ascending id,
    /// leaving out the ids in <paramref name="exclude"/>. With <paramref name="preferSession"/> the waiting chunks of that
    /// session come first (by id, the same exclusions), then, when fewer than <paramref name="limit"/> came back, the rest
    /// of the whole queue by id without the ids of the first read: two indexed reads, no chunk twice in one batch. A session
    /// that does not exist gives the plain read.
    /// </summary>
    IReadOnlyList<EmbedChunk> NextEmbedWork(
        int limit, IReadOnlyCollection<long> exclude, (string Host, string HostSessionId)? preferSession = null);

    /// <summary>
    /// True when the session has a chunk with <c>embedded = 0 AND embed_attempts &lt; 3</c>; false for a session that is
    /// unknown or whose chunks are all embedded or given up on.
    /// </summary>
    bool HasWaitingEmbedWork(string host, string hostSessionId);

    /// <summary>
    /// Writes the vectors of <paramref name="batch"/> and marks their chunks embedded in one immediate transaction: it
    /// checks the lease still carries <paramref name="holder"/>'s run id, decides whether to stamp
    /// <paramref name="current"/>, refuses (writing nothing) when vectors of another model exist, skips a chunk whose
    /// content changed or that is gone, takes the scope columns from the live session and chunk rows, stamps, and renews
    /// the lease time to <paramref name="now"/>.
    /// </summary>
    /// <exception cref="ArgumentException">Before any transaction: a vector is not 384 floats long.</exception>
    EmbedBatchOutcome StoreEmbeddings(
        IReadOnlyList<ChunkEmbedding> batch, ArchiveFingerprint current, EmbedLeaseHolder holder, DateTimeOffset now);

    /// <summary>Adds one failed try to the chunk when it is still unembedded with this content; false otherwise.</summary>
    bool RecordEmbedFailure(long chunkId, string content);

    /// <summary>Sets every non-zero <c>embed_attempts</c> back to 0; returns how many chunks changed.</summary>
    int ResetEmbedAttempts();

    /// <summary>
    /// Takes the embed lease in one immediate transaction: free, stale (over 10 minutes old, or dated more than 1 minute
    /// after now), or held by a process of this machine that <paramref name="holderIsAlive"/> (called only for the same machine name) says is gone.
    /// </summary>
    bool TryAcquireEmbedLease(EmbedLeaseHolder holder, DateTimeOffset now, Func<string, int, bool> holderIsAlive);

    /// <summary>
    /// Whether an embed run holds the lease now: not stale, and held by another machine or by a process of
    /// <paramref name="machine"/> that <paramref name="holderIsAlive"/> says still runs. Reads only.
    /// </summary>
    bool IsEmbedRunActive(string machine, DateTimeOffset now, Func<string, int, bool> holderIsAlive);

    /// <summary>Deletes the lease only while it still carries <paramref name="holder"/>'s run id.</summary>
    void ReleaseEmbedLease(EmbedLeaseHolder holder);

    /// <summary>
    /// The rebuild target while the rebuild markers exist (null when the target is unreadable), else the stored
    /// fingerprint, or null when none (or an incomplete one) is stored.
    /// </summary>
    ArchiveFingerprint? ReadEmbedFingerprint();

    /// <summary>
    /// Unstamped, Match or Mismatch (spec section 2). While the rebuild markers exist the target is the stored
    /// fingerprint, whether or not a vector exists (an unreadable target is a mismatch).
    /// </summary>
    FingerprintState CheckFingerprint(ArchiveFingerprint current);

    /// <summary>
    /// In one immediate transaction (sub-spec section 6, "The reset"): markers for <paramref name="current"/> give
    /// <see cref="RebuildResetKind.Resumed"/>; without markers, no stamp or a stamp equal to <paramref name="current"/>
    /// gives <see cref="RebuildResetKind.NotNeeded"/>; a lease held by a fresh run (of another machine, or of this
    /// <paramref name="machine"/> while <paramref name="holderIsAlive"/> says it runs) gives
    /// <see cref="RebuildResetKind.Refused"/>; otherwise every vector is deleted, every chunk queued again, the stamp
    /// removed and the markers written: <see cref="RebuildResetKind.Reset"/>.
    /// </summary>
    RebuildResetKind ResetVectorsForRebuild(
        ArchiveFingerprint current, string machine, DateTimeOffset now, Func<string, int, bool> holderIsAlive);

    /// <summary>The rebuild markers, or null when there are none or the target is unreadable.</summary>
    RebuildMarkers? ReadRebuildMarkers();

    /// <summary>The rebuild's progress, or null without (readable) markers.</summary>
    RebuildProgress? ReadRebuildProgress();

    /// <summary>
    /// Deletes the markers when no chunk with <c>id &lt;= reembed.maxid</c> is waiting (a chunk that gave up counts as
    /// finished). True when markers were deleted.
    /// </summary>
    bool ClearRebuildMarkersIfDone();

    EmbeddingCounts CountEmbedding();

    void WriteEmbedRun(EmbedRunRecord run);

    /// <summary>The last embed run, or null when none was written or the record is unreadable.</summary>
    EmbedRunRecord? ReadEmbedRun();

    // ------------------------------------------------------------------
    // The read side of a search (spec section 5, "Store read API")
    // ------------------------------------------------------------------

    /// <summary>
    /// Starts one deferred read transaction for a whole search (vector candidates, word candidates, counts and chunk
    /// rows). The caller disposes it at the end; until then the store's connection belongs to the search.
    /// </summary>
    ITranscriptSearchReads BeginSearchReads();

    /// <summary>
    /// Starts one deferred read transaction for a whole <c>transcript_get</c> or <c>transcript_sessions</c> call (sessions,
    /// chunks, stored exchange numbers, the session list). The caller disposes it at the end; until then the store's
    /// connection belongs to the call.
    /// </summary>
    ITranscriptReads BeginReads();
}
