namespace DotNetDevTools.Debugger;

internal sealed class DebugSession
{
    private sealed record FilePoints(JsonObject[] Points, int[] Ids);
    private readonly Dictionary<string, FilePoints> specs = new(WorkspacePaths.Comparer);
    private readonly SemaphoreSlim queue = new(1);
    private readonly WorkspacePaths paths;
    private readonly Inspection inspection;
    private FramedPeer? peer;
    private int closed;
    public DebugState State { get; }

    public DebugSession(JsonObject args, bool owned)
    {
        paths = new WorkspacePaths(args.Need("workspace"));
        State = new DebugState(paths, owned, args.Flag("justMyCode", true));
        inspection = new Inspection(paths, State, RequestAsync);
    }

    private async Task<JsonObject> RequestAsync(string method, object args) =>
        (await peer!.RequestAsync(method, args, 12000))?.AsObject() ?? [];

    public async Task<JsonObject> ExecuteAsync(string name, JsonObject args)
    {
        await queue.WaitAsync();
        try
        {
            if (State.Ended) throw new InvalidOperationException("Session ended. Inspect dbg_status.");
            if (args.Str("stopId") is { } token) State.RequireStop(token);
            return name switch
            {
                "dbg_launch" or "dbg_attach" => await OpenAsync(args),
                "dbg_breakpoints" => await SetBreakpointsAsync(args),
                "dbg_exception_breakpoints" => await ExceptionsAsync(args["filters"]!),
                "dbg_pause" => await PauseAsync(args.Num("timeoutMs", 5000)),
                "dbg_continue" => await ResumeAsync(args, "continue"),
                "dbg_step" => await ResumeAsync(args, args.Str("kind") switch { "in" => "stepIn", "out" => "stepOut", _ => "next" }),
                "dbg_run_until" => await RunUntilAsync(args),
                "dbg_capture_stacks" => await CaptureAsync(args),
                _ => await inspection.ExecuteAsync(name, args)
            };
        }
        finally { queue.Release(); }
    }

    private async Task<ProcessStartInfo> AdapterAsync(string? program, bool? elevation)
    {
        string adapter = Host.Tool("sharpdbg");
        var helper = Path.Combine(AppContext.BaseDirectory, "CodexSharpDbgHost.exe");
        if (OperatingSystem.IsWindows() && program?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true)
            State.Manifest = (await Host.RunAsync(helper, paths.Root, 5000, "manifest", program)).Trim();
        bool required = State.Manifest == "requireAdministrator";
        if (required && elevation == false)
            throw new InvalidOperationException("This EXE requires Administrator. Set elevated=true for an interactive UAC prompt.");
        State.Elevated = elevation ?? required;
        if (!State.Elevated) return Host.StartInfo(adapter, paths.Root, "--interpreter=vscode");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("UAC elevation requires Windows.");
        if (!WorkspacePaths.Comparer.Equals(adapter, Host.Global("sharpdbg")))
            throw new InvalidOperationException("Elevation requires the user-global .NET tool. Run dotnet tool install -g SharpDbg.Cli.");
        return Host.StartInfo(helper, paths.Root, "relay", adapter);
    }

