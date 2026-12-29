internal static class NavigationTests
{
    public static async Task RunAsync(Call call)
    {
        string other = Directory.CreateDirectory(Path.Combine(Temp, "C# workspace")).FullName;
        foreach (var file in Directory.EnumerateFiles(Navigation, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(Navigation, file);
            if (rel.Split(Path.DirectorySeparatorChar).Any(x => x is "bin" or "obj")) continue;
            var dest = Path.Combine(other, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }
        var contract = Path.Combine(other, "Library/Contracts.cs");
        File.WriteAllText(contract, "\n\n" + File.ReadAllText(contract).Replace("ConsoleSink", "OtherSink") +
            "\npublic partial class Parts : IMessageSink { public void Deliver(string message) {} }\n");
        File.WriteAllText(Path.Combine(other, "Library/Extras.cs"), "namespace SemanticProbe;\npublic partial class Parts { public int Count => 1; }\n");
        // Exercise multi-page results without depending on an external solution.
        const int calls = 1024;
        File.WriteAllText(Path.Combine(other, "Library/Paging.cs"),
            "namespace SemanticProbe;\npublic sealed class Paging {\npublic void Touch() {}\npublic void Run() {\n" +
            string.Concat(Enumerable.Repeat("Touch();\n", calls)) + "}\n}\n");
        await Host.RunAsync(Host.Dotnet, other, 60000, "restore", "Probe.slnx", "-v:q");
        var scopes = await Task.WhenAll(ReadyAsync(call, Navigation, "Probe.slnx"), ReadyAsync(call, other, "Probe.slnx"));
        Task<JsonObject> A(string op, object? args = null) => call("lsp_" + op, Obj(args ?? new { }).With(new { workspaceId = scopes[0]["workspaceId"] }));
        Task<JsonObject> B(string op, object? args = null) => call("lsp_" + op, Obj(args ?? new { }).With(new { workspaceId = scopes[1]["workspaceId"] }));
        const string fileName = "Client/Dispatch.cs";
        const string symbol = "SemanticProbe.IMessageSink.Deliver";
        var use = new { file = fileName, line = 6, character = 15 };
        var defs = await Task.WhenAll(A("definition", use), B("definition", use));
        Check(defs.Select(x => x.First()["range"]!["start"]!.Num("line")).SequenceEqual(new[] { 3, 5 }));
        Check((await A("resolve_symbol", new { symbol = "SemanticProbe.Client.Dispatch.Forward" })).Num("total") == 1);
        Check((await A("resolve_symbol", new { symbol = "Deliver" })).Num("total") >= 3);
        Check((await A("workspace_symbols", new { query = "Forward" })).First()["symbolId"] != null);
        Check((await A("document_symbols", new { file = fileName }))["result"].Rows().Any(x => x.Need("qualified").EndsWith("Dispatch.Forward")));
        var resolved = await A("resolve_symbol", new { symbol });
        Check(resolved.Num("total") == 1);
        var id = new { symbolId = resolved.First()["symbolId"] };
        await RejectAsync(B("references", id), "Expired");
        var compact = await A("references", new { id.symbolId, compact = true, includeDeclaration = false });
        Check(compact["result"].Rows().Any(x => x.Str("file") == fileName && x.Num("line") == 6 && x["uri"] == null));
        var page = await A("references", new { id.symbolId, limit = 1, includeContext = true });
        Check(page.Num("total") == 3 && page.First()["context"] != null);
        List<JsonObject> hits = [page.First()];
        while (page["nextCursor"] is { } cursor)
        {
            page = await A("page", new { cursor, limit = 1 });
            hits.Add(page.First());
        }
        Check(hits.Count == 3 && hits.Single(x => x.Str("file") == fileName)["range"]!["start"]!.Num("line") == 6);
        Check((await A("references", new { symbol, project = "Client", includeDeclaration = false })).Num("total") == 1);
        var groups = await B("find_implementations", new { symbol = "IMessageSink" });
        var parts = groups["result"].Rows().Single(x => x.Need("key").EndsWith(".Parts"));
        Check(parts.Num("count") == 2 && (await B("page", new { cursor = parts["cursor"] })).Num("total") == 2);
        Check((await A("callers", id)).First()["callSites"]![0]!["start"]!.Num("line") == 6);
        Check((await A("callees", new { symbol = "Dispatch.Forward" })).Num("total") >= 2);
        Check((await A("type_hierarchy", new { symbol = "IMessageSink", direction = "subtypes" })).First().Str("name") == "ConsoleSink");
        Check((await A("type_definition", use with { character = 9 })).First()["range"]!["start"]!.Num("line") == 1);
        Check((await A("read_symbol", id)).First().Need("text").Contains("void Deliver"));
        Check((await A("read_symbol", Obj(use).With(new { enclosing = true })))["symbol"]!.Need("name").Contains("Forward"));
        Check((await A("rename_preview", new { id.symbolId, newName = "Send" })).Num("total") == 3);
        Check((await A("code_actions", use with { line = 0, character = 1 }))["result"].Rows().All(x => x["title"] != null));
        Check((await A("semantic_tokens", new { file = fileName, line = 6, endLine = 6 }))["result"].Rows().Any(x => x.Str("text") == "Deliver"));
        Check((await A("signature_help", use with { character = 22 }))["result"]!["signatures"].Rows().Any());
        Check((await A("project_diagnostics", new { project = "Client" }))["result"].Rows().All(x => x.Str("file") == fileName));
        Check((await A("diagnostics", new { file = fileName })).Str("state") == "ready");
        var batch = await A("batch", new { queries = new[] { "hover", "definition", "implementation", "stop" }
            .Select(op => new { tool = "lsp_" + op, arguments = id }) });
        var result = batch["result"]!;
        Check(result[0]!["result"]!["contents"] != null && result[1]!["result"]![0]!.Str("file") == "Library/Contracts.cs");
        Check(result[2]!["result"]!.AsArray().Count == 1 && result[3]!["error"] != null);
        await RejectAsync(A("diagnostics", new { file = "../outside.cs" }), "outside");
        await RejectAsync(A("references", new { id.symbolId, limit = 501 }), "Invalid");
        var target = (await B("resolve_symbol", new { symbol = "SemanticProbe.Paging.Touch" })).First();
        foreach (bool abbreviated in new[] { false, true })
            Check(await CountReferencesAsync(call, scopes[1]["workspaceId"]!, target["symbolId"]!, abbreviated) == calls + 1);
        var old = await B("references", new { symbol, limit = 1 });
        // Editors often save atomically by moving a temporary file over the original.
        var temporary = Path.Combine(other, "Library/edited.tmp");
        File.WriteAllText(temporary, File.ReadAllText(contract).Replace("OtherSink", "NewSink"));
        File.Move(temporary, contract, overwrite: true);
        for (int i = 0; i < 40 && (await B("status")).Num("revision") == old.Num("revision"); i++) await Task.Delay(50);
        await RejectAsync(B("page", new { cursor = old["nextCursor"] }), "Expired");
        Check((await B("resolve_symbol", new { symbol = "NewSink" })).Num("total") == 1);
        File.WriteAllText(Path.Combine(other, "Directory.Build.props"), "<Project />");
        for (int i = 0; i < 40 && (await B("status")).Str("state") == "ready"; i++) await Task.Delay(50);
        Check((await B("status")).Str("state") == "reloadRequired" && (await A("status")).Str("state") == "ready");
        var reloaded = await ReadyAsync(call, other, "Probe.slnx");
        Check(reloaded.Str("workspaceId") != scopes[1].Str("workspaceId"));
        await A("stop");
        Check((await call("lsp_status", new { workspaceId = reloaded["workspaceId"] })).Str("state") == "ready");
        Console.WriteLine("Passed multi-workspace navigation, filtering, paging, hierarchy, diagnostics, previews, batch and reload.");
    }
}
