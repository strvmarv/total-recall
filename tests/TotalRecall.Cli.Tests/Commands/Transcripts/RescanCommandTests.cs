using System;
using System.IO;
using TotalRecall.Cli.Commands.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Transcripts;

[Collection("ConsoleCapture")]
public sealed class RescanCommandTests : IDisposable
{
    private static readonly string Token = new FakeSecrets(31).Get("github-token");

    private readonly TranscriptsHarness _h = new();

    public void Dispose() => _h.Dispose();

    private int Rescan(params string[] args) => _h.Run(h => h.Rescan(), args);

    private const string Header =
        "claude-code session abcd1234 | project owner/repo | 2026-01-01 | interactive | dialogue | exchanges 0-0";

    private void Exec(string sql)
    {
        using var conn = _h.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Three chunks below the current version: two hold a token, one is clean; one more has no header.</summary>
    private void Seed(bool withUnparsable = false)
    {
        _h.CreateArchive();
        var s = _h.AddSession("claude-code", "s1");
        _h.AddChunk(s, Header + "\n\nUser: token " + Token);
        _h.AddChunk(s, Header + "\n\nAssistant: again " + Token, exchangeStart: 1);
        _h.AddChunk(s, Header + "\n\nUser: clean", exchangeStart: 2);
        if (withUnparsable)
            _h.AddChunk(s, "no header " + Token, exchangeStart: 3);
        Exec("UPDATE tx_chunk SET redaction_version = 0");
        Exec($"UPDATE tx_session SET title = 'title {Token}'");
    }

    [Fact]
    public void Output_CountsAndReembedLine()
    {
        Seed(withUnparsable: true);

        var code = Rescan();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("rescanned 4 chunks (2 changed), 1 titles changed", output);
        Assert.Contains("2 chunks will be embedded again in the background", output);
        Assert.Contains("1 chunks could not be read and were left as they are", output);
        Assert.Empty(_h.Prompts);
        Assert.Equal(1, _h.Scalar($"SELECT count(*) FROM tx_chunk WHERE content LIKE '%{Token}%'"));
    }

    [Fact]
    public void NothingBelowVersion_StillChecksTitles()
    {
        Seed();
        Exec($"UPDATE tx_chunk SET redaction_version = {TotalRecall.Infrastructure.Eval.SensitiveContentScanner.RedactionVersion}");

        var code = Rescan();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("rescanned 0 chunks (0 changed), 1 titles changed", output);
        Assert.DoesNotContain("embedded again", output);
        Assert.Equal(0, _h.Scalar($"SELECT count(*) FROM tx_session WHERE title LIKE '%{Token}%'"));
    }

    [Fact]
    public void BlockedCheckpoint_Exit1()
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

        var code = Rescan();

        Assert.Equal(1, code);
        Assert.Contains("rescanned 3 chunks (2 changed), 1 titles changed, but the write-ahead log could not be truncated",
            _h.Err.ToString());
        tx.Rollback();
    }

    [Fact]
    public void BlockedCheckpoint_PrintsEveryLineAndNamesTheText_ThenARepeatTruncates()
    {
        Seed(withUnparsable: true);
        using var reader = _h.Connect();
        using (var tx = reader.BeginTransaction(deferred: true))
        {
            using (var cmd = reader.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT count(*) FROM tx_chunk";
                cmd.ExecuteScalar();
            }

            Assert.Equal(1, Rescan());

            var output = _h.Out.ToString();
            Assert.Contains("rescanned 4 chunks (2 changed), 1 titles changed", output);
            Assert.Contains("2 chunks will be embedded again in the background", output);
            Assert.Contains("1 chunks could not be read and were left as they are", output);
            Assert.Contains("may still hold the text that was replaced", _h.Err.ToString());
            tx.Rollback();
        }

        // The repeat finds nothing to redact; only its checkpoint clears the old text from the log.
        Assert.Equal(0, Rescan());
        var wal = new FileInfo(_h.DbPath + "-wal");
        Assert.True(!wal.Exists || wal.Length == 0);
    }

    [Fact]
    public void UnexpectedArgument_Exit2()
    {
        Seed();

        var code = Rescan("--all");

        Assert.Equal(2, code);
        Assert.Contains("Usage: total-recall transcripts rescan", _h.Err.ToString());
        Assert.Equal(2, _h.Scalar($"SELECT count(*) FROM tx_chunk WHERE content LIKE '%{Token}%'"));
    }

    [Fact]
    public void MissingArchive_Exit0()
    {
        var code = Rescan();

        Assert.Equal(0, code);
        Assert.Contains("nothing is stored", _h.Out.ToString());
        Assert.Contains("nothing to rescan", _h.Out.ToString());
        Assert.False(File.Exists(_h.DbPath));
    }
}
