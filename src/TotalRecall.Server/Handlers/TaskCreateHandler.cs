using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TotalRecall.Server.Handlers;

public sealed class TaskCreateHandler : IToolHandler
{
    private static readonly JsonElement _inputSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "subjects": {"type":"array","items":{"type":"string"},"minItems":1,"maxItems":20,"description":"One short line per task"}
          },
          "required": ["subjects"]
        }
        """).RootElement.Clone();

    private readonly TaskList _tasks;

    public TaskCreateHandler(TaskList tasks) => _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));

    public string Name => "task_create";
    public string Description =>
        "Add tasks to this session's task list, which the person follows in total-recall's panel; answers the whole list. " +
        "Use it only when you have no task tool of your own. A subagent updates tasks it was given and does not create them.";
    public JsonElement InputSchema => _inputSchema;

    public Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var subjects = new List<string>();
        if (arguments is { ValueKind: JsonValueKind.Object } args
            && args.TryGetProperty("subjects", out var array)
            && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
                subjects.Add(item.ValueKind == JsonValueKind.String
                    ? item.GetString()!
                    : throw new ArgumentException("every subject must be text"));
        }

        return Task.FromResult(TaskAnswer.Of(_tasks.Create(subjects)));
    }
}
