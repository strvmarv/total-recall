// Checks the `total-recall` command lines written in a Markdown file against the CLI, without running any (#402): every
// line of a fenced block and every inline code span. A `sync` command goes to the parser its command runs with; any other
// one must be registered and take placeholders only.

using System.Text;
using System.Text.RegularExpressions;
using TotalRecall.Cli.Commands.Sync;

namespace TotalRecall.Cli.Tests.Docs;

internal static partial class DocCommandLines
{
    private const string Cli = "total-recall";

    /// <summary>The placeholders a document may use, each with a value the parsers take.</summary>
    private static readonly (string Name, string Sample)[] Placeholders =
    [
        ("<owner>/<name>", "someone/memories"),
        ("<address>", "git@example.com:someone/memories.git"),
        ("<repo>", "memories"),
        ("<name>", "main"),
        ("<id>", "0123456789abcdef"),
        ("<hash>", new string('a', 64)),
        ("<n>", "1"),
        ("<path>", "notes.txt"),
    ];

    private static readonly string[] SyncVerbs = ["init", "join", "leave", "now", "status", "unblock", "review", "doctor"];

    private sealed record Code(string Text, int Line);

    /// <summary>One line per problem; empty when every command is good.</summary>
    /// <param name="allowedEnginePathLines">Code, as written, that may run <c>sync</c> through an engine path.</param>
    public static IReadOnlyList<string> Problems(string markdown, IReadOnlySet<string> allowedEnginePathLines)
    {
        var problems = new List<string>();
        var (found, openFence) = Extract(markdown);
        if (openFence is { } opened)
            problems.Add($"line {opened}: a fence is still open at the end of the file");
        foreach (var code in found)
        {
            var allowed = allowedEnginePathLines.Contains(code.Text);
            var before = problems.Count;
            var isChecked = false;
            foreach (var segment in Segments(code.Text))
            {
                isChecked |= IsCommand(segment);
                var problem = IsCommand(segment) ? Check(segment)
                    : RunsSync(segment) && !allowed
                        ? "runs `sync` without being written as `total-recall sync ...`"
                        : null;
                if (problem is not null)
                    problems.Add($"line {code.Line}: {problem}: {code.Text}");
            }
            // `$(...)`, `sh -c "..."`: the command is there and was not read
            if (!isChecked && !allowed && problems.Count == before && SyncCommand().IsMatch(code.Text))
                problems.Add($"line {code.Line}: holds a `sync` command that cannot be checked: {code.Text}");
        }
        return problems;
    }

    /// <summary>How many <c>total-recall</c> commands the file holds.</summary>
    public static int Count(string markdown) =>
        Extract(markdown).Found.Sum(code => Segments(code.Text).Count(s => IsCommand(s) && !IsFamily(s)));

    private static bool IsCommand(List<string> segment) => segment.Count > 1 && segment[0] == Cli;

    /// <summary><c>sync ...</c>, with or without <c>total-recall</c>: the name of the family, not a command.</summary>
    private static bool IsFamily(List<string> segment)
    {
        var rest = segment.Count > 0 && segment[0] == Cli ? segment.Skip(1).ToList() : segment;
        return rest is ["sync", "..." or "…"];
    }

    private static bool RunsSync(List<string> segment)
    {
        if (IsFamily(segment))
            return false;
        for (var i = 0; i + 1 < segment.Count; i++)
        {
            if (segment[i] != "sync")
                continue;
            // after a script or the engine any word is an attempt at a verb
            var afterRunner = i > 0 && Runner().IsMatch(segment[i - 1]);
            if (afterRunner || SyncVerbs.Contains(segment[i + 1]))
                return true;
        }
        return false;
    }

    // ---- checking one command ---------------------------------------------------------------------------------------

    private static string? Check(List<string> segment)
    {
        if (IsFamily(segment))
            return null;
        // every combination of the optional parts: all of them must be a command line
        foreach (var variant in Variants(segment.Skip(1).ToList()))
        {
            var args = variant.Select(Sample).ToArray();
            var unknown = args.FirstOrDefault(a => a.Contains('<'));
            if (unknown is not null)
                return "unknown placeholder";
            if (CheckArguments(args, variant) is { } problem)
                return problem;
        }
        return null;
    }

