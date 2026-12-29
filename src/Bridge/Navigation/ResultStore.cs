namespace DotNetDevTools.Navigation;

internal sealed class ResultStore
{
    private const int Budget = 32 * 1024 * 1024;
    private sealed record Snapshot(List<JsonObject> Rows, object Meta, int Bytes, long Expires);
    private readonly OrderedDictionary<string, Snapshot> pages = [];
    private readonly OrderedDictionary<string, JsonObject> symbols = [];

    public void Clear() { pages.Clear(); symbols.Clear(); }

    public string Remember(string file, JsonNode position)
    {
        var id = Guid.NewGuid().ToString();
        if (symbols.Count >= 12000) symbols.RemoveAt(0);
        symbols.Add(id, Obj(new { file, line = position["line"], character = position["character"] }));
        return id;
    }

    public JsonObject Lookup(string id) => symbols.TryGetValue(id, out var hit) ? hit
        : throw new ArgumentException("Expired symbolId. Resolve it in this workspace again.");

    public JsonObject Next(string cursor, int limit)
    {
        var parts = cursor.Split(':');
        if (parts.Length is < 2 or > 3 || !pages.TryGetValue(parts[0], out var state) || state.Expires < Environment.TickCount64
            || !int.TryParse(parts[1], out var index) || index < 0)
            throw new ArgumentException("Expired or invalid cursor. Repeat the original query.");
        var rows = state.Rows;
        object meta = state.Meta;
        string suffix = "";
        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[2], out var group) || group < 0 || group >= rows.Count || rows[group]["members"] is not JsonArray members)
                throw new ArgumentException("Invalid group.");
            meta = new { group = rows[group]["key"] };
            suffix = ":" + group;
            rows = members.Rows().ToList();
        }
        if (index >= rows.Count) throw new ArgumentException("Invalid page offset.");
        return Slice(rows, limit, meta, parts[0], index, suffix);
    }

    public JsonObject Page(IEnumerable<JsonObject> items, int limit, object? meta = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var rows = items.ToList();
        meta ??= new { };
        var result = Slice(rows, limit, meta, id, 0, "");
        if (result["nextCursor"] == null && !rows.Any(r => r["members"] != null)) return result;
        int size = JsonSerializer.SerializeToUtf8Bytes(rows, Options).Length;
        if (size > Budget) throw new InvalidOperationException("Result exceeds 32 MiB. Filter by path or project.");
        while (pages.Count > 0 && (pages.Count >= 24 || pages.GetAt(0).Value.Expires < Environment.TickCount64
            || pages.Values.Sum(x => x.Bytes) + size > Budget)) pages.RemoveAt(0);
        pages.Add(id, new Snapshot(rows, meta, size, Environment.TickCount64 + 300000));
        return result;
    }

    private static JsonObject Slice(List<JsonObject> items, int limit, object meta, string id, int offset, string suffix)
    {
        List<JsonObject> result = [];
        int bytes = 0;
        for (int i = offset; i < items.Count && result.Count < limit; i++)
        {
            var row = items[i];
            if (row["members"] != null) row = Obj(new { key = row["key"], count = row["count"], first = row["first"], cursor = $"{id}:0:{i}" });
            int size = JsonSerializer.SerializeToUtf8Bytes(row, Options).Length;
            if (size > 90000) throw new InvalidOperationException("One result exceeds the page limit. Request a narrower range.");
            if (bytes + size > 48000 && result.Count > 0) break;
            bytes += size;
            result.Add(row);
        }
        int next = offset + result.Count;
        string? nextCursor = next < items.Count ? $"{id}:{next}{suffix}" : null;
        return Obj(meta).With(new { result, total = items.Count, offset, nextCursor });
    }
}
