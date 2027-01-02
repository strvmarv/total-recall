using TotalRecall.Cli.Commands.Sync;
using Xunit;

namespace TotalRecall.Cli.Tests.Docs;

// The registry override and the console are process-wide.
[Collection("ConsoleCapture")]
public sealed class DocCommandLinesTests
{
    private static readonly HashSet<string> NoneAllowed = [];

    private static IReadOnlyList<string> Problems(string markdown) => DocCommandLines.Problems(markdown, NoneAllowed);

    private static string Fence(params string[] lines) => "```sh\n" + string.Join('\n', lines) + "\n```\n";

    [Theory]
    [InlineData("total-recall sync init --url <address>")]
    [InlineData("total-recall sync init [--name <repo>] [--use-existing] [--branch <name>] [--no-sync] [--json]")]
    [InlineData("total-recall sync join <owner>/<name> --no-sync")]
    [InlineData("total-recall sync join https://github.com/<owner>/<name>")]
    [InlineData("total-recall sync leave")]
    [InlineData("total-recall sync status --json")]
    [InlineData("total-recall sync --json status")]
    [InlineData("total-recall sync now")]
    [InlineData("total-recall sync unblock <id> --shown <hash>")]
    [InlineData("total-recall sync review list")]
    [InlineData("total-recall sync review show <id> --loser <n>")]
    [InlineData("total-recall sync review accept <id>")]
    [InlineData("total-recall sync review restore <id> --shown <hash>")]
    [InlineData("total-recall sync review approve <id> --shown <hash>")]
    [InlineData("total-recall sync review decline <id> --shown <hash>")]
    [InlineData("total-recall sync review keep <id> --shown <hash>")]
    [InlineData("total-recall sync review swap <id> --shown <hash> --loser <n>")]
    [InlineData("total-recall sync review merge <id> --shown <hash> --text-file <path>")]
    [InlineData("total-recall sync review accept-deletions --all")]
    [InlineData("total-recall sync review restore-deletions --all")]
    [InlineData("total-recall sync doctor --name <repo> --json")]
    [InlineData("total-recall memory import <path>")]
    [InlineData("total-recall status")]
    [InlineData("total-recall ui")]
    [InlineData("total-recall memory export > <path>")]
    [InlineData("total-recall sync ...")]
    [InlineData("sync ...")]
    public void AcceptedInASpanAndInAFence(string command)
    {
        Assert.Empty(Problems($"Run `{command}` here."));
        Assert.Empty(Problems(Fence(command)));
    }

    [Theory]
    [InlineData("total-recall sync joni <address>")]
    [InlineData("total-recall sync")]
    [InlineData("total-recall sync join")]
    [InlineData("total-recall sync init --uri <address>")]
    [InlineData("total-recall sync init --url <address> --name <repo>")]
    [InlineData("total-recall sync init [--url <address>] [--name <repo>]")]
    [InlineData("total-recall sync status [--verbose]")]
    [InlineData("total-recall sync review approve <id>")]
    [InlineData("total-recall sync join <whatever>")]
    [InlineData("total-recall memory import <path> --force")]
    [InlineData("total-recall memory export --out <path>")]
    [InlineData("total-recall nosuchcommand")]
    [InlineData("total-recall memory nosuchcommand")]
    [InlineData("total-recall config get storage.mode")]
    [InlineData("total-recall ui --port <n>")]
    [InlineData("sync doctor")]
    [InlineData("total-recall sync join <repository address>")]
    [InlineData("./total-recall sync joni")]
    [InlineData("node <path>/bin/start.js sync now")]
    [InlineData("node x/start.js sync joni")]
    [InlineData("node x/cursor/cli.js sync ...")]
    [InlineData("\"<path>\" sync review list")]
    public void RejectedInASpanAndInAFence(string command)
    {
        Assert.Single(Problems($"Run `{command}` here."));
        Assert.Single(Problems(Fence(command)));
    }

    [Theory]
    [InlineData("```\ntotal-recall sync joni\n```\n", 1)]
    [InlineData("~~~text\ntotal-recall sync joni\n~~~\n", 1)]
    [InlineData("````\n```\ntotal-recall sync joni\n````\n", 1)]
    [InlineData("1. Step:\n\n   ```sh\n   total-recall sync joni\n   ```\n", 1)]
    [InlineData("> ```\n> total-recall sync joni\n> ```\n", 1)]
    [InlineData("```\ntotal-recall sync \\\n  joni\n```\n", 1)]
    [InlineData("```sh\n$ total-recall sync joni\n```\n", 1)]
    [InlineData("```powershell\nPS C:\\x> total-recall sync joni\n```\n", 1)]
    [InlineData("```\nTOTAL_RECALL_HOME=/x total-recall sync joni\n```\n", 1)]
    [InlineData("```\ntotal-recall status && total-recall sync joni\n```\n", 2)]
    [InlineData("```\necho x | total-recall sync joni\n```\n", 1)]
    [InlineData("A span that wraps: `total-recall sync\njoni` over two lines.", 1)]
    [InlineData("- `total-recall sync joni`\n", 1)]
    [InlineData("| Command |\n|---|\n| `total-recall sync joni` |\n", 1)]
    [InlineData("A double span: ``total-recall sync joni``.", 1)]
    [InlineData("- ```sh\n  total-recall sync joni\n  ```\n", 1)]
    [InlineData("1. ```sh\n   total-recall sync joni\n   ```\n", 1)]
    [InlineData("``` total-recall status ``` then\n\n`total-recall sync joni`\n", 2)]
    [InlineData("```\ntotal-recall sync joni \\\n```\n", 1)]
    [InlineData("```\n# a comment \\\ntotal-recall sync joni\n```\n", 1)]
    public void ExtractionFindsTheCommand(string markdown, int commands)
    {
        Assert.Single(Problems(markdown));
        Assert.Equal(commands, DocCommandLines.Count(markdown));
    }

