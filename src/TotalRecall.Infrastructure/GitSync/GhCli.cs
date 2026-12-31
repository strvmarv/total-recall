using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Eval;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// The one place a <c>gh</c> process starts. No shell, standard input closed, github.com only, the variables that
/// redirect <c>gh</c> or change its output removed. The token is <c>gh</c>'s own business: it is neither read nor set
/// here. A call is bounded by a wall-clock limit and a cancellation token, both of which kill the process tree.
/// </summary>
public sealed class GhCli : IGhClient
{
    private const int MaxStdoutBytes = 1 << 20;
    private const int MaxStderrBytes = 64 << 10;
    private const int MaxFileBytes = 64 << 10;
    private const int MaxMessageChars = 300;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(1);

    private static readonly string[] RemovedVariables =
        ["GH_HOST", "GH_REPO", "GH_DEBUG", "DEBUG", "GH_FORCE_TTY", "CLICOLOR_FORCE"];

    private readonly string _executable;
    private readonly TimeSpan _timeout;

    internal GhCli(string executable, TimeSpan timeout)
    {
        _executable = executable;
        _timeout = timeout;
    }

    /// <summary>Null when <c>gh</c> is not on the PATH.</summary>
    public static GhCli? TryCreate(string? pathVariable = null) =>
        GitExecutable.TryFindProgram("gh", pathVariable) is { } executable ? new GhCli(executable, DefaultTimeout) : null;

    public async Task<GhResult<string>> LoginAsync(CancellationToken ct) =>
        Read(await ApiAsync(ct, "user").ConfigureAwait(false), Login);

    public async Task<string?> ProtocolAsync(CancellationToken ct)
    {
        var run = await RunAsync(["config", "get", "git_protocol", "--host", "github.com"], ct).ConfigureAwait(false);
        if (run.Failure is not null)
            return null;
        var protocol = Encoding.UTF8.GetString(run.Stdout).Trim();
        return protocol is "ssh" or "https" ? protocol : null;
    }

    public async Task<GhResult<GhRepository>> GetAsync(string owner, string name, CancellationToken ct)
    {
        if (RepositoryPath(owner, name) is not { } repository)
            return Invalid<GhRepository>();
        return Read(await ApiAsync(ct, repository).ConfigureAwait(false), Repository);
    }

    public async Task<GhResult<GhRepository>> CreatePrivateAsync(string name, CancellationToken ct)
    {
        if (!IsName(name))
            return Invalid<GhRepository>();
        var run = await ApiAsync(ct, "--method", "POST", "user/repos", "-f", "name=" + name, "-F", "private=true")
            .ConfigureAwait(false);
        return Read(run, Repository);
    }

    public async Task<GhResult<bool>> HasRefsAsync(string owner, string name, CancellationToken ct)
    {
        if (RepositoryPath(owner, name) is not { } repository)
            return Invalid<bool>();
        var run = await ApiAsync(ct, repository + "/git/matching-refs/").ConfigureAwait(false);
        // GitHub answers 409, not an empty list, for a repository with no commit
        if (run.Failure is not null && run.Stderr.Contains("HTTP 409", StringComparison.Ordinal)
            && (run.Stderr.Contains("Git Repository is empty", StringComparison.Ordinal)
                || Encoding.UTF8.GetString(run.Stdout).Contains("Git Repository is empty", StringComparison.Ordinal)))
        {
            return new GhResult<bool>(false, null, "");
        }
        return Read(run, root => root.ValueKind == JsonValueKind.Array
            ? (true, root.GetArrayLength() > 0)
            : (false, false));
    }

    public async Task<GhResult<byte[]>> ReadFileAsync(
        string owner, string name, string path, string branch, CancellationToken ct)
    {
        var segments = path.Split('/');
        if (RepositoryPath(owner, name) is not { } repository || segments.Any(s => s is "" or "." or ".."))
            return Invalid<byte[]>();
        var endpoint = repository + "/contents/" + string.Join('/', segments.Select(Uri.EscapeDataString))
            + "?ref=" + Uri.EscapeDataString(branch);
        return Read<byte[]>(await ApiAsync(ct, endpoint).ConfigureAwait(false), root =>
        {
            if (Text(root, "type") != "file" || Text(root, "encoding") != "base64" || Text(root, "content") is not { } content)
                return (false, null!);
            var buffer = new byte[content.Length];
            return Convert.TryFromBase64String(content, buffer, out var written) && written <= MaxFileBytes
                ? (true, buffer[..written])
                : (false, null!);
        });
    }

