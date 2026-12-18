namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// The opt-in for the git sync tests that start git: on a local run they are skipped, with <see cref="Reason"/>,
/// unless <c>TR_GITSYNC_TESTS</c> or <c>CI</c> holds a true value. Pure apart from reading the two variables.
/// </summary>
internal static class GitSyncOptIn
{
    public const string Variable = "TR_GITSYNC_TESTS";

    public const string Reason = "Git sync tests are opt-in on a local run: set TR_GITSYNC_TESTS=1 (they always run when CI is set).";

    /// <summary>True for a value that is not empty after trimming and is neither <c>0</c> nor <c>false</c> (any case).</summary>
    public static bool IsTrue(string? value)
    {
        var trimmed = value?.Trim();
        return !string.IsNullOrEmpty(trimmed)
            && trimmed != "0"
            && !trimmed.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    public static bool Enabled(string? optIn, string? ci) => IsTrue(optIn) || IsTrue(ci);

    public static bool Enabled() =>
        Enabled(Environment.GetEnvironmentVariable(Variable), Environment.GetEnvironmentVariable("CI"));

    /// <summary>
    /// <see cref="Reason"/> when the opt-in is off (the probe is never called), else what the probe reports
    /// (<c>null</c> when nothing stands in the way).
    /// </summary>
    public static string? Gate(bool enabled, Func<string?> platformReason) =>
        enabled ? platformReason() : Reason;

    public static string? Gate(Func<string?> platformReason) => Gate(Enabled(), platformReason);
}
