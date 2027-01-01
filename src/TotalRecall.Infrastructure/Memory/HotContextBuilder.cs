// src/TotalRecall.Infrastructure/Memory/HotContextBuilder.cs
//
// Single source of truth for selecting and rendering hot-tier entries within a
// token budget: which entries fit, at which detail level, and the exact text.
// The pinned block is PinnedBlockRenderer's.
//
// Pure: entries and options in, text out. It reads no store, config or clock,
// so every entry point (MCP server, CLI) can share it.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.FSharp.Core;
using TotalRecall.Core;

namespace TotalRecall.Infrastructure.Memory;

public static class HotContextBuilder
{
    /// <summary>
    /// Builds the hot-tier context block fed back to the host LLM. Entries are
    /// sorted by <see cref="Entry.DecayScore"/> descending. Uses heuristic token
    /// estimation for budget ceiling checks and optional BERT counting for
    /// precision reporting. Supports dynamic detail levels (Full → Summary →
    /// Compact), extractive truncation when an entry doesn't fit, extractive
    /// summary fallback, compact footer, and injected-ID tracking.
    /// </summary>
    public static BuildContextResult BuildContext(
        IReadOnlyList<Entry> hotEntries,
        BuildContextOptions options)
    {
        if (hotEntries.Count == 0)
            return new BuildContextResult
            {
                Context = string.Empty,
                Truncated = false,
                TokenCount = 0,
                EntriesFull = 0,
                EntriesSummary = 0,
                EntriesCompact = 0,
                InjectedIds = Array.Empty<string>(),
                CompactIds = Array.Empty<string>(),
            };

        var maxTokens = options.TokenBudget;
        var estimateTokens = options.EstimateTokens
            ?? HeuristicEstimateTokens;
        var exactCountTokens = options.CountTokens;
        var autoTag = options.AutoTag;

        var sorted = hotEntries.OrderByDescending(e => e.DecayScore).ToList();
        var result = new StringBuilder();
        var estimatedTokens = 0;
        var first = true;
        var truncated = false;
        var entriesFull = 0;
        var entriesSummary = 0;
        var entriesCompact = 0;
        var injectedIds = new List<string>();
        var compactIds = new List<string>();

        foreach (var e in sorted)
        {
            var remaining = maxTokens - estimatedTokens;
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }

            var detail = GetDetailLevel(e, remaining, estimateTokens, autoTag);
            if (detail is null)
            {
                // Even compact view doesn't fit — try extractive truncation
                var truncatedLine = TruncateEntry(e, remaining, estimateTokens, exactCountTokens, autoTag);
                if (truncatedLine is not null)
                {
                    var lineEst = estimateTokens(truncatedLine);
                    if (estimatedTokens + lineEst > maxTokens)
                    {
                        truncated = true;
                        break;
                    }
                    if (!first) result.Append('\n');
                    result.Append(truncatedLine);
                    estimatedTokens += (first ? 0 : 1) + lineEst;
                    injectedIds.Add(e.Id);
                    entriesSummary++;
                    first = false;
                }
                truncated = true;
                break;
            }

            var entryText = RenderEntry(e, detail.Value, autoTag);
            var entryEst = estimateTokens(entryText);
            var needed = (first ? 0 : 1) + entryEst;

            if (estimatedTokens + needed > maxTokens)
            {
                // Try downgrading to next detail level
                if (detail.Value == DetailLevel.Full)
                {
                    var summaryText = RenderEntry(e, DetailLevel.Summary, autoTag);
                    var summaryEst = estimateTokens(summaryText);
                    var summaryNeeded = (first ? 0 : 1) + summaryEst;
                    if (estimatedTokens + summaryNeeded <= maxTokens)
                    {
                        entryText = summaryText;
                        entryEst = summaryEst;
                        needed = summaryNeeded;
                        detail = DetailLevel.Summary;
                        entriesSummary++;
                    }
                    else
                    {
                        var compactText = RenderEntry(e, DetailLevel.Compact, autoTag);
                        var compactEst = estimateTokens(compactText);
                        var compactNeeded = (first ? 0 : 1) + compactEst;
                        if (estimatedTokens + compactNeeded <= maxTokens)
                        {
                            entryText = compactText;
                            entryEst = compactEst;
                            needed = compactNeeded;
                            detail = DetailLevel.Compact;
                            entriesCompact++;
                            compactIds.Add(e.Id);
                        }
                        else
                        {
                            truncated = true;
                            break;
                        }
                    }
                }
                else if (detail.Value == DetailLevel.Summary)
                {
                    var compactText = RenderEntry(e, DetailLevel.Compact, autoTag);
                    var compactEst = estimateTokens(compactText);
                    var compactNeeded = (first ? 0 : 1) + compactEst;
                    if (estimatedTokens + compactNeeded <= maxTokens)
                    {
                        entryText = compactText;
                        entryEst = compactEst;
                        needed = compactNeeded;
                        detail = DetailLevel.Compact;
                        entriesCompact++;
                        compactIds.Add(e.Id);
                    }
                    else
                    {
                        truncated = true;
                        break;
                    }
                }
                else
                {
                    truncated = true;
                    break;
                }
            }

            if (!first) result.Append('\n');
            result.Append(entryText);
            estimatedTokens += needed;
            injectedIds.Add(e.Id);
            if (detail.Value == DetailLevel.Full) entriesFull++;
            first = false;
        }

