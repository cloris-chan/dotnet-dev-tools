// Adapted and modified for .NET Dev Tools from Wayzer107/codex-plugin-ports (Apache-2.0). See NOTICE.
using System.Text.RegularExpressions;

namespace DotNetDevTools.Navigation;

internal sealed class Workspace : IAsyncDisposable
{
    public string Id { get; } = Guid.NewGuid().ToString();
    public WorkspacePaths Paths { get; }
    public string? Solution { get; }
    public Task Startup { get; }
    public int Jobs { get; set; }
    public long Last { get; set; } = Environment.TickCount64;
    public string State => reload != null ? "reloadRequired" : peer?.Error != null ? "failed" : state;
    public JsonObject Capabilities { get; private set; } = [];
    public ResultStore Results { get; } = new();
    private readonly FileSystemWatcher watcher;
    private readonly object[] folders;
    private readonly Lock gate = new();
    private readonly SemaphoreSlim queue = new(1);
    private readonly HashSet<string> changed = new(WorkspacePaths.Comparer);
    private readonly HashSet<string> projects = [];
    private readonly Queue<string> warnings = [];
    private readonly JsonObject progress = [];
    private readonly Documents documents;
    private FramedPeer? peer;
    private volatile string state = "starting";
    private volatile string? reload;
    private string? error, version;
    private readonly long created = Environment.TickCount64;
    private long? indexedMs;
    private DateTime? queried;
    private int revision = 1, syncedRevision = 1;
    private volatile bool closed;

    public Workspace(WorkspacePaths paths, string? solution)
    {
        Paths = paths;
        Solution = solution;
        documents = new Documents(this);
        folders = [new { uri = new Uri(paths.Root).AbsoluteUri, name = Path.GetFileName(paths.Root) }];
        watcher = new FileSystemWatcher(paths.Root) { IncludeSubdirectories = true, InternalBufferSize = 65536 };
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Deleted += Changed;
        watcher.Renamed += Renamed;
        watcher.Error += (_, e) => reload = e.GetException().Message;
        watcher.EnableRaisingEvents = true;
        Startup = InitializeAsync();
    }

    private void Changed(object sender, FileSystemEventArgs e) => Track(e.Name);

    private void Renamed(object sender, RenamedEventArgs e)
    {
        // Windows may report just one half of a rename. Handle the known path
        // like a creation or deletion. A watcher overflow still requires a reload.
        if (e.OldName != null) Track(e.OldName);
        if (e.Name != null || e.OldName == null) Track(e.Name);
    }

    private void Track(string? name)
    {
        if (name == null) { reload = "Lost a directory event."; return; }
        var parts = name.ToLowerInvariant().Split(Path.DirectorySeparatorChar);
        if (parts.Any(x => x is ".git" or ".vs" or "bin" or "obj" or "artifacts" or "node_modules")) return;
        lock (gate)
        {
            if (Regex.IsMatch(parts[^1], @"\.(csproj|slnx?|props|targets|slnf|ruleset)$|^(global\.json|nuget\.config|\.editorconfig|\.globalconfig)$"))
                reload = name;
            else if (Path.GetExtension(parts[^1]) is ".cs" or ".cshtml") changed.Add(Path.Combine(Paths.Root, name));
            else return;
            revision++;
        }
    }

    public JsonObject Status(bool details)
    {
        lock (gate)
        {
            var status = Obj(new
            {
                workspaceId = Id, workspace = Paths.Root, solution = Solution, state = State, revision,
                pendingRequests = peer?.Pending ?? 0, queuedAndRunning = Jobs, updatedFiles = changed.Count,
                indexedMs, lastQueryAt = queried, reason = reload, error = error ?? peer?.Error
            });
            if (details) status.With(new { version, progress, reportedProjects = projects.Take(250),
                warnings, capabilities = Capabilities });
            return status;
        }
    }

