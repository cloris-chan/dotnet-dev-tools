using System.IO.Compression;

// Run the released payload in a new path. A working tree can mask missing files,
// incorrect paths or a missing dependency in the drag-and-drop archive.
internal sealed class PackagedPlugin
{
    private readonly string root;
    private readonly JsonObject servers;

    public PackagedPlugin(string repository, string temp)
    {
        const string name = "dotnet-dev-tools";
        var target = Path.Combine(temp, "New Plugin");
        string zip = Path.Combine(repository, "artifacts", name + ".zip");
        ZipFile.ExtractToDirectory(zip, target);
        root = Path.Combine(target, name);
        Check(Directory.GetFileSystemEntries(target).SequenceEqual(new[] { root }), "Expected exactly one plugin directory.");
        var manifest = Read("plugin.json");
        Check(manifest.Str("name") == name && manifest.Str("version") == typeof(PackagedPlugin).Assembly.GetName().Version!.ToString(3));
        Check(manifest.Str("license") == "Apache-2.0");
        foreach (string file in new[] { "LICENSE", "NOTICE" })
            Check(File.ReadAllBytes(Path.Combine(root, file)).SequenceEqual(File.ReadAllBytes(Path.Combine(repository, file))));
        var ui = manifest["extensions"]!["com.openai"]!["interface"]!;
        foreach (var key in new[] { "logo", "composerIcon" })
            Check(File.Exists(Path.Combine(root, ui.Need(key))), "Missing icon " + key);
        foreach (var skill in new[] { "csharp-navigation", "dotnet-debugging" })
            Check(File.Exists(Path.Combine(root, "skills", skill, "SKILL.md")));
        servers = Read("mcp.json")["mcpServers"]!.AsObject();
        Check(servers.Count == 2);
    }

    private JsonObject Read(string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(root, file)))!.AsObject();

    public async Task CheckWorkerPathAsync()
    {
        // A worker invocation never requests elevation. Check path validation
        // before processing any session details, even for the correct filename.
        var helper = Path.Combine(root, "runtime", "CodexSharpDbgHost.exe");
        try
        {
            await Host.RunAsync(helper, root, 10000, "worker", "unused", "0", Path.Combine(root, "sharpdbg.exe"));
        }
        catch (InvalidOperationException e) when (e.Message.Contains("same user-global SharpDbg installation"))
        {
            return;
        }
        throw new InvalidDataException("The worker accepted a non-global adapter path.");
    }

    public RpcClient Open(string mode)
    {
        var server = servers[mode == "lsp" ? "csharp-ls" : "dotnet-dbg"]!;
        Check(server.Str("command") == "dotnet" && server.Str("type") == "stdio");
        var cwd = server.Need("cwd").Replace("$" + "{PLUGIN_ROOT}", root);
        var args = server["args"]!.AsArray().Select(arg => arg!.ToString().Replace("$" + "{PLUGIN_ROOT}", root)).ToArray();
        Check(cwd == root && args.Length == 2 && args[1] == mode);
        Check(Path.GetFullPath(args[0]) == Path.Combine(root, "runtime", "DotNetDevTools.dll"));
        return new RpcClient(Host.Dotnet, cwd, args);
    }
}
