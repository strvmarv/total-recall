// src/TotalRecall.Infrastructure/Panel/PanelSyncViewReader.cs
//
// The git sync and transcript archive state of the panel's Sync view, read
// without changing anything: no migration, no file created, no network, no
// lock. The two sections fail on their own; a section or value that cannot be
// read is null. Every text is fixed or sanitised, so no exception message, path
// or credential reaches stdout; stderr gets logged diagnostics, as panel status
// does.

using System;
using System.IO;
using System.Text;
using Microsoft.FSharp.Core;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Json;
using TotalRecall.Infrastructure.Transcripts;
using Tomlyn.Model;

namespace TotalRecall.Infrastructure.Panel;

/// <summary>
/// The git sync state: <see cref="State"/> is <c>unavailable</c> (with <see cref="Storage"/>), <c>broken</c> (with
/// <see cref="Reason"/>), <c>notSetUp</c>, <c>notJoined</c> (with the configured repository) or <c>joined</c> (all but
/// the first two). <see cref="LastSuccess"/> is in Unix milliseconds.
/// </summary>
public sealed record PanelGitSection(
    string State, string? Storage = null, string? Reason = null, string? Remote = null, string? Branch = null,
    long? LastSuccess = null, bool LastError = false, int Waiting = 0, int Blocked = 0);

public sealed record PanelArchiveCounts(long Sessions, long Chunks, long Waiting, long Failed);

public sealed record PanelEmbedderState(bool Ready, string? Reason);

public sealed record PanelLastRun(long At, int Embedded, int Remaining, string How);

/// <summary>
/// The transcript archive. Without <see cref="Counts"/>, <see cref="Uncounted"/> says why (<c>absent</c>,
/// <c>upgrade</c> or <c>unreadable</c>), except when the archive is not supported and nothing was opened.
/// <see cref="Running"/> says whether an embed run is active; null when that was not read.
/// </summary>
public sealed record PanelArchiveSection(
    bool Enabled, bool Supported, PanelArchiveCounts? Counts = null, string? Uncounted = null,
    PanelEmbedderState? Embedder = null, PanelLastRun? LastRun = null, bool? Running = null);

public sealed record PanelSyncView(PanelGitSection? Git, PanelArchiveSection? Archive);

public static class PanelSyncViewReader
{
    // a locked database must not use up the time the panel gives the whole command
    private const int DatabaseTimeoutSeconds = 2;

    /// <summary>
    /// Reads both sections. Without a readable config both are null. Never throws.
    /// </summary>
    /// <param name="sync">What the git checks run on; the default is this machine.</param>
    /// <param name="inspect">
    /// Reads the embedder's identity and readiness; the default has no side effect. The embedder is disposed here.
    /// </param>
    public static PanelSyncView Read(
        Func<TomlTable> loadTable, Func<string> dbPath, PanelSyncEnvironment? sync = null,
        Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult>? inspect = null)
    {
        ArgumentNullException.ThrowIfNull(loadTable);
        ArgumentNullException.ThrowIfNull(dbPath);

        Core.Config.TotalRecallConfig config;
        TranscriptsSettings transcripts;
        try
        {
            var table = loadTable();
            config = ConfigLoader.ConfigFrom(table);
            transcripts = ConfigLoader.TranscriptsSettingsFrom(table);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel sync: the config could not be read", ex);
            return new PanelSyncView(null, null);
        }

        return new PanelSyncView(
            ReadSection("sync state", () => ReadGit(config, dbPath, sync ?? PanelSyncEnvironment.ForCurrentMachine())),
            ReadSection(
                "transcript archive",
                () => ReadArchive(
                    config, transcripts, dbPath, inspect ?? EmbedderInspection.InspectWithoutSideEffects)));
    }