    private async Task InitializeAsync()
    {
        try
        {
            var start = Host.StartInfo(Host.Tool("csharp-ls"), Paths.Root, "server", "--stdio", "--loglevel", "warning");
            if (Solution != null) { start.ArgumentList.Add("--solution"); start.ArgumentList.Add(Solution); }
            peer = new FramedPeer(start, false, Receive);
            var response = await RequestAsync("initialize", new
            {
                processId = Environment.ProcessId, rootPath = Paths.Root, rootUri = new Uri(Paths.Root).AbsoluteUri,
                workspaceFolders = folders,
                capabilities = new
                {
                    general = new { positionEncodings = new[] { "utf-16" } },
                    textDocument = new
                    {
                        synchronization = new { dynamicRegistration = false },
                        publishDiagnostics = new { versionSupport = true },
                        diagnostic = new { dynamicRegistration = false, relatedDocumentSupport = false },
                        codeAction = new { codeActionLiteralSupport = new { codeActionKind = new { valueSet = new[] { "quickfix", "refactor", "source" } } } },
                        documentSymbol = new { hierarchicalDocumentSymbolSupport = true }
                    },
                    workspace = new { applyEdit = false, configuration = true, workspaceFolders = true, diagnostics = new { refreshSupport = true } },
                    window = new { workDoneProgress = true }
                }
            }, 20000);
            Capabilities = response?["capabilities"]?.AsObject() ?? throw new InvalidDataException("Invalid server capabilities.");
            if (Capabilities.Str("positionEncoding") is not (null or "utf-16")) throw new InvalidDataException("Expected UTF-16 positions.");
            if (closed) return;
            Notify("initialized", new { });
            state = "indexing";
            // A semantic query waits for the solution load, unlike the initialize response.
            await RequestAsync("workspace/symbol", new { query = "__CodexWarmup_" + Id.Replace("-", "") }, 240000);
            indexedMs = Environment.TickCount64 - created;
            Last = Environment.TickCount64;
            state = "ready";
        }
        catch (Exception ex) { error = ex.Message; state = "failed"; }
    }

    public Task<JsonNode?> RequestAsync(string method, object args, int timeout = 95000) => peer!.RequestAsync(method, args, timeout);
    public void Notify(string method, object args) => peer!.Send(new { jsonrpc = "2.0", method, @params = args });

    private void Receive(JsonObject rpc)
    {
        var method = rpc.Str("method");
        var p = rpc["params"] as JsonObject ?? [];
        if (rpc["id"] is { } id)
        {
            var reply = Obj(new { jsonrpc = "2.0", id });
            switch (method)
            {
                case "workspace/configuration":
                    reply["result"] = new JsonArray(p["items"].Rows().Select(x => x["section"] == null ? new JsonObject() : (JsonNode?)null).ToArray());
                    break;
                case "workspace/workspaceFolders": reply["result"] = JsonSerializer.SerializeToNode(folders); break;
                case "workspace/applyEdit": reply["result"] = Obj(new { applied = false, failureReason = "Preview only." }); break;
                case "client/registerCapability" or "client/unregisterCapability" or "workspace/diagnostic/refresh"
                    or "workspace/semanticTokens/refresh" or "window/workDoneProgress/create": reply["result"] = null; break;
                default: reply["error"] = Obj(new { code = -32601, message = "Method not found" }); break;
            }
            peer!.Send(reply);
            return;
        }
        if (method == "textDocument/publishDiagnostics") { documents.Publish(p); return; }
        lock (gate)
        {
            if (method == "$/progress" && p["value"] is JsonObject value)
            {
                if (value.Str("kind") == "begin") progress.Clear();
                foreach (string key in new[] { "title", "message", "percentage" })
                    if (value[key] != null) progress[key] = value[key]!.DeepClone();
                var match = Regex.Match(value.Str("message") ?? "", @"^(.+) \(\d+/(\d+)\)$");
                if (match.Success) { projects.Add(match.Groups[1].Value); progress["projectCount"] = int.Parse(match.Groups[2].Value); }
            }
            else if (p.Str("message") is { } message)
            {
                var match = Regex.Match(message, @"initializing, version (\S+)");
                if (match.Success) version = match.Groups[1].Value;
                if (p.Num("type") <= 2) { warnings.Enqueue(message.Clip(380)); if (warnings.Count > 16) warnings.Dequeue(); }
            }
        }
    }

    public async Task<JsonObject> QueryAsync(string name, JsonObject args, ToolCatalog catalog)
    {
        await queue.WaitAsync();
        try
        {
            string[] changes;
            lock (gate)
            {
                if (closed || State != "ready") throw new InvalidOperationException($"Workspace {State}. Poll lsp_status or restart with lsp_start. {error ?? reload}");
                if (revision != syncedRevision) Results.Clear();
                syncedRevision = revision;
                changes = changed.ToArray();
                changed.Clear();
            }
            documents.Refresh(changes);
            var query = new Queries(this, documents);
            var result = name == "lsp_batch" ? await query.BatchAsync(args, catalog) : await query.ExecuteAsync(name, args);
            lock (gate)
            {
                if (closed || reload != null || syncedRevision != revision)
                    throw new InvalidOperationException("Workspace changed during query. Retry with fresh symbols.");
                queried = DateTime.UtcNow;
                return result.With(new { workspaceId = Id, revision });
            }
        }
        finally { queue.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        closed = true;
        watcher.Dispose();
        if (peer == null) return;
        try
        {
            if (State == "ready" || State == "reloadRequired")
            {
                await RequestAsync("shutdown", new { }, 1500);
                Notify("exit", new { });
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException) { /* Transport cleanup below. */ }
        finally { await peer.DisposeAsync(); }
    }
}