    private async Task<JsonObject> OpenAsync(JsonObject args)
    {
        var config = Obj(new { justMyCode = State.JustMyCode });
        if (State.Owned)
        {
            var program = paths.Inside(args.Need("program"));
            if (Path.GetExtension(program).ToLowerInvariant() is not (".exe" or ".dll")) throw new ArgumentException("Choose a managed .dll or .exe file.");
            config.With(new { program, args = args["args"] ?? new JsonArray(), stopAtEntry = args.Flag("stopAtEntry"),
                cwd = args.Str("cwd") is { } cwd ? paths.Inside(cwd, true) : paths.Root, console = "internalConsole" });
        }
        else
        {
            State.Pid = args.Num("processId");
            config["processId"] = State.Pid;
        }
        var grouped = args["breakpoints"].Rows().GroupBy(x => paths.Source(x.Need("file")), WorkspacePaths.Comparer).ToArray();
        var start = await AdapterAsync(config.Str("program"), args["elevated"]?.GetValue<bool>());
        if (State.Ended) throw new InvalidOperationException("Session closed during startup.");
        peer = new FramedPeer(start, true, Receive, State.Fail, State.Elevated);
        await peer.RequestAsync("initialize", new
        {
            adapterID = "coreclr", clientID = "codex-dotnet-dbg", pathFormat = "path", linesStartAt1 = true,
            columnsStartAt1 = true, supportsVariableType = true, supportsVariablePaging = true, supportsRunInTerminalRequest = false
        }, State.Elevated ? 45000 : 12000);
        if (!await State.UntilAsync(() => State.Initialized, 6000)) throw new IOException("Missing DAP initialized event.");
        await RequestAsync(State.Owned ? "launch" : "attach", config);
        foreach (var group in grouped)
        {
            var points = group.Select(x => x.DeepClone().AsObject()).ToArray();
            foreach (var point in points) point.Remove("file");
            await ReplaceAsync(group.Key, points);
        }
        await ExceptionsAsync(args["exceptions"] ?? new JsonArray());
        State.Configured();
        await RequestAsync("configurationDone", new { });
        int count = specs.Values.Sum(x => x.Points.Length);
        long deadline = Environment.TickCount64 + args.Num("timeoutMs", 10000);
        if (count > 0 || !State.Owned)
            await State.UntilAsync(() => State.Stopped || (count > 0 ? State.Verified(count) : State.HasModules),
                Math.Min(args.Num("timeoutMs", 4000), 10000));
        var result = args.Flag("waitForStop") ? await State.WaitAsync((int)Math.Max(0, deadline - Environment.TickCount64)) : State.Status();
        return result.With(new { verified = State.Verified(count) });
    }

    private void Receive(JsonObject message)
    {
        if (message.Str("type") == "event") State.Receive(message.Need("event"), message["body"] as JsonObject ?? []);
        else if (message.Str("type") == "request")
            peer!.Send(new { type = "response", request_seq = message["seq"], command = message["command"], success = false,
                message = "Only internalConsole is supported." });
    }

    private async Task<int[]> ReplaceAsync(string path, JsonObject[] points)
    {
        var result = await RequestAsync("setBreakpoints", new
        {
            source = new { name = Path.GetFileName(path), path }, breakpoints = points, sourceModified = false
        });
        var rows = result["breakpoints"].Rows().ToArray();
        State.Replace(specs.GetValueOrDefault(path)?.Ids ?? [], rows, path);
        var ids = rows.Where(x => x["id"] != null).Select(x => x.Num("id")).ToArray();
        specs[path] = new FilePoints(points, ids);
        return ids;
    }

    private async Task<JsonObject> SetBreakpointsAsync(JsonObject args)
    {
        var ids = await ReplaceAsync(paths.Source(args.Need("file")), args["breakpoints"].Rows().ToArray());
        if (args.Num("timeoutMs") > 0) await State.UntilAsync(() => ids.All(i => State.Breakpoint(i)?.Flag("verified") == true), args.Num("timeoutMs"));
        return State.Status().With(new { updated = ids.Select(State.Breakpoint) });
    }

    private async Task<JsonObject> ExceptionsAsync(JsonNode filters)
    {
        await RequestAsync("setExceptionBreakpoints", new { filters });
        return Obj(new { filters });
    }

