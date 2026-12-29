using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

const string plugin = "dotnet-dev-tools";
string root = Directory.GetCurrentDirectory();
string source = Path.Combine(root, "plugins", plugin);
string dist = Directory.CreateDirectory(Path.Combine(root, "artifacts")).FullName;
string runtime = Path.Combine(source, "runtime");
string setup = Path.Combine(dist, "installer");
string version = typeof(Program).Assembly.GetName().Version!.ToString(3);

var inputs = PluginFiles.Collect(source, version);
inputs.Add("LICENSE", Path.Combine(root, "LICENSE"));
inputs.Add("NOTICE", Path.Combine(root, "NOTICE"));

await PublishAsync("src/Bridge", runtime);
await PublishAsync("windows", runtime);
await PublishAsync("src/Installer", setup);
foreach (string app in new[] { "DotNetDevTools", "CodexSharpDbgHost" })
    foreach (string file in AssemblyFiles(app)) inputs.Add("runtime/" + file, Path.Combine(runtime, file));
inputs.Add("runtime/CodexSharpDbgHost.exe", Path.Combine(runtime, "CodexSharpDbgHost.exe"));

// One self-contained plugin root, with no installation scripts or marketplace metadata.
string standalone = Path.Combine(dist, plugin + ".zip");
Pack(standalone, inputs.ToDictionary(pair => plugin + "/" + pair.Key, pair => pair.Value));
string windows = Path.Combine(dist, "DotNet-Dev-Tools-Windows.zip");
var distribution = AssemblyFiles("DotNetDevTools.Installer").ToDictionary(file => file, file => Path.Combine(setup, file));
distribution.Add(Path.GetFileName(standalone), standalone);
foreach (string file in new[] { "Install-DotNet-Dev-Tools.cmd", "README.txt" })
    distribution.Add(file, Path.Combine(root, "installer", file));
Pack(windows, distribution);
string checksums = Path.Combine(dist, "SHA256SUMS.txt");
File.WriteAllText(checksums, string.Join('\n', new[] { standalone, windows }.Select(Checksum)) + "\n");
Console.WriteLine($"Verified .NET Dev Tools {version}, {inputs.Count} plugin files.");
Console.WriteLine($"Codex New Plugin   {standalone}");
Console.WriteLine($"Windows installer  {windows}");
Console.WriteLine($"SHA-256            {checksums}");

static string[] AssemblyFiles(string name) => [name + ".dll", name + ".deps.json", name + ".runtimeconfig.json"];

async Task PublishAsync(string project, string output)
{
    // Keep publishing isolated from incremental IDE builds that include local PDB paths.
    await Host.RunAsync(Host.Dotnet, root, 120000, "publish", project, "-c", "Release", "--no-self-contained",
        "--artifacts-path", Path.Combine(dist, "publish"), "-p:IncludeSourceRevisionInInformationalVersion=false",
        "-p:DebugType=None", "-p:DebugSymbols=false", "-o", output, "-v:q");
}

static string Checksum(string path)
{
    using var stream = File.OpenRead(path);
    return $"{Convert.ToHexStringLower(SHA256.HashData(stream))}  {Path.GetFileName(path)}";
}

static void Pack(string path, Dictionary<string, string> files)
{
    string temp = path + ".tmp";
    using (var zip = new ZipArchive(File.Create(temp), ZipArchiveMode.Create))
    {
        foreach (var (name, file) in files.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Unexpected link in package " + name);
            if (Path.GetExtension(name) == ".dll")
            {
                using var assembly = new PEReader(File.OpenRead(file));
                if (assembly.ReadDebugDirectory().Any(info =>
                    info.Type is DebugDirectoryEntryType.CodeView or DebugDirectoryEntryType.EmbeddedPortablePdb))
                    throw new InvalidDataException("Unexpected debug symbols in " + name);
            }
            var entry = zip.CreateEntry(name);
            entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var output = entry.Open();
            using var input = File.OpenRead(file);
            input.CopyTo(output);
        }
    }
    using (var zip = ZipFile.OpenRead(temp))
    {
        if (zip.Entries.Count != files.Count || zip.Entries.Select(x => x.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidDataException("Archive file list mismatch.");
        foreach (var entry in zip.Entries)
        {
            if (!files.TryGetValue(entry.FullName, out string? original)) throw new InvalidDataException("Unexpected entry " + entry.FullName);
            using var actual = entry.Open();
            using var input = File.OpenRead(original);
            if (!SHA256.HashData(actual).SequenceEqual(SHA256.HashData(input)))
                throw new InvalidDataException("Archive mismatch in " + entry.FullName);
        }
    }
    File.Move(temp, path, true);
}
