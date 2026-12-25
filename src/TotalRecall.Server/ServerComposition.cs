// src/TotalRecall.Server/ServerComposition.cs
//
// Plan 6 Task 6.3a — production composition root for the MCP server.
//
// Responsibilities split between two entry points:
//
//   1. BuildRegistry(...) — pure function that takes pre-built infrastructure
//      singletons plus a SessionLifecycle and StatusOptions, constructs all
//      41 core handlers, and registers them in a ToolRegistry. Pure means no I/O
//      and no disposal — all of that is the caller's job. This seam exists
//      for testability: a unit test can inject fakes and assert the handler
//      set is complete (count + expected names) without opening a real DB.
//
//   2. OpenProduction() — detects config and opens either a Postgres data
//      source or a Sqlite connection, runs schema migrations, constructs
//      OnnxEmbedder + all Infrastructure singletons, and returns a
//      ServerCompositionHandles that the Host can dispose on shutdown.
//      The Host is responsible for running
//      AutoMigrationGuard.CheckAndMigrateAsync BEFORE calling this (so the
//      migration path can rename the old DB before we open a handle on it).
//
// Handler budget: Memory (19) + KB (8) + Session (4) + Eval (5) + Config (2) + Misc (4) + Insights (1) = 43.
//
// AOT: no reflection. Every handler is constructed via direct `new`. The
// Eval/Config/ImportHost/CompactNow handlers have no-arg constructors that
// self-bootstrap their own short-lived Sqlite connection per invocation;
// this file registers them via `new` and lets them own that lifecycle.
// Memory/KB/Session/Status handlers share the process-lifetime connection
// via the borrowed-connection pattern (Infrastructure classes take a
// MsSqliteConnection and don't dispose it).

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.FSharp.Core;
using Npgsql;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Ingestion;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Search;
using TotalRecall.Infrastructure.Skills;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Server.Handlers;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Server;

/// <summary>
/// Bundle of disposable resources owned by the production composition root.
/// The Host disposes this on shutdown (Ctrl+C / SIGTERM / shutdown RPC) so
/// the underlying resource (Sqlite connection or Npgsql data source) releases
/// cleanly.
/// </summary>
public sealed class ServerCompositionHandles : IDisposable
{
    private readonly IDisposable _resource;
    private readonly Infrastructure.Sync.PeriodicSync? _periodicSync;
    private readonly System.Threading.CancellationTokenSource? _reindexCts;
    private readonly System.Threading.Tasks.Task? _reindexTask;
    public ToolRegistry Registry { get; }

    /// <summary>
    /// How long <see cref="Dispose"/> waits, after cancelling it, for background work that can be inside ONNX Runtime.
    /// A cancel takes effect after the embed or model load in progress; neither can be interrupted.
    /// </summary>
    internal static readonly TimeSpan BackgroundStopWait = TimeSpan.FromSeconds(10);

    /// <summary>The delay behind <see cref="BackgroundStopWait"/>. A test seam.</summary>
    internal Func<TimeSpan, System.Threading.CancellationToken, System.Threading.Tasks.Task> ShutdownDelay { get; set; } =
        (budget, ct) => System.Threading.Tasks.Task.Delay(budget, ct);

    /// <summary>
    /// Set by <see cref="Dispose"/> when the wait ran out. The process must then end without running native static
    /// destructors (<see cref="ShutdownExit"/>): the work still running may be inside ONNX Runtime (#226).
    /// </summary>
    public bool BackgroundWorkStillRunning { get; private set; }

    /// <summary>
    /// The <see cref="IStore"/> backing this composition (SqliteStore, PostgresStore,
    /// or RoutingStore in cortex mode). Exposed for test assertions.
    /// </summary>
    public IStore Store { get; }

    /// <summary>
    /// Human-friendly label for the effective storage backend, e.g. "sqlite",
    /// "postgres", "cortex", or "sqlite (cortex failed)" when a fallback occurred.
    /// </summary>
    public string StorageMode { get; }

    /// <summary>
    /// Live progress of an in-process background re-index, when one was started
    /// at composition (on_model_change=auto + a mismatched/unstamped-populated
    /// local index). Null when no background re-index is running. Read by
    /// session_start / the status tool to surface "re-indexing" state.
    /// </summary>
    public ReindexProgress? ReindexProgress { get; }

    /// <summary>
    /// Whether this composition wired an upload-capable skill client (cortex
    /// mode with [skill] auto_import = true). False in sqlite/postgres mode,
    /// and false in cortex mode unless explicitly opted into. Exposed for
    /// test assertions.
    /// </summary>
    public bool SkillAutoImportEnabled { get; }

    /// <summary>
    /// The transcript archive's <c>session_start</c> pass (sqlite and cortex; null on Postgres). Built here, started
    /// only by <c>session_start</c>; disposing the handles cancels a running pass. Exposed for tests.
    /// </summary>
    internal Infrastructure.Transcripts.ArchivePass? ArchivePass { get; }

    /// <summary>
    /// The provider of <c>backgroundTasks.transcripts</c> that <c>session_start</c> and <c>status</c> read (sqlite and
    /// cortex; null on Postgres). Exposed for tests that build their own <see cref="SessionLifecycle"/>.
    /// </summary>
    internal Infrastructure.Transcripts.ITranscriptTasks? TranscriptTasks { get; }

    /// <summary>
    /// The git sync follower (#354; on local storage: <c>sqlite</c>, <c>git</c> and <c>sqlite (git failed)</c>; null on
    /// cortex and postgres, their fallbacks included). It holds the git sync timer while <c>config.toml</c> asks for
    /// one. Built unstarted: only <c>Program.RunServeAsync</c> starts it. Cancelled first by <see cref="Dispose"/>.
    /// </summary>
    public Infrastructure.GitSync.IGitSyncScheduler? GitSync { get; }

    /// <summary>
    /// The embedder factory the composition put into the git sync runner's environment (a
    /// <see cref="NonOwningEmbedder"/> over <see cref="GitSyncSharedEmbedder"/>); null when the composition did not open
    /// in the git mode. For tests.
    /// </summary>
    internal Func<IEmbedder>? GitSyncEmbedderFactory { get; }

    /// <summary>
    /// The composition's own embedder, the one the handlers get and the git sync factory wraps; null when the
    /// composition did not open in the git mode. For tests.
    /// </summary>
    internal IEmbedder? GitSyncSharedEmbedder { get; }

    /// <summary>
    /// The timer that imports Claude Code's token usage again while the server runs (#198; sqlite, git and cortex;
    /// null on Postgres and in the <c>sqlite (cortex failed)</c> fallback). Built unstarted: only
    /// <c>Program.RunServeAsync</c> starts it.
    /// </summary>
    public Infrastructure.Usage.UsageRefreshScheduler? UsageRefresh { get; }

    /// <summary>Whether <see cref="UsageRefresh"/>'s pass queues what it stores for Cortex. For tests.</summary>
    internal bool UsageRefreshQueuesForCortex { get; }

    /// <summary>
    /// What <c>session_start</c> starts and does not wait for: the imports, the usage scan and the self-test (every
    /// storage mode). Built unstarted: only the session's initialization starts it.
    /// </summary>
    internal BackgroundLoader? Loader { get; }

    internal ServerCompositionHandles(IDisposable resource, ToolRegistry registry, IStore store, string storageMode = "sqlite", Infrastructure.Sync.PeriodicSync? periodicSync = null, ReindexProgress? reindexProgress = null, System.Threading.CancellationTokenSource? reindexCts = null, bool skillAutoImportEnabled = false, Infrastructure.Transcripts.ArchivePass? archivePass = null, Infrastructure.Transcripts.ITranscriptTasks? transcriptTasks = null, Infrastructure.GitSync.IGitSyncScheduler? gitSync = null, Func<IEmbedder>? gitSyncEmbedderFactory = null, IEmbedder? gitSyncSharedEmbedder = null, Infrastructure.Usage.UsageRefreshScheduler? usageRefresh = null, bool usageRefreshQueuesForCortex = false, System.Threading.Tasks.Task? reindexTask = null, BackgroundLoader? loader = null)
    {
        Loader = loader;
        _reindexTask = reindexTask;
        _resource = resource;
        Registry = registry;
        Store = store;
        StorageMode = storageMode;
        _periodicSync = periodicSync;
        ReindexProgress = reindexProgress;
        _reindexCts = reindexCts;
        SkillAutoImportEnabled = skillAutoImportEnabled;
        ArchivePass = archivePass;
        TranscriptTasks = transcriptTasks;
        GitSync = gitSync;
        GitSyncEmbedderFactory = gitSyncEmbedderFactory;
        GitSyncSharedEmbedder = gitSyncSharedEmbedder;
        UsageRefresh = usageRefresh;
        UsageRefreshQueuesForCortex = usageRefreshQueuesForCortex;
    }

    public void Dispose()
    {
        // The git sync timer first: cancelling it stops a later tick and every run under way, a session's included,
        // before anything below closes. It is disposed after the wait below, when its runs have ended, so that its
        // runner can close its own connection.
        try { GitSync?.Cancel(); } catch { /* best-effort */ }
        // The background loader: this only cancels it, so it can end while the rest is stopped.
        try { Loader?.Dispose(); } catch { /* best-effort */ }
        // The usage refresh next: its pass owns its own connection, and disposing it waits briefly for a running one.
        try { UsageRefresh?.Dispose(); } catch { /* best-effort */ }
        // Signal the background re-index worker to stop BEFORE tearing down the
        // primary resource. The worker owns its OWN connection (so it isn't using
        // _resource), but RunBatched persists a resume cursor with what it commits,
        // so cancelling is a clean, resumable shutdown. Best-effort
        // — disposal must never throw.
        // The archive pass owns its connection and embedder too; Dispose cancels its source (it stops between
        // sessions or batches) and disposes the source once the pass has ended.
        try { ArchivePass?.Dispose(); } catch { /* best-effort */ }
        try { _reindexCts?.Cancel(); } catch { /* best-effort */ }
        // The re-index, the archive pass, a git sync and the loader run ONNX Runtime on their own threads. Returning
        // while one is inside it crashes the process in the runtime's static destructors (#226), so wait for them here.
        BackgroundWorkStillRunning = !WaitForStop(
            ShutdownDelay, _reindexTask, ArchivePass?.WaitIdleAsync(), GitSync?.Completion, Loader?.Completion);
        try { GitSync?.Dispose(); } catch { /* best-effort */ }
        try { _reindexCts?.Dispose(); } catch { /* best-effort */ }
        try { _periodicSync?.Dispose(); } catch { /* best-effort */ }
        try { _resource.Dispose(); } catch { /* best-effort */ }
    }