    private async Task<JsonObject> ResumeAsync(JsonObject args, string method, int? wait = null)
    {
        var previous = State.Resume(args.Need("stopId"));
        try
        {
            await RequestAsync(method, new { threadId = args["threadId"] ?? previous.Stop["threadId"], singleThread = args.Flag("singleThread"),
                granularity = method == "continue" ? null : "line" });
        }
        catch (Exception ex) when (ex is not TimeoutException) { State.Restore(previous); throw; }
        int timeout = wait ?? args.Num("timeoutMs", method == "continue" ? 0 : 10000);
        var result = timeout > 0 ? await State.WaitAsync(timeout) : State.Status();
        if (method != "continue" && result.Str("state") is "exited" or "terminated")
            result["stepNotice"] = "The process exited before another step stop. For async iterators, consider a breakpoint in the consumer.";
        return result;
    }

    private async Task<JsonObject> PauseAsync(int timeout)
    {
        if (!State.Running) throw new InvalidOperationException("Program is not running.");
        await RequestAsync("pause", new { threadId = 0 });
        return await State.WaitAsync(timeout);
    }

    private async Task<JsonObject> RunUntilAsync(JsonObject args)
    {
        int? id;
        Func<Task> reset;
        var point = Obj(new { condition = args["condition"], hitCondition = args["hitCondition"] });
        if (args.Str("functionName") is { } name)
        {
            if (args["file"] != null || args["line"] != null) throw new ArgumentException("Choose a source line or function.");
            var result = await RequestAsync("setFunctionBreakpoints", new { breakpoints = new[] { point.With(new { name }) } });
            id = result["breakpoints"].Rows().FirstOrDefault()?["id"]?.GetValue<int>();
            reset = () => RequestAsync("setFunctionBreakpoints", new { breakpoints = Array.Empty<object>() });
        }
        else
        {
            if (args["file"] == null || args["line"] == null) throw new ArgumentException("Specify file + line or functionName.");
            var path = paths.Source(args.Need("file"));
            var old = specs.GetValueOrDefault(path)?.Points ?? [];
            if (old.Any(x => x.Num("line") == args.Num("line"))) throw new ArgumentException("Line already has a breakpoint.");
            var ids = await ReplaceAsync(path, [.. old, point.With(new { line = args["line"] })]);
            id = ids.Length > old.Length ? ids[^1] : null;
            reset = () => ReplaceAsync(path, old);
        }
        JsonObject stopped;
        try
        {
            if (id == null) throw new InvalidOperationException("Temporary breakpoint rejected.");
            stopped = await ResumeAsync(args, "continue", args.Num("timeoutMs", 10000));
        }
        finally
        {
            if (!State.Ended) await reset();
            if (id.HasValue) State.Forget(id.Value);
        }
        var targetHit = stopped["hitBreakpointIds"]?.AsArray().Any(n => n?.GetValue<int>() == id) == true;
        return State.Status().With(new { timedOut = stopped["timedOut"], targetHit });
    }

    private async Task<JsonObject> CaptureAsync(JsonObject args)
    {
        if (!State.Running) throw new InvalidOperationException("Capture requires a running program.");
        List<JsonObject> samples = [];
        int count = args.Num("count", 3);
        for (int i = 0; i < count && State.Running; i++)
        {
            var paused = await PauseAsync(2500);
            if (paused.Str("reason") != "pause" || !State.Stopped) break;
            try { samples.Add(await inspection.SampleAsync(paused.Need("stopId"))); }
            finally
            {
                if (State.Status().Str("stopId") == paused.Str("stopId")) await ResumeAsync(paused, "continue");
            }
            if (i + 1 < count) await Task.Delay(args.Num("intervalMs", 150));
        }
        return State.Status().With(new { samples });
    }

    public async Task CloseAsync(bool terminate)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        bool ended = State.Ended;
        State.Close();
        if (peer == null) return;
        try
        {
            if (peer.Error == null) await peer.RequestAsync("disconnect", new { terminateDebuggee = terminate && State.Owned }, 3000);
        }
        catch (Exception ex) when (ended || ex is IOException) { /* Adapter already exited. */ }
        finally { await peer.DisposeAsync(); }
    }
}
