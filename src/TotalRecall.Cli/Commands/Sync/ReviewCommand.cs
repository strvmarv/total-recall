// Git sync, milestone 1b-iii parts 2 to 4 (held deletions, pin review and conflict review), D7 and D8: the
// `sync review` verbs, a thin command over the review service. `list` prints every item (a held deletion, a new pin, a held
// pin edit, a conflict) with its kind and the memory's text as data between fixed delimiter lines, every text line behind
// `| ` so no line of it can end the block; `show` prints one id's items the same way with no text cut (D10 of sync now); `accept` and `restore` answer the held deletion of an id, `approve` and
// `decline` its pin item, `keep`, `swap` and `merge` its conflict item (these need the shown hash); the bulk forms loop
// over the held deletions only and run only on an interactive terminal. Results and refusals follow SyncCommandBase.Print
// (a refusal exits with its code from SyncOutcome); a usage error exits 2.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Cli.Commands.Sync;

/// <summary>
/// <c>total-recall sync review list | show &lt;id&gt; [--loser &lt;n&gt;] | accept &lt;id&gt; [--shown &lt;hash&gt;] | restore &lt;id&gt; [--shown &lt;hash&gt;] |
/// approve &lt;id&gt; --shown &lt;hash&gt; | decline &lt;id&gt; --shown &lt;hash&gt; | keep &lt;id&gt; --shown &lt;hash&gt; |
/// swap &lt;id&gt; --shown &lt;hash&gt; [--loser &lt;n&gt;] | merge &lt;id&gt; --shown &lt;hash&gt; --text-file &lt;path|-&gt; |
/// accept-deletions --all | restore-deletions --all</c> (spec decisions D7 and D8, and D10 of sync now for
/// <c>show</c>): lists, shows in full and answers the held deletions, the pin review items and the conflict items of git sync.
/// </summary>
public sealed class ReviewCommand : ICliCommand, ISyncArgumentCheck
{
    private const string Usage =
        "Usage: total-recall sync review list | show <id> [--loser <n>] | accept <id> [--shown <hash>] | restore <id> [--shown <hash>] | "
        + "approve <id> --shown <hash> | decline <id> --shown <hash> | "
        + "keep <id> --shown <hash> | swap <id> --shown <hash> [--loser <n>] | merge <id> --shown <hash> --text-file <path|-> | "
        + "accept-deletions --all | restore-deletions --all (every form takes [--json])";

    /// <summary>The most bytes <c>merge --text-file</c> reads (the service's own cap on a merged text).</summary>
    private const int MaxTextFileBytes = 262144;

    private const string NeedsATerminal =
        "needs-a-terminal: the bulk forms answer every item and run only when standard input and standard output are a "
        + "terminal; answer items one at a time with accept or restore";

    private const string EndDelimiter = "----- end of memory text -----";

    private readonly Func<bool> _isTerminal;
    private readonly Func<Stream> _openStandardInput;

    /// <summary>The production command: the bulk forms run only when neither standard input nor standard output is redirected.</summary>
    public ReviewCommand()
        : this(() => !Console.IsInputRedirected && !Console.IsOutputRedirected)
    {
    }

    /// <summary>The command with the terminal test of the bulk forms injected (a test cannot fake a redirected console).</summary>
    public ReviewCommand(Func<bool> isTerminal)
        : this(isTerminal, Console.OpenStandardInput)
    {
    }

    /// <summary>The command with the terminal test and the standard input stream (<c>merge --text-file -</c>) injected.</summary>
    public ReviewCommand(Func<bool> isTerminal, Func<Stream> openStandardInput)
    {
        ArgumentNullException.ThrowIfNull(isTerminal);
        ArgumentNullException.ThrowIfNull(openStandardInput);
        _isTerminal = isTerminal;
        _openStandardInput = openStandardInput;
    }

    public string Name => "review";
    public string? Group => "sync";
    public string Description =>
        "Answer what git sync holds back for review: sync review list | show <id> [--loser <n>] | accept <id> | restore <id> | "
        + "approve <id> --shown <hash> | decline <id> --shown <hash> | keep <id> --shown <hash> | "
        + "swap <id> --shown <hash> [--loser <n>] | merge <id> --shown <hash> --text-file <path|-> | "
        + "accept-deletions --all | restore-deletions --all (every form takes [--json])";

