using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Transcripts;
using EmbeddingConfig = TotalRecall.Core.Config.EmbeddingConfig;

namespace TotalRecall.Cli.Commands.Transcripts;

/// <summary>
/// <c>total-recall transcripts backfill [--host claude-code|pi] [--no-embed] [--progress json]</c> (spec section 9; search the archive,
/// section 4; pi sessions, section 6 and call 9): stores the existing sessions of every host (or of the one
/// <c>--host</c> names) in the archive, one report per host in the order of <see cref="TranscriptAdapters.Hosts"/>,
/// then gives the waiting chunks their vectors, and prints what it did. Needs no terminal and asks nothing. The order
/// is part of the contract: arguments, the configuration (strictly), the archive on and the storage mode not postgres,
/// the archive's location, the archive opened without creating anything (an older one is migrated here), and only then
/// the adapters, so that while the archive is off nothing under a host's directory is read. The embed step runs once,
/// after every host, also when no host has session files, and is skipped when an ingest was interrupted (the remaining
/// hosts are not run then either) or <c>--no-embed</c> is given (which prints only the waiting count). Exit 0 when no
/// file failed (also an interrupted run), 1 when a file failed or the archive cannot be used, 2 for a usage error; the
/// embed step never changes it (an embed that cannot run is reported as <c>N chunks wait for embedding: &lt;state&gt;</c>).
/// Ctrl+C stops after the current session or batch; a second Ctrl+C ends the process.
/// <para>
/// Under <c>--progress json</c> the <c>end</c> state is <c>failed</c> only when the import could not run; an import that
/// ran is <c>done</c> (also with failed files, or when the embed step did not run, which the reason then says),
/// <c>interrupted</c> when cancelled, or <c>busy</c> when another run holds the embed lease.
/// </para>
/// </summary>
public sealed class BackfillCommand : TranscriptsCommandBase
{
    public const string ClaudeCode = ClaudeCodeAdapter.HostName;
    public const string Pi = PiAdapter.HostName;
    private const int ProgressEvery = 50;

    private readonly Func<string, ITranscriptAdapter>? _adapterFactory;
    private readonly CancellationToken? _cancellation;
    private readonly TimeProvider _time = TimeProvider.System;

    /// <summary>Production: each host's adapter from <see cref="TranscriptAdapters.Create"/>, cancelled by Ctrl+C.</summary>
    public BackfillCommand() { }

    /// <summary>Test seam.</summary>
    public BackfillCommand(
        Func<TranscriptsSettings> settings,
        string mainDbPath,
        Func<string> storageMode,
        TranscriptSentinel sentinel,
        Func<bool> isInteractive,
        Func<string, bool> confirm,
        TextWriter output,
        TextWriter error,
        string userConfigPath,
        Func<string, ITranscriptAdapter> adapterFactory,
        CancellationToken cancellation,
        Func<EmbeddingConfig>? embeddingConfig = null,
        Func<EmbeddingConfig, EmbedderInspectionResult>? inspector = null,
        TimeProvider? time = null)
        : base(settings, mainDbPath, storageMode, sentinel, isInteractive, confirm, output, error, userConfigPath,
            embeddingConfig, inspector)
    {
        _adapterFactory = adapterFactory ?? throw new ArgumentNullException(nameof(adapterFactory));
        _cancellation = cancellation;
        _time = time ?? TimeProvider.System;
    }

    public override string Name => "backfill";
    public override string Description => "Store the existing sessions of your agent hosts in the transcript archive";
    protected override string Usage => "Usage: total-recall transcripts backfill [--host claude-code|pi] [--no-embed] [--progress json]";

    protected override int Execute(string[] args)
    {
        var hosts = ParseHosts(args, out var noEmbed, out var json, out var usage);
        if (hosts is null)
            return usage;

        var end = new ProgressEnd { FailedFiles = 0 };
        return RunWithProgress(json, end, () => Backfill(hosts, noEmbed, json, end));
    }

    private int Backfill(IReadOnlyList<string> hosts, bool noEmbed, bool json, ProgressEnd end)
    {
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
        return WithCancelKey(_cancellation, ct => IngestThenEmbed(store, hosts, settings, noEmbed, json, end, ct));
    }

