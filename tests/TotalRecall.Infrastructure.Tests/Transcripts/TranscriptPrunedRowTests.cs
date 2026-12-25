using System.Linq;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>What a pruned <c>tx_forgotten</c> session row means (sub-spec call 1, section 7). Rows are written by SQL.</summary>
public sealed class TranscriptPrunedRowTests
{
    private const string Cutoff = "2026-05-01T00:00:00.0000000Z";

    private static void Pruned(TranscriptTestDb db, string host, string id, string at = Cutoff) =>
        Session(db, host, id, at, pruned: 1);

    private static void Forgotten(TranscriptTestDb db, string host, string id) =>
        Session(db, host, id, "2026-06-01T00:00:00.0000000Z", pruned: 0);

    private static void Session(TranscriptTestDb db, string host, string id, string at, int pruned)
    {
        using var conn = db.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO tx_forgotten (kind, host, host_session_id, at, pruned) VALUES ('session', $h, $i, $a, $p)";
        cmd.Parameters.AddWithValue("$h", host);
        cmd.Parameters.AddWithValue("$i", id);
        cmd.Parameters.AddWithValue("$a", at);
        cmd.Parameters.AddWithValue("$p", pruned);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void IsExcluded_PrunedRow_False_ForgottenRow_True()
    {
        using var db = new TranscriptTestDb();
        Pruned(db, "pi", "pruned-one");
        Forgotten(db, "pi", "forgotten-one");

        Assert.False(db.Store.IsExcluded("pi", "pruned-one", null, null));
        Assert.True(db.Store.IsExcluded("pi", "forgotten-one", null, null));
    }

    [Fact]
    public void SessionCutoff_PrunedRowOnly()
    {
        using var db = new TranscriptTestDb();
        Pruned(db, "pi", "pruned-one");
        Forgotten(db, "pi", "forgotten-one");

        Assert.Equal(Cutoff, db.Store.SessionCutoff("pi", "pruned-one"));
        Assert.Null(db.Store.SessionCutoff("pi", "forgotten-one"));
        Assert.Null(db.Store.SessionCutoff("pi", "no-row"));
        Assert.Null(db.Store.SessionCutoff("claude-code", "pruned-one"));
    }

    [Fact]
    public void EffectiveCutoff_IsTheLaterOfGlobalAndSession()
    {
        using var db = new TranscriptTestDb();
        Assert.Null(db.Store.EffectiveCutoff("pi", "s1"));
        Pruned(db, "pi", "s1");
        Assert.Equal(Cutoff, db.Store.EffectiveCutoff("pi", "s1")!.Raw);

        db.Exec("INSERT INTO tx_state (key, value) VALUES ('ingest_not_before', '2026-04-01T00:00:00.0000000Z')");
        Assert.Equal(Cutoff, db.Store.EffectiveCutoff("pi", "s1")!.Raw);
        Assert.Equal("2026-04-01T00:00:00.0000000Z", db.Store.EffectiveCutoff("pi", "other")!.Raw);

        db.Exec("UPDATE tx_state SET value = '2026-05-02T00:00:00.0000000Z' WHERE key = 'ingest_not_before'");
        Assert.Equal("2026-05-02T00:00:00.0000000Z", db.Store.EffectiveCutoff("pi", "s1")!.Raw);
    }

    [Fact]
    public void ForgetSession_OverPrunedRow_SetsPrunedZero()
    {
        using var db = new TranscriptTestDb();
        Pruned(db, "pi", "s1");

        db.Store.ForgetSession("pi", "s1");

        Assert.Equal(1, db.Scalar("SELECT count(*) FROM tx_forgotten WHERE kind = 'session' AND host = 'pi' AND host_session_id = 's1'"));
        Assert.Equal(0, db.Scalar("SELECT pruned FROM tx_forgotten WHERE host = 'pi' AND host_session_id = 's1'"));
        Assert.True(db.Store.IsExcluded("pi", "s1", null, null));
        Assert.Null(db.Store.SessionCutoff("pi", "s1"));
    }

    [Fact]
    public void UnforgetSession_RemovesPrunedRow()
    {
        using var db = new TranscriptTestDb();
        Pruned(db, "pi", "s1");

        Assert.True(db.Store.UnforgetSession("pi", "s1"));

        Assert.Equal(0, db.Scalar("SELECT count(*) FROM tx_forgotten"));
        Assert.Null(db.Store.SessionCutoff("pi", "s1"));
    }

    [Fact]
    public void Status_ForgottenExcludesPruned_PrunedCounted()
    {
        using var db = new TranscriptTestDb();
        Pruned(db, "pi", "pruned-one");
        Pruned(db, "pi", "pruned-two");
        Forgotten(db, "pi", "forgotten-one");

        var status = db.Store.Status();

        Assert.Equal(new[] { "forgotten-one" }, status.ForgottenSessions.Select(f => f.HostSessionId).ToArray());
        Assert.Equal(2, status.PrunedSessions);
        Assert.Equal(5, status.SchemaVersion);
    }
}