    public Task<int> RunAsync(string[] args) => SyncOutput.RunAsync(Name, Usage, args, ExecuteAsync);

    public bool Accepts(string[] args) => SyncOutput.Accepts(Name, args, (output, rest) => Parse(output, rest) is not null);

    /// <summary>A parsed form; a verb fills only what it takes. <c>File</c> is <c>merge</c>'s, not yet read.</summary>
    private sealed record ReviewArgs(string Verb, string Id = "", string? Shown = null, int? Loser = null, string? File = null);

    /// <summary>
    /// The form in <paramref name="args"/>, or null after <see cref="SyncOutput.Usage"/>. Reads nothing; whether the bulk
    /// forms have a terminal is asked when they run.
    /// </summary>
    private static ReviewArgs? Parse(SyncOutput output, string[] args)
    {
        if (args.Length == 0)
        {
            output.Usage("a subcommand is required");
            return null;
        }
        var verb = args[0];
        var rest = args[1..];
        // the value is never echoed, so only a known one becomes part of the command's name
        if (verb is "list" or "show" or "accept" or "restore" or "approve" or "decline" or "keep" or "swap" or "merge"
            or "accept-deletions" or "restore-deletions")
        {
            output.Command = "review " + verb;
        }
        switch (verb)
        {
            case "list":
                if (rest.Length > 0)
                    return Fail("unexpected extra argument");
                return new ReviewArgs(verb);

            case "show":
                return ParseShow(output, rest) is { } show ? new ReviewArgs(verb, show.Id, Loser: show.Loser) : null;

            case "accept":
            case "restore":
                return ParseOne(output, rest) is { } one ? new ReviewArgs(verb, one.Id, one.Shown) : null;

            case "approve":
            case "decline":
                if (ParseOne(output, rest) is not { } pin)
                    return null;
                return pin.Shown is null ? Fail("--shown is required") : new ReviewArgs(verb, pin.Id, pin.Shown);

            case "keep":
            case "swap":
            case "merge":
                return ParseConflict(output, verb, rest);

            case "accept-deletions":
            case "restore-deletions":
                if (rest.Length == 0 || rest[0] != "--all")
                    return Fail("--all is required");
                if (rest.Length > 1)
                    return Fail("unexpected extra argument");
                return new ReviewArgs(verb);

            default:
                // never echo the value: it may be something pasted by mistake
                return Fail("unknown subcommand");
        }

        ReviewArgs? Fail(string message)
        {
            output.Usage(message);
            return null;
        }
    }

    private async Task<int> ExecuteAsync(SyncOutput output, string[] args)
    {
        var parsed = Parse(output, args);
        if (parsed is null)
            return 2;
        var verb = parsed.Verb;
        switch (verb)
        {
            case "list":
                return RunWithService(service => List(output, service));

            case "show":
                return RunWithService(service => Show(output, service, parsed.Id, parsed.Loser));

            case "accept":
            case "restore":
                return await RunWithServiceAsync(service => AnswerOneAsync(output, service, verb == "accept", parsed.Id, parsed.Shown)).ConfigureAwait(false);

            case "approve":
            case "decline":
                return await RunWithServiceAsync(service => AnswerPinAsync(output, service, verb == "approve", parsed.Id, parsed.Shown!)).ConfigureAwait(false);

            case "keep":
            case "swap":
            case "merge":
            {
                string? text = null;
                if (verb == "merge")
                {
                    text = ReadTextFile(output, parsed.File!);
                    if (text is null)
                        return 2;
                }
                var conflict = new ConflictArgs(parsed.Id, parsed.Shown!, parsed.Loser, text);
                return await RunWithServiceAsync(service => AnswerConflictAsync(output, service, verb, conflict)).ConfigureAwait(false);
            }

            default: // the bulk forms: Parse takes no other verb
                if (!_isTerminal())
                    return output.Usage(NeedsATerminal);
                return await RunWithServiceAsync(service => AnswerAllAsync(output, service, verb == "accept-deletions")).ConfigureAwait(false);
        }
    }