    public async Task<GhResult<DateTimeOffset>> LastCommitAsync(
        string owner, string name, string branch, CancellationToken ct)
    {
        if (RepositoryPath(owner, name) is not { } repository)
            return Invalid<DateTimeOffset>();
        var endpoint = repository + "/commits?sha=" + Uri.EscapeDataString(branch) + "&per_page=1";
        return Read(await ApiAsync(ct, endpoint).ConfigureAwait(false), root =>
        {
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0
                || Member(root[0], "commit") is not { } commit || Member(commit, "committer") is not { } committer
                || Text(committer, "date") is not { } text
                || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            {
                return (false, default);
            }
            return (true, date);
        });
    }

    private static bool IsName(string name) =>
        SyncGitHub.normalizeName(name) is { } normalized && normalized.Value == name;

    private static string? RepositoryPath(string owner, string name) =>
        SyncGitHub.isOwner(owner) && IsName(name) ? "repos/" + owner + "/" + name : null;

    private static GhResult<T> Invalid<T>() => new(default, GhFailure.Other, "not a GitHub repository name or path");

    private static JsonElement? Member(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement element, string name) =>
        Member(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static (bool, string) Owner(JsonElement element, string member) =>
        Text(element, member) is { } owner && SyncGitHub.isOwner(owner) ? (true, owner) : (false, "");

    /// <summary>
    /// The signed-in account's name. It need not be a valid owner (Enterprise Managed Users hold <c>_</c>): the caller
    /// checks that before it uses the name. Only short printable ASCII without spaces is taken.
    /// </summary>
    private static (bool, string) Login(JsonElement element) =>
        Text(element, "login") is { Length: > 0 and <= 100 } login && login.All(c => c is > ' ' and <= '~')
            ? (true, login)
            : (false, "");

    private static (bool, GhRepository) Repository(JsonElement root)
    {
        if (Member(root, "owner") is not { } ownerElement || Text(root, "name") is not { } name || !IsName(name))
            return (false, null!);
        var (ok, owner) = Owner(ownerElement, "login");
        bool? isPrivate = Member(root, "private")?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
        return ok ? (true, new GhRepository(owner, name, isPrivate)) : (false, null!);
    }

    /// <summary>Output that is not the expected JSON is <see cref="GhFailure.Other"/>, never "not found".</summary>
    private static GhResult<T> Read<T>(Run run, Func<JsonElement, (bool Ok, T Value)> parse)
    {
        if (run.Failure is { } failure)
            return new GhResult<T>(default, failure, run.Message);
        try
        {
            using var document = JsonDocument.Parse(run.Stdout);
            var (ok, value) = parse(document.RootElement);
            if (ok)
                return new GhResult<T>(value, null, "");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // not JSON, or a string that cannot be read as text
        }
        return new GhResult<T>(default, GhFailure.Other, "gh gave an answer that could not be read");
    }

    private Task<Run> ApiAsync(CancellationToken ct, params string[] arguments) =>
        RunAsync(["api", "--hostname", "github.com", .. arguments], ct);

    private sealed record Run(byte[] Stdout, string Stderr, GhFailure? Failure, string Message);

    private async Task<Run> RunAsync(string[] arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(_timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var process = new Process { StartInfo = StartInfo(arguments) };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException or InvalidOperationException or DirectoryNotFoundException)
        {
            return new Run([], "", GhFailure.Other, "gh could not be started");
        }

        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // the child has already closed its input
        }

        var stdout = new Capture(MaxStdoutBytes, keepTail: false);
        var stderr = new Capture(MaxStderrBytes, keepTail: true);
        var pumps = Task.WhenAll(
            Task.Run(() => Pump(process.StandardOutput.BaseStream, stdout, process), CancellationToken.None),
            Task.Run(() => Pump(process.StandardError.BaseStream, stderr, process), CancellationToken.None));

        var stopped = false;
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            stopped = true;
            KillTree(process);
        }

