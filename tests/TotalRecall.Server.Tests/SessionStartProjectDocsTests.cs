using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Server.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Server.Tests;

/// <summary>
/// The real composition over a temporary repository: <c>session_start</c> has its docs stored. Every
/// host folder an importer reads is pointed at a temporary one, and the embedder is a loopback
/// server, so no file of the machine is read and no model is loaded.
/// </summary>
[Collection("process-environment-console")]
public sealed class SessionStartProjectDocsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-docs-start-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _saved = new();
    private readonly string _savedCwd = Directory.GetCurrentDirectory();
    private readonly HttpListener _embeddings = new();

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_savedCwd);
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        _embeddings.Close();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private string StartEmbeddings()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = "http://127.0.0.1:" + ((IPEndPoint)probe.LocalEndpoint).Port + "/";
        probe.Stop();
        _embeddings.Prefixes.Add(url);
        _embeddings.Start();

        var vector = string.Join(",", Enumerable.Repeat("0.05", 384));
        var answer = Encoding.UTF8.GetBytes("{\"data\":[{\"embedding\":[" + vector + "]}]}");
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await _embeddings.GetContextAsync();
                    context.Response.ContentType = "application/json";
                    context.Response.Close(answer, willBlock: true);
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // The test closed the listener.
            }
        });
        return url;
    }

    [Fact]
    public async Task SessionStart_StoresTheProjectDoc_AndItsImportLogRow()
    {
        var data = Path.Combine(_dir, "data");
        var home = Path.Combine(_dir, "userhome");
        var repo = Path.Combine(_dir, "repo");
        foreach (var d in new[] { data, home, repo }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(repo, "README.md"), "# Title\n\nSome project notes.\n");
        var db = Path.Combine(data, "total-recall.db");
        File.WriteAllText(Path.Combine(data, "config.toml"),
            "[embedding]\nprovider = \"openai\"\nendpoint = \"" + StartEmbeddings() + "\"\napi_key = \"x\"\n");

        Set("TOTAL_RECALL_HOME", data);
        Set("TOTAL_RECALL_DB_PATH", null);
        Set("HOME", home);
        Set("USERPROFILE", home);
        Set("APPDATA", Path.Combine(_dir, "appdata"));
        Set("CLAUDE_CONFIG_DIR", Path.Combine(_dir, "claude"));
        Set("PI_CODING_AGENT_DIR", Path.Combine(_dir, "pi-agent"));
        Set("PI_CODING_AGENT_SESSION_DIR", Path.Combine(_dir, "pi-sessions"));
        Set("XDG_CONFIG_HOME", Path.Combine(_dir, "xdg-config"));
        Set("XDG_DATA_HOME", Path.Combine(_dir, "xdg-data"));
        Set("HERMES_HOME", Path.Combine(_dir, "hermes"));
        Directory.SetCurrentDirectory(repo);

        using (var handles = ServerComposition.OpenLocalForCatalog(db))
        {
            Assert.True(handles.Registry.TryGet("session_start", out var sessionStart));
            var result = await sessionStart!.ExecuteAsync(null, CancellationToken.None);
            Assert.NotEqual(true, result.IsError);
            await handles.Loader!.Completion.Soon(); // the docs are stored behind the answer
        }

        using var conn = TotalRecall.Infrastructure.Storage.SqliteConnection.Open(db);
        using var cmd = conn.CreateCommand();
        // The collection, the document and its chunk, then the file's log row.
        cmd.CommandText = "SELECT (SELECT COUNT(*) FROM cold_knowledge) || ',' || " +
            "(SELECT COUNT(*) FROM cold_knowledge_vec) || ',' || " +
            "(SELECT COUNT(*) FROM import_log WHERE source_tool = 'project-docs')";
        Assert.Equal("3,3,1", (string)cmd.ExecuteScalar()!);
    }
}
