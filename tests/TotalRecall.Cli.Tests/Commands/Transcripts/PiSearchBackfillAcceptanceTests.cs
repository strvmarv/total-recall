using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using TotalRecall.Cli.Commands.Transcripts;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using Xunit.Abstractions;

namespace TotalRecall.Cli.Tests.Commands.Transcripts;

/// <summary>
/// The search acceptance queries over pi sessions (sub-spec 2026-11-27, section 7 test 6; ticket criteria 4 and 6): every
/// pi fixture is placed under its own working directory (the forks, clone, handoff and children naming
/// <c>fork-parent</c> as their parent), archived by <c>total-recall transcripts backfill --host pi</c> (its ingest and its
/// embed step, through <see cref="BackfillCommand"/>, with the real bge-small model), and then searched through
/// <see cref="TranscriptSearchService.Search"/>.
/// </summary>
[Collection("ConsoleCapture")]
public sealed class PiSearchBackfillAcceptanceTests : IDisposable
{
    private const string Host = PiAdapter.HostName;

    private static readonly string[] Fixtures =
    [
        "fork-parent", "compaction", "error", "child", "child-followup", "fork", "fork-early",
        "clone", "handoff", "child-reopened", "branch", "injected", "secrets",
    ];

    private static readonly string[] NamesParent = ["child", "child-followup", "fork", "fork-early", "clone", "handoff", "child-reopened"];

    private readonly ITestOutputHelper _output;
    private readonly TranscriptsHarness _h = new();
    private readonly PiFixtureHome _pi = new();
    private readonly Dictionary<string, PlacedSession> _placed = new();
    private IEmbedder? _searchEmbedder;

    public PiSearchBackfillAcceptanceTests(ITestOutputHelper output)
    {
        _output = output;
        _h.Interactive = false; // backfill needs no terminal
    }

    public void Dispose()
    {
        (_searchEmbedder as IDisposable)?.Dispose();
        _h.Dispose();
        _pi.Dispose();
    }

    // ---- the pi corpus through backfill ----------------------------------------------------------------------------------

    private string Cwd(string fixture) => Path.Combine(_pi.Root, "work", fixture);

