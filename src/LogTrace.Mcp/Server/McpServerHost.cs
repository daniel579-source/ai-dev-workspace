using System.Text.Json;
using System.Text.Json.Nodes;
using LogTrace.Mcp.Protocol;
using LogTrace.Mcp.Security;

namespace LogTrace.Mcp.Server;

/// <summary>
/// LogTrace MCP Server 宿主：透過 stdio JSON-RPC 2.0 處理 MCP 生命週期與工具呼叫（ADR-0033）。
/// 所有診斷記錄只寫向 stderr，絕不污染 stdout 協定串流。
/// </summary>
public sealed class McpServerHost
{
    public const string ServerName = "logtrace-mcp-server";
    public const string ServerVersion = "0.1.0";

    readonly LogTraceMcpTools _tools;
    readonly TextWriter _diagnosticLog;
    bool _initialized;

    public McpServerHost(McpServerSecurityOptions options, TextWriter? diagnosticLog = null)
    {
        _tools = new LogTraceMcpTools(options);
        _diagnosticLog = diagnosticLog ?? TextWriter.Null;
    }

    /// <summary>持續讀取輸入串流並回應，直到串流結束或取消。</summary>
    public async Task RunAsync(Stream input, Stream output, CancellationToken ct = default)
    {
        var transport = new JsonRpcStdioTransport(input, output);
        while (!ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await transport.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (InvalidDataException ex)
            {
                await transport.WriteAsync(JsonRpcResponse.Fail(null, McpProtocol.ErrorCodes.InvalidRequest, ex.Message), ct).ConfigureAwait(false);
                continue;
            }

            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var response = HandleMessage(line, ct);
            if (response is not null)
                await transport.WriteAsync(response, ct).ConfigureAwait(false);
        }
    }

    /// <summary>處理單筆 JSON-RPC 訊息；若為通知（無 id）則傳回 null。</summary>
    public JsonRpcResponse? HandleMessage(string rawJson, CancellationToken ct = default)
    {
        JsonRpcRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<JsonRpcRequest>(rawJson, McpProtocol.JsonOptions);
        }
        catch (JsonException ex)
        {
            return JsonRpcResponse.Fail(null, McpProtocol.ErrorCodes.ParseError, $"JSON 解析失敗：{ex.Message}");
        }

        if (request is null || request.JsonRpc != McpProtocol.JsonRpcVersion || string.IsNullOrWhiteSpace(request.Method))
            return JsonRpcResponse.Fail(request?.Id, McpProtocol.ErrorCodes.InvalidRequest, "無效的 JSON-RPC 2.0 請求。");

        // JSON-RPC 通知沒有 id，不回應
        bool isNotification = request.Id is null;

        try
        {
            object? result = request.Method switch
            {
                "initialize" => HandleInitialize(request.Params),
                "notifications/initialized" => HandleInitializedNotification(),
                "notifications/cancelled" => null,
                "ping" => new { },
                "tools/list" => HandleToolsList(),
                "tools/call" => HandleToolsCall(request.Params, ct),
                _ => throw new MethodNotFoundException(request.Method),
            };

            return isNotification ? null : JsonRpcResponse.Ok(request.Id, result ?? new { });
        }
        catch (MethodNotFoundException ex)
        {
            return isNotification ? null : JsonRpcResponse.Fail(request.Id, McpProtocol.ErrorCodes.MethodNotFound, $"不支援的方法：{ex.MethodName}");
        }
        catch (ArgumentException ex)
        {
            return isNotification ? null : JsonRpcResponse.Fail(request.Id, McpProtocol.ErrorCodes.InvalidParams, ex.Message);
        }
        catch (McpSecurityException ex)
        {
            return isNotification ? null : JsonRpcResponse.Fail(request.Id, McpProtocol.ErrorCodes.SecurityDenied, ex.Message);
        }
        catch (Exception ex)
        {
            // 不回傳堆疊追蹤或內部路徑給外部呼叫端，只記到本機 stderr
            _diagnosticLog.WriteLine($"[LogTrace.Mcp] 未預期錯誤（{request.Method}）：{ex.GetType().Name}");
            return isNotification ? null : JsonRpcResponse.Fail(request.Id, McpProtocol.ErrorCodes.InternalError, "伺服器處理請求時發生內部錯誤。");
        }
    }

    McpInitializeResult HandleInitialize(JsonElement? parameters)
    {
        string requested = McpProtocol.LatestProtocolVersion;
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty("protocolVersion", out var v)
            && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } ver)
        {
            requested = McpProtocol.SupportedProtocolVersions.Contains(ver, StringComparer.Ordinal)
                ? ver
                : McpProtocol.LatestProtocolVersion;
        }

        _initialized = true;
        return new McpInitializeResult(
            ProtocolVersion: requested,
            Capabilities: new McpServerCapabilities(Tools: new McpToolsCapability(ListChanged: false)),
            ServerInfo: new McpImplementationInfo(ServerName, ServerVersion),
            Instructions: "LogTrace 唯讀 MCP Server：所有事件與原始 LOG 皆強制個資遮罩；事實由引擎決定，請附事件序號或出處，勿將相關推斷為因果。");
    }

    object? HandleInitializedNotification()
    {
        _initialized = true;
        return null;
    }

    McpListToolsResult HandleToolsList()
    {
        EnsureInitialized();
        return new McpListToolsResult(_tools.ListTools());
    }

    McpCallToolResult HandleToolsCall(JsonElement? parameters, CancellationToken ct)
    {
        EnsureInitialized();
        if (parameters is not { ValueKind: JsonValueKind.Object } obj
            || !obj.TryGetProperty("name", out var nameProp)
            || nameProp.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(nameProp.GetString()))
        {
            throw new ArgumentException("tools/call 缺少工具名稱（name）。");
        }

        var name = nameProp.GetString()!;
        JsonElement? args = obj.TryGetProperty("arguments", out var a) ? a : null;
        return _tools.Invoke(name, args, ct);
    }

    void EnsureInitialized()
    {
        if (!_initialized)
            throw new ArgumentException("請先呼叫 initialize 完成 MCP 交握。");
    }

    sealed class MethodNotFoundException(string methodName) : Exception
    {
        public string MethodName { get; } = methodName;
    }
}
