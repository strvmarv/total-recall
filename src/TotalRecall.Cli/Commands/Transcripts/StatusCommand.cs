using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.FSharp.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Transcripts;
using EmbeddingConfig = TotalRecall.Core.Config.EmbeddingConfig;

namespace TotalRecall.Cli.Commands.Transcripts;

/// <summary>
/// <c>total-recall transcripts status</c> (spec section 8): the setting, whether the archive is active (the sentinel,
/// and a difference between the two), the location, the counts, the forgotten sessions and projects with their
/// identifiers, the cutoff, and (search the archive, spec section 6) after the chunk count the embedding lines: the
/// counts, the embedder and its gate state, whose vectors are stored, the last embed run and how the archive is
/// searched, then the <c>automated sessions:</c> line ([transcripts] automated: skipped or kept, with the counts when the
/// archive exists) and, for a value that was not accepted, the line that says so. Needs no terminal and never creates
/// anything: the store is opened only when the archive tables already exist, and the embedder is inspected without
/// creating its models directory. Exit 1 when the archive cannot be located or read (and then it never says that
/// nothing is stored).
/// </summary>
public sealed class StatusCommand : TranscriptsCommandBase
{
    private const int MaxProjectRows = 30;

    public StatusCommand() { }

    /// <summary>Production's one read of the configuration (seam for tests, used when no seams are injected).</summary>
    internal Func<Tomlyn.Model.TomlTable> LoadTable { get; init; } = () => new ConfigLoader().LoadEffectiveTable();

    public StatusCommand(
        Func<TranscriptsSettings> settings,
        string mainDbPath,
        Func<string> storageMode,
        TranscriptSentinel sentinel,
        Func<bool> isInteractive,
        Func<string, bool> confirm,
        TextWriter output,
        TextWriter error,
        string userConfigPath,
        Func<EmbeddingConfig>? embeddingConfig = null,
        Func<EmbeddingConfig, EmbedderInspectionResult>? inspector = null)
        : base(settings, mainDbPath, storageMode, sentinel, isInteractive, confirm, output, error, userConfigPath,
            embeddingConfig, inspector) { }

    public override string Name => "status";
    public override string Description => "Show whether the transcript archive is on, where it is and what it holds";
    protected override string Usage => "Usage: total-recall transcripts status";

    /// <summary>
    /// Reads the embedder's identity and readiness without a side effect: the local provider's user models directory is
    /// not created, and a failure is reported in the embedder line, not logged.
    /// </summary>
    protected override EmbedderInspectionResult InspectProduction(EmbeddingConfig cfg) =>
        EmbedderInspection.InspectWithoutSideEffects(cfg);

    // status asks for the settings, the storage mode and the embedding configuration many times over: one read of the
    // configuration answers all of them, so they cannot disagree with each other.
    private sealed record LoadedConfig(TranscriptsSettings Settings, string StorageMode, EmbeddingConfig Embedding);

    private LoadedConfig? _config;

    private LoadedConfig Config => _config ??= Load();

    private LoadedConfig Load()
    {
        if (Injected)
            return new LoadedConfig(base.ReadSettings(), base.ReadStorageMode(), base.ReadEmbeddingConfig());

        // Strict, as the storage mode read was: a malformed file throws here and Report says so.
        var table = LoadTable();
        var config = ConfigLoader.ConfigFrom(table);
        return new LoadedConfig(
            ConfigLoader.TranscriptsSettingsFrom(table), TranscriptSentinel.EffectiveStorageMode(config), config.Embedding);
    }

    protected override TranscriptsSettings ReadSettings() => Config.Settings;

    protected override string ReadStorageMode() => Config.StorageMode;

    protected override EmbeddingConfig ReadEmbeddingConfig() => Config.Embedding;

    protected override int Execute(string[] args)
    {
        if (RejectArguments(args) is { } usage)
            return usage;

        return Report();
    }

