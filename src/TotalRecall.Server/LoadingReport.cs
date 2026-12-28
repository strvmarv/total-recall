using System.Globalization;

namespace TotalRecall.Server;

/// <summary>
/// Says what the <see cref="BackgroundLoader"/> is doing: <c>backgroundTasks.loading</c> of <c>session_start</c> and
/// <c>status</c>, and the hint that goes with it. Null means there is nothing to say.
/// </summary>
public static class LoadingReport
{
    /// <summary>A run that ended well is not reported: the answer is complete then.</summary>
    public static LoadingStatusDto? ForSessionStart(LoadSnapshot now) =>
        now.State == LoadState.Completed ? null : ForStatus(now);

    public static LoadingStatusDto? ForStatus(LoadSnapshot now)
    {
        var state = now.State switch
        {
            LoadState.Running => "running",
            LoadState.Waiting => "waiting",
            LoadState.Completed => "completed",
            LoadState.Failed => "failed",
            _ => null, // not started, or the server is closing
        };
        return state is null ? null : new LoadingStatusDto(state, StepName(now.Step), now.Done, now.Total, now.Errors);
    }

    /// <summary>Only while something is still coming: a failure is in the field, and searching again does not help.</summary>
    public static Hint? HintFor(LoadSnapshot now)
    {
        var summary = now.State switch
        {
            LoadState.Running =>
                "Still loading " + What(now.Step) + " in the background" + Files(now)
                + ". Searches may miss it until it is done; the server is usable meanwhile.",
            LoadState.Waiting =>
                "Project docs and other knowledge are waiting: another total-recall process is using the database. "
                + "Searches may miss them until they are loaded; the server is usable meanwhile.",
            _ => null,
        };
        return summary is null ? null : new Hint { Priority = 1, Type = "loading_in_progress", Summary = summary };
    }

    private static string StepName(LoadStep step) => step switch
    {
        LoadStep.Memories => "memories",
        LoadStep.Usage => "usage",
        LoadStep.Knowledge => "knowledge",
        _ => "selfTest",
    };

    private static string What(LoadStep step) => step switch
    {
        LoadStep.Memories => "memories from other tools",
        LoadStep.Usage => "token usage",
        LoadStep.Knowledge => "project docs and other knowledge",
        _ => "the self-test",
    };

    private static string Files(LoadSnapshot now) =>
        now is { Done: { } done, Total: { } total }
            ? string.Create(CultureInfo.InvariantCulture, $" ({done}/{total} files)")
            : "";
}
