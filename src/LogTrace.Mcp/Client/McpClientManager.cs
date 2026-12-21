using LogTrace.Mcp.Security;

namespace LogTrace.Mcp.Client;

/// <summary>單一設定好的 MCP Server 狀態摘要。</summary>
public sealed record McpServerStatus(string Id, string Description, bool Enabled, bool Connected, string? Message = null);

/// <summary>
/// MCP Client 管理器（ADR-0033）：
/// 依本機 <c>mcp-servers.json</c> 管理核准的本機 stdio MCP Server 連線。
/// 找不到設定檔或沒有啟用任何伺服器時優雅降級（不報錯、不影響 LogTrace 主功能，ADR-0013 第 6 點）。
/// </summary>
public sealed class McpClientManager : IAsyncDisposable
{
    readonly McpClientConfig _config;
    readonly Dictionary<string, McpStdioClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim _lock = new(1, 1);

    public McpClientManager(McpClientConfig config)
    {
        McpClientConfig.Validate(config);
        _config = config;
    }

    /// <summary>從本機設定檔建立管理器；設定檔不存在時以空設定啟動（降級模式）。</summary>
    public static McpClientManager FromFile(string configPath) => new(McpClientConfig.Load(configPath));

    /// <summary>是否已設定至少一個啟用中的 MCP Server。</summary>
    public bool HasEnabledServers => _config.Servers.Any(s => s.Enabled);

    public IReadOnlyList<McpServerStatus> GetStatuses() =>
        _config.Servers.Select(s => new McpServerStatus(
            s.Id,
            s.Description,
            s.Enabled,
            _clients.ContainsKey(s.Id),
            s.Enabled ? (_clients.ContainsKey(s.Id) ? "已連線" : "未連線") : "已停用")).ToList();

    /// <summary>取得或建立指定核准伺服器的連線；伺服器未設定或未啟用時丟出 <see cref="McpSecurityException"/>。</summary>
    public async Task<McpStdioClient> GetOrConnectAsync(string serverId, CancellationToken ct = default)
    {
        var entry = _config.Servers.FirstOrDefault(s => string.Equals(s.Id, serverId, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpSecurityException($"MCP Server「{serverId}」不在本機核准設定檔（mcp-servers.json）中。");

        if (!entry.Enabled)
            throw new McpSecurityException($"MCP Server「{serverId}」目前為停用狀態（enabled=false）。");

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_clients.TryGetValue(entry.Id, out var existing))
                return existing;

            var client = await McpStdioClient.ConnectAsync(
                entry,
                _config.ExtraOutboundMaskPatterns,
                _config.AuditLogPath,
                ct: ct).ConfigureAwait(false);
            _clients[entry.Id] = client;
            return client;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var client in _clients.Values)
                await client.DisposeAsync().ConfigureAwait(false);
            _clients.Clear();
        }
        finally
        {
            _lock.Release();
            _lock.Dispose();
        }
    }
}
