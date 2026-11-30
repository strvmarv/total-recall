using System;
using System.Collections.Generic;
using System.Threading;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>A host's session files, read as the common <see cref="TranscriptRecord"/> (spec section 2).</summary>
public interface ITranscriptAdapter
{
    /// <summary>The host id, e.g. <c>claude-code</c>.</summary>
    string Host { get; }

    /// <summary>The resolved directory the session files live under.</summary>
    string Root { get; }

    /// <summary>
    /// The number of path components a session file has below <see cref="Root"/>: 2 for
    /// <c>&lt;root&gt;/&lt;project&gt;/&lt;file&gt;</c>, 1 for <c>&lt;root&gt;/&lt;file&gt;</c>.
    /// </summary>
    int SessionPathDepth { get; }

    /// <summary>
    /// True when a session whose head has no usable <c>cwd</c> takes its project from the name of its folder; false
    /// when that name does not decode safely, so the project is unknown.
    /// </summary>
    bool UsesProjectFolderFallback { get; }

    /// <summary>The host's session id rule (a marker's <c>session_id</c> is checked with it).</summary>
    bool IsValidSessionId(string id);

    /// <summary>True when <paramref name="fileName"/> is the file name of the session <paramref name="id"/>.</summary>
    bool IsSessionFileName(string fileName, string id);

    /// <summary>Whether the head names a subagent child; null when the host has no such signal.</summary>
    bool? IsChild(SessionHead head);

    /// <summary>Cheap: the session directory exists.</summary>
    bool Detect();

    /// <summary>Every valid session file, duplicates of an id included, unordered in meaning.</summary>
    SessionEnumeration EnumerateSessions();

    /// <summary>Cheap: reads the first lines only.</summary>
    SessionHead ReadHead(SessionSource source);

    /// <summary>True when <paramref name="offset"/> is 0 or the byte before it is <c>0x0A</c>.</summary>
    bool IsLineStart(SessionSource source, long offset);

    /// <summary>The records of the file's complete lines from <paramref name="startOffset"/> (a byte offset at a line start).</summary>
    IEnumerable<TranscriptRecord> ReadRecords(SessionSource source, long startOffset, ReadStats stats, CancellationToken ct);
}

public sealed record SessionSource(string HostSessionId, string Path, long Size, long MtimeMs);

/// <summary><see cref="Skipped"/> counts the names that fail the session id pattern.</summary>
public sealed record SessionEnumeration(IReadOnlyList<SessionSource> Sources, int Skipped);

/// <summary>
/// <see cref="Fingerprint"/> is null when the file has no complete first line yet, or its first line is over the limit.
/// <see cref="ParentSession"/> is the parent the header names (a non-empty string), and <see cref="CopiedHistory"/> is
/// true when the entry after the header is older than it (history copied from another session); hosts without these
/// leave the defaults.
/// </summary>
public sealed record SessionHead(
    string? Cwd,
    string? Entrypoint,
    DateTimeOffset? FirstTimestamp,
    string? Fingerprint,
    string? ParentSession = null,
    bool CopiedHistory = false);

public sealed record TranscriptRecord(RecordKind Kind, long StartOffset, long EndOffset, DateTimeOffset? Ts, string? Text, string? ToolName);

public enum RecordKind
{
    UserText,
    AssistantText,
    ToolStub,
    ToolError,
    CompactionBoundary,
    CompactionSummary,
}

/// <summary>Counts what a read passed over without turning it into a record.</summary>
public sealed class ReadStats
{
    public int SkippedLines { get; set; }
}
