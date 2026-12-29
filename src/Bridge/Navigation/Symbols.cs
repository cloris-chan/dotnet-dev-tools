using System.Text.RegularExpressions;

namespace DotNetDevTools.Navigation;

internal sealed class Symbols(Workspace workspace, Documents documents)
{
    private readonly Dictionary<string, string> projects = new(WorkspacePaths.Comparer);
    private readonly OrderedDictionary<string, string[]> lines = new(WorkspacePaths.Comparer);
    private readonly OrderedDictionary<string, List<JsonObject>> outlines = new(WorkspacePaths.Comparer);
    private WorkspacePaths Paths => workspace.Paths;

    public string[] Lines(string file)
    {
        if (lines.TryGetValue(file, out var found)) return found;
        if (lines.Count >= 48) lines.RemoveAt(0);
        return lines[file] = Paths.Read(file).ReplaceLineEndings("\n").Split('\n');
    }

    private string Project(string dir)
    {
        if (projects.TryGetValue(dir, out var known)) return known;
        if (!Paths.Contains(dir)) return "";
        string[] names = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.csproj") : [];
        return projects[dir] = names.Length == 1 ? Paths.Relative(names[0])
            : names.Length > 1 || WorkspacePaths.Comparer.Equals(dir, Paths.Root) ? Paths.Relative(dir)
            : Project(Path.GetDirectoryName(dir)!);
    }

    public static (string? Uri, JsonNode? Range) Location(JsonObject row)
    {
        var node = row["location"] ?? row["target"] ?? row;
        return (node.Str("targetUri") ?? node.Str("uri"), node["targetSelectionRange"] ?? node["selectionRange"] ?? node["range"]);
    }

