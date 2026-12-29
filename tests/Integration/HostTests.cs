internal static class HostTests
{
    public static async Task RunAsync(string? executable)
    {
        string codex = executable ?? Host.SearchDirectories.Select(x => Path.Combine(x, "codex.exe")).First(File.Exists);
        await using var app = new RpcClient(codex, Root, "app-server", "--listen", "stdio://");
        await app.InitializeCodexAsync(true);
        var catalog = await app.RequestAsync("skills/list", new { cwds = new[] { Navigation }, forceReload = true });
        var skills = catalog["data"].Rows().SelectMany(x => x["skills"].Rows()).Where(x => x.Flag("enabled")).Select(x => x.Str("name")).ToArray();
        Check(skills.Contains("dotnet-dev-tools:csharp-navigation") && skills.Contains("dotnet-dev-tools:dotnet-debugging"));

        async Task<Call> Open(string cwd)
        {
            var start = await app.RequestAsync("thread/start", new { cwd, ephemeral = true, approvalPolicy = "never", sandbox = "workspace-write" });
            var threadId = start["thread"]!["id"];
            var list = await app.RequestAsync("mcpServerStatus/list", new { threadId });
            var servers = list["data"].Rows().Where(x => x["tools"]?["lsp_start"] != null || x["tools"]?["dbg_launch"] != null
                || x.Str("name") is "csharp-ls" or "csharp_ls" or "dotnet-dbg").ToDictionary(x => x.Need("name"), x => x["tools"]!.AsObject());
            Console.WriteLine(string.Join(", ", servers.Select(s => $"{s.Key} {s.Value.Count}")));
            Check(servers.Count == 2 && servers["csharp-ls"].Count == 24 && servers["dotnet-dbg"].Count == 19);
            return async (name, args) => Unpack(await app.RequestAsync("mcpServer/tool/call", new
            {
                threadId, server = name.StartsWith("dbg_", StringComparison.Ordinal) ? "dotnet-dbg" : "csharp-ls",
                tool = name, arguments = args ?? new { }
            }));
        }

        var first = await Open(Navigation);
        var second = await Open(DebugRoot);
        var dbg = await first("dbg_status");
        Check(string.Equals(dbg.Str("command"), Host.Global("sharpdbg"), StringComparison.OrdinalIgnoreCase), dbg);
        await AdminAsync(first, false);
        var workspaces = await Task.WhenAll(ReadyAsync(first, Navigation, "Probe.slnx"), ReadyAsync(second, DebugRoot));
        Check(workspaces[0].Str("workspaceId") != workspaces[1].Str("workspaceId"));
        var point = new { file = "Client/Dispatch.cs", line = 6, character = 15 };
        var rows = await Task.WhenAll(new[] { "definition", "references", "implementation", "callers" }.Select(op => first("lsp_" + op, point)));
        Check(rows[0].First()["range"]!["start"]!.Num("line") == 3 && rows[1].Num("total") == 3);
        Check(rows[2].First()["range"]!["start"]!.Num("line") == 7 && rows[3].First().Need("name").Contains("Forward"));
        await first("lsp_stop");
        Check((await second("lsp_status")).Str("state") == "ready");

        foreach (var (mode, test, before, after, key, expected) in new[]
        {
            ("Classic", "task", "taskAwait", "taskAfter", "n", "40"),
            ("Runtime", "source", "sourceAwait", "sourceAfter", "answer", "21"),
            ("Runtime", "race8", "raceWait", "raceDone", "stamp", "100")
        })
        {
            var s = await second("dbg_launch", new
            {
                workspace = DebugRoot, program = $"bin/{mode}/net11.0/Probe.dll",
                args = new[] { test, Path.Combine(Temp, test) }, breakpoints = new[] { Point(before) }, waitForStop = true
            });
            Check(s.Str("state") == "stopped", s);
            Check((await first("dbg_status"))["sessions"]!.AsArray().Count == 0);
            await second("dbg_breakpoints", Session(s).With(new { file = "Program.cs", breakpoints = Array.Empty<object>() }));
            var step = await second("dbg_step", Token(s).With(new { kind = "over" }));
            Check(step["location"]?.Num("line") == Marks[after], step);
            var snapshot = await second("dbg_snapshot", Token(step));
            var frame = snapshot["stacks"]![0]!["frames"]![0]!;
            var code = await second("lsp_read_symbol", frame["lsp"]!.AsObject().With(new { enclosing = true }));
            Check(code["result"].Rows().Any(x => x.Need("text").Contains("// @" + after)));
            var variables = await second("dbg_variables", Token(step).With(new { frameId = frame["frameId"] }));
            Check(Value(variables, key) == expected);
            Check((await second("dbg_continue", Token(step).With(new { timeoutMs = 5000 }))).Num("exitCode", -1) == 0);
            Console.WriteLine($"DAP to LSP {mode} {test} {code["symbol"]?["qualified"]} {key}={expected}");
        }
        await second("lsp_stop");
    }
}
