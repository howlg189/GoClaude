using System.Text.Json;
using System.Text.Json.Nodes;

namespace GoClaude.App.Bridge;

/// <summary>
/// The frozen envelope shape from docs/ipc-contract.md: { type, id, payload }.
/// Payload is kept as a JsonNode so BridgeRouter can shape it per message type
/// without needing one strong CLR type per message.
/// </summary>
public sealed class WebMessage
{
    public string Type { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public JsonNode? Payload { get; set; }

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static WebMessage? FromJson(string json)
    {
        return JsonSerializer.Deserialize<WebMessage>(json, ReadOptions);
    }

    public T? GetPayload<T>()
    {
        if (Payload is null) return default;
        return Payload.Deserialize<T>(ReadOptions);
    }

    public static string BuildJson(string type, string id, object payload)
    {
        var envelope = new JsonObject
        {
            ["type"] = type,
            ["id"] = id,
            ["payload"] = JsonSerializer.SerializeToNode(payload),
        };
        return envelope.ToJsonString();
    }
}
