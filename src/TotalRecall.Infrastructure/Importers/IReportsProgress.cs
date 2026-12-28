using System;

namespace TotalRecall.Infrastructure.Importers;

/// <summary>An importer that can say how far it is, for an import that runs in the background.</summary>
public interface IReportsProgress
{
    /// <summary>
    /// Told the files looked at and the files found, once before the first file and after each one.
    /// </summary>
    Action<int, int>? Progress { set; }
}
