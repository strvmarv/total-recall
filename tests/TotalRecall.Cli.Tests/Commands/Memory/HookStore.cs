// A store that offers only what a streaming export may call, with hooks around each row.

using System;
using System.Collections.Generic;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Cli.Tests.Commands.Memory;

/// <summary>List and every other member throws.</summary>
internal sealed class HookStore(IStore inner) : IStore
{
    /// <summary>Called when a table is asked for.</summary>
    public Action<Tier, ContentType>? OnTable { get; init; }

    /// <summary>Called when the next row is asked for and there is one, before it is handed over.</summary>
    public Action<Entry>? OnRow { get; init; }

    /// <summary>Called before <see cref="IsSticky"/> answers; may throw.</summary>
    public Action<string>? OnIsSticky { get; init; }

    public IEnumerable<Entry> Enumerate(Tier tier, ContentType type)
    {
        OnTable?.Invoke(tier, type);
        return Rows(tier, type);
    }

    private IEnumerable<Entry> Rows(Tier tier, ContentType type)
    {
        foreach (var e in inner.Enumerate(tier, type))
        {
            OnRow?.Invoke(e);
            yield return e;
        }
    }

    public IDisposable? BeginReadSnapshot() => inner.BeginReadSnapshot();

    public bool IsSticky(ContentType type, string id)
    {
        OnIsSticky?.Invoke(id);
        return inner.IsSticky(type, id);
    }

    public IReadOnlyList<Entry> List(Tier tier, ContentType type, ListEntriesOpts? opts = null) => throw new NotSupportedException("List");
    public string Insert(Tier tier, ContentType type, InsertEntryOpts opts) => throw new NotSupportedException();
    public string InsertWithEmbedding(Tier tier, ContentType type, InsertEntryOpts opts, ReadOnlyMemory<float> embedding) => throw new NotSupportedException();
    public Entry? Get(Tier tier, ContentType type, string id) => throw new NotSupportedException();
    public long? GetInternalKey(Tier tier, ContentType type, string id) => throw new NotSupportedException();
    public void Update(Tier tier, ContentType type, string id, UpdateEntryOpts opts) => throw new NotSupportedException();
    public void Delete(Tier tier, ContentType type, string id) => throw new NotSupportedException();
    public int Count(Tier tier, ContentType type) => throw new NotSupportedException();
    public int CountKnowledgeCollections() => throw new NotSupportedException();
    public IReadOnlyList<Entry> ListByMetadata(Tier tier, ContentType type, IReadOnlyDictionary<string, string> metadataFilter, ListEntriesOpts? opts = null) => throw new NotSupportedException();
    public void Move(Tier fromTier, ContentType fromType, Tier toTier, ContentType toType, string id) => throw new NotSupportedException();
    public string? FindByContent(Tier tier, ContentType type, string content) => throw new NotSupportedException();
    public void UpdateInjectionCounts(IReadOnlyList<(Tier tier, ContentType type, string id)> entries) => throw new NotSupportedException();
    public void SetSticky(ContentType type, string id, bool sticky) => throw new NotSupportedException();
}
