using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TotalRecall.Cli;
using Xunit;

namespace TotalRecall.Cli.Tests;

/// <summary>The <c>Hidden</c> mechanism, and the sync group in help.</summary>
[Collection("ConsoleCapture")]
public sealed class HiddenCommandTests : IDisposable
{
    private readonly TextWriter _origOut = Console.Out;
    private readonly TextWriter _origErr = Console.Error;

    public void Dispose()
    {
        CliApp.SetRegistryForTestsInternal(null);
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
    }

    private static readonly string[] SyncVerbs = ["init", "join", "now", "leave", "status", "unblock", "review"];

    private sealed class Stub(string name, string? group, bool hidden = false) : ICliCommand
    {
        public string Name { get; } = name;
        public string? Group { get; } = group;
        public string Description => "a stub command";
        public Task<int> RunAsync(string[] args) => Task.FromResult(0);
        // `Hidden` is not declared for the visible stub: the interface's default member answers false
        public bool Hidden { get; } = hidden;
    }

    private sealed class PlainStub : ICliCommand
    {
        public string Name => "plainstub";
        public string? Group => null;
        public string Description => "an implementer that predates Hidden";
        public Task<int> RunAsync(string[] args) => Task.FromResult(0);
    }

    private static async Task<(int Code, string Out, string Err)> Capture(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        Console.SetOut(o);
        Console.SetError(e);
        var code = await CliApp.RunAsync(args);
        return (code, o.ToString(), e.ToString());
    }

    private static string WithoutVersionLine(string help) =>
        string.Join("\n", help.Replace("\r\n", "\n").Split('\n').Skip(1));

    [Fact]
    public async Task TopLevelHelp_ListsTheSyncGroup()
    {
        var real = CliApp.GetRegistryForTestsInternal();
        Assert.Contains(real, c => c.Group == "sync");
        var withSync = await Capture("--help");

        CliApp.SetRegistryForTestsInternal(real.Where(c => c.Group != "sync").ToList());
        var without = await Capture("--help");

        Assert.Equal(0, withSync.Code);
        Assert.Contains("sync", withSync.Out);
        Assert.NotEqual(WithoutVersionLine(without.Out), WithoutVersionLine(withSync.Out));
    }

    [Fact]
    public async Task TheGroupHelp_ListsTheSevenCommands_AndEachAnswersItsOwnHelp()
    {
        var group = await Capture("sync", "--help");
        Assert.Equal(0, group.Code);
        foreach (var verb in SyncVerbs)
            Assert.Contains(verb, group.Out);

        foreach (var verb in SyncVerbs)
        {
            var help = await Capture("sync", verb, "--help");
            Assert.Equal(0, help.Code);
            Assert.Contains($"total-recall sync {verb}", help.Out);
        }
    }

    [Fact]
    public async Task ACommandWithoutHidden_StillCompilesAndIsListed()
    {
        CliApp.SetRegistryForTestsInternal([new PlainStub(), new Stub("shown", "grp")]);
        var help = await Capture("--help");
        Assert.Contains("plainstub", help.Out);
        Assert.Contains("grp", help.Out);
    }

    [Fact]
    public async Task HiddenCommands_AreLeftOutOfTheTopLevelHelp_AndAGroupOfOnlyHiddenCommandsToo()
    {
        CliApp.SetRegistryForTestsInternal(
        [
            new Stub("secret", null, hidden: true),
            new Stub("covert", "hush", hidden: true),
            new Stub("covert2", "hush", hidden: true),
            new Stub("open", null),
        ]);

        var help = await Capture("--help");

        Assert.DoesNotContain("secret", help.Out);
        Assert.DoesNotContain("hush", help.Out);
        Assert.DoesNotContain("covert", help.Out);
        Assert.Contains("open", help.Out);
        // a hidden command still dispatches and its group still has help
        Assert.Equal(0, (await Capture("secret")).Code);
        var group = await Capture("hush", "--help");
        Assert.Contains("covert", group.Out);
    }
}
