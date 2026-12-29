// Adapted and modified for .NET Dev Tools from Wayzer107/codex-plugin-ports (Apache-2.0). See NOTICE.
using System.Reflection;

namespace DotNetDevTools;

internal sealed class ToolCatalog
{
    public JsonObject[] Tools { get; }

    public ToolCatalog(string service)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(service + ".json")!;
        var catalog = JsonNode.Parse(stream)!;
        Tools = catalog["tools"].Rows().Select(tool =>
        {
            var properties = new JsonObject();
            var required = new List<string>();
            // Named schemas are shared across tools. A suffix selects a variant and * marks a required parameter.
            foreach (string entry in tool.Need("fields").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var schema = entry.TrimEnd('*');
                var name = schema.Split(':')[0];
                properties.Add(name, catalog["properties"]![schema]!.DeepClone());
                if (entry.EndsWith('*')) required.Add(name);
            }
            bool read = tool.Str("mode") == "read";
            return Obj(new
            {
                name = tool["name"], description = tool["description"],
                inputSchema = new { type = "object", properties, required, additionalProperties = false },
                annotations = new { readOnlyHint = read, destructiveHint = tool.Str("mode") == "destructive",
                    idempotentHint = read, openWorldHint = !read }
            });
        }).ToArray();
    }

    public void Validate(string name, JsonObject args, bool batch = false)
    {
        var tool = Tools.FirstOrDefault(t => t.Str("name") == name) ?? throw new ArgumentException("Unknown tool.");
        if (batch && (!tool["annotations"]!.Flag("readOnlyHint") || name is "lsp_status" or "lsp_batch" || args.ContainsKey("workspaceId")))
            throw new ArgumentException("Use a query in the batch workspace.");
        Check(tool["inputSchema"]!, args, "arguments");
        if (batch && tool["inputSchema"]!["properties"]!["limit"] != null)
            args["limit"] = Math.Min(args.Num("limit", 12), 20);
    }

    private static void Check(JsonNode schema, JsonNode? value, string label)
    {
        switch (schema.Str("type"))
        {
            case "object" when value is JsonObject obj:
                if (schema["required"] is JsonArray keys)
                    foreach (var key in keys)
                        if (!obj.ContainsKey(key!.ToString())) throw new ArgumentException($"Missing {label}.{key}");
                foreach (var (key, child) in obj)
                {
                    if (schema["properties"]?[key] is { } field) Check(field, child, label + "." + key);
                    else if (!schema.Flag("additionalProperties")) throw new ArgumentException($"Unknown {label}.{key}");
                }
                return;
            case "array" when value is JsonArray items && items.Count <= schema.Num("maxItems"):
                for (int i = 0; i < items.Count; i++) Check(schema["items"]!, items[i], $"{label}[{i}]");
                return;
            case "integer" when value is JsonValue number && number.TryGetValue<int>(out int n)
                    && n >= schema.Num("minimum") && n <= schema.Num("maximum"):
            case "boolean" when value is JsonValue flag && flag.TryGetValue<bool>(out _):
                return;
            case "string" when value is JsonValue str && str.TryGetValue<string>(out var s)
                    && !s.Contains('\0') && s.Trim().Length >= schema.Num("minLength")
                    && (schema["enum"] is not JsonArray values || values.Any(x => x?.ToString() == s)):
                return;
        }
        throw new ArgumentException($"Invalid {label} ({schema["enum"] ?? schema["type"]})");
    }
}
