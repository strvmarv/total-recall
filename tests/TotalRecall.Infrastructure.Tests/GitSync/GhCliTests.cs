using System.Diagnostics;
using System.Text;
using TotalRecall.Infrastructure.GitSync;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>
/// The <c>gh</c> client against a stub script: it logs its arguments and the watched variables, and answers from the
/// files <c>out</c>, <c>err</c> and <c>exit</c> beside it. No real <c>gh</c> and no network.
/// </summary>
[Collection("process-environment")]
public sealed class GhCliTests : IDisposable
{
    private const string Script = """
        #!/bin/sh
        d=$(dirname "$0")
        {
          echo "args: $*"
          for n in GH_HOST GH_REPO GH_DEBUG DEBUG GH_FORCE_TTY CLICOLOR_FORCE GH_PROMPT_DISABLED NO_COLOR GH_NO_UPDATE_NOTIFIER; do
            eval "v=\${$n-unset}"
            echo "$n=$v"
          done
          echo "stdin: $(cat)"
        } >> "$d/log"
        if [ -f "$d/sleep" ]; then sleep 30 & echo $! > "$d/pid"; wait; fi
        if [ -f "$d/out" ]; then cat "$d/out"; fi
        if [ -f "$d/err" ]; then cat "$d/err" >&2; fi
        if [ -f "$d/exit" ]; then exit "$(cat "$d/exit")"; fi
        exit 0

        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("tr-gh-").FullName;

    // written once: rewriting a script that a forked child may still hold open fails with "text file busy"
    public GhCliTests()
    {
        if (OperatingSystem.IsWindows())
            return;
        File.WriteAllText(Executable, Script.ReplaceLineEndings("\n"));
        Posix.Executable(Executable);
    }

    private string Executable => Path.Combine(_dir, "gh");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private GhCli Stub(string? stdout = null, string? stderr = null, int exit = 0, TimeSpan? timeout = null)
    {
        foreach (var (name, text) in new[] { ("out", stdout), ("err", stderr), ("exit", exit == 0 ? null : exit.ToString()) })
        {
            var file = Path.Combine(_dir, name);
            if (text is null)
                File.Delete(file);
            else
                File.WriteAllText(file, text);
        }
        return new GhCli(Executable, timeout ?? TimeSpan.FromSeconds(20));
    }

    private string Log => File.ReadAllText(Path.Combine(_dir, "log"));

    private static CancellationToken None => CancellationToken.None;

    private const string RepoJson = """{"name":"total-recall-sync","private":true,"owner":{"login":"octo-cat"}}""";

    [GitShFact]
    public async Task Login_reads_the_login()
    {
        var result = await Stub("""{"login":"octo-cat","id":1}""").LoginAsync(None);

        Assert.True(result.IsOk);
        Assert.Equal("octo-cat", result.Value);
        Assert.Contains("args: api --hostname github.com user\n", Log);
    }

    [GitShFact]
    public async Task Login_reads_a_login_that_is_not_an_owner_name()
    {
        var result = await Stub("""{"login":"jane_corp"}""").LoginAsync(None);

        Assert.True(result.IsOk);
        Assert.Equal("jane_corp", result.Value);
    }

    [GitShFact]
    public async Task Child_environment_is_contained_and_stdin_is_closed()
    {
        string[] removed = ["GH_HOST", "GH_REPO", "GH_DEBUG", "DEBUG", "GH_FORCE_TTY", "CLICOLOR_FORCE"];
        var before = removed.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in removed)
                Environment.SetEnvironmentVariable(name, "example.invalid");

            await Stub("""{"login":"octo-cat"}""").LoginAsync(None);
        }
        finally
        {
            foreach (var (name, value) in before)
                Environment.SetEnvironmentVariable(name, value);
        }

        foreach (var name in removed)
            Assert.Contains($"\n{name}=unset\n", Log);
        Assert.Contains("\nGH_PROMPT_DISABLED=1\n", Log);
        Assert.Contains("\nNO_COLOR=1\n", Log);
        Assert.Contains("\nGH_NO_UPDATE_NOTIFIER=1\n", Log);
        Assert.Contains("\nstdin: \n", Log);
    }

    [GitShFact]
    public async Task Protocol_is_ssh_https_or_nothing()
    {
        Assert.Equal("ssh", await Stub("ssh\n").ProtocolAsync(None));
        Assert.Contains("args: config get git_protocol --host github.com\n", Log);
        Assert.Equal("https", await Stub("https\n").ProtocolAsync(None));
        Assert.Null(await Stub("ftp\n").ProtocolAsync(None));
        Assert.Null(await Stub("ssh\n", "boom", exit: 1).ProtocolAsync(None));
    }

    [GitShFact]
    public async Task Get_reads_the_repository()
    {
        var result = await Stub(RepoJson).GetAsync("octo-cat", "total-recall-sync", None);

        Assert.Equal(new GhRepository("octo-cat", "total-recall-sync", true), result.Value);
        Assert.Contains("args: api --hostname github.com repos/octo-cat/total-recall-sync\n", Log);
    }

    [GitShFact]
    public async Task Get_without_a_visibility_is_unknown()
    {
        var result = await Stub("""{"name":"r","owner":{"login":"o"}}""").GetAsync("o", "r", None);

        Assert.True(result.IsOk);
        Assert.Null(result.Value!.Private);
    }

    [GitShFact]
    public async Task Create_posts_a_private_repository()
    {
        var result = await Stub(RepoJson).CreatePrivateAsync("total-recall-sync", None);

        Assert.Equal(new GhRepository("octo-cat", "total-recall-sync", true), result.Value);
        Assert.Contains(
            "args: api --hostname github.com --method POST user/repos -f name=total-recall-sync -F private=true\n", Log);
    }

    [GitShFact]
    public async Task HasRefs_reads_the_list()
    {
        var full = await Stub("""[{"ref":"refs/heads/main"}]""").HasRefsAsync("o", "r", None);
        var empty = await Stub("[]").HasRefsAsync("o", "r", None);

        Assert.True(full.IsOk && full.Value);
        Assert.True(empty.IsOk);
        Assert.False(empty.Value);
        Assert.Contains("args: api --hostname github.com repos/o/r/git/matching-refs/\n", Log);
    }

    [GitShFact]
    public async Task HasRefs_of_an_empty_repository_is_false()
    {
        var gh = Stub("""{"message":"Git Repository is empty.","status":"409"}""",
            "gh: Git Repository is empty. (HTTP 409)\n", exit: 1);

        var result = await gh.HasRefsAsync("o", "r", None);

        Assert.True(result.IsOk);
        Assert.False(result.Value);
    }

    [GitShFact]
    public async Task ReadFile_decodes_the_content_and_escapes_the_branch()
    {
        var content = Convert.ToBase64String("""{"format":1}"""u8.ToArray());
        var gh = Stub($$"""{"type":"file","encoding":"base64","content":"{{content[..4]}}\n{{content[4..]}}\n"}""");

        var result = await gh.ReadFileAsync("o", "r", "manifest.json", "a/b&c", None);

        Assert.Equal("""{"format":1}""", Encoding.UTF8.GetString(result.Value!));
        Assert.Contains("args: api --hostname github.com repos/o/r/contents/manifest.json?ref=a%2Fb%26c\n", Log);
    }

    [GitShFact]
    public async Task ReadFile_above_the_limit_is_other()
    {
        var content = Convert.ToBase64String(new byte[64 * 1024 + 1]);

        var result = await Stub($$"""{"type":"file","encoding":"base64","content":"{{content}}"}""")
            .ReadFileAsync("o", "r", "manifest.json", "main", None);

        Assert.Equal(GhFailure.Other, result.Failure);
    }

    [GitShFact]
    public async Task LastCommit_reads_the_committer_date()
    {
        var gh = Stub("""[{"commit":{"committer":{"date":"2026-12-01T10:20:30Z"}}}]""");

        var result = await gh.LastCommitAsync("o", "r", "main", None);

        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 20, 30, TimeSpan.Zero), result.Value);
        Assert.Contains("args: api --hostname github.com repos/o/r/commits?sha=main&per_page=1\n", Log);
    }

    [GitShFact]
    public async Task Exit_4_is_not_signed_in()
    {
        var result = await Stub(stderr: "To get started with GitHub CLI, please run:  gh auth login\n", exit: 4).LoginAsync(None);

        Assert.Equal(GhFailure.NotSignedIn, result.Failure);
        Assert.Null(result.Value);
    }

    [GitShFact]
    public async Task Status_and_connection_errors_are_classified()
    {
        async Task<GhFailure?> Failure(string stderr) =>
            (await Stub(stderr: stderr, exit: 1).GetAsync("o", "r", None)).Failure;

        Assert.Equal(GhFailure.NotSignedIn, await Failure("gh: Bad credentials (HTTP 401)\n"));
        Assert.Equal(GhFailure.NotFound, await Failure("gh: Not Found (HTTP 404)\n"));
        Assert.Equal(GhFailure.Unreachable,
            await Failure("error connecting to api.github.com\ncheck your internet connection\n"));
        Assert.Equal(GhFailure.Unreachable, await Failure("Get \"https://api.github.com\": dial tcp: no such host\n"));
        Assert.Equal(GhFailure.Unreachable, await Failure("net/http: TLS handshake timeout\n"));
        Assert.Equal(GhFailure.Other, await Failure("gh: Server Error (HTTP 500)\n"));
        Assert.Equal(GhFailure.Other, await Failure("gh: Validation Failed (HTTP 422)\n"));
    }

    [GitShFact]
    public async Task Name_exists_on_stderr()
    {
        var gh = Stub(stderr: "gh: name already exists on this account (HTTP 422)\n", exit: 1);

        Assert.Equal(GhFailure.NameExists, (await gh.CreatePrivateAsync("r", None)).Failure);
    }

    [GitShFact]
    public async Task Name_exists_only_in_the_body()
    {
        var gh = Stub("""{"message":"Repository creation failed.","errors":[{"message":"name already exists on this account"}]}""",
            "gh: Repository creation failed. (HTTP 422)\n", exit: 1);

        Assert.Equal(GhFailure.NameExists, (await gh.CreatePrivateAsync("r", None)).Failure);
    }

    [GitShFact]
    public async Task Unexpected_output_is_other()
    {
        foreach (var output in new[] { "<html>", "", "[]", """{"login":5}""", """{"login":"a b"}""", """{"login":""}""", """{"login":"a\u001bb"}""" })
            Assert.Equal(GhFailure.Other, (await Stub(output).LoginAsync(None)).Failure);
        Assert.Equal(GhFailure.Other, (await Stub("<html>").GetAsync("o", "r", None)).Failure);
        Assert.Equal(GhFailure.Other, (await Stub("""{"name":"..","owner":{"login":"o"}}""").GetAsync("o", "r", None)).Failure);
        Assert.Equal(GhFailure.Other, (await Stub("{}").HasRefsAsync("o", "r", None)).Failure);
        Assert.Equal(GhFailure.Other, (await Stub("[]").LastCommitAsync("o", "r", "main", None)).Failure);
        Assert.Equal(GhFailure.Other, (await Stub("""{"type":"dir"}""").ReadFileAsync("o", "r", "m", "main", None)).Failure);
    }

    [GitShFact]
    public async Task Output_above_the_cap_is_other()
    {
        var result = await Stub("{\"login\":\"o\",\"x\":\"" + new string('a', 1 << 20) + "\"}").LoginAsync(None);

        Assert.Equal(GhFailure.Other, result.Failure);
    }

    [GitShFact]
    public async Task A_call_past_the_limit_is_unreachable()
    {
        var gh = Stub(timeout: TimeSpan.FromSeconds(1));
        File.WriteAllText(Path.Combine(_dir, "sleep"), "");

        var result = await gh.LoginAsync(None).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(GhFailure.Unreachable, result.Failure);
        Assert.NotEqual("", result.Message);
        await AssertSleepIsGone();
    }

    [GitShFact]
    public async Task Cancellation_throws()
    {
        var gh = Stub();
        File.WriteAllText(Path.Combine(_dir, "sleep"), "");
        using var cancel = new CancellationTokenSource();

        var call = gh.LoginAsync(cancel.Token);
        await SleepPid();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(15)));
        await AssertSleepIsGone();
    }

    /// <summary>The PID of the stub's background <c>sleep</c>, a grandchild of the client.</summary>
    private async Task<int> SleepPid()
    {
        var file = Path.Combine(_dir, "pid");
        for (var i = 0; i < 500; i++)
        {
            if (File.Exists(file) && int.TryParse(File.ReadAllText(file), out var pid))
                return pid;
            await Task.Delay(20);
        }
        throw new TimeoutException("the stub wrote no PID");
    }

    private async Task AssertSleepIsGone()
    {
        var pid = await SleepPid();
        for (var i = 0; i < 250 && IsRunning(pid); i++)
            await Task.Delay(20);
        Assert.False(IsRunning(pid), "the grandchild is still running");
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            // a killed process that nothing has reaped yet is a zombie
            var stat = $"/proc/{pid}/stat";
            return !File.Exists(stat) || !File.ReadAllText(stat).Contains(") Z ", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    [GitShFact]
    public async Task Message_is_the_last_line_redacted_and_capped()
    {
        var token = "ghp_" + new string('a', 36);

        var result = await Stub(stderr: $"first\nbad token {token} \u001b[31m{new string('x', 400)}\n\n", exit: 1).LoginAsync(None);

        Assert.StartsWith("bad token [redacted:", result.Message);
        Assert.DoesNotContain(token, result.Message);
        Assert.DoesNotContain("first", result.Message);
        Assert.DoesNotContain('\u001b', result.Message);
        Assert.Equal(300, result.Message.Length);
    }

    [GitShFact]
    public async Task Long_error_output_keeps_the_last_line()
    {
        var result = await Stub(stderr: new string('a', 100 * 1024) + "\nlast words\n", exit: 1).LoginAsync(None);

        Assert.Equal("last words", result.Message);
    }

    [GitShFact]
    public async Task A_token_cut_by_the_error_limit_is_dropped()
    {
        // one line, longer than the 64 KiB kept: the cut falls ten characters into the token
        var token = "ghp_" + new string('Q', 36);
        var rest = " " + new string('x', 64 * 1024 - (token.Length - 10) - 1);

        var result = await Stub(stderr: new string('a', 100) + token + rest, exit: 1).LoginAsync(None);

        Assert.DoesNotContain("QQQQ", result.Message, StringComparison.Ordinal);
    }

    [GitShFact]
    public async Task Message_drops_invisible_characters_before_redacting()
    {
        // zero width space, right-to-left override, line and paragraph separators, a tag character
        var hidden = "\u200b\u202e\u2028\u2029\U000E0041";

        var result = await Stub(stderr: $"a{hidden}b ghp_\u200b{new string('Q', 36)}\n", exit: 1).LoginAsync(None);

        Assert.StartsWith("ab [redacted:", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("QQQQ", result.Message, StringComparison.Ordinal);
    }

    [GitShFact]
    public async Task Invalid_names_run_nothing()
    {
        var gh = Stub(RepoJson);

        Assert.Equal(GhFailure.Other, (await gh.GetAsync("-o", "r", None)).Failure);
        Assert.Equal(GhFailure.Other, (await gh.GetAsync("o", "..", None)).Failure);
        Assert.Equal(GhFailure.Other, (await gh.CreatePrivateAsync("a b", None)).Failure);
        Assert.Equal(GhFailure.Other, (await gh.ReadFileAsync("o", "r", "../x", "main", None)).Failure);
        Assert.False(File.Exists(Path.Combine(_dir, "log")));
    }

    [GitShFact]
    public async Task A_gh_that_cannot_start_is_other()
    {
        var result = await new GhCli(Path.Combine(_dir, "missing"), TimeSpan.FromSeconds(5)).LoginAsync(None);

        Assert.Equal(GhFailure.Other, result.Failure);
    }

    [GitShFact]
    public void TryCreate_needs_gh_on_the_path()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_dir, "empty")).FullName;

        Assert.Null(GhCli.TryCreate(empty));
        Assert.NotNull(GhCli.TryCreate(_dir));
    }
}
