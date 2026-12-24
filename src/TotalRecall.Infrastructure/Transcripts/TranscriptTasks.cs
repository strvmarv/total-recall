using System;
using System.Threading;
using Microsoft.FSharp.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;

namespace TotalRecall.Infrastructure.Transcripts;

/// <summary>
/// The archive's re-embed after an embedder change as <c>backgroundTasks.transcripts</c> reports it (sub-spec section 7):
/// <paramref name="State"/> is <see cref="Waiting"/> or <see cref="Reembedding"/>; <paramref name="Done"/> counts the
/// chunks embedded or given up, so <c>Done &lt;= Total</c>.
/// </summary>
public sealed record TranscriptTaskState(string State, long Done, long Total)
{
    /// <summary>The memories are not yet re-embedded for the running embedder; the archive waits for them.</summary>
    public const string Waiting = "waiting";

    /// <summary>The archive's vectors are being made again by the running embedder.</summary>
    public const string Reembedding = "reembedding";
}

/// <summary>Reads the archive's re-embed state for <c>session_start</c> and <c>status</c>; null when there is nothing to report.</summary>
public interface ITranscriptTasks
{
    /// <summary>Never throws; null when nothing re-embeds or the state cannot be read.</summary>
    TranscriptTaskState? Read();
}

/// <summary>
/// What <see cref="TranscriptTasks.Compute"/> reads besides the archive: the <c>[transcripts]</c> settings, the storage
/// mode, the effective embedding provider, the running embedder's fingerprint (null when it could not be inspected),
/// whether its model is ready, the <c>on_model_change</c> policy, whether the configuration is still the one the server
/// loaded, and whether the memories carry a given fingerprint's stamp.
/// </summary>
public sealed record TranscriptTaskInputs(
    TranscriptsSettings Settings,
    string StorageMode,
    string Provider,
    ArchiveFingerprint? Current,
    bool ModelReady,
    OnModelChange Mode,
    bool ConfigCurrent,
    Func<ArchiveFingerprint, bool> MemoriesMigrated);

/// <summary>
/// The provider of <c>backgroundTasks.transcripts</c> the compositions build (sub-spec section 7). Each
/// <see cref="Read"/> inspects the configured embedder without loading a model or creating anything (Ruling 2), opens
/// the archive with <c>create: false</c> (nothing is created; a missing archive is null; Ruling 9) and computes the
/// state. The <c>inspect</c> seam is the archive pass's, so the pass and the report read the same fingerprint.
/// </summary>
public sealed class TranscriptTasks : ITranscriptTasks
{
    private readonly Func<TranscriptsSettings> _settings;
    private readonly Func<TranscriptLocation?> _location;
    private readonly string _storageMode;
    private readonly Core.Config.EmbeddingConfig _loaded;
    private readonly Func<bool> _configCurrent;
    private readonly Func<EmbedderDescriptor?> _memoryStamp;
    private readonly Func<bool> _isEnabled;
    private readonly Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult>? _inspect;
    private readonly TimeSpan _cacheFor;
    private readonly TimeProvider _time;
    private readonly object _cacheGate = new();
    private DateTimeOffset _cachedAt;
    private bool _hasCached;
    private TranscriptTaskState? _cached;
    private int _logged;

    /// <param name="cacheFor">
    /// How long a read is reused (zero: never). The state changes over minutes (a re-embed), while <c>status</c> and
    /// <c>session_start</c> can be called many times a second; each uncached read opens the archive and the configuration.
    /// </param>
    public TranscriptTasks(
        Func<TranscriptsSettings> settings,
        Func<TranscriptLocation?> location,
        string storageMode,
        Core.Config.EmbeddingConfig loaded,
        Func<bool> configCurrent,
        Func<EmbedderDescriptor?> memoryStamp,
        Func<bool> isEnabled,
        Func<Core.Config.EmbeddingConfig, EmbedderInspectionResult>? inspect = null,
        TimeSpan cacheFor = default,
        TimeProvider? time = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _location = location ?? throw new ArgumentNullException(nameof(location));
        _storageMode = storageMode ?? "sqlite";
        _loaded = loaded ?? throw new ArgumentNullException(nameof(loaded));
        _configCurrent = configCurrent ?? throw new ArgumentNullException(nameof(configCurrent));
        _memoryStamp = memoryStamp ?? throw new ArgumentNullException(nameof(memoryStamp));
        _isEnabled = isEnabled ?? throw new ArgumentNullException(nameof(isEnabled));
        _inspect = inspect;
        _cacheFor = cacheFor;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// The state of the archive's re-embed: null unless the archive is enabled, not on Postgres, its provider local or
    /// opted in and the running fingerprint has 384 dimensions (gate rules 1 to 3). With rebuild markers for the
    /// running embedder it is <c>reembedding</c> while a chunk of the range waits; with markers for another target it is
    /// <c>waiting</c> only when <see cref="EmbedderMigration.DecideArchive"/> says so. Without markers, a mismatched
    /// archive is <c>waiting</c> (the memories are not migrated) or <c>reembedding</c> with <c>Done</c> 0 (the rebuild
    /// is decided but not yet reset). Reads only.
    /// </summary>
    public static TranscriptTaskState? Compute(ITranscriptStore store, TranscriptTaskInputs i)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(i);

        if (!Applies(i.Settings, i.StorageMode, i.Provider))
            return null;
        if (i.Current is not { Dimensions: EmbedGate.ArchiveDimensions } current)
            return null;

        var markers = store.ReadRebuildMarkers();
        if (markers is not null)
        {
            if (markers.Target == current)
            {
                var progress = store.ReadRebuildProgress();
                return progress is { Waiting: > 0 }
                    ? new TranscriptTaskState(TranscriptTaskState.Reembedding, progress.Done, progress.Total)
                    : null;
            }

            // Markers for another target are stale: nothing to report, unless this embedder waits for the memories.
            return Decide(i, current) == ArchiveRebuild.WaitForMemories
                ? new TranscriptTaskState(TranscriptTaskState.Waiting, 0, store.CountEmbedding().Total)
                : null;
        }

        if (store.CheckFingerprint(current) != FingerprintState.Mismatch)
            return null;

        return Decide(i, current) switch
        {
            ArchiveRebuild.WaitForMemories => new TranscriptTaskState(TranscriptTaskState.Waiting, 0, store.CountEmbedding().Total),
            ArchiveRebuild.Rebuild => new TranscriptTaskState(TranscriptTaskState.Reembedding, 0, store.CountEmbedding().Total),
            _ => null,
        };
    }

