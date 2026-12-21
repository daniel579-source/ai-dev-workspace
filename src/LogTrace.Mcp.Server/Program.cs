using System.Text;
using System.Text.Json;
using LogTrace.Engine.Cases;
using LogTrace.Mcp.Client;
using LogTrace.Mcp.Protocol;
using LogTrace.Mcp.Security;
using LogTrace.Mcp.Server;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);

var parsed = ParseArgs(args);
if (parsed.Error is not null)
{
    Console.Error.WriteLine($"參數錯誤：{parsed.Error}");
    PrintUsage(Console.Error);
    return 2;
}

if (parsed.ShowHelp)
{
    PrintUsage(Console.Error);
    return 0;
}

if (parsed.ClientCheckPath is not null)
{
    return await RunClientCheckAsync(parsed.ClientCheckPath).ConfigureAwait(false);
}

var options = parsed.Options;

if (parsed.SelfCheck)
{
    var tools = new LogTraceMcpTools(options).ListTools();
    var summary = new
    {
        server = McpServerHost.ServerName,
        version = McpServerHost.ServerVersion,
        protocolVersion = McpProtocol.LatestProtocolVersion,
        transport = "stdio",
        readOnly = true,
        piiMaskingEnforced = true,
        casesRoot = Path.GetFullPath(options.CasesRoot),
        plantsRoot = Path.GetFullPath(options.PlantsRoot),
        allowKnowledgeBase = options.AllowKnowledgeBase,
        allowIncidents = options.AllowIncidents,
        allowRawLines = options.AllowRawLines,
        maxResultsPerCall = options.EffectiveMaxResults,
        maxResponseChars = options.EffectiveMaxResponseChars,
        auditLogEnabled = !string.IsNullOrWhiteSpace(options.AuditLogPath),
        tools = tools.Select(t => t.Name).ToList(),
    };
    Console.Error.WriteLine(JsonSerializer.Serialize(summary, McpProtocol.PrettyJsonOptions));
    return 0;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var host = new McpServerHost(options, Console.Error);
await host.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), cts.Token).ConfigureAwait(false);
return 0;

static async Task<int> RunClientCheckAsync(string configPath)
{
    try
    {
        var config = McpClientConfig.Load(configPath);
        await using var manager = new McpClientManager(config);
        var statuses = new List<object>();

        foreach (var entry in config.Servers)
        {
            if (!entry.Enabled)
            {
                statuses.Add(new { id = entry.Id, enabled = false, status = "skipped (disabled)" });
                continue;
            }

            try
            {
                var client = await manager.GetOrConnectAsync(entry.Id).ConfigureAwait(false);
                await client.PingAsync().ConfigureAwait(false);
                var tools = await client.ListToolsAsync().ConfigureAwait(false);
                statuses.Add(new
                {
                    id = entry.Id,
                    enabled = true,
                    status = "ok",
                    serverName = client.ServerInfo?.ServerInfo.Name,
                    serverVersion = client.ServerInfo?.ServerInfo.Version,
                    protocolVersion = client.ServerInfo?.ProtocolVersion,
                    toolCount = tools.Count,
                    tools = tools.Select(t => new
                    {
                        t.Name,
                        readOnly = t.Annotations?.ReadOnlyHint == true && t.Annotations?.DestructiveHint != true,
                    }).ToList(),
                });
            }
            catch (Exception ex)
            {
                statuses.Add(new { id = entry.Id, enabled = true, status = "failed", error = ex.Message });
            }
        }

        Console.Error.WriteLine(JsonSerializer.Serialize(new
        {
            configPath = Path.GetFullPath(configPath),
            configExists = File.Exists(configPath),
            serverCount = config.Servers.Count,
            results = statuses,
        }, McpProtocol.PrettyJsonOptions));
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"MCP Client 設定檢查失敗：{ex.Message}");
        return 1;
    }
}

