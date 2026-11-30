using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// The pi corpus (spec section 7 tests 3 and 4): every pi fixture placed under its own working directory, the forks,
/// clone, handoff and children naming <c>fork-parent</c> as their parent, one <see cref="TranscriptBackfill"/>.
/// </summary>
public sealed class PiCorpusTests : IDisposable
{
    private const string Host = PiIngestHarness.Host;

    private static readonly string[] Fixtures =
    [
        "fork-parent", "compaction", "error", "child", "child-followup", "fork", "fork-early",
        "clone", "handoff", "child-reopened", "branch", "injected", "secrets",
    ];

    private static readonly string[] Automated = ["child", "child-followup", "handoff"];

    private readonly PiIngestHarness _h = new();
    private readonly Dictionary<string, PlacedSession> _placed = new();

    public void Dispose() => _h.Dispose();

    private PiFixtureHome Home => _h.Home;
    private TranscriptTestDb Db => _h.Db;

    private void PlaceCorpus()
    {
        var parent = Home.Place("fork-parent", _h.Cwd("fork-parent"), "corpus-fork-parent");
        _placed["fork-parent"] = parent;
        foreach (var fixture in Fixtures.Skip(1))
        {
            var named = fixture is "child" or "child-followup" or "fork" or "fork-early" or "clone" or "handoff" or "child-reopened";
            _placed[fixture] = Home.Place(fixture, _h.Cwd(fixture), "corpus-" + fixture, named ? parent.Path : null);
        }
    }

    private BackfillSummary PlaceAndRun()
    {
        PlaceCorpus();
        return _h.Backfill();
    }

    private List<string> ContentsOf(string fixture) => PiIngestHarness.ContentsOf(Db, _placed[fixture].Id);

    private string AllText()
    {
        var all = new List<string>(IngestHarness.Contents(Db));
        using var conn = Db.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT coalesce(title, '') || ' ' || coalesce(cwd, '') || ' ' || coalesce(project_key, '') FROM tx_session";
        using var r = cmd.ExecuteReader();
        while (r.Read()) all.Add(r.GetString(0));
        return string.Join("\n\u0001\n", all);
    }

    [Fact]
    public void Corpus_SessionsAndChunks_PerProjectAndKind()
    {
        var summary = PlaceAndRun();

        Assert.Equal(Fixtures.Length, summary.Seen);
        Assert.Equal(Fixtures.Length, summary.New);
        Assert.Equal(0, summary.Failed + summary.Skipped + summary.Excluded + summary.Changed + summary.Retry + summary.Empty);

        var status = Db.Store.Status();
        Assert.Equal(Fixtures.Length, status.Sessions);
        Assert.Equal(summary.ChunksNew, status.Chunks);
        var expected = Fixtures
            .Select(f => (f, Automated.Contains(f) ? "automated" : "interactive"))
            .OrderBy(p => p).ToArray();
        Assert.Equal(expected, status.ByProjectAndKind.Select(r => (r.ProjectKey, r.Kind)).OrderBy(p => p).ToArray());
        Assert.All(status.ByProjectAndKind, r =>
        {
            Assert.Equal(1, r.Sessions);
            Assert.True(r.Chunks > 0);
        });
        Assert.Equal(Automated.Length, status.SessionsByKind["automated"]);
        Assert.Equal(Fixtures.Length - Automated.Length, status.SessionsByKind["interactive"]);
        Assert.Equal(Fixtures.Length, Db.Scalar($"SELECT count(*) FROM tx_session WHERE host = '{Host}'"));
    }

    [Fact]
    public void Corpus_SecondRun_AddsNothing()
    {
        var first = PlaceAndRun();
        var before = ArchiveSnapshot.Read(Db.Path, includeIds: true);

        var second = _h.Backfill();

        Assert.Equal(Fixtures.Length, second.Unchanged);
        Assert.Equal(first.Seen, second.Seen);
        Assert.Equal(0, second.New + second.Updated + second.Changed + second.Failed + second.Retry + second.Empty);
        Assert.Equal(0, second.ChunksNew + second.ChunksChanged + second.ChunksRemoved + second.ChunksUnchanged);
        IngestHarness.AssertSame(before, ArchiveSnapshot.Read(Db.Path, includeIds: true), "second run");
    }

    [Theory]
    [InlineData("zqpsuccessoutput")]   // a successful tool result
    [InlineData("zqpthinking")]
    [InlineData("zqphiddencontext")]   // custom_message, hidden
    [InlineData("zqpnotification")]    // custom_message, subagent-notification
    [InlineData("zqpotherext")]        // custom_message, another extension's visible text
    [InlineData("zqpsystemprompt")]
    [InlineData("zqpbashoutput")]
    [InlineData("zqpcustomdata")]
    [InlineData("zqpsessionname")]
    [InlineData("zqplabel")]
    [InlineData("zqpunknowntype")]
    [InlineData("zqperrortail")]       // past the 500-character cut of the error
    public void Corpus_Dropped_NotStored(string marker)
    {
        PlaceAndRun();
        Assert.NotEmpty(IngestHarness.Contents(Db));

        Assert.DoesNotContain(marker, AllText(), StringComparison.Ordinal);
    }

