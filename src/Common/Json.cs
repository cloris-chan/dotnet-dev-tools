global using System.Text.Json;
global using System.Text.Json.Nodes;
global using System.Diagnostics;
global using System.Text;
global using static DotNetDevTools.Json;
global using DotNetDevTools;

namespace DotNetDevTools;

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static JsonObject Obj(object value) => JsonSerializer.SerializeToNode(value, Options)!.AsObject();
    public static string Encode(object value) => JsonSerializer.Serialize(value, Options);
    public static JsonObject With(this JsonObject obj, object extra)
    {
        foreach (var item in Obj(extra)) obj[item.Key] = item.Value?.DeepClone();
        return obj;
    }

    public static string? Str(this JsonNode node, string key) => node[key]?.GetValue<string>();
    public static string Need(this JsonNode node, string key) => node.Str(key) ?? throw new InvalidDataException("Missing " + key);
    public static int Num(this JsonNode node, string key, int fallback = 0) => node[key]?.GetValue<int>() ?? fallback;
    public static bool Flag(this JsonNode node, string key, bool fallback = false) => node[key]?.GetValue<bool>() ?? fallback;
    public static IEnumerable<JsonObject> Rows(this JsonNode? value) =>
        value is JsonArray array ? array.OfType<JsonObject>() : value is JsonObject one ? [one] : [];
    public static string Clip(this string text, int limit) => text.Length <= limit ? text : text[..limit];
}
