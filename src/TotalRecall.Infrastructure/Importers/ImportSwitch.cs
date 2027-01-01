// src/TotalRecall.Infrastructure/Importers/ImportSwitch.cs
//
// TOTAL_RECALL_NO_IMPORT keeps other tools' files out of the store: no host importers, project docs, skills or token
// usage, at session_start, while the server runs, in the import_host and skill_import_host tools and in import-host. For isolated
// runs such as evals/startup-memory. An environment variable, because on Windows the importers find the user's
// profile without asking the environment, so a run can't point them elsewhere.

using System;
using System.Collections.Generic;
using TotalRecall.Infrastructure.WhatsNew;

namespace TotalRecall.Infrastructure.Importers;

public static class ImportSwitch
{
    public const string EnvVar = "TOTAL_RECALL_NO_IMPORT";

    /// <summary>Read like <see cref="UpdateSettings.NoUpdateCheckEnvVar"/>: any value but empty, "0" and "false".</summary>
    public static bool ImportsOff => UpdateSettings.EnvDisablesCheck(Environment.GetEnvironmentVariable(EnvVar));

    /// <summary><paramref name="importers"/>, or none when imports are off.</summary>
    public static List<T> Apply<T>(List<T> importers) => ImportsOff ? [] : importers;
}
