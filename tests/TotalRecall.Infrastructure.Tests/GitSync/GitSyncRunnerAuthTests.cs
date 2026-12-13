using System.Collections;
using System.Diagnostics;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// Git sync milestone 2 part 1 (#182), Tests "Reduced environment, real git, offline": a long-lived runner whose git sees
/// no home, no agent and no total-recall variables, against a loopback remote that asks for credentials, ends
/// <c>needs-auth</c> at the clone, with no prompt, no credential sent and no hang.
/// </summary>
[Collection("process-environment")]
public sealed class GitSyncRunnerAuthTests
{
    [GitShFact]
    public async Task AnHttpRemoteThatAsksForCredentials_EndsNeedsAuth_WithNoPromptNoHeaderAndNoHang()
    {
        var before = Snapshot();

        using var server = new UnauthorizedServer();
        var url = $"http://127.0.0.1:{server.Port}/x.git";
        using var now = new NowRig();

        // an askpass program named only by core.askPass in the rig's global configuration
        var markers = new MarkerFiles(Path.Combine(now.Rig.GitEnv.Root, "markers"));
        Directory.CreateDirectory(markers.Directory);
        var askpass = Path.Combine(now.Rig.GitEnv.Root, "askpass");
        File.WriteAllText(askpass, markers.Script("askpass", "echo hostile\n"));
        Posix.Executable(askpass);
        now.Rig.GitEnv.WriteGitConfig($"[core]\n\taskPass = {askpass}\n");

        now.SeedJoinedIdentity(url);
        now.Rig.Mode = "git";
        now.Rig.Settings = GuardSettings.For(url);

        // the reduced environment: no home, no agent, no total-recall variables (the global and system configuration stay)
        var reduced = new Dictionary<string, string?>(now.Rig.GitEnv.EnvironmentOverrides, StringComparer.Ordinal)
        {
            ["HOME"] = null,
            ["USERPROFILE"] = null,
            ["SSH_AUTH_SOCK"] = null,
        };
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>())
        {
            if (name.StartsWith("TOTAL_RECALL_", StringComparison.Ordinal))
                reduced[name] = null;
        }
        Assert.NotNull(reduced["GIT_CONFIG_GLOBAL"]);
        Assert.Equal("1", reduced["GIT_CONFIG_NOSYSTEM"]);
        Assert.NotNull(reduced["XDG_CONFIG_HOME"]);

        var env = now.Env();
        env = env with { Setup = env.Setup with { GitOptions = new GitClientOptions { EnvironmentOverrides = reduced } } };

        using var runner = now.Runner(env: env);
        var watch = Stopwatch.StartNew();
        var result = await runner.RunAsync(GitSyncRunKind.Timer, default).WaitAsync(TimeSpan.FromSeconds(30));
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
        var line = SyncRunner.lineOf(result.Ending);
        Assert.True(
            SyncRunner.stateName(result.Ending) == "needs-auth",
            $"ending {SyncRunner.stateName(result.Ending)}: {(Microsoft.FSharp.Core.FSharpOption<string>.get_IsSome(line) ? line.Value : "(no line)")}; stop {FSharpText.Of(result.Stop)} {result.StopText}");
        Assert.True(Microsoft.FSharp.Core.FSharpOption<string>.get_IsSome(line), "the needs-auth ending carried no line");
        Assert.StartsWith("clone Auth: ", line.Value, StringComparison.Ordinal);
        Assert.Contains(" clone Auth:", now.Meta(SyncIdentity.MetaKeys.LastError), StringComparison.Ordinal);
        Assert.NotEmpty(server.Requests);
        Assert.DoesNotContain(server.Requests, r => r.Contains("Authorization:", StringComparison.OrdinalIgnoreCase));
        markers.AssertNoneFired();

        Assert.Equal(before, Snapshot());
    }

    private static SortedDictionary<string, string?> Snapshot()
    {
        var map = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            map[(string)e.Key] = (string?)e.Value;
        return map;
    }
}
