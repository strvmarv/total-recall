using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// The opt-in gate for the git sync tests that start git. These tests start no git of their own and are not gated, so
/// they run, and must hold, in both modes (opt-in on and off).
/// </summary>
public sealed class GitSyncOptInTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("FALSE", false)]
    [InlineData(" False ", false)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("yes", true)]
    [InlineData("off", true)]
    [InlineData("no", true)]
    public void IsTrue_FollowsTheRule(string? value, bool expected) =>
        Assert.Equal(expected, GitSyncOptIn.IsTrue(value));

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("1", null, true)]
    [InlineData(null, "true", true)]
    [InlineData("0", "false", false)]
    [InlineData("0", "true", true)]
    [InlineData("false", "1", true)]
    public void Enabled_NeedsEitherVariable(string? optIn, string? ci, bool expected) =>
        Assert.Equal(expected, GitSyncOptIn.Enabled(optIn, ci));

    [Fact]
    public void Gate_Disabled_ReturnsTheReason_AndNeverRunsTheProbe()
    {
        var reason = GitSyncOptIn.Gate(false, () => throw new InvalidOperationException("the probe must not run"));
        Assert.Equal(GitSyncOptIn.Reason, reason);
    }

    [Fact]
    public void Gate_Enabled_ReturnsTheProbeResult()
    {
        Assert.Null(GitSyncOptIn.Gate(true, () => null));
        Assert.Equal("no sh", GitSyncOptIn.Gate(true, () => "no sh"));
    }

    [Fact]
    public void Reason_NamesTheVariable() =>
        Assert.Equal(
            "Git sync tests are opt-in on a local run: set TR_GITSYNC_TESTS=1 (they always run when CI is set).",
            GitSyncOptIn.Reason);

    [Fact]
    public void GitFact_SkipFollowsTheGate() =>
        Assert.Equal(Expected(GitFactAttribute.ComputeReason), new GitFactAttribute().Skip);

    [Fact]
    public void GitTheory_SkipFollowsTheGate() =>
        Assert.Equal(Expected(GitFactAttribute.ComputeReason), new GitTheoryAttribute().Skip);

    [Fact]
    public void GitShFact_SkipFollowsTheGate() =>
        Assert.Equal(Expected(() => ShReason() ?? GitFactAttribute.ComputeReason()), new GitShFactAttribute().Skip);

    [Fact]
    public void NonRootShFact_RequiresGit_SkipFollowsTheGate() =>
        Assert.Equal(
            Expected(() => NonRootReason() ?? GitFactAttribute.ComputeReason()),
            new NonRootShFactAttribute { RequiresGit = true }.Skip);

    [Fact]
    public void NonRootShFact_WithoutRequiresGit_KeepsItsOwnSkip() =>
        Assert.Equal(NonRootReason(), new NonRootShFactAttribute().Skip);

    [Fact]
    public void NonRootShFact_RequiresGitFalse_KeepsItsOwnSkip() =>
        Assert.Equal(NonRootReason(), new NonRootShFactAttribute { RequiresGit = false }.Skip);

    /// <summary>The skip an attribute reports: the opt-in reason when it is off (whatever the platform), else what the attribute reported before.</summary>
    private static string? Expected(Func<string?> before) =>
        GitSyncOptIn.Enabled() ? before() : GitSyncOptIn.Reason;

    private static string? ShReason()
    {
        if (OperatingSystem.IsWindows())
            return "needs a POSIX sh";
        if (!File.Exists("/bin/sh") && !File.Exists("/usr/bin/sh"))
            return "no sh found";
        return null;
    }

    private static string? NonRootReason()
    {
        if (OperatingSystem.IsWindows())
            return "needs a POSIX sh";
        if (Environment.IsPrivilegedProcess)
            return "running as root: file permissions do not apply";
        return null;
    }
}
