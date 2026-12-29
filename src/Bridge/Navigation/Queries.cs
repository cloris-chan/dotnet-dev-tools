// Adapted and modified for .NET Dev Tools from Wayzer107/codex-plugin-ports (Apache-2.0). See NOTICE.
namespace DotNetDevTools.Navigation;

internal sealed class Queries(Workspace workspace, Documents documents)
{
    private readonly Symbols symbols = new(workspace, documents);

    public async Task<JsonObject> BatchAsync(JsonObject args, ToolCatalog catalog)
    {
        List<JsonObject> result = [];
        foreach (var query in args["queries"].Rows())
        {
            var tool = query.Need("tool");
            var input = query["arguments"]!.AsObject();
            try
            {
                catalog.Validate(tool, input, batch: true);
                result.Add((await ExecuteAsync(tool, input)).With(new { tool }));
            }
            catch (Exception ex) { result.Add(Obj(new { tool, error = ex.Message })); }
        }
        return Obj(new { result });
    }

    public async Task<JsonObject> ExecuteAsync(string name, JsonObject args)
    {
        int limit = args.Num("limit", 50);
        JsonObject Page(IEnumerable<JsonObject> rows, object? meta = null) => workspace.Results.Page(rows, limit, meta);
        async Task<JsonObject> Present(IEnumerable<JsonObject> rows, bool remember = false, object? meta = null) =>
            Page(await symbols.CollectAsync(rows, args, remember), meta);
        JsonObject Candidates(List<JsonObject> rows) => Page(rows, new { state = rows.Count switch { 0 => "notFound", 1 => "resolved", _ => "ambiguous" } });
        var file = args.Str("file");
        switch (name)
        {
            case "lsp_page": return workspace.Results.Next(args.Need("cursor"), limit);
            case "lsp_workspace_symbols":
                var hits = await workspace.RequestAsync("workspace/symbol", new { query = args["query"] });
                return await Present(hits.Rows(), true);
            case "lsp_resolve_symbol": return Candidates(await symbols.ResolveAsync(args));
            case "lsp_document_symbols": return Page((await symbols.OutlineAsync(file!)).Select(symbols.Remember), new { file });
            case "lsp_project_diagnostics":
                var report = await workspace.RequestAsync("workspace/diagnostic", new { previousResultIds = Array.Empty<object>() });
                var entries = from doc in (report?["items"]).Rows()
                              from issue in doc["items"].Rows()
                              where issue.Num("severity", 1) <= args.Num("maxSeverity", 4)
                              select issue.DeepClone().AsObject().With(new { uri = doc["uri"] });
                return await Present(entries);
            case "lsp_diagnostics":
                var issues = await documents.DiagnosticsAsync(documents.Open(file!));
                return issues == null ? Obj(new { file, state = "pending" }) : Page(issues.Rows(), new { file, state = "ready" });
            case "lsp_semantic_tokens": return Page(await TokensAsync(documents.Open(file!), args), new { file });
        }

        var point = args;
        if (args.Str("symbol") is { } symbol)
        {
            var candidates = await symbols.ResolveAsync(Obj(new { symbol }));
            if (candidates.Count != 1) return Candidates(candidates);
            point = candidates[0];
        }
        if (point.Str("symbolId") is { } id) point = workspace.Results.Lookup(id);
        if (point["file"] == null || point["line"] == null || point["character"] == null)
            throw new ArgumentException("Supply symbol, symbolId or file + line + character.");
        var document = documents.Open(point.Need("file"));
        file = workspace.Paths.FromUri(document.Uri)!;
        int line = point.Num("line"), character = point.Num("character");
        if (line >= document.Lines.Length || character > document.Lines[line].Length)
            throw new ArgumentException("The requested position is outside the saved file.");
        var parameters = Obj(new { textDocument = new { uri = document.Uri }, position = new { line, character } });
        switch (name)
        {
            case "lsp_read_symbol": return await symbols.ReadAsync(file, parameters, args);
            case "lsp_rename_preview":
                parameters["newName"] = args.Need("newName");
                return await Present(Edits(await workspace.RequestAsync("textDocument/rename", parameters)), false, new { preview = true });
            case "lsp_code_actions":
                return Page(await ActionsAsync(document, parameters, args), new { preview = true });
            case "lsp_callers" or "lsp_callees" or "lsp_type_hierarchy":
                return await Present(await HierarchyAsync(name, args, parameters), true, new { file });
            case "lsp_references":
                parameters["context"] = Obj(new { includeDeclaration = args.Flag("includeDeclaration", true) });
                break;
            case "lsp_find_implementations": args["groupBy"] = "symbol"; break;
        }
        string method = name switch
        {
            "lsp_type_definition" => "typeDefinition",
            "lsp_find_implementations" => "implementation",
            "lsp_signature_help" => "signatureHelp",
            _ => name[4..]
        };
        var result = await workspace.RequestAsync("textDocument/" + method, parameters);
        if (name is "lsp_hover" or "lsp_signature_help") return new JsonObject { ["file"] = file, ["result"] = result?.DeepClone() };
        return await Present(result.Rows(), true, new { file });
    }

