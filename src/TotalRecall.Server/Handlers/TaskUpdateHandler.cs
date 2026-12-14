using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TotalRecall.Server.Handlers;

public sealed class TaskUpdateHandler : IToolHandler
{
    private static readonly JsonElement _inputSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "id": {"type":"string","description":"The task's id"},
            "status": {"type":"string","enum":["pending","in_progress","completed"]},
            "subject": {"type":"string","description":"A new one-line subject"}
          },
          "required": ["id"]
        }
        """).RootElement.Clone();

    private readonly TaskList _tasks;

    public TaskUpdateHandler(TaskList tasks) => _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));

    public string Name => "task_update";
    public string Description =>
        "Change the status or subject of a task made with task_create; answers the whole list. " +
        "Use it only when you have no task tool of your own.";
    public JsonElement InputSchema => _inputSchema;

    public Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Absent or null is "not given"; anything else that is not text refuses the whole call.
        string? Text(string name)
        {
            if (arguments is not { ValueKind: JsonValueKind.Object } args
                || !args.TryGetProperty(name, out var value)
                || value.ValueKind == JsonValueKind.Null)
                return null;
            return value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : throw new ArgumentException($"{name} must be text");
        }

        return Task.FromResult(TaskAnswer.Of(_tasks.Update(Text("id"), Text("status"), Text("subject"))));
    }
}