    /// <summary>
    /// Waits at most <see cref="BackgroundStopWait"/> for the cancelled work; false when some of it still runs. Returns
    /// at once, without calling <paramref name="delay"/>, when nothing runs. Never throws.
    /// </summary>
    internal static bool WaitForStop(
        Func<TimeSpan, System.Threading.CancellationToken, System.Threading.Tasks.Task> delay,
        params System.Threading.Tasks.Task?[] work)
    {
        try
        {
            var all = System.Threading.Tasks.Task.WhenAll(work.OfType<System.Threading.Tasks.Task>());
            if (!all.IsCompleted)
            {
                System.Threading.Tasks.Task
                    .WhenAny(all, delay(BackgroundStopWait, System.Threading.CancellationToken.None))
                    .GetAwaiter().GetResult();
            }
            return all.IsCompleted;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Production composition root for the MCP server.
/// </summary>
public static class ServerComposition
{
    /// <summary>
    /// Build a ToolRegistry populated with all production handlers using
    /// the supplied Infrastructure singletons. Pure: no I/O, no disposal.
    /// Callable from both production (OpenProduction) and tests.
    /// </summary>
    public static ToolRegistry BuildRegistry(
        IStore store,
        IVectorSearch vectors,
        IEmbedder embedder,
        IHybridSearch hybrid,
        IFileIngester fileIngester,
        ICompactionLogReader compactionLog,
        ISessionLifecycle sessionLifecycle,
        StatusOptions statusOptions,
        Infrastructure.Sync.SyncService? syncService = null,
        Infrastructure.Sync.IRemoteBackend? remoteBackend = null,
        Infrastructure.Sync.PeriodicSync? periodicSync = null,
        string? scopeDefault = null,
        RetrievalEventLog? retrievalLog = null,
        Infrastructure.Sync.SyncQueue? syncQueue = null,
        CompactionLog? compactionLogWriter = null,
        Infrastructure.Sync.SyncBacklogReader? syncBacklog = null,
        int pinnedMaxChars = PinnedTierLimits.DefaultMaxContentChars,
        int hotMaxChars = 1200,
        ReindexProgress? reindexProgress = null,
        string querySource = "assistant",
        Infrastructure.Eval.SessionConfigSnapshot? configSnapshot = null,
        Infrastructure.WhatsNew.WhatsNewService? whatsNew = null,
        Infrastructure.Transcripts.IArchivePass? archivePass = null,
        Infrastructure.Transcripts.CurrentHost? currentHost = null,
        Func<(string Storage, Func<Core.SyncReport.Block>? Sync)>? storage = null,
        Infrastructure.Transcripts.ITranscriptTasks? transcriptTasks = null,
        BackgroundLoader? loader = null,
        SmokeTestFailureStore? smokeTestFailures = null,
        Func<Infrastructure.GitSync.IGitSessionSync?>? gitSession = null,
        Core.Config.EmbeddingConfig? embeddingConfig = null,
        SyncReviewSources? syncReview = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(vectors);
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentNullException.ThrowIfNull(hybrid);
        ArgumentNullException.ThrowIfNull(fileIngester);
        ArgumentNullException.ThrowIfNull(compactionLog);
        ArgumentNullException.ThrowIfNull(sessionLifecycle);
        ArgumentNullException.ThrowIfNull(statusOptions);

        var registry = new ToolRegistry();

        // ---- Memory (18, +1 assistant-only memory_feedback when a
        //      RetrievalEventLog is wired — see below) ----
        registry.Register(new MemoryStoreHandler(store, embedder, vectors, scopeDefault, pinnedMaxChars, hotMaxChars));
        registry.Register(new MemorySearchHandler(embedder, hybrid, scopeDefault, retrievalLog, syncQueue, querySource, configSnapshot));
        // Assistant-only feedback tool (Task 1.6). Registered immediately after
        // memory_search because it consumes the retrievalId memory_search emits.
        // Both production paths (sqlite + cortex) wire a RetrievalEventLog, so
        // this is always present in production; the null-guard keeps the
        // postgres/no-telemetry path clean. NOT added to the Web ToolAllowlist:
        // the browser must never reach it.
        if (retrievalLog is not null)
            registry.Register(new MemoryFeedbackHandler(retrievalLog));
        registry.Register(new MemoryGetHandler(store));
        registry.Register(new MemoryGetAllHandler(store));
        registry.Register(new MemoryUpdateHandler(store, embedder, vectors));
        registry.Register(new MemoryDeleteHandler(store, vectors));
        registry.Register(new MemoryPromoteHandler(store, vectors, embedder, compactionLogWriter, syncQueue, configSnapshot));
        registry.Register(new MemoryDemoteHandler(store, vectors, embedder, compactionLogWriter, syncQueue, configSnapshot,
            storage is null ? null : () => storage().Storage));
        // Tier model v2 (Task 5): pins now land in hot as sticky rows, so the
        // pin handler enforces the HOT content cap (not the retired pinned cap).
        registry.Register(new MemoryPinHandler(store, vectors, embedder, compactionLogWriter, syncQueue, hotMaxChars, configSnapshot));
        registry.Register(new MemoryUnpinHandler(store, vectors, embedder, compactionLogWriter, syncQueue, configSnapshot));
        registry.Register(new MemoryInspectHandler(store, compactionLog));
        registry.Register(new MemoryHistoryHandler(compactionLog));
        registry.Register(new MemoryRecentHandler(store, scopeDefault));
        registry.Register(new MemoryListHandler(store));
        registry.Register(new MemoryLineageHandler(compactionLog));
        registry.Register(new MemoryExportHandler(store));
        registry.Register(new MemoryImportHandler(store, vectors, embedder));
        registry.Register(new MemoryExtractHandler(store, embedder, scopeDefault));

        // Read-only search for the desktop panel (#280): no retrieval log and no sync queue, so it records nothing.
        registry.Register(new PanelSearchHandler(embedder, hybrid, remoteBackend, scopeDefault));

        // ---- KB (8) ----
        registry.Register(new KbSearchHandler(embedder, hybrid, remoteBackend, scopeDefault, retrievalLog, syncQueue, querySource, configSnapshot));
        registry.Register(new KbIngestFileHandler(fileIngester, scopeDefault));
        registry.Register(new KbIngestDirHandler(fileIngester, scopeDefault));
        registry.Register(new KbListCollectionsHandler(store));
        registry.Register(new KbRefreshHandler(store, vectors, fileIngester));
        registry.Register(new KbRemoveHandler(store, vectors));
        registry.Register(new KbSummarizeHandler(store));
        registry.Register(new KbResolveHandler(store));

        // ---- Session (4) ----
        registry.Register(new SessionStartHandler(sessionLifecycle, periodicSync, whatsNew, archivePass: archivePass, currentHost: currentHost, takeSmokeTestFailure: smokeTestFailures is null ? null : smokeTestFailures.Take, gitSession: gitSession));
        registry.Register(new SessionEndHandler(sessionLifecycle, store, compactionLogWriter, syncService: syncService, hotMaxContentChars: hotMaxChars, configSnapshot: configSnapshot, gitSession: gitSession, currentHost: currentHost));
        registry.Register(new SessionContextHandler(store));
        registry.Register(new SessionRefreshHandler(sessionLifecycle));

        // ---- Git sync review (1): always registered; it says when sync is not active (#185) ----
        registry.Register(new SyncReviewHandler(syncReview));

        // ---- Eval (5) — self-bootstrap production executors ----
        registry.Register(new EvalReportHandler());
        registry.Register(new EvalBenchmarkHandler());
        registry.Register(new EvalCompareHandler());
        registry.Register(new EvalSnapshotHandler());
        registry.Register(new EvalGrowHandler());

        // ---- Config (2) — self-bootstrap via ConfigLoader ----
        registry.Register(new ConfigGetHandler());
        registry.Register(new ConfigSetHandler());

        // ---- Misc (4) ----
        registry.Register(new StatusHandler(store, sessionLifecycle, statusOptions, syncBacklog, reindexProgress, storage, transcriptTasks, loader is null ? null : loader.Snapshot));
        // Self-bootstraps the 7 importers. A sync queue is wired where the loader's writer has one.
        registry.Register(new ImportHostHandler(embeddingConfig, queueForCortex: syncQueue is not null));
        registry.Register(new CompactNowHandler());
        registry.Register(new MigrateToRemoteHandler()); // self-bootstraps source+target stores

        // ---- Insights (1) — self-bootstraps a short-lived local SQLite store ----
        registry.Register(new InsightsHandler());

        // ---- Tasks (3): one in-memory list per server process, shown by the Claude Code panel (#229) ----
        var tasks = new TaskList();
        registry.Register(new TaskCreateHandler(tasks));
        registry.Register(new TaskUpdateHandler(tasks));
        registry.Register(new TaskListHandler(tasks));

        return registry;
    }

    /// <summary>
    /// Detect config and open the appropriate backend (Postgres or SQLite).
    /// When a Postgres connection string is configured, opens a
    /// <see cref="NpgsqlDataSource"/>; otherwise opens a SQLite connection at
    /// the standard user path.
    /// </summary>
    /// <remarks>
    /// The caller is responsible for running
    /// <see cref="AutoMigrationGuard.CheckAndMigrateAsync"/> BEFORE calling
    /// this method, so the legacy TS-format DB (if any) is renamed out of
    /// the way before we open a handle.
    /// </remarks>
    public static ServerCompositionHandles OpenProduction(string? dbPath = null, string querySource = "assistant")
    {
        // Seeded before the load, so a change made during startup is still followed.
        var configWatch = new Infrastructure.GitSync.ConfigFileWatch(ConfigFilePath());
        var cfg = new ConfigLoader().LoadEffectiveConfig();
        return OpenConfigured(cfg, dbPath, querySource, pathVariable: null, configWatch: configWatch);
    }

    /// <summary>
    /// <see cref="OpenProduction"/> after the configuration is loaded: picks the backend from <c>[storage] mode</c> and
    /// falls back to the local store, with a label, when cortex, postgres or git cannot be opened.
    /// <paramref name="pathVariable"/> is the <c>PATH</c> value <c>git</c> is looked for in (null: the process's own);
    /// a test passes its own so it need not change the process environment. <paramref name="configWatch"/> is the git
    /// sync follower's watch, seeded before <paramref name="cfg"/> was loaded (null: one is made here);
    /// <paramref name="followDelay"/> is the follower's delay between checks, a test seam;
    /// <paramref name="loaderWorkForTests"/> changes what the background loader runs, and
    /// <paramref name="loaderOptionsForTests"/> its delay and log, in the sqlite mode only.
    /// </summary>
    internal static ServerCompositionHandles OpenConfigured(
        Core.Config.TotalRecallConfig cfg, string? dbPath, string querySource, string? pathVariable,
        Infrastructure.Transcripts.ArchivePassOptions? archivePassOptions = null,
        Infrastructure.GitSync.ConfigFileWatch? configWatch = null,
        Func<TimeSpan, System.Threading.CancellationToken, System.Threading.Tasks.Task>? followDelay = null,
        Func<LoaderWork, LoaderWork>? loaderWorkForTests = null, BackgroundLoaderOptions? loaderOptionsForTests = null)
    {
        var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(cfg.Storage) ? cfg.Storage.Value : null;
        var configuredMode = Core.SyncSetup.effectiveMode(
            storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);

        // Map config values to friendly display names.
        static string FriendlyName(string mode) => mode switch
        {
            "local" => "sqlite",
            _ => mode
        };

        try
        {
            return configuredMode switch
            {
                "cortex" => OpenCortex(cfg, dbPath, FriendlyName(configuredMode), querySource, archivePassOptions, loaderWorkForTests),
                "postgres" => OpenPostgres(cfg, FriendlyName(configuredMode), querySource, loaderWorkForTests),
                "git" => OpenGit(cfg, dbPath, querySource, pathVariable, archivePassOptions, configWatch, followDelay, loaderWorkForTests),
                _ => OpenSqlite(cfg, dbPath, FriendlyName(configuredMode), querySource, archivePassOptions,
                    gitPathVariable: pathVariable, configWatch: configWatch, followDelay: followDelay,
                    loaderWorkForTests: loaderWorkForTests, loaderOptionsForTests: loaderOptionsForTests)
            };
        }
        catch (Exception ex) when (configuredMode is "cortex" or "postgres" or "git")
        {
            // Non-local backend failed — fall back to SQLite so the session
            // is still usable, and surface what happened in the storage label.
            var friendly = FriendlyName(configuredMode);
            Console.Error.WriteLine(
                $"[total-recall] {friendly} storage failed, falling back to sqlite: {ex.Message}");
            return OpenSqlite(cfg, dbPath, $"sqlite ({friendly} failed)", querySource, archivePassOptions,
                gitPathVariable: pathVariable, gitProblem: configuredMode == "git" ? ex.Message : null,
                configWatch: configWatch, followDelay: followDelay, loaderWorkForTests: loaderWorkForTests);
        }
    }

    /// <summary>
    /// The <c>git</c> storage mode: the plain local store plus a check that a sync can work at all. It runs no git
    /// command and makes no network call (it is on the MCP boot path): a usable <c>[git_sync] remote</c> and branch
    /// and a <c>git</c> executable on the <c>PATH</c>. Anything else throws, and the caller falls back to the local
    /// store as <c>sqlite (git failed)</c>. Whether this machine has joined the repository is a state the sync cycle
    /// reports, not a boot failure.
    /// </summary>
    internal static ServerCompositionHandles OpenGit(
        Core.Config.TotalRecallConfig cfg, string? dbPath, string querySource, string? pathVariable,
        Infrastructure.Transcripts.ArchivePassOptions? archivePassOptions = null,
        Infrastructure.GitSync.ConfigFileWatch? configWatch = null,
        Func<TimeSpan, System.Threading.CancellationToken, System.Threading.Tasks.Task>? followDelay = null,
        Func<LoaderWork, LoaderWork>? loaderWorkForTests = null)
    {
        var settings = GitSettingsOf(cfg);

        var problem = Infrastructure.GitSync.GitSyncStartupCheck.Problem(settings, OperatingSystem.IsWindows(), pathVariable);
        if (problem is not null)
            throw new InvalidOperationException(problem);

        foreach (var warning in settings.Warnings)
            Console.Error.WriteLine($"[total-recall] {warning}"); // normalise warnings never quote the remote

        return OpenSqlite(cfg, dbPath, "git", querySource, archivePassOptions,
            gitPathVariable: pathVariable, configWatch: configWatch, followDelay: followDelay, loaderWorkForTests: loaderWorkForTests);
    }

    /// <summary>
    /// The <c>sync_review</c> listing when sync is not active (#185), so that items left by an earlier git setup can still
    /// be seen: read-only, no git, no network, no lock and nothing created. A failure is the listing's reason.
    /// </summary>
    internal static Infrastructure.GitSync.ReviewListing ReadInactiveReview(
        Core.Config.TotalRecallConfig cfg, string databasePath, string configPath)
    {
        try
        {
            var env = Infrastructure.GitSync.SyncEnvironmentFactory.CreateReview(
                cfg, null, databasePath, configPath, McpServer.ResolveServerVersion(), _ => { }, null, null, out var probe);
            using (probe)
            {
                using var service = new Infrastructure.GitSync.ReviewService(env, readTimeoutSeconds: 3);
                return service.List();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Infrastructure.Diagnostics.ExceptionLogger.LogChain(Console.Error, "sync review", ex);
            return new Infrastructure.GitSync.ReviewListing([], ex.Message);
        }
    }

    private static Core.Config.GitSyncConfig GitSettingsOf(Core.Config.TotalRecallConfig cfg) =>
        FSharpOption<Core.Config.GitSyncConfig>.get_IsSome(cfg.GitSync)
            ? cfg.GitSync.Value
            : Core.Config.GitSyncSettings.defaults;

    private static string ConfigFilePath() => Path.Combine(ConfigLoader.GetDataDir(), "config.toml");

    /// <summary>
    /// Build the LOCAL (sqlite) tool surface against a throwaway <paramref name="dbPath"/>,
    /// IGNORING the machine's configured backend (OpenSqlite does not consult
    /// cfg.Storage.Mode). Used by <see cref="CatalogDumper"/> to emit the committed
    /// catalog.json. Unlike forcing local mode via environment variables, this does
    /// NOT mutate process-wide state — essential because xunit runs the catalog test
    /// concurrently with tests that read TOTAL_RECALL_* env, and mutating that env
    /// would race them into flaky failures.
    /// </summary>
    internal static ServerCompositionHandles OpenLocalForCatalog(
        string dbPath, Infrastructure.Transcripts.ArchivePassOptions? archivePassOptions = null)
    {
        var cfg = new ConfigLoader().LoadEffectiveConfig();
        return OpenSqlite(cfg, dbPath, "sqlite", archivePassOptions: archivePassOptions);
    }

    /// <summary>
    /// The what's-new notice service for this process. Construction does no I/O
    /// (the catalog dump builds a registry too): the setting, the clock and the
    /// TOTAL_RECALL_HOST override are read lazily, on each session_start.
    /// </summary>
    internal static Infrastructure.WhatsNew.WhatsNewService BuildWhatsNew() => new(
        McpServer.ResolveServerVersion(),
        Infrastructure.WhatsNew.WhatsNewState.DefaultDir(),
        AppContext.BaseDirectory,
        () => ConfigLoader.LoadUpdatesNoticeEnabled(),
        () => DateTimeOffset.UtcNow,
        () => Environment.GetEnvironmentVariable("TOTAL_RECALL_HOST"),
        checkSetting: () => ConfigLoader.LoadUpdatesCheckEnabled(),
        noUpdateCheckEnv: () => Environment.GetEnvironmentVariable(Infrastructure.WhatsNew.UpdateSettings.NoUpdateCheckEnvVar));

    // Resolve the embedder model-change policy from config (FSharp option interop
    // in one place). Used by every backend's startup migration call.
    private static OnModelChange ResolveOnModelChange(Core.Config.TotalRecallConfig cfg) =>
        OnModelChangePolicy.Parse(
            FSharpOption<string>.get_IsSome(cfg.Embedding.OnModelChange) ? cfg.Embedding.OnModelChange.Value : null);

    /// <summary>
    /// Given the <see cref="EmbedderMigration.EnsureCompatibleSqlite"/> decision,
    /// start an IN-PROCESS background re-index worker when (and only when) the
    /// decision is <see cref="EmbedderCompatibility.ReindexInBackground"/>. Returns
    /// the live <see cref="ReindexProgress"/>, the <see cref="System.Threading.CancellationTokenSource"/>
    /// that owns the worker's lifetime and the worker's task (all null when no worker is started) so the
    /// composition handles can surface progress and cancel on dispose.
    ///
    /// Fire-and-forget: the slow re-embed stays off the MCP handshake path — this
    /// returns essentially immediately. The worker opens its OWN sqlite connection
    /// and its OWN embedder because Microsoft.Data.Sqlite connections are not
    /// thread-safe to share and the server's primary connection is used by request
    /// handlers on other threads.
    /// </summary>
    /// <param name="embedderFactory">Seam for tests to inject a deterministic
    /// embedder; defaults to <see cref="EmbedderFactory.CreateFromConfig"/> over
    /// <paramref name="embCfg"/> (the real ONNX embedder in production).</param>
    /// <param name="onCompleted">Run by <see cref="ReindexCoordinator.Run"/> after a full pass (the memories carry the new
    /// stamp); the compositions pass a forced kick of the archive pass, late bound because the pass is built after this
    /// call. Never on a failure, a cancellation or a lock held elsewhere.</param>
    internal static (ReindexProgress?, System.Threading.CancellationTokenSource?, System.Threading.Tasks.Task?) MaybeStartBackgroundReindex(
        EmbedderCompatibility decision, string resolvedDbPath, Core.Config.EmbeddingConfig embCfg,
        Func<IEmbedder>? embedderFactory = null, Action? onCompleted = null)
    {
        if (decision != EmbedderCompatibility.ReindexInBackground) return (null, null, null);

        var progress = new ReindexProgress();
        var cts = new System.Threading.CancellationTokenSource();
        var ct = cts.Token;
        var makeEmbedder = embedderFactory ?? (() => EmbedderFactory.CreateFromConfig(embCfg));

        Console.Error.WriteLine(
            "[total-recall] embedding model changed; starting background re-index of local vectors. " +
            "Retrieval quality is degraded until it completes.");

        var worker = System.Threading.Tasks.Task.Run(() =>
        {
            // OWN connection + OWN embedder: the server's primary connection is used by
            // request handlers on other threads; Microsoft.Data.Sqlite connections are not
            // thread-safe to share, and the ONNX InferenceSession gets its own instance.
            IEmbedder? wembedder = null;
            try
            {
                using var wconn = SqliteConnection.Open(resolvedDbPath); // WAL + busy_timeout already set; loads sqlite-vec
                var wstore = new SqliteStore(wconn);
                var wvec = new VectorSearch(wconn);
                wembedder = makeEmbedder();
                new ReindexCoordinator().Run(wconn, wstore, wvec, wembedder, progress, ct, Console.Error, onCompleted);
            }
            catch (OperationCanceledException) { /* shutdown; resume next boot */ }
            catch (Exception) when (ct.IsCancellationRequested) { /* cancel race (e.g. CTS disposed mid-cancel) — clean shutdown */ }
            catch (Exception ex)
            {
                progress.Fail(ex.Message);
                Console.Error.WriteLine($"[total-recall] background re-index worker error: {ex.Message}");
            }
            finally { try { (wembedder as IDisposable)?.Dispose(); } catch { /* best-effort */ } }
        }, ct);

        return (progress, cts, worker);
    }

    // A composition that fails must not leave its re-index worker running: the caller may fall back to another
    // composition, whose handles would neither stop nor wait for this one.
    private static void StopReindex(System.Threading.CancellationTokenSource? cts, System.Threading.Tasks.Task? worker)
    {
        try { cts?.Cancel(); } catch { /* best-effort */ }
        ServerCompositionHandles.WaitForStop(
            (budget, ct) => System.Threading.Tasks.Task.Delay(budget, ct), worker);
    }

    /// <summary>
    /// Builds the session-start regression check: this session's config snapshot
    /// against the previous one, scored with the config's regression thresholds
    /// and the warm similarity threshold. Local (sqlite-backed) modes only;
    /// Postgres has no snapshot store and passes no check.
    /// </summary>
    internal static Func<IReadOnlyList<Infrastructure.Eval.RegressionFinding>?> BuildRegressionCheck(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        RetrievalEventLog retrievalLog,
        Infrastructure.Eval.SessionConfigSnapshot configSnapshot,
        Core.Config.TotalRecallConfig cfg,
        Func<long>? nowMs = null)
    {
        var detector = new Infrastructure.Eval.RegressionDetector(
            new Infrastructure.Eval.ConfigSnapshotStore(conn),
            retrievalLog,
            configSnapshot,
            Infrastructure.Eval.RegressionOptions.FromConfig(cfg.Regression),
            cfg.Tiers.Warm.SimilarityThreshold,
            nowMs);
        return detector.Check;
    }

    /// <summary>
    /// Builds the version-gated first-run smoke test for the background loader, over the loader's own store and
    /// embedder. Null when it is not due, or when now is no time to measure the local embedder: a background re-embed
    /// has not finished (it competes for the CPU and the vectors are mid-change), or the embedder is not the bundled
    /// 384-dimension local model (a remote one would blow the time cap, and the isolated database's vector tables are
    /// fixed at 384). <paramref name="shared"/>: see <see cref="SmokeTestKey"/>. The run uses an isolated throwaway
    /// database and the bundled <c>eval/</c> files, resolved when it runs so a missing file is reported by the gate.
    /// <paramref name="run"/>, <paramref name="machineName"/> and <paramref name="evalDir"/> are test seams.
    /// </summary>
    internal static SmokeTestGate? BuildSmokeTest(
        IMetaStore meta,
        string version,
        bool shared,
        IEmbedder embedder,
        ReindexProgress? reindexProgress = null,
        Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<Infrastructure.Eval.BenchmarkResult>>? run = null,
        string? machineName = null,
        string? evalDir = null)
    {
        // A progress object exists only when a re-embed was started; Idle covers the time before it reports Running.
        if (reindexProgress is { State: ReindexProgress.Phase.Idle or ReindexProgress.Phase.Running }) return null;
        var described = embedder.Descriptor;
        if (!string.Equals(described.Provider, "local", StringComparison.Ordinal) || described.Dimensions != 384) return null;

        System.Threading.Tasks.Task<Infrastructure.Eval.BenchmarkResult> DefaultRun(System.Threading.CancellationToken ct)
        {
            var start = evalDir ?? AppContext.BaseDirectory;
            var opts = new Infrastructure.Eval.BenchmarkOptions(
                Infrastructure.Eval.EvalPaths.ResolveFrom(start, "corpus", "memories.jsonl"),
                Infrastructure.Eval.EvalPaths.ResolveFrom(start, "benchmarks", "smoke.jsonl"));
            return Infrastructure.Eval.IsolatedBenchmark.RunAsync(opts, embedder, ct);
        }

        var gate = new SmokeTestGate(
            meta, version, run ?? DefaultRun, SmokeTestKey(SmokeTestGate.MetaKey, shared, machineName),
            failures: BuildSmokeTestFailures(meta, version, shared, machineName));
        return gate.IsDue() ? gate : null;
    }

    /// <summary>
    /// The failed self-test that waits for a <c>session_start</c>: written by the loader's gate, taken by the handler,
    /// each over its own connection.
    /// </summary>
    internal static SmokeTestFailureStore BuildSmokeTestFailures(
        IMetaStore meta, string version, bool shared, string? machineName = null) =>
        new(meta, version, SmokeTestKey(SmokeTestFailureStore.MetaKey, shared, machineName));

    /// <summary>
    /// Postgres <c>_meta</c> is shared by every machine on the database, so there the key carries the machine name:
    /// one machine's pass would otherwise hide the test everywhere else.
    /// </summary>
    private static string SmokeTestKey(string key, bool shared, string? machineName) =>
        shared ? $"{key}:{machineName ?? Environment.MachineName}" : key;

    private static ServerCompositionHandles OpenSqlite(Core.Config.TotalRecallConfig cfg, string? dbPath, string storageMode = "sqlite", string querySource = "assistant", Infrastructure.Transcripts.ArchivePassOptions? archivePassOptions = null, string? gitPathVariable = null, string? gitProblem = null, Infrastructure.GitSync.ConfigFileWatch? configWatch = null, Func<TimeSpan, System.Threading.CancellationToken, System.Threading.Tasks.Task>? followDelay = null, Func<LoaderWork, LoaderWork>? loaderWorkForTests = null, BackgroundLoaderOptions? loaderOptionsForTests = null)
    {
        var resolvedDbPath = dbPath ?? ConfigLoader.GetDbPath();
        Directory.CreateDirectory(ConfigLoader.GetDataDir());
        var dbParent = Path.GetDirectoryName(resolvedDbPath);
        if (!string.IsNullOrEmpty(dbParent))
        {
            Directory.CreateDirectory(dbParent);
        }

        var conn = SqliteConnection.Open(resolvedDbPath);
        // declared here so a failure after it was built disposes it (an unstarted runner's probe, gate and token source)
        Infrastructure.GitSync.IGitSyncScheduler? gitSync = null;
        System.Threading.CancellationTokenSource? reindexCts = null;
        System.Threading.Tasks.Task? reindexTask = null;
        try
        {
            MigrationRunner.RunMigrations(conn);

            // Phase 3 idea 2c — tool-result cache (SQLite-backed, local only).
            var toolCacheCfg = FSharpOption<Core.Config.ToolCacheConfig>.get_IsSome(cfg.ToolCache)
                ? cfg.ToolCache.Value : null;
            var toolCacheStore = new ToolCacheStore(
                conn,
                maxEntries: toolCacheCfg?.MaxEntries ?? 200,
                defaultTtlSeconds: toolCacheCfg?.DefaultTtlSeconds ?? 600);

            var store = new SqliteStore(conn, ResolveScopeDefault(cfg));
            var vec = new VectorSearch(conn);
            var fts = new FtsSearch(conn);
            var embedder = EmbedderFactory.CreateFromConfig(cfg.Embedding);
            var onModelChange = ResolveOnModelChange(cfg);
            var decision = EmbedderMigration.EnsureCompatibleSqlite(store, embedder, onModelChange, Console.Error);
            // The memory re-embed's completion starts the archive's rebuild at once (a forced pass); the pass is built
            // below, so the kick is late bound through the box.
            var archivePassBox = new System.Runtime.CompilerServices.StrongBox<Infrastructure.Transcripts.ArchivePass?>();
            (var reindexProgress, reindexCts, reindexTask) = MaybeStartBackgroundReindex(
                decision, resolvedDbPath, cfg.Embedding,
                onCompleted: () => System.Threading.Volatile.Read(ref archivePassBox.Value)?.Kick(force: true));
            var hybrid = new HybridSearch(vec, fts, store, ResolveScopeDefault(cfg));

            var compactionLog = new CompactionLog(conn);

            var index = new HierarchicalIndex(store, embedder, vec);
            var validator = new IngestValidator(embedder, vec, store);
            var fileIngester = new FileIngester(index, validator);

            // The loader opens its own connection, stores and embedder when the session starts it.
            var usageScans = new Infrastructure.Usage.UsageScanGate();
            var loader = NewLoader(
                ct => OpenLocalLoaderWork(cfg, resolvedDbPath, usageScans, reindexProgress, cortex: null, ct),
                loaderWorkForTests, loaderOptionsForTests);

            // Skill infrastructure — always wire in sqlite mode so locally-scanned
            // skills are invokable via skill_get / skill_search without cortex.
            var skillCache = new SqliteSkillCache(conn);
            var localSkillSearch = new LocalSkillSearch(skillCache, embedder);
            var skillScanner = new ClaudeCodeSkillScanner();
            ICustomDirsSkillScanner? customDirsSkillScanner = null;
            {
                var extraDirs = Array.Empty<string>();
                if (FSharpOption<Core.Config.SkillConfig>.get_IsSome(cfg.Skill)
                    && FSharpOption<string[]>.get_IsSome(cfg.Skill.Value.ExtraDirs))
                    extraDirs = cfg.Skill.Value.ExtraDirs.Value;
                if (extraDirs.Length > 0)
                    customDirsSkillScanner = new CustomDirsSkillScanner(extraDirs);
            }
            ISkillImportService sqliteSkillService = new SkillImportService(
                skillScanner,
                NullSkillClient.Instance,
                customDirsScanner: customDirsSkillScanner,
                cache: skillCache,
                embedder: embedder);

            // Task 13 — `usage_status` MCP tool. SQLite-only for now: the
            // Postgres composition path has no usage indexer wired (Phase 2
            // out-of-scope), so it correspondingly exposes no read tool.
            // Constructed before SessionLifecycle so it can power
            // lastSessionAge in session_start.
            var usageQuery = new TotalRecall.Infrastructure.Usage.UsageQueryService(conn);

            // Phase 5: retrieval telemetry — log locally in sqlite-only mode.
            // syncQueue stays null because there is no cortex to push to.
            // Constructed before SessionLifecycle so the delegate can be passed in.
            var retrievalLog = new RetrievalEventLog(conn);

            // The session's config snapshot id, shared by SessionLifecycle
            // (pins it at session_start) and the handlers that log events.
            // Serializes the in-process config the server actually runs with.
            var configSnapshot = new Infrastructure.Eval.SessionConfigSnapshot(
                new Infrastructure.Eval.ConfigSnapshotStore(conn),
                ConfigJsonSerializer.Serialize(cfg));

            // The archive's marker file, read on every call: the tasks report, the pass and the tools all follow it.
            var transcriptSentinel = new Infrastructure.Transcripts.TranscriptSentinel(ConfigLoader.GetDataDir());

            // backgroundTasks.transcripts for session_start and status: the archive's re-embed after a model change.
            var transcriptTasks = BuildTranscriptTasks(cfg, resolvedDbPath, storageMode, store, transcriptSentinel.IsEnabled, archivePassOptions);

            // Git sync (#354): on local storage a follower holds the timer and follows config.toml; a cortex or postgres
            // configuration (their fallbacks included) has none. Nothing is opened or run here (the boot-path rule,
            // Program.cs): the environment, the runner and the scheduler are plain objects; the runner opens its own
            // connection and runs git only on a tick. Only Program.RunServeAsync starts the follower (`ui`,
            // `dump-catalog` and tests reach this composition too). The runner borrows this composition's embedder
            // (one model in memory).
            Func<IEmbedder>? gitSyncEmbedder = null;
            IEmbedder? gitSyncShared = null;
            Infrastructure.GitSync.GitSyncFollower? follower = null;
            if (storageMode is "sqlite" or "git" or "sqlite (git failed)")
            {
                Func<IEmbedder> borrowEmbedder = () => new NonOwningEmbedder(embedder);
                if (storageMode == "git")
                {
                    gitSyncShared = embedder;
                    gitSyncEmbedder = borrowEmbedder;
                }
                var configPath = ConfigFilePath();

                // The block of the status tool (D7, O2) goes with the plan: only a `git` one has it. It reads the
                // server's own connection through the one status reader, so it never disagrees with the CLI.
                Infrastructure.GitSync.GitSyncPlan Plan(
                    Core.Config.TotalRecallConfig planCfg, string name, string? problem, bool writeWarnings)
                {
                    var settings = GitSettingsOf(planCfg);
                    // "same settings": whether the mode is git, and [git_sync]
                    object key = (name != "sqlite", settings);
                    if (name != "git")
                        return new Infrastructure.GitSync.GitSyncPlan(key, name, null, null, problem);

                    var remote = settings.Remote.Value; // the startup check refused a configuration without one
                    var branch = FSharpOption<string>.get_IsSome(settings.Branch) ? settings.Branch.Value : null;
                    var clone = Infrastructure.GitSync.GitSyncPaths.For(
                        resolvedDbPath, remote, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()).CloneDirectory;
                    var source = new Infrastructure.GitSync.SyncStatusSource(remote, branch, clone);

                    Infrastructure.GitSync.IGitSyncScheduler CreateScheduler()
                    {
                        if (writeWarnings)
                        {
                            foreach (var warning in settings.Warnings)
                                Console.Error.WriteLine($"[total-recall] {warning}");
                        }
                        var env = Infrastructure.GitSync.SyncEnvironmentFactory.CreateReview(
                            planCfg, null, resolvedDbPath, configPath, McpServer.ResolveServerVersion(),
                            line => Console.Error.WriteLine("[total-recall] git sync: " + line), gitPathVariable, borrowEmbedder, out var probe);
                        var runner = new Infrastructure.GitSync.GitSyncRunner(env, new Infrastructure.GitSync.GitSyncRunnerOptions(
                            Infrastructure.GitSync.GitSyncRunnerLifetime.LongLived,
                            TimeSpan.FromSeconds(Core.SyncRunner.backgroundLockWaitSeconds(settings.SessionStartStallSeconds, settings.SessionStartMaxSeconds)),
                            "[total-recall] git sync", OwnedProbe: probe));
                        // the session reads and clears on the server's connection, from a handler only; its waiting list opens its own
                        // read-only connection and gives up on a locked database after 3 s; the runner opens its own
                        var session = Infrastructure.GitSync.GitSessionSyncFactory.Create(
                            runner, settings, conn, source, new Infrastructure.GitSync.ReviewService(env, readTimeoutSeconds: 3));
                        return new Infrastructure.GitSync.GitSyncScheduler(
                            runner, settings.IntervalSeconds, session: session,
                            review: new Infrastructure.GitSync.GitReview(runner, env, settings.SessionStartStallSeconds));
                    }

                    return new Infrastructure.GitSync.GitSyncPlan(
                        key, name, CreateScheduler, () => Infrastructure.GitSync.GitSyncStatusReader.Read(conn, source), null);
                }

                Infrastructure.GitSync.GitSyncPlan LoadPlan()
                {
                    var loaded = new ConfigLoader().LoadEffectiveConfig(configPath);
                    // only the storage mode and [git_sync] are applied; every other setting stays as at startup
                    var planCfg = new Core.Config.TotalRecallConfig(
                        cfg.Tiers, cfg.Compaction, cfg.Embedding, cfg.Regression, cfg.Search, loaded.Storage,
                        cfg.User, cfg.Cortex, cfg.Scope, cfg.Skill, cfg.ToolCache, loaded.GitSync);
                    var storage = FSharpOption<Core.Config.StorageConfig>.get_IsSome(loaded.Storage) ? loaded.Storage.Value : null;
                    var mode = Core.SyncSetup.effectiveMode(
                        storage?.Mode ?? FSharpOption<string>.None, storage?.ConnectionString ?? FSharpOption<string>.None);
                    if (mode != "git")
                        return Plan(planCfg, "sqlite", null, writeWarnings: true);
                    var problem = Infrastructure.GitSync.GitSyncStartupCheck.Problem(
                        GitSettingsOf(planCfg), OperatingSystem.IsWindows(), gitPathVariable);
                    return Plan(planCfg, problem is null ? "git" : "sqlite (git failed)", problem, writeWarnings: true);
                }

                // OpenGit has already written the initial warnings, and OpenConfigured the initial problem
                follower = new Infrastructure.GitSync.GitSyncFollower(
                    Plan(cfg, storageMode, gitProblem, writeWarnings: false),
                    configWatch ?? new Infrastructure.GitSync.ConfigFileWatch(configPath),
                    LoadPlan,
                    followDelay);
                gitSync = follower;
            }

            var sessionLifecycle = new SessionLifecycle(
                loader, store, compactionLog,
                storageMode: storageMode,
                skillImportService: sqliteSkillService,
                tokenBudget: cfg.Tiers.Hot.TokenBudget,
                maxEntries: cfg.Tiers.Hot.MaxEntries,
                usageQuery: usageQuery,
                embedder: embedder,
                autoDemoteMinInjections: cfg.Compaction.AutoDemoteMinInjections,
                taskWeight: cfg.Tiers.Hot.TaskWeight,
                compactionHintThreshold: cfg.Tiers.Hot.CompactionHintThreshold,
                retrievalStatsSince: retrievalLog.GetStatsSince,
                lastRetrievalBefore: retrievalLog.GetLastEventTimestampBefore,
                cacheStats: toolCacheStore.GetSessionStats,
                reindexProgress: reindexProgress,
                binaryDir: AppContext.BaseDirectory,
                projectScoping: ResolveProjectScoping(cfg),
                hotMaxContentChars: cfg.Tiers.Hot.MaxContentChars,
                vec: vec,
                promoteMinAccess: cfg.Compaction.PromoteMinAccess,
                promoteThreshold: cfg.Compaction.PromoteThreshold,
                compactionConfig: cfg.Compaction,
                configSnapshot: configSnapshot,
                regressionCheck: BuildRegressionCheck(conn, retrievalLog, configSnapshot, cfg),
                transcriptTasks: transcriptTasks,
                coldSweep: BuildColdSweep(store, store, store, compactionLog.LogEvent, cfg, embedder, reindexProgress),
                currentStorage: follower is null ? null : () => follower.StorageName);

            var statusOptions = new StatusOptions(
                DbPath: resolvedDbPath,
                EmbeddingModel: cfg.Embedding.Model,
                EmbeddingDimensions: cfg.Embedding.Dimensions,
                StorageMode: storageMode);

            // Opt-in transcript archive (off by default; the gate reads the sentinel on every call so the answer
            // follows `transcripts enable|disable` without a restart). sqlite and cortex only. The pass is built here,
            // before BuildRegistry (which stays pure), and only session_start starts it.
            var archivePass = BuildArchivePass(cfg, resolvedDbPath, storageMode, reindexProgress, transcriptSentinel.IsEnabled, archivePassOptions);
            System.Threading.Volatile.Write(ref archivePassBox.Value, archivePass);
            var currentHost = NewCurrentHost();

            var registry = BuildRegistry(
                store, vec, embedder, hybrid,
                fileIngester, compactionLog, sessionLifecycle, statusOptions,
                scopeDefault: ResolveScopeDefault(cfg),
                retrievalLog: retrievalLog,
                compactionLogWriter: compactionLog,
                syncBacklog: new Infrastructure.Sync.SyncBacklogReader(conn),
                pinnedMaxChars: ResolvePinnedMaxChars(cfg),
                hotMaxChars: cfg.Tiers.Hot.MaxContentChars,
                reindexProgress: reindexProgress,
                querySource: querySource,
                configSnapshot: configSnapshot,
                whatsNew: BuildWhatsNew(),
                archivePass: archivePass,
                currentHost: currentHost,
                storage: follower is null ? null : () => follower.Current,
                transcriptTasks: transcriptTasks,
                loader: loader,
                smokeTestFailures: BuildSmokeTestFailures(store, McpServer.ResolveServerVersion(), shared: false),
                gitSession: follower is null ? null : () => follower.Session,
                embeddingConfig: cfg.Embedding,
                syncReview: new SyncReviewSources(
                    follower is null ? () => null : () => follower.Review,
                    () => ReadInactiveReview(cfg, resolvedDbPath, ConfigFilePath()),
                    follower is null ? () => (storageMode, null) : () => (follower.StorageName, follower.Problem)));

            registry.Register(new UsageStatusHandler(usageQuery));

            // Phase 3 idea 2c — cache handlers are SQLite/cortex-only (the
            // cache table lives in the local DB), same pattern as usage_status.
            registry.Register(new CacheCheckHandler(toolCacheStore));
            registry.Register(new CacheStoreHandler(toolCacheStore));

            // Skill MCP handlers — sqlite mode: cache-backed, no cortex client.
            // Use NullSkillClient as the fallback so any cache miss returns null
            // / empty (instead of throwing) without a network roundtrip.
            registry.Register(new SkillSearchHandler(localSkillSearch, NullSkillClient.Instance));
            registry.Register(new SkillGetHandler(skillCache, NullSkillClient.Instance));
            registry.Register(new SkillListHandler(NullSkillClient.Instance));
            registry.Register(new SkillImportHostHandler(
                sqliteSkillService, () => Environment.CurrentDirectory));

            // The transcript archive tools (the sentinel and the pass are built before BuildRegistry, above), with the
            // one sync-on-read they share (built lazily: nothing is read until a transcript tool is called).
            var transcriptEmbedder = archivePassOptions?.Sync?.Embedder ?? embedder;
            var transcriptSync = BuildTranscriptSync(resolvedDbPath, archivePassOptions, currentHost);
            registry.Register(new TranscriptSearchHandler(
                transcriptSentinel.IsEnabled,
                new Infrastructure.Transcripts.TranscriptSearchService(
                    () => TranscriptSearchContextFor(cfg, resolvedDbPath, storageMode, transcriptEmbedder)),
                transcriptSync,
                () => TranscriptSyncEmbedPlanFor(cfg, storageMode, transcriptEmbedder, reindexProgress)));
            var transcriptReads = new Infrastructure.Transcripts.TranscriptReadService(
                () => TranscriptReadContextFor(resolvedDbPath));
            registry.Register(new TranscriptGetHandler(transcriptSentinel.IsEnabled, transcriptReads, transcriptSync));
            registry.Register(new TranscriptSessionsHandler(transcriptSentinel.IsEnabled, transcriptReads, transcriptSync));

            // The usage refresh (#198). Nothing is opened or read here: each pass opens its own connection, and only
            // Program.RunServeAsync starts the timer. Nothing is queued for Cortex in this mode, so the cortex fallback
            // gets no refresh: a stored event is never queued later, and its usage would never reach Cortex.
            const bool queueForCortex = false;
            var usageRefresh = ImportSwitch.ImportsOff || string.Equals(storageMode, "sqlite (cortex failed)", StringComparison.Ordinal)
                ? null
                : new Infrastructure.Usage.UsageRefreshScheduler(
                    host: currentHost.Get,
                    pass: ct => usageScans.RunIfFreeAsync(
                        token => Infrastructure.Usage.UsageRefreshPass.RunAsync(
                            resolvedDbPath, new Infrastructure.Usage.ClaudeCodeUsageImporter(), queueForCortex, Console.Error, token),
                        ct));

            return new ServerCompositionHandles(conn, registry, store, storageMode, reindexProgress: reindexProgress, reindexCts: reindexCts, archivePass: archivePass, transcriptTasks: transcriptTasks, gitSync: gitSync, gitSyncEmbedderFactory: gitSyncEmbedder, gitSyncSharedEmbedder: gitSyncShared, usageRefresh: usageRefresh, usageRefreshQueuesForCortex: queueForCortex, reindexTask: reindexTask, loader: loader);
        }
        catch
        {
            StopReindex(reindexCts, reindexTask);
            try { gitSync?.Dispose(); } catch { /* best-effort */ }
            try { conn.Dispose(); } catch { /* best-effort */ }
            throw;
        }
    }

    /// <summary>
    /// The per-call context of <c>transcript_search</c>: the <c>[transcripts]</c> settings read now (so a changed
    /// <c>db_path</c> applies without a restart), the archive's location beside the main database, the storage mode,
    /// the effective <c>[embedding]</c> config and the embedder (the composition's, or the test seam's
    /// <c>ArchivePassOptions.Sync.Embedder</c>). Nothing is opened here. Throws with
    /// the reason when the location cannot be resolved; the service answers that as an error.
    /// </summary>
    private static Infrastructure.Transcripts.TranscriptSearchContext TranscriptSearchContextFor(
        Core.Config.TotalRecallConfig cfg, string resolvedDbPath, string storageMode, IEmbedder embedder)
    {
        var settings = ConfigLoader.LoadTranscriptsSettings();
        var location = TranscriptLocationFor(settings, resolvedDbPath);
        return new Infrastructure.Transcripts.TranscriptSearchContext(location, settings, storageMode, cfg.Embedding, embedder);
    }

    /// <summary>
    /// The sync-on-read of the three transcript tools (spec 2026-11-24, section 3) for the sqlite and cortex
    /// compositions. Construction does no I/O: the context (the <c>[transcripts]</c> settings read per sync and the
    /// archive's location beside the main database) is evaluated by each sync, and the marker finder and the process
    /// ancestry are built by the first one. The <c>Sync</c> of <paramref name="options"/> is the test seam (null: the
    /// real ancestors, data directory and host adapters).
    /// </summary>
    private static Infrastructure.Transcripts.TranscriptSyncService BuildTranscriptSync(
        string resolvedDbPath, Infrastructure.Transcripts.ArchivePassOptions? options,
        Infrastructure.Transcripts.CurrentHost currentHost)
    {
        var sync = options?.Sync ?? new Infrastructure.Transcripts.TranscriptSyncOptions();
        return new(() =>
            {
                var settings = ConfigLoader.LoadTranscriptsSettings();
                return new Infrastructure.Transcripts.SyncContext(TranscriptLocationFor(settings, resolvedDbPath), settings);
            },
            sync with { Host = sync.Host ?? currentHost.Get });
    }

    /// <summary>
    /// The host the transcript tools see (spec 2026-11-27, call 7): <c>TOTAL_RECALL_HOST</c> until <c>session_start</c>
    /// records it. One per composition, shared by the <c>session_start</c> handler and the sync.
    /// </summary>
    private static Infrastructure.Transcripts.CurrentHost NewCurrentHost() =>
        new(() => Environment.GetEnvironmentVariable("TOTAL_RECALL_HOST"));

    /// <summary>
    /// The embed plan of a <c>transcript_search</c> sync, built per call: the search's embedder, the
    /// <c>[transcripts]</c> settings read now, the storage mode, the effective <c>[embedding]</c> config and the memory
    /// re-embed probe the pass uses (the sync's embed step takes the pass's gate).
    /// </summary>
    private static Infrastructure.Transcripts.SyncEmbedPlan TranscriptSyncEmbedPlanFor(
        Core.Config.TotalRecallConfig cfg, string storageMode, IEmbedder embedder, ReindexProgress? reindexProgress) =>
        new(embedder,
            ConfigLoader.LoadTranscriptsSettings(),
            storageMode,
            cfg.Embedding,
            () => reindexProgress is { State: ReindexProgress.Phase.Running });

    /// <summary>
    /// The per-call context of <c>transcript_get</c> and <c>transcript_sessions</c>: the archive's location only,
    /// resolved from the <c>[transcripts]</c> settings read now (no embedder, no other setting). Nothing is opened here.
    /// Throws with the reason when the location cannot be resolved; the service answers that as an error.
    /// </summary>
    private static Infrastructure.Transcripts.TranscriptReadContext TranscriptReadContextFor(string resolvedDbPath) =>
        new(TranscriptLocationFor(ConfigLoader.LoadTranscriptsSettings(), resolvedDbPath));

    /// <summary>
    /// The archive's location for <paramref name="settings"/> beside the main database at
    /// <paramref name="resolvedDbPath"/>; throws with the reason when it cannot be resolved.
    /// </summary>
    private static Infrastructure.Transcripts.TranscriptLocation TranscriptLocationFor(
        Infrastructure.Config.TranscriptsSettings settings, string resolvedDbPath) =>
        Infrastructure.Transcripts.TranscriptStore.ResolveLocation(settings, resolvedDbPath, out var error)
            ?? throw new InvalidOperationException(error ?? "transcripts.db_path cannot be resolved");

    /// <summary>
    /// The archive's <c>session_start</c> pass for the sqlite and cortex compositions. Construction does no I/O: the
    /// context (the <c>[transcripts]</c> settings read when the pass runs, the archive's location beside the main
    /// database, the storage mode, the effective <c>[embedding]</c> config, the embedder inspection, the memory
    /// re-embed state and <see cref="Infrastructure.Transcripts.TranscriptAdapters.All"/>) is built by the pass itself.
    /// <paramref name="isEnabled"/> is the sentinel check <c>Kick</c> makes. <paramref name="options"/> is a test seam.
    /// The rebuild decision reads the <c>on_model_change</c> policy, the main store's stamp (read-only, per pass: the
    /// memories are migrated when it equals the running embedder's fingerprint) and whether the <c>[embedding]</c>
    /// table on disk is still the one this server loaded.
    /// </summary>
    private static Infrastructure.Transcripts.ArchivePass BuildArchivePass(
        Core.Config.TotalRecallConfig cfg, string resolvedDbPath, string storageMode, ReindexProgress? reindexProgress,
        Func<bool> isEnabled, Infrastructure.Transcripts.ArchivePassOptions? options)
    {
        var inspect = options?.Inspect ?? ((c, threads) => EmbedderInspection.Inspect(c, threads));
        var onModelChange = ResolveOnModelChange(cfg);
        return new Infrastructure.Transcripts.ArchivePass(
            () =>
            {
                var settings = ConfigLoader.LoadTranscriptsSettings();
                var location = Infrastructure.Transcripts.TranscriptStore.ResolveLocation(settings, resolvedDbPath, out var error);
                if (location is null && settings.Enabled)
                    Console.Error.WriteLine($"[total-recall] transcripts pass: the archive cannot be located: {error}");
                return new Infrastructure.Transcripts.ArchivePassContext(
                    settings,
                    location,
                    storageMode,
                    cfg.Embedding,
                    inspect,
                    () => reindexProgress is { State: ReindexProgress.Phase.Running },
                    Infrastructure.Transcripts.TranscriptAdapters.All,
                    onModelChange,
                    c => EmbedderFingerprint.ReadStampReadOnly(resolvedDbPath) is { } stamp
                         && stamp == new EmbedderDescriptor(c.Provider, c.Model, c.Revision, c.Dimensions),
                    () => EmbeddingConfigIsCurrent(cfg));
            },
            isEnabled,
            options);
    }

    /// <summary>
    /// True when the <c>[embedding]</c> table of the configuration as it is on disk now equals the one
    /// <paramref name="loaded"/> carries (the server's, loaded at start); false when it changed or cannot be read. A
    /// server with a stale configuration never rebuilds the archive (sub-spec section 6): two servers configured
    /// differently cannot take turns deleting each other's vectors.
    /// </summary>
    internal static bool EmbeddingConfigIsCurrent(Core.Config.TotalRecallConfig loaded)
    {
        try
        {
            return new ConfigLoader().LoadEffectiveConfig().Embedding.Equals(loaded.Embedding);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The provider of <c>backgroundTasks.transcripts</c> for the sqlite and cortex compositions (sub-spec 2026-11-30,
    /// section 7). Construction does no I/O. Each read follows the <c>[transcripts]</c> settings on disk (and so
    /// <c>db_path</c>), inspects the server's <c>[embedding]</c> config without loading a model (or through the
    /// archive pass's <c>Inspect</c> seam when a test sets it, so the pass and the report read the same fingerprint),
    /// reads the memories' stamp from <paramref name="memoryStore"/> (the server's own local store) and asks whether
    /// the configuration on disk is still the one this server loaded, as the pass does.
    /// </summary>
    /// <summary>How long one read of the archive's re-embed state serves later <c>status</c> and <c>session_start</c> calls.</summary>
    private static readonly TimeSpan TranscriptTasksCache = TimeSpan.FromSeconds(3);

    private static Infrastructure.Transcripts.TranscriptTasks BuildTranscriptTasks(
        Core.Config.TotalRecallConfig cfg, string resolvedDbPath, string storageMode, IMetaStore memoryStore,
        Func<bool> isEnabled, Infrastructure.Transcripts.ArchivePassOptions? options)
    {
        Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult>? inspect =
            options?.Inspect is { } i ? c => i(c, null) : null;
        return new Infrastructure.Transcripts.TranscriptTasks(
            () => ConfigLoader.LoadTranscriptsSettings(),
            () => Infrastructure.Transcripts.TranscriptStore.ResolveLocation(
                ConfigLoader.LoadTranscriptsSettings(), resolvedDbPath, out _),
            storageMode,
            cfg.Embedding,
            () => EmbeddingConfigIsCurrent(cfg),
            () => EmbedderFingerprint.ReadStamp(memoryStore),
            isEnabled,
            inspect,
            cacheFor: TranscriptTasksCache);
    }

    /// <summary>What <c>status</c> reports as the location of a Postgres store.</summary>
    /// <remarks>Host, port and database only: the connection string holds the password, and the answer of
    /// <c>status</c> reaches the model and the web UI. A string that names no database gives <c>(default)</c>,
    /// because the server then uses the user name, which is left out too.</remarks>
    public static string PostgresLocation(string connectionString)
    {
        var parsed = new NpgsqlConnectionStringBuilder(connectionString);
        var database = string.IsNullOrEmpty(parsed.Database) ? "(default)" : parsed.Database;
        return parsed.Host + ":" + parsed.Port + "/" + database;
    }

    private static ServerCompositionHandles OpenPostgres(Core.Config.TotalRecallConfig cfg, string storageMode = "postgres", string querySource = "assistant", Func<LoaderWork, LoaderWork>? loaderWorkForTests = null)
    {
        if (!FSharpOption<Core.Config.StorageConfig>.get_IsSome(cfg.Storage)
            || !FSharpOption<string>.get_IsSome(cfg.Storage.Value.ConnectionString))
        {
            throw new InvalidOperationException(
                "Storage mode is \"postgres\" but no connection string is configured. " +
                "Set 'connection_string' in [storage], or set TOTAL_RECALL_PG_CONNECTION_STRING.");
        }

        var connStr = cfg.Storage.Value.ConnectionString.Value;
        // Before Npgsql sees it: its error message can repeat the string, password included.
        PostgresConnectionString.EnsureParses(connStr);
        var userId = ResolveUserId(cfg);
        var dims = cfg.Embedding.Dimensions;

        var dsBuilder = new NpgsqlDataSourceBuilder(connStr);
        dsBuilder.UseVector();
        var dataSource = dsBuilder.Build();
        try
        {
            PostgresMigrationRunner.RunMigrations(dataSource, dims);

            var store = new PostgresStore(dataSource, userId, cfg.Tiers.Hot.MaxEntries, ResolveScopeDefault(cfg));
            var vec = new PgvectorSearch(dataSource, userId);
            var fts = new PostgresFtsSearch(dataSource, userId);
            var embedder = EmbedderFactory.CreateFromConfig(cfg.Embedding);
            var onModelChange = ResolveOnModelChange(cfg);
            // postgres has no background-reindex path; Warned/Compatible both mean "proceed", Auto/Block throw.
            _ = EmbedderMigration.EnsureCompatiblePostgres(store, embedder, onModelChange, Console.Error);
            var hybrid = new HybridSearch(vec, fts, store);

            var compactionLog = new PostgresCompactionLog(dataSource);

            var index = new HierarchicalIndex(store, embedder, vec);
            var validator = new IngestValidator(embedder, vec, store);
            var fileIngester = new FileIngester(index, validator);

            // Over the shared data source, which is a thread-safe pool.
            var loader = NewLoader(ct => OpenPostgresLoaderWork(cfg, dataSource, userId, ct), loaderWorkForTests);

            var sessionLifecycle = new SessionLifecycle(loader, store, compactionLog,
                storageMode: storageMode,
                tokenBudget: cfg.Tiers.Hot.TokenBudget,
                maxEntries: cfg.Tiers.Hot.MaxEntries,
                embedder: embedder,
                autoDemoteMinInjections: cfg.Compaction.AutoDemoteMinInjections,
                taskWeight: cfg.Tiers.Hot.TaskWeight,
                binaryDir: AppContext.BaseDirectory, // reindex stays null — postgres has no local background reindex
                projectScoping: ResolveProjectScoping(cfg),
                vec: vec,
                promoteMinAccess: cfg.Compaction.PromoteMinAccess,
                promoteThreshold: cfg.Compaction.PromoteThreshold,
                compactionConfig: cfg.Compaction,
                coldSweep: BuildColdSweep(store, store, store, compactionLog.LogEvent, cfg, embedder, reindexProgress: null));

            var statusOptions = new StatusOptions(
                DbPath: PostgresLocation(connStr),
                EmbeddingModel: cfg.Embedding.Model,
                EmbeddingDimensions: dims,
                StorageMode: storageMode);

            var registry = BuildRegistry(
                store, vec, embedder, hybrid,
                fileIngester, compactionLog, sessionLifecycle, statusOptions,
                scopeDefault: ResolveScopeDefault(cfg),
                pinnedMaxChars: ResolvePinnedMaxChars(cfg),
                hotMaxChars: cfg.Tiers.Hot.MaxContentChars,
                querySource: querySource,
                whatsNew: BuildWhatsNew(),
                loader: loader,
                smokeTestFailures: BuildSmokeTestFailures(store, McpServer.ResolveServerVersion(), shared: true),
                embeddingConfig: cfg.Embedding,
                syncReview: new SyncReviewSources(
                    () => null, () => new Infrastructure.GitSync.ReviewListing([], null), () => (storageMode, null)));

            return new ServerCompositionHandles(dataSource, registry, store, storageMode, loader: loader);
        }
        catch
        {
            try { dataSource.Dispose(); } catch { }
            throw;
        }
    }

    private static ServerCompositionHandles OpenCortex(Core.Config.TotalRecallConfig cfg, string? dbPath, string storageMode = "cortex", string querySource = "assistant", Infrastructure.Transcripts.ArchivePassOptions? archivePassOptions = null, Func<LoaderWork, LoaderWork>? loaderWorkForTests = null)
    {
        // Cortex mode uses SQLite locally, plus a RoutingStore that enqueues
        // writes for eventual push to the remote Cortex backend.
        var resolvedDbPath = dbPath ?? ConfigLoader.GetDbPath();
        Directory.CreateDirectory(ConfigLoader.GetDataDir());
        var dbParent = Path.GetDirectoryName(resolvedDbPath);
        if (!string.IsNullOrEmpty(dbParent))
        {
            Directory.CreateDirectory(dbParent);
        }

        if (!FSharpOption<Core.Config.CortexConfig>.get_IsSome(cfg.Cortex))
        {
            throw new InvalidOperationException(
                "Storage mode is \"cortex\" but the [cortex] config section is missing or incomplete. " +
                "Provide both 'url' and 'pat' in [cortex], or set TOTAL_RECALL_CORTEX_URL and TOTAL_RECALL_CORTEX_PAT.");
        }

        var cortexUrl = cfg.Cortex.Value.Url;
        var cortexPat = cfg.Cortex.Value.Pat;

        return OpenCortexCore(cfg, resolvedDbPath, cortexUrl, cortexPat, storageMode, querySource, archivePassOptions, loaderWorkForTests);
    }

    /// <summary>
    /// Test-friendly entry point for cortex mode that takes explicit parameters
    /// instead of requiring config files.
    /// </summary>
    public static ServerCompositionHandles OpenCortexForTest(
        string sqliteDbPath, string cortexUrl, string cortexPat,
        Infrastructure.Transcripts.ArchivePassOptions? archivePassOptions = null,
        Func<LoaderWork, LoaderWork>? loaderWorkForTests = null)
    {
        var cfg = new ConfigLoader().LoadEffectiveConfig();
        return OpenCortexCore(cfg, sqliteDbPath, cortexUrl, cortexPat, "cortex", archivePassOptions: archivePassOptions, loaderWorkForTests: loaderWorkForTests);
    }

    private static ServerCompositionHandles OpenCortexCore(
        Core.Config.TotalRecallConfig cfg, string resolvedDbPath,
        string cortexUrl, string cortexPat, string storageMode = "cortex", string querySource = "assistant",
        Infrastructure.Transcripts.ArchivePassOptions? archivePassOptions = null,
        Func<LoaderWork, LoaderWork>? loaderWorkForTests = null)
    {
        var conn = SqliteConnection.Open(resolvedDbPath);
        System.Threading.CancellationTokenSource? reindexCts = null;
        System.Threading.Tasks.Task? reindexTask = null;
        try
        {
            MigrationRunner.RunMigrations(conn);

            // Phase 3 idea 2c — tool-result cache (SQLite-backed, local only).
            var toolCacheCfgCortex = FSharpOption<Core.Config.ToolCacheConfig>.get_IsSome(cfg.ToolCache)
                ? cfg.ToolCache.Value : null;
            var toolCacheStore = new ToolCacheStore(
                conn,
                maxEntries: toolCacheCfgCortex?.MaxEntries ?? 200,
                defaultTtlSeconds: toolCacheCfgCortex?.DefaultTtlSeconds ?? 600);

            var localStore = new SqliteStore(conn, ResolveScopeDefault(cfg));
            var vec = new VectorSearch(conn);
            var fts = new FtsSearch(conn);
            var embedder = EmbedderFactory.CreateFromConfig(cfg.Embedding);

            // Cortex auto-migrates its LOCAL vec0 index here, exactly like the
            // sqlite path (cortex stores locally in SQLite). The remote re-embeds
            // independently via content-only sync, so this only governs the local
            // index. Without this, a cortex DB was never fingerprint-stamped, so a
            // model swap left it unstamped-but-populated with stale local vectors.
            var onModelChange = ResolveOnModelChange(cfg);
            var decision = EmbedderMigration.EnsureCompatibleSqlite(localStore, embedder, onModelChange, Console.Error);
            // The memory re-embed's completion starts the archive's rebuild at once (a forced pass); the pass is built
            // below, so the kick is late bound through the box.
            var archivePassBox = new System.Runtime.CompilerServices.StrongBox<Infrastructure.Transcripts.ArchivePass?>();
            (var reindexProgress, reindexCts, reindexTask) = MaybeStartBackgroundReindex(
                decision, resolvedDbPath, cfg.Embedding,
                onCompleted: () => System.Threading.Volatile.Read(ref archivePassBox.Value)?.Kick(force: true));

            var hybrid = new HybridSearch(vec, fts, localStore, ResolveScopeDefault(cfg));

            var cortexClient = CortexClient.Create(cortexUrl, cortexPat);
            var syncQueue = new SyncQueue(conn);
            var routingStore = new RoutingStore(localStore, cortexClient, syncQueue);
            var skillCache = new SqliteSkillCache(conn);
            var localSkillSearch = new LocalSkillSearch(skillCache, embedder);
            // One gate for this service and the loader's, so the queue is never sent twice at a time.
            var flushGate = new System.Threading.SemaphoreSlim(1, 1);
            var syncService = new Infrastructure.Sync.SyncService(
                localStore, cortexClient, syncQueue, conn, skillCache, flushGate);

            var syncIntervalSeconds = FSharpOption<Core.Config.CortexConfig>.get_IsSome(cfg.Cortex)
                && FSharpOption<int>.get_IsSome(cfg.Cortex.Value.SyncIntervalSeconds)
                ? cfg.Cortex.Value.SyncIntervalSeconds.Value
                : 300;

            Infrastructure.Sync.PeriodicSync? periodicSync = syncIntervalSeconds > 0
                ? new Infrastructure.Sync.PeriodicSync(syncService, syncIntervalSeconds)
                : null;

            var compactionLog = new CompactionLog(conn);

            var index = new HierarchicalIndex(routingStore, embedder, vec);
            var validator = new IngestValidator(embedder, vec, routingStore);
            var fileIngester = new FileIngester(index, validator);

            // See OpenSqlite; here what the loader stores is also queued for Cortex and sent when it ends.
            var usageScans = new Infrastructure.Usage.UsageScanGate();
            var loader = NewLoader(
                ct => OpenLocalLoaderWork(cfg, resolvedDbPath, usageScans, reindexProgress, (cortexClient, flushGate), ct),
                loaderWorkForTests);

            // Plan 2: skill infrastructure — cortex-mode only. Scanner walks
            // local ~/.claude/skills and {project}/.claude/skills; when
            // auto-import is enabled the client POSTs bundles to the cortex
            // /api/me/skills/import endpoint; the import service orchestrates
            // both and is injected into SessionLifecycle so session_start
            // folds skill counts into importSummary.
            //
            // Auto-import defaults to DISABLED: without [skills] (or legacy
            // [skill]) auto_import = true, uploading every locally-scanned
            // skill duplicates whatever a host tool (e.g. a Cortex skill-sync
            // plugin) already synced down globally — this is opt-in, not the
            // safe default.
            var autoImportEnabled = false;
            var extraSkillDirs = Array.Empty<string>();
            if (FSharpOption<Core.Config.SkillConfig>.get_IsSome(cfg.Skill))
            {
                var skillCfg = cfg.Skill.Value;
                if (FSharpOption<string[]>.get_IsSome(skillCfg.ExtraDirs))
                {
                    extraSkillDirs = skillCfg.ExtraDirs.Value;
                }
                if (FSharpOption<bool>.get_IsSome(skillCfg.AutoImport))
                {
                    autoImportEnabled = skillCfg.AutoImport.Value;
                }
            }
            ISkillClient skillClient = autoImportEnabled
                ? CortexSkillClient.Create(cortexUrl, cortexPat)
                : NullSkillClient.Instance;
            var skillScanner = new ClaudeCodeSkillScanner();
            ICustomDirsSkillScanner? customDirsScanner = extraSkillDirs.Length > 0
                ? new CustomDirsSkillScanner(extraSkillDirs)
                : null;
            var skillImportService = new SkillImportService(
                skillScanner, skillClient,
                customDirsScanner: customDirsScanner,
                cache: skillCache,
                embedder: embedder);

            var usageQuery = new TotalRecall.Infrastructure.Usage.UsageQueryService(conn);

            // Phase 5: retrieval telemetry — log locally AND enqueue for
            // push in cortex mode so SyncService.FlushAsync picks it up.
            // Constructed before SessionLifecycle so the delegate can be passed in.
            var retrievalLog = new RetrievalEventLog(conn);

            // The session's config snapshot id, shared by SessionLifecycle
            // (pins it at session_start) and the handlers that log events.
            // Serializes the in-process config the server actually runs with.
            var configSnapshot = new Infrastructure.Eval.SessionConfigSnapshot(
                new Infrastructure.Eval.ConfigSnapshotStore(conn),
                ConfigJsonSerializer.Serialize(cfg));

            // The archive's marker file, read on every call: the tasks report, the pass and the tools all follow it.
            var transcriptSentinel = new Infrastructure.Transcripts.TranscriptSentinel(ConfigLoader.GetDataDir());

            // backgroundTasks.transcripts (see OpenSqlite); the memories' stamp lives in the local SQLite store.
            var transcriptTasks = BuildTranscriptTasks(cfg, resolvedDbPath, storageMode, localStore, transcriptSentinel.IsEnabled, archivePassOptions);

            var sessionLifecycle = new SessionLifecycle(
                loader, routingStore, compactionLog,
                storageMode: storageMode,
                skillImportService: skillImportService,
                tokenBudget: cfg.Tiers.Hot.TokenBudget,
                maxEntries: cfg.Tiers.Hot.MaxEntries,
                usageQuery: usageQuery,
                embedder: embedder,
                autoDemoteMinInjections: cfg.Compaction.AutoDemoteMinInjections,
                taskWeight: cfg.Tiers.Hot.TaskWeight,
                retrievalStatsSince: retrievalLog.GetStatsSince,
                lastRetrievalBefore: retrievalLog.GetLastEventTimestampBefore,
                cacheStats: toolCacheStore.GetSessionStats,
                reindexProgress: reindexProgress,
                binaryDir: AppContext.BaseDirectory,
                projectScoping: ResolveProjectScoping(cfg),
                hotMaxContentChars: cfg.Tiers.Hot.MaxContentChars,
                vec: vec,
                promoteMinAccess: cfg.Compaction.PromoteMinAccess,
                promoteThreshold: cfg.Compaction.PromoteThreshold,
                compactionConfig: cfg.Compaction,
                configSnapshot: configSnapshot,
                regressionCheck: BuildRegressionCheck(conn, retrievalLog, configSnapshot, cfg),
                coldSweep: BuildColdSweep(localStore, localStore, localStore, compactionLog.LogEvent, cfg, embedder, reindexProgress),
                transcriptTasks: transcriptTasks);

            var statusOptions = new StatusOptions(
                DbPath: resolvedDbPath,
                EmbeddingModel: cfg.Embedding.Model,
                EmbeddingDimensions: cfg.Embedding.Dimensions,
                StorageMode: storageMode);

            // Opt-in transcript archive (see OpenSqlite): the sentinel and the pass come before BuildRegistry.
            var archivePass = BuildArchivePass(cfg, resolvedDbPath, storageMode, reindexProgress, transcriptSentinel.IsEnabled, archivePassOptions);
            System.Threading.Volatile.Write(ref archivePassBox.Value, archivePass);
            var currentHost = NewCurrentHost();

            var registry = BuildRegistry(
                routingStore, vec, embedder, hybrid,
                fileIngester, compactionLog, sessionLifecycle, statusOptions,
                syncService: syncService, remoteBackend: cortexClient,
                periodicSync: periodicSync,
                scopeDefault: ResolveScopeDefault(cfg),
                retrievalLog: retrievalLog,
                syncQueue: syncQueue,
                compactionLogWriter: compactionLog,
                syncBacklog: new Infrastructure.Sync.SyncBacklogReader(conn),
                pinnedMaxChars: ResolvePinnedMaxChars(cfg),
                hotMaxChars: cfg.Tiers.Hot.MaxContentChars,
                reindexProgress: reindexProgress,
                querySource: querySource,
                configSnapshot: configSnapshot,
                whatsNew: BuildWhatsNew(),
                archivePass: archivePass,
                currentHost: currentHost,
                transcriptTasks: transcriptTasks,
                loader: loader,
                // The routing store has no _meta: the result lives in the local store.
                smokeTestFailures: BuildSmokeTestFailures(localStore, McpServer.ResolveServerVersion(), shared: false),
                embeddingConfig: cfg.Embedding,
                syncReview: new SyncReviewSources(
                    () => null,
                    () => ReadInactiveReview(cfg, resolvedDbPath, ConfigFilePath()),
                    () => (storageMode, null)));

            registry.Register(new UsageStatusHandler(usageQuery));

            // Phase 3 idea 2c — cache handlers are SQLite/cortex-only (the
            // cache table lives in the local DB), same pattern as usage_status.
            registry.Register(new CacheCheckHandler(toolCacheStore));
            registry.Register(new CacheStoreHandler(toolCacheStore));

            // Plan 2: skill_* MCP handlers — cortex-mode: cache-first, cortex fallback.
            registry.Register(new SkillSearchHandler(localSkillSearch, skillClient));
            registry.Register(new SkillGetHandler(skillCache, skillClient));
            registry.Register(new SkillListHandler(skillClient));
            registry.Register(new SkillDeleteHandler(skillClient));
            registry.Register(new SkillImportHostHandler(
                skillImportService, () => Environment.CurrentDirectory));

            // The transcript archive tools (the sentinel and the pass are built before BuildRegistry, above), with the
            // one sync-on-read they share (built lazily: nothing is read until a transcript tool is called).
            var transcriptEmbedder = archivePassOptions?.Sync?.Embedder ?? embedder;
            var transcriptSync = BuildTranscriptSync(resolvedDbPath, archivePassOptions, currentHost);
            registry.Register(new TranscriptSearchHandler(
                transcriptSentinel.IsEnabled,
                new Infrastructure.Transcripts.TranscriptSearchService(
                    () => TranscriptSearchContextFor(cfg, resolvedDbPath, storageMode, transcriptEmbedder)),
                transcriptSync,
                () => TranscriptSyncEmbedPlanFor(cfg, storageMode, transcriptEmbedder, reindexProgress)));
            var transcriptReads = new Infrastructure.Transcripts.TranscriptReadService(
                () => TranscriptReadContextFor(resolvedDbPath));
            registry.Register(new TranscriptGetHandler(transcriptSentinel.IsEnabled, transcriptReads, transcriptSync));
            registry.Register(new TranscriptSessionsHandler(transcriptSentinel.IsEnabled, transcriptReads, transcriptSync));

            // The usage refresh (see OpenSqlite); here each newly stored event is also queued for Cortex.
            const bool queueForCortex = true;
            var usageRefresh = ImportSwitch.ImportsOff
                ? null
                : new Infrastructure.Usage.UsageRefreshScheduler(
                    host: currentHost.Get,
                    pass: ct => usageScans.RunIfFreeAsync(
                        token => Infrastructure.Usage.UsageRefreshPass.RunAsync(
                            resolvedDbPath, new Infrastructure.Usage.ClaudeCodeUsageImporter(), queueForCortex, Console.Error, token),
                        ct));

            return new ServerCompositionHandles(conn, registry, routingStore, storageMode, periodicSync, reindexProgress, reindexCts, skillAutoImportEnabled: autoImportEnabled, archivePass: archivePass, transcriptTasks: transcriptTasks, usageRefresh: usageRefresh, usageRefreshQueuesForCortex: queueForCortex, reindexTask: reindexTask, loader: loader);
        }
        catch
        {
            StopReindex(reindexCts, reindexTask);
            try { conn.Dispose(); } catch { /* best-effort */ }
            throw;
        }
    }

    private static string ResolveUserId(Core.Config.TotalRecallConfig cfg)
    {
        if (FSharpOption<Core.Config.UserConfig>.get_IsSome(cfg.User)
            && FSharpOption<string>.get_IsSome(cfg.User.Value.UserId))
            return cfg.User.Value.UserId.Value;
        var envUserId = Environment.GetEnvironmentVariable("TOTAL_RECALL_USER_ID");
        return envUserId ?? "local";
    }

    private static BackgroundLoader NewLoader(
        Func<System.Threading.CancellationToken, LoaderWork> open, Func<LoaderWork, LoaderWork>? forTests,
        BackgroundLoaderOptions? options = null) =>
        new(forTests is null ? open : ct => forTests(open(ct)), options);

    /// <summary>
    /// The background loader's work in the sqlite, git and cortex modes, over a connection and an embedder of its own;
    /// both are closed when the run ends, or here when building the work fails. With <paramref name="cortex"/> what is
    /// stored is also queued, and sent when the run ends.
    /// </summary>
    internal static LoaderWork OpenLocalLoaderWork(
        Core.Config.TotalRecallConfig cfg, string resolvedDbPath, Infrastructure.Usage.UsageScanGate usageScans,
        ReindexProgress? reindexProgress, (IRemoteBackend Remote, System.Threading.SemaphoreSlim FlushGate)? cortex,
        System.Threading.CancellationToken ct)
    {
        var conn = SqliteConnection.Open(resolvedDbPath);
        CancellableEmbedder? embedder = null;
        void Close()
        {
            try { embedder?.Dispose(); }
            finally { conn.Dispose(); }
        }

        try
        {
            embedder = OpenLoaderEmbedder(cfg, ct);
            var store = new SqliteStore(conn, ResolveScopeDefault(cfg));
            var queue = cortex is null ? null : new SyncQueue(conn);
            var writer = new SqliteImportWriter(store, queue);
            var usageIndexer = new Infrastructure.Usage.UsageIndexer(
                ImportSwitch.Apply<Infrastructure.Usage.IUsageImporter>(
                    [new Infrastructure.Usage.ClaudeCodeUsageImporter(), new Infrastructure.Usage.CopilotCliUsageImporter()]),
                new UsageEventLog(conn), new UsageWatermarkStore(conn),
                rollup: new UsageDailyRollup(conn), syncQueue: queue);
            var selfTest = BuildSmokeTest(
                store, McpServer.ResolveServerVersion(), shared: false, embedder, reindexProgress);

            return new LoaderWork
            {
                Importers = HostImporters.Create(store, embedder, new VectorSearch(conn), new ImportLog(conn), writer),
                ScanUsage = token => usageScans.RunAsync(usageIndexer.RunAsync, token),
                AcquireDocsLock = () => DocsLock.TryAcquire(resolvedDbPath),
                UseDocsLock = held => writer.HoldsLock = held is null ? null : held.IsHeldIn,
                RunSelfTest = selfTest is null ? null : token => selfTest.RunIfNeeded(token),
                Flush = cortex is { } c
                    ? new SyncService(store, c.Remote, queue!, conn, flushGate: c.FlushGate).FlushAllAsync
                    : null,
                OnDispose = Close,
            };
        }
        catch
        {
            try { Close(); } catch { /* the first failure is the one to report */ }
            throw;
        }
    }

    /// <summary>
    /// The background loader's work in postgres mode. The data source is the server's and stays open; there is no usage
    /// tracking, no docs lock and no Cortex here.
    /// </summary>
    private static LoaderWork OpenPostgresLoaderWork(
        Core.Config.TotalRecallConfig cfg, NpgsqlDataSource dataSource, string userId, System.Threading.CancellationToken ct)
    {
        var embedder = OpenLoaderEmbedder(cfg, ct);
        try
        {
            var store = new PostgresStore(dataSource, userId, cfg.Tiers.Hot.MaxEntries, ResolveScopeDefault(cfg));
            var vec = new PgvectorSearch(dataSource, userId);
            var importLog = new PostgresImportLog(dataSource);
            var selfTest = BuildSmokeTest(store, McpServer.ResolveServerVersion(), shared: true, embedder);

            return new LoaderWork
            {
                Importers = HostImporters.Create(store, embedder, vec, importLog, new PlainImportWriter(store, vec, importLog)),
                RunSelfTest = selfTest is null ? null : token => selfTest.RunIfNeeded(token),
                OnDispose = embedder.Dispose,
            };
        }
        catch
        {
            try { embedder.Dispose(); } catch { /* the first failure is the one to report */ }
            throw;
        }
    }

    /// <summary>
    /// The loader's own embedder: few threads, so that the machine stays usable, and cancelled between two embeddings.
    /// The local model is loaded by the first embedding, so a run with nothing to embed loads none.
    /// </summary>
    private static CancellableEmbedder OpenLoaderEmbedder(
        Core.Config.TotalRecallConfig cfg, System.Threading.CancellationToken ct) =>
        new(EmbedderFactory.CreateFromConfig(cfg.Embedding, Infrastructure.Transcripts.ArchivePass.PassIntraOpThreads), ct);

    /// <summary>
    /// The effective default scope: <c>[scope] default</c> from the TOML config,
    /// else <see cref="ScopeDefault.Fallback"/>. Never null or blank.
    /// </summary>
    /// <summary>The warm-to-cold pass for a lifecycle. Cortex passes the local store, so nothing it writes is queued.</summary>
    private static Func<string, string, int> BuildColdSweep(
        Infrastructure.Storage.IStore store,
        Infrastructure.Storage.ITierMaintenance maintenance,
        Infrastructure.Storage.IMetaStore meta,
        Func<Infrastructure.Telemetry.CompactionLogEntry, string> log,
        Core.Config.TotalRecallConfig cfg,
        IEmbedder embedder,
        ReindexProgress? reindexProgress) =>
        new Infrastructure.Memory.WarmColdSweep(
            store, maintenance, meta, log, cfg.Compaction, cfg.Tiers.Warm.ColdDecayDays,
            repair: new Infrastructure.Memory.VectorRepair(maintenance, meta, embedder),
            // Idle covers the window before a started re-embed reports Running, as for the smoke test.
            reembedUnfinished: () => reindexProgress
                is { State: ReindexProgress.Phase.Idle or ReindexProgress.Phase.Running }).Run;

    private static string ResolveScopeDefault(Core.Config.TotalRecallConfig cfg) =>
        ScopeDefault.Resolve(ScopeDefault.FromConfig(cfg));

    /// <summary>
    /// Resolves the effective pinned content character limit from
    /// <c>[tiers.pinned] max_content_chars</c>. Falls back to
    /// <see cref="PinnedTierLimits.DefaultMaxContentChars"/> (500) when the
    /// section is absent, matching the <c>Pinned: option</c> design in Config.fs.
    /// </summary>
    private static int ResolvePinnedMaxChars(Core.Config.TotalRecallConfig cfg) =>
        FSharpOption<Core.Config.PinnedTierConfig>.get_IsSome(cfg.Tiers.Pinned)
            ? cfg.Tiers.Pinned.Value.MaxContentChars
            : PinnedTierLimits.DefaultMaxContentChars;

    /// <summary>
    /// Resolves the effective project-scoping flag from
    /// <c>[tiers.pinned] project_scoping</c>. Defaults to <c>true</c> when the
    /// section is absent, matching the <c>Pinned: option</c> design in Config.fs.
    /// </summary>
    private static bool ResolveProjectScoping(Core.Config.TotalRecallConfig cfg) =>
        FSharpOption<Core.Config.PinnedTierConfig>.get_IsSome(cfg.Tiers.Pinned)
            ? cfg.Tiers.Pinned.Value.ProjectScoping
            : true;
}
