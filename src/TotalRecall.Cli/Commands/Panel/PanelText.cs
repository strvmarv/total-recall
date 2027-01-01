// src/TotalRecall.Cli/Commands/Panel/PanelText.cs
//
// The plain output the panel commands share.

using System.IO;
using System.Linq;

namespace TotalRecall.Cli.Commands.Panel;

internal static class PanelText
{
    // one fact per line: a value's control characters must not start another
    public static void Line(TextWriter output, string indent, string name, string? value) =>
        output.WriteLine($"{indent}{name}: {(value is null ? "-" : string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c)))}");

    // memory text is data: every line of it stays behind the bar
    public static void TextLines(TextWriter output, string indent, string? text)
    {
        if (text is null)
            return;
        foreach (var line in text.Split('\n'))
            output.WriteLine($"{indent}| {line}");
    }
}