    private static T? ReadSection<T>(string what, Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain($"[total-recall] panel sync: the {what} could not be read", ex);
            return null;
        }
    }

    private static string Mode(Core.Config.TotalRecallConfig config)
    {
        var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(config.Storage) ? config.Storage.Value : null;
        return SyncSetup.effectiveMode(
            storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);
    }

    /// <summary>Null without an absolute database path.</summary>
    private static string? DatabasePath(Func<string> dbPath)
    {
        var path = dbPath();
        return Path.IsPathRooted(path) ? path : null;
    }

    private static PanelGitSection? ReadGit(
        Core.Config.TotalRecallConfig config, Func<string> dbPath, PanelSyncEnvironment env)
    {
        var mode = Mode(config);
        if (mode is "cortex" or "postgres")
            return new PanelGitSection("unavailable", Storage: mode);

        var settings = FSharpOption<Core.Config.GitSyncConfig>.get_IsSome(config.GitSync)
            ? config.GitSync.Value
            : Core.Config.GitSyncSettings.defaults;
        // only the git mode refuses to start on it
        if (mode == "git"
            && GitSyncStartupCheck.Problem(settings, OperatingSystem.IsWindows(), env.PathVariable) is { } problem)
            return Broken(problem);
        if (mode != "git")
            return new PanelGitSection("notSetUp");

        if (DatabasePath(dbPath) is not { } path)
            return null;
        if (PanelSyncReader.GitTooOld(settings, path, env))
            return Broken("git: " + SyncSetup.gitText(SyncSetup.GitFact.GitOld));

        var remote = FSharpOption<string>.get_IsSome(settings.Remote)
            ? GitSyncStatusReader.Sanitise(SyncSetup.displayRemote(settings.Remote.Value))
            : null;
        var branch = FSharpOption<string>.get_IsSome(settings.Branch)
            ? GitSyncStatusReader.Sanitise(settings.Branch.Value)
            : null;
        var notJoined = new PanelGitSection("notJoined", Remote: remote, Branch: branch);

        var open = ReadOnlyDatabase.Open(path, DatabaseTimeoutSeconds);
        if (open.Unknown is not null)
        {
            Console.Error.WriteLine($"[total-recall] panel sync: the database was not opened: {open.Unknown}");
            return null;
        }
        if (open.Connection is null)
            return notJoined;

        using var connection = open.Connection;
        var check = PanelSyncReader.Check(connection, settings, path, env);
        if (check.Kind is SyncCheckKind.NoRepository or SyncCheckKind.NotJoined)
            return notJoined;
        if (check.Block is not { } block)
            return null;
        return new PanelGitSection(
            "joined",
            Remote: remote,
            Branch: branch,
            LastSuccess: block.LastSuccess is { } at ? at.Value.ToUnixTimeMilliseconds() : null,
            LastError: block.LastError is not null,
            Waiting: block.PinsAwaitingReview + block.Conflicts + block.HeldDeletions,
            Blocked: block.Blocked);
    }

    private static PanelGitSection Broken(string reason) =>
        new("broken", Reason: GitSyncStatusReader.Sanitise(reason));

    private static PanelArchiveSection ReadArchive(
        Core.Config.TotalRecallConfig config, TranscriptsSettings settings, Func<string> dbPath,
        Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult> inspect)
    {
        if (Mode(config) == "postgres")
            return new PanelArchiveSection(settings.Enabled, Supported: false);

        var notCounted = new PanelArchiveSection(settings.Enabled, Supported: true, Uncounted: "unreadable");
        try
        {
            if (DatabasePath(dbPath) is not { } path)
                return notCounted;
            var location = TranscriptStore.ResolveLocation(settings, path, out var error);
            if (location is null)
            {
                Console.Error.WriteLine($"[total-recall] panel sync: the archive is unavailable: {error}");
                return notCounted;
            }

            var opened = TranscriptStore.OpenReadOnly(location);
            using var store = opened.Store;
            if (opened.Status == TranscriptOpenStatus.Absent)
                return notCounted with { Uncounted = "absent" };
            if (opened.Status == TranscriptOpenStatus.Outdated)
                return notCounted with { Uncounted = "upgrade" };
            if (opened.Status != TranscriptOpenStatus.Opened || store is null)
            {
                Console.Error.WriteLine($"[total-recall] panel sync: the archive was not opened: {opened.Message}");
                return notCounted;
            }

            var status = store.Status();
            var embedding = store.CountEmbedding();
            var record = store.ReadEmbedRun();
            return new PanelArchiveSection(
                settings.Enabled,
                Supported: true,
                Counts: new PanelArchiveCounts(status.Sessions, status.Chunks, embedding.Waiting, embedding.GaveUp),
                Embedder: settings.Enabled ? ReadEmbedder(store, config.Embedding, settings, record, inspect) : null,
                LastRun: record is null
                    ? null
                    : new PanelLastRun(
                        record.At.ToUnixTimeMilliseconds(), record.Embedded, record.Remaining, How(record.StoppedBy)),
                Running: ReadRunning(store));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel sync: the archive could not be read", ex);
            return notCounted;
        }
    }

    // on its own, so a lease that cannot be read does not hide the counts
    private static bool? ReadRunning(ITranscriptStore store)
    {
        try
        {
            return store.IsEmbedRunActive(
                Environment.MachineName, DateTimeOffset.UtcNow, TranscriptEmbedWorker.ProcessIsAlive);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel sync: the embed lease could not be read", ex);
            return null;
        }
    }

    /// <summary>The embed gate as <c>transcripts status</c> reads it; store reads may throw.</summary>
    private static PanelEmbedderState ReadEmbedder(
        ITranscriptStore store, Core.Config.EmbeddingConfig config, TranscriptsSettings settings,
        EmbedRunRecord? record, Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult> inspect)
    {
        var provider = FSharpOption<string>.get_IsSome(config.Provider) ? config.Provider.Value : "local";
        var preliminary = ArchiveGateCheck.Preliminary(
            provider, settings.AllowRemoteEmbedding, archiveActive: true, postgres: false);
        if (!preliminary.CanEmbed)
            return State(preliminary);

        EmbedderInspectionResult inspected;
        try
        {
            inspected = inspect(config);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel sync: building the embedder", ex);
            inspected = new EmbedderInspectionResult(null, null, new EmbedderReadiness(false, ex.Message), ex.Message);
        }

        try
        {
            var gate = ArchiveGateCheck.Evaluate(
                store, provider, settings.AllowRemoteEmbedding, archiveActive: true, postgres: false, inspected).Gate;
            return State(ArchiveGateCheck.WithRecordedRefusal(gate, inspected.Current, record));
        }
        finally
        {
            (inspected.Embedder as IDisposable)?.Dispose();
        }
    }

    // fixed text: the gate's own carries messages of the embedder
    private static PanelEmbedderState State(EmbedGateResult gate) => new(
        gate.CanEmbed,
        gate.State switch
        {
            EmbedState.Ready => null,
            EmbedState.RemoteNotAllowed => "the embedding provider is remote and allow_remote_embedding is off",
            EmbedState.DimensionRefused => "the provider's vectors do not fit the archive",
            EmbedState.FingerprintMismatch => "vectors were made by another embedding model",
            _ => "the embedding model is not ready",
        });

    private static string How(string stoppedBy) => stoppedBy switch
    {
        "done" => "finished",
        "budget" => "stopped by budget",
        "cancelled" => "cancelled",
        _ => "stopped",
    };

    /// <summary>One line of JSON; a section or value that was not read is <c>null</c>.</summary>
    public static string ToJson(PanelSyncView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var sb = new StringBuilder("{\"git\":");
        AppendGit(sb, view.Git);
        sb.Append(",\"archive\":");
        AppendArchive(sb, view.Archive);
        return sb.Append('}').ToString();
    }

    private static void AppendGit(StringBuilder sb, PanelGitSection? git)
    {
        if (git is null)
        {
            JsonWriter.AppendNull(sb);
            return;
        }

        sb.Append("{\"state\":");
        JsonWriter.AppendString(sb, git.State);
        switch (git.State)
        {
            case "unavailable":
                sb.Append(",\"storage\":");
                AppendStringOrNull(sb, git.Storage);
                break;
            case "broken":
                sb.Append(",\"reason\":");
                AppendStringOrNull(sb, git.Reason);
                break;
            case "notJoined":
            case "joined":
                sb.Append(",\"remote\":");
                AppendStringOrNull(sb, git.Remote);
                sb.Append(",\"branch\":");
                AppendStringOrNull(sb, git.Branch);
                break;
        }

        if (git.State == "joined")
        {
            sb.Append(",\"lastSuccess\":");
            if (git.LastSuccess is { } at) JsonWriter.AppendNumber(sb, at);
            else JsonWriter.AppendNull(sb);
            sb.Append(",\"lastError\":").Append(git.LastError ? "true" : "false");
            sb.Append(",\"waiting\":");
            JsonWriter.AppendNumber(sb, git.Waiting);
            sb.Append(",\"blocked\":");
            JsonWriter.AppendNumber(sb, git.Blocked);
        }

        sb.Append('}');
    }

    private static void AppendArchive(StringBuilder sb, PanelArchiveSection? archive)
    {
        if (archive is null)
        {
            JsonWriter.AppendNull(sb);
            return;
        }

        sb.Append("{\"enabled\":").Append(archive.Enabled ? "true" : "false");
        sb.Append(",\"supported\":").Append(archive.Supported ? "true" : "false");

        sb.Append(",\"running\":");
        if (archive.Running is { } running) sb.Append(running ? "true" : "false");
        else JsonWriter.AppendNull(sb);

        sb.Append(",\"counts\":");
        if (archive.Counts is { } counts)
        {
            sb.Append("{\"sessions\":");
            JsonWriter.AppendNumber(sb, counts.Sessions);
            sb.Append(",\"chunks\":");
            JsonWriter.AppendNumber(sb, counts.Chunks);
            sb.Append(",\"waiting\":");
            JsonWriter.AppendNumber(sb, counts.Waiting);
            sb.Append(",\"failed\":");
            JsonWriter.AppendNumber(sb, counts.Failed);
            sb.Append('}');
        }
        else
        {
            JsonWriter.AppendNull(sb);
        }

        sb.Append(",\"uncounted\":");
        AppendStringOrNull(sb, archive.Uncounted);

        sb.Append(",\"embedder\":");
        if (archive.Embedder is { } embedder)
        {
            sb.Append("{\"ready\":").Append(embedder.Ready ? "true" : "false");
            sb.Append(",\"reason\":");
            AppendStringOrNull(sb, embedder.Reason);
            sb.Append('}');
        }
        else
        {
            JsonWriter.AppendNull(sb);
        }

        sb.Append(",\"lastRun\":");
        if (archive.LastRun is { } run)
        {
            sb.Append("{\"at\":");
            JsonWriter.AppendNumber(sb, run.At);
            sb.Append(",\"embedded\":");
            JsonWriter.AppendNumber(sb, run.Embedded);
            sb.Append(",\"remaining\":");
            JsonWriter.AppendNumber(sb, run.Remaining);
            sb.Append(",\"how\":");
            JsonWriter.AppendString(sb, run.How);
            sb.Append('}');
        }
        else
        {
            JsonWriter.AppendNull(sb);
        }

        sb.Append('}');
    }

    private static void AppendStringOrNull(StringBuilder sb, string? value)
    {
        if (value is null) JsonWriter.AppendNull(sb);
        else JsonWriter.AppendString(sb, value);
    }
}