    private int IngestThenEmbed(
        ITranscriptStore store, IReadOnlyList<string> hosts, TranscriptsSettings settings, bool noEmbed, bool json,
        ProgressEnd end, CancellationToken ct)
    {
        var failed = false;
        // The retention floor (sub-spec section 3): a file last modified before it is not ingested (counted as excluded).
        var retentionFloor = TranscriptRetention.Floor(_time.GetUtcNow(), settings.RetentionDays);
        // [transcripts] automated = "skip" (the default): automated sessions with no stored row are left out.
        var skipAutomated = settings.Automated == "skip";
        foreach (var host in hosts)
        {
            // Only now: nothing of the host's directory has been touched before this point.
            var adapter = CreateAdapter(host);
            if (!adapter.Detect())
            {
                var where = adapter.Root.Length > 0 ? $" at {adapter.Root}" : "";
                Out.WriteLine($"no {TranscriptAdapters.DisplayName(host)} sessions found{where}");
                continue;
            }

            var summary = Run(store, adapter, retentionFloor, skipAutomated, ct);
            Print(host, summary);
            failed |= summary.Failed > 0;
            end.FailedFiles += summary.Failed;
            if (summary.Cancelled) // the person asked to stop: no further host, no embed step
            {
                end.State = "interrupted";
                // Only the end object says it, so it is counted for that alone.
                if (json)
                    end.Remaining = CountWaiting(store, out _);
                return failed ? 1 : 0;
            }
        }

        // A host's files may be gone while chunks still wait: that is the case the archive exists for.
        end.State = "done";
        EmbedStep(store, settings, noEmbed, end, ct);
        return failed ? 1 : 0;
    }