    private async Task<List<JsonObject>> HierarchyAsync(string name, JsonObject args, JsonObject parameters)
    {
        bool type = name == "lsp_type_hierarchy";
        var prepared = await workspace.RequestAsync(type ? "textDocument/prepareTypeHierarchy" : "textDocument/prepareCallHierarchy", parameters);
        string method = type ? "typeHierarchy/" + args.Need("direction")
            : name == "lsp_callers" ? "callHierarchy/incomingCalls" : "callHierarchy/outgoingCalls";
        List<JsonObject> rows = [];
        foreach (var item in prepared.Rows())
        {
            var calls = await workspace.RequestAsync(method, new { item });
            foreach (var call in calls.Rows())
            {
                var node = type ? call : call["from"] ?? call["to"]!;
                var row = Obj(new { name = node["name"], detail = node["detail"], kind = node["kind"], uri = node["uri"],
                    range = node["selectionRange"] ?? node["range"] });
                if (!type) row.With(new { callSiteUri = call["from"]?["uri"] ?? item["uri"], callSites = call["fromRanges"] });
                rows.Add(row);
            }
        }
        return rows;
    }

    private static IEnumerable<JsonObject> Edits(JsonNode? edit)
    {
        if (edit?["changes"] is JsonObject changes)
            foreach (var (uri, edits) in changes)
                foreach (var item in edits.Rows()) yield return item.DeepClone().AsObject().With(new { uri });
        foreach (var change in (edit?["documentChanges"]).Rows())
        {
            if (change["edits"] == null) yield return change;
            foreach (var item in change["edits"].Rows())
                yield return item.DeepClone().AsObject().With(new { uri = change["textDocument"]!["uri"] });
        }
    }

    private async Task<IEnumerable<JsonObject>> ActionsAsync(Document doc, JsonObject parameters, JsonObject args)
    {
        var start = parameters["position"]!;
        var end = new { line = args.Num("endLine", start.Num("line")), character = args.Num("endCharacter", start.Num("character")) };
        var issues = (await documents.DiagnosticsAsync(doc)).Rows().Where(d =>
            d["range"]!["start"]!.Num("line") <= end.line && d["range"]!["end"]!.Num("line") >= start.Num("line"));
        var actions = await workspace.RequestAsync("textDocument/codeAction", new
        {
            textDocument = parameters["textDocument"], range = new { start, end }, context = new { diagnostics = issues }
        });
        return actions.Rows().Select(x => Obj(new { title = x["title"], kind = x["kind"], disabled = x["disabled"],
            isPreferred = x["isPreferred"], editCount = Edits(x["edit"]).Count() }));
    }

    private async Task<List<JsonObject>> TokensAsync(Document document, JsonObject args)
    {
        var legend = workspace.Capabilities["semanticTokensProvider"]?["legend"] ?? throw new InvalidOperationException("Semantic tokens unavailable.");
        var tokens = await workspace.RequestAsync("textDocument/semanticTokens/full", new { textDocument = new { uri = document.Uri } });
        var data = tokens?["data"]?.Deserialize<int[]>() ?? [];
        List<JsonObject> result = [];
        int line = 0, character = 0;
        for (int i = 0; i + 4 < data.Length; i += 5)
        {
            line += data[i];
            character = (data[i] == 0 ? character : 0) + data[i + 1];
            if (line < args.Num("line") || line > args.Num("endLine", int.MaxValue)) continue;
            int length = data[i + 2];
            var modifiers = legend["tokenModifiers"]!.AsArray().Where((_, bit) => (data[i + 4] & (1 << bit)) != 0);
            string text = document.Lines[line][character..].Clip(Math.Min(length, 240));
            result.Add(Obj(new { line, character, length, type = legend["tokenTypes"]![data[i + 3]], modifiers, text }));
        }
        return result;
    }
}
