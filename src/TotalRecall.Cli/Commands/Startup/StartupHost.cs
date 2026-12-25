// src/TotalRecall.Cli/Commands/Startup/StartupHost.cs
//
// Everything `startup-context` knows about a host. A new host is an entry in For,
// plus the hook that runs the command there.

using System;
using System.Text;
using TotalRecall.Infrastructure.Json;

namespace TotalRecall.Cli.Commands.Startup;

/// <param name="MaxChars">The longest context the host passes on whole, in UTF-16 characters.</param>
/// <param name="KeepsMemory">Whether the conversation still holds the memory, by how the session started.</param>
/// <param name="ToolFor">The tool that returns the whole memory, by how the session started.</param>
/// <param name="Format">What the hook prints.</param>
internal sealed record StartupHost(
    int MaxChars, Func<string?, bool> KeepsMemory, Func<string?, string> ToolFor, Func<StartupOutput, string> Format)
{
    public static StartupHost? For(string? id) => id switch
    {
        "claude-code" => ClaudeCode,
        _ => null,
    };

    // The limit holds for each string on its own and not for the JSON around them (measured on 2.1.358).
    private static readonly StartupHost ClaudeCode = new(
        10_000,
        source => source is "resume" or "fork",
        source => source switch
        {
            // the server keeps running, and session_start would repeat its first result
            "clear" or "compact" => "session_refresh",
            _ => "session_start",
        },
        FormatClaudeCode);

    private static string FormatClaudeCode(StartupOutput output)
    {
        var sb = new StringBuilder("{");
        if (output.ForPerson is not null)
        {
            sb.Append("\"systemMessage\":");
            JsonWriter.AppendString(sb, output.ForPerson);
        }
        if (output.ForModel is not null)
        {
            if (sb.Length > 1) sb.Append(',');
            sb.Append("\"hookSpecificOutput\":{\"hookEventName\":\"SessionStart\",\"additionalContext\":");
            JsonWriter.AppendString(sb, output.ForModel);
            sb.Append('}');
        }
        return sb.Append('}').ToString();
    }
}