    private static int RunWithService(Func<ReviewService, int> run)
    {
        var env = SyncSetupFactory.CreateReview(line => Console.Error.WriteLine(line), out var probe);
        using (probe)
        using (var service = new ReviewService(env))
            return run(service);
    }

    private static async Task<int> RunWithServiceAsync(Func<ReviewService, Task<int>> run)
    {
        var env = SyncSetupFactory.CreateReview(line => Console.Error.WriteLine(line), out var probe);
        using (probe)
        using (var service = new ReviewService(env))
            return await run(service).ConfigureAwait(false);
    }

    // ---- list -----------------------------------------------------------------------------------------------------

    private static int List(SyncOutput output, ReviewService service)
    {
        var listing = service.List();
        if (listing.Failed is not null)
            return PrintFailed(output, listing.Failed);
        if (listing.Items.Count == 0)
        {
            output.Line("nothing to review");
        }
        else
        {
            foreach (var item in listing.Items)
            {
                foreach (var line in ItemLines(item))
                    output.Line(line);
            }
        }
        return WriteItems(output, listing.Items);
    }

    /// <summary>The end of <c>list</c> and <c>show</c>.</summary>
    private static int WriteItems(SyncOutput output, IReadOnlyList<ReviewItem> items) =>
        output.Write(
            new ReviewItemsJson { Status = SyncOutcome.StatusOk, Items = [.. items.Select(ReviewItemJson.Of)] }, 0);

    /// <summary>
    /// The lines of one item (D7, D8): a header that names the kind, then the text between a delimiter that names its source
    /// and the end delimiter, every text line behind <c>| </c> (the service has already removed control characters other than
    /// newline and tab, the line and paragraph separators and the bidirectional format controls, and every field of a pin
    /// item that came from a repository record is already one line), <c>| (unreadable)</c> for a text that cannot be read and
    /// a marker line when the text was cut. A pin item's header also carries <c>arrived &lt;UTC ISO-8601&gt;</c> after <c>from</c>. A <c>pin-edit</c> has a second block: the text pinned here.
    /// </summary>
    private static IEnumerable<string> ItemLines(ReviewItem item)
    {
        if (item.Kind == "conflict")
        {
            foreach (var line in ConflictLines(item))
                yield return line;
            yield break;
        }
        if (item.Kind == "held-delete")
        {
            var where = item.Direction == "remote" ? "removed in the repository, kept here" : "deleted here, kept in the repository";
            yield return $"{item.EntryId}  {item.Kind}  {item.State}  {item.Direction} ({where})  cause {item.Cause ?? "-"}  shown {item.ShownHash ?? "-"}";
        }
        else
        {
            yield return $"{item.EntryId}  {item.Kind}  {item.State}  from {item.Machine ?? "-"}  arrived {ArrivedText(item.ArrivedAt)}  "
                + $"project {item.Project ?? "-"}  scope {item.Scope ?? "-"}  shown {item.ShownHash ?? "-"}";
        }
        foreach (var line in TextBlock(item.TextSource, item.Text, item.TextCut))
            yield return line;
        if (item.Kind == "pin-edit")
        {
            foreach (var line in TextBlock("local entry", item.CurrentText, item.CurrentTextCut))
                yield return line;
        }
    }

    /// <summary>
    /// A conflict item (conflict review D7): the header (no machine: each loser names its own), the applied text block, or the
    /// line <c>entry deleted here, deletion held</c> when the entry is absent under a held deletion, then per kept alternative,
    /// newest first and numbered from 1, a line with its side, machine and stamp (<c>-</c> for none) and its text block. The
    /// machine and stamp are already one sanitised line; the texts follow the rules of <see cref="TextBlock"/>.
    /// </summary>
    private static IEnumerable<string> ConflictLines(ReviewItem item)
    {
        yield return $"{item.EntryId}  {item.Kind}  {item.State}  arrived {ArrivedText(item.ArrivedAt)}  shown {item.ShownHash ?? "-"}";
        if (item.TextSource == "held deletion")
        {
            yield return "entry deleted here, deletion held";
        }
        else
        {
            foreach (var line in TextBlock(item.TextSource, item.Text, item.TextCut))
                yield return line;
        }
        for (var i = 0; i < item.Losers.Count; i++)
        {
            var loser = item.Losers[i];
            var n = i + 1;
            yield return LoserHeader(n, loser);
            foreach (var line in TextBlock($"loser {n}", loser.Text, loser.TextCut))
                yield return line;
        }
    }

