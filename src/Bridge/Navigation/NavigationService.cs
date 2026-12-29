// Adapted and modified for .NET Dev Tools from Wayzer107/codex-plugin-ports (Apache-2.0). See NOTICE.
namespace DotNetDevTools.Navigation;

internal sealed class NavigationService(ToolCatalog catalog) : IMcpService
{
    public string Name => "csharp-ls";
    public string Instructions => "Use lsp_start first. Poll lsp_status until ready. Query saved .cs files with symbolId, symbol or zero-based UTF-16 file positions. Follow nextCursor with lsp_page. All edits are previews.";
    private readonly Lock gate = new();
    private readonly List<Workspace> workspaces = [];
    private Workspace? current;
    private readonly CancellationTokenSource shutdown = new();
    private Task? expiry;

    public async Task<JsonObject> CallAsync(string name, JsonObject args)
    {
        Workspace? item;
        lock (gate)
        {
            if (shutdown.IsCancellationRequested) throw new InvalidOperationException("Closing.");
            expiry ??= ExpireAsync();
            item = args.Str("workspaceId") is { } id ? workspaces.FirstOrDefault(x => x.Id == id)
                ?? throw new ArgumentException("Unknown or expired workspaceId.") : current;
            if (name == "lsp_status") return Status(item, args.Flag("details", true));
            if (name == "lsp_start") item = Start(args);
            else if (name == "lsp_stop") Remove(item);
            else if (item == null) throw new ArgumentException("Use lsp_start first.");
            else item.Jobs++;
        }
        if (name == "lsp_stop")
        {
            if (item != null) await item.DisposeAsync();
            lock (gate) return Status(null, false).With(new { stopped = item?.Id });
        }
        if (name == "lsp_start")
        {
            await Task.WhenAny(item!.Startup, Task.Delay(3400));
            lock (gate) return Status(item, true);
        }
        try { return await item!.QueryAsync(name, args, catalog); }
        finally { lock (gate) { item!.Jobs--; item.Last = Environment.TickCount64; } }
    }

    private JsonObject Status(Workspace? item, bool details)
    {
        var status = item?.Status(details) ?? Obj(new { state = "idle" });
        return status.With(new { workspaces = workspaces.Where(x => x != item).Select(x => x.Status(false)) });
    }

    private Workspace Start(JsonObject args)
    {
        var paths = new WorkspacePaths(args.Need("workspace"));
        string? solution = args.Str("solution") is { } file ? paths.Inside(file) : null;
        if (solution != null && Path.GetExtension(solution).ToLowerInvariant() is not (".sln" or ".slnx"))
            throw new ArgumentException("Expected .sln or .slnx.");
        var existing = workspaces.FirstOrDefault(x => WorkspacePaths.Comparer.Equals(x.Paths.Root, paths.Root)
            && WorkspacePaths.Comparer.Equals(x.Solution, solution));
        if (existing != null && !args.Flag("reload") && existing.State is not ("failed" or "reloadRequired"))
        {
            existing.Last = Environment.TickCount64;
            return current = existing;
        }
        if (workspaces.Count >= 3 && existing == null)
            existing = workspaces.Where(x => x.Jobs == 0).MinBy(x => x.Last) ?? throw new InvalidOperationException("All workspace slots are busy.");
        if (existing != null)
        {
            Remove(existing);
            _ = existing.DisposeAsync();
        }
        current = new Workspace(paths, solution);
        workspaces.Add(current);
        return current;
    }

    private void Remove(Workspace? item)
    {
        if (item == null) return;
        workspaces.Remove(item);
        if (current == item) current = workspaces.LastOrDefault();
    }

    private async Task ExpireAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(shutdown.Token))
            {
                Workspace[] expired;
                lock (gate)
                {
                    expired = workspaces.Where(x => x.Jobs == 0 && Environment.TickCount64 - x.Last > 900000).ToArray();
                    foreach (var item in expired) Remove(item);
                }
                foreach (var item in expired) await item.DisposeAsync();
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        Workspace[] all;
        lock (gate) { shutdown.Cancel(); all = workspaces.ToArray(); workspaces.Clear(); }
        await Task.WhenAll(all.Select(x => x.DisposeAsync().AsTask()));
        if (expiry != null) await expiry;
        shutdown.Dispose();
    }
}
