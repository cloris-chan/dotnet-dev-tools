global using static Integration;
global using System.Text.RegularExpressions;

string mode = args.FirstOrDefault() ?? "test";
if (mode == "test") Console.Write(await Host.RunAsync(Host.Dotnet, Root, 240000, "run", "--project", "build"));
if (mode is "test" or "host" or "uac")
{
    await Host.RunAsync(Host.Dotnet, Root, 120000, "restore", "tests/navigation/Probe.slnx", "-v:q");
    foreach (var config in new[] { "Classic", "Runtime" })
        await Host.RunAsync(Host.Dotnet, Root, 120000, "build", "tests/debug/Probe.csproj", "-c", config, "-v:q");
    await Host.RunAsync(Host.Dotnet, Root, 120000, "build", "tests/admin/AdminProbe.csproj", "-c", "Debug", "-v:q");
}

switch (mode)
{
    case "test":
        await CheckWorkerPathAsync();
        await using (var server = Bridge("lsp")) await NavigationTests.RunAsync(await OpenAsync(server, "csharp-ls", 24));
        await using (var server = Bridge("dbg"))
        {
            var call = await OpenAsync(server, "dotnet-dbg", 19);
            await AdminAsync(call, false);
            foreach (var config in new[] { "Classic", "Runtime" }) await new DebugTests(call, config).RunAsync();
        }
        break;
    case "verify":
        await using (var lsp = Bridge("lsp"))
        await using (var dbg = Bridge("dbg"))
        {
            var navigate = await OpenAsync(lsp, "csharp-ls", 24);
            var debug = await OpenAsync(dbg, "dotnet-dbg", 19);
            Check((await navigate("lsp_status")).Str("state") == "idle");
            Check((await debug("dbg_status"))["sessions"]!.AsArray().Count == 0);
            Console.WriteLine("Verified both stdio servers and all 43 tools from the standalone plugin ZIP.");
        }
        break;
    case "references" when args.Length == 4:
        await using (var server = Bridge("lsp"))
            await CheckReferencesAsync(await OpenAsync(server, "csharp-ls", 24), args[1], args[2], args[3]);
        break;
    case "host" when args.Length is 1 or 2:
        await HostTests.RunAsync(args.ElementAtOrDefault(1));
        break;
    case "uac":
        await using (var server = Bridge("dbg")) await AdminAsync(await OpenAsync(server, "dotnet-dbg", 19), true);
        break;
    default: throw new ArgumentException("Expected test, verify, host [codex.exe], references <root> <solution> <symbol>, or uac.");
}
Console.WriteLine("Passed " + mode);

internal delegate Task<JsonObject> Call(string name, object? args = null);

internal static class Integration
{
    public static readonly string Root = Directory.GetCurrentDirectory();
    public static readonly string Navigation = Path.GetFullPath("tests/navigation");
    public static readonly string DebugRoot = Path.GetFullPath("tests/debug");
    public static readonly string Temp = Directory.CreateTempSubdirectory("dotnet 中文 # ").FullName;
    public static readonly Dictionary<string, int> Marks = File.ReadAllLines(Path.Combine(DebugRoot, "Program.cs"))
        .Select((line, i) => (Match: Regex.Match(line, @"// @(\w+)"), Line: i + 1))
        .Where(x => x.Match.Success).ToDictionary(x => x.Match.Groups[1].Value, x => x.Line);

    public static void Check(bool ok, object? detail = null, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? condition = null)
    {
        if (!ok) throw new InvalidDataException($"Failed {condition} {detail}");
    }

