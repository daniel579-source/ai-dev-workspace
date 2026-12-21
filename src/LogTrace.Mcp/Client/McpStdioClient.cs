using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogTrace.Mcp.Protocol;
using LogTrace.Mcp.Security;

namespace LogTrace.Mcp.Client;

/// <summary>
/// 具備資安防護的本機 stdio MCP Client（ADR-0033）：
/// <list type="bullet">
/// <item>僅允許本機 stdio 行程通訊，使用 <c>UseShellExecute = false</c> 與 <c>ArgumentList</c>（防命令注入）。</item>
/// <item>呼叫工具前檢查工具白名單與唯讀宣告（<c>readOnlyHint == true</c>），預設封鎖任何非唯讀工具。</item>
/// <item>送出參數前可強制以 <see cref="McpMaskingGuard"/> 遮罩字串中的個資。</item>
/// <item>嚴格執行逾時、回應大小上限，並在釋放時終止整個子行程樹（不殘留孤兒行程）。</item>
/// </list>
/// </summary>
public sealed class McpStdioClient : IAsyncDisposable
{
    public const string ClientName = "logtrace-mcp-client";
    public const string ClientVersion = "0.1.0";

    readonly McpServerEntry _entry;
    readonly McpMaskingGuard _outboundMasker;
    readonly McpAuditLogger _audit;
    readonly Process? _process;
    readonly JsonRpcStdioTransport _transport;
    readonly SemaphoreSlim _rpcLock = new(1, 1);
    readonly List<string> _stderrTail = [];
    readonly Lock _stderrLock = new();
    long _nextId;
    IReadOnlyDictionary<string, McpToolDefinition>? _toolCache;
    bool _disposed;

    public string ServerId => _entry.Id;
    public McpInitializeResult? ServerInfo { get; private set; }

