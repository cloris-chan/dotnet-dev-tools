namespace DotNetDevTools.Debugger;

internal sealed class Inspection(WorkspacePaths paths, DebugState state, Func<string, object, Task<JsonObject>> request)
{
    private static string? Bounded(string? value) => value is { Length: > 960 } ? value[..960] + "…" : value;

    public async Task<JsonObject> ExecuteAsync(string name, JsonObject args)
    {
        int threadId = args.Num("threadId", state.RequireStop(args.Str("stopId")).Num("threadId"));
        return name switch
        {
            "dbg_threads" => await ThreadsAsync(args.Num("offset"), args.Num("limit", 50)),
            "dbg_stack" => await StackAsync(threadId, args.Num("offset"), args.Num("limit", 25), args.Num("context")),
            "dbg_snapshot" => await SnapshotAsync(args, threadId),
            "dbg_variables" => await VariablesAsync(args),
            "dbg_evaluate" => await request("evaluate", new { expression = args["expression"], frameId = args["frameId"], context = "watch" }),
            "dbg_exception_info" => await request("exceptionInfo", new { threadId }),
            _ => throw new ArgumentException("Unknown inspection request.")
        };
    }

    private async Task<JsonObject> ThreadsAsync(int offset, int limit)
    {
        var threads = (await request("threads", new { }))["threads"]!.AsArray();
        return Obj(new { result = threads.Skip(offset).Take(limit), total = threads.Count, offset });
    }

    private async Task<JsonObject> StackAsync(int threadId, int offset, int levels, int context)
    {
        var data = await request("stackTrace", new { threadId, startFrame = offset, levels });
        List<JsonObject> frames = [];
        foreach (var frame in data["stackFrames"].Rows().Take(100))
        {
            var file = frame["source"]?.Str("path");
            int line = frame.Num("line"), column = frame.Num("column");
            var lsp = file != null && line > 0 && column > 0 && paths.Contains(file)
                ? new { file = Path.GetRelativePath(paths.Root, file), line = line - 1, character = column - 1 } : null;
            var row = Obj(new { frameId = frame["id"], name = Bounded(frame.Str("name")), file, line, column, moduleId = frame["moduleId"], lsp });
            if (context > 0 && frames.Count == 0 && file != null && line > 0)
            {
                try
                {
                    var lines = paths.Read(file).ReplaceLineEndings("\n").Split('\n');
                    int start = Math.Max(0, line - 1 - context);
                    var savedSource = lines.Skip(start).Take(line + context - start).Select((text, i) => new { line = start + i + 1, text = Bounded(text) });
                    row.With(new { savedSource });
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    row["contextUnavailable"] = true;
                }
            }
            frames.Add(row);
        }
        return Obj(new { threadId, result = frames, total = data["totalFrames"], offset });
    }

    private async Task<JsonObject> VariablesAsync(JsonObject args)
    {
        const string warning = "Inspecting variables may invoke getters, DebuggerDisplay or user code.";
        var variablesReference = args.Num("variablesReference");
        if (variablesReference == 0)
        {
            if (args["frameId"] == null) throw new ArgumentException("Specify a frameId or variablesReference.");
            var scopes = (await request("scopes", new { frameId = args["frameId"] }))["scopes"].Rows().ToArray();
            if (args.Flag("scopesOnly") || scopes.Length == 0) return Obj(new { warning, scopes });
            variablesReference = (scopes.FirstOrDefault(x => x.Str("name") == "Locals") ?? scopes[0]).Num("variablesReference");
        }
        var variables = (await request("variables", new { variablesReference }))["variables"]!.AsArray();
        int offset = args.Num("offset");
        var result = variables.Rows().Skip(offset).Take(args.Num("limit", 50)).Select(v => new
        {
            name = Bounded(v.Str("name")), type = Bounded(v.Str("type")), value = Bounded(v.Str("value")),
            variablesReference = v["variablesReference"], evaluateName = Bounded(v.Str("evaluateName"))
        });
        return Obj(new { result, total = variables.Count, offset, warning });
    }

    private async Task<JsonObject> SnapshotAsync(JsonObject args, int threadId)
    {
        var data = await ThreadsAsync(args.Num("offset"), args.Num("threadLimit", 8));
        var threads = data["result"].Rows();
        if (!args.Flag("allThreads")) threads = [threads.FirstOrDefault(t => t.Num("id") == threadId) ?? Obj(new { id = threadId })];
        List<JsonObject> stacks = [];
        foreach (var thread in threads)
        {
            try
            {
                var trace = await StackAsync(thread.Num("id"), 0, args.Num("stackDepth", 8), args.Num("context"));
                stacks.Add(Obj(new { thread, frames = trace["result"] }));
            }
            catch (Exception ex) { stacks.Add(Obj(new { thread, error = ex.Message })); }
        }
        state.RequireStop(args.Str("stopId"));
        return state.Status().With(new { threadCount = data["total"], stacks });
    }

    public async Task<JsonObject> SampleAsync(string stopId)
    {
        var snapshot = await SnapshotAsync(Obj(new { stopId, allThreads = true, threadLimit = 6, stackDepth = 6 }), 0);
        var stacks = snapshot["stacks"].Rows().Select(s => new
        {
            thread = s["thread"], error = s["error"],
            frames = s["frames"].Rows().Select(f => new { name = f.Str("name")?.Clip(200), line = f["line"], file = Path.GetFileName(f.Str("file")) })
        });
        return Obj(new { time = DateTime.UtcNow, stacks });
    }
}