        // a pipe held open by a detached grandchild must not hold the call
        await Task.WhenAny(pumps, Task.Delay(DrainGrace, CancellationToken.None)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var (output, tooLarge) = stdout.Snapshot();
        var errorText = Decode(stderr.Snapshot());
        if (stopped)
            return new Run([], errorText, GhFailure.Unreachable, "gh did not answer in time");
        if (tooLarge)
            return new Run([], errorText, GhFailure.Other, "gh gave too much output");

        // not exited only when a kill failed
        var exit = process.HasExited ? process.ExitCode : -1;
        if (exit == 0)
            return new Run(output, errorText, null, "");
        return new Run(output, errorText, Classify(exit, errorText, output), Message(errorText, exit));
    }

    private ProcessStartInfo StartInfo(string[] arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = _executable,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        foreach (var name in RemovedVariables)
            info.Environment.Remove(name);
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        info.Environment["NO_COLOR"] = "1";
        info.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        return info;
    }

    private static GhFailure Classify(int exit, string stderr, byte[] stdout)
    {
        bool Says(string text) => stderr.Contains(text, StringComparison.OrdinalIgnoreCase);

        if (exit == 4 || Says("HTTP 401"))
            return GhFailure.NotSignedIn;
        if (Says("HTTP 404"))
            return GhFailure.NotFound;
        if (Says("HTTP 422") && (Says("name already exists") || BodySaysNameExists(stdout)))
            return GhFailure.NameExists;
        // any other HTTP status is an answer, whatever its text says about time
        if (!Says("(HTTP ") && (Says("error connecting") || Says("dial tcp") || Says("timeout")))
            return GhFailure.Unreachable;
        return GhFailure.Other;
    }

    private static bool BodySaysNameExists(byte[] stdout)
    {
        static bool Says(JsonElement element) =>
            Text(element, "message")?.Contains("name already exists", StringComparison.OrdinalIgnoreCase) == true;

        try
        {
            using var document = JsonDocument.Parse(stdout);
            var root = document.RootElement;
            return Says(root)
                || (Member(root, "errors") is { ValueKind: JsonValueKind.Array } errors && errors.EnumerateArray().Any(Says));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The last non-empty line of the redacted error text. Control, format and separator characters are removed before
    /// the redaction, so that none of them can hide a secret from it.
    /// </summary>
    private static string Message(string stderr, int exit)
    {
        var visible = string.Join('\n', stderr.Split('\r', '\n').Select(Visible));
        var line = SensitiveContentScanner.Redact(visible).Text
            .Split('\n')
            .Select(l => l.Trim())
            .LastOrDefault(l => l.Length > 0);
        if (line is null)
            return "gh failed with exit code " + exit.ToString(CultureInfo.InvariantCulture);
        if (line.Length <= MaxMessageChars)
            return line;
        var length = char.IsHighSurrogate(line[MaxMessageChars - 1]) ? MaxMessageChars - 1 : MaxMessageChars;
        return line[..length];
    }

    private static string Visible(string line)
    {
        var kept = new StringBuilder(line.Length);
        foreach (var rune in line.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            {
                kept.Append(rune.ToString());
            }
        }
        return kept.ToString();
    }

    /// <summary>A cut tail starts at its first whole line, so no part of a secret escapes the redaction.</summary>
    private static string Decode((byte[] Bytes, bool Cut) captured)
    {
        var text = Encoding.UTF8.GetString(captured.Bytes);
        if (!captured.Cut)
            return text;
        var newline = text.IndexOf('\n');
        return newline < 0 ? "" : text[(newline + 1)..];
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(5));
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // it already exited, or a descendant could not be killed
        }
    }

    private static async Task Pump(Stream stream, Capture capture, Process process)
    {
        var chunk = new byte[8192];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
            {
                if (!capture.Add(chunk.AsSpan(0, read)))
                {
                    KillTree(process);
                    return;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // closed
        }
    }

    /// <summary>
    /// At most <c>limit</c> bytes of a stream: the head, where more ends the call, or the tail, where the older bytes
    /// are dropped.
    /// </summary>
    private sealed class Capture(int limit, bool keepTail)
    {
        private readonly object _gate = new();
        private readonly List<byte> _data = [];
        private bool _exceeded;

        public bool Add(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                _data.AddRange(bytes);
                if (_data.Count <= limit)
                    return true;
                _exceeded = true;
                if (keepTail)
                {
                    _data.RemoveRange(0, _data.Count - limit);
                    return true;
                }
                _data.Clear();
                return false;
            }
        }

        public (byte[] Bytes, bool Exceeded) Snapshot()
        {
            lock (_gate)
                return ([.. _data], _exceeded);
        }
    }
}
