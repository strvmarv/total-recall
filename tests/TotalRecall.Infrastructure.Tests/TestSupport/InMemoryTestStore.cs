// tests/TotalRecall.Infrastructure.Tests/TestSupport/InMemoryTestStore.cs
//
// Minimal mutating in-memory IStore for HotTierCompactorTests. Unlike the
// read-only stubs in this folder, this one actually moves entries between
// tiers so compaction tests can assert post-Move counts.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Memory;

namespace TotalRecall.Infrastructure.Tests.TestSupport;

public sealed class InMemoryTestStore : IStore
{
    private readonly Dictionary<(Tier, ContentType), List<Entry>> _store = new();

    // Tier model v2 (Task 5). Sticky is hot-only store-side state, tracked by
    // (ContentType, id) — never an Entry field. Honored by List for Tier.Hot.
    private readonly HashSet<(ContentType, string)> _sticky = new();

    private List<Entry> Slot(Tier tier, ContentType type)
    {
        if (!_store.TryGetValue((tier, type), out var list))
            _store[(tier, type)] = list = new List<Entry>();
        return list;
    }

    /// <summary>Add an entry to the given tier/type slot.</summary>
    public void Seed(Tier tier, ContentType type, Entry entry) =>
        Slot(tier, type).Add(entry);

    // --- IStore members used by HotTierCompactor ---

    public IReadOnlyList<Entry> List(Tier tier, ContentType type, ListEntriesOpts? opts = null)
    {
        IEnumerable<Entry> src = Slot(tier, type);
        // Sticky filter (hot-only) — real filtering so Tasks 6/7/8 tests that
        // rely on ExcludeSticky/StickyOnly don't silently pass by filtering
        // nothing. Guarded to Tier.Hot to mirror the SQLite store.
        if (tier.IsHot)
        {
            if (opts?.StickyOnly == true)
                src = src.Where(e => _sticky.Contains((type, e.Id)));
            else if (opts?.ExcludeSticky == true)
                src = src.Where(e => !_sticky.Contains((type, e.Id)));
        }
        return src.ToList(); // snapshot
    }

    public void SetSticky(ContentType type, string id, bool sticky)
    {
        if (sticky) _sticky.Add((type, id));
        else _sticky.Remove((type, id));
    }

    public bool IsSticky(ContentType type, string id) => _sticky.Contains((type, id));

    public int Count(Tier tier, ContentType type) =>
        Slot(tier, type).Count;

    public void Update(Tier tier, ContentType type, string id, UpdateEntryOpts opts)
    {
        var slot = Slot(tier, type);
        var idx = slot.FindIndex(e => e.Id == id);
        if (idx < 0)
            throw new InvalidOperationException($"entry '{id}' not found in {TierNames.TierName(tier)}/{TierNames.ContentTypeName(type)}");
        var e = slot[idx];
        // NOTE: F# records are immutable, so an update is a full reconstruction.
        // This positional Entry ctor mirrors every field by position — adding or
        // reordering an Entry field silently breaks this copy (the compiler only
        // catches a change in arity, not a reordering of same-typed fields).
        slot[idx] = new Entry(
            e.Id, e.Content, e.Summary, e.Source, e.SourceTool, e.Project,
            e.Tags, e.CreatedAt, e.UpdatedAt, e.LastAccessedAt, e.AccessCount,
            opts.DecayScore ?? e.DecayScore,
            e.ParentId, e.CollectionId, e.Scope, e.EntryType, e.MetadataJson, e.TimesInjected);
    }

    public void Move(Tier fromTier, ContentType fromType, Tier toTier, ContentType toType, string id)
    {
        var src = Slot(fromTier, fromType);
        var entry = src.FirstOrDefault(e => e.Id == id)
            ?? throw new InvalidOperationException($"entry '{id}' not found in {TierNames.TierName(fromTier)}/{TierNames.ContentTypeName(fromType)}");
        src.Remove(entry);
        Slot(toTier, toType).Add(entry);
    }

    // --- Stubs for the rest of IStore ---

    public string Insert(Tier tier, ContentType type, InsertEntryOpts opts) =>
        throw new NotSupportedException();

    public string InsertWithEmbedding(Tier tier, ContentType type, InsertEntryOpts opts,
        ReadOnlyMemory<float> embedding) =>
        throw new NotSupportedException();

    public Entry? Get(Tier tier, ContentType type, string id) =>
        Slot(tier, type).FirstOrDefault(e => e.Id == id);

    // The position in the slot stands in for a rowid.
    public long? GetInternalKey(Tier tier, ContentType type, string id)
    {
        var idx = Slot(tier, type).FindIndex(e => e.Id == id);
        return idx < 0 ? null : idx + 1;
    }

    public void Delete(Tier tier, ContentType type, string id) =>
        Slot(tier, type).RemoveAll(e => e.Id == id);

    public int CountKnowledgeCollections() =>
        throw new NotSupportedException();

    public IReadOnlyList<Entry> ListByMetadata(Tier tier, ContentType type,
        IReadOnlyDictionary<string, string> metadataFilter, ListEntriesOpts? opts = null) =>
        throw new NotSupportedException();

    public string? FindByContent(Tier tier, ContentType type, string content) =>
        throw new NotSupportedException();

    public void UpdateInjectionCounts(
        IReadOnlyList<(Tier tier, ContentType type, string id)> entries) =>
        throw new NotSupportedException();
}
