using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Sync;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Server.Tests;

/// <summary>
/// The background loader as the compositions build it: one per server, started by <c>session_start</c> alone, over a
/// connection and an embedder of its own. Every folder an importer reads is a temporary one, and the embedder and
/// Cortex are loopback servers.
/// </summary>
[Collection("process-environment-console")]
public sealed class ServerCompositionLoaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-loader-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _saved = new();
    private readonly string _savedCwd = Directory.GetCurrentDirectory();
    private readonly Loopback _embeddings = new("POST", answers: true);
    private readonly Loopback _cortex = new("DELETE", answers: false);

    public ServerCompositionLoaderTests()
    {
        foreach (var d in new[] { Data, Path.Combine(_dir, "userhome"), Repo }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(_dir, ".git"), ""); // no repository above, whatever TMPDIR is
        File.WriteAllText(Path.Combine(Data, "config.toml"),
            "[embedding]\nprovider = \"openai\"\nendpoint = \"" + _embeddings.Url + "\"\napi_key = \"x\"\n");
        Set("TOTAL_RECALL_HOME", Data);
        Set("TOTAL_RECALL_DB_PATH", null);
        Set("HOME", Path.Combine(_dir, "userhome"));
        Set("USERPROFILE", Path.Combine(_dir, "userhome"));
        Set("APPDATA", Path.Combine(_dir, "appdata"));
        Set("CLAUDE_CONFIG_DIR", Path.Combine(_dir, "claude"));
        Set("PI_CODING_AGENT_DIR", Path.Combine(_dir, "pi-agent"));
        Set("PI_CODING_AGENT_SESSION_DIR", Path.Combine(_dir, "pi-sessions"));
        Set("XDG_CONFIG_HOME", Path.Combine(_dir, "xdg-config"));
        Set("XDG_DATA_HOME", Path.Combine(_dir, "xdg-data"));
        Set("HERMES_HOME", Path.Combine(_dir, "hermes"));
        Directory.SetCurrentDirectory(Repo);
    }

    private string Data => Path.Combine(_dir, "data");
    private string Repo => Path.Combine(_dir, "repo");
    private string Db => Path.Combine(Data, "total-recall.db");

    public void Dispose()
    {
        _embeddings.Dispose();
        _cortex.Dispose();
        Directory.SetCurrentDirectory(_savedCwd);
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Set(string name, string? value)
    {
        _saved.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    private ServerCompositionHandles Compose(string mode, Func<LoaderWork, LoaderWork>? change = null) =>
        mode == "cortex"
            ? ServerComposition.OpenCortexForTest(Db, _cortex.Url, "tr_test123", loaderWorkForTests: change)
            : ServerComposition.OpenConfigured(
                new ConfigLoader().LoadEffectiveConfig(), Db, "assistant", pathVariable: null, loaderWorkForTests: change);

    private static async Task<JsonElement> Call(ServerCompositionHandles handles, string tool, string? arguments = null)
    {
        Assert.True(handles.Registry.TryGet(tool, out var handler), tool);
        using var args = arguments is null ? null : JsonDocument.Parse(arguments);
        var result = await handler!.ExecuteAsync(args?.RootElement, CancellationToken.None).Soon();
        Assert.NotEqual(true, result.IsError);
        return JsonDocument.Parse(result.Content[0].Text).RootElement.Clone();
    }

    private static JsonElement Loading(JsonElement answer) => answer.GetProperty("backgroundTasks").GetProperty("loading");

    /// <summary>A server on loopback: either it answers every request with one embedding, or it never answers.</summary>
    private sealed class Loopback : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _hold = new(1, 1);

        public Loopback(string awaited, bool answers)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)probe.LocalEndpoint).Port + "/";
            probe.Stop();
            _listener.Prefixes.Add(Url);
            _listener.Start();
            var body = Encoding.UTF8.GetBytes(
                "{\"data\":[{\"embedding\":[" + string.Join(",", Enumerable.Repeat("0.05", 384)) + "]}]}");
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var context = await _listener.GetContextAsync();
                        Requests++;
                        if (context.Request.HttpMethod == awaited) _asked.TrySetResult();
                        if (!answers) continue;
                        await _hold.WaitAsync();
                        _hold.Release();
                        context.Response.ContentType = "application/json";
                        context.Response.Close(body, willBlock: true);
                    }
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    // The test closed the listener.
                }
            });
        }

        public string Url { get; }
        public int Requests { get; private set; }

        /// <summary>The first request with the awaited method has come in.</summary>
        public Task Asked => _asked.Task;

        public void Hold() => _hold.Wait();
        public void Release() => _hold.Release();
        public void Dispose() => _listener.Close();
    }

    /// <summary>Its knowledge step ends when the test says so.</summary>
    private sealed class Blocked : IImporter
    {
        public ManualResetEventSlim Released { get; } = new();
        public string Name => "blocked";
        public bool Detect() => true;
        public ImporterScanResult Scan() => new(0, 0, 0);
        public ImportResult ImportMemories(string? project = null) => ImportResult.Empty;

        public ImportResult ImportKnowledge()
        {
            Released.Wait();
            return ImportResult.Empty;
        }
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("cortex")]
    public async Task Composition_RunsOneLoaderOnlyAfterSessionStart(string mode)
    {
        var blocked = new Blocked();
        var opened = 0;
        using var handles = Compose(mode, work =>
        {
            opened++;
            return new LoaderWork
            {
                Importers = [blocked],
                ScanUsage = work.ScanUsage,
                AcquireDocsLock = work.AcquireDocsLock,
                UseDocsLock = work.UseDocsLock,
                RunSelfTest = work.RunSelfTest,
                OnDispose = work.Dispose,
            };
        });

        try
        {
            var output = new StringWriter();
            await new McpServer(
                new StringReader(
                    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""" + "\n"
                    + """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""" + "\n"),
                output, handles.Registry).RunAsync().Soon();
            Assert.Contains("\"session_start\"", output.ToString());
            Assert.Equal(JsonValueKind.Null, (await Call(handles, "status")).GetProperty("backgroundTasks").ValueKind);
            Assert.Equal(LoadState.NotStarted, handles.Loader!.Snapshot().State);
            Assert.Equal(0, opened);

            var start = await Call(handles, "session_start");
            Assert.Equal("knowledge", Loading(start).GetProperty("step").GetString());

            // The server answers while the import goes on.
            Assert.Equal("running", Loading(await Call(handles, "status")).GetProperty("state").GetString());
            await Call(handles, "memory_search", "{\"query\":\"anything\"}");
            await Call(handles, "session_start");
            await Call(handles, "session_refresh");
        }
        finally
        {
            blocked.Released.Set();
        }

        await handles.Loader!.Completion.Soon();
        Assert.Equal(1, opened);
        Assert.Equal("completed", Loading(await Call(handles, "status")).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Dispose_WaitsForTheLoader()
    {
        File.WriteAllText(Path.Combine(Repo, "README.md"), "# Title\n\nSome project notes.\n");
        File.WriteAllText(Path.Combine(Repo, "CONTRIBUTING.md"), "# Other\n\nMore notes.\n");
        _embeddings.Hold();
        var handles = Compose("sqlite");
        var waiting = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        handles.ShutdownDelay = (time, ct) => { waiting.TrySetResult(time); return Task.Delay(Timeout.Infinite, ct); };
        await Call(handles, "session_start");
        await _embeddings.Asked.Soon(); // the loader is inside an embedding

        var dispose = Task.Run(handles.Dispose);
        Assert.Equal(ServerCompositionHandles.BackgroundStopWait, await waiting.Task.Soon());
        Assert.False(dispose.IsCompleted);

        _embeddings.Release();
        await dispose.Soon();
        Assert.False(handles.BackgroundWorkStillRunning);
        Assert.True(handles.Loader!.Completion.IsCompleted);
        Assert.Equal(LoadState.Cancelled, handles.Loader.Snapshot().State);
        Assert.Equal(1, _embeddings.Requests); // no embedding was begun after the cancel
    }

    [Fact]
    public async Task ACortexThatNeverAnswers_DoesNotDelaySessionStart()
    {
        using (var conn = SqliteConnection.Open(Db))
        {
            MigrationRunner.RunMigrations(conn);
            new SyncQueue(conn).Enqueue("memory", "delete", "gone", "{}");
        }
        using var handles = Compose("cortex");

        var start = await Call(handles, "session_start");
        await _cortex.Asked.Soon(); // the loader is sending: the server's own timer is still at its pull

        Assert.False(handles.Loader!.Completion.IsCompleted);
        Assert.Equal(JsonValueKind.Null, start.GetProperty("backgroundTasks").ValueKind);
        Assert.Equal("completed", Loading(await Call(handles, "status")).GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("cortex")]
    public async Task ASelfTestFailureOfAnEarlierRun_IsReportedOnce(string mode)
    {
        using (var conn = SqliteConnection.Open(Db))
        {
            MigrationRunner.RunMigrations(conn);
            new SmokeTestFailureStore(new SqliteStore(conn), McpServer.ResolveServerVersion())
                .Keep(new SmokeTestResult(false, "too few matches"));
        }
        using var handles = Compose(mode);

        var first = (await Call(handles, "session_start")).GetProperty("smokeTest");
        var second = (await Call(handles, "session_start")).GetProperty("smokeTest");

        Assert.False(first.GetProperty("passed").GetBoolean());
        Assert.Equal("too few matches", first.GetProperty("notes").GetString());
        Assert.Equal(JsonValueKind.Null, second.ValueKind);
    }

    [Fact]
    public async Task NothingToImport_LoadsNothing_AndSaysNothing()
    {
        using var handles = Compose("sqlite");

        var start = await Call(handles, "session_start");

        Assert.Equal(JsonValueKind.Null, start.GetProperty("backgroundTasks").ValueKind);
        await handles.Loader!.Completion.Soon();
        Assert.Equal(LoadState.Completed, handles.Loader.Snapshot().State);
        Assert.Equal(0, _embeddings.Requests);
    }

    [Fact]
    public void Cortex_SendsThroughOneGate()
    {
        var source = File.ReadAllText(Path.Combine(
            RepoRoot(), "src", "TotalRecall.Server", "ServerComposition.cs"));

        // Two gates would let the server and the loader send the same queue rows twice.
        Assert.Equal(2, source.Split("new System.Threading.SemaphoreSlim(1, 1)").Length);
        Assert.Contains("skillCache, flushGate);", source);
        Assert.Contains("(cortexClient, flushGate), ct)", source);
        Assert.Contains("flushGate: c.FlushGate)", source);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
