using System;
using System.Globalization;
using System.IO;
using System.Linq;
using TotalRecall.Cli.Commands.Transcripts;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Transcripts;

[Collection("ConsoleCapture")]
public sealed class PruneCommandTests : IDisposable
{
    private readonly TranscriptsHarness _h = new();

    public void Dispose() => _h.Dispose();

    private int Prune(params string[] args) => _h.Run(h => h.Prune(), args);

    private DateTimeOffset Now => _h.Time.GetUtcNow();

    private long Session(string id, DateTimeOffset ended, string kind = "interactive")
    {
        var row = _h.AddSession("claude-code", id, kind: kind);
        using var conn = _h.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE tx_session SET ended_at = $e WHERE id = $id";
        cmd.Parameters.AddWithValue("$e",
            ended.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$id", row);
        cmd.ExecuteNonQuery();
        return row;
    }

    /// <summary>Two old sessions (one interactive, one automated) with 5 chunks, one recent session with 1.</summary>
    private void Seed()
    {
        _h.CreateArchive();
        var a = Session("old-a", Now.AddDays(-40));
        var b = Session("old-b", Now.AddDays(-50), kind: "automated");
        var c = Session("recent", Now.AddDays(-1));
        _h.AddChunk(a, "a0");
        _h.AddChunk(a, "a1", exchangeStart: 1);
        _h.AddChunk(a, "a2", exchangeStart: 2);
        _h.AddChunk(b, "b0");
        _h.AddChunk(b, "b1", exchangeStart: 1);
        _h.AddChunk(c, "c0");
    }

    [Fact]
    public void NoTerminal_Exit2_NothingRemoved()
    {
        Seed();
        _h.Interactive = false;

        var code = Prune("--older-than", "30d");

        Assert.Equal(2, code);
        Assert.Contains("must be run in a terminal", _h.Err.ToString());
        Assert.Empty(_h.Prompts);
        Assert.Equal(3, _h.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void Declined_Exit0_NothingRemoved()
    {
        Seed();
        _h.Answer = false;

        var code = Prune("--older-than", "30d");

        Assert.Equal(0, code);
        Assert.Equal("This cannot be undone. Continue?", Assert.Single(_h.Prompts));
        Assert.Contains("aborted; nothing was changed", _h.Out.ToString());
        Assert.Equal(3, _h.Scalar("SELECT count(*) FROM tx_session"));
        Assert.Equal(6, _h.Scalar("SELECT count(*) FROM tx_chunk"));
        Assert.Equal(0, _h.Scalar("SELECT count(*) FROM tx_forgotten"));
    }

    [Fact]
    public void Confirmed_RemovesAndPrintsCounts()
    {
        Seed();

        var code = Prune("--older-than", "30d");

        Assert.Equal(0, code);
        var shown = Assert.Single(_h.OutputAtPrompt);
        Assert.Contains("would remove 2 sessions (5 chunks) whose last activity is before ", shown);
        Assert.Contains("1 of them are interactive", shown);
        Assert.Contains("removed 2 sessions (5 chunks)", _h.Out.ToString());
        Assert.Equal(1, _h.Scalar("SELECT count(*) FROM tx_session"));
        Assert.Equal(1, _h.Scalar("SELECT count(*) FROM tx_chunk"));
        Assert.Equal(2, _h.Scalar("SELECT count(*) FROM tx_forgotten WHERE kind = 'session' AND pruned = 1"));
    }

    [Theory]
    [InlineData]
    [InlineData("--older-than")]
    [InlineData("--older-than", "0d")]
    [InlineData("--older-than", "5h")]
    [InlineData("--older-than", "10000d")]
    [InlineData("--older-than", "30d", "extra")]
    [InlineData("30d")]
    [InlineData("--newer-than", "30d")]
    public void InvalidAge_Exit2(params string[] args)
    {
        Seed();

        var code = Prune(args);

        Assert.Equal(2, code);
        Assert.Contains("Usage: total-recall transcripts prune --older-than <age>", _h.Err.ToString());
        Assert.Empty(_h.Prompts);
        Assert.Equal(3, _h.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Theory]
    [InlineData("0d")]
    [InlineData("5h")]
    [InlineData("10000d")]
    public void InvalidAge_NamesTheAgeAndTheUnits(string age)
    {
        Assert.Equal(2, Prune("--older-than", age));
        Assert.Contains($"invalid age '{age}'; use <n>d, <n>w, <n>m or <n>y", _h.Err.ToString());
    }

    [Fact]
    public void NothingOlder_SaysNothingToPrune_Exit0()
    {
        Seed();

        var code = Prune("--older-than", "1y");

        Assert.Equal(0, code);
        Assert.Contains("nothing to prune", _h.Out.ToString());
        Assert.Empty(_h.Prompts);
        Assert.Equal(3, _h.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void MissingArchive_SaysNothingStored_Exit0()
    {
        var code = Prune("--older-than", "30d");

        Assert.Equal(0, code);
        Assert.Contains("nothing is stored", _h.Out.ToString());
        Assert.Contains("nothing to prune", _h.Out.ToString());
        Assert.Empty(_h.Prompts);
        Assert.False(File.Exists(_h.DbPath));
    }

    [Fact]
    public void WalBlocked_WarnsAndExits1()
    {
        Seed();
        using var reader = _h.Connect();
        using var tx = reader.BeginTransaction(deferred: true);
        using (var cmd = reader.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT count(*) FROM tx_chunk";
            cmd.ExecuteScalar(); // a read snapshot that blocks the truncating checkpoint
        }

        var code = Prune("--older-than", "30d");

        Assert.Equal(1, code);
        Assert.Contains("removed 2 sessions (5 chunks), but the write-ahead log could not be truncated", _h.Err.ToString());
        Assert.DoesNotContain("removed", _h.Out.ToString());
        tx.Rollback();
        Assert.Equal(1, _h.Scalar("SELECT count(*) FROM tx_session"));
    }

    [Fact]
    public void PrintedIso_EqualsStoredAt()
    {
        Seed();

        Assert.Equal(0, Prune("--older-than", "4w"));

        const string marker = "whose last activity is before ";
        var line = _h.Out.ToString().Split('\n').Single(l => l.Contains(marker, StringComparison.Ordinal)).TrimEnd('\r');
        var iso = line[(line.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];
        Assert.Equal(_h.Time.GetUtcNow().AddDays(-28).UtcDateTime.ToString("o", CultureInfo.InvariantCulture), iso);
        using var conn = _h.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT at FROM tx_forgotten WHERE pruned = 1";
        Assert.Equal(iso, cmd.ExecuteScalar() as string);
    }

    [Fact]
    public void TheCommand_IsInTheTranscriptsGroup_AndVisible()
    {
        var command = new PruneCommand();
        Assert.Equal("prune", command.Name);
        Assert.Equal("transcripts", command.Group);
        Assert.False(command.Hidden);
    }
}
