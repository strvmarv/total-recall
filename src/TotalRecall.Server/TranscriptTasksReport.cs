using System;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Transcripts;

namespace TotalRecall.Server;

/// <summary>
/// <c>backgroundTasks.transcripts</c> for <c>session_start</c> and <c>status</c> (sub-spec 2026-11-30, section 7): the
/// provider's state as the wire DTO. Null when there is no provider, nothing re-embeds, or the provider throws (logged
/// to stderr; it never fails the call).
/// </summary>
internal static class TranscriptTasksReport
{
    public static TranscriptTasksDto? Read(ITranscriptTasks? tasks)
    {
        if (tasks is null)
            return null;
        try
        {
            return tasks.Read() is { } s ? new TranscriptTasksDto(s.State, s.Done, s.Total) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] transcripts: reading the archive's re-embed state", ex);
            return null;
        }
    }
}
