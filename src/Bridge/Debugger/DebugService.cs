namespace DotNetDevTools.Debugger;

internal sealed class DebugService : IMcpService
{
    public string Name => "dotnet-dbg";
    public string Instructions => "Local CoreCLR debugging through SharpDbg. DAP source coordinates are one-based. Prefer unoptimized binaries with matching portable PDBs. Use the current stopId and new frame IDs at each stop. Variables and evaluation may execute user code.";
    private readonly Lock gate = new();
    private readonly Dictionary<string, DebugSession> sessions = [];
    private bool closing;

    public async Task<JsonObject> CallAsync(string name, JsonObject args)
    {
        DebugSession session;
        bool opening = name is "dbg_launch" or "dbg_attach";
        lock (gate)
        {
            if (closing) throw new InvalidOperationException("Closing.");
            if (name == "dbg_status" && args["sessionId"] == null)
            {
                string? command = null, error = null;
                try { command = Host.Tool("sharpdbg"); }
                catch (FileNotFoundException ex) { error = ex.Message; }
                return Obj(new { command, error, testedVersion = "0.1.22", sessions = sessions.Values.Select(s => s.State.Status()) });
            }
            if (opening)
            {
                while (sessions.Count >= 4)
                {
                    var ended = sessions.Values.FirstOrDefault(s => s.State.Ended)
                        ?? throw new InvalidOperationException("No available debug session slot. Close an existing session.");
                    sessions.Remove(ended.State.Id);
                    _ = ended.CloseAsync(false);
                }
                session = new DebugSession(args, name == "dbg_launch");
                sessions.Add(session.State.Id, session);
            }
            else
            {
                if (!sessions.TryGetValue(args.Need("sessionId"), out session!))
                    throw new ArgumentException("Unknown or expired debug session.");
                if (name == "dbg_terminate" && !session.State.Owned) throw new ArgumentException("Use dbg_detach for attached targets.");
                if (name is "dbg_terminate" or "dbg_detach") sessions.Remove(session.State.Id);
            }
        }
        if (name == "dbg_status") return session.State.Status();
        if (name == "dbg_wait") return await session.State.WaitAsync(args.Num("timeoutMs", 10000));
        if (name is "dbg_terminate" or "dbg_detach")
        {
            bool terminateRequested = name == "dbg_terminate";
            await session.CloseAsync(terminateRequested);
            return Obj(new { sessionId = session.State.Id, state = "closed", terminateRequested });
        }
        try { return await session.ExecuteAsync(name, args); }
        catch when (opening)
        {
            lock (gate) sessions.Remove(session.State.Id);
            await session.CloseAsync(session.State.Owned);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        DebugSession[] remaining;
        lock (gate) { closing = true; remaining = sessions.Values.ToArray(); sessions.Clear(); }
        await Task.WhenAll(remaining.Select(s => s.CloseAsync(s.State.Owned && !s.State.Ended)));
    }
}
