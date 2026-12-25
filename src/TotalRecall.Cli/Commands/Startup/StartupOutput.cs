// src/TotalRecall.Cli/Commands/Startup/StartupOutput.cs
//
// The texts a session starts with: the memory within a host's size limit, or why
// it is missing. Pure: entries in, text out.

using System;
using System.Collections.Generic;
using System.Linq;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Memory;

namespace TotalRecall.Cli.Commands.Startup;

/// <summary>The text for the model and the message for the person; null for none.</summary>
internal sealed record StartupOutput(string? ForModel, string? ForPerson)
{
    private const string Intro = "Memory from earlier sessions, loaded by total-recall.";
    private const string HotHeader = "\n\n## Hot memories\n";

    // Without the reason, a model may tell the person that no memory was loaded.
    private const string SkipMemory = "the total-recall tool `session_start` with `skip_memory: true`, "
        + "which leaves this memory out of its result because you already have it.";

    public static readonly StartupOutput Nothing = new(null, null);

    /// <summary>
    /// For a conversation that went on and holds what its start put in, which this command can't see. So the model is
    /// told to look.
    /// </summary>
    public static readonly StartupOutput StillThere = new(
        $"If this conversation holds a message that starts with \"{Intro}\" and names no missing pinned directives, "
        + $"call {SkipMemory} Otherwise call `session_start` without `skip_memory`.",
        null);

    public static StartupOutput NotLoaded(string reason, string tool) => new(
        $"total-recall could not load the pinned directives and memories into this session: {reason}. "
        + $"The total-recall tool `{tool}` returns them: call it before you start on the task.",
        $"total-recall: your memory was not loaded into this session: {reason}.");

    /// <summary>
    /// The pins, then as much of the hot tier as fits. A pin is there whole or not at all: when they don't all fit, the
    /// shortest are kept, which leaves out the fewest, and both texts say how many are missing. When they all
    /// fit, the model is asked not to load the memory a second time.
    /// </summary>
    /// <param name="hotTokens">The configured token budget of the hot tier, which the pins use first, as in <c>session_start</c>.</param>
    /// <param name="tool">The tool that returns every pin.</param>
    public static StartupOutput Loaded(
        IReadOnlyList<Entry> pinnedMemories, IReadOnlyList<Entry> pinnedKnowledge, IReadOnlyList<Entry> hot,
        int hotTokens, int maxChars, string tool)
    {
        var total = pinnedMemories.Count + pinnedKnowledge.Count;
        var sent = new HashSet<Entry>(pinnedMemories.Concat(pinnedKnowledge), ReferenceEqualityComparer.Instance);
        var text = Render();
        if (text.Length > maxChars)
        {
            var byLength = sent.OrderBy(pin => pin.Content.Length).ToList();
            sent.Clear();
            text = Render();
            foreach (var pin in byLength)
            {
                sent.Add(pin);
                var longer = Render();
                if (longer.Length > maxChars)
                {
                    sent.Remove(pin);
                    break;
                }
                text = longer;
            }
        }

        var hotText = FitHot(
            hot, maxChars - text.Length - HotHeader.Length, hotTokens - HotContextBuilder.HeuristicEstimateTokens(Pins()));
        if (total == 0 && hotText.Length == 0)
            return Nothing;
        if (hotText.Length > 0)
            text += HotHeader + hotText;

        return new StartupOutput(text, sent.Count == total
            ? null
            : $"total-recall: {sent.Count} of {total} pinned memories were loaded into this session, the rest did not fit. "
              + "Shorten or unpin some to load them all.");

        string Pins() => PinnedBlockRenderer.Render(
            pinnedMemories.Where(sent.Contains).ToList(), pinnedKnowledge.Where(sent.Contains).ToList()).Block;

        string Render()
        {
            var notice = sent.Count == total
                ? $" Call {SkipMemory}"
                : $"\n\nIncomplete: {total - sent.Count} of {total} pinned directives did not fit and are missing here. "
                  + $"The total-recall tool `{tool}` returns all of them: call it before you start on the task.";
            var pins = Pins();
            return Intro + notice + (pins.Length > 0 ? "\n\n" + pins : "");
        }
    }

    /// <summary>
    /// The hot tier within both budgets. The builder takes one, so it counts characters, and an entry whose share of
    /// the tokens is larger than its share of the characters counts for that share.
    /// </summary>
    private static string FitHot(IReadOnlyList<Entry> hot, int chars, int tokens)
    {
        if (chars <= 0 || tokens <= 0)
            return "";

        int Size(string text) => Math.Max(
            text.Length, (int)Math.Ceiling((double)HotContextBuilder.HeuristicEstimateTokens(text) * chars / tokens));
        // one less: the builder doesn't count the line break before an entry it shortens
        var context = HotContextBuilder.BuildContext(
            hot, new BuildContextOptions { TokenBudget = chars - 1, EstimateTokens = Size, CountTokens = Size }).Context;
        return context.Length <= chars ? context : ""; // too long, the host would cut the pins too
    }
}
