using System;
using System.IO;
using TotalRecall.Cli.Commands;
using TotalRecall.Infrastructure.Transcripts;
using TotalRecall.TestSupport.Transcripts;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Transcripts;

/// <summary>Every command that creates or changes the archive upgrades an older one; <c>status</c> does not.</summary>
[Collection("ConsoleCapture")]
public sealed class OlderArchiveCommandTests : IDisposable
{
    private readonly TranscriptsHarness _h = new();

    public void Dispose() => _h.Dispose();

    // Version 5 only adds tx_skipped, so dropping it and its row leaves a real version 4 archive.
    private void CreateOlderArchive()
    {
        _h.CreateArchive();
        using var conn = _h.Connect();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DROP TABLE tx_skipped; DELETE FROM tx_schema_version WHERE version = 5";
        cmd.ExecuteNonQuery();
    }

    private long Version() => _h.Scalar("SELECT max(version) FROM tx_schema_version");

    [Theory]
    [InlineData("enable")]
    [InlineData("backfill", "--no-embed")]
    [InlineData("embed")]
    [InlineData("forget", "--all")]
    [InlineData("unforget", "--cutoff")]
    [InlineData("prune", "--older-than", "30d")]
    [InlineData("rescan")]
    [InlineData("reproject")]
    public void AChangingCommand_UpgradesAnOlderArchive(string command, params string[] args)
    {
        CreateOlderArchive();
        _h.WriteConfig("[transcripts]\nenabled = true\n");
        var nowhere = Path.Combine(Path.GetTempPath(), "tr-none-" + Guid.NewGuid().ToString("N"));
        ICliCommand Build(TranscriptsHarness h) => command switch
        {
            "enable" => h.Enable(),
            "backfill" => h.Backfill(_ => new PiAdapter(nowhere, 2)),
            "embed" => h.Embed(),
            "forget" => h.Forget(),
            "unforget" => h.Unforget(),
            "prune" => h.Prune(),
            "rescan" => h.Rescan(),
            _ => h.Reproject(),
        };

        var code = _h.Run(Build, args);

        Assert.True(code == 0, _h.Out.ToString() + _h.Err);
        Assert.Equal(5, Version());
    }
}