    [Theory]
    [InlineData("```\ntotal-recall sync \\\n  now --json\n```\n")]
    [InlineData("```\ntotal-recall sync now   # then sync again, never sync joni\n```\n")]
    [InlineData("```\ntotal-recall sync status | cat\n```\n")]
    [InlineData("```\ntotal-recall sync status > status.txt\n```\n")]
    [InlineData("```\ntotal-recall sync status 2>&1\n```\n")]
    [InlineData("```\ntotal-recall sync status < in.txt > out.txt\n```\n")]
    public void CommentsPipesAndRedirectsAreStripped(string markdown)
    {
        Assert.Empty(Problems(markdown));
        Assert.Equal(1, DocCommandLines.Count(markdown));
    }

    [Fact]
    public void AFenceLeftOpenIsAProblem()
    {
        var problem = Assert.Single(Problems("Text.\n\n```sh\ntotal-recall status\n"));
        Assert.StartsWith("line 3:", problem);
    }

    [Theory]
    [InlineData("out=$(total-recall sync status)")]
    [InlineData("sh -c \"total-recall sync joni\"")]
    public void ACommandTheCheckerCannotReadIsAProblem(string line)
    {
        Assert.Single(Problems(Fence(line)));
        Assert.Single(Problems($"Run `{line}` here."));
        Assert.Empty(DocCommandLines.Problems(Fence(line), new HashSet<string> { line }));
    }

    [Theory]
    [InlineData("```toml\n[git_sync]\nremote = \"x\"\n```\n")]
    [InlineData("The `[git_sync]` table and a `total-recall-sync` repository.")]
    [InlineData("```\ngit clone https://github.com/<owner>/total-recall-sync\n```\n")]
    [InlineData("Prose may say total-recall sync joni outside code, and `git sync` is a phrase.")]
    [InlineData("`docs/git sync behaviour`")]
    public void OtherTextIsNotACommand(string markdown)
    {
        Assert.Empty(Problems(markdown));
        Assert.Equal(0, DocCommandLines.Count(markdown));
    }

    [Theory]
    [InlineData("```\nnode <path>/bin/start.js sync ...\n```\n")]
    [InlineData("Run `node <path>/bin/start.js sync ...` instead.")]
    public void AnAllowedEnginePathLinePasses(string markdown)
    {
        Assert.Single(Problems(markdown));
        Assert.Empty(DocCommandLines.Problems(markdown, new HashSet<string> { "node <path>/bin/start.js sync ..." }));
    }

    [Fact]
    public void Guide_command_lines_are_accepted()
    {
        var guide = ReadRepositoryFile("docs/git-sync.md");

        Assert.Empty(Problems(guide));
        Assert.True(DocCommandLines.Count(guide) > 0, "the guide holds no command");
    }

    [Fact]
    public void Skill_command_lines_are_accepted()
    {
        var skill = ReadRepositoryFile("skills/sync-setup/SKILL.md");
        var enginePaths = new HashSet<string>
        {
            "node \"<skill dir>/../../bin/start.js\" sync ...",
            "node \"<skill dir>/../../cursor/cli.js\" sync ...",
        };

        Assert.Empty(DocCommandLines.Problems(skill, enginePaths));
        Assert.True(DocCommandLines.Count(skill) > 0, "the skill holds no command");
    }

    /// <summary>A file of the repository, found by walking up from the test binaries to <c>package.json</c>.</summary>
    private static string ReadRepositoryFile(string path)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "package.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, path));
    }

    [Fact]
    public void EverySyncCommandChecksArguments()
    {
        var sync = CliApp.GetRegistryForTestsInternal().Where(c => c.Group == "sync").ToList();

        Assert.Equal(8, sync.Count);
        Assert.All(sync, c => Assert.IsAssignableFrom<ISyncArgumentCheck>(c));
    }

    [Fact]
    public void AcceptsReadsNoFileAndPrintsNothing()
    {
        var (originalOut, originalError) = (Console.Out, Console.Error);
        var captured = new StringWriter();
        Console.SetOut(captured);
        Console.SetError(captured);
        try
        {
            var review = new ReviewCommand(() => false, () => throw new InvalidOperationException("standard input was opened"));
            string[] merge = ["merge", "some-id", "--shown", new string('a', 64), "--text-file"];

            Assert.True(review.Accepts([.. merge, "/does/not/exist"]));
            Assert.True(review.Accepts([.. merge, "-"]));
            Assert.True(review.Accepts(["accept-deletions", "--all", "--json"]));
            Assert.False(review.Accepts(["merge", "some-id"]));
            Assert.False(new JoinCommand().Accepts(["--json"]));
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
        Assert.Equal("", captured.ToString());
    }
}