static (McpServerSecurityOptions Options, bool ShowHelp, bool SelfCheck, string? ClientCheckPath, string? Error) ParseArgs(string[] argv)
{
    string dataRoot = CaseLibrary.DataRoot;
    string? casesRoot = null;
    string? plantsRoot = null;
    bool allowKnowledge = false;
    bool allowIncidents = false;
    bool allowRawLines = true;
    int maxResults = McpServerSecurityOptions.DefaultMaxResults;
    int maxResponseChars = McpServerSecurityOptions.DefaultMaxResponseChars;
    string? auditLog = null;
    bool showHelp = false;
    bool selfCheck = false;
    string? clientCheckPath = null;

    for (int i = 0; i < argv.Length; i++)
    {
        string arg = argv[i];
        string? NextValue() => i + 1 < argv.Length ? argv[++i] : null;

        switch (arg)
        {
            case "-h":
            case "--help":
                showHelp = true;
                break;
            case "--self-check":
                selfCheck = true;
                break;
            case "--client-check":
                clientCheckPath = NextValue();
                if (string.IsNullOrWhiteSpace(clientCheckPath))
                    return (new(), false, false, null, "--client-check 需要設定檔路徑。");
                break;
            case "--data-root":
                dataRoot = NextValue() ?? "";
                if (string.IsNullOrWhiteSpace(dataRoot))
                    return (new(), false, false, null, "--data-root 需要資料夾路徑。");
                break;
            case "--cases-root":
                casesRoot = NextValue();
                if (string.IsNullOrWhiteSpace(casesRoot))
                    return (new(), false, false, null, "--cases-root 需要資料夾路徑。");
                break;
            case "--plants-root":
                plantsRoot = NextValue();
                if (string.IsNullOrWhiteSpace(plantsRoot))
                    return (new(), false, false, null, "--plants-root 需要資料夾路徑。");
                break;
            case "--allow-knowledge":
                allowKnowledge = true;
                break;
            case "--allow-incidents":
                allowIncidents = true;
                break;
            case "--no-raw-lines":
                allowRawLines = false;
                break;
            case "--max-results":
                if (!int.TryParse(NextValue(), out maxResults) || maxResults < 1)
                    return (new(), false, false, null, "--max-results 必須是正整數。");
                break;
            case "--max-response-chars":
                if (!int.TryParse(NextValue(), out maxResponseChars) || maxResponseChars < 2048)
                    return (new(), false, false, null, "--max-response-chars 必須是至少 2048 的整數。");
                break;
            case "--audit-log":
                auditLog = NextValue();
                if (string.IsNullOrWhiteSpace(auditLog))
                    return (new(), false, false, null, "--audit-log 需要檔案路徑。");
                break;
            default:
                return (new(), false, false, null, $"不認得的參數：{arg}");
        }
    }

    var options = new McpServerSecurityOptions
    {
        CasesRoot = casesRoot ?? Path.Combine(dataRoot, "Cases"),
        PlantsRoot = plantsRoot ?? Path.Combine(dataRoot, "Plants"),
        AllowKnowledgeBase = allowKnowledge,
        AllowIncidents = allowIncidents,
        AllowRawLines = allowRawLines,
        MaxResultsPerCall = maxResults,
        MaxResponseChars = maxResponseChars,
        AuditLogPath = auditLog,
    };

    return (options, showHelp, selfCheck, clientCheckPath, null);
}

static void PrintUsage(TextWriter w)
{
    w.WriteLine("""
        LogTrace.Mcp.Server — LogTrace 唯讀 MCP Server（stdio JSON-RPC 2.0，ADR-0033）

        用法：
          LogTrace.Mcp.Server [選項]

        資安預設值：
          - 100% 唯讀（SQLite ReadOnly，不修改案件或原始 LOG）
          - 強制個資遮罩（TextMasker，不提供解除遮罩）
          - 僅本機 stdio，不開放網路埠
          - 機密知識庫（*.kb.csv）與異常紀錄（*.incidents\）預設關閉

        選項：
          --data-root <資料夾>         案件與廠別根目錄（預設 D:\LogTrace）
          --cases-root <資料夾>        覆寫案件目錄（預設 <data-root>\Cases）
          --plants-root <資料夾>       覆寫廠別目錄（預設 <data-root>\Plants）
          --allow-knowledge            開放查詢廠別知識庫（*.kb.csv；請確認呼叫端已核准）
          --allow-incidents            開放查詢「已審核」異常紀錄（不含草稿／停用／已過時）
          --no-raw-lines               停用原始 LOG 行讀取
          --max-results <數量>         單次搜尋筆數上限（預設 50，最大 200）
          --max-response-chars <字元>  單次回應大小上限（預設 64000，最大 256000）
          --audit-log <檔案>           啟用本機 JSONL 稽核紀錄（不記錄 LOG 原文）
          --self-check                 於 stderr 輸出目前資安設定與工具清單後結束
          --client-check <設定檔>      驗證 mcp-servers.json 並測試已啟用的本機 stdio MCP 連線
          -h, --help                   顯示此說明
        """);
}
