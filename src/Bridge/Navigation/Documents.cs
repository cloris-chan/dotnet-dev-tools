// Adapted and modified for .NET Dev Tools from Wayzer107/codex-plugin-ports (Apache-2.0). See NOTICE.
namespace DotNetDevTools.Navigation;

internal sealed record Document(string Uri, int Version, string Text)
{
    public string[] Lines { get; } = Text.ReplaceLineEndings("\n").Split('\n');
}

internal sealed class Documents(Workspace workspace)
{
    private readonly OrderedDictionary<string, Document> open = new();
    private readonly OrderedDictionary<string, JsonObject> reports = new();
    private JsonObject? Sync => workspace.Capabilities["textDocumentSync"] as JsonObject;
    private int Change => Sync?.Num("change") ?? workspace.Capabilities.Num("textDocumentSync", 1);
    private bool CanOpen => Sync?.Flag("openClose", true) ?? Change != 0;

    private void Close(string uri)
    {
        if (open.Remove(uri) && CanOpen) workspace.Notify("textDocument/didClose", new { textDocument = new { uri } });
        lock (reports) reports.Remove(uri);
    }

    public Document Open(string file)
    {
        var path = workspace.Paths.Source(file);
        var uri = new Uri(path).AbsoluteUri;
        var text = workspace.Paths.Read(path);
        open.Remove(uri, out var old);
        if (old?.Text == text) { open.Add(uri, old); return old; }
        if (open.Count >= 32) Close(open.GetAt(0).Key);
        int version = (old?.Version ?? 0) + 1;
        lock (reports) reports.Remove(uri);
        if (old != null && Change is 1 or 2)
        {
            var end = new { line = old.Lines.Length - 1, character = old.Lines[^1].Length };
            var range = Change == 2 ? new { start = new { line = 0, character = 0 }, end } : null;
            workspace.Notify("textDocument/didChange", new { textDocument = new { uri, version }, contentChanges = new[] { new { range, text } } });
        }
        else if (CanOpen)
        {
            if (old != null) workspace.Notify("textDocument/didClose", new { textDocument = new { uri } });
            workspace.Notify("textDocument/didOpen", new { textDocument = new { uri, version, languageId = "csharp", text } });
        }
        return open[uri] = new Document(uri, version, text);
    }

    public void Refresh(IEnumerable<string> files)
    {
        List<object> changes = [];
        foreach (string file in files)
        {
            if (!workspace.Paths.Contains(file)) continue;
            var existing = File.Exists(file);
            string path;
            try { path = existing ? workspace.Paths.Inside(file) : file; }
            catch (ArgumentException) { continue; }
            var uri = new Uri(path).AbsoluteUri;
            if (existing && open.ContainsKey(uri)) { Open(path); continue; }
            if (!existing) Close(uri);
            changes.Add(new { uri, type = existing ? 2 : 3 });
        }
        if (changes.Count > 0) workspace.Notify("workspace/didChangeWatchedFiles", new { changes });
    }

    public void Publish(JsonObject report)
    {
        lock (reports)
        {
            reports[report.Need("uri")] = report;
            if (reports.Count > 256) reports.RemoveAt(0);
        }
    }

    public async Task<JsonArray?> DiagnosticsAsync(Document doc)
    {
        if (workspace.Capabilities["diagnosticProvider"] != null)
        {
            var report = await workspace.RequestAsync("textDocument/diagnostic", new { textDocument = new { uri = doc.Uri } });
            return report?["items"] as JsonArray ?? throw new InvalidDataException("Incomplete diagnostic report. Retry after indexing.");
        }
        lock (reports)
        {
            return reports.TryGetValue(doc.Uri, out var report) && report.Num("version", doc.Version) >= doc.Version
                ? report["diagnostics"] as JsonArray : null;
        }
    }
}