    private static string Sample(string token) =>
        Placeholders.Aggregate(token, (t, p) => t.Replace(p.Name, p.Sample, StringComparison.Ordinal));

    private static string? CheckArguments(string[] args, List<string> written)
    {
        var registry = CliApp.GetRegistryForTestsInternal();
        if (args is ["sync", ..])
        {
            var rest = args.Skip(1).SkipWhile(a => a == "--json").ToArray();
            if (rest.Length == 0)
                return "`sync` needs a verb";
            var command = registry.FirstOrDefault(c => c.Group == "sync" && c.Name == rest[0]);
            if (command is not ISyncArgumentCheck check)
                return "unknown sync command";
            return check.Accepts(rest[1..]) ? null : "the sync command does not take these arguments";
        }

        int words;
        if (args.Length > 1 && registry.Any(c => c.Group == args[0] && c.Name == args[1]))
            words = 2;
        // `ui` is the host program's, not in the registry
        else if (args.Length > 0 && (args[0] == "ui" || registry.Any(c => c.Group is null && c.Name == args[0])))
            words = 1;
        else
            return "unknown command";

        return written.Skip(words).All(a => Placeholders.Any(p => p.Name == a))
            ? null
            : "only `sync` commands may be written with anything but placeholders";
    }

    /// <summary>The tokens with each <c>[…]</c> part left out and put in.</summary>
    private static IEnumerable<List<string>> Variants(List<string> tokens)
    {
        var open = tokens.IndexOf("[");
        var close = open < 0 ? -1 : MatchingBracket(tokens, open);
        if (close < 0)
        {
            yield return tokens;
            yield break;
        }
        var head = tokens.Take(open).ToList();
        var inner = tokens.GetRange(open + 1, close - open - 1);
        foreach (var tail in Variants(tokens.Skip(close + 1).ToList()))
        {
            yield return [.. head, .. tail];
            foreach (var part in Variants(inner))
                yield return [.. head, .. part, .. tail];
        }
    }

    private static int MatchingBracket(List<string> tokens, int open)
    {
        var depth = 0;
        for (var i = open; i < tokens.Count; i++)
        {
            if (tokens[i] == "[")
                depth++;
            else if (tokens[i] == "]" && --depth == 0)
                return i;
        }
        return -1;
    }

    // ---- splitting a line of code into commands ---------------------------------------------------------------------

    /// <summary>
    /// The commands of one line: split at <c>|</c>, <c>&amp;</c> and <c>;</c>, quotes removed, redirections and a
    /// trailing comment dropped, a prompt and leading <c>NAME=value</c> words skipped.
    /// </summary>
    private static List<List<string>> Segments(string text)
    {
        text = Prompt().Replace(text, "");
        var segments = new List<List<string>> { new() };
        var token = new StringBuilder();
        var depth = 0;
        var isTarget = false; // the next word is a redirection's

        void End()
        {
            if (token.Length == 0)
                return;
            var word = token.ToString();
            token.Clear();
            if (isTarget)
                isTarget = false;
            else if (segments[^1].Count > 0 || !Assignment().IsMatch(word))
                segments[^1].Add(word);
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var placeholder = c == '<' ? Placeholder().Match(text, i) : null;
            if (placeholder is { Success: true })
            {
                token.Append(placeholder.Value);
                i += placeholder.Length - 1;
            }
            else if (c is '"' or '\'' && text.IndexOf(c, i + 1) is var end && end > i)
            {
                token.Append(text, i + 1, end - i - 1);
                i = end;
            }
            else if (char.IsWhiteSpace(c))
            {
                End();
            }
            else if (c == '#' && token.Length == 0)
            {
                break;
            }
            else if (c is '[' or ']')
            {
                End();
                depth += c == '[' ? 1 : -1;
                segments[^1].Add(c.ToString());
            }
            else if (c is '>' or '<')
            {
                if (token.ToString() is "1" or "2")
                    token.Clear();
                End();
                while (i + 1 < text.Length && text[i + 1] is '>' or '&')
                    i++;
                isTarget = true;
            }
            else if (c is '|' or '&' or ';' && depth <= 0)
            {
                End();
                isTarget = false;
                segments.Add([]);
            }
            else
            {
                token.Append(c);
            }
        }
        End();
        return segments;
    }

