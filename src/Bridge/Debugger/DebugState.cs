namespace DotNetDevTools.Debugger;

// DAP events can precede the response to the request that caused them.
// Only a real stopped event advances the token used by frame and variable queries.
internal sealed class DebugState(WorkspacePaths paths, bool owned, bool justMyCode)
{
    private readonly Lock gate = new();
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, JsonObject> modules = [];
    private readonly Dictionary<int, JsonObject> breakpoints = [];
    private readonly Queue<string> messages = [];
    private JsonObject? stop;
    private int epoch;
    private int? exitCode;
    private string? error;
    private volatile string state = "starting";
    public string Id { get; } = Guid.NewGuid().ToString();
    public bool Owned => owned;
    public bool JustMyCode => justMyCode;
    public int? Pid { get; set; }
    public bool Elevated { get; set; }
    public string? Manifest { get; set; }
    public bool Initialized { get; private set; }
    public bool HasModules => modules.Count > 0;
    public bool Ended => state is "exited" or "terminated" or "failed" or "closed";
    public bool Running => state == "running";
    public bool Stopped => state == "stopped";
    private string? Token => Stopped ? $"{Id}:{epoch}" : null;

    public JsonObject Status()
    {
        lock (gate)
        {
            var warnings = modules.Values.Where(m => m.Flag("isOptimized") || m["symbolFilePath"] == null)
                .Take(12).Select(m => new { name = m["name"], isOptimized = m["isOptimized"], symbols = m["symbolStatus"] }).ToArray();
            return Obj(new
            {
                sessionId = Id, state, elevation = Elevated ? "runas" : "normal", manifest = Manifest, stopId = Token,
                processId = Pid, owned, workspace = paths.Root, threadId = stop?["threadId"], reason = stop?["reason"],
                location = stop?["source"]?["path"] is { } file ? new { file, line = stop["line"], column = stop["column"] } : null,
                hitBreakpointIds = stop?["hitBreakpointIds"], allThreadsStopped = stop?["allThreadsStopped"], exitCode, error,
                justMyCode, moduleWarnings = warnings,
                warning = warnings.Length == 0 ? null : "Optimized code or missing PDB. Steps may miss or switch async invocations and local values may be unavailable. Prefer an unoptimized build.",
                breakpoints = breakpoints.Values.Take(80), messages = messages.TakeLast(4)
            });
        }
    }

    private void Signal()
    {
        changed.TrySetResult();
        changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<bool> UntilAsync(Func<bool> condition, int timeout)
    {
        long end = Environment.TickCount64 + timeout;
        while (true)
        {
            Task next;
            lock (gate)
            {
                if (condition()) return true;
                if (Ended) return false;
                next = changed.Task;
            }
            long ms = end - Environment.TickCount64;
            if (ms <= 0) return false;
            try { await next.WaitAsync(TimeSpan.FromMilliseconds(ms)); }
            catch (TimeoutException) { lock (gate) return condition(); }
        }
    }

    public async Task<JsonObject> WaitAsync(int timeout)
    {
        var ok = await UntilAsync(() => Stopped || Ended, timeout);
        return Status().With(new { timedOut = !ok });
    }

    public void Fail(string reason)
    {
        lock (gate)
        {
            if (Ended) return;
            state = "failed";
            error = reason;
            stop = null;
            Signal();
        }
    }

    public void Close()
    {
        lock (gate) { state = "closed"; stop = null; Signal(); }
    }

    public void Receive(string name, JsonObject body)
    {
        lock (gate)
        {
            if (name == "exited") exitCode = body["exitCode"]?.GetValue<int>();
            if (Ended) return;
            switch (name)
            {
                case "initialized": Initialized = true; break;
                case "process": Pid = body.Num("systemProcessId"); break;
                case "module":
                    var m = body["module"]!.AsObject();
                    var id = m["id"]!.ToString();
                    if (body.Str("reason") == "removed") modules.Remove(id);
                    else if (m.Str("path") is { } file && (paths.Contains(file) || m.Flag("isUserCode"))) modules[id] = m;
                    break;
                case "breakpoint":
                    var bp = body["breakpoint"]!.AsObject();
                    if (body.Str("reason") == "removed") breakpoints.Remove(bp.Num("id"));
                    else Record(bp, null);
                    break;
                case "output" when body.Str("category") == "stderr":
                    var output = body.Need("output");
                    messages.Enqueue(output.Length > 1200 ? output[^1200..] : output);
                    if (messages.Count > 8) messages.Dequeue();
                    break;
                case "stopped": epoch++; stop = body; state = "stopped"; break;
                case "continued": stop = null; state = "running"; break;
                case "exited" or "terminated": stop = null; state = name; break;
            }
            Signal();
        }
    }

    public void Configured()
    {
        lock (gate) { if (state == "starting") state = "running"; }
    }

    public JsonObject RequireStop(string? token)
    {
        lock (gate)
        {
            if (token == null || token != Token) throw new ArgumentException("Stale or missing stopId. Inspect dbg_status for the latest stop.");
            return stop!;
        }
    }

    public (JsonObject Stop, int Epoch) Resume(string token)
    {
        lock (gate)
        {
            var previous = RequireStop(token);
            stop = null;
            state = "running";
            return (previous, epoch);
        }
    }

    public void Restore((JsonObject Stop, int Epoch) previous)
    {
        lock (gate)
        {
            if (epoch != previous.Epoch || Ended) return;
            stop = previous.Stop;
            state = "stopped";
            Signal();
        }
    }

    private void Record(JsonObject bp, string? path)
    {
        int id = bp.Num("id");
        var prior = breakpoints.GetValueOrDefault(id);
        breakpoints[id] = Obj(new { id, verified = bp.Flag("verified"),
            file = bp["source"]?.Str("path") ?? path ?? prior?.Str("file"),
            line = bp["line"] ?? prior?["line"], message = bp.Str("message")?.Clip(960) });
    }

    public void Replace(IEnumerable<int> old, JsonObject[] points, string path)
    {
        lock (gate)
        {
            var keep = points.Select(x => x.Num("id")).ToHashSet();
            foreach (int id in old) if (!keep.Contains(id)) breakpoints.Remove(id);
            foreach (var bp in points)
            {
                // An asynchronous verification event may have arrived before this continuation.
                var prior = breakpoints.GetValueOrDefault(bp.Num("id"));
                if (prior?.Flag("verified") == true && !bp.Flag("verified") && !old.Contains(bp.Num("id"))) continue;
                Record(bp, path);
            }
            Signal();
        }
    }

    public void Forget(int id) { lock (gate) breakpoints.Remove(id); }
    public JsonObject? Breakpoint(int id) { lock (gate) return breakpoints.GetValueOrDefault(id); }
    public bool Verified(int count)
    {
        lock (gate) return count > 0 && breakpoints.Count == count && breakpoints.Values.All(x => x.Flag("verified"));
    }
}
