// The review seam of the sync_review tool (#185): what a running server answers review items through. A listing is
// read-only and never waits; an answer runs one ReviewService call under the sync runner's gate, so it counts as the
// runner's work (shutdown cancels it and waits for it before the embedder goes away, #226).

using TotalRecall.Core;
using TotalRecall.Infrastructure.Diagnostics;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>The answers to a review item (<see cref="ReviewService"/>).</summary>
public enum ReviewAction
{
    Accept,
    Restore,
    Approve,
    Decline,
    Keep,
    Swap,
    Merge,
}

/// <param name="RecordHash">The hash the item was shown with; null for an item without one.</param>
/// <param name="Kind">The pin item's kind (<c>approve</c> and <c>decline</c>).</param>
/// <param name="Loser">The loser's number (<c>swap</c>).</param>
/// <param name="Text">The merged text (<c>merge</c>).</param>
public sealed record ReviewAnswer(ReviewAction Action, string Id, string? RecordHash, string? Kind, int? Loser, string? Text);

/// <summary>Refusal: null when done; else SyncSetup.refusalName, or <see cref="GitReview.Busy"/> / <see cref="GitReview.Retired"/>.</summary>
public sealed record ReviewOutcome(string? Refusal, string? Message, IReadOnlyList<string> Lines, IReadOnlyList<string> Notes);

/// <summary>The review items of this machine, and one answer to one of them.</summary>
public interface IGitReview
{
    /// <summary>Read-only, never waits.</summary>
    ReviewListing List();

    /// <summary>One answer; a refusal is an outcome. Throws only when <paramref name="ct"/> ends the wait or the answer.</summary>
    Task<ReviewOutcome> AnswerAsync(ReviewAnswer answer, CancellationToken ct);
}

/// <summary>See the file header.</summary>
public sealed class GitReview : IGitReview
{
    public const string Busy = "busy";
    public const string Retired = "retired";
    public const string BusyText = "a sync is running; retry in a moment";

    private const string RetiredText = "the sync settings changed; retry";
    private const int ReadTimeoutSeconds = 3;
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);

    private readonly GitSyncRunner _runner;
    private readonly ReviewEnvironment _env;
    private readonly TimeSpan _wait;

    /// <param name="stallSeconds"><c>session_start_stall_seconds</c>: bounds the wait for a running sync.</param>
    public GitReview(GitSyncRunner runner, ReviewEnvironment env, int stallSeconds)
    {
        _runner = runner;
        _env = env;
        _wait = WaitFor(stallSeconds);
    }

    /// <summary>How long an answer waits for the runner's gate: the stall limit, at most 10 s.</summary>
    internal static TimeSpan WaitFor(int stallSeconds)
    {
        var stall = TimeSpan.FromSeconds(Math.Max(stallSeconds, 0));
        return stall < MaxWait ? stall : MaxWait;
    }

    public ReviewListing List()
    {
        using var service = new ReviewService(_env, ReadTimeoutSeconds);
        return service.List();
    }

    public async Task<ReviewOutcome> AnswerAsync(ReviewAnswer answer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var (state, outcome) = await _runner
            .TryExclusiveAsync(_wait, token => RunAsync(answer, token, ct), ct)
            .ConfigureAwait(false);
        return state switch
        {
            ExclusiveState.Busy => Refused(Busy, BusyText),
            ExclusiveState.Retired => Refused(Retired, RetiredText),
            _ => outcome!,
        };
    }

    // ct ends with the caller's token or with the runner; callerCt is the caller's alone
    private async Task<ReviewOutcome> RunAsync(ReviewAnswer answer, CancellationToken ct, CancellationToken callerCt)
    {
        try
        {
            using var service = new ReviewService(_env, ReadTimeoutSeconds);
            var result = await CallAsync(service, answer, ct).ConfigureAwait(false);
            if (result.Refusal is null)
                return new ReviewOutcome(null, null, result.Lines, result.Notes);
            // the service catches a cancellation itself and answers `failed`
            var name = SyncSetup.refusalName(result.Refusal);
            if (ct.IsCancellationRequested && name == SyncSetup.refusalName(SyncSetup.Refusal.Failed))
            {
                if (_runner.Stopped)
                    return Refused(Retired, RetiredText);
                callerCt.ThrowIfCancellationRequested();
            }
            return new ReviewOutcome(name, result.RefusalText, result.Lines, result.Notes);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            ExceptionLogger.LogChain(Console.Error, "sync review", ex);
            return Refused(SyncSetup.refusalName(SyncSetup.Refusal.Failed), ex.Message);
        }
    }

    private static Task<SetupResult> CallAsync(ReviewService service, ReviewAnswer answer, CancellationToken ct) =>
        answer.Action switch
        {
            ReviewAction.Accept => service.AcceptAsync(answer.Id, answer.RecordHash, ct),
            ReviewAction.Restore => service.RestoreAsync(answer.Id, answer.RecordHash, ct),
            ReviewAction.Approve => service.ApproveAsync(answer.Id, answer.Kind!, answer.RecordHash, ct),
            ReviewAction.Decline => service.DeclineAsync(answer.Id, answer.Kind!, answer.RecordHash, ct),
            ReviewAction.Keep => service.KeepAsync(answer.Id, answer.RecordHash, ct),
            ReviewAction.Swap => service.SwapAsync(answer.Id, answer.RecordHash, answer.Loser, ct),
            ReviewAction.Merge => service.MergeAsync(answer.Id, answer.RecordHash, answer.Text, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(answer), "unknown review action"),
        };

    private static ReviewOutcome Refused(string refusal, string message) => new(refusal, message, [], []);
}
