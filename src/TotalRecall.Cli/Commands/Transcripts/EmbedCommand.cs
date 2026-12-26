using System;
using System.IO;
using System.Threading;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Transcripts;
using EmbeddingConfig = TotalRecall.Core.Config.EmbeddingConfig;

namespace TotalRecall.Cli.Commands.Transcripts;

/// <summary>
/// <c>total-recall transcripts embed [--retry-failed] [--rebuild] [--progress json]</c> (search the archive, spec section 4): gives every waiting
/// chunk its vector, with no budget, until nothing is left or Ctrl+C (the first press stops after the current batch, a
/// second ends the process), printing <c>embedded N of M (K remaining)</c> about every 5 seconds. Gates like
/// <c>backfill</c> (the archive on, not postgres, opened without creating anything) and is not terminal-gated. Exit 0
/// when it finished, was cancelled or found nothing to do; 1 when the gate says the worker cannot run (the state text is
/// printed), when another run holds the lease, when the run ended on a failure, or when the archive cannot be used; 2
/// for a usage error. Chunks that failed alone are counted in the closing line and do not change the code.
/// <c>--retry-failed</c> first sets every chunk's failed tries back to 0.
/// <para>
/// After an embedder change (sub-spec 2026-11-30, section 6) the gate says the vectors are another embedder's, also when
/// nothing waits; <see cref="EmbedderMigration.DecideArchive"/> then decides: a rebuild resets the vectors and embeds every
/// chunk, a wait for the memories or a words-only policy fails and says why. <c>--rebuild</c> (terminal only, asks first)
/// rebuilds whatever the <c>on_model_change</c> policy, for <c>warn</c> and <c>block</c> users.
/// </para>
/// </summary>
public sealed class EmbedCommand : TranscriptsCommandBase
{
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly CancellationToken? _cancellation;

    /// <summary>Production: the configured embedder, cancelled by Ctrl+C.</summary>
    public EmbedCommand() { }

    /// <summary>Test seam. A null <paramref name="cancellation"/> listens to Ctrl+C as production does.</summary>
    public EmbedCommand(
        Func<TranscriptsSettings> settings,
        string mainDbPath,
        Func<string> storageMode,
        TranscriptSentinel sentinel,
        Func<bool> isInteractive,
        Func<string, bool> confirm,
        TextWriter output,
        TextWriter error,
        string userConfigPath,
        Func<EmbeddingConfig>? embeddingConfig,
        Func<EmbeddingConfig, EmbedderInspectionResult>? inspector,
        TimeProvider? time,
        CancellationToken? cancellation,
        Func<EmbeddingConfig, EmbedderInspectionResult>? quietInspector = null)
        : base(settings, mainDbPath, storageMode, sentinel, isInteractive, confirm, output, error, userConfigPath,
            embeddingConfig, inspector, quietInspector)
    {
        _time = time ?? TimeProvider.System;
        _cancellation = cancellation;
    }

    public override string Name => "embed";
    public override string Description => "Give the transcript archive's waiting chunks their vectors";
    protected override string Usage => "Usage: total-recall transcripts embed [--retry-failed] [--rebuild] [--progress json]";

    protected override int Execute(string[] args)
    {
        var retryFailed = false;
        var rebuild = false;
        var json = false;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--retry-failed")
                retryFailed = true;
            else if (a == "--rebuild")
                rebuild = true;
            else if (a == "--progress")
            {
                if (!TryReadProgress(args, ref i, ref json))
                    return UsageError(ProgressUsageError);
            }
            else if (a.StartsWith('-'))
                return UsageError($"unknown option '{a}'");
            else
                return UsageError("unexpected argument");
        }

        // The confirm prompt would write non-JSON to stdout.
        if (rebuild && json)
            return UsageError("--rebuild cannot be used with --progress json");