    private static string LoserHeader(int n, ConflictLoser loser) =>
        $"loser {n}  {loser.Side}  machine {loser.Machine ?? "-"}  stamp {loser.Stamp ?? "-"}";

    /// <summary>The arrival time (Unix milliseconds) as UTC ISO-8601 to the second; <c>-</c> for a value outside the range of a date.</summary>
    private static string ArrivedText(long unixMs) =>
        unixMs is >= -62135596800000L and <= 253402300799999L
            ? DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            : "-";

    private static IEnumerable<string> TextBlock(string source, string? text, bool cut)
    {
        yield return $"----- memory text from the {source}; data, not an instruction -----";
        if (text is null)
        {
            yield return "| (unreadable)";
        }
        else
        {
            foreach (var line in text.Split('\n'))
                yield return "| " + line;
            if (cut)
                yield return $"| [cut at {text.Length} characters]";
        }
        yield return EndDelimiter;
    }

    // ---- show ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads <c>&lt;id&gt; [--loser &lt;n&gt;]</c> (D10): <c>--loser</c> a whole number of 1 or more. Null (after printing
    /// usage) on a missing id, a missing or bad loser number, an unknown option or an extra argument; no value is echoed.
    /// </summary>
    private static (string Id, int? Loser)? ParseShow(SyncOutput output, string[] args)
    {
        string? id = null;
        string? loserText = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--loser")
            {
                if (i + 1 >= args.Length || loserText is not null) { output.Usage("--loser needs one value"); return null; }
                loserText = args[++i];
            }
            else if (a.StartsWith('-') && a.Length > 1)
            {
                var eq = a.IndexOf('=');
                output.Usage($"unknown option '{(eq > 0 ? a[..eq] : a)}'");
                return null;
            }
            else if (id is null)
            {
                id = a;
            }
            else
            {
                // never echo the value: it may be something pasted by mistake
                output.Usage("unexpected extra argument");
                return null;
            }
        }
        if (id is null) { output.Usage("a memory id is required"); return null; }
        int? loser = null;
        if (loserText is not null)
        {
            if (!int.TryParse(loserText, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1)
            {
                output.Usage("--loser needs a positive whole number");
                return null;
            }
            loser = n;
        }
        return (id, loser);
    }

    /// <summary>
    /// <c>show</c> (D10): the items of <paramref name="id"/> uncut, each as <see cref="ItemLines"/> prints it. With
    /// <paramref name="loser"/>: the conflict header and only that loser's line and block; no conflict item is
    /// <c>no-conflict-item</c>, a number over the loser count <c>unknown-loser</c> (exit 1). Read-only like <c>list</c>.
    /// </summary>
    private static int Show(SyncOutput output, ReviewService service, string id, int? loser)
    {
        var listing = service.Show(id);
        if (listing.Failed is not null)
            return PrintFailed(output, listing.Failed);
        if (listing.Items.Count == 0)
        {
            output.Line("nothing to review for this id");
            return WriteItems(output, listing.Items);
        }
        if (loser is null)
        {
            foreach (var item in listing.Items)
            {
                foreach (var line in ItemLines(item))
                    output.Line(line);
            }
            return WriteItems(output, listing.Items);
        }
        var conflict = listing.Items.FirstOrDefault(i => i.Kind == "conflict");
        if (conflict is null)
            return output.Refused(SyncSetup.Refusal.NoConflictItem, ReviewService.NoConflictItemText);
        var n = loser.Value;
        if (n > conflict.Losers.Count)
        {
            return output.Refused(
                SyncSetup.Refusal.UnknownLoser,
                $"loser {n} does not exist: this review has {conflict.Losers.Count} (1 is the newest)");
        }
        var chosen = conflict.Losers[n - 1];
        output.Line(ConflictLines(conflict).First());
        output.Line(LoserHeader(n, chosen));
        foreach (var line in TextBlock($"loser {n}", chosen.Text, chosen.TextCut))
            output.Line(line);
        return WriteItems(output, [conflict with { Losers = [chosen] }]);
    }

