using System;
using System.IO;
using TotalRecall.Cli.Commands.Transcripts;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Transcripts;

/// <summary>
/// The forget, unforget and reproject commands against sessions skipped as automated under the default
/// <c>[transcripts] automated = "skip"</c> (skip-automated spec section 2 and test 6), end to end through the commands:
/// a real backfill records the skipped session in <c>tx_skipped</c>, the command runs, and the next backfill shows what
/// the archive now decides. The store-level behaviour is covered by <c>SkippedAutomatedStoreTests</c> and the ingester's
/// by <c>TranscriptIngesterSkipAutomatedTests</c>.
/// </summary>
[Collection("ConsoleCapture")]
public sealed class SkippedAutomatedForgetCliTests : IDisposable
{
    private readonly TranscriptsHarness _h = new();
    private readonly ClaudeFixtureHome _home = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-skip-forget-cli-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _h.Dispose();
        _home.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string Cwd => Path.Combine(_home.Root, "work", "proj"); // never created: key "proj"

    private void EnableArchive()
    {
        _h.WriteConfig("[transcripts]\nenabled = true\n"); // default: automated = "skip"
        _h.CreateArchive();
    }

    private Func<string, ITranscriptAdapter> Factory() => host =>
        host == BackfillCommand.Pi
            ? new PiAdapter(Path.Combine(_home.Root, "no-pi-sessions"), 2)
            : new ClaudeCodeAdapter(_home.ProjectsDir);

    private string Backfill()
    {
        var factory = Factory();
        Assert.Equal(0, _h.Run(h => h.Backfill(factory), "--host", "claude-code", "--no-embed"));
        return _h.Out.ToString();
    }

    private long Skipped(string? id = null) =>
        _h.Scalar("SELECT count(*) FROM tx_skipped" + (id is null ? "" : $" WHERE host_session_id = '{id}'"));

    private long Sessions(string id) => _h.Scalar($"SELECT count(*) FROM tx_session WHERE host_session_id = '{id}'");

    private string? Text(string sql)
    {
        using var conn = _h.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() as string;
    }

    private string? Kind(string id) => Text($"SELECT kind FROM tx_session WHERE host_session_id = '{id}'");

    private string? BuiltUnderCutoff(string id) =>
        Text($"SELECT built_under_cutoff FROM tx_skipped WHERE host_session_id = '{id}'");