    public static async Task RejectAsync(Task<JsonObject> task, string reason)
    {
        try { await task; }
        catch (InvalidOperationException ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidDataException("Expected error containing " + reason);
    }

    private static readonly Lazy<PackagedPlugin> Plugin = new(() => new PackagedPlugin(Root, Temp));
    public static Task CheckWorkerPathAsync() => Plugin.Value.CheckWorkerPathAsync();
    public static RpcClient Bridge(string mode) => Plugin.Value.Open(mode);
    public static JsonObject Unpack(JsonObject response)
    {
        if (response.Flag("isError")) throw new InvalidOperationException(response["content"]![0]!.Need("text"));
        return response["structuredContent"]?.AsObject() ?? JsonNode.Parse(response["content"]![0]!.Need("text"))!.AsObject();
    }

    public static async Task<Call> OpenAsync(RpcClient server, string expected, int count)
    {
        var info = (await server.InitializeMcpAsync())["serverInfo"]!;
        Check(info.Str("name") == expected && info.Str("version") == typeof(Integration).Assembly.GetName().Version!.ToString(3));
        var tools = (await server.RequestAsync("tools/list", new { }))["tools"].Rows().ToDictionary(x => x.Need("name"));
        Check(tools.Count == count);
        foreach (var (name, tool) in tools)
        {
            Check(tool["annotations"]!.Flag("destructiveHint") == (name is "dbg_evaluate" or "dbg_terminate"));
            Check(!tool["inputSchema"]!.Flag("additionalProperties"));
        }
        Call call = async (name, args) => Unpack(await server.RequestAsync("tools/call", new { name, arguments = args ?? new { } }));
        await RejectAsync(call(expected == "csharp-ls" ? "lsp_status" : "dbg_status", new { extra = 1 }), "Unknown");
        return call;
    }

    public static async Task<JsonObject> ReadyAsync(Call call, string workspace, string? solution = null)
    {
        var result = await call("lsp_start", new { workspace, solution });
        for (int i = 0; i < 850 && result.Str("state") is "starting" or "indexing"; i++)
        {
            await Task.Delay(300);
            result = await call("lsp_status", new { workspaceId = result["workspaceId"] });
        }
        Check(result.Str("state") == "ready", result);
        return result;
    }

    public static JsonObject First(this JsonObject result) => result["result"]!.AsArray().First()!.AsObject();
    public static JsonObject Session(JsonObject state) => Obj(new { sessionId = state["sessionId"] });
    public static JsonObject Token(JsonObject state) => Session(state).With(new { stopId = state["stopId"] });
    public static JsonObject Point(string marker) => Obj(new { file = "Program.cs", line = Marks[marker] });
    public static string? Value(JsonObject variables, string name) => variables["result"].Rows().FirstOrDefault(x => x.Str("name") == name)?.Str("value");

    public static async Task AdminAsync(Call call, bool elevate)
    {
        var workspace = Path.GetFullPath("tests/admin");
        const string program = "bin/Debug/net11.0-windows/win-x64/AdminProbe.exe";
        int line = Array.FindIndex(File.ReadAllLines(Path.Combine(workspace, "Program.cs")), x => x.Contains("// @admin")) + 1;
        var launch = new { workspace, program, breakpoints = new[] { new { file = "Program.cs", line } }, waitForStop = true };
        await RejectAsync(call("dbg_launch", Obj(launch).With(new { elevated = false })), "requires Administrator");
        Console.WriteLine("Verified requireAdministrator detection and elevated=false.");
        if (!elevate) return;
        var s = await call("dbg_launch", launch);
        Check(s.Str("state") == "stopped" && s.Str("manifest") == "requireAdministrator" && s.Str("elevation") == "runas", s);
        Check(s["location"]!.Num("line") == line);
        var frame = (await call("dbg_stack", Token(s))).First();
        var values = await call("dbg_variables", Token(s).With(new { frameId = frame["frameId"] }));
        Check(Value(values, "answer") == "42");
        Check((await call("dbg_continue", Token(s).With(new { timeoutMs = 8000 }))).Num("exitCode", -1) == 0);
        Console.WriteLine("Verified elevated breakpoint, answer=42 and exit code 0.");
    }

    public static async Task CheckReferencesAsync(Call call, string path, string solution, string name)
    {
        var workspace = await ReadyAsync(call, Path.GetFullPath(path), solution);
        var id = workspace["workspaceId"];
        var symbol = await call("lsp_resolve_symbol", new { workspaceId = id, symbol = name });
        Check(symbol.Num("total") == 1, symbol);
        int total = await CountReferencesAsync(call, id!, symbol.First()["symbolId"]!, false);
        Check(total > 0 && await CountReferencesAsync(call, id!, symbol.First()["symbolId"]!, true) == total);
        Console.WriteLine($"{solution} {workspace["progress"]?["projectCount"]} projects and {total} distinct references.");
        await call("lsp_stop", new { workspaceId = id });
    }

    public static async Task<int> CountReferencesAsync(Call call, JsonNode workspaceId, JsonNode symbolId, bool compact)
    {
        var page = await call("lsp_references", new { workspaceId, symbolId, limit = 100, compact });
        int total = page.Num("total");
        HashSet<string> positions = [];
        while (true)
        {
            Check(page.Num("offset") == positions.Count && page.Num("total") == total);
            foreach (var hit in page["result"].Rows())
                Check(positions.Add(compact ? Encode(hit) : hit.Str("uri") + Encode(hit["range"]!)));
            if (page["nextCursor"] == null) break;
            page = await call("lsp_page", new { workspaceId, cursor = page["nextCursor"], limit = 100 });
        }
        Check(positions.Count == total);
        return total;
    }
}
