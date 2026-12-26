// Plan 5 Task 5.1 (pivot) — in-process smoke tests for the hand-rolled
// CliApp dispatcher. Captures stdout via Console.SetOut + StringWriter, with
// a try/finally to restore the original writer. The dispatcher uses
// Spectre.Console.AnsiConsole.WriteLine for output; AnsiConsole honors
// whatever Console.Out is set to at call time (it does not cache a writer at
// type init), so capture is reliable in-process.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using TotalRecall.Cli;
using Xunit;

namespace TotalRecall.Cli.Tests;

[Collection("ConsoleCapture")]
public class CliAppTests
{
    private sealed class CapturedRun
    {
        public int ExitCode { get; init; }
        public string StdOut { get; init; } = "";
        public string StdErr { get; init; } = "";
    }

    private static CapturedRun Capture(Func<int> run)
    {
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        try
        {
            Console.SetOut(outWriter);
            Console.SetError(errWriter);
            var code = run();
            return new CapturedRun
            {
                ExitCode = code,
                StdOut = outWriter.ToString(),
                StdErr = errWriter.ToString(),
            };
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

    private sealed class BadPathCommand : ICliCommand
    {
        public string Name => "bad-path";
        public string? Group => null;
        public string Description => "throws for a path setting";
        public Task<int> RunAsync(string[] args) =>
            throw new TotalRecall.Infrastructure.Config.SqliteDbPathException("TOTAL_RECALL_HOME is unusable");
    }

    [Fact]
    public void Run_ACommandThatRefusesAPathSetting_PrintsTheMessageAndExitsOne()
    {
        CliApp.SetRegistryForTestsInternal(new ICliCommand[] { new BadPathCommand() });
        try
        {
            var result = Capture(() => CliApp.Run(new[] { "bad-path" }));

            Assert.Equal(1, result.ExitCode);
            Assert.Equal("total-recall: TOTAL_RECALL_HOME is unusable" + Environment.NewLine, result.StdErr);
        }
        finally
        {
            CliApp.SetRegistryForTestsInternal(null);
        }
    }

    [Fact]
    public void Run_Version_ReturnsZero()
    {
        // The --version path intentionally writes via Spectre.Console's
        // AnsiConsole so every AOT publish smoke-tests the rendering
        // dependency from Main. AnsiConsole caches Console.Out at its first
        // call, which makes in-process stdout capture unreliable across
        // tests, so we only assert the exit code here. The AOT-binary smoke
        // test (see the Task 5.1 report) exercises the actual stdout.
        var result = Capture(() => CliApp.Run(new[] { "--version" }));
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void Run_Help_ReturnsZero_AndOutputContainsAppName()
    {
        var result = Capture(() => CliApp.Run(new[] { "--help" }));
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("total-recall", result.StdOut);
        // Task 5.2 registered the `migrate` leaf command.
        Assert.Contains("migrate", result.StdOut);
    }

    [Fact]
    public void MemoryExportHelp_ListsOptions()
    {
        var result = Capture(() => CliApp.Run(new[] { "memory", "export", "--help" }));
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--tiers", result.StdOut);
        Assert.Contains("--types", result.StdOut);
        Assert.Contains("--out", result.StdOut);
        Assert.Contains("--pretty", result.StdOut);
    }

    [Fact]
    public void MemoryImportHelp_ListsOptions()
    {
        var result = Capture(() => CliApp.Run(new[] { "memory", "import", "--help" }));
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("<path>", result.StdOut);
        Assert.Contains("--dry-run", result.StdOut);
    }

    [Theory]
    [InlineData("export")]
    [InlineData("import")]
    public void MemoryHelp_PrintsOneUsageLine(string verb)
    {
        var result = Capture(() => CliApp.Run(new[] { "memory", verb, "--help" }));
        var line = Assert.Single(result.StdOut.Split('\n'), l => l.StartsWith("Usage:", StringComparison.Ordinal));
        Assert.StartsWith($"Usage: total-recall memory {verb} ", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_NoArgs_ReturnsZero_AndPrintsHelp()
    {
        var result = Capture(() => CliApp.Run(Array.Empty<string>()));
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage: total-recall", result.StdOut);
    }

    [Fact]
    public void Run_UnknownSubcommand_ReturnsTwo_AndMentionsUnknown()
    {
        var result = Capture(() => CliApp.Run(new[] { "bogus" }));
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("unknown command", result.StdErr);
    }

    [Fact]
    public void Run_SessionEndHint_IsNotACommand()
    {
        // The Claude Code SessionEnd hook that called `session-end-hint` was removed (#97):
        // a SessionEnd hook's output is never displayed, so the command had no reader.
        var result = Capture(() => CliApp.Run(new[] { "session-end-hint", "--host", "claude-code" }));
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("unknown command", result.StdErr);
    }

    // Stub command used by the registration-seam test below.
    private sealed class StubCommand : ICliCommand
    {
        private readonly Func<string[], int> _body;
        public StubCommand(string name, string? group, string description, Func<string[], int> body)
        {
            Name = name;
            Group = group;
            Description = description;
            _body = body;
        }
        public string Name { get; }
        public string? Group { get; }
        public string Description { get; }
        public Task<int> RunAsync(string[] args) => Task.FromResult(_body(args));
    }

    [Fact]
    public void Run_RegisteredLeafCommand_IsInvoked()
    {
        string[]? captured = null;
        var cmd = new StubCommand("ping", null, "stub leaf", a =>
        {
            captured = a;
            return 42;
        });

        try
        {
            CliApp.SetRegistryForTestsInternal(new List<ICliCommand> { cmd });
            var result = Capture(() => CliApp.Run(new[] { "ping", "hello", "world" }));
            Assert.Equal(42, result.ExitCode);
            Assert.NotNull(captured);
            Assert.Equal(new[] { "hello", "world" }, captured);
        }
        finally
        {
            CliApp.SetRegistryForTestsInternal(null);
        }
    }

    [Fact]
    public void Run_Help_TopLevelLeaves_RenderAlphabetically()
    {
        // Task 5.10 item 4: PrintTopLevelHelp must sort standalone leaves
        // by Name, not registry insertion order.
        var registry = new List<ICliCommand>
        {
            new StubCommand("status", null, "show status", _ => 0),
            new StubCommand("compact", null, "compact", _ => 0),
            new StubCommand("migrate", null, "migrate", _ => 0),
            new StubCommand("import-host", null, "import host", _ => 0),
        };
        try
        {
            CliApp.SetRegistryForTestsInternal(registry);
            var result = Capture(() => CliApp.Run(new[] { "--help" }));
            Assert.Equal(0, result.ExitCode);

            var o = result.StdOut;
            int iCompact = o.IndexOf("compact", StringComparison.Ordinal);
            int iImport = o.IndexOf("import-host", StringComparison.Ordinal);
            int iMigrate = o.IndexOf("migrate", StringComparison.Ordinal);
            int iStatus = o.IndexOf("status", StringComparison.Ordinal);
            Assert.True(iCompact >= 0 && iImport > iCompact && iMigrate > iImport && iStatus > iMigrate,
                $"expected alphabetical order compact < import-host < migrate < status; got offsets {iCompact},{iImport},{iMigrate},{iStatus}\n---\n{o}");
        }
        finally
        {
            CliApp.SetRegistryForTestsInternal(null);
        }
    }

    [Fact]
    public void Run_RegisteredGroupCommand_IsInvoked()
    {
        var cmd = new StubCommand("report", "eval", "stub group verb", _ => 7);
        try
        {
            CliApp.SetRegistryForTestsInternal(new List<ICliCommand> { cmd });
            var result = Capture(() => CliApp.Run(new[] { "eval", "report" }));
            Assert.Equal(7, result.ExitCode);
        }
        finally
        {
            CliApp.SetRegistryForTestsInternal(null);
        }
    }
}
