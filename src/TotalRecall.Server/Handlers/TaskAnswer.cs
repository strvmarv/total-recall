namespace TotalRecall.Server.Handlers;

internal static class TaskAnswer
{
    public static ToolCallResult Of(string json) => new()
    {
        Content = new[] { new ToolContent { Type = "text", Text = json } },
    };
}
