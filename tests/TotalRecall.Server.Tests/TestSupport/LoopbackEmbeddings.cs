using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace TotalRecall.Server.Tests.TestSupport;

/// <summary>
/// An embedding service on loopback, for a server built from its configuration. It remembers every text it was asked
/// for, and can keep one answer back, which leaves the caller inside that embedding.
/// </summary>
internal sealed class LoopbackEmbeddings : IDisposable
{
    private static readonly byte[] Answer = Encoding.UTF8.GetBytes(
        "{\"data\":[{\"embedding\":[" + string.Join(",", Enumerable.Repeat("0.05", 384)) + "]}]}");

    private readonly HttpListener _listener = new();
    private readonly List<string> _texts = new(); // also the lock of _holds
    private readonly List<Hold> _holds = new();

    /// <summary>One answer that is kept back until <see cref="Release"/>.</summary>
    internal sealed class Hold(Func<string, bool> at)
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<string, bool> At { get; } = at;

        /// <summary>The caller is inside the embedding.</summary>
        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        internal Task KeepBack()
        {
            _reached.TrySetResult();
            return _released.Task;
        }
    }

    public LoopbackEmbeddings()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Url = "http://127.0.0.1:" + ((IPEndPoint)probe.LocalEndpoint).Port + "/";
        probe.Stop();
        _listener.Prefixes.Add(Url);
        _listener.Start();
        _ = Task.Run(ListenAsync);
    }

    public string Url { get; }

    public IReadOnlyList<string> Texts
    {
        get { lock (_texts) return _texts.ToArray(); }
    }

    /// <summary>Keeps back the answer to the first text that matches; later ones are answered.</summary>
    public Hold HoldAt(Func<string, bool> text)
    {
        var hold = new Hold(text);
        lock (_texts) _holds.Add(hold);
        return hold;
    }

    public void Dispose()
    {
        lock (_texts)
        {
            foreach (var hold in _holds) hold.Release();
        }
        _listener.Close();
    }

    private async Task ListenAsync()
    {
        try
        {
            while (true)
            {
                var context = await _listener.GetContextAsync();
                _ = Task.Run(() => AnswerAsync(context));
            }
        }
        catch (Exception ex) when (IsClosed(ex))
        {
            // The test is over.
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        try
        {
            using var request = await JsonDocument.ParseAsync(context.Request.InputStream);
            var text = request.RootElement.GetProperty("input").GetString()!;
            Hold? hold;
            lock (_texts)
            {
                _texts.Add(text);
                hold = _holds.Find(h => !h.Reached.IsCompleted && h.At(text));
            }
            if (hold is not null) await hold.KeepBack();
            context.Response.ContentType = "application/json";
            context.Response.Close(Answer, willBlock: true);
        }
        catch (Exception ex) when (IsClosed(ex))
        {
            // The caller or the test is gone.
        }
    }

    private static bool IsClosed(Exception ex) =>
        ex is HttpListenerException or ObjectDisposedException or InvalidOperationException;
}
