using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Cli;
using TotalRecall.Cli.Commands.Sync;
using TotalRecall.Cli.Tests.Commands;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Tests.GitSync;
using Xunit;

namespace TotalRecall.Cli.Tests.Commands.Sync;

/// <summary><c>sync doctor</c> (#401): the command around <c>SyncDoctor</c>, whose checks are tested with it.</summary>
[Collection("ConsoleCapture")]
public sealed class DoctorCommandTests : SyncCommandRig
{
    private static readonly string[] Fields =
    [
        "status", "command", "next", "message", "git", "gh", "mode", "join", "host", "repository", "auth", "lock", "clone",
    ];

    private static void UseDoctor(IGhClient? gh = null, CancellationToken? token = null) =>
        CliApp.SetRegistryForTestsInternal(CliApp.GetRegistryForTestsInternal()
            .Select(c => c is DoctorCommand
                ? new DoctorCommand(token) { Adjust = env => env with { Gh = () => gh } }
                : c)
            .ToList());

    private JsonElement JsonOf()
    {
        var lines = Out.Replace("\r\n", "\n").Split('\n');
        Assert.True(lines.Length == 2 && lines[1].Length == 0, $"not one line: {Out}\nerr: {Err}");
        return JsonDocument.Parse(lines[0]).RootElement.Clone();
    }

    private static string[] Names(JsonElement element) => [.. element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    private static string? Text(JsonElement element, string name) => element.GetProperty(name).GetString();

    [GitAvailableFact]
    public async Task Doctor_OnAFreshMachine_SaysNoGh_ExitZero_AndCreatesNothing()
    {
        UseDoctor();

        Assert.Equal(0, await Run("doctor", "--json"));

        var json = JsonOf();
        Assert.Equal("no-gh", Text(json, "status"));
        Assert.Equal("doctor", Text(json, "command"));
        Assert.Equal(Fields.Order(StringComparer.Ordinal), Names(json));
        Assert.False(json.GetProperty("gh").GetProperty("found").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("repository").GetProperty("address").ValueKind);
        Assert.True(json.GetProperty("repository").GetProperty("exists").TryGetProperty("unknown", out _));
        Assert.False(Directory.Exists(DataDir));
    }

    [GitAvailableFact]
    public async Task Doctor_WhenJoined_IsOk_WithEveryField()
    {
        var remote = MakeBareRepository();
        Assert.Equal(0, await Run("init", "--url", remote));
        UseDoctor(new FakeGh());

        Assert.Equal(0, await Run("doctor", "--json"));

        var json = JsonOf();
        Assert.Equal("ok", Text(json, "status"));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("next").ValueKind);
        Assert.Equal(Fields.Order(StringComparer.Ordinal), Names(json));
        var git = json.GetProperty("git");
        Assert.True(git.GetProperty("found").GetBoolean());
        Assert.Matches(@"^\d+\.\d+$", Text(git, "version"));
        var gh = json.GetProperty("gh");
        Assert.Equal(["account", "found", "protocol", "signedIn"], Names(gh));
        Assert.True(gh.GetProperty("signedIn").GetBoolean());
        Assert.Equal("acct", Text(gh, "account"));
        Assert.Equal("https", Text(gh, "protocol"));
        Assert.Equal("git", Text(json, "mode"));
        Assert.Equal("joined", Text(json, "join"));
        Assert.Equal("matches", Text(json, "host"));
        var repository = json.GetProperty("repository");
        Assert.Equal(["address", "empty", "exists", "manifest", "source", "visibility"], Names(repository));
        Assert.Equal(SyncSetup.displayRemote(remote), Text(repository, "address"));
        Assert.Equal("configured", Text(repository, "source"));
        Assert.True(repository.GetProperty("exists").GetBoolean());
        Assert.False(repository.GetProperty("empty").GetBoolean());
        Assert.True(repository.GetProperty("visibility").TryGetProperty("unknown", out _));
        Assert.True(repository.GetProperty("manifest").GetProperty("present").GetBoolean());
        Assert.Equal(1, repository.GetProperty("manifest").GetProperty("format").GetInt32());
        Assert.Equal("ok", Text(json, "auth"));
        Assert.Equal("free", Text(json, "lock"));
        Assert.Equal("present", Text(json, "clone"));
    }

    [GitAvailableFact]
    public async Task Doctor_Text_EndsWithStatusAndNext()
    {
        UseDoctor();

        Assert.Equal(0, await Run("doctor"));

        var lines = Out.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        Assert.Equal("status: no-gh", lines[^2]);
        Assert.StartsWith("next: ", lines[^1]);
        Assert.Equal("", Err);
    }

    [Theory]
    [InlineData("--name")]
    [InlineData("--name", "a", "--name", "b")]
    [InlineData("--name", "SECRET/x")]
    [InlineData("--name", "--json")]
    [InlineData("SECRET")]
    public async Task Doctor_UsageErrors(params string[] args)
    {
        UseDoctor();

        Assert.Equal(2, await Run(["doctor", .. args]));

        Assert.Contains("Usage: total-recall sync doctor", Err);
        Assert.DoesNotContain("SECRET", Out + Err);
        Assert.False(Directory.Exists(DataDir));
    }

    [GitAvailableFact]
    public async Task Doctor_Name_ChoosesTheRepository()
    {
        UseDoctor();

        Assert.Equal(0, await Run("doctor", "--name", "notes.git", "--json"));

        Assert.Equal("name", Text(JsonOf().GetProperty("repository"), "source"));
    }

    [Fact]
    public async Task Doctor_Cancelled_IsCancelled_ExitOne()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        UseDoctor(token: cancel.Token);

        Assert.Equal(1, await Run("doctor", "--json"));

        var json = JsonOf();
        Assert.Equal("cancelled", Text(json, "status"));
        Assert.Equal(Fields.Order(StringComparer.Ordinal), Names(json));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("git").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Doctor_WithAConfiguredCredential_NeverWritesIt(bool json)
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(ConfigPath, "[git_sync]\nremote = \"https://user:pw-secret@example.invalid/r\"\n");
        UseDoctor();

        Assert.Equal(0, await Run(json ? ["doctor", "--json"] : ["doctor"]));

        Assert.DoesNotContain("pw-secret", Out + Err);
    }
}