    McpStdioClient(McpServerEntry entry, McpMaskingGuard outboundMasker, McpAuditLogger audit, Process? process,
        Stream inputStream, Stream outputStream, int maxResponseBytes)
    {
        _entry = entry;
        _outboundMasker = outboundMasker;
        _audit = audit;
        _process = process;
        _transport = new JsonRpcStdioTransport(inputStream, outputStream, maxResponseBytes);

        if (process is not null)
        {
            // 背景收集 stderr（保留最近 20 行供除錯，避免緩衝區塞滿造成子行程死鎖）
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        lock (_stderrLock)
                        {
                            if (_stderrTail.Count >= 20) _stderrTail.RemoveAt(0);
                            _stderrTail.Add(line);
                        }
                    }
                }
                catch
                {
                    // 行程結束時略過
                }
            });
        }
    }

    internal static async Task<McpStdioClient> ConnectStreamAsync(
        McpServerEntry entry,
        Stream serverToClient,
        Stream clientToServer,
        IReadOnlyList<string>? extraOutboundMaskPatterns = null,
        string? auditLogPath = null,
        int maxResponseBytes = 2 * 1024 * 1024,
        CancellationToken ct = default)
    {
        McpClientConfig.Validate(new McpClientConfig { Servers = [entry] });
        var masker = new McpMaskingGuard(extraPatterns: extraOutboundMaskPatterns);
        var audit = new McpAuditLogger(auditLogPath);
        var client = new McpStdioClient(entry, masker, audit, null, serverToClient, clientToServer, maxResponseBytes);
        await client.HandshakeAsync(ct).ConfigureAwait(false);
        return client;
    }

    /// <summary>啟動核准的本機 stdio MCP Server 並完成 initialize 交握。</summary>
    public static async Task<McpStdioClient> ConnectAsync(
        McpServerEntry entry,
        IReadOnlyList<string>? extraOutboundMaskPatterns = null,
        string? auditLogPath = null,
        int maxResponseBytes = 2 * 1024 * 1024,
        CancellationToken ct = default)
    {
        // 先用設定驗證守門把關（防止呼叫端繞過 McpClientConfig.Load）
        McpClientConfig.Validate(new McpClientConfig { Servers = [entry] });

        var psi = new ProcessStartInfo
        {
            FileName = entry.Command,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!string.IsNullOrWhiteSpace(entry.WorkingDirectory))
            psi.WorkingDirectory = entry.WorkingDirectory;
        foreach (var arg in entry.Args)
            psi.ArgumentList.Add(arg);

        var process = Process.Start(psi) ?? throw new InvalidOperationException($"無法啟動 MCP Server「{entry.Id}」：{entry.Command}");
        var masker = new McpMaskingGuard(extraPatterns: extraOutboundMaskPatterns);
        var audit = new McpAuditLogger(auditLogPath);
        var client = new McpStdioClient(entry, masker, audit, process, process.StandardOutput.BaseStream, process.StandardInput.BaseStream, maxResponseBytes);

        try
        {
            await client.HandshakeAsync(ct).ConfigureAwait(false);
            return client;
        }
        catch (Exception ex)
        {
            audit.Record("client", "connect", entry.Id, "error", ex.GetType().Name);
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    async Task HandshakeAsync(CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Min(_entry.TimeoutSeconds, 30)));

        var initParams = new
        {
            protocolVersion = McpProtocol.LatestProtocolVersion,
            capabilities = new McpClientCapabilities(),
            clientInfo = new McpImplementationInfo(ClientName, ClientVersion),
        };
        var initResult = await SendRequestAsync<McpInitializeResult>("initialize", initParams, timeoutCts.Token).ConfigureAwait(false);
        ServerInfo = initResult;
        await SendNotificationAsync("notifications/initialized", new { }, timeoutCts.Token).ConfigureAwait(false);
        _audit.Record("client", "connect", _entry.Id, "ok", $"{initResult.ServerInfo.Name}@{initResult.ServerInfo.Version}");
    }

    public async Task PingAsync(CancellationToken ct = default)
    {
        using var cts = CreateTimeoutCts(ct);
        _ = await SendRequestAsync<JsonElement>("ping", new { }, cts.Token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<McpToolDefinition>> ListToolsAsync(CancellationToken ct = default)
    {
        using var cts = CreateTimeoutCts(ct);
        var result = await SendRequestAsync<McpListToolsResult>("tools/list", new { }, cts.Token).ConfigureAwait(false);
        _toolCache = result.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        return result.Tools;
    }

    /// <summary>
    /// 呼叫遠端（本機 stdio）MCP 工具。呼叫前會強制套用白名單、唯讀宣告檢查與送出參數個資遮罩。
    /// </summary>
    public async Task<McpCallToolResult> CallToolAsync(string toolName, JsonObject? arguments = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            throw new ArgumentException("工具名稱不可空白。", nameof(toolName));

        // 1. 工具白名單檢查
        if (_entry.AllowedTools.Count > 0 && !_entry.AllowedTools.Contains(toolName, StringComparer.Ordinal))
        {
            var reason = $"工具「{toolName}」不在 MCP Server「{_entry.Id}」的核准白名單內。";
            _audit.Record("client", "tools/call", $"{_entry.Id}/{toolName}", "blocked", "not-in-allowlist");
            throw new McpSecurityException(reason);
        }

        // 2. 取得工具宣告並檢查唯讀限制（預設只允許 readOnlyHint == true）
        if (_toolCache is null)
            await ListToolsAsync(ct).ConfigureAwait(false);

        if (!_toolCache!.TryGetValue(toolName, out var def))
        {
            _audit.Record("client", "tools/call", $"{_entry.Id}/{toolName}", "blocked", "unknown-tool");
            throw new McpSecurityException($"MCP Server「{_entry.Id}」未宣告工具「{toolName}」，拒絕呼叫。");
        }

        bool isDeclaredReadOnly = def.Annotations?.ReadOnlyHint == true && def.Annotations?.DestructiveHint != true;
        if (!_entry.AllowNonReadOnlyTools && !isDeclaredReadOnly)
        {
            var reason = $"工具「{toolName}」未標示為唯讀安全工具（readOnlyHint=true, destructiveHint=false），依資安原則已封鎖呼叫。";
            _audit.Record("client", "tools/call", $"{_entry.Id}/{toolName}", "blocked", "non-readonly-tool");
            throw new McpSecurityException(reason);
        }

        // 3. 送出參數個資遮罩（防敏感資料外流至外部 MCP 工具）
        JsonNode? sanitizedArgs = arguments is null
            ? new JsonObject()
            : _entry.SanitizeOutboundArguments ? _outboundMasker.MaskJson(arguments) : arguments.DeepClone();

        using var cts = CreateTimeoutCts(ct);
        try
        {
            var payload = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = sanitizedArgs,
            };
            var result = await SendRequestAsync<McpCallToolResult>("tools/call", payload, cts.Token).ConfigureAwait(false);
            _audit.Record("client", "tools/call", $"{_entry.Id}/{toolName}", result.IsError ? "error" : "ok");
            return result;
        }
        catch (Exception ex) when (ex is not McpSecurityException)
        {
            _audit.Record("client", "tools/call", $"{_entry.Id}/{toolName}", "error", ex.GetType().Name);
            throw;
        }
    }

    CancellationTokenSource CreateTimeoutCts(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_entry.TimeoutSeconds));
        return cts;
    }

    async Task SendNotificationAsync(string method, object parameters, CancellationToken ct)
    {
        var msg = new
        {
            jsonrpc = McpProtocol.JsonRpcVersion,
            method,
            @params = parameters,
        };
        await _rpcLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _transport.WriteAsync(msg, ct).ConfigureAwait(false);
        }
        finally
        {
            _rpcLock.Release();
        }
    }

    async Task<T> SendRequestAsync<T>(string method, object parameters, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long id = Interlocked.Increment(ref _nextId);
        var req = new
        {
            jsonrpc = McpProtocol.JsonRpcVersion,
            id,
            method,
            @params = parameters,
        };

        await _rpcLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _transport.WriteAsync(req, ct).ConfigureAwait(false);

            while (true)
            {
                var line = await _transport.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    throw new IOException($"MCP Server「{_entry.Id}」已提前結束連線。{FormatStderrHint()}");
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                // 略過伺服端主動發出的通知（無 id）
                if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind == JsonValueKind.Null)
                    continue;
                if (idEl.ValueKind != JsonValueKind.Number || idEl.GetInt64() != id)
                    continue;

                if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
                {
                    var code = errEl.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
                    var msg = errEl.TryGetProperty("message", out var m) ? m.GetString() ?? "未知錯誤" : "未知錯誤";
                    throw new InvalidOperationException($"MCP Server 錯誤（{code}）：{msg}");
                }

                if (!root.TryGetProperty("result", out var resEl))
                    throw new InvalidDataException("MCP Server 回應缺少 result 欄位。");

                return resEl.Deserialize<T>(McpProtocol.JsonOptions)
                    ?? throw new InvalidDataException($"無法反序列化 MCP Server 回應（{method}）。");
            }
        }
        finally
        {
            _rpcLock.Release();
        }
    }

    string FormatStderrHint()
    {
        lock (_stderrLock)
        {
            return _stderrTail.Count == 0 ? "" : "（stderr：" + string.Join(" | ", _stderrTail.TakeLast(3)) + "）";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        if (_process is not null)
        {
            try
            {
                _process.StandardInput.Close();
            }
            catch
            {
                // 略過
            }

            try
            {
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    if (!_process.HasExited) _process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 略過
                }
            }
            finally
            {
                _process.Dispose();
            }
        }

        _rpcLock.Dispose();
    }
}
