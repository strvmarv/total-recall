using System;
using System.Collections.Generic;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// The hosts whose session files the archive reads: the <c>session_start</c> pass, the sync of the current session and
/// <c>transcripts backfill</c> (search the archive, spec section 4, call 5; pi sessions, section 6). Claude Code, then
/// pi. Each call builds new adapters (construction reads nothing but the environment that locates the host's directory).
/// </summary>
public static class TranscriptAdapters
{
    /// <summary>The host names, in the order the adapters run.</summary>
    public static IReadOnlyList<string> Hosts { get; } = new[] { ClaudeCodeAdapter.HostName, PiAdapter.HostName };

    public static IReadOnlyList<ITranscriptAdapter> All() =>
        new ITranscriptAdapter[] { new ClaudeCodeAdapter(), new PiAdapter() };

    /// <summary>The production adapter of <paramref name="host"/> (one of <see cref="Hosts"/>).</summary>
    public static ITranscriptAdapter Create(string host) => host switch
    {
        ClaudeCodeAdapter.HostName => new ClaudeCodeAdapter(),
        PiAdapter.HostName => new PiAdapter(),
        _ => throw new ArgumentException($"unknown host '{host}'", nameof(host)),
    };

    /// <summary>The name a person knows the host by: <c>Claude Code</c> or <c>pi</c>.</summary>
    public static string DisplayName(string host) => host switch
    {
        ClaudeCodeAdapter.HostName => "Claude Code",
        PiAdapter.HostName => "pi",
        _ => host,
    };
}
