using System;
using System.IO;
using TotalRecall.Cli.Commands.Transcripts;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Transcripts;

[Collection("ConsoleCapture")]
public sealed class ReprojectCommandTests : IDisposable
{
    private readonly TranscriptsHarness _h = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-reproject-cli-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _h.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private int Reproject(params string[] args) => _h.Run(h => h.Reproject(), args);

    private static string Header(string key) =>
        $"claude-code session abcd1234 | project {key} | 2026-01-01 | interactive | dialogue | exchanges 0-0";

    private void Exec(string sql)
    {
        using var conn = _h.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string MakeRepo(string name, string remoteUrl)
    {
        var repo = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, ".git", "config"),
            $"[core]\n\trepositoryformatversion = 0\n[remote \"origin\"]\n\turl = {remoteUrl}\n");
        return repo;
    }

    /// <summary>One session whose directory is now a repository (moved, 2 chunks), one of an unknown host, one with no cwd.</summary>
    private void Seed()
    {
        _h.CreateArchive();
        var repo = MakeRepo("app", "git@host:acme/app.git");
        var moved = _h.AddSession("claude-code", "s1", cwd: repo);
        _h.AddChunk(moved, Header("owner/repo") + "\n\nUser: one");
        _h.AddChunk(moved, Header("owner/repo") + "\n\nUser: two", exchangeStart: 1);
        var unknown = _h.AddSession("other-host", "s2");
        _h.AddChunk(unknown, Header("owner/repo") + "\n\nUser: three");
        var stays = _h.AddSession("claude-code", "s3");
        _h.AddChunk(stays, Header("owner/repo") + "\n\nUser: four");
    }

    [Fact]
    public void Output_Counts()
    {
        Seed();

        var code = Reproject();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains(
            "reprojected 3 sessions (1 moved, 0 left), 2 chunks will be embedded again in the background, 0 exclusions added",
            output);
        Assert.Contains("1 sessions were skipped (unknown host or a failed derivation)", output);
        Assert.DoesNotContain("forgotten project", output);
        Assert.Empty(_h.Prompts);
        Assert.Equal(2, _h.Scalar("SELECT count(*) FROM tx_chunk WHERE content LIKE '%| project acme/app |%'"));
        Assert.Equal(1, _h.Scalar("SELECT count(*) FROM tx_session WHERE project_key = 'acme/app'"));
    }

    [Fact]
    public void LineBreakKey_HasItsOwnLine()
    {
        if (OperatingSystem.IsWindows())
            return; // Windows allows no line break in a folder name.
        _h.CreateArchive();
        var folder = Path.Combine(_root, "two\nlines");
        Directory.CreateDirectory(folder);
        var s = _h.AddSession("claude-code", "s1", cwd: folder);
        Exec("UPDATE tx_session SET project_key_source = 'path'");
        _h.AddChunk(s, Header("owner/repo") + "\n\nUser: one");

        Assert.Equal(0, Reproject());
        var output = _h.Out.ToString();
        Assert.Contains(
            "1 sessions were not moved: their new project key holds a line break, which a chunk header cannot carry", output);
        Assert.DoesNotContain("unknown host or a failed derivation", output);
    }

    [Fact]
    public void LeftLine()
    {
        _h.CreateArchive();
        var s = _h.AddSession("claude-code", "s1");
        _h.AddChunk(s, Header("owner/repo") + "\n\nUser: one");
        Exec("INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at) " +
             "VALUES ('project', NULL, NULL, 'owner/repo', NULL, '2026-01-01T00:00:00.0000000Z')");

        var code = Reproject();

        Assert.Equal(0, code);
        var output = _h.Out.ToString();
        Assert.Contains("reprojected 1 sessions (0 moved, 1 left), 0 chunks will be embedded again in the background, 0 exclusions added", output);
        Assert.Contains(
            "1 sessions belong to a forgotten project and were left; forget them with 'transcripts forget --session'", output);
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

        var code = Reproject();

        Assert.Equal(1, code);
        Assert.Contains("reprojected 3 sessions (1 moved, 0 left)", _h.Err.ToString());
        Assert.Contains("but the write-ahead log could not be truncated", _h.Err.ToString());
        Assert.Contains("may still hold the old headers", _h.Err.ToString());
        Assert.Contains("reprojected 3 sessions (1 moved, 0 left)", _h.Out.ToString());
        Assert.Contains("1 sessions were skipped (unknown host or a failed derivation)", _h.Out.ToString());
        tx.Rollback();
    }

    [Fact]
    public void BlockedCheckpoint_PrintsTheLeftLineFirst()
    {
        _h.CreateArchive();
        var s = _h.AddSession("claude-code", "s1");
        _h.AddChunk(s, Header("owner/repo") + "\n\nUser: one");
        Exec("INSERT INTO tx_forgotten (kind, host, host_session_id, project_key, roots, at) " +
             "VALUES ('project', NULL, NULL, 'owner/repo', NULL, '2026-01-01T00:00:00.0000000Z')");
        using var reader = _h.Connect();
        using var tx = reader.BeginTransaction(deferred: true);
        using (var cmd = reader.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT count(*) FROM tx_chunk";
            cmd.ExecuteScalar();
        }
        // A frame written after the snapshot keeps the log from being truncated, though reproject moves nothing.
        Exec("UPDATE tx_session SET title = 'later'");

        Assert.Equal(1, Reproject());
        Assert.Contains("1 sessions belong to a forgotten project and were left", _h.Out.ToString());
        tx.Rollback();
    }

    [Fact]
    public void UnexpectedArgument_Exit2()
    {
        Seed();

        var code = Reproject("--all");

        Assert.Equal(2, code);
        Assert.Contains("Usage: total-recall transcripts reproject", _h.Err.ToString());
        Assert.Equal(0, _h.Scalar("SELECT count(*) FROM tx_session WHERE project_key = 'acme/app'"));
    }

    [Fact]
    public void MissingArchive_Exit0()
    {
        var code = Reproject();

        Assert.Equal(0, code);
        Assert.Contains("nothing to reproject", _h.Out.ToString());
        Assert.False(File.Exists(_h.DbPath));
    }
}