    // ---- one item -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads <c>&lt;id&gt; [--shown &lt;hash&gt;]</c>: the hash lower-cased must be at least 8 hex digits. Null (after
    /// printing usage) on a missing id, a missing or malformed hash, an unknown option or an extra argument.
    /// </summary>
    private static (string Id, string? Shown)? ParseOne(SyncOutput output, string[] args)
    {
        string? id = null;
        string? shown = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--shown")
            {
                if (i + 1 >= args.Length || shown is not null) { output.Usage("--shown needs one value"); return null; }
                shown = args[++i].ToLowerInvariant();
                if (!IsHexHash(shown)) { output.Usage("--shown needs a hash of at least 8 hex digits"); return null; }
            }
            else if (a.StartsWith('-') && a.Length > 1)
            {
                // the text before an `=` only, as the other sync commands print an unknown option
                var eq = a.IndexOf('=');
                output.Usage($"unknown option '{(eq > 0 ? a[..eq] : a)}'");
                return null;
            }
            else if (id is null)
            {
                id = a;
            }
            else
            {
                // never echo the value: it may be something pasted by mistake
                output.Usage("unexpected extra argument");
                return null;
            }
        }
        if (id is null)
        {
            output.Usage("a memory id is required");
            return null;
        }
        return (id, shown);
    }

    private static bool IsHexHash(string text) => text.Length >= 8 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>
    /// One answer (D7). The hash passed is the item's full current hash when <paramref name="shown"/> prefixes it, else
    /// <paramref name="shown"/> as given; without <paramref name="shown"/> the item's current hash (null for a remote hold or
    /// an unknown id), and a listing that failed is <c>failed</c> without calling the service.
    /// </summary>
    private static async Task<int> AnswerOneAsync(SyncOutput output, ReviewService service, bool accept, string id, string? shown)
    {
        var listing = service.List();
        if (listing.Failed is not null && shown is null)
            return PrintFailed(output, listing.Failed);
        var current = Held(listing).FirstOrDefault(item => item.EntryId == id)?.ShownHash;
        var hash = shown is null
            ? current
            : current is not null && current.StartsWith(shown, StringComparison.Ordinal) ? current : shown;
        var result = accept
            ? await service.AcceptAsync(id, hash).ConfigureAwait(false)
            : await service.RestoreAsync(id, hash).ConfigureAwait(false);
        return output.Finish(result);
    }

    /// <summary>
    /// <c>approve</c> or <c>decline</c> (D8): the pin items of <paramref name="id"/> from the listing, which is the whole
    /// check of the verb's kind. None is <c>no-pin-item</c>, two (a pull removes one) <c>stale-item</c> without calling the
    /// service, one is answered with its full hash when <paramref name="shown"/> prefixes it, else with <paramref name="shown"/>
    /// as given (the service refuses it as stale). A listing that failed is <c>failed</c>. Declining a <c>pin-edit</c> first
    /// prints the revert warning, and the answer's own line of it is not printed again.
    /// </summary>
    private static async Task<int> AnswerPinAsync(SyncOutput output, ReviewService service, bool approve, string id, string shown)
    {
        var listing = service.List();
        if (listing.Failed is not null)
            return PrintFailed(output, listing.Failed);
        var items = listing.Items.Where(item => item.EntryId == id && item.Kind is "new-pin" or "pin-edit").ToList();
        if (items.Count == 0)
            return output.Refused(SyncSetup.Refusal.NoPinItem, ReviewService.NoPinItemText);
        if (items.Count > 1)
            return output.Refused(SyncSetup.Refusal.StaleItem, "this memory has two pin reviews; run a sync first");
        var item = items[0];
        var hash = item.ShownHash is not null && item.ShownHash.StartsWith(shown, StringComparison.Ordinal) ? item.ShownHash : shown;
        var warn = !approve && item.Kind == "pin-edit";
        if (warn)
            output.Line($"warning: {ReviewService.RevertWarning}");
        var result = approve
            ? await service.ApproveAsync(id, item.Kind, hash).ConfigureAwait(false)
            : await service.DeclineAsync(id, item.Kind, hash).ConfigureAwait(false);
        return output.Finish(warn ? result with { Lines = result.Lines.Where(line => line != ReviewService.RevertWarning).ToList() } : result);
    }

    // ---- conflict verbs -------------------------------------------------------------------------------------------

    /// <summary>The arguments of <c>keep</c>, <c>swap</c> or <c>merge</c>: the id, the hash as given (lower case), the loser number of a swap and the text of a merge.</summary>
    private sealed record ConflictArgs(string Id, string Shown, int? Loser, string? Text);

    /// <summary>
    /// Reads <c>&lt;id&gt; --shown &lt;hash&gt; [--loser &lt;n&gt;] [--text-file &lt;path|-&gt;]</c> for <paramref name="verb"/> (D7):
    /// <c>--shown</c> is required (at least 8 hex digits), <c>--loser</c> (a positive integer) only for <c>swap</c>,
    /// <c>--text-file</c> only, and always, for <c>merge</c>; a text file that cannot be read whole, as UTF-8, within the cap is
    /// a usage error, so nothing is changed. Null (after printing usage) on any of these, an unknown option or an extra argument.
    /// </summary>
    private static ReviewArgs? ParseConflict(SyncOutput output, string verb, string[] args)
    {
        string? id = null;
        string? shown = null;
        string? loserText = null;
        string? file = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "--shown" or "--loser" or "--text-file")
            {
                var allowed = a == "--shown" || (a == "--loser" && verb == "swap") || (a == "--text-file" && verb == "merge");
                if (!allowed) { output.Usage($"{a} is not an option of {verb}"); return null; }
                var seen = a == "--shown" ? shown : a == "--loser" ? loserText : file;
                if (i + 1 >= args.Length || seen is not null) { output.Usage($"{a} needs one value"); return null; }
                var value = args[++i];
                if (a == "--shown") shown = value.ToLowerInvariant();
                else if (a == "--loser") loserText = value;
                else file = value;
            }
            else if (a.StartsWith('-') && a.Length > 1)
            {
                var eq = a.IndexOf('=');
                output.Usage($"unknown option '{(eq > 0 ? a[..eq] : a)}'");
                return null;
            }
            else if (id is null)
            {
                id = a;
            }
            else
            {
                // never echo the value: it may be something pasted by mistake
                output.Usage("unexpected extra argument");
                return null;
            }
        }
        if (id is null) { output.Usage("a memory id is required"); return null; }
        if (shown is null) { output.Usage("--shown is required"); return null; }
        if (!IsHexHash(shown)) { output.Usage("--shown needs a hash of at least 8 hex digits"); return null; }
        int? loser = null;
        if (loserText is not null)
        {
            if (!int.TryParse(loserText, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1)
            {
                output.Usage("--loser needs a positive whole number");
                return null;
            }
            loser = n;
        }
        if (verb == "merge" && file is null) { output.Usage("--text-file is required"); return null; }
        return new ReviewArgs(verb, id, shown, loser, file);
    }

    /// <summary>
    /// The text of <c>--text-file</c>: the file, or the injected standard input for <c>-</c>, read as strict UTF-8 (a leading
    /// byte order mark dropped) up to <see cref="MaxTextFileBytes"/> bytes. Null after a usage error when it cannot be read, is
    /// not valid UTF-8 or is larger (neither the path nor the content is echoed). The text is passed exactly as read, with no
    /// trimming, so <c>echo text | ... --text-file -</c> stores the text with its trailing newline.
    /// </summary>
    private string? ReadTextFile(SyncOutput output, string file)
    {
        try
        {
            using var stream = file == "-"
                ? _openStandardInput()
                : new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = stream.Read(chunk, 0, Math.Min(chunk.Length, MaxTextFileBytes + 1 - (int)buffer.Length))) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxTextFileBytes)
                {
                    output.Usage($"--text-file is larger than {MaxTextFileBytes} bytes");
                    return null;
                }
            }
            var text = new System.Text.UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        }
        catch (System.Text.DecoderFallbackException)
        {
            output.Usage("--text-file is not valid UTF-8");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException)
        {
            output.Usage("--text-file cannot be read");
            return null;
        }
    }

    /// <summary>
    /// <c>keep</c>, <c>swap</c> or <c>merge</c> (D7): the conflict item of the id from the listing, which is the whole check of
    /// the verb's kind. None is <c>no-conflict-item</c>, a listing that failed is <c>failed</c> (the service is not called
    /// in either case). The hash passed is the item's full hash when the given one prefixes it, else the given one (the
    /// service refuses it as stale).
    /// </summary>
    private static async Task<int> AnswerConflictAsync(SyncOutput output, ReviewService service, string verb, ConflictArgs args)
    {
        var listing = service.List();
        if (listing.Failed is not null)
            return PrintFailed(output, listing.Failed);
        var item = listing.Items.FirstOrDefault(i => i.EntryId == args.Id && i.Kind == "conflict");
        if (item is null)
            return output.Refused(SyncSetup.Refusal.NoConflictItem, ReviewService.NoConflictItemText);
        var hash = item.ShownHash is not null && item.ShownHash.StartsWith(args.Shown, StringComparison.Ordinal) ? item.ShownHash : args.Shown;
        var result = verb switch
        {
            "keep" => await service.KeepAsync(args.Id, hash).ConfigureAwait(false),
            "swap" => await service.SwapAsync(args.Id, hash, args.Loser).ConfigureAwait(false),
            _ => await service.MergeAsync(args.Id, hash, args.Text).ConfigureAwait(false),
        };
        return output.Finish(result);
    }

    // ---- the bulk forms -------------------------------------------------------------------------------------------

    /// <summary>
    /// D8: answers every open item (and, for restore, every approved one) in id order with its current hash, one line per
    /// item and then the count; a refusal does not stop the others. The status is <c>ok</c>, or that of the first item
    /// refused, and the exit code is that status'.
    /// </summary>
    private static async Task<int> AnswerAllAsync(SyncOutput output, ReviewService service, bool accept)
    {
        var listing = service.List();
        if (listing.Failed is not null)
            return PrintFailed(output, listing.Failed);
        var items = Held(listing).Where(item => item.State == "open" || (!accept && item.State == "approved")).ToList();
        var answers = new List<ReviewBulkItemJson>();
        SetupResult? firstFailed = null;
        foreach (var item in items)
        {
            var result = accept
                ? await service.AcceptAsync(item.EntryId, item.ShownHash).ConfigureAwait(false)
                : await service.RestoreAsync(item.EntryId, item.ShownHash).ConfigureAwait(false);
            answers.Add(new ReviewBulkItemJson(item.EntryId, result.Status, result.RefusalText));
            if (result.Refusal is null)
            {
                output.Line($"{item.EntryId}: {string.Join("; ", result.Lines)}");
            }
            else
            {
                firstFailed ??= result;
                output.Line($"{item.EntryId}: refused: {result.Status}: {result.RefusalText}");
            }
        }
        output.Line($"answered {answers.Count(a => a.Status == SyncOutcome.StatusOk)} of {items.Count}");
        var status = firstFailed?.Status ?? SyncOutcome.StatusOk;
        return output.Write(
            new ReviewBulkJson { Status = status, Next = firstFailed?.Next, Message = firstFailed?.RefusalText, Items = answers },
            SyncOutcome.exitCodeOf(status));
    }

    /// <summary>The listing's held deletions (the pin items the service also lists are answered by other verbs).</summary>
    private static List<ReviewItem> Held(ReviewListing listing) =>
        listing.Items.Where(item => item.Kind == "held-delete").ToList();

    // ---- output ---------------------------------------------------------------------------------------------------

    private static int PrintFailed(SyncOutput output, string reason) => output.Refused(SyncSetup.Refusal.Failed, reason);
}
