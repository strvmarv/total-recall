// src/TotalRecall.Infrastructure/Usage/UsageScan.cs
//
// The result of reading a host's transcripts as whole messages. A host
// that writes several lines for one assistant message implements
// IMessageUsageImporter so the writer can count each message once and
// match rows it stored earlier under a line's own id. For such a host
// sinceMs selects files by modification time, not events by timestamp,
// in ScanAsync as well.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TotalRecall.Infrastructure.Usage;

/// <summary>
/// One assistant message. <c>Event.HostEventId</c> is the message key and
/// <c>LineIds</c> the ids of the transcript lines that carried it.
/// </summary>
public sealed record UsageMessage(UsageEvent Event, IReadOnlyList<string> LineIds);

/// <summary>
/// <c>NextWatermarkMs</c> is the value to pass as <c>sinceMs</c> next time;
/// <c>UnreadableFiles</c> holds the files and folders that could not be read.
/// </summary>
public sealed record UsageScan(
    IReadOnlyList<UsageMessage> Messages, long NextWatermarkMs, IReadOnlyList<string> UnreadableFiles);

public interface IMessageUsageImporter : IUsageImporter
{
    /// <summary>
    /// Read every transcript file modified at or after <paramref name="sinceMs"/>
    /// and return each message in those files once.
    /// </summary>
    Task<UsageScan> ScanMessagesAsync(long sinceMs, CancellationToken ct);
}
