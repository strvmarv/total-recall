using System;
using System.Collections.Generic;
using TotalRecall.Core;

namespace TotalRecall.Infrastructure.Storage;

/// <summary>
/// CRUD seam over the 6 tier-aware content tables. Plan 4's handlers fake against
/// this interface; production wiring uses <see cref="SqliteStore"/>.
/// </summary>
public interface IStore
{
    /// <summary>Insert a new entry, returning the generated id.</summary>
    string Insert(Tier tier, ContentType type, InsertEntryOpts opts);

    /// <summary>
    /// Transactionally insert a new entry and its corresponding vec0
    /// embedding row. If the vec insert fails for any reason (e.g. a
    /// rowid collision with a pre-existing orphan), the content insert
    /// is rolled back, so the caller never observes an orphan content
    /// row without an embedding. Returns the generated entry id.
    ///
    /// This is the belt-and-suspenders companion to the 0.6.7
    /// orphan-vec-row bug fix: even after <c>MemoryDeleteHandler</c> was
    /// reordered to stop leaking vec orphans, an un-transacted content+
    /// vec insert pair could still leave a content row behind if the vec
    /// insert crashed for any unrelated reason. This method closes that
    /// window by atomically coupling the two inserts.
    /// </summary>
    string InsertWithEmbedding(
        Tier tier,
        ContentType type,
        InsertEntryOpts opts,
        ReadOnlyMemory<float> embedding);

    /// <summary>Fetch an entry by id, or <c>null</c> if not found.</summary>
    Entry? Get(Tier tier, ContentType type, string id);

    /// <summary>
    /// Return the internal storage key (e.g. integer rowid) of the content row
    /// for a given id, or <c>null</c> if no such row exists. Exists so callers
    /// can resolve the key of an entry before deleting it, and then
    /// pass that key to <see cref="IVectorSearch.DeleteEmbedding"/> —
    /// eliminating the footgun where the old id-based delete silently
    /// leaked the vec row once the content row was gone. See
    /// <c>MemoryDeleteHandlerTests.Delete_CallsVecDeleteBeforeStoreDelete</c>.
    /// </summary>
    long? GetInternalKey(Tier tier, ContentType type, string id);

    /// <summary>Update selected fields on an existing entry.</summary>
    void Update(Tier tier, ContentType type, string id, UpdateEntryOpts opts);

    /// <summary>Delete an entry by id. No-op if the row does not exist.</summary>
    void Delete(Tier tier, ContentType type, string id);

    /// <summary>List entries, optionally filtered and ordered.</summary>
    IReadOnlyList<Entry> List(Tier tier, ContentType type, ListEntriesOpts? opts = null);

    /// <summary>
    /// Every entry of a (tier, type) pair, in <see cref="List"/>'s default order. A store that can reads one row
    /// at a time as the caller moves on, so the whole table is never held in memory; the default reads them all
    /// with <see cref="List"/>.
    /// </summary>
    IEnumerable<Entry> Enumerate(Tier tier, ContentType type) => List(tier, type);

    /// <summary>
    /// Begin a read snapshot: until it is disposed, this store's reads see the data as of the first read,
    /// whatever other connections write. <c>null</c> when the store has no snapshots. While it is open, the
    /// store must not be written through. Only <see cref="Enumerate"/> and <see cref="IsSticky"/> are
    /// guaranteed to work while the snapshot is open.
    /// </summary>
    IDisposable? BeginReadSnapshot() => null;

    /// <summary>Count rows in the table for a (tier, type) pair.</summary>
    int Count(Tier tier, ContentType type);

    /// <summary>
    /// Count distinct non-null <c>collection_id</c> values across the
    /// <c>cold_knowledge</c> table. Only cold_knowledge is inspected (collections live
    /// in cold by convention).
    /// </summary>
    int CountKnowledgeCollections();

    /// <summary>
    /// List entries whose <c>metadata</c> JSON has matching key/value pairs.
    /// Keys MUST match <c>^[a-zA-Z_][a-zA-Z0-9_]*$</c>; filter MUST be non-empty.
    /// </summary>
    IReadOnlyList<Entry> ListByMetadata(
        Tier tier,
        ContentType type,
        IReadOnlyDictionary<string, string> metadataFilter,
        ListEntriesOpts? opts = null);