    private int Report()
    {
        var exit = 0;

        // An unreadable configuration makes the settings loader return defaults: say nothing about the setting or
        // the contents then, only why.
        string storageMode;
        try
        {
            storageMode = ReadStorageMode();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Fail($"could not read the configuration: {ex.Message}");
        }

        var settings = ReadSettings();
        Out.WriteLine($"enabled = {(settings.Enabled ? "true" : "false")}");

        var sentinel = Sentinel;
        if (RequireAbsolute(sentinel.Path))
        {
            var active = sentinel.IsEnabled();
            Out.WriteLine($"active: {(active ? "yes" : "no")} (sentinel {sentinel.Path} {(active ? "present" : "absent")})");
            if (string.Equals(storageMode, "postgres", StringComparison.OrdinalIgnoreCase))
                Out.WriteLine("storage: postgres, where the transcript archive is not supported");
            if (TranscriptSentinel.IsActive(settings.Enabled, storageMode) != active)
            {
                Out.WriteLine("note: the setting and the sentinel differ; this applies at the next engine start");
            }
        }
        else
        {
            exit = 1;
        }

        var location = ResolveLocation(settings);
        if (location is null)
        {
            Out.WriteLine("location: unavailable");
            PrintInvalidAutomated(settings);
            return 1;
        }
        Out.WriteLine($"location: {Describe(location)}");
        if (!location.IsMainDatabase)
            PrintArchiveInMainDatabase();

        var opened = TranscriptStore.Open(location, create: false);
        switch (opened.Status)
        {
            case TranscriptOpenStatus.Absent:
                Out.WriteLine($"{(settings.Enabled ? "on" : "off")}, nothing stored");
                PrintAutomated(settings, null);
                return exit;
            case TranscriptOpenStatus.Outdated:
                // A session start upgrades it only while the archive is on and its storage mode supports it.
                var atStart = settings.Enabled && !string.Equals(storageMode, "postgres", StringComparison.OrdinalIgnoreCase);
                Out.WriteLine($"{opened.Message}; it is updated " + (atStart ? "at the next session start, or " : "") +
                              "by a command that changes the archive");
                Out.WriteLine($"{(settings.Enabled ? "on" : "off")}, not counted until it is updated");
                PrintAutomated(settings, null);
                return exit;
            case TranscriptOpenStatus.Opened when opened.Store is not null:
                break;
            default:
                opened.Store?.Dispose();
                return Fail(CouldNotRead(location, opened));
        }

        TranscriptStatus status;
        EmbeddingLines embedding;
        int skippedAutomated;
        using (var store = opened.Store)
        {
            try
            {
                status = store.Status();
                embedding = ReadEmbedding(store, settings, storageMode);
                skippedAutomated = store.CountSkippedAutomated();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Fail($"could not read the archive at {Describe(location)}: {ex.Message}");
            }
        }

        Print(status, embedding, settings, skippedAutomated);
        return exit;
    }

    /// <summary>
    /// With the archive in a separate file, says so when the main database holds one too (the only other location the
    /// configuration can still name), or that this could not be checked.
    /// </summary>
    private void PrintArchiveInMainDatabase()
    {
        var main = Path.GetFullPath(MainDbPath());
        var (present, unknown) = TranscriptStore.ProbeArchive(main);
        if (unknown is not null)
            Out.WriteLine($"note: could not check the main database ({main}) for an archive: {unknown}");
        else if (present)
            Out.WriteLine($"note: an archive also exists in the main database ({main}); db_path names a different path");
    }

    /// <summary>
    /// The <c>automated sessions:</c> line and, for a value of <c>[transcripts] automated</c> that was not accepted,
    /// the line that says so. <paramref name="counts"/> holds the records of skipped files (which can include files the
    /// host has since deleted) and the stored automated sessions; it is null only when the archive does not exist, and
    /// the line then carries no counts.
    /// </summary>
    private void PrintAutomated(TranscriptsSettings settings, (int Skipped, long Stored)? counts)
    {
        var keep = settings.Automated == "keep";
        string line;
        if (counts is not { } c)
            line = keep ? "automated sessions: kept" : "automated sessions: skipped by default";
        else if (keep)
            line = $"automated sessions: kept; {N(c.Stored)} stored";
        else
            line = $"automated sessions: skipped by default; {N(c.Skipped)} recorded as skipped, {N(c.Stored)} stored (kept earlier)";
        Out.WriteLine(line);
        PrintInvalidAutomated(settings);
    }