        // Compact footer (only if it fits in remaining budget)
        if (compactIds.Count > 0)
        {
            var footer = BuildCompactFooter(compactIds);
            var footerEst = estimateTokens(footer);
            if (estimatedTokens + footerEst <= maxTokens)
            {
                result.Append(footer);
                estimatedTokens += footerEst;
            }
        }

        var context = result.ToString();
        var exactCount = exactCountTokens?.Invoke(context) ?? estimatedTokens;

        return new BuildContextResult
        {
            Context = context,
            Truncated = truncated,
            TokenCount = exactCount,
            EntriesFull = entriesFull,
            EntriesSummary = entriesSummary,
            EntriesCompact = entriesCompact,
            InjectedIds = injectedIds,
            CompactIds = compactIds,
        };
    }

    // ---------- BuildContext helpers ----------

    internal enum DetailLevel { Full, Summary, Compact }

    /// <summary>
    /// Default heuristic: word count * 0.75. Used when no estimate delegate is
    /// provided. ~20% error is acceptable for budget ceiling checks.
    /// </summary>
    public static int HeuristicEstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return (int)Math.Ceiling(
            text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length * 0.75);
    }

    internal static DetailLevel? GetDetailLevel(
        Entry e,
        int remainingBudget,
        Func<string, int> estimateTokens,
        Func<EntryType, string[]?, string?, string>? autoTag)
    {
        var fullText = BuildContextLine(e, autoTag);
        if (estimateTokens(fullText) <= remainingBudget)
            return DetailLevel.Full;

        var summary = e.Summary is not null && FSharpOption<string>.get_IsSome(e.Summary)
            ? e.Summary.Value
            : ExtractFirstSentences(e.Content, 50);
        var summaryText = RenderEntryDetail(e, DetailLevel.Summary, autoTag, summary);
        if (estimateTokens(summaryText) <= remainingBudget)
            return DetailLevel.Summary;

        var compactText = RenderEntryDetail(e, DetailLevel.Compact, autoTag, null);
        if (estimateTokens(compactText) <= remainingBudget)
            return DetailLevel.Compact;

        return null;
    }

    internal static string RenderEntry(Entry e, DetailLevel detail,
        Func<EntryType, string[]?, string?, string>? autoTag)
    {
        var summary = (detail == DetailLevel.Summary && e.Summary is not null
            && FSharpOption<string>.get_IsSome(e.Summary))
            ? e.Summary.Value
            : detail == DetailLevel.Summary
                ? ExtractFirstSentences(e.Content, 50)
                : null;

        return RenderEntryDetail(e, detail, autoTag, summary);
    }

    internal static string RenderEntryDetail(Entry e, DetailLevel detail,
        Func<EntryType, string[]?, string?, string>? autoTag,
        string? summaryFallback)
    {
        if (detail == DetailLevel.Full)
            return BuildContextLine(e, autoTag);
        if (detail == DetailLevel.Compact)
            return FormatCompactEntry(e, autoTag);
        // Summary
        var content = summaryFallback
            ?? (e.Summary is not null && FSharpOption<string>.get_IsSome(e.Summary)
                ? e.Summary.Value
                : ExtractFirstSentences(e.Content, 50));
        return BuildContextLineForContent(e, content, autoTag);
    }

    internal static string BuildContextLine(Entry e,
        Func<EntryType, string[]?, string?, string>? autoTag = null)
    {
        if (autoTag is not null)
        {
            var tags = (IEnumerable<string>)e.Tags;
            var tagList = tags as string[] ?? tags.ToArray();
            return BuildContextLineCommon(e.Id, e.Content, tagList, autoTag(e.EntryType, tagList.Length > 0 ? tagList : null, e.Content));
        }
        return BuildContextLineForContent(e, e.Content, null);
    }

    internal static string BuildContextLineForContent(Entry e, string content,
        Func<EntryType, string[]?, string?, string>? autoTag)
    {
        var tags = (IEnumerable<string>)e.Tags;
        var tagList = tags as string[] ?? tags.ToArray();
        if (autoTag is not null)
        {
            return BuildContextLineCommon(e.Id, content, tagList,
                autoTag(e.EntryType, tagList.Length > 0 ? tagList : null, content));
        }
        return BuildContextLineCommon(e.Id, content, tagList, null);
    }

    private static string BuildContextLineCommon(string id, string content,
        string[] tags, string? tagString)
    {
        var sb = new StringBuilder("- ");
        sb.Append(content);
        if (tagString is not null && tagString.Length > 0)
        {
            sb.Append(' ').Append(tagString);
        }
        else if (tags.Length > 0)
        {
            sb.Append(" [");
            sb.Append(string.Join(", ", tags));
            sb.Append(']');
        }
        return sb.ToString();
    }

    internal static string FormatCompactEntry(Entry e,
        Func<EntryType, string[]?, string?, string>? autoTag)
    {
        var tags = (IEnumerable<string>)e.Tags;
        var tagList = tags as string[] ?? tags.ToArray();
        var tagStr = autoTag is not null
            ? autoTag(e.EntryType, tagList.Length > 0 ? tagList : null, e.Content)
            : FormatCompactTagsBasic(e.EntryType, tagList);
        var project = e.Project is not null && FSharpOption<string>.get_IsSome(e.Project)
            ? $" (project: {e.Project.Value})"
            : "";
        return $"- {tagStr}{project}";
    }

    /// <summary>
    /// Fallback compact tag formatting when AutoTagger is not available.
    /// Uses entry_type + user tags only (no keyword extraction).
    /// </summary>
    internal static string FormatCompactTagsBasic(EntryType entryType, string[] userTags)
    {
        var entryTypeStr = EntryTypeToString(entryType);
        var allTags = new List<string> { entryTypeStr };
        if (userTags.Length > 0)
            allTags.AddRange(userTags.Take(3));
        var tagStr = string.Join(", ", allTags.Distinct());
        if (tagStr.Length <= 60) return $"[{tagStr}]";
        // Truncate
        var result = $"[{entryTypeStr}";
        foreach (var t in allTags.Skip(1))
        {
            var candidate = $"{result}, {t}";
            if (candidate.Length + 1 > 60) break;
            result = candidate;
        }
        return $"{result}]";
    }

    /// <summary>
    /// AOT-safe EntryType to lowercase string. Does NOT use .ToString()
    /// which can fail under NativeAOT trimming of StructuredPrintfImpl.
    /// </summary>
    public static string EntryTypeToString(EntryType entryType)
    {
        if (entryType.IsCorrection) return "correction";
        if (entryType.IsPreference) return "preference";
        if (entryType.IsDecision) return "decision";
        if (entryType.IsSurfaced) return "surfaced";
        if (entryType.IsImported) return "imported";
        if (entryType.IsCompacted) return "compacted";
        if (entryType.IsIngested) return "ingested";
        return "unknown";
    }

    /// <summary>
    /// Extractive truncation: when an entry doesn't fit in remaining budget,
    /// try to include a sentence-level prefix. Prefer Summary if available.
    /// Returns null if even a minimal fragment doesn't fit.
    /// </summary>
    internal static string? TruncateEntry(
        Entry e,
        int remaining,
        Func<string, int> estimateTokens,
        Func<string, int>? exactCountTokens,
        Func<EntryType, string[]?, string?, string>? autoTag)
    {
        if (remaining <= 20) return null; // minimum fragment threshold

        // Prefer summary if available
        if (e.Summary is not null && FSharpOption<string>.get_IsSome(e.Summary))
        {
            var summary = e.Summary.Value;
            if (estimateTokens(summary) <= remaining)
                return BuildContextLineForContent(e, summary, autoTag);
        }

        // Sentence-level truncation
        var sentences = SplitSentences(e.Content);
        var sb = new StringBuilder();
        foreach (var s in sentences)
        {
            var candidate = sb.Length == 0 ? s : sb.ToString() + " " + s;
            var candidateText = BuildContextLineForContent(e, candidate, autoTag);
            if (estimateTokens(candidateText) > remaining)
            {
                if (sb.Length == 0) return null; // first sentence doesn't fit
                break;
            }
            sb.Append(sb.Length == 0 ? s : " " + s);
        }

        if (sb.Length == 0) return null;

        // Verify with exact count if available; bisect if still over
        var text = BuildContextLineForContent(e, sb.ToString() + " [...]", autoTag);
        if (exactCountTokens is not null)
        {
            if (exactCountTokens(text) > remaining)
            {
                // Bisect to make space
                while (sb.Length > 20)
                {
                    sb.Length = sb.Length / 2;
                    text = BuildContextLineForContent(e, sb.ToString() + " [...]", autoTag);
                    if (exactCountTokens(text) <= remaining) break;
                }
            }
        }
        return text;
    }

    /// <summary>
    /// Extracts the first sentences of content up to roughly maxTokens
    /// (estimated via word-count heuristic). Used as summary fallback when
    /// entry.Summary is null.
    /// </summary>
    internal static string ExtractFirstSentences(string content, int maxTokens)
    {
        if (string.IsNullOrWhiteSpace(content)) return content;
        var sentences = SplitSentences(content);
        var sb = new StringBuilder();
        var charBudget = maxTokens * 4;
        foreach (var s in sentences)
        {
            var candidate = sb.Length == 0 ? s : sb.ToString() + " " + s;
            if (candidate.Length > charBudget) break;
            sb.Append(sb.Length == 0 ? s : " " + s);
        }
        return sb.Length > 0 ? sb.ToString() : content[..Math.Min(content.Length, charBudget)];
    }

    /// <summary>
    /// Split content on sentence boundaries (. ! ? followed by space, or double newline).
    /// </summary>
    private static string[] SplitSentences(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
        // Split on sentence-ending punctuation followed by space, or double newline
        var parts = Regex.Split(text, @"(?<=[.!?])\s+|\n\n");
        return parts.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
    }

    internal static string BuildCompactFooter(IReadOnlyList<string> compactIds)
    {
        if (compactIds.Count == 0) return string.Empty;
        var countLabel = compactIds.Count == 1 ? "entry" : "entries";
        return $"\n── {compactIds.Count} {countLabel} in compact view. Use memory_get <id> for details.\n   IDs: {string.Join(", ", compactIds)}";
    }
}

/// <summary>
/// Options controlling <see cref="HotContextBuilder.BuildContext"/> behavior.
/// </summary>
public sealed record BuildContextOptions
{
    public int TokenBudget { get; init; } = 4000;
    public Func<string, int>? CountTokens { get; init; }
    public Func<string, int> EstimateTokens { get; init; } =
        HotContextBuilder.HeuristicEstimateTokens;
    public Func<EntryType, string[]?, string?, string>? AutoTag { get; init; }
}

/// <summary>
/// Result of <see cref="HotContextBuilder.BuildContext"/>. Includes token
/// counts, detail-level breakdowns, injected IDs, and compact IDs.
/// </summary>
public sealed record BuildContextResult
{
    public string Context { get; init; } = "";
    public bool Truncated { get; init; }
    public int TokenCount { get; init; }
    public int EntriesFull { get; init; }
    public int EntriesSummary { get; init; }
    public int EntriesCompact { get; init; }
    public IReadOnlyList<string> InjectedIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CompactIds { get; init; } = Array.Empty<string>();
}
