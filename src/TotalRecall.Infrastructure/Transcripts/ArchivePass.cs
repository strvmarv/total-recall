using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>The trigger <c>session_start</c> calls (implemented by <see cref="ArchivePass"/>); returns at once.</summary>
public interface IArchivePass
{
    void Kick();
}

/// <summary>
/// Overrides of the pass's limits and of the embedder inspection (tests). Null means the default:
/// <see cref="ArchivePass.DefaultIngestBudget"/>, <see cref="ArchivePass.DefaultEmbedBudget"/>,
/// <see cref="ArchivePass.DefaultMinInterval"/>, the context's own <c>Inspect</c> and
/// <see cref="ArchivePass.RetentionBudget"/>. <c>Sync</c> is not used by the pass: it carries the sync-on-read's
/// options (<see cref="TranscriptSyncService"/>) to the composition, its test seam.
/// </summary>
public sealed record ArchivePassOptions(
    TimeSpan? IngestBudget = null,
    EmbedBudget? EmbedBudget = null,
    TimeSpan? MinInterval = null,
    Func<Core.Config.EmbeddingConfig, int?, EmbedderInspectionResult>? Inspect = null,
    TranscriptSyncOptions? Sync = null,
    TimeSpan? RetentionBudget = null);

/// <summary>
/// What one pass reads, built when the pass runs (never in <see cref="ArchivePass.Kick"/>): the <c>[transcripts]</c>
/// settings, the archive's location (null when it cannot be resolved), the storage mode, the effective
/// <c>[embedding]</c> config, how to build and inspect an embedder (with an intra-op thread count), whether the memory
/// store's re-embed is running, and the adapters to ingest. The trailing members feed the rebuild decision after an
/// embedder change (<see cref="EmbedderMigration.DecideArchive"/>): the <c>on_model_change</c> policy, whether the
/// memories carry the running embedder's stamp, and whether the configuration on disk is still the one the server
/// loaded. A null delegate reads as false, so a context built without them never rebuilds.
/// </summary>
public sealed record ArchivePassContext(
    TranscriptsSettings Settings,
    TranscriptLocation? Location,
    string StorageMode,
    Core.Config.EmbeddingConfig Embedding,
    Func<Core.Config.EmbeddingConfig, int?, EmbedderInspectionResult> Inspect,
    Func<bool> MemoryReindexRunning,
    Func<IReadOnlyList<ITranscriptAdapter>> Adapters,
    OnModelChange OnModelChange = OnModelChange.Auto,
    Func<ArchiveFingerprint, bool>? MemoriesMigrated = null,
    Func<bool>? ConfigCurrent = null);

/// <summary>
/// What the last pass did. <paramref name="At"/> is when it started; <paramref name="Outcome"/> is one of
/// <see cref="ArchivePass.OutcomeDone"/>, <see cref="ArchivePass.OutcomeOff"/>, <see cref="ArchivePass.OutcomePostgres"/>,
/// <see cref="ArchivePass.OutcomeAbsent"/>, <see cref="ArchivePass.OutcomeUnavailable"/>,
/// <see cref="ArchivePass.OutcomeCancelled"/> or <see cref="ArchivePass.OutcomeFailed"/>;
/// <paramref name="SessionsIngested"/> counts new and updated sessions; <paramref name="Embed"/> is null when the
/// embed step was not reached.
/// </summary>
public sealed record ArchivePassResult(DateTimeOffset At, string Outcome, int SessionsIngested, EmbedRun? Embed)
{
    /// <summary>What the retention prune of the pass did; null when retention is off, the step was not reached or the prune threw.</summary>
    public PruneResult? LastPrune { get; init; }
}