    [Fact]
    public void Corpus_KeptAndDropped()
    {
        PlaceAndRun();

        var error = string.Join("\n", ContentsOf("error"));
        Assert.Contains("zqpauditcheck", error);
        Assert.Contains("I will query it directly.", error);
        Assert.Contains("[bash: sqlite3 staging.db 'select count(*) from zqp_audit_log']", error);
        Assert.Contains("[read: migrations/0007_audit_log.sql]", error);
        Assert.Contains("[error: Error: no such table: zqp_audit_log", error);
        Assert.Equal(1, Db.Scalar("SELECT count(*) FROM tx_chunk c JOIN tx_session s ON s.id = c.session_id " +
                                  $"WHERE s.host_session_id = '{_placed["error"].Id}' AND c.has_error = 1"));

        var summaries = Db.Scalar("SELECT count(*) FROM tx_chunk c JOIN tx_session s ON s.id = c.session_id " +
                                  $"WHERE s.host_session_id = '{_placed["compaction"].Id}' AND c.chunk_type = 'compaction-summary' " +
                                  "AND c.content LIKE '%zqpbucketsummary%'");
        Assert.Equal(1, summaries);

        var branch = string.Join("\n", ContentsOf("branch"));
        Assert.Contains("zqpabandoned", branch);        // the abandoned branch is still something said
        Assert.Contains("zqpbranchsummary", branch);
        Assert.Equal(1, Db.Scalar("SELECT count(*) FROM tx_chunk c JOIN tx_session s ON s.id = c.session_id " +
                                  $"WHERE s.host_session_id = '{_placed["branch"].Id}' AND c.chunk_type = 'compaction-summary' " +
                                  "AND c.content LIKE '%zqpbranchsummary%'"));

        var injected = string.Join("\n", ContentsOf("injected"));
        Assert.Contains("zqpinjected", injected);
        Assert.Contains("I renamed the loader to settings-loader", injected);
        Assert.Contains("[bash: git mv src/loader.ts src/settings-loader.ts]", injected);
        Assert.DoesNotContain("zqpthinking", injected);
        Assert.DoesNotContain("zqpbashoutput", injected);
    }

    private static readonly (string Name, string Marker)[] Planted =
    [
        ("github-token", "[redacted:token]"), ("github-pat", "[redacted:token]"), ("gitlab-token", "[redacted:token]"),
        ("slack-token", "[redacted:token]"), ("openai-key", "[redacted:token]"), ("anthropic-key", "[redacted:token]"),
        ("openai-project-key", "[redacted:token]"), ("openai-svcacct-key", "[redacted:token]"),
        ("openai-admin-key", "[redacted:token]"), ("aws-key", "[redacted:token]"),
        ("private-key", "[redacted:private-key]"), ("pgp-private-key", "[redacted:private-key]"),
        ("private-key-unterminated", "[redacted:private-key]"),
        ("bearer-token", "[redacted:bearer]"), ("url-password", "[redacted:url-credentials]"),
        ("api-key-value", "[redacted:secret-assignment]"),
    ];

    [Fact]
    public void Corpus_Secrets_OnlyMarkers()
    {
        PlaceAndRun();

        foreach (var (name, marker) in Planted)
        {
            LeakScan.AssertNotStored(Db.Path, Home.Secrets.Get(name));
            LeakScan.AssertStored(Db.Path, marker);
        }

        var secrets = string.Join("\n\n", ContentsOf("secrets"));
        var title = PiIngestHarness.Col(Db, "title", _placed["secrets"].Id);
        Assert.Contains("[redacted:token]", title);
        Assert.Contains("User: I pasted credentials", secrets);
        Assert.Contains("[bash: export AWS_ID=[redacted:token]", secrets);
        Assert.Contains("[error: fatal: Authentication failed for https://deploy:[redacted:url-credentials]", secrets);
    }

    [Fact]
    public void Corpus_DeletedSource_KeepsItsChunks()
    {
        PlaceAndRun();
        var before = ArchiveSnapshot.Read(Db.Path, includeIds: true);
        foreach (var s in _placed.Values) Home.Delete(s);

        var summary = _h.Backfill();

        Assert.Equal(0, summary.Seen);
        Assert.Equal(0, summary.New + summary.Updated + summary.Changed + summary.Failed);
        Assert.Equal(Fixtures.Length, Db.Scalar("SELECT count(*) FROM tx_session"));
        IngestHarness.AssertSame(before, ArchiveSnapshot.Read(Db.Path, includeIds: true), "after deleting every source");
    }

    [Fact]
    public void Corpus_ForgottenSessionProjectAndCutoff_StayOut()
    {
        PlaceCorpus();
        foreach (var s in _placed.Values) Home.SetMtime(s, Home.BaseTime.AddSeconds(2000));
        Db.Store.ForgetSession(Host, _placed["compaction"].Id);
        Db.Store.ForgetProject("branch");

        var summary = _h.Backfill();

        Assert.Equal(2, summary.Excluded);
        Assert.Equal(Fixtures.Length - 2, summary.New);
        Assert.DoesNotContain("zqpratelimit", AllText());
        Assert.DoesNotContain("zqpslowsearch", AllText());

        Db.Store.ForgetAll(Home.BaseTime.AddDays(1));
        var after = _h.Backfill();

        Assert.Equal(Fixtures.Length, after.Excluded);
        Assert.Equal(0, after.New + after.Updated);
        Assert.Equal(0, Db.Scalar("SELECT count(*) FROM tx_session"));
        Assert.Equal(0, Db.Scalar("SELECT count(*) FROM tx_chunk"));
    }

    [Fact]
    public void Corpus_ForgettingTheParent_LeavesTheForksCopy()
    {
        // Call 3, pinned: the fork's copy of its parent's entries is the fork's record.
        PlaceAndRun();

        Db.Store.ForgetSession(Host, _placed["fork-parent"].Id);
        _h.Backfill();

        Assert.Equal(0, Db.Scalar($"SELECT count(*) FROM tx_session WHERE host_session_id = '{_placed["fork-parent"].Id}'"));
        Assert.Contains(ContentsOf("fork"), c => c.Contains("zqpdarkmode"));
        Assert.Contains(ContentsOf("clone"), c => c.Contains("zqpdarkmode"));
    }
}