    /// <summary>The chunks waiting for embedding, or null (with why) when they cannot be counted.</summary>
    private static long? CountWaiting(ITranscriptStore store, out string? error)
    {
        error = null;
        try
        {
            return store.CountEmbedding().Waiting;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] transcripts backfill: counting the waiting chunks", ex);
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// The embed step: never changes the exit code and never throws. With <c>--no-embed</c> only the waiting count is
    /// printed; with nothing waiting nothing is printed. What it did, or why it did not run, goes into
    /// <paramref name="end"/>.
    /// </summary>
    private void EmbedStep(
        ITranscriptStore store, TranscriptsSettings settings, bool noEmbed, ProgressEnd end, CancellationToken ct)
    {
        var counted = CountWaiting(store, out var error);
        end.Remaining = counted;
        if (counted is not { } waiting)
        {
            end.Reason = $"the chunks waiting for embedding could not be counted: {error}";
            Out.WriteLine($"  the chunks waiting for embedding could not be counted: {error}");
            return;
        }

        if (noEmbed)
        {
            Out.WriteLine($"  {N(waiting)} chunks wait for embedding");
            return;
        }
        if (waiting == 0)
            return;

        try
        {
            using var check = CheckEmbedGate(store, settings, archiveActive: true, postgres: false);
            if (!check.Gate.CanEmbed)
            {
                end.Reason = check.Gate.Text;
                Out.WriteLine($"  {N(waiting)} chunks wait for embedding: {check.Gate.Text}");
                return;
            }

            var run = RunWorker(store, check, waiting, _time, ct, "  ");
            end.Embedded = run.Embedded;
            end.Remaining = run.Remaining;
            end.CouldNotEmbed = CouldNotEmbed(run);
            switch (run.StoppedBy)
            {
                case EmbedStopReason.Done:
                case EmbedStopReason.Budget:
                case EmbedStopReason.Cancelled:
                    if (run.StoppedBy != EmbedStopReason.Done)
                        end.State = "interrupted";
                    var line = $"  embedded {N(run.Embedded)} chunks";
                    var couldNot = CouldNotEmbed(run);
                    if (couldNot > 0)
                        line += $"; {N(couldNot)} could not be embedded";
                    if (run.StoppedBy != EmbedStopReason.Done && run.Remaining > 0)
                        line += $"; interrupted, {N(run.Remaining)} chunks wait for embedding";
                    Out.WriteLine(line);
                    break;
                default:
                    if (run.StoppedBy == EmbedStopReason.Lease)
                        end.State = "busy";
                    end.Reason = run.State.Text;
                    if (run.Embedded > 0)
                        Out.WriteLine($"  embedded {N(run.Embedded)} chunks");
                    Out.WriteLine($"  {N(run.Remaining)} chunks wait for embedding: {run.State.Text}");
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] transcripts backfill: embedding", ex);
            end.Reason = $"embedding failed: {ex.Message}";
            Out.WriteLine($"  {N(waiting)} chunks wait for embedding: embedding failed: {ex.Message}");
        }
    }

    private BackfillSummary Run(
        ITranscriptStore store, ITranscriptAdapter adapter, DateTimeOffset? retentionFloor, bool skipAutomated,
        CancellationToken ct) =>
        new TranscriptBackfill(store, adapter, retentionFloor: retentionFloor, skipAutomated: skipAutomated).Run(ct, p =>
        {
            WriteSessionsProgress(adapter.Host, p.Done, p.Total);
            if (p.Done % ProgressEvery == 0)
                Out.WriteLine($"  {N(p.Done)}/{N(p.Total)} sessions");
        });

    private ITranscriptAdapter CreateAdapter(string host) =>
        _adapterFactory is not null ? _adapterFactory(host) : TranscriptAdapters.Create(host);

    /// <summary>
    /// The hosts to run: <c>--host</c>'s value alone, or every host of <see cref="TranscriptAdapters.Hosts"/>; and
    /// whether <c>--no-embed</c> and <c>--progress json</c> were given. Null after a usage error was printed.
    /// </summary>
    private IReadOnlyList<string>? ParseHosts(string[] args, out bool noEmbed, out bool json, out int usage)
    {
        usage = 0;
        noEmbed = false;
        json = false;
        string? host = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--no-embed")
            {
                noEmbed = true;
            }
            else if (a == "--progress")
            {
                if (!TryReadProgress(args, ref i, ref json))
                {
                    usage = UsageError(ProgressUsageError);
                    return null;
                }
            }
            else if (a == "--host")
            {
                if (i + 1 >= args.Length || host is not null)
                {
                    usage = UsageError(host is not null ? "--host is given once" : "--host needs a value");
                    return null;
                }
                host = args[++i];
            }
            else if (a.StartsWith('-'))
            {
                usage = UsageError($"unknown option '{a}'");
                return null;
            }
            else
            {
                usage = UsageError("unexpected argument");
                return null;
            }
        }

        if (host is null)
            return TranscriptAdapters.Hosts;
        if (!TranscriptAdapters.Hosts.Contains(host))
        {
            usage = UsageError($"unknown host '{host}'; the hosts are {ClaudeCode} and {Pi}");
            return null;
        }
        return new[] { host };
    }

    private void Print(string host, BackfillSummary s)
    {
        Out.WriteLine($"backfill {host}: {N(s.Seen)} sessions seen");
        Out.WriteLine($"  new {N(s.New)}, updated {N(s.Updated)}, unchanged {N(s.Unchanged)}, excluded {N(s.Excluded)}, " +
                      $"empty {N(s.Empty)}, skipped {N(s.Skipped)}, changed {N(s.Changed)}, retry {N(s.Retry)}, failed {N(s.Failed)}");
        Out.WriteLine($"  chunks: new {N(s.ChunksNew)}, changed {N(s.ChunksChanged)}, unchanged {N(s.ChunksUnchanged)}, removed {N(s.ChunksRemoved)}");
        // Zero under automated = "keep": the ingester never skips then.
        if (s.SkippedAutomated > 0)
        {
            Out.WriteLine($"  skipped {N(s.SkippedAutomated)} automated sessions (subagent and one-shot runs); " +
                          "set [transcripts] automated = \"keep\" to archive them.");
        }
        if (s.SkippedLines > 0)
            Out.WriteLine($"  unreadable lines: {N(s.SkippedLines)}");
        foreach (var id in s.ChangedSessions)
            Out.WriteLine($"  changed (kept as stored): {id}");
        if (s.Cancelled)
            Out.WriteLine("  interrupted: the remaining sessions were not processed");
    }
}
