using System.Collections.Concurrent;

namespace DotNetDevTools;

internal sealed class RpcClient : IAsyncDisposable
{
    private readonly Process process;
    private readonly Lock writer = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> pending = new();
    private readonly Task reader;
    private int sequence;

    public RpcClient(string command, string cwd, params string[] args)
    {
        var start = Host.StartInfo(command, cwd, args);
        start.RedirectStandardError = false;
        start.StandardErrorEncoding = null;
        process = Process.Start(start)!;
        reader = ReadAsync();
    }

    private async Task ReadAsync()
    {
        Exception error = new EndOfStreamException("Server closed the connection.");
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                var rpc = JsonNode.Parse(line)!.AsObject();
                if (rpc["id"] == null) continue;
                if (rpc["method"] != null)
                {
                    Send(new { jsonrpc = "2.0", id = rpc["id"], error = new { code = -32601, message = "Unexpected server request" } });
                    continue;
                }
                if (pending.TryGetValue(rpc.Num("id"), out var waiter)) waiter.TrySetResult(rpc);
            }
        }
        catch (Exception ex) { error = ex; }
        finally { foreach (var request in pending.Values) request.TrySetException(error); }
    }

    private void Send(object message)
    {
        lock (writer) process.StandardInput.WriteLine(Encode(message));
    }

    public async Task<JsonObject> RequestAsync(string method, object parameters, int seconds = 130)
    {
        int id = Interlocked.Increment(ref sequence);
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = waiter;
        try
        {
            if (reader.IsCompleted) throw new IOException("Server exited.");
            Send(new { jsonrpc = "2.0", id, method, @params = parameters });
            var rpc = await waiter.Task.WaitAsync(TimeSpan.FromSeconds(seconds));
            if (rpc["error"] is { } error) throw new InvalidOperationException(error.Need("message"));
            return rpc["result"]?.AsObject() ?? [];
        }
        catch (TimeoutException) { throw new TimeoutException("Timeout waiting for " + method); }
        finally { pending.TryRemove(id, out _); }
    }

    public async Task InitializeCodexAsync(bool experimental)
    {
        await RequestAsync("initialize", new
        {
            clientInfo = new { name = experimental ? "dotnet_dev_tools_tests" : "dotnet_dev_tools_installer",
                version = typeof(RpcClient).Assembly.GetName().Version!.ToString(3) },
            capabilities = new { experimentalApi = experimental, requestAttestation = false }
        }, 30);
        Send(new { jsonrpc = "2.0", method = "initialized" });
    }

    public async Task<JsonObject> InitializeMcpAsync()
    {
        var result = await RequestAsync("initialize", new
        {
            protocolVersion = "2025-06-18", clientInfo = new { name = "integration", version = "1" }, capabilities = new { }
        });
        Send(new { jsonrpc = "2.0", method = "notifications/initialized" });
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            process.StandardInput.Close();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (TimeoutException) { if (!process.HasExited) process.Kill(); }
            await Task.WhenAny(reader, Task.Delay(1000));
        }
        finally { process.Dispose(); }
    }
}
