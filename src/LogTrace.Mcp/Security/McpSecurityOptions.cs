using System.Text.Json;
using System.Text.Json.Serialization;
using LogTrace.Engine.Cases;

namespace LogTrace.Mcp.Security;

/// <summary>違反 MCP 資安政策時丟出的例外。</summary>
public sealed class McpSecurityException(string message) : Exception(message);

/// <summary>
/// MCP Server 資安與配額設定（ADR-0009、ADR-0021、ADR-0031、ADR-0033）。
/// 原則：預設最小權限（唯讀、強制個資遮罩、機密知識庫與異常紀錄預設關閉）。
/// </summary>
public sealed record McpServerSecurityOptions
{
    public const int HardMaxResults = 200;
    public const int HardMaxContextNeighbors = 20;
    public const int HardMaxRawLines = 100;
    public const int DefaultMaxResults = 50;
    public const int DefaultMaxResponseChars = 64_000;

    /// <summary>案件資料夾根目錄（預設 D:\LogTrace\Cases）。</summary>
    public string CasesRoot { get; init; } = CaseLibrary.DefaultRoot;

    /// <summary>廠別設定與知識庫根目錄（預設 D:\LogTrace\Plants）。</summary>
    public string PlantsRoot { get; init; } = Path.Combine(CaseLibrary.DataRoot, "Plants");

    /// <summary>
    /// 是否開放查詢廠別知識庫（*.kb.csv）。預設為 false（ADR-0021：仕樣書衍生的機密對照表須經明確核准才開放）。
    /// </summary>
    public bool AllowKnowledgeBase { get; init; }

    /// <summary>
    /// 是否開放查詢異常紀錄（*.incidents\）。預設為 false；即使開啟也只回傳已審核的有效版本，絕不回傳草稿／停用／已過時（ADR-0014、ADR-0016）。
    /// </summary>
    public bool AllowIncidents { get; init; }

    /// <summary>
    /// 是否允許在事件上下文中附帶原始 LOG 行（一律經 TextMasker 遮罩且受行數上限限制）。預設為 true。
    /// </summary>
    public bool AllowRawLines { get; init; } = true;

    /// <summary>單次搜尋最多回傳筆數（上限 200）。</summary>
    public int MaxResultsPerCall { get; init; } = DefaultMaxResults;

    /// <summary>單次回應最大字元數（避免一次外流過多資料或撐爆 LLM context）。</summary>
    public int MaxResponseChars { get; init; } = DefaultMaxResponseChars;

    /// <summary>額外強制套用的個資遮罩正規表示式（會與系統預設手機遮罩及廠別規則聯集，只能加強、不能停用）。</summary>
    public IReadOnlyList<string> ExtraMaskPatterns { get; init; } = [];

    /// <summary>可選的本機 JSONL 稽核紀錄檔路徑；只記錄工具名稱、案件名稱、筆數與狀態，絕不記錄 LOG 原文。</summary>
    public string? AuditLogPath { get; init; }

    public int EffectiveMaxResults => Math.Clamp(MaxResultsPerCall, 1, HardMaxResults);
    public int EffectiveMaxResponseChars => Math.Clamp(MaxResponseChars, 2_048, 256_000);
}

/// <summary>
/// MCP Client 連線到單一核准的本機 stdio MCP Server 之設定項目（存於本機 mcp-servers.json，不進 repo）。
/// </summary>
public sealed record McpServerEntry
{
    public required string Id { get; init; }
    public string Description { get; init; } = "";

    /// <summary>傳輸方式：僅允許 "stdio"（本機離線行程通訊，ADR-0001／ADR-0009）。</summary>
    public string Transport { get; init; } = "stdio";

    /// <summary>核准的本機可執行檔路徑。</summary>
    public required string Command { get; init; }

    /// <summary>固定傳遞的命令列參數清單（以 ArgumentList 傳遞，不經 Shell 解譯，防止命令注入）。</summary>
    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>工作目錄（選填）。</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>是否啟用此伺服器（預設 false，需工程師明確啟用）。</summary>
    public bool Enabled { get; init; }

    /// <summary>允許呼叫的工具白名單；為空表示允許該 Server 宣告的唯讀工具。</summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];

    /// <summary>是否允許呼叫非唯讀工具（annotations.readOnlyHint != true）。預設為 false（強制唯讀）。</summary>
    public bool AllowNonReadOnlyTools { get; init; }

    /// <summary>是否允許呼叫 Shell 解譯器（cmd、powershell 等）。預設為 false。</summary>
    public bool AllowShellInterpreter { get; init; }

    /// <summary>是否對送出的文字參數套用個資遮罩（TextMasker）。預設為 true。</summary>
    public bool SanitizeOutboundArguments { get; init; } = true;

