// src/TotalRecall.Cli/Commands/Panel/PanelReviewCommand.cs
//
// `total-recall panel review [show <id>] [--json]`: what git sync holds for the
// person, for the panel's Sync view. Read-only. Exits 0 whatever could be read;
// a list or item that could not be read is null (plain output: "unknown").

using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using TotalRecall.Cli.Commands.Sync;
using TotalRecall.Infrastructure.Diagnostics;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Panel;

namespace TotalRecall.Cli.Commands.Panel;

public sealed class PanelReviewCommand : ICliCommand
{
    private const string Usage = "Usage: total-recall panel review [show <id>] [--json]";

    private readonly Func<ReviewEnvironment> _environment;
    private readonly TextWriter? _out;
    private readonly TextWriter? _err;

    public PanelReviewCommand()
    {
        // the probe is made and never used here; the process ends with the command
        _environment = static () => SyncSetupFactory.CreateReview(static line => Console.Error.WriteLine(line), out _);
    }

    public PanelReviewCommand(Func<ReviewEnvironment> environment, TextWriter output, TextWriter error)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _out = output ?? throw new ArgumentNullException(nameof(output));
        _err = error ?? throw new ArgumentNullException(nameof(error));
    }

    public string Name => "review";
    public string? Group => "panel";
    public string Description => "Print what git sync holds for you, as the Claude Code panel shows it (read-only)";

    public Task<int> RunAsync(string[] args) => Task.FromResult(Execute(args));

    private int Execute(string[] args)
    {
        var json = false;
        string? id = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--json")
            {
                json = true;
            }
            else if (args[i] == "show" && id is null && i + 1 < args.Length)
            {
                id = args[++i]; // whatever it is: an id may start with a dash
            }
            else
            {
                (_err ?? Console.Error).WriteLine(Usage);
                return 2;
            }
        }

        PanelReviewReader? reader = null;
        try
        {
            reader = new PanelReviewReader(_environment());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ExceptionLogger.LogChain("[total-recall] panel review: the settings could not be read", ex);
        }

        var output = _out ?? Console.Out;
        if (id is null)
        {
            var items = reader?.List();
            if (json)
                output.WriteLine(PanelReviewReader.ToJson(items));
            else
                PrintList(output, items);
        }
        else
        {
            var detail = reader?.Show(id) ?? new PanelReviewDetail(null, null);
            if (json)
                output.WriteLine(PanelReviewReader.ToJson(detail));
            else
                PrintDetail(output, detail);
        }
        return 0;
    }

    private static void PrintList(TextWriter output, System.Collections.Generic.IReadOnlyList<PanelReviewItem>? items)
    {
        if (items is null)
        {
            output.WriteLine("items: unknown");
            return;
        }
        if (items.Count == 0)
            output.WriteLine("items: none");
        foreach (var item in items)
        {
            PanelText.Line(output, "", "kind", item.Kind);
            PanelText.Line(output, "  ", "id", item.Id);
            PanelText.Line(output, "  ", "state", item.State);
            PanelText.Line(output, "  ", "direction", item.Direction);
            PanelText.Line(output, "  ", "arrived at", item.ArrivedAt?.ToString(CultureInfo.InvariantCulture));
            PanelText.Line(output, "  ", "reason", item.Reason);
            PanelText.Line(output, "  ", "preview", item.Preview);
        }
    }

    private static void PrintDetail(TextWriter output, PanelReviewDetail detail)
    {
        if (detail.Reviews is null)
        {
            output.WriteLine("item: unknown");
            return;
        }
        if (detail.Reviews.Count == 0 && detail.HeldBack is null)
            output.WriteLine("item: nothing held");
        foreach (var review in detail.Reviews)
        {
            PanelText.Line(output, "", "review", review.Kind);
            PanelText.Line(output, "  ", "state", review.State);
            PanelText.Line(output, "  ", "direction", review.Direction);
            PanelText.Line(output, "  ", "cause", review.Cause);
            PanelText.Line(output, "  ", "hash", review.Hash);
            PanelText.Line(output, "  ", "machine", review.Machine);
            PanelText.Line(output, "  ", "project", review.Project);
            PanelText.Line(output, "  ", "scope", review.Scope);
            PanelText.Line(output, "  ", "unreadable", review.Unreadable ? "true" : "false");
            PanelText.Line(output, "  ", "too long", review.TooLong ? "true" : "false");
            foreach (var text in review.Texts)
            {
                PanelText.Line(output, "  ", "text from", text.Source);
                if (text.Loser is { } n)
                    PanelText.Line(output, "    ", "loser", n.ToString(CultureInfo.InvariantCulture));
                PanelText.Line(output, "    ", "side", text.Side);
                PanelText.Line(output, "    ", "machine", text.Machine);
                PanelText.Line(output, "    ", "stamp", text.Stamp);
                PanelText.TextLines(output, "    ", text.Text);
            }
        }
        if (detail.HeldBack is { } held)
        {
            PanelText.Line(output, "", "held back", held.Reason);
            PanelText.Line(output, "  ", "state", held.State);
            PanelText.Line(output, "  ", "tags", held.Tags.Count == 0 ? null : string.Join(", ", held.Tags));
            PanelText.Line(output, "  ", "project", held.Project);
            PanelText.Line(output, "  ", "scope", held.Scope);
            PanelText.Line(output, "  ", "hash", held.Hash);
            PanelText.TextLines(output, "  ", held.Text);
        }
    }
}
