using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TotalRecall.Server.Handlers;

public sealed class TaskListHandler : IToolHandler
{
    private static readonly JsonElement _inputSchema = JsonDocument.Parse("""
        {"type":"object","properties":{}}
        """).RootElement.Clone();

    private readonly TaskList _tasks;

    public TaskListHandler(TaskList tasks) => _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));

    public string Name => "task_list";
    public string Description => "The tasks made with task_create in this session, with their status. " +
        "Use it only when you have no task tool of your own.";
    public JsonElement InputSchema => _inputSchema;

    public Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(TaskAnswer.Of(_tasks.Read()));
    }
}