    /// <inheritdoc />
    public TranscriptTaskState? Read()
    {
        // The pass runs only while the marker file is there, whatever the setting now says. Checked before the cache:
        // turning the archive off takes effect at once.
        if (!_isEnabled())
            return null;

        if (_cacheFor <= TimeSpan.Zero)
            return ReadUncached();

        lock (_cacheGate)
        {
            if (_hasCached && _time.GetUtcNow() - _cachedAt < _cacheFor)
                return _cached;

            var state = ReadUncached();
            _cached = state;
            _cachedAt = _time.GetUtcNow();
            _hasCached = true;
            return state;
        }
    }

    private TranscriptTaskState? ReadUncached()
    {
        EmbedderInspectionResult? inspected = null;
        ITranscriptStore? store = null;
        try
        {
            var settings = _settings();
            var provider = FSharpOption<string>.get_IsSome(_loaded.Provider) ? _loaded.Provider.Value : "local";

            // Rules 1 and 2 from config first: nothing is opened or inspected for an archive that cannot embed.
            if (!Applies(settings, _storageMode, provider))
                return null;

            var location = _location();
            if (location is null)
                return null;

            var opened = TranscriptStore.Open(location, create: false);
            if (opened.Status != TranscriptOpenStatus.Opened || opened.Store is null)
            {
                opened.Store?.Dispose();
                return null;
            }
            store = opened.Store;

            inspected = (_inspect ?? EmbedderInspection.InspectWithoutSideEffects)(_loaded);
            if (inspected?.Current is not { } current)
                return null;

            var modelReady = inspected.Readiness.Ready && inspected.Embedder is not null;
            var mode = OnModelChangePolicy.Parse(
                FSharpOption<string>.get_IsSome(_loaded.OnModelChange) ? _loaded.OnModelChange.Value : null);

            // The configuration check reads config.toml: only when the decision can be asked (a mismatch, which
            // markers for another target also give).
            var configCurrent = store.CheckFingerprint(current) == FingerprintState.Mismatch && _configCurrent();

            return Compute(store, new TranscriptTaskInputs(
                settings, _storageMode, provider, current, modelReady, mode, configCurrent,
                c => _memoryStamp() is { } stamp
                     && stamp == new EmbedderDescriptor(c.Provider, c.Model, c.Revision, c.Dimensions)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Interlocked.Exchange(ref _logged, 1) == 0)
                ExceptionLogger.LogChain("[total-recall] transcripts: reading the archive's re-embed state", ex);
            return null;
        }
        finally
        {
            try { (inspected?.Embedder as IDisposable)?.Dispose(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ExceptionLogger.LogChain("[total-recall] transcripts: disposing the embedder", ex);
            }
            store?.Dispose();
        }
    }

    private static ArchiveRebuild Decide(TranscriptTaskInputs i, ArchiveFingerprint current) =>
        EmbedderMigration.DecideArchive(
            FingerprintState.Mismatch, i.Mode, i.ModelReady, i.ConfigCurrent, i.MemoriesMigrated(current));

    private static bool Applies(TranscriptsSettings settings, string? storageMode, string? provider) =>
        settings.Enabled
        && !string.Equals(storageMode, "postgres", StringComparison.OrdinalIgnoreCase)
        && (IsLocal(provider) || settings.AllowRemoteEmbedding);

    private static bool IsLocal(string? provider) =>
        string.IsNullOrWhiteSpace(provider) || string.Equals(provider.Trim(), "local", StringComparison.OrdinalIgnoreCase);
}
