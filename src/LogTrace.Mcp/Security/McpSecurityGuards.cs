using System.Text.Json;
using System.Text.Json.Nodes;
using LogTrace.Engine.Search;
using LogTrace.Engine.Storage;
using LogTrace.Mcp.Protocol;

namespace LogTrace.Mcp.Security;

/// <summary>路徑隔離與防目錄遍歷守門（避免路徑逃逸與符號連結繞過）。</summary>
public static class McpPathGuard
{
    /// <summary>檢查 candidate 是否嚴格位於 rootDir 內（自動處理結尾分隔字元與大小寫）。</summary>
    public static bool IsPathInside(string candidate, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(rootDir)) return false;
        var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var fullCandidate = Path.GetFullPath(candidate);
        return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>確認檔案或資料夾不是符號連結／Reparse Point，防止跳出授權根目錄。</summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>檢查案件或識別名稱不包含路徑分隔符與控制字元。</summary>
    public static void EnsureSafeName(string? name, string paramName)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException($"參數「{paramName}」不可空白。", paramName);
        if (name.Contains("..", StringComparison.Ordinal)
            || name.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
            throw new McpSecurityException($"參數「{paramName}」包含不允許的路徑字元。");
    }
}

/// <summary>
/// 強制個資遮罩守門（ADR-0009 第 1 點）：一律合併預設台灣手機規則、廠別設定規則與 MCP 額外規則，
/// 只能加強、永遠無法停用，且不提供解除遮罩介面。
/// </summary>
public sealed class McpMaskingGuard
{
    readonly TextMasker _masker;

    public McpMaskingGuard(IEnumerable<string>? plantPatterns = null, IEnumerable<string>? extraPatterns = null)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in TextMasker.DefaultPatterns.Concat(plantPatterns ?? []).Concat(extraPatterns ?? []))
        {
            if (string.IsNullOrWhiteSpace(p) || !seen.Add(p)) continue;
            if (TextMasker.Check(p) is null) merged.Add(p);
        }
        _masker = new TextMasker(merged);
    }

    public string Mask(string text) => string.IsNullOrEmpty(text) ? text : _masker.Mask(text);

    /// <summary>遞迴遮罩 JSON 物件中所有字串值（用於 MCP Client 送出參數前的防外洩保護）。</summary>
    public JsonNode? MaskJson(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
            return JsonValue.Create(Mask(s));
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr) copy.Add(MaskJson(item));
            return copy;
        }
        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var (k, val) in obj) copy[k] = MaskJson(val);
            return copy;
        }
        return node.DeepClone();
    }
}

/// <summary>
/// 本機 MCP 稽核紀錄器（JSONL）：僅記錄時間、作業系統帳號、方向（server／client）、動作、對象與非敏感摘要，
/// 絕不寫入原始 LOG 內容或個資。
/// </summary>
public sealed class McpAuditLogger(string? path)
{
    readonly string? _path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
    readonly Lock _lock = new();

    public void Record(string direction, string action, string target, string status, string detail = "")
    {
        if (_path is null) return;
        var entry = new
        {
            time = DateTimeOffset.Now,
            user = AuditEntry.CurrentUser,
            direction,
            action,
            target,
            status,
            detail,
        };
        var line = JsonSerializer.Serialize(entry, McpProtocol.JsonOptions) + "\n";
        lock (_lock)
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(_path, line);
        }
    }
}
