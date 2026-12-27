using System;

namespace TotalRecall.Infrastructure.Importers;

/// <summary>Why an import was ended before its last file.</summary>
public enum ImportStopReason
{
    /// <summary>The process is closing or the caller gave up.</summary>
    Cancelled,

    /// <summary>Another process took over the import lock.</summary>
    LockLost,

    /// <summary>The collection being filled was removed meanwhile.</summary>
    CollectionGone,
}

/// <summary>
/// Ends a whole import. It is not one file's error, so every per-file catch
/// lets it through: caught there, a stopped import would go on to the next
/// file and be counted as failures.
/// </summary>
public sealed class ImportStoppedException(ImportStopReason reason)
    : Exception("the import was stopped")
{
    public ImportStopReason Reason { get; } = reason;
}