    /// <summary>The line for a value of <c>[transcripts] automated</c> that was not accepted, when there is one.</summary>
    private void PrintInvalidAutomated(TranscriptsSettings settings)
    {
        if (settings.AutomatedInvalid is { } invalid)
            Out.WriteLine($"automated: \"{invalid}\" is not \"skip\" or \"keep\"; using skip");
    }

    /// <summary>
    /// The five embedding lines, in the layout of spec section 6, and the archive's re-embed after a model change
    /// (sub-spec 2026-11-30, section 7) when there is one to report.
    /// </summary>
    private sealed record EmbeddingLines(string Counts, string Embedder, string Vectors, string LastRun, string Search,
        string? Task = null);

    private EmbeddingLines ReadEmbedding(ITranscriptStore store, TranscriptsSettings settings, string storageMode)
    {
        var postgres = string.Equals(storageMode, "postgres", StringComparison.OrdinalIgnoreCase);
        var counts = store.CountEmbedding();
        var record = store.ReadEmbedRun();

        using var check = CheckEmbedGate(store, settings, archiveActive: settings.Enabled, postgres: postgres);
        var gate = check.Gate;
        var current = check.Current;

        // A probe-time dimension refusal (the service ignored the configured dimensions) is not visible from config:
        // it holds while the recorded run refused this very provider and model.
        if (gate.CanEmbed && current is not null && record is not null
            && record.StateKind == nameof(EmbedState.DimensionRefused)
            && string.Equals(record.Provider, current.Provider, StringComparison.Ordinal)
            && string.Equals(record.Model, current.Model, StringComparison.Ordinal))
        {
            gate = new EmbedGateResult(EmbedState.DimensionRefused, record.State);
        }

        var countsLine = $"embedding: {Thousands(counts.Embedded)} of {Thousands(counts.Total)} chunks embedded " +
                         $"({Thousands(counts.Waiting)} waiting" +
                         (counts.GaveUp > 0 ? $", {Thousands(counts.GaveUp)} could not be embedded)" : ")");

        string embedder, search;
        if (gate.State == EmbedState.NotApplicable)
        {
            var why = postgres ? "postgres storage" : "the archive is off";
            embedder = $"not applicable ({why})";
            search = $"not available ({why})";
        }
        else
        {
            embedder = gate.CanEmbed && current is not null ? $"{current.Provider} {current.Model} (ready)" : gate.Text;
            search = gate.MeaningUsable ? "meaning and words" : "words only";
        }

        string vectors;
        if (check.Fingerprint is { } state)
        {
            vectors = state switch
            {
                FingerprintState.Match => $"made by {Render(current)}",
                FingerprintState.Mismatch => $"made by {Render(check.Stored)} (not used)",
                _ => "none yet",
            };
        }
        else
        {
            // The running embedder was not inspected (or could not be built): what is stored, from the archive alone.
            var stored = store.ReadEmbedFingerprint();
            vectors = stored is not null && counts.Embedded > 0 ? $"made by {Render(stored)}" : "none yet";
        }

        return new EmbeddingLines(
            countsLine,
            "embedder:  " + embedder,
            "vectors:   " + vectors,
            "last embed run: " + LastRun(record),
            "search:    " + search,
            gate.State == EmbedState.NotApplicable ? null : TaskLine(store, settings, storageMode, check));
    }

    /// <summary>
    /// The re-embed line: the state <c>backgroundTasks.transcripts</c> reports (<see cref="TranscriptTasks.Compute"/>,
    /// with the configuration current as a command reads it and the memories' stamp from the main database), or, for a
    /// mismatch nothing will rebuild, why the archive stays words only. Null when there is nothing to say.
    /// </summary>
    private string? TaskLine(ITranscriptStore store, TranscriptsSettings settings, string storageMode, EmbedCheck check)
    {
        if (check.Current is not { } current)
            return null;

        var cfg = ReadEmbeddingConfig();
        var provider = FSharpOption<string>.get_IsSome(cfg.Provider) ? cfg.Provider.Value : "local";
        var modelReady = check.Inspected is { } i && i.Readiness.Ready && i.Embedder is not null;
        // As the pass does: no marker file, no waiting or re-embedding task, whatever the setting says.
        var task = !Sentinel.IsEnabled() ? null : TranscriptTasks.Compute(store, new TranscriptTaskInputs(
            settings, storageMode, provider, current, modelReady, ReadOnModelChange(), ConfigCurrent: true,
            MemoriesMigratedTo));
        if (task is not null)
        {
            return task.State == TranscriptTaskState.Waiting
                ? "waiting for the memories to finish re-embedding"
                : $"re-embedding after a model change: {N(task.Done)} of {N(task.Total)} chunks";
        }

        if (check.Fingerprint == FingerprintState.Mismatch
            && check.Gate.State == EmbedState.FingerprintMismatch
            && DecideForCli(check, out var reason) == ArchiveRebuild.WordsOnly)
        {
            return $"words only after a model change: {reason}; run 'total-recall transcripts embed --rebuild'";
        }

        return null;
    }

