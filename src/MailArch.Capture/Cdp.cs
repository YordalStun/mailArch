using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace MailArch.Capture;

/// <summary>A small Chrome DevTools Protocol client: commands, replies and events over one WebSocket.</summary>
internal sealed class Cdp : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private int _id;
    private Task? _reader;

    /// <summary>Events: (method, params, sessionId).</summary>
    public event Action<string, JsonElement, string?>? Event;

    public static async Task<Cdp> Connect(Uri ws, CancellationToken ct)
    {
        var c = new Cdp();
        c._ws.Options.KeepAliveInterval = TimeSpan.Zero;
        await c._ws.ConnectAsync(ws, ct);
        c._reader = Task.Run(c.ReadLoop);
        return c;
    }

    public async Task<JsonElement> Send(string method, Action<Utf8JsonWriter>? parameters = null, string? session = null, TimeSpan? timeout = null)
    {
        var id = Interlocked.Increment(ref _id);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var buf = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteString("method", method);
            if (session != null) w.WriteString("sessionId", session);
            w.WriteStartObject("params");
            parameters?.Invoke(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        await _send.WaitAsync();
        try { await _ws.SendAsync(buf.WrittenMemory, WebSocketMessageType.Text, true, _stop.Token); }
        finally { _send.Release(); }

        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(60)));
        _pending.TryRemove(id, out _);
        if (done != tcs.Task) throw new TimeoutException(method + " timed out");
        return await tcs.Task;
    }

    private async Task ReadLoop()
    {
        var buffer = new byte[1 << 20];
        var message = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open && !_stop.IsCancellationRequested)
            {
                var r = await _ws.ReceiveAsync(buffer, _stop.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (message.Length > 256L * 1024 * 1024) throw new InvalidDataException("message too large");
                if (!r.EndOfMessage) continue;
                Dispatch(message.GetBuffer().AsMemory(0, (int)message.Length));
                message.SetLength(0);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or InvalidDataException) { }
        foreach (var p in _pending.Values) p.TrySetException(new IOException("browser connection closed"));
    }

    private void Dispatch(ReadOnlyMemory<byte> json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var id))
        {
            if (!_pending.TryGetValue(id, out var tcs)) return;
            if (root.TryGetProperty("error", out var err))
                tcs.TrySetException(new CdpException(err.TryGetProperty("message", out var m) ? m.GetString() ?? "error" : "error"));
            else
                tcs.TrySetResult(root.TryGetProperty("result", out var res) ? res.Clone() : default);
        }
        else if (root.TryGetProperty("method", out var method))
        {
            var session = root.TryGetProperty("sessionId", out var s) ? s.GetString() : null;
            var p = root.TryGetProperty("params", out var pe) ? pe.Clone() : default;
            Event?.Invoke(method.GetString() ?? "", p, session);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { _ws.Abort(); } catch { }
        if (_reader != null) await _reader;
        _ws.Dispose();
    }
}

internal sealed class CdpException(string message) : Exception(message);

internal static class JsonWriterExtensions
{
    public static string? Str(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
