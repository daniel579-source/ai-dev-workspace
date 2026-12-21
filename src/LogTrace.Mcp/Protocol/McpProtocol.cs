using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LogTrace.Mcp.Protocol;

/// <summary>
/// Model Context Protocol（MCP）JSON-RPC 2.0 協定常數與資料模型（ADR-0033）。
/// 採純 .NET 10 標準程式庫實作，不引入外部套件，維持離線單機與可稽核性。
/// </summary>
public static class McpProtocol
{
    public const string JsonRpcVersion = "2.0";

    /// <summary>支援的 MCP 協定版本（預設最新，向下相容 2024-11-05）。</summary>
    public const string LatestProtocolVersion = "2025-03-26";

    public static readonly IReadOnlyList<string> SupportedProtocolVersions = ["2025-03-26", "2024-11-05"];

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static class ErrorCodes
    {
        public const int ParseError = -32700;
        public const int InvalidRequest = -32600;
        public const int MethodNotFound = -32601;
        public const int InvalidParams = -32602;
        public const int InternalError = -32603;
        /// <summary>資安原則拒絕對該資源或工具的存取。</summary>
        public const int SecurityDenied = -32001;
    }
}

public sealed record JsonRpcRequest(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] JsonNode? Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] JsonElement? Params = null);

public sealed record JsonRpcResponse(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] JsonNode? Id,
    [property: JsonPropertyName("result")] object? Result = null,
    [property: JsonPropertyName("error")] JsonRpcError? Error = null)
{
    public static JsonRpcResponse Ok(JsonNode? id, object result) =>
        new(McpProtocol.JsonRpcVersion, id?.DeepClone(), result, null);

    public static JsonRpcResponse Fail(JsonNode? id, int code, string message, object? data = null) =>
        new(McpProtocol.JsonRpcVersion, id?.DeepClone(), null, new JsonRpcError(code, message, data));
}

public sealed record JsonRpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("data")] object? Data = null);

public sealed record McpImplementationInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

public sealed record McpToolsCapability(
    [property: JsonPropertyName("listChanged")] bool ListChanged = false);

public sealed record McpServerCapabilities(
    [property: JsonPropertyName("tools")] McpToolsCapability? Tools = null);

public sealed record McpClientCapabilities();

public sealed record McpInitializeResult(
    [property: JsonPropertyName("protocolVersion")] string ProtocolVersion,
    [property: JsonPropertyName("capabilities")] McpServerCapabilities Capabilities,
    [property: JsonPropertyName("serverInfo")] McpImplementationInfo ServerInfo,
    [property: JsonPropertyName("instructions")] string? Instructions = null);

public sealed record McpToolAnnotations(
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("readOnlyHint")] bool ReadOnlyHint = true,
    [property: JsonPropertyName("destructiveHint")] bool DestructiveHint = false,
    [property: JsonPropertyName("idempotentHint")] bool IdempotentHint = true,
    [property: JsonPropertyName("openWorldHint")] bool OpenWorldHint = false);

public sealed record McpToolDefinition(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("inputSchema")] JsonObject InputSchema,
    [property: JsonPropertyName("annotations")] McpToolAnnotations? Annotations = null);

public sealed record McpListToolsResult(
    [property: JsonPropertyName("tools")] IReadOnlyList<McpToolDefinition> Tools);

public sealed record McpContentBlock(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string Text);

public sealed record McpCallToolResult(
    [property: JsonPropertyName("content")] IReadOnlyList<McpContentBlock> Content,
    [property: JsonPropertyName("isError")] bool IsError = false)
{
    public static McpCallToolResult Text(string text, bool isError = false) =>
        new([new McpContentBlock("text", text)], isError);

    public static McpCallToolResult Json(object payload, int maxChars)
    {
        var json = JsonSerializer.Serialize(payload, McpProtocol.JsonOptions);
        if (json.Length > maxChars)
        {
            var truncated = new
            {
                error = $"回應內容大小（{json.Length} 字元）超過資安與權杖上限（{maxChars} 字元），請縮小查詢條件或減少 limit。",
                maxChars,
                actualChars = json.Length,
            };
            return Text(JsonSerializer.Serialize(truncated, McpProtocol.JsonOptions), isError: true);
        }
        return Text(json, isError: false);
    }
}