    private static string LastRun(EmbedRunRecord? r)
    {
        if (r is null)
            return "none";
        var at = r.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var how = r.StoppedBy switch
        {
            "done" => "finished",
            "budget" => "stopped by budget",
            "cancelled" => "cancelled",
            "gate" or "failed" or "lease" => "stopped: " + r.State,
            _ => "stopped by " + r.StoppedBy,
        };
        return $"{at}, embedded {N(r.Embedded)}, {N(r.Remaining)} remaining, {how}";
    }

    private static string Render(ArchiveFingerprint? f) => f is null ? "unknown" : $"{f.Provider} {f.Model}";

    private static string Thousands(long n) => n.ToString("#,0", CultureInfo.InvariantCulture);

    private void Print(TranscriptStatus s, EmbeddingLines embedding, TranscriptsSettings settings, int skippedAutomated)
    {
        s.SessionsByKind.TryGetValue("interactive", out var interactive);
        s.SessionsByKind.TryGetValue("automated", out var automated);

        Out.WriteLine($"schema version: {s.SchemaVersion.ToString(CultureInfo.InvariantCulture)}");
        Out.WriteLine($"sessions: {N(s.Sessions)} (interactive {N(interactive)}, automated {N(automated)})");
        Out.WriteLine($"chunks: {N(s.Chunks)}");
        Out.WriteLine(embedding.Counts);
        Out.WriteLine(embedding.Embedder);
        Out.WriteLine(embedding.Vectors);
        Out.WriteLine(embedding.LastRun);
        Out.WriteLine(embedding.Search);
        if (embedding.Task is not null)
            Out.WriteLine(embedding.Task);
        PrintAutomated(settings, (skippedAutomated, automated));

        if (s.ByProjectAndKind.Count > 0)
        {
            Out.WriteLine("by project and kind:");
            foreach (var row in s.ByProjectAndKind.Take(MaxProjectRows))
                Out.WriteLine($"  {row.ProjectKey} {row.Kind}: {N(row.Sessions)} sessions, {N(row.Chunks)} chunks");
            if (s.ByProjectAndKind.Count > MaxProjectRows)
                Out.WriteLine($"  and {N(s.ByProjectAndKind.Count - MaxProjectRows)} more");
        }

        if (s.ByHost.Count > 0)
        {
            Out.WriteLine("by host:");
            foreach (var row in s.ByHost)
                Out.WriteLine($"  {row.Host}: {N(row.Sessions)} sessions, {N(row.Chunks)} chunks");
        }

        if (s.ForgottenSessions.Count == 0)
        {
            Out.WriteLine("forgotten sessions: none");
        }
        else
        {
            Out.WriteLine($"forgotten sessions: {N(s.ForgottenSessions.Count)}");
            foreach (var f in s.ForgottenSessions)
                Out.WriteLine($"  {f.Host}:{f.HostSessionId} (at {f.At})");
        }

        Out.WriteLine($"pruned sessions: {N(s.PrunedSessions)}");

        if (s.ForgottenProjects.Count == 0)
        {
            Out.WriteLine("forgotten projects: none");
        }
        else
        {
            Out.WriteLine($"forgotten projects: {N(s.ForgottenProjects.Count)}");
            foreach (var p in s.ForgottenProjects)
            {
                var roots = p.Roots.Count == 0 ? "" : $", directories: {string.Join(", ", p.Roots)}";
                Out.WriteLine($"  {p.ProjectKey} (at {p.At}{roots})");
            }
        }

        Out.WriteLine($"cutoff: {s.IngestNotBefore ?? "none"}");
    }
}
