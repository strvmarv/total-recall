// tests/TotalRecall.Server.Tests/McpServerTests.cs
//
// Drives the McpServer dispatch loop via StringReader/StringWriter, asserting
// the wire-protocol shape and behavior documented in Task 4.1:
//   - initialize returns protocolVersion/serverInfo/capabilities
//   - tools/list reports registered tool metadata (and empty when none)
//   - tools/call routes to the registered handler and echoes its result
//   - unknown methods produce JSON-RPC error -32601
//   - malformed lines produce error -32700 and processing continues
//   - notifications/initialized produces NO response and invokes the callback
//   - shutdown cleanly terminates the loop

namespace TotalRecall.Server.Tests;

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

public sealed class McpServerTests
{
    private static JsonElement ParseResponse(string line) =>
        JsonDocument.Parse(line).RootElement.Clone();

    private static string[] Lines(string stdout) =>
        stdout.Replace("\r\n", "\n").TrimEnd('\n').Split('\n', System.StringSplitOptions.RemoveEmptyEntries);

    private static JsonElement EmptyObjectSchema() =>
        JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone();

    // Minimal in-test fake. Full-featured FakeToolHandler lives alongside
    // ToolRegistryTests; this narrower one keeps McpServerTests focused on
    // dispatch-layer concerns.
    private sealed class InlineHandler : IToolHandler
    {
        private readonly System.Func<JsonElement?, ToolCallResult> _fn;
        public InlineHandler(
            string name,
            string description,
            JsonElement inputSchema,
            System.Func<JsonElement?, ToolCallResult> fn)
        {
            Name = name;
            Description = description;
            InputSchema = inputSchema;
            _fn = fn;
        }
        public string Name { get; }
        public string Description { get; }
        public JsonElement InputSchema { get; }
        public Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct) =>
            Task.FromResult(_fn(arguments));
    }

    [Fact]
    public async Task Initialize_ReturnsExpectedShape()
    {
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"shutdown\"}\n");
        var output = new System.IO.StringWriter();

        var server = new McpServer(input, output, new ToolRegistry());
        var code = await server.RunAsync();

        Assert.Equal(0, code);
        var lines = Lines(output.ToString());
        Assert.Equal(2, lines.Length);

        var init = ParseResponse(lines[0]);
        Assert.Equal("2.0", init.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, init.GetProperty("id").GetInt32());
        var result = init.GetProperty("result");
        Assert.Equal("2024-11-05", result.GetProperty("protocolVersion").GetString());
        Assert.Equal("total-recall", result.GetProperty("serverInfo").GetProperty("name").GetString());
        // serverInfo.version is resolved from the Server assembly's
        // InformationalVersion at runtime (stamped by -p:Version at release).
        // Assert it matches that resolution — and is no longer the historic
        // hardcoded "0.1.0" — without pinning a literal that drifts per build.
        var reportedVersion = result.GetProperty("serverInfo").GetProperty("version").GetString();
        Assert.Equal(McpServer.ResolveServerVersion(), reportedVersion);
        Assert.False(string.IsNullOrEmpty(reportedVersion));
        Assert.NotEqual("0.1.0", reportedVersion);
        Assert.True(result.GetProperty("capabilities").TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task ToolsCall_HandlerThrowsArgumentException_ReturnsToolErrorResult()
    {
        // Validation failures must surface as tool-level isError results
        // (MCP-idiomatic: the calling LLM reads the message and corrects),
        // not as JSON-RPC protocol errors. Routed via ErrorTranslator.
        var registry = new ToolRegistry();
        registry.Register(new InlineHandler(
            "boom", "throws", EmptyObjectSchema(),
            _ => throw new System.ArgumentException("argsHash is required")));

        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"boom\",\"arguments\":{}}}\n");
        var output = new System.IO.StringWriter();

        var server = new McpServer(input, output, registry);
        await server.RunAsync();

        var resp = ParseResponse(Lines(output.ToString())[0]);
        Assert.False(resp.TryGetProperty("error", out _)); // not a protocol error
        var result = resp.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(
            "Invalid arguments: argsHash is required",
            result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ToolsCall_HandlerThrowsUnexpected_ReturnsSanitizedToolError()
    {
        var registry = new ToolRegistry();
        registry.Register(new InlineHandler(
            "boom", "throws", EmptyObjectSchema(),
            _ => throw new System.InvalidOperationException("secret connection string")));

        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"boom\",\"arguments\":{}}}\n");
        var output = new System.IO.StringWriter();

        var server = new McpServer(input, output, registry);
        await server.RunAsync();

        var resp = ParseResponse(Lines(output.ToString())[0]);
        Assert.False(resp.TryGetProperty("error", out _));
        var result = resp.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        var text = result.GetProperty("content")[0].GetProperty("text").GetString();
        // Sanitized: type name only, never the exception message (may carry
        // secrets/paths). ErrorTranslator's documented contract.
        Assert.Equal("Internal error: InvalidOperationException. Check server logs for details.", text);
        Assert.DoesNotContain("secret connection string", text);
    }

    [Fact]
    public async Task ToolsList_EmptyWhenNoneRegistered()
    {
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}\n");
        var output = new System.IO.StringWriter();

        var server = new McpServer(input, output, new ToolRegistry());
        await server.RunAsync();

        var resp = ParseResponse(Lines(output.ToString())[0]);
        var tools = resp.GetProperty("result").GetProperty("tools");
        Assert.Equal(JsonValueKind.Array, tools.ValueKind);
        Assert.Equal(0, tools.GetArrayLength());
    }

    [Fact]
    public async Task ToolsList_ReturnsRegisteredToolMetadata()
    {
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}\n");
        var output = new System.IO.StringWriter();

        var schema = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"string\"}}}")
            .RootElement.Clone();
        var registry = new ToolRegistry();
        registry.Register(new InlineHandler(
            name: "echo",
            description: "Echoes input",
            inputSchema: schema,
            fn: _ => new ToolCallResult { Content = new[] { new ToolContent { Text = "ok" } } }));
        var server = new McpServer(input, output, registry);

        await server.RunAsync();

        var resp = ParseResponse(Lines(output.ToString())[0]);
        var tools = resp.GetProperty("result").GetProperty("tools");
        Assert.Equal(1, tools.GetArrayLength());
        var tool = tools[0];
        Assert.Equal("echo", tool.GetProperty("name").GetString());
        Assert.Equal("Echoes input", tool.GetProperty("description").GetString());
        Assert.Equal("object", tool.GetProperty("inputSchema").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ToolsList_DeclaresTheResultLimitOnTheLargeAnswerToolsOnly()
    {
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}\n");
        var output = new System.IO.StringWriter();

        var registry = new ToolRegistry();
        foreach (var name in new[] { "session_start", "session_refresh", "memory_get", "insights", "session_end" })
        {
            registry.Register(new InlineHandler(
                name, "x", EmptyObjectSchema(),
                _ => new ToolCallResult { Content = new[] { new ToolContent { Text = "ok" } } }));
        }
        var server = new McpServer(input, output, registry);

        await server.RunAsync();

        var tools = ParseResponse(Lines(output.ToString())[0]).GetProperty("result").GetProperty("tools");
        Assert.Equal(5, tools.GetArrayLength());
        foreach (var tool in tools.EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString();
            if (name is "session_start" or "session_refresh" or "memory_get" or "insights")
                Assert.Equal(500000, tool.GetProperty("_meta").GetProperty("anthropic/maxResultSizeChars").GetInt32());
            else
                Assert.False(tool.TryGetProperty("_meta", out _), $"{name} must not carry _meta");
        }
    }

    [Fact]
    public async Task ToolsCall_RoutesToRegisteredHandlerAndReturnsResult()
    {
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"hello\",\"arguments\":{\"who\":\"world\"}}}\n");
        var output = new System.IO.StringWriter();

        JsonElement? capturedArgs = null;
        var registry = new ToolRegistry();
        registry.Register(new InlineHandler(
            name: "hello",
            description: "",
            inputSchema: EmptyObjectSchema(),
            fn: args =>
            {
                capturedArgs = args;
                return new ToolCallResult
                {
                    Content = new[] { new ToolContent { Text = "hi world" } },
                };
            }));
        var server = new McpServer(input, output, registry);

        await server.RunAsync();

        Assert.NotNull(capturedArgs);
        Assert.Equal("world", capturedArgs!.Value.GetProperty("who").GetString());

        var resp = ParseResponse(Lines(output.ToString())[0]);
        Assert.Equal(7, resp.GetProperty("id").GetInt32());
        var content = resp.GetProperty("result").GetProperty("content");
        Assert.Equal(1, content.GetArrayLength());
        Assert.Equal("hi world", content[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task UnknownMethod_ReturnsMethodNotFound()
    {
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"does/not/exist\"}\n");
        var output = new System.IO.StringWriter();

        await new McpServer(input, output, new ToolRegistry()).RunAsync();

        var resp = ParseResponse(Lines(output.ToString())[0]);
        Assert.Equal(-32601, resp.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(1, resp.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task MalformedLine_ReturnsParseErrorAndContinues()
    {
        var input = new System.IO.StringReader(
            "{not valid json\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"initialize\"}\n");
        var output = new System.IO.StringWriter();

        await new McpServer(input, output, new ToolRegistry()).RunAsync();

        var lines = Lines(output.ToString());
        Assert.Equal(2, lines.Length);

        var err = ParseResponse(lines[0]);
        Assert.Equal(-32700, err.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, err.GetProperty("id").ValueKind);

        var ok = ParseResponse(lines[1]);
        Assert.Equal(2, ok.GetProperty("id").GetInt32());
        Assert.True(ok.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task NotificationsInitialized_ProducesNoOutputAndInvokesCallback()
    {
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"}\n");
        var output = new System.IO.StringWriter();

        var callbackCount = 0;
        var tcs = new TaskCompletionSource();
        var server = new McpServer(input, output, new ToolRegistry(), onInitialized: () =>
        {
            callbackCount++;
            tcs.TrySetResult();
            return Task.CompletedTask;
        });

        await server.RunAsync();
        await tcs.Task; // make sure fire-and-forget actually ran

        var lines = Lines(output.ToString());
        // Notification must not emit a response line; only initialize does.
        Assert.Single(lines);
        var resp = ParseResponse(lines[0]);
        Assert.Equal(1, resp.GetProperty("id").GetInt32());
        Assert.Equal(1, callbackCount);
    }

    [Fact]
    public async Task NotificationsInitialized_NoCallback_DoesNotCrash()
    {
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n");
        var output = new System.IO.StringWriter();

        var code = await new McpServer(input, output, new ToolRegistry()).RunAsync();
        Assert.Equal(0, code);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public async Task Shutdown_TerminatesLoopCleanly()
    {
        // Second line after shutdown must never be processed.
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"shutdown\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"initialize\"}\n");
        var output = new System.IO.StringWriter();

        var code = await new McpServer(input, output, new ToolRegistry()).RunAsync();

        Assert.Equal(0, code);
        var lines = Lines(output.ToString());
        Assert.Single(lines);
        var resp = ParseResponse(lines[0]);
        Assert.Equal(1, resp.GetProperty("id").GetInt32());
        Assert.True(resp.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task NotificationsInitialized_CallbackThrows_ErrorWrittenToStderr_LoopContinues()
    {
        // Two messages: a notification that triggers a faulting callback, then
        // a regular initialize that must still get a response (proves the
        // dispatch loop survived the callback fault).
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"initialize\"}\n");
        var output = new System.IO.StringWriter();

        var stderrBuffer = new System.IO.StringWriter();
        var originalStderr = System.Console.Error;
        System.Console.SetError(stderrBuffer);
        try
        {
            var faultObservedTcs = new TaskCompletionSource();
            var server = new McpServer(input, output, new ToolRegistry(), onInitialized: () =>
            {
                // Return a faulted Task so the ContinueWith path executes
                // synchronously and the stderr write is observable before
                // RunAsync returns.
                var t = Task.Run((System.Action)(() => throw new System.InvalidOperationException("boom")));
                _ = t.ContinueWith(_ => faultObservedTcs.TrySetResult());
                return t;
            });

            var code = await server.RunAsync();
            await faultObservedTcs.Task;
            // Yield to give the OnlyOnFaulted continuation in McpServer a chance
            // to run before we read stderr.
            for (var attempt = 0; attempt < 50 && !stderrBuffer.ToString().Contains("faulted"); attempt++)
                await Task.Delay(10);

            Assert.Equal(0, code);
            var lines = Lines(output.ToString());
            Assert.Single(lines);
            var resp = ParseResponse(lines[0]);
            Assert.Equal(7, resp.GetProperty("id").GetInt32());
            Assert.True(resp.TryGetProperty("result", out _));
            Assert.Contains("faulted", stderrBuffer.ToString());
        }
        finally
        {
            System.Console.SetError(originalStderr);
        }
    }

    [Fact]
    public async Task Ping_ReturnsEmptyResult()
    {
        var input = new System.IO.StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":42,\"method\":\"ping\"}\n");
        var output = new System.IO.StringWriter();

        await new McpServer(input, output, new ToolRegistry()).RunAsync();

        var resp = ParseResponse(Lines(output.ToString())[0]);
        Assert.Equal(42, resp.GetProperty("id").GetInt32());
        Assert.Equal(JsonValueKind.Object, resp.GetProperty("result").ValueKind);
    }

    private sealed class ProgressHandler : IProgressToolHandler
    {
        public Action<string>? Progress { get; private set; }
        public bool Called { get; private set; }
        public Exception? Throw { get; init; }
        public string Name => "slow";
        public string Description => "";
        public JsonElement InputSchema => EmptyObjectSchema();

        public Task<ToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken ct) =>
            ExecuteAsync(arguments, null, ct);

        public Task<ToolCallResult> ExecuteAsync(
            JsonElement? arguments, Action<string>? progress, CancellationToken ct)
        {
            Called = true;
            Progress = progress;
            progress?.Invoke("one");
            progress?.Invoke("two \"quoted\"\nline");
            if (Throw is not null) throw Throw;
            return Task.FromResult(new ToolCallResult { Content = new[] { new ToolContent { Text = "ok" } } });
        }
    }

    private static string CallLine(string meta, string name = "slow") =>
        "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\""
        + meta + "}}\n";

    private static async Task<string[]> Run(IToolHandler handler, string input, System.IO.TextWriter? output = null)
    {
        var writer = output ?? new System.IO.StringWriter();
        var registry = new ToolRegistry();
        registry.Register(handler);
        await new McpServer(new System.IO.StringReader(input), writer, registry).RunAsync();
        return Lines(writer.ToString()!);
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("7")]
    public async Task ToolsCall_WithAProgressToken_SendsNotificationsBeforeTheResponse(string token)
    {
        var lines = await Run(new ProgressHandler(), CallLine(",\"_meta\":{\"progressToken\":" + token + "}"));

        Assert.Equal(3, lines.Length);
        var messages = new[] { "one", "two \"quoted\"\nline" };
        for (var i = 0; i < 2; i++)
        {
            var note = ParseResponse(lines[i]);
            Assert.Equal("2.0", note.GetProperty("jsonrpc").GetString());
            Assert.Equal("notifications/progress", note.GetProperty("method").GetString());
            Assert.False(note.TryGetProperty("id", out _));
            var p = note.GetProperty("params");
            Assert.Equal(token, p.GetProperty("progressToken").GetRawText());
            Assert.Equal(i + 1, p.GetProperty("progress").GetInt32());
            Assert.Equal(messages[i], p.GetProperty("message").GetString());
            Assert.False(p.TryGetProperty("total", out _));
        }
        Assert.Equal(5, ParseResponse(lines[2]).GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"_meta\":null")]
    [InlineData(",\"_meta\":\"abc\"")]
    [InlineData(",\"_meta\":{}")]
    [InlineData(",\"_meta\":{\"progressToken\":true}")]
    [InlineData(",\"_meta\":{\"progressToken\":{}}")]
    [InlineData(",\"_meta\":{\"progressToken\":null}")]
    public async Task ToolsCall_WithoutAUsableToken_SendsOnlyTheResponse(string meta)
    {
        var handler = new ProgressHandler();

        var lines = await Run(handler, CallLine(meta));

        Assert.True(handler.Called);
        Assert.Null(handler.Progress);
        Assert.Equal(5, ParseResponse(Assert.Single(lines)).GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Progress_AfterTheHandlerEnded_WritesNothing(bool throws)
    {
        var handler = new ProgressHandler { Throw = throws ? new InvalidOperationException("boom") : null };
        var output = new System.IO.StringWriter();
        await Run(handler, CallLine(",\"_meta\":{\"progressToken\":1}"), output);
        var before = output.ToString();

        handler.Progress!("late");

        Assert.Equal(before, output.ToString());
        Assert.Equal(3, Lines(before).Length);
    }

    [Fact]
    public async Task ToolsCall_ThatCannotWriteProgress_StillAnswers()
    {
        var output = new NotificationRefusingWriter();

        var lines = await Run(new ProgressHandler(), CallLine(",\"_meta\":{\"progressToken\":1}"), output);

        var resp = ParseResponse(Assert.Single(lines));
        Assert.Equal("ok", resp.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    private sealed class NotificationRefusingWriter : System.IO.StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (value!.Contains("notifications/progress")) throw new System.IO.IOException("closed");
            base.WriteLine(value);
        }
    }

    [Fact]
    public async Task ToolsCall_ToAHandlerWithoutProgress_IsUnchangedByAToken()
    {
        var handler = new InlineHandler(
            "plain", "", EmptyObjectSchema(),
            _ => new ToolCallResult { Content = new[] { new ToolContent { Text = "ok" } } });

        var lines = await Run(handler, CallLine(",\"_meta\":{\"progressToken\":1}", "plain"));

        Assert.Equal(5, ParseResponse(Assert.Single(lines)).GetProperty("id").GetInt32());
    }
}
