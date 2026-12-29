using System.Buffers.Binary;
using System.Text.RegularExpressions;

internal static class PluginFiles
{
    private const string Schema = "https://agent-plugins.org/schemas/1.0.0/";
    private const string PluginRoot = "$" + "{PLUGIN_ROOT}";

    public static Dictionary<string, string> Collect(string source, string version)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Include(string path)
        {
            var full = Path.Combine(source, path);
            files.Add(path, full);
            return full;
        }

        var manifest = JsonNode.Parse(File.ReadAllText(Include("plugin.json")))!;
        Check(manifest.Str("$schema") == Schema + "plugin.schema.json", "Invalid plugin schema.");
        Check(manifest.Str("name") == "dotnet-dev-tools" && manifest.Str("version") == version, "Plugin name or version mismatch.");
        var settings = manifest["extensions"]!["com.openai"]!;
        Check(settings.Flag("requires_local_executor"), "A local executor is required.");
        var ui = settings["interface"]!;
        Check(ui.Need("displayName").Length is > 0 and <= 30 && ui.Need("shortDescription").Length is > 0 and <= 30,
            "Invalid plugin title or subtitle.");
        Check(ui.Str("category") == "Developer Tools", "Unexpected category.");
        Check(ui.Str("logo") == "./assets/icon.png" && ui.Str("composerIcon") == ui.Str("logo"), "Unexpected icon path.");
        VerifyIcon(Include("assets/icon.png"));

        foreach (var skill in new[] { "csharp-navigation", "dotnet-debugging" })
        {
            string file = Include($"skills/{skill}/SKILL.md");
            var body = File.ReadAllText(file).ReplaceLineEndings("\n");
            // The two skills use a plain name and a JSON-quoted, single-line description.
            var header = Regex.Match(body, @"\A---\nname: ([a-z-]+)\ndescription: (.+)\n---\n");
            Check(header.Success && header.Groups[1].Value == skill &&
                !string.IsNullOrWhiteSpace(JsonSerializer.Deserialize<string>(header.Groups[2].Value)) &&
                new FileInfo(file).Length <= 1024 * 1024, "Invalid skill " + skill);
        }

        var mcp = JsonNode.Parse(File.ReadAllText(Include("mcp.json")))!;
        var servers = mcp["mcpServers"]!.AsObject();
        Check(mcp.Str("$schema") == Schema + "mcp.schema.json" && servers.Count == 2, "Invalid MCP configuration.");
        foreach (var (name, mode) in new[] { ("csharp-ls", "lsp"), ("dotnet-dbg", "dbg") })
        {
            var expected = Obj(new
            {
                type = "stdio", command = "dotnet", cwd = PluginRoot,
                args = new[] { PluginRoot + "/runtime/DotNetDevTools.dll", mode }
            });
            Check(JsonNode.DeepEquals(servers[name], expected), "Unexpected server entry " + name);
        }
        return files;
    }

    private static void VerifyIcon(string file)
    {
        using var stream = File.OpenRead(file);
        Span<byte> header = stackalloc byte[24];
        stream.ReadExactly(header);
        int width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
        int height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
        Check(header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
            header[12..16].SequenceEqual("IHDR"u8) && width == height && width is >= 256 and <= 4096 &&
            stream.Length <= 5 * 1024 * 1024, "Expected a square PNG icon.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