    /// <summary>
    /// Transactionally copy an entry to a new (tier, type) and delete the
    /// source row. Throws if the source row does not exist.
    /// </summary>
    void Move(
        Tier fromTier,
        ContentType fromType,
        Tier toTier,
        ContentType toType,
        string id);

    /// <summary>
    /// Return the id of the first entry whose content exactly matches
    /// <paramref name="content"/> in the given tier/type table, or
    /// <c>null</c> if no such entry exists. Used by
    /// <see cref="TotalRecall.Server.Handlers.MemoryStoreHandler"/> to make
    /// <c>memory_store</c> idempotent: identical content in the same tier
    /// returns the existing id instead of inserting a duplicate.
    /// </summary>
    string? FindByContent(Tier tier, ContentType type, string content);

    /// <summary>
    /// Phase 2 idea 1c — batch-increments <c>times_injected</c> for every
    /// entry in <paramref name="entries"/>. Each element is a (tier, type, id)
    /// triple; the store increments <c>times_injected</c> by 1 for each
    /// matching row. No-op for ids that don't exist. Implementations should
    /// batch the updates, not loop per-row.
    /// </summary>
    void UpdateInjectionCounts(IReadOnlyList<(Tier tier, ContentType type, string id)> entries);

    /// <summary>
    /// Tier model v2 (Task 5) — set the <c>sticky</c> flag on a hot-tier entry.
    /// Sticky is the merged replacement for the retired pinned tier: a sticky
    /// hot row is always injected verbatim (via the sticky block) and is
    /// excluded from ordinary hot listings. Sticky is a hot-only concept — only
    /// the <c>hot_*</c> tables carry the column — so implementations key on
    /// (type, id) and operate against the hot table.
    /// </summary>
    void SetSticky(ContentType type, string id, bool sticky);

    /// <summary>
    /// Tier model v2 (Task 5) — read the <c>sticky</c> flag of a hot-tier
    /// entry. Returns <c>false</c> when the row does not exist in hot.
    /// </summary>
    bool IsSticky(ContentType type, string id);
}

/// <summary>
/// Options for <see cref="IStore.Insert"/>.
/// </summary>
public sealed record InsertEntryOpts(
    string Content,
    string? Summary = null,
    string? Source = null,
    SourceTool? SourceTool = null,
    string? Project = null,
    IReadOnlyList<string>? Tags = null,
    string? ParentId = null,
    string? CollectionId = null,
    string? MetadataJson = null,
    /// <summary>
    /// Optional caller-supplied id. When set, the store uses this value
    /// instead of generating a new one (e.g. Guid / ULID). Used by
    /// <c>MigrateToRemoteHandler</c> to preserve original entry ids.
    /// </summary>
    string? Id = null,
    string? Scope = null,
    EntryType? EntryType = null,
    /// <summary>
    /// Optional caller-chosen creation time (unix milliseconds). When set,
    /// <see cref="SqliteStore"/> stores it as <c>created_at</c>; otherwise
    /// the insert time is used. <c>updated_at</c> and <c>last_accessed_at</c>
    /// are always the insert time. The Postgres store does not support it and
    /// throws <see cref="NotSupportedException"/> when it is set (git sync
    /// never runs on Postgres, and a caller must not be silently ignored).
    /// </summary>
    long? CreatedAt = null,
    /// <summary>
    /// Pin the entry in the insert itself, so write-time eviction never sees it
    /// unpinned. Only the hot tier has pins: ignored for warm and cold.
    /// </summary>
    bool Sticky = false);

