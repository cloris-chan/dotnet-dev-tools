// Adapted and modified for .NET Dev Tools from Wayzer107/codex-plugin-ports (Apache-2.0). See NOTICE.
using System.Collections.Concurrent;
using System.Globalization;

namespace DotNetDevTools;

// Both LSP and DAP use Content-Length in UTF-8 bytes. Read events in wire order,
// and run continuations elsewhere so a pending request never blocks event delivery.
internal sealed class FramedPeer : IAsyncDisposable
{
    private const int MaxFrame = 16 * 1024 * 1024;
    private readonly Process process;
    private readonly bool dap;
    private readonly Lock writeLock = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> pending = new();
    private readonly Task pump;
    private int sequence;
    public string? Error { get; private set; }
    public int Pending => pending.Count;

    public FramedPeer(ProcessStartInfo start, bool dap, Action<JsonObject> receive, Action<string>? failed = null, bool relay = false)
    {
        this.dap = dap;
        process = Process.Start(start)!;
        var errors = DrainAsync(process.StandardError, relay);
        pump = Task.Factory.StartNew(() =>
        {
            try
            {
                using var input = new BufferedStream(process.StandardOutput.BaseStream);
                while (true)
                {
                    JsonObject message = ReadFrame(input);
                    if (!dap && message.Str("jsonrpc") != "2.0") throw new InvalidDataException("Invalid LSP message.");
                    if (dap ? message.Str("type") == "response" : message["method"] == null)
                    {
                        int key = message.Num(dap ? "request_seq" : "id");
                        if (pending.TryGetValue(key, out var waiter)) waiter.TrySetResult(message);
                    }
                    else receive(message);
                }
            }
            catch (Exception ex)
            {
                string detail = relay && errors.Wait(300) ? errors.Result.Trim() : "";
                Error = detail.Length > 0 ? detail : (dap ? "SharpDbg" : "csharp-ls") + " connection closed. " + ex.Message;
                foreach (var request in pending.Values) request.TrySetException(new IOException(Error));
                failed?.Invoke(Error);
            }
        }, TaskCreationOptions.LongRunning);
    }

    private static async Task<string> DrainAsync(StreamReader stream, bool record)
    {
        string tail = "";
        var buffer = new char[4096];
        try
        {
            int count;
            while ((count = await stream.ReadAsync(buffer)) > 0)
            {
                if (!record) continue;
                tail += new string(buffer, 0, count);
                if (tail.Length > 512) tail = tail[^512..];
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        return tail;
    }

    private static JsonObject ReadFrame(Stream stream)
    {
        Span<byte> header = stackalloc byte[8196];
        int count = 0;
        while (true)
        {
            if (count == header.Length) throw new InvalidDataException("Frame header too large.");
            int next = stream.ReadByte();
            if (next < 0) throw new EndOfStreamException();
            header[count++] = (byte)next;
            if (count >= 4 && header[(count - 4)..count].SequenceEqual("\r\n\r\n"u8)) break;
        }
        int length = 0;
        foreach (var line in Encoding.ASCII.GetString(header[..count]).Split("\r\n"))
        {
            if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) continue;
            if (length != 0 || !int.TryParse(line.AsSpan(15).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out length)
                || length is < 1 or > MaxFrame) throw new InvalidDataException("Invalid Content-Length.");
        }
        if (length == 0) throw new InvalidDataException("Missing Content-Length.");
        var data = new byte[length];
        stream.ReadExactly(data);
        return JsonNode.Parse(data)!.AsObject();
    }

    public void Send(object packet)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(packet, Options);
        if (bytes.Length > MaxFrame) throw new InvalidDataException("Message exceeds frame size limit.");
        lock (writeLock)
        {
            if (Error != null) throw new IOException(Error);
            var output = process.StandardInput.BaseStream;
            output.Write(Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n"));
            output.Write(bytes);
            output.Flush();
        }
    }

    public async Task<JsonNode?> RequestAsync(string method, object parameters, int timeoutMs)
    {
        int id = Interlocked.Increment(ref sequence);
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = waiter;
        try
        {
            if (dap) Send(new { seq = id, type = "request", command = method, arguments = parameters });
            else Send(new { jsonrpc = "2.0", id, method, @params = parameters });
            var reply = (await waiter.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)))!;
            if (dap && !reply.Flag("success"))
                throw new InvalidOperationException(method + ": " + (reply.Str("message") ?? reply["body"]?["error"]?["format"]?.ToString() ?? "DAP request failed."));
            if (!dap && reply["error"] is { } error)
                throw new InvalidOperationException($"LSP {method} failed ({error["code"]}).");
            return reply[dap ? "body" : "result"];
        }
        catch (TimeoutException)
        {
            if (!dap) Send(new { jsonrpc = "2.0", method = "$/cancelRequest", @params = new { id } });
            throw new TimeoutException($"{method} timed out after {timeoutMs} ms.");
        }
        finally { pending.TryRemove(id, out _); }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            process.StandardInput.Close();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(1500)); }
            catch (TimeoutException)
            {
                // Never target a PID supplied to attach, or its process tree.
                if (!process.HasExited) process.Kill(entireProcessTree: !dap);
            }
            await Task.WhenAny(pump, Task.Delay(1000));
        }
        finally { process.Dispose(); }
    }
}
