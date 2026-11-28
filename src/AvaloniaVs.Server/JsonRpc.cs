using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AvaloniaVs.Server;

/// <summary>JSON-RPC 2.0 with LSP framing ("Content-Length: n\r\n\r\n{json}") over a pair of streams.</summary>
internal sealed class JsonRpc
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    private int _nextId;

    public JsonRpc(Stream input, Stream output)
    {
        _input = input;
        _output = output;
    }

    /// <summary>Reads the next message; null at end of stream.</summary>
    public async Task<JsonObject?> ReadAsync(CancellationToken ct)
    {
        var length = -1;
        var line = new StringBuilder();
        while (true)
        {
            var b = await ReadByteAsync(ct).ConfigureAwait(false);
            if (b < 0) return null;
            if (b == '\n')
            {
                var header = line.ToString().TrimEnd('\r');
                line.Clear();
                if (header.Length == 0)
                {
                    if (length >= 0) break;
                    continue;
                }
                var colon = header.IndexOf(':');
                if (colon > 0 && header.AsSpan(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(header.AsSpan(colon + 1).Trim());
            }
            else line.Append((char)b);
        }

        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = await _input.ReadAsync(buffer.AsMemory(read, length - read), ct).ConfigureAwait(false);
            if (n == 0) return null;
            read += n;
        }
        return JsonNode.Parse(buffer) as JsonObject;
    }

    private readonly byte[] _one = new byte[1];

    private async Task<int> ReadByteAsync(CancellationToken ct)
    {
        var n = await _input.ReadAsync(_one.AsMemory(0, 1), ct).ConfigureAwait(false);
        return n == 0 ? -1 : _one[0];
    }

    private async Task WriteAsync(JsonObject message)
    {
        message["jsonrpc"] = "2.0";
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(header).ConfigureAwait(false);
            await _output.WriteAsync(body).ConfigureAwait(false);
            await _output.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The client went away.
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task ReplyAsync(JsonNode? id, JsonNode? result) =>
        WriteAsync(new JsonObject { ["id"] = id?.DeepClone(), ["result"] = result });

    public Task ReplyErrorAsync(JsonNode? id, int code, string message) =>
        WriteAsync(new JsonObject { ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

    public Task NotifyAsync(string method, JsonNode? parameters) =>
        WriteAsync(new JsonObject { ["method"] = method, ["params"] = parameters });

    /// <summary>Sends a request to the client and waits for its answer.</summary>
    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, TimeSpan timeout)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        await WriteAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
        var finished = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
        _pending.TryRemove(id, out _);
        return finished == tcs.Task ? tcs.Task.Result : null;
    }

    /// <summary>Returns true when <paramref name="message"/> was the answer to one of our requests.</summary>
    public bool TryCompleteResponse(JsonObject message)
    {
        if (message.ContainsKey("method") || message["id"] is not JsonValue idValue || !idValue.TryGetValue<int>(out var id)) return false;
        if (_pending.TryRemove(id, out var tcs)) tcs.TrySetResult(message["result"]?.DeepClone());
        return true;
    }
}
