using System;
using System.Threading;
using TotalRecall.Infrastructure.WhatsNew;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// The host the engine serves, as the transcript tools see it (spec 2026-11-27, call 7). <c>session_start</c> records
/// <see cref="HostIds.Resolve"/> of <c>TOTAL_RECALL_HOST</c> and the client name; before any record the host is
/// <c>TOTAL_RECALL_HOST</c> (normalised) when it is set, else unknown. <see cref="HostIds.Other"/> reads as unknown
/// (null), and unknown means no working-directory default. One per composition: production builds one composition per
/// process, so this is the process-wide value without a static that would leak between tests. Thread-safe.
/// </summary>
public sealed class CurrentHost
{
    private readonly Func<string?> _envHost;
    private string? _recorded;
    private int _hasRecord;

    /// <param name="envHost">Reads <c>TOTAL_RECALL_HOST</c>; called by every <see cref="Get"/> before a record and by <see cref="Record"/>.</param>
    public CurrentHost(Func<string?> envHost)
    {
        _envHost = envHost ?? throw new ArgumentNullException(nameof(envHost));
    }

    /// <summary>Records the host of a <c>session_start</c> whose optional <c>host</c> argument is <paramref name="clientName"/>.</summary>
    public void Record(string? clientName)
    {
        Volatile.Write(ref _recorded, HostIds.Resolve(_envHost(), clientName));
        Volatile.Write(ref _hasRecord, 1);
    }

    /// <summary>The recorded host id, else the environment's, or null when it is unknown.</summary>
    public string? Get()
    {
        string id;
        if (Volatile.Read(ref _hasRecord) == 1)
        {
            id = Volatile.Read(ref _recorded)!;
        }
        else
        {
            var env = _envHost();
            if (string.IsNullOrEmpty(env?.Trim(' '))) return null;
            id = HostIds.Normalize(env);
        }
        return string.Equals(id, HostIds.Other, StringComparison.Ordinal) ? null : id;
    }
}