/// <summary>
/// Options for <see cref="IStore.Update"/>. Each non-null field becomes
/// a SET clause. <see cref="Touch"/> bumps <c>access_count</c> and
/// <c>last_accessed_at</c>. Mirrors <c>UpdateEntryOpts</c> in TS.
/// </summary>
public sealed record UpdateEntryOpts
{
    public string? Content { get; init; }
    public string? Summary { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public string? Project { get; init; }
    public double? DecayScore { get; init; }
    public string? MetadataJson { get; init; }
    public bool Touch { get; init; }
    /// <summary>
    /// When true, <see cref="Summary"/>=null is written as SQL NULL instead of
    /// being ignored. Mirrors the TS distinction between "not in opts" and
    /// "explicit null". Same applies to <see cref="Project"/>.
    /// </summary>
    public bool ClearSummary { get; init; }
    public bool ClearProject { get; init; }
    /// <summary>
    /// New scope. Honored by <see cref="SqliteStore"/>; the Postgres store
    /// throws <see cref="NotSupportedException"/> when it is set.
    /// </summary>
    public string? Scope { get; init; }
    /// <summary>
    /// New entry type. Honored by <see cref="SqliteStore"/>; the Postgres
    /// store throws <see cref="NotSupportedException"/> when it is set.
    /// </summary>
    public EntryType? EntryType { get; init; }
    /// <summary>
    /// New source tool. Honored by <see cref="SqliteStore"/>; the Postgres
    /// store throws <see cref="NotSupportedException"/> when it is set (git sync).
    /// </summary>
    public SourceTool? SourceTool { get; init; }
    /// <summary>When true the source tool is cleared (written as NULL); wins over <see cref="SourceTool"/>.</summary>
    public bool ClearSourceTool { get; init; }
    /// <summary>
    /// New creation time (unix milliseconds). Honored by <see cref="SqliteStore"/>; the
    /// Postgres store throws <see cref="NotSupportedException"/> when it is set (git sync).
    /// </summary>
    public long? CreatedAt { get; init; }
}

/// <summary>
/// Options for <see cref="IStore.List"/> and related queries.
/// </summary>
public sealed record ListEntriesOpts
{
    public string? Project { get; init; }
    public bool IncludeGlobal { get; init; }
    /// <summary>
    /// Whitelisted as <c>"&lt;col&gt; &lt;dir&gt;"</c>. Column must be one of
    /// <c>created_at</c>, <c>updated_at</c>, <c>last_accessed_at</c>,
    /// <c>access_count</c>, <c>decay_score</c>, <c>content</c>. Direction
    /// defaults to DESC. Invalid columns throw <see cref="ArgumentException"/>.
    /// </summary>
    public string? OrderBy { get; init; }
    public int? Limit { get; init; }
    /// <summary>
    /// When set, only rows whose <c>parent_id</c> equals this value are returned.
    /// Used by <see cref="HierarchicalIndex.GetDocumentChunks"/> to fetch all
    /// chunks belonging to a specific document without a raw SQL dependency.
    /// </summary>
    public string? ParentId { get; init; }
    /// <summary>
    /// When set, only rows whose <c>scope</c> column matches one of the
    /// provided values are returned. An empty or null list means no scope
    /// filter is applied.
    /// </summary>
    public IReadOnlyList<string>? Scopes { get; init; }
    /// <summary>
    /// When set, only rows whose <c>entry_type</c> column matches the given
    /// <see cref="EntryType"/> are returned. Null means no entry-type filter.
    /// </summary>
    public EntryType? EntryType { get; init; }
    /// <summary>
    /// When set, only rows whose <c>source</c> column equals this value are
    /// returned. Used by <c>kb_resolve</c> to find the ingested document for
    /// a file path. Null means no source filter.
    /// </summary>
    public string? Source { get; init; }
    /// <summary>
    /// When true, only rows whose <c>project</c> column IS NULL (global
    /// entries) are returned. Mutually exclusive with <see cref="Project"/>;
    /// if both are set, <c>GlobalOnly</c> wins. Used by project-scoped pinned
    /// injection to fail closed when no project is detected.
    /// </summary>
    public bool GlobalOnly { get; init; }
    /// <summary>
    /// Tier model v2 (Task 5) — when true, only sticky hot rows are returned
    /// (<c>WHERE sticky = 1</c>). Sticky is hot-only, so stores apply this
    /// filter ONLY for <see cref="Tier.Hot"/> queries; on warm/cold it is a
    /// no-op (the column does not exist there). Mutually exclusive in intent
    /// with <see cref="ExcludeSticky"/>; if both are set, StickyOnly wins.
    /// </summary>
    public bool StickyOnly { get; init; }
    /// <summary>
    /// Tier model v2 (Task 5) — when true, sticky hot rows are omitted
    /// (<c>WHERE sticky = 0</c>) so they are not double-injected alongside the
    /// sticky block. Hot-only, same guard as <see cref="StickyOnly"/>.
    /// </summary>
    public bool ExcludeSticky { get; init; }
}
