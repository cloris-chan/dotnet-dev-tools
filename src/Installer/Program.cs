using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

try
{
    if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        throw new PlatformNotSupportedException("Run this package with the Windows x64 .NET 11 SDK.");
    if (args.Length > 0 && args is not ["--approve-lsp"])
        throw new ArgumentException("Usage: dotnet DotNetDevTools.Installer.dll [--approve-lsp]");
    var home = Environment.GetEnvironmentVariable("CODEX_HOME");
    var codexHome = string.IsNullOrWhiteSpace(home) ? Path.Combine(Host.Home, ".codex") : Path.GetFullPath(home);
    var codex = await FindCodexAsync();
    await CheckToolsAsync();
    var root = Path.Combine(codexHome, "local-marketplaces", Marketplace.Name);
    Marketplace.Install(root, codexHome);
    await Host.RunAsync(codex, root, 60000, "plugin", "marketplace", "add", ".");
    await Host.RunAsync(codex, root, 60000, "plugin", "add", Marketplace.Selector);
    if (args is ["--approve-lsp"])
    {
        await using var server = new RpcClient(codex, root, "app-server", "--listen", "stdio://");
        await server.InitializeCodexAsync(false);
        var edits = new[] { "lsp_start", "lsp_stop" }.Select(tool => new
        {
            keyPath = $"plugins.{Marketplace.Selector}.mcp_servers.csharp-ls.tools.{tool}.approval_mode",
            value = "approve", mergeStrategy = "upsert"
        });
        await server.RequestAsync("config/batchWrite", new { edits }, 30);
    }
    Console.WriteLine("Installed .NET Dev Tools. Restart Codex and open a new .NET project chat.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Installation failed. " + ex.Message);
    return 1;
}

static async Task<string> FindCodexAsync()
{
    var cli = Host.SearchDirectories.Select(dir => Path.Combine(dir, "codex.exe")).FirstOrDefault(File.Exists);
    if (cli != null) return cli;
    foreach (var process in Process.GetProcessesByName("codex"))
    {
        using (process)
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path?.EndsWith(@"\resources\codex.exe", StringComparison.OrdinalIgnoreCase) == true) return path;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
    }
    var ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
    const string lookup = """
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        foreach ($app in @(Get-AppxPackage -Name OpenAI.Codex -ErrorAction SilentlyContinue)) {
            $candidate = Join-Path $app.InstallLocation 'app\resources\codex.exe'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { $candidate; exit }
        }
        """;
    var desktop = (await Host.RunAsync(ps, AppContext.BaseDirectory, 15000, "-NoProfile", "-NonInteractive", "-Command", lookup)).Trim();
    if (File.Exists(desktop)) return desktop;
    throw new FileNotFoundException("Install Codex Desktop or add the native Codex CLI (codex.exe) to PATH.");
}

static async Task CheckToolsAsync()
{
    var root = AppContext.BaseDirectory;
    var sdks = await Host.RunAsync(Host.Dotnet, root, 15000, "--list-sdks");
    if (!Regex.IsMatch(sdks, @"(?m)^11\.")) throw new InvalidOperationException("Install the .NET 11 SDK.");
    string version = (await Host.RunAsync(Host.Tool("csharp-ls"), root, 15000, "--version")).Trim();
    if (!version.Contains("0.30.0")) Console.WriteLine("Tested with csharp-ls 0.30.0. Found " + version);
    string list = await Host.RunAsync(Host.Dotnet, root, 15000, "tool", "list", "--global");
    var debug = Regex.Match(list, @"(?mi)^sharpdbg\.cli\s+(\S+)");
    if (!debug.Success) Console.WriteLine("Debugging is optional. Enable with dotnet tool install -g SharpDbg.Cli");
    else if (debug.Groups[1].Value != "0.1.22") Console.WriteLine("Tested with SharpDbg.Cli 0.1.22. Found " + debug.Groups[1].Value);
}

internal static class Marketplace
{
    private const string Plugin = "dotnet-dev-tools";
    public const string Name = Plugin + "-local";
    public const string Selector = Plugin + "@" + Name;

    private static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    private static void VerifyPlugin(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || Read(Path.Combine(path, "plugin.json")).Str("name") != Plugin)
            throw new InvalidDataException("Unexpected plugin source at " + path);
    }

    public static void Install(string root, string codexHome)
    {
        var catalogDir = Directory.CreateDirectory(Path.Combine(root, ".agents", "plugins"));
        var catalogFile = Path.Combine(catalogDir.FullName, "marketplace.json");
        var catalog = File.Exists(catalogFile) ? Read(catalogFile) : Obj(new { name = Name, @interface = new { displayName = ".NET Dev Tools" } });
        if (catalog.Str("name") != Name) throw new InvalidDataException("Unexpected marketplace identity.");
        var plugins = (catalog["plugins"] ??= new JsonArray()).AsArray();
        foreach (var old in plugins.Rows().Where(x => x.Str("name") == Plugin).ToArray()) plugins.Remove(old);
        plugins.Add(Obj(new
        {
            name = Plugin, source = new { source = "local", path = "./" + Plugin },
            policy = new { installation = "AVAILABLE", authentication = "ON_INSTALL" }, category = "Developer Tools"
        }));

        var staging = Directory.CreateDirectory(Path.Combine(root, ".extract-" + Guid.NewGuid().ToString("N")));
        var destination = Path.Combine(root, Plugin);
        string? backup = null;
        try
        {
            ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory, Plugin + ".zip"), staging.FullName);
            var source = Path.Combine(staging.FullName, Plugin);
            VerifyPlugin(source);
            if (Read(Path.Combine(source, "plugin.json")).Str("version") != typeof(Marketplace).Assembly.GetName().Version!.ToString(3))
                throw new InvalidDataException("The installer and plugin versions do not match.");
            foreach (var file in new[] { "mcp.json", "runtime/DotNetDevTools.dll", "runtime/CodexSharpDbgHost.exe" })
                if (!File.Exists(Path.Combine(source, file))) throw new InvalidDataException("Missing plugin file " + file);
            var tempCatalog = Path.Combine(staging.FullName, "marketplace.json");
            File.WriteAllText(tempCatalog, catalog.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            if (Directory.Exists(destination))
            {
                VerifyPlugin(destination);
                var folder = Directory.CreateDirectory(Path.Combine(codexHome, "backups", Plugin));
                backup = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N"));
                Directory.Move(destination, backup);
                Console.WriteLine("Previous plugin source backed up to " + backup);
            }
            try
            {
                Directory.Move(source, destination);
                File.Move(tempCatalog, catalogFile, true);
            }
            catch
            {
                if (Directory.Exists(destination) && !Directory.Exists(source)) Directory.Move(destination, source);
                if (backup != null) Directory.Move(backup, destination);
                throw;
            }
        }
        finally
        {
            staging.Refresh();
            if (staging.Exists && staging.Parent?.FullName == Path.GetFullPath(root) && staging.Name.StartsWith(".extract-", StringComparison.Ordinal)
                && (staging.Attributes & FileAttributes.ReparsePoint) == 0) staging.Delete(recursive: true);
        }
    }
}