    /// <summary>Turns the archive on, places every pi fixture and runs <c>backfill --host pi</c> with the real embedder.</summary>
    /// <remarks>
    /// Archived with <c>automated = "keep"</c>, so the automated children are stored; <paramref name="defaultSettings"/>
    /// leaves the key out, so they are skipped (the default).
    /// </remarks>
    private void BackfillCorpus(bool defaultSettings = false)
    {
        _h.WriteConfig(defaultSettings
            ? "[transcripts]\nenabled = true\n"
            : "[transcripts]\nenabled = true\nautomated = \"keep\"\n");
        _h.CreateArchive();
        _h.Inspector = cfg => BgeModel.Inspect(cfg);
        var parent = _pi.Place("fork-parent", Cwd("fork-parent"));
        _placed["fork-parent"] = parent;
        foreach (var fixture in Fixtures.Skip(1))
            _placed[fixture] = _pi.Place(fixture, Cwd(fixture), parentPath: NamesParent.Contains(fixture) ? parent.Path : null);

        var sw = Stopwatch.StartNew();
        var code = _h.Run(h => h.Backfill(Adapter), "--host", "pi");
        sw.Stop();

        Assert.True(code == 0, "backfill failed: " + _h.Out + _h.Err);
        Assert.Contains($"backfill pi: {Fixtures.Length} sessions seen", _h.Out.ToString(), StringComparison.Ordinal);
        var chunks = _h.Scalar("SELECT count(*) FROM tx_chunk");
        Assert.Equal(Fixtures.Length - (defaultSettings ? AutomatedFixtures.Length : 0),
            _h.Scalar("SELECT count(*) FROM tx_session WHERE host = 'pi'"));
        Assert.Equal(chunks, _h.Scalar("SELECT count(*) FROM tx_chunk WHERE embedded = 1"));
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"pi corpus: {Fixtures.Length} sessions, {chunks} chunks; backfill --host pi took {sw.Elapsed.TotalSeconds:F1} s"));
    }

    /// <summary>pi over the fixture home; Claude Code over a directory that does not exist (never asked for with --host pi).</summary>
    private ITranscriptAdapter Adapter(string host) =>
        host == BackfillCommand.Pi
            ? new PiAdapter(_pi.SessionsDir, 2)
            : new ClaudeCodeAdapter(Path.Combine(_pi.Root, "no-claude-projects"));

    private string Key(string fixture) => Host + ":" + _placed[fixture].Id;

    private string Name(string session) =>
        _placed.FirstOrDefault(p => Host + ":" + p.Value.Id == session).Key ?? session;

    private TranscriptSearchResponse Search(string query, string scope, string? sessionFixture = null, bool includeAutomated = false, int topK = 10)
    {
        _searchEmbedder ??= BgeModel.Embedder(_h.ReadEmbeddingConfig());
        var embedder = _searchEmbedder;
        var service = new TranscriptSearchService(() => new TranscriptSearchContext(
            new TranscriptLocation(_h.DbPath, IsMainDatabase: true),
            _h.ReadSettings(),
            _h.ReadStorageMode(),
            _h.ReadEmbeddingConfig(),
            embedder));
        var response = service.Search(
            new TranscriptSearchRequest(query, scope, null, sessionFixture is null ? null : Key(sessionFixture), null, includeAutomated, topK),
            CancellationToken.None);
        Assert.Null(response.Error);
        Assert.True(response.MeaningOn, "meaning is off: " + response.MeaningReason);
        _output.WriteLine($"query \"{query}\" scope={response.Scope}:");
        foreach (var hit in response.Results)
            _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {hit.Score:F3} {Name(hit.Session)} {hit.Kind} {hit.ChunkType} [{string.Join(",", hit.Via)}] {Cut(hit.Text)}"));
        return response;
    }

    private static string Cut(string text)
    {
        var line = text.Replace('\n', ' ');
        return line.Length <= 80 ? line : line[..80] + "...";
    }

    private void AssertInTopThree(TranscriptSearchResponse r, string fixture)
    {
        var key = Key(fixture);
        Assert.True(r.Results.Take(3).Any(h => h.Session == key),
            $"{fixture} is not in the top three of \"{r.Query}\": " + string.Join(" | ", r.Results.Take(3).Select(h => Name(h.Session))));
    }

    // ---- topic ---------------------------------------------------------------------------------------------------------

    [BgeModelFact]
    public void Topic_FindsTheRightPiSessionInTopThree()
    {
        BackfillCorpus();

        var r = Search("why did the search screen take so long to load", "all");

        AssertInTopThree(r, "branch");
    }

    // ---- answered only by a compaction summary -------------------------------------------------------------------------

    [BgeModelFact]
    public void CompactionSummaryOnly_Question_FindsIt()
    {
        BackfillCorpus();

        var r = Search("what refill rate and burst size did we pick for each tenant's bucket", "all");

        var hit = r.Results.Take(3).FirstOrDefault(h => h.Session == Key("compaction") && h.ChunkType == "compaction-summary");
        Assert.True(hit is not null, "the compaction summary is not in the top three");
        Assert.Contains("burst of forty", hit!.Text, StringComparison.Ordinal);
    }

    // ---- an exact error string -----------------------------------------------------------------------------------------

    [BgeModelFact]
    public void ExactErrorString_FindsTheErrorSession()
    {
        BackfillCorpus();

        var r = Search("no such table: zqp_audit_log", "all");

        var hit = r.Results.Take(3).FirstOrDefault(h => h.Session == Key("error") && h.Via.Contains("phrase"));
        Assert.True(hit is not null, "no phrase hit of the error session in the top three");
        Assert.True(hit!.HasError);
        Assert.Contains("Error: no such table: zqp_audit_log", hit.Text, StringComparison.Ordinal);
    }

    // ---- a session-scope paraphrase ------------------------------------------------------------------------------------

    [BgeModelFact]
    public void SessionScopeParaphrase_FindsIt()
    {
        BackfillCorpus();

        var r = Search("how do we tell a client to back off when it sends too much", "session", sessionFixture: "compaction");

        Assert.Equal("session", r.Scope);
        Assert.NotEmpty(r.Results);
        Assert.All(r.Results, h => Assert.Equal(Key("compaction"), h.Session));
        Assert.Contains(r.Results.Take(3), h => h.Text.Contains("Retry-After", StringComparison.Ordinal) && h.Via.Contains("meaning"));
    }

    // ---- a subagent child ----------------------------------------------------------------------------------------------

    private static readonly string[] AutomatedFixtures = ["child", "child-followup", "handoff"];

    [BgeModelFact]
    public void Child_DefaultSettings_NotArchived_NotFoundEvenWithFlag()
    {
        BackfillCorpus(defaultSettings: true);
        const string query = "which sentences of the release changelog are unclear";
        var automated = AutomatedFixtures.Select(Key).ToArray();
        Assert.Equal(AutomatedFixtures.Length, _h.Scalar("SELECT count(*) FROM tx_skipped WHERE host = 'pi'"));

        var with = Search(query, "all", includeAutomated: true, topK: 50);
        Assert.DoesNotContain(with.Results, h => automated.Contains(h.Session));
        Assert.All(with.Results, h => Assert.Equal("interactive", h.Kind));
    }

    [BgeModelFact]
    public void Child_OnlyWithIncludeAutomated()
    {
        BackfillCorpus();
        const string query = "which sentences of the release changelog are unclear";
        string[] automated = [Key("child"), Key("child-followup"), Key("handoff")];

        var without = Search(query, "all", topK: 50);
        Assert.NotEmpty(without.Results);
        Assert.DoesNotContain(without.Results, h => automated.Contains(h.Session));
        Assert.All(without.Results, h => Assert.Equal("interactive", h.Kind));

        var with = Search(query, "all", includeAutomated: true);
        AssertInTopThree(with, "child");
        Assert.Equal("automated", with.Results.First(h => h.Session == Key("child")).Kind);
    }
}