    public JsonObject Remember(JsonObject row)
    {
        var (uri, range) = Location(row);
        if (Paths.FromUri(uri) is not { } file || range?["start"] == null || !file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return row;
        return row.DeepClone().AsObject().With(new { file, symbolId = workspace.Results.Remember(file, range["start"]!) });
    }

    public async Task<List<JsonObject>> OutlineAsync(string file)
    {
        if (outlines.TryGetValue(file, out var outline)) return outline;
        var doc = documents.Open(file);
        var tree = await workspace.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri = doc.Uri } });
        List<JsonObject> flat = [];
        void Visit(JsonNode? list, string prefix)
        {
            foreach (var node in list.Rows())
            {
                var name = node.Num("kind") == 3 && node.Str("detail") is { } ns ? ns : node.Need("name").Split('(')[0];
                string qualified = prefix;
                if (node.Num("kind") != 1)
                {
                    qualified = prefix.Length == 0 ? name : prefix + "." + name;
                    flat.Add(Obj(new { name = node["name"], qualified, kind = node["kind"], detail = node["detail"],
                        uri = doc.Uri, range = node["range"], selectionRange = node["selectionRange"] }));
                }
                Visit(node["children"], qualified);
            }
        }
        Visit(tree, "");
        if (outlines.Count >= 48) outlines.RemoveAt(0);
        return outlines[file] = flat;
    }

    private static (int Line, int Character) Point(JsonNode position) => (position.Num("line"), position.Num("character"));

    private async Task<JsonObject?> ContainerAsync(string file, JsonNode position)
    {
        var rows = await OutlineAsync(file);
        var point = Point(position);
        return rows.Find(x => Point(x["selectionRange"]!["start"]!) == point)
            ?? rows.FindLast(x => point.CompareTo(Point(x["range"]!["start"]!)) >= 0 && point.CompareTo(Point(x["range"]!["end"]!)) < 0);
    }

    private JsonObject? Decorate(JsonObject item, JsonObject args)
    {
        var (uri, range) = Location(item);
        if (uri == null || range == null) return item;
        var prefix = args.Str("pathPrefix")?.Replace('\\', '/');
        var projectFilter = args.Str("project")?.Replace('\\', '/');
        if (Paths.FromUri(uri) is not { } file) return prefix != null || projectFilter != null ? null : item;
        if (prefix != null && !file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        string? project = null;
        if (projectFilter != null || args.Str("groupBy") is "symbol" or "project" || !args.Flag("includeTests", true))
            project = Project(Path.GetDirectoryName(Path.GetFullPath(file, Paths.Root))!);
        if (!args.Flag("includeTests", true) && Regex.IsMatch(file + " " + project, @"(^|[./_-])(\w*tests?|testing)([./_-]|$)", RegexOptions.IgnoreCase))
            return null;
        if (projectFilter != null && !new[] { project, Path.GetFileName(project), Path.GetFileNameWithoutExtension(project) }
            .Contains(projectFilter, StringComparer.OrdinalIgnoreCase)) return null;

        string? context = null;
        if (args.Flag("includeContext") && file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            try { context = Lines(file).ElementAtOrDefault(range["start"]!.Num("line"))?.Trim().Clip(420); }
            catch (IOException) { /* Generated source may have disappeared. */ }
        }
        return item.DeepClone().AsObject().With(new { file, project, context });
    }

    private static string Signature(string name)
    {
        int offset = name.IndexOf('(');
        return offset < 0 ? "" : name[offset..];
    }

    public async Task<List<JsonObject>> CollectAsync(IEnumerable<JsonObject> entries, JsonObject args, bool remember)
    {
        List<JsonObject> result = [];
        Dictionary<string, List<JsonObject>> groups = [];
        foreach (var item in entries)
        {
            if (Decorate(item, args) is not { } row) continue;
            var (uri, range) = Location(row);
            var value = remember && !args.Flag("compact") ? Remember(row) : row;
            if (args.Flag("compact") && row["file"] != null && range != null)
                value = Obj(new { file = row["file"], line = range["start"]!["line"], character = range["start"]!["character"],
                    endLine = range["end"]!["line"], endCharacter = range["end"]!["character"], context = row["context"] });
            if (args.Str("groupBy") is not { } group) { result.Add(value); continue; }
            var key = row.Str(group) ?? row.Str("file") ?? uri ?? "(other)";
            if (group == "symbol" && row.Str("file") is { } file && range != null && file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                if (await ContainerAsync(file, range["start"]!) is { } owner)
                    key = (row.Str("project") ?? file) + " :: " + owner.Need("qualified") + Signature(owner.Need("name"));
            }
            if (!groups.TryGetValue(key, out var bucket)) groups[key] = bucket = [];
            bucket.Add(value);
        }
        foreach (var (key, members) in groups)
            result.Add(Obj(new { key, count = members.Count, first = members[0], members }));
        return result;
    }

    public async Task<List<JsonObject>> ResolveAsync(JsonObject args)
    {
        var symbol = Regex.Replace(args.Need("symbol").Trim(), "^global::", "");
        var simple = Regex.Replace(symbol.Split('(')[0], "<[^<>]*>", "");
        var query = simple.Split('.').Last();
        if (query.Length == 0) throw new ArgumentException("Use a C# symbol name or a file position.");
        var hits = await workspace.RequestAsync("workspace/symbol", new { query });
        List<JsonObject> matches = [];
        HashSet<(string, int, int)> seen = [];
        foreach (var hit in hits.Rows())
        {
            var row = Decorate(hit, args);
            if (row?.Str("file") is not { } file || !file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
            var start = hit["location"]!["range"]!["start"]!;
            var (line, col) = Point(start);
            int end = hit["location"]!["range"]!["end"]!.Num("character");
            var text = Lines(file).ElementAtOrDefault(line);
            if (text == null || end > text.Length || col > end || text[col..end].TrimStart('@') != query) continue;
            var owner = await ContainerAsync(file, start);
            var name = owner?.Str("qualified") ?? query;
            var qualified = Regex.Replace(name, "<[^<>]*>", "");
            if (qualified != simple && !qualified.EndsWith("." + simple, StringComparison.Ordinal)) continue;
            var signature = Signature(owner?.Str("name") ?? "");
            if (symbol.Contains('(') && Regex.Replace(signature, @"\s", "") != Regex.Replace(Signature(symbol), @"\s", "")) continue;
            if (seen.Add((file, line, col))) matches.Add(Remember(row.With(new { qualified = name + signature })));
        }
        return matches;
    }

    public async Task<JsonObject> ReadAsync(string file, JsonObject request, JsonObject args)
    {
        var position = request["position"]!;
        if (!args.Flag("enclosing"))
        {
            var defs = (await workspace.RequestAsync("textDocument/definition", request)).Rows().Select(Location).ToList();
            var hit = defs.FirstOrDefault(loc => loc.Uri == request["textDocument"]!.Str("uri")
                && Point(loc.Range!["start"]!) == Point(position), defs.FirstOrDefault());
            if (hit.Range != null)
            {
                file = Paths.FromUri(hit.Uri) ?? throw new ArgumentException("Definition is outside the saved workspace.");
                position = hit.Range["start"]!;
            }
        }
        var found = await ContainerAsync(file, position) ?? throw new InvalidOperationException("No declaration range found.");
        var range = found["range"]!;
        var end = Point(range["end"]!);
        var lines = Lines(file);
        List<JsonObject> rows = [];
        for (int i = range["start"]!.Num("line"); i < lines.Length && i < end.Line + (end.Character > 0 ? 1 : 0); i++)
            for (int j = 0; j < Math.Max(1, lines[i].Length); j += 12000)
                rows.Add(Obj(new { line = i, character = j, text = lines[i][j..].Clip(12000) }));
        return workspace.Results.Page(rows, args.Num("limit", 180), new { symbol = Remember(found), file });
    }
}