    private void Exec(string sql)
    {
        using var conn = _h.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Places an <c>sdk</c> session (always automated) and backfills it: one <c>tx_skipped</c> row, no session row.</summary>
    private PlacedSession SkippedSdk(string id)
    {
        var s = _home.Place("automated-sdk", Cwd, id);
        var before = Skipped();
        Assert.Contains($"  skipped {before + 1} automated sessions", Backfill()); // the earlier ones are counted again
        Assert.Equal(1, Skipped(id));
        Assert.Equal(0, Sessions(id));
        return s;
    }

    /// <summary>The archive's time text (as <c>TranscriptTime.Iso</c>, which is internal).</summary>
    private static string Iso(DateTimeOffset t) =>
        t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The earlier turns of the "decision" fixture lie before <c>BaseTime + 1h</c>; the turn appended after it opens like a
    /// review, so under a cutoff at that time the session is a lone automated prompt, and without it an interactive one.
    /// </summary>
    private PlacedSession CutoffFlipSession(string id)
    {
        var s = _home.Place("decision", Cwd, id);
        _home.AppendExchange(s, "Review this change for security problems. zqxcliaftercut", "Nothing found.", 2 * 3600);
        return s;
    }

    // ---- forget ------------------------------------------------------------------------------------------------------

    [Fact]
    public void ForgetSession_OfASkippedSession_RemovesItsRow_WritesTheExclusion_ThenItIsExcluded()
    {
        EnableArchive();
        var s = SkippedSdk("sdk-forget");
        var other = SkippedSdk("sdk-other");

        Assert.Equal(0, _h.Run(h => h.Forget(), "--session", $"claude-code:{s.Id}"));

        Assert.Equal(0, Skipped(s.Id));
        Assert.Equal(1, Skipped(other.Id)); // only that session's row
        Assert.Equal(1, _h.Scalar(
            $"SELECT count(*) FROM tx_forgotten WHERE kind = 'session' AND host = 'claude-code' AND host_session_id = '{s.Id}'"));

        var output = Backfill();
        Assert.Contains("excluded 1, ", output);
        Assert.Contains("  skipped 1 automated sessions", output); // the other one, unchanged
        Assert.Equal(0, Skipped(s.Id));
        Assert.Equal(0, Sessions(s.Id));
    }

    [Fact]
    public void ForgetAll_ClearsTheTable()
    {
        EnableArchive();
        SkippedSdk("sdk-all-1");
        SkippedSdk("sdk-all-2");
        Assert.Equal(2, Skipped());

        Assert.Equal(0, _h.Run(h => h.Forget(), "--all"));

        Assert.Equal(0, Skipped());
    }

    [Fact]
    public void ForgetProject_ClearsTheTable_AndTheSkippedSessionIsThenExcluded()
    {
        EnableArchive();
        var s = SkippedSdk("sdk-proj");
        var elsewhere = _home.Place("automated-sdk", Path.Combine(_home.Root, "work", "other"), "sdk-elsewhere");
        Backfill();
        Assert.Equal(2, Skipped());

        Assert.Equal(0, _h.Run(h => h.Forget(), "--project", "proj"));

        Assert.Equal(0, Skipped()); // every row, also that of another project
        var output = Backfill();
        Assert.Contains("excluded 1, ", output);
        Assert.Equal(0, Skipped(s.Id)); // excluded, never recorded as skipped again
        Assert.Equal(1, Skipped(elsewhere.Id)); // the other project's session is recorded again
        Assert.Equal(0, Sessions(s.Id));
    }

    // ---- unforget ----------------------------------------------------------------------------------------------------

    [Fact]
    public void UnforgetProject_ClearsTheTable()
    {
        EnableArchive();
        using (var store = _h.OpenArchive())
            store.ForgetProject("owner/gone");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        SkippedSdk("sdk-unforget-proj");

        Assert.Equal(0, _h.Run(h => h.Unforget(), "--project", "owner/gone"));

        Assert.Contains("removed", _h.Out.ToString());
        Assert.Equal(0, Skipped());
    }

    [Fact]
    public void SkippedUnderTheCutoff_IsReadAgainAfterUnforgetCutoff_AndStoredAsInteractive()
    {
        EnableArchive();
        var s = CutoffFlipSession("cut-cli");
        var raw = Iso(_home.BaseTime.AddHours(1));
        Exec($"INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '{raw}')");

        Assert.Contains("  skipped 1 automated sessions", Backfill());
        Assert.Equal(1, Skipped(s.Id));
        Assert.Equal(raw, BuiltUnderCutoff(s.Id));

        Assert.Equal(0, _h.Run(h => h.Unforget(), "--cutoff"));
        Assert.Equal(1, Skipped(s.Id)); // unforget --cutoff leaves the row; the stored cutoff makes the file be read again

        var output = Backfill();
        Assert.Contains("new 1,", output);
        Assert.DoesNotContain("automated sessions (subagent and one-shot runs)", output);
        Assert.Equal("interactive", Kind(s.Id));
        Assert.Equal(0, Skipped(s.Id));
        Assert.True(_h.Scalar("SELECT count(*) FROM tx_chunk WHERE content LIKE '%zqxcliaftercut%'") > 0);
    }

    [Fact]
    public void SkippedUnderAPruneCutoff_IsReadAgainAfterUnforgetSession_AndStoredAsInteractive()
    {
        EnableArchive();
        var s = CutoffFlipSession("pruned-cli");
        var prunedAt = Iso(_home.BaseTime.AddHours(1));
        Exec("INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) " +
             $"VALUES ('session', 'claude-code', '{s.Id}', '{prunedAt}', 1)");

        Assert.Contains("  skipped 1 automated sessions", Backfill());
        Assert.Equal(1, Skipped(s.Id));
        Assert.Equal(prunedAt, BuiltUnderCutoff(s.Id));

        Assert.Equal(0, _h.Run(h => h.Unforget(), "--session", $"claude-code:{s.Id}"));
        Assert.Contains("removed", _h.Out.ToString());
        Assert.Equal(1, Skipped(s.Id)); // unforget --session leaves the row

        var output = Backfill();
        Assert.Contains("new 1,", output);
        Assert.Equal("interactive", Kind(s.Id));
        Assert.Equal(0, Skipped(s.Id));
    }

    // ---- reproject ---------------------------------------------------------------------------------------------------

    private string MakeRepo(string name, string remoteUrl)
    {
        var repo = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, ".git", "config"),
            $"[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = {remoteUrl}\n");
        return repo;
    }

    [Fact]
    public void Reproject_AddingAnExclusion_ClearsTheTable()
    {
        EnableArchive();
        // A forgotten project whose root now derives a new spelling of the same repository: reproject adds it.
        var repo = MakeRepo("my-repo", "git@host:owner/myrepo.git");
        var roots = "[\"" + repo.Replace("\\", "\\\\") + "\"]";
        Exec("INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at) " +
             $"VALUES ('project', NULL, NULL, 'owner/my-repo', '{roots.Replace("'", "''")}', '{Iso(_home.BaseTime)}')");
        SkippedSdk("sdk-reproject");

        Assert.Equal(0, _h.Run(h => h.Reproject()));

        Assert.Contains("1 exclusions added", _h.Out.ToString());
        Assert.Equal(0, Skipped());
    }

    [Fact]
    public void Reproject_AddingNoExclusion_LeavesTheTable()
    {
        EnableArchive();
        SkippedSdk("sdk-reproject-none");

        Assert.Equal(0, _h.Run(h => h.Reproject()));

        Assert.Contains("0 exclusions added", _h.Out.ToString());
        Assert.Equal(1, Skipped());
    }
}