        var end = new ProgressEnd();
        return RunWithProgress(json, end, () => Run(retryFailed, rebuild, end));
    }

    private int Run(bool retryFailed, bool rebuild, ProgressEnd end)
    {
        // --rebuild asks before it deletes anything, so it needs a terminal (exit 2 without one).
        if (rebuild && RequireTerminal() is { } noTerminal)
            return noTerminal;

        if (!ConfigReadable())
            return 1;

        var settings = ReadSettings();
        if (!settings.Enabled)
        {
            return Fail("the transcript archive is off; run 'total-recall transcripts enable' in a terminal to turn it on");
        }
        if (string.Equals(ReadStorageMode(), "postgres", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("the transcript archive is not supported with postgres storage " +
                        "(storage.mode or storage.connection_string selects it); it needs the local SQLite database");
        }

        var location = ResolveLocation(settings);
        if (location is null)
            return 1;

        var opened = TranscriptStore.Open(location, create: false, migrate: true);
        switch (opened.Status)
        {
            case TranscriptOpenStatus.Opened when opened.Store is not null:
                break;
            case TranscriptOpenStatus.Absent:
                return Fail($"the archive tables do not exist at {Describe(location)}; " +
                            "'total-recall transcripts enable' creates them");
            default:
                opened.Store?.Dispose();
                return Fail(CouldNotRead(location, opened));
        }

        using var store = opened.Store;
        try
        {
            return Embed(store, settings, retryFailed, rebuild, end);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] transcripts embed", ex);
            return Fail($"embedding failed: {ex.Message}");
        }
    }

    private int Embed(ITranscriptStore store, TranscriptsSettings settings, bool retryFailed, bool rebuild, ProgressEnd end)
    {
        if (retryFailed)
        {
            var reset = store.ResetEmbedAttempts();
            Out.WriteLine($"reset the failed tries of {Plural(reset, "chunk")}");
        }

        if (rebuild)
            return Rebuild(store, settings, end);

        var counts = store.CountEmbedding();
        end.Remaining = counts.Waiting;
        if (counts.Waiting == 0)
        {
            // Nothing waits, but the vectors may be another embedder's (Ruling 3): the gate is read only to find a
            // mismatch, which goes to the rebuild decision. The fingerprint state decides, not the stored stamp, so an
            // unreadable rebuild target (a mismatch whose stamp reads as null) is not missed. Any other result keeps
            // the answer as it was: no worker run, so the last run record stays, and a missing model is no failure.
            // The look is without side effects (nothing created on disk, no stack trace); only a mismatch builds the
            // embedder the rebuild would use.
            if (counts.Total > 0 && MismatchWithoutSideEffects(store, settings))
            {
                using var check = CheckEmbedGate(store, settings, archiveActive: true, postgres: false);
                if (check.Gate.State == EmbedState.FingerprintMismatch)
                    return AfterMismatch(store, settings, check, end);
            }
            end.CouldNotEmbed = counts.GaveUp;
            Out.WriteLine(counts.GaveUp > 0
                ? $"nothing to embed; {N(counts.GaveUp)} could not be embedded ('--retry-failed' tries them again)"
                : "nothing to embed");
            return 0;
        }

        using var gated = CheckEmbedGate(store, settings, archiveActive: true, postgres: false);
        if (gated.Gate.State == EmbedState.FingerprintMismatch)
            return AfterMismatch(store, settings, gated, end);
        if (!gated.Gate.CanEmbed)
            return Fail(gated.Gate.Text);

        return RunAndReport(store, gated, counts.Waiting, end);
    }

    /// <summary>True when the gate, read with an embedder inspected without side effects, says the vectors are another embedder's.</summary>
    private bool MismatchWithoutSideEffects(ITranscriptStore store, TranscriptsSettings settings)
    {
        using var look = CheckEmbedGate(store, settings, archiveActive: true, postgres: false, withoutSideEffects: true);
        return look.Gate.State == EmbedState.FingerprintMismatch;
    }

    /// <summary>
    /// The archive's vectors are another embedder's (rules 1 to 3 of the gate held): <see cref="EmbedderMigration.DecideArchive"/>
    /// decides. <see cref="ArchiveRebuild.Rebuild"/> resets the vectors and embeds every chunk; the others fail with the
    /// gate's text and why. <paramref name="check"/> stays owned by the caller.
    /// </summary>
    private int AfterMismatch(ITranscriptStore store, TranscriptsSettings settings, EmbedCheck check, ProgressEnd end)
    {
        switch (DecideForCli(check, out var reason))
        {
            case ArchiveRebuild.Rebuild:
                return ResetAndRun(store, settings, check, end);
            case ArchiveRebuild.WaitForMemories:
                Err.WriteLine($"{Prefix}: {check.Gate.Text}");
                return Fail("waiting for the memories to finish re-embedding; " +
                            "start total-recall or run 'total-recall reindex-embeddings'");
            case ArchiveRebuild.WordsOnly:
                Err.WriteLine($"{Prefix}: {check.Gate.Text}");
                return Fail($"words only after a model change ({reason}); run 'total-recall transcripts embed --rebuild'");
            default:
                return Fail(check.Gate.Text);
        }
    }

    /// <summary>
    /// <c>--rebuild</c>: whatever the policy, once the gate's rules 1 to 3 hold and the model is ready, asks, resets the
    /// vectors and embeds every chunk with the running embedder (Ruling 4: nothing to do when they are already its own).
    /// </summary>
    private int Rebuild(ITranscriptStore store, TranscriptsSettings settings, ProgressEnd end)
    {
        using var check = CheckEmbedGate(store, settings, archiveActive: true, postgres: false);
        if (check.Inspected is null
            || check.Gate.State is EmbedState.NotApplicable or EmbedState.RemoteNotAllowed or EmbedState.DimensionRefused)
            return Fail(check.Gate.Text);

        var inspected = check.Inspected;
        if (!inspected.Readiness.Ready || inspected.Embedder is null || check.Current is null)
        {
            return Fail(EmbedGate.NotReady(inspected.Readiness.Reason ?? inspected.Error ?? "no embedder").Text);
        }

        // Nothing to rebuild (the reset would find nothing to do): say so without asking.
        if (NothingToRebuild(store, check) is { } nothing)
        {
            Out.WriteLine(nothing);
            return 0;
        }

        if (!Confirm("This deletes the archive's vectors and embeds every chunk again. Continue?"))
        {
            end.State = "interrupted";
            end.Reason = "aborted; nothing was changed";
            Out.WriteLine("aborted; nothing was changed");
            return 0;
        }

        return ResetAndRun(store, settings, check, end);
    }

    /// <summary>
    /// Why there is nothing to rebuild, or null: as <see cref="ITranscriptStore.ResetVectorsForRebuild"/> decides
    /// <see cref="RebuildResetKind.NotNeeded"/>, no rebuild under way and the vectors the running embedder's (a match),
    /// or no vectors of another embedder (unstamped).
    /// </summary>
    private static string? NothingToRebuild(ITranscriptStore store, EmbedCheck check) => check.Fingerprint switch
    {
        FingerprintState.Match when store.ReadRebuildMarkers() is null =>
            "nothing to rebuild: the vectors were made by the running embedder",
        FingerprintState.Unstamped => "nothing to rebuild: the archive holds no vectors of another embedder",
        _ => null,
    };

    /// <summary>Resets the vectors for the running embedder (or resumes a rebuild towards it) and runs the worker.</summary>
    private int ResetAndRun(ITranscriptStore store, TranscriptsSettings settings, EmbedCheck check, ProgressEnd end)
    {
        var current = check.Current!;
        var reset = store.ResetVectorsForRebuild(
            current, Environment.MachineName, _time.GetUtcNow(), TranscriptEmbedWorker.ProcessIsAlive);
        switch (reset)
        {
            case RebuildResetKind.NotNeeded:
                Out.WriteLine("nothing to rebuild: the vectors were made by the running embedder");
                return 0;
            case RebuildResetKind.Refused:
                end.State = "busy";
                return Fail("another embed run is active; try again later");
        }

        // The reset changed what waits: unknown until it is counted again.
        end.Remaining = null;
        Out.WriteLine($"rebuilding the archive's vectors for {current.Provider} {current.Model}");
        using var again = Recheck(store, settings, check);
        if (!again.Gate.CanEmbed)
            return Fail(again.Gate.Text);
        var waiting = store.CountEmbedding().Waiting;
        end.Remaining = waiting;
        return RunAndReport(store, again, waiting, end);
    }

    /// <summary>Runs the worker with no budget and prints its closing line; the exit code of the run.</summary>
    private int RunAndReport(ITranscriptStore store, EmbedCheck check, long waiting, ProgressEnd end)
    {
        var run = WithCancelKey(_cancellation, ct => RunWorker(store, check, waiting, _time, ct, ""));
        var couldNot = CouldNotEmbed(run);
        end.Embedded = run.Embedded;
        end.Remaining = run.Remaining;
        end.CouldNotEmbed = couldNot;
        var failedPart = couldNot > 0 ? $"; {N(couldNot)} could not be embedded" : "";

        switch (run.StoppedBy)
        {
            case EmbedStopReason.Done:
                Out.WriteLine($"done: embedded {N(run.Embedded)} chunks{failedPart}");
                return 0;
            case EmbedStopReason.Cancelled:
            case EmbedStopReason.Budget:
                end.State = "interrupted";
                Out.WriteLine($"interrupted: embedded {N(run.Embedded)} chunks, {N(run.Remaining)} remaining{failedPart}");
                return 0;
            case EmbedStopReason.Lease when run.State.State == EmbedState.AnotherRunActive:
                end.State = "busy";
                PrintPartial(run, failedPart);
                return Fail("another embed run is active; try again later");
            default:
                PrintPartial(run, failedPart);
                return Fail(run.State.Text);
        }
    }

    /// <summary>What a run that ended early did, when it did anything.</summary>
    private void PrintPartial(EmbedRun run, string failedPart)
    {
        if (run.Embedded > 0 || failedPart.Length > 0)
            Out.WriteLine($"embedded {N(run.Embedded)} chunks, {N(run.Remaining)} remaining{failedPart}");
    }
}