/// <summary>
/// The <c>session_start</c> trigger of the archive (search the archive, spec section 4). <see cref="Kick"/> returns at
/// once: it does nothing when the archive is off (one <c>File.Exists</c> through <c>isEnabled</c>), when a pass runs in
/// this process or when the last one started less than the minimum interval ago; otherwise it starts the pass with
/// <see cref="Task.Run(Func{Task})"/>. The pass re-checks the settings and the storage mode, opens the archive without
/// creating it, prunes the sessions older than the retention floor when <c>retention_days</c> is set (under
/// <see cref="RetentionBudget"/>; a failure is logged and never fails the pass), ingests each adapter's sessions
/// (skipping files last modified before that floor) under one time budget for the whole pass (re-checking
/// <c>isEnabled</c> before each adapter and again before the embed step, and stopping with <see cref="OutcomeOff"/>
/// once the archive was turned off), then evaluates the
/// <see cref="EmbedGate"/> (rules 1 and 2 from config, before any embedder is built) and runs the
/// <see cref="TranscriptEmbedWorker"/> under the embed budget on a dedicated background thread at below-normal priority
/// with its own embedder (2 intra-op threads), disposed when the step ends. When the gate says the archive's vectors
/// were made by another embedder, the pass asks <see cref="EmbedderMigration.DecideArchive"/> and, on
/// <see cref="ArchiveRebuild.Rebuild"/>, resets the vectors (<see cref="ITranscriptStore.ResetVectorsForRebuild"/>) and
/// embeds under the same budget. <see cref="Kick(bool)"/> with <c>force</c> (the memory re-embed's completion) skips the
/// minimum interval and, while a pass runs, has exactly one more pass run right after it. Each step logs its failures
/// through <see cref="ExceptionLogger"/> (stderr, never stdout) and nothing it does can fail the caller.
/// </summary>
public sealed class ArchivePass : IArchivePass, IDisposable
{
    public static readonly TimeSpan DefaultIngestBudget = TimeSpan.FromSeconds(15);
    public static readonly EmbedBudget DefaultEmbedBudget = new(TimeSpan.FromSeconds(30), 256);
    public static readonly TimeSpan DefaultMinInterval = TimeSpan.FromMinutes(10);

    /// <summary>The time the retention prune may take per pass (the batch in progress finishes; the rest waits for the next pass).</summary>
    public static readonly TimeSpan RetentionBudget = TimeSpan.FromSeconds(3);

    /// <summary>The intra-op threads of the pass's own local embedder.</summary>
    public const int PassIntraOpThreads = 2;

    public const string OutcomeDone = "done";
    public const string OutcomeOff = "off";
    public const string OutcomePostgres = "postgres";
    public const string OutcomeAbsent = "absent";
    public const string OutcomeUnavailable = "unavailable";
    public const string OutcomeCancelled = "cancelled";
    public const string OutcomeFailed = "failed";

    private const string LogPrefix = "[total-recall] transcripts pass";

    private readonly Func<ArchivePassContext?> _context;
    private readonly Func<bool> _isEnabled;
    private readonly TimeSpan _ingestBudget;
    private readonly EmbedBudget _embedBudget;
    private readonly TimeSpan _minInterval;
    private readonly TimeSpan _retentionBudget;
    private readonly Func<Core.Config.EmbeddingConfig, int?, EmbedderInspectionResult>? _inspect;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private int _running;
    private bool _rerunRequested; // read and written only under _gate, together with _running
    private int _disposed;
    private DateTimeOffset? _lastStart;
    private Task? _current;
    private ArchivePassResult? _last;

