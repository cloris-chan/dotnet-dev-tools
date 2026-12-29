// Adapted and modified for .NET Dev Tools from Wayzer107/codex-plugin-ports (Apache-2.0). See NOTICE.
using DotNetDevTools.Debugger;
using DotNetDevTools.Navigation;

Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length != 1 || args[0] is not ("lsp" or "dbg"))
{
    Console.Error.WriteLine("Usage: dotnet DotNetDevTools.dll lsp|dbg");
    return 2;
}

var catalog = new ToolCatalog(args[0]);
await using IMcpService service = args[0] == "lsp" ? new NavigationService(catalog) : new DebugService();
var calls = new List<Task>();
while (Console.ReadLine() is { } line)
{
    try
    {
        if (Encoding.UTF8.GetByteCount(line) > 128 * 1024) throw new JsonException();
        var rpc = JsonNode.Parse(line)!.AsObject();
        if (rpc.Str("jsonrpc") != "2.0" || rpc.Str("method") == null) throw new JsonException();
        if (rpc["id"] == null) continue;
        calls.RemoveAll(x => x.IsCompleted);
        if (calls.Count >= 128) await Task.WhenAny(calls);
        calls.Add(RespondAsync(rpc));
    }
    catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException)
    {
        Console.WriteLine("""{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Invalid message or size limit exceeded."}}""");
    }
}
return 0;

async Task RespondAsync(JsonObject rpc)
{
    var id = rpc["id"];
    try
    {
        var parameters = rpc["params"] as JsonObject ?? [];
        string? version = parameters.Str("protocolVersion");
        object? result = rpc.Str("method") switch
        {
            "initialize" => new
            {
                protocolVersion = version is "2024-11-05" or "2025-03-26" or "2025-06-18" ? version : "2025-11-25",
                capabilities = new { tools = new { } },
                serverInfo = new { name = service.Name, version = typeof(Program).Assembly.GetName().Version!.ToString(3) },
                instructions = service.Instructions
            },
            "ping" => new { },
            "resources/list" => new { resources = Array.Empty<object>() },
            "resources/templates/list" => new { resourceTemplates = Array.Empty<object>() },
            "tools/list" => new { tools = catalog.Tools },
            "tools/call" => await InvokeAsync(parameters),
            _ => null
        };
        if (result != null) Console.WriteLine(Encode(new { jsonrpc = "2.0", id, result }));
        else Console.WriteLine(Encode(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Unsupported method." } }));
    }
    catch (Exception ex)
    {
        var result = new { isError = true, content = new[] { new { type = "text", text = ex.Message.Clip(2048) } } };
        Console.WriteLine(Encode(new { jsonrpc = "2.0", id, result }));
    }
}

async Task<object> InvokeAsync(JsonObject parameters)
{
    var name = parameters.Need("name");
    var input = parameters["arguments"]?.AsObject() ?? [];
    catalog.Validate(name, input);
    var structuredContent = await service.CallAsync(name, input);
    string text = Encode(structuredContent);
    if (Encoding.UTF8.GetByteCount(text) > 240 * 1024)
        throw new InvalidOperationException("Response too large. Use a smaller page or fewer items.");
    return new { content = new[] { new { type = "text", text } }, structuredContent };
}

internal interface IMcpService : IAsyncDisposable
{
    string Name { get; }
    string Instructions { get; }
    Task<JsonObject> CallAsync(string name, JsonObject args);
}
