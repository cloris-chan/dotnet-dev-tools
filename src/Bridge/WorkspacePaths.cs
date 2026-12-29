// Adapted and modified for .NET Dev Tools from Wayzer107/codex-plugin-ports (Apache-2.0). See NOTICE.
namespace DotNetDevTools;

// Check every ancestor so a directory junction cannot redirect a saved file outside the root.
internal sealed class WorkspacePaths
{
    public static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public string Root { get; }

    public WorkspacePaths(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Use an absolute workspace path.");
        Root = Resolve(Path.GetFullPath(path), true);
    }

    private static string Resolve(string path, bool directory, int remaining = 40)
    {
        if (remaining <= 0) throw new IOException("Too many symbolic links.");
        string current = Path.GetPathRoot(path)!;
        foreach (var part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0) continue;
            bool dir = Directory.Exists(current);
            FileSystemInfo info = dir ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.ResolveLinkTarget(false) is { } target)
                current = Resolve(target.FullName, dir, remaining - 1);
        }
        if (!(directory ? Directory.Exists(current) : File.Exists(current))) throw new IOException("Invalid workspace file or directory.");
        return current;
    }

    public bool Contains(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var rel = Path.GetRelativePath(Root, path);
        return rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(rel);
    }

    public string Inside(string path, bool directory = false)
    {
        var full = Path.GetFullPath(path, Root);
        if (!Contains(full)) throw new ArgumentException("Path outside the workspace.");
        var resolved = Resolve(full, directory);
        if (!Contains(resolved)) throw new ArgumentException("Path resolves outside the workspace.");
        return resolved;
    }

    public string Source(string file)
    {
        var path = Inside(file);
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Expected a saved .cs file.");
        return path;
    }

    public string Read(string file)
    {
        string path = Source(file);
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!stream.CanSeek || stream.Length > 2 * 1024 * 1024) throw new IOException("Use a regular source file no larger than 2 MiB.");
        if (!Comparer.Equals(path, Inside(path))) throw new IOException("The file changed while opening.");
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("The file changed while reading.");
        return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
    }

    public string Relative(string file) => Path.GetRelativePath(Root, file).Replace('\\', '/');
    public string? FromUri(string? uri) => Uri.TryCreate(uri, UriKind.Absolute, out var path) && path.IsFile && Contains(path.LocalPath)
        ? Relative(path.LocalPath) : null;
}