    /// <summary>單次工具呼叫逾時秒數（預設 30 秒，上限 300 秒）。</summary>
    public int TimeoutSeconds { get; init; } = 30;
}

/// <summary>MCP Client 的設定檔模型（mcp-servers.json）。</summary>
public sealed record McpClientConfig
{
    public const int CurrentFormatVersion = 1;
    public const string DefaultFileName = "mcp-servers.json";

    public int FormatVersion { get; init; } = CurrentFormatVersion;

    /// <summary>可選的本機稽核紀錄檔路徑。</summary>
    public string? AuditLogPath { get; init; }

    /// <summary>可選的額外送出參數遮罩規則。</summary>
    public IReadOnlyList<string> ExtraOutboundMaskPatterns { get; init; } = [];

    /// <summary>可選的核准可執行檔根目錄清單；若非空，所有 server 的 command 必須位於其中之一。</summary>
    public IReadOnlyList<string> AllowedExecutableRoots { get; init; } = [];

    public IReadOnlyList<McpServerEntry> Servers { get; init; } = [];

    static readonly HashSet<string> BlockedShellExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "cmd.exe", "powershell", "powershell.exe", "pwsh", "pwsh.exe",
        "bash", "bash.exe", "sh", "sh.exe", "wsl", "wsl.exe",
        "wscript", "wscript.exe", "cscript", "cscript.exe", "mshta", "mshta.exe",
    };

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    /// <summary>從本機路徑載入設定檔；檔案不存在時傳回空設定（優雅降級，ADR-0013 第 6 點）。</summary>
    public static McpClientConfig Load(string path)
    {
        if (!File.Exists(path)) return new McpClientConfig();
        var json = File.ReadAllText(path);
        return Parse(json);
    }

    public static McpClientConfig Parse(string json)
    {
        McpClientConfig config;
        try
        {
            config = JsonSerializer.Deserialize<McpClientConfig>(json, JsonOptions)
                ?? throw new FormatException("MCP 設定檔內容是空的。");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"MCP 設定檔 JSON 格式有誤：{ex.Message}", ex);
        }

        Validate(config);
        return config;
    }

    /// <summary>驗證設定是否符合離線與資安要求；不合規時丟出 <see cref="McpSecurityException"/> 或 <see cref="FormatException"/>。</summary>
    public static void Validate(McpClientConfig config)
    {
        if (config.FormatVersion < 1 || config.FormatVersion > CurrentFormatVersion)
            throw new FormatException($"不支援的 MCP 設定格式版本：{config.FormatVersion}（支援 1～{CurrentFormatVersion}）。");

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in config.Servers)
        {
            if (string.IsNullOrWhiteSpace(server.Id))
                throw new FormatException("MCP Server 項目缺少 id。");
            if (!seenIds.Add(server.Id.Trim()))
                throw new FormatException($"MCP Server id 重複：{server.Id}");

            // 僅允許本機 stdio，封鎖 http/https/sse/ws 等網路傳輸（ADR-0001、ADR-0009）
            if (!string.Equals(server.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
                throw new McpSecurityException($"MCP Server「{server.Id}」使用不允許的傳輸協定「{server.Transport}」；依離線資安原則僅允許本機 stdio。");

            if (string.IsNullOrWhiteSpace(server.Command))
                throw new FormatException($"MCP Server「{server.Id}」缺少 command。");

            if (server.Command.Contains("://", StringComparison.Ordinal))
                throw new McpSecurityException($"MCP Server「{server.Id}」的 command 不得為網址：{server.Command}");

            var fileName = Path.GetFileName(server.Command.Trim());
            if (!server.AllowShellInterpreter && BlockedShellExecutables.Contains(fileName))
                throw new McpSecurityException($"MCP Server「{server.Id}」預設禁止直接啟動 Shell 解譯器（{fileName}），請改指向具名可執行檔。");

            if (config.AllowedExecutableRoots.Count > 0)
            {
                if (!Path.IsPathFullyQualified(server.Command))
                    throw new McpSecurityException($"已設定 allowedExecutableRoots 時，MCP Server「{server.Id}」的 command 必須為完整絕對路徑。");
                if (!config.AllowedExecutableRoots.Any(root => McpPathGuard.IsPathInside(server.Command, root)))
                    throw new McpSecurityException($"MCP Server「{server.Id}」的可執行檔不在核准目錄清單內。");
            }

            if (server.TimeoutSeconds is < 1 or > 300)
                throw new FormatException($"MCP Server「{server.Id}」的 timeoutSeconds 必須介於 1～300 秒。");
        }
    }
}
