namespace DotNetDevTools;

internal static class Host
{
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string Dotnet => Environment.ProcessPath ?? throw new InvalidOperationException("Missing dotnet host.");
    public static string Exe(string command) => OperatingSystem.IsWindows() ? command + ".exe" : command;
    public static string Global(string command) => Path.Combine(Home, ".dotnet", "tools", Exe(command));

    public static IEnumerable<string> SearchDirectories =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(x => x.Trim('"')).Where(Path.IsPathFullyQualified);

    public static string Tool(string command) =>
        SearchDirectories.Select(dir => Path.Combine(dir, Exe(command))).Prepend(Global(command))
            .FirstOrDefault(File.Exists) ?? throw new FileNotFoundException(
                "Missing " + command + ". Run dotnet tool install -g " + (command == "sharpdbg" ? "SharpDbg.Cli" : command));

    public static ProcessStartInfo StartInfo(string command, string cwd, params string[] args)
    {
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var root = Path.GetDirectoryName(Dotnet)!;
        start.Environment["DOTNET_ROOT"] = root;
        start.Environment["PATH"] = string.Join(Path.PathSeparator, SearchDirectories.Prepend(root));
        start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        return start;
    }

    public static async Task<string> RunAsync(string command, string cwd, int timeoutMs, params string[] args)
    {
        using var process = Process.Start(StartInfo(command, cwd, args))!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)); }
        catch (TimeoutException) { if (!process.HasExited) process.Kill(); throw; }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(command)} failed ({process.ExitCode}). {await errors} {await output}");
        return await output;
    }
}