    /// <param name="context">Builds the pass's context; evaluated by the pass, never by <see cref="Kick"/>.</param>
    /// <param name="isEnabled">The cheap gate <see cref="Kick"/> checks (the sentinel's <c>File.Exists</c>).</param>
    /// <param name="options">Limits and the inspection override; null for the defaults.</param>
    /// <param name="time">The clock of the interval, the result's time and the embed worker.</param>
    public ArchivePass(
        Func<ArchivePassContext?> context,
        Func<bool> isEnabled,
        ArchivePassOptions? options = null,
        TimeProvider? time = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _isEnabled = isEnabled ?? throw new ArgumentNullException(nameof(isEnabled));
        _ingestBudget = options?.IngestBudget ?? DefaultIngestBudget;
        _embedBudget = options?.EmbedBudget ?? DefaultEmbedBudget;
        _minInterval = options?.MinInterval ?? DefaultMinInterval;
        _retentionBudget = options?.RetentionBudget ?? RetentionBudget;
        _inspect = options?.Inspect;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The result of the last finished pass; null before one finished.</summary>
    public ArchivePassResult? Last => Volatile.Read(ref _last);

    /// <summary>A test seam run at the end of every pass, before it decides under the lock whether another one follows.</summary>
    internal Action? BeforePassEndForTests { get; set; }

    /// <summary>Starts a pass when one is due; returns at once and never throws.</summary>
    public void Kick() => Kick(force: false);

    /// <summary>
    /// Starts a pass; returns at once and never throws. Without <paramref name="force"/>: only when no pass runs and the
    /// last one started at least the minimum interval ago. With it (the memory re-embed finished): the minimum interval
    /// is skipped, and while a pass runs one more pass is requested to run right after it (at most one, however many
    /// forced kicks arrive). Either way nothing starts when the archive is off or the pass is disposed.
    /// </summary>
    public void Kick(bool force)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var now = _time.GetUtcNow();
            if (!force && (Volatile.Read(ref _running) != 0 || TooSoon(now)))
                return;

            if (!_isEnabled())
                return;

            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                if (Volatile.Read(ref _running) != 0)
                {
                    // the running pass reads the flag under this lock before it clears _running: never lost
                    if (force)
                        _rerunRequested = true;
                    return;
                }
                if (!force && TooSoonLocked(now))
                    return;

                StartLocked(now);
            }
        }
        catch (Exception ex)
        {
            Log("starting a pass", ex);
        }
    }

    /// <summary>Starts a pass; the caller holds <see cref="_gate"/> and found no pass running.</summary>
    private void StartLocked(DateTimeOffset now)
    {
        var ct = _cts.Token;
        // The pass cannot end before this lock is released (its end takes the lock), so the order is safe.
        _current = Task.Run(() => RunAsync(now, ct));
        _lastStart = now;
        Volatile.Write(ref _running, 1);
    }

    /// <summary>Completes when no pass is running, including a pass a forced kick queued behind the one running (never faults).</summary>
    public async Task WaitIdleAsync()
    {
        while (true)
        {
            Task? current;
            lock (_gate)
                current = _current;
            if (current is null)
                return;

            await current.ConfigureAwait(false);

            lock (_gate)
            {
                if (ReferenceEquals(_current, current))
                    return;
            }
        }
    }

    /// <summary>Cancels a running pass (it stops between sessions or batches) and starts none again.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Task? running;
        lock (_gate)
        {
            try { _cts.Cancel(); } catch (Exception) { /* best-effort */ }
            running = _current;
        }

        // The running pass still holds the token: the source is disposed after it ends.
        if (running is null || running.IsCompleted)
            _cts.Dispose();
        else
            running.ContinueWith(_ => _cts.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private bool TooSoon(DateTimeOffset now)
    {
        lock (_gate)
            return TooSoonLocked(now);
    }

    /// <summary>
    /// Within the minimum interval of the last start. A clock that moved backwards (<c>now</c> before the last start)
    /// counts as due, so setting the clock back cannot block passes until it catches up again.
    /// </summary>
    private bool TooSoonLocked(DateTimeOffset now) =>
        _lastStart is { } last && now - last >= TimeSpan.Zero && now - last < _minInterval;

    // ------------------------------------------------------------------
    // The pass
    // ------------------------------------------------------------------

    private async Task RunAsync(DateTimeOffset at, CancellationToken ct)
    {
        var result = new ArchivePassResult(at, OutcomeFailed, 0, null);
        try
        {
            result = await PassAsync(at, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log("the pass", ex);
        }
        finally
        {
            Volatile.Write(ref _last, result);
            EndPass(ct);
        }
    }

    /// <summary>
    /// The end of a pass: under <see cref="_gate"/>, either starts the pass a forced kick requested meanwhile (keeping
    /// <see cref="_running"/> set) or clears <see cref="_running"/>. Never throws.
    /// </summary>
    private void EndPass(CancellationToken ct)
    {
        try { BeforePassEndForTests?.Invoke(); }
        catch (Exception ex) { Log("the end-of-pass test seam", ex); }

        lock (_gate)
        {
            var rerun = _rerunRequested;
            _rerunRequested = false;
            if (rerun && Volatile.Read(ref _disposed) == 0 && !ct.IsCancellationRequested && StillEnabled())
            {
                try
                {
                    var now = _time.GetUtcNow();
                    _current = Task.Run(() => RunAsync(now, ct));
                    _lastStart = now;
                    return; // _running stays set: the follow-on pass owns it
                }
                catch (Exception ex)
                {
                    Log("starting the requested pass", ex);
                }
            }

            Volatile.Write(ref _running, 0);
        }
    }

    private async Task<ArchivePassResult> PassAsync(DateTimeOffset at, CancellationToken ct)
    {
        // Step 1: the settings, the storage mode and the archive, re-checked as `transcripts backfill` does.
        ArchivePassContext? context;
        try
        {
            context = _context();
        }
        catch (Exception ex)
        {
            Log("reading the settings", ex);
            return new ArchivePassResult(at, OutcomeUnavailable, 0, null);
        }

        if (context is null)
            return new ArchivePassResult(at, OutcomeUnavailable, 0, null);
        if (!context.Settings.Enabled)
            return new ArchivePassResult(at, OutcomeOff, 0, null);
        if (IsPostgres(context.StorageMode))
            return new ArchivePassResult(at, OutcomePostgres, 0, null);
        if (context.Location is null)
            return new ArchivePassResult(at, OutcomeUnavailable, 0, null);
        if (ct.IsCancellationRequested)
            return new ArchivePassResult(at, OutcomeCancelled, 0, null);

        // Open logs its own failures; a refused or absent archive ends the pass without a word.
        var open = TranscriptStore.Open(context.Location, create: false, migrate: true);
        if (open.Status == TranscriptOpenStatus.Absent)
        {
            open.Store?.Dispose();
            return new ArchivePassResult(at, OutcomeAbsent, 0, null);
        }
        if (open.Status != TranscriptOpenStatus.Opened || open.Store is null)
        {
            open.Store?.Dispose();
            return new ArchivePassResult(at, OutcomeUnavailable, 0, null);
        }

        using var store = open.Store;

        // Step 2: retention, before ingestion (sub-spec section 3): prune what is older than the floor, under a budget.
        var floor = TranscriptRetention.Floor(at, context.Settings.RetentionDays);
        var prune = floor is { } f && !ct.IsCancellationRequested ? Prune(store, f) : null;

        // Step 3: ingest.
        var (ingested, turnedOff) = Ingest(context, store, ct, floor);
        if (ct.IsCancellationRequested)
            return new ArchivePassResult(at, OutcomeCancelled, ingested, null) { LastPrune = prune };
        // `transcripts disable` while the pass runs: it stops at its next step, here before the embed step.
        if (turnedOff || !StillEnabled())
            return new ArchivePassResult(at, OutcomeOff, ingested, null) { LastPrune = prune };

        // Step 4: embed.
        EmbedRun? embed = null;
        try
        {
            embed = await EmbedAsync(context, store, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log("embedding", ex);
        }

        return new ArchivePassResult(at, ct.IsCancellationRequested ? OutcomeCancelled : OutcomeDone, ingested, embed)
        {
            LastPrune = prune,
        };
    }

    /// <summary>
    /// The retention prune: <see cref="ITranscriptStore.PruneOlderThan"/> with the floor and the retention budget.
    /// Never throws (a failure is logged and gives null); a WAL that could not be truncated is logged, not thrown;
    /// nothing is logged when nothing was pruned.
    /// </summary>
    private PruneResult? Prune(ITranscriptStore store, DateTimeOffset floor)
    {
        try
        {
            var result = store.PruneOlderThan(floor, _retentionBudget, _time);
            if (!result.WalTruncated)
                LogLine($"pruning for retention: removed {result.Sessions} sessions, but the write-ahead log could not be truncated: {result.Warning}");
            return result;
        }
        catch (Exception ex)
        {
            Log("pruning for retention", ex);
            return null;
        }
    }

    /// <summary>
    /// Each adapter's sessions under one token that cancels after the ingest budget; returns new plus updated, and
    /// whether the archive was turned off (<c>isEnabled</c> is re-checked before each adapter).
    /// </summary>
    private (int Sessions, bool TurnedOff) Ingest(
        ArchivePassContext context, ITranscriptStore store, CancellationToken ct, DateTimeOffset? retentionFloor)
    {
        IReadOnlyList<ITranscriptAdapter> adapters;
        try
        {
            adapters = context.Adapters();
        }
        catch (Exception ex)
        {
            Log("listing the adapters", ex);
            return (0, false);
        }

        // The budget runs on the pass's clock, so a test clock (and only it) decides when it is spent.
        using var timeout = new CancellationTokenSource(_ingestBudget, _time);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        // [transcripts] automated = "skip" (the default): automated sessions with no stored row are left out.
        var skipAutomated = context.Settings.Automated == "skip";
        var sessions = 0;
        foreach (var adapter in adapters)
        {
            if (budget.IsCancellationRequested)
                break;
            if (!StillEnabled())
                return (sessions, true);

            var host = "unknown host";
            try
            {
                host = adapter.Host;
                // Run checks Detect() first and reads nothing more when the host's directory is missing.
                var summary = new TranscriptBackfill(store, adapter, retentionFloor: retentionFloor,
                    skipAutomated: skipAutomated).Run(budget.Token);
                sessions += summary.New + summary.Updated;
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log("ingesting " + host, ex); // a failing adapter never blocks the next one
            }
        }

        return (sessions, false);
    }

    /// <summary>
    /// The <c>isEnabled</c> gate again, inside the pass (the marker file, one <c>File.Exists</c>): false once
    /// <c>transcripts disable</c> removed it. A throw counts as off and is logged.
    /// </summary>
    private bool StillEnabled()
    {
        try
        {
            return _isEnabled();
        }
        catch (Exception ex)
        {
            Log("re-checking whether the archive is on", ex);
            return false;
        }
    }

    /// <summary>
    /// Rules 1 and 2 from config first, so a remote provider without the opt-in is never built; then the rest on a
    /// dedicated background thread at below-normal priority.
    /// </summary>
    private async Task<EmbedRun?> EmbedAsync(ArchivePassContext context, ITranscriptStore store, CancellationToken ct)
    {
        var provider = ProviderOf(context.Embedding);
        var allowRemote = context.Settings.AllowRemoteEmbedding;

        var preliminary = EmbedGate.Evaluate(new EmbedGateInput(
            ArchiveActive: true, Postgres: false, Provider: provider, AllowRemoteEmbedding: allowRemote,
            Dimensions: null, Fingerprint: null, Stored: null, Current: null,
            Readiness: new EmbedderReadiness(true, null), MemoryReindexRunning: false, ServerPass: true));
        if (!preliminary.CanEmbed)
            return new EmbedRun(0, Waiting(store), 0, preliminary, EmbedStopReason.Gate);

        var done = new TaskCompletionSource<EmbedRun?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.TrySetResult(EmbedHere(context, store, provider, allowRemote, ct));
            }
            catch (Exception ex)
            {
                Log("embedding", ex);
                done.TrySetResult(null);
            }
        })
        {
            IsBackground = true, // never keeps the process alive after the host closes it
            Name = "total-recall archive embed",
        };
        try { thread.Priority = ThreadPriority.BelowNormal; }
        catch (Exception ex) { Log("lowering the embed thread's priority", ex); }
        thread.Start();

        return await done.Task.ConfigureAwait(false);
    }

    private EmbedRun EmbedHere(
        ArchivePassContext context, ITranscriptStore store, string provider, bool allowRemote, CancellationToken ct)
    {
        EmbedderInspectionResult? inspected = null;
        try
        {
            var inspect = _inspect ?? context.Inspect;
            try
            {
                inspected = inspect(context.Embedding, PassIntraOpThreads);
            }
            catch (Exception ex)
            {
                Log("building the embedder", ex);
                inspected = new EmbedderInspectionResult(null, null, new EmbedderReadiness(false, ex.Message), ex.Message);
            }

            inspected ??= new EmbedderInspectionResult(null, null, new EmbedderReadiness(false, "no embedder"), "no embedder");
            var current = inspected.Current;

            FingerprintState? state = null;
            ArchiveFingerprint? stored = null;
            if (current is not null)
            {
                try
                {
                    state = store.CheckFingerprint(current);
                    if (state == FingerprintState.Mismatch)
                        stored = store.ReadEmbedFingerprint();
                }
                catch (Exception ex)
                {
                    Log("reading the fingerprint", ex);
                    return new EmbedRun(0, Waiting(store), 0, EmbedGate.Failed(ex.Message), EmbedStopReason.Failed);
                }
            }

            var reindex = false;
            try
            {
                reindex = context.MemoryReindexRunning();
            }
            catch (Exception ex)
            {
                Log("reading the memory re-embed state", ex);
            }

            EmbedGateResult Evaluate(FingerprintState? fingerprint, ArchiveFingerprint? storedFingerprint) =>
                EmbedGate.Evaluate(new EmbedGateInput(
                    ArchiveActive: true,
                    Postgres: false,
                    Provider: provider,
                    AllowRemoteEmbedding: allowRemote,
                    Dimensions: current?.Dimensions,
                    Fingerprint: fingerprint,
                    Stored: storedFingerprint,
                    Current: current,
                    Readiness: inspected.Readiness,
                    MemoryReindexRunning: reindex,
                    ServerPass: true));

            var gate = Evaluate(state, stored);

            // Rules 1 to 3 held and the vectors are another embedder's: the rebuild decision (sub-spec section 6).
            if (gate.State == EmbedState.FingerprintMismatch && current is not null
                && TryRebuild(context, store, current, inspected))
            {
                try
                {
                    state = store.CheckFingerprint(current); // Match now: the markers name the running embedder
                    stored = state == FingerprintState.Mismatch ? store.ReadEmbedFingerprint() : null;
                }
                catch (Exception ex)
                {
                    Log("reading the fingerprint after the reset", ex);
                    return new EmbedRun(0, Waiting(store), 0, EmbedGate.Failed(ex.Message), EmbedStopReason.Failed);
                }
                gate = Evaluate(state, stored);
            }

            if (!gate.CanEmbed)
                return new EmbedRun(0, Waiting(store), 0, gate, EmbedStopReason.Gate);
            if (inspected.Embedder is null || current is null)
                return new EmbedRun(0, Waiting(store), 0, EmbedGate.NotReady("no embedder"), EmbedStopReason.Gate);

            var worker = new TranscriptEmbedWorker(
                store, inspected.Embedder, _time,
                releaseFailed: LeaseReleaseRetry.InBackground(context.Location!, _time));
            return worker.Run(gate, current, _embedBudget, ct);
        }
        finally
        {
            try { (inspected?.Embedder as IDisposable)?.Dispose(); }
            catch (Exception ex) { Log("disposing the embedder", ex); }
        }
    }

    /// <summary>
    /// The rebuild decision for a mismatched archive: <see cref="EmbedderMigration.DecideArchive"/> with the context's
    /// policy, the inspected model's readiness, the configuration check and the memories' stamp (each delegate in
    /// try/catch; a throw or a null delegate counts as false). On <see cref="ArchiveRebuild.Rebuild"/> it resets the
    /// vectors; true when the reset happened now or earlier (a resume), so the caller re-evaluates the gate. Never
    /// throws; any other outcome leaves the archive as it is (words only for this pass).
    /// </summary>
    private bool TryRebuild(
        ArchivePassContext context, ITranscriptStore store, ArchiveFingerprint current, EmbedderInspectionResult inspected)
    {
        var modelReady = inspected.Readiness.Ready && inspected.Embedder is not null;
        var configCurrent = Ask("checking whether the configuration is current", () => context.ConfigCurrent?.Invoke() ?? false);
        var memoriesMigrated = Ask("reading the memories' embedder stamp", () => context.MemoriesMigrated?.Invoke(current) ?? false);

        var decision = EmbedderMigration.DecideArchive(
            FingerprintState.Mismatch, context.OnModelChange, modelReady, configCurrent, memoriesMigrated);
        if (decision != ArchiveRebuild.Rebuild)
            return false;

        try
        {
            var reset = store.ResetVectorsForRebuild(
                current, Environment.MachineName, _time.GetUtcNow(), TranscriptEmbedWorker.ProcessIsAlive);
            if (reset == RebuildResetKind.Reset)
                LogLine($"the embedding model changed: rebuilding the archive's vectors for {current.Provider} {current.Model}");
            return reset is RebuildResetKind.Reset or RebuildResetKind.Resumed;
        }
        catch (Exception ex)
        {
            Log("resetting the vectors for the rebuild", ex);
            return false;
        }
    }

    private static bool Ask(string what, Func<bool> question)
    {
        try
        {
            return question();
        }
        catch (Exception ex)
        {
            Log(what, ex);
            return false;
        }
    }

    private static int Waiting(ITranscriptStore store)
    {
        try
        {
            return (int)Math.Min(int.MaxValue, store.CountEmbedding().Waiting);
        }
        catch (Exception ex)
        {
            Log("counting the waiting chunks", ex);
            return 0;
        }
    }

    private static string ProviderOf(Core.Config.EmbeddingConfig cfg) =>
        FSharpOption<string>.get_IsSome(cfg.Provider) ? cfg.Provider.Value : "local";

    /// <summary>
    /// The pass refuses only the exact storage label <c>postgres</c> (any case). A fallback label such as
    /// <c>sqlite (postgres failed)</c> is not refused here; such a boot relies on the boot-time sentinel mirror
    /// (<c>Program</c> calls <see cref="TranscriptSentinel.Mirror"/> with the configured mode, by
    /// <see cref="TranscriptSentinel.EffectiveStorageMode"/>), which removes the <c>live/enabled</c> marker when Postgres
    /// is configured, so <see cref="Kick"/>'s <c>isEnabled</c> check stops the pass first.
    /// </summary>
    private static bool IsPostgres(string? storageMode) =>
        string.Equals(storageMode, "postgres", StringComparison.OrdinalIgnoreCase);

    private static void Log(string what, Exception ex)
    {
        try { ExceptionLogger.LogChain(LogPrefix + ": " + what, ex); }
        catch { /* logging must not throw */ }
    }

    private static void LogLine(string text)
    {
        try { Console.Error.WriteLine(LogPrefix + ": " + text); }
        catch { /* logging must not throw */ }
    }
}