    // ---- finding the code in the Markdown ---------------------------------------------------------------------------

    /// <summary>
    /// The logical lines of the fenced blocks and the inline code spans, and where a fence that is never closed opened.
    /// </summary>
    private static (List<Code> Found, int? OpenFence) Extract(string markdown)
    {
        var found = new List<Code>();
        var prose = new StringBuilder(); // one block of text: a span may wrap inside it, not past it
        var proseLine = 0;
        string? fence = null;
        var continued = "";
        var fenceLine = 0;
        var lines = markdown.Replace("\r\n", "\n").Split('\n');

        void EndProse()
        {
            foreach (Match span in Span().Matches(prose.ToString()))
            {
                var line = proseLine + prose.ToString(0, span.Index).Count(c => c == '\n');
                found.Add(new Code(span.Groups["code"].Value.Replace('\n', ' ').Trim(), line));
            }
            prose.Clear();
        }

        void EndContinued(int line)
        {
            if (continued.Length > 0)
                found.Add(new Code(continued.Trim(), line));
            continued = "";
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = Quote().Replace(lines[i], "").Trim();
            var marker = Fence().Match(line);
            if (fence is not null)
            {
                if (marker.Success && marker.Value.StartsWith(fence, StringComparison.Ordinal) && marker.Length == line.Length)
                {
                    EndContinued(i);
                    fence = null;
                }
                // a comment does not continue
                else if (line.EndsWith('\\') && !line.StartsWith('#'))
                {
                    continued += line[..^1].TrimEnd() + " ";
                }
                else
                {
                    found.Add(new Code((continued + line).Trim(), i + 1));
                    continued = "";
                }
            }
            else if (Opener(line) is { } opener)
            {
                EndProse();
                fence = opener;
                fenceLine = i + 1;
            }
            else
            {
                if (line.Length == 0 || BlockStart().IsMatch(line))
                    EndProse();
                if (prose.Length == 0)
                    proseLine = i + 1;
                else
                    prose.Append('\n');
                // in a table `\|` is a pipe, also inside a span
                prose.Append(line.StartsWith('|') ? line.Replace("\\|", "|", StringComparison.Ordinal) : line);
            }
        }
        EndProse();
        EndContinued(lines.Length);
        return (found, fence is null ? null : fenceLine);
    }

    /// <summary>The fence that <paramref name="line"/> opens, also as the first thing of a list item; else null.</summary>
    private static string? Opener(string line)
    {
        line = ListMarker().Replace(line, "");
        var marker = Fence().Match(line);
        // after backticks, another backtick makes the line a code span
        return marker.Success && (marker.Value[0] == '~' || line.IndexOf('`', marker.Length) < 0) ? marker.Value : null;
    }

    /// <summary>A script or the engine, by path or name.</summary>
    [GeneratedRegex(@"(\.c?js|(^|[/\\])total-recall(\.exe)?)$")]
    private static partial Regex Runner();

    [GeneratedRegex(@"total-recall\s+sync\s+\w")]
    private static partial Regex SyncCommand();

    [GeneratedRegex(@"^([-*+]|\d+[.)])\s+")]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"^(`{3,}|~{3,})")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^(\s*>)+ ?")]
    private static partial Regex Quote();

    [GeneratedRegex(@"^([-*+]\s|\d+[.)]\s|#{1,6}\s|\|)")]
    private static partial Regex BlockStart();

    [GeneratedRegex(@"(?<!`)(?<ticks>`+)(?!`)(?<code>.+?)(?<!`)\k<ticks>(?!`)", RegexOptions.Singleline)]
    private static partial Regex Span();

    [GeneratedRegex(@"^\s*(\$|PS[^>]*>)\s+")]
    private static partial Regex Prompt();

    [GeneratedRegex(@"\G<[^<>\s](?:[^<>]*[^<>\s])?>")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=|^\$env:")]
    private static partial Regex Assignment();
}
