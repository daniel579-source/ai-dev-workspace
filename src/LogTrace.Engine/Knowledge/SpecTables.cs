using LogTrace.Engine.Parsing;
using LogTrace.Engine.Search;

namespace LogTrace.Engine.Knowledge;

/// <summary>
/// 對照表的一列（ADR-0021 第 4 點，候選格式）。File、Line 為來源檔名與行號。
/// Telegram、Field：代碼所屬的電文與欄位（2026-11-18 補充，選填）；有填時是電文欄位的值，不是警報代碼。
/// FlowName、Condition、Next：類別為「流程步驟」時的流程名稱、條件與下一步（2026-12-03 補充，#248）；Code 為步驟。
/// Send、Items：箭頭上發送給上位（EWM）的電文與資料項目；LogKeyword：LOG 中的寫法與電文名稱不同時由工程師填（2026-12-04 補充，#254）。
/// </summary>
public sealed record SpecEntry(
    string File, int Line, string Device, string Category, string Code, string Original, string Chinese,
    string Source, string Version, string Status, string Reviewer, string ReviewedAt, string Telegram = "", string Field = "",
    string FlowName = "", string Condition = "", string Next = "", string Send = "", string Items = "", string LogKeyword = "")
{
    /// <summary>「在 LOG 中搜尋」用的關鍵字：有填 LOG 關鍵字時用它，否則用發送電文；都沒有時為空字串（#254）。</summary>
    public string LogSearchTerm => LogKeyword.Length > 0 ? LogKeyword : Send;

    public bool IsReviewed => Status == SpecTables.Reviewed;

    /// <summary>有中文翻譯（原文為日文時由 Copilot 翻譯，顯示時標示「翻譯」）。</summary>
    public bool IsTranslated => Chinese.Length > 0;

    /// <summary>屬於某個電文或欄位的值（以警報代碼查表時不列出）。</summary>
    public bool IsFieldValue => Telegram.Length > 0 || Field.Length > 0;

    /// <summary>作業流程圖的一個步驟（類別「流程步驟」）：只用於關鍵字搜尋，不和事件比對（ADR-0021 第 10 點）。</summary>
    public bool IsFlowStep => SpecTables.IsFlowCategory(Category);
}

/// <summary>對照表中沒有使用的列（或整個檔案），或可以使用但需要注意的列（Warning）。</summary>
public sealed record SpecIssue(string File, int Line, string Reason, bool Warning = false);

/// <summary>
/// 電文／代碼對照表（ADR-0021）：機密規格書由已授權的 Copilot 整理、工程師審核後只放本機的知識庫資料夾。
/// 共用的放在 <c>shared\&lt;RM|STV|AGC&gt;\*.csv</c>（各廠共用），各廠補充放在 <c>plants\&lt;廠別&gt;\*.csv</c>。
/// 讀取時同時檢查（工程師只需回報統計），格式有誤的列不使用。只讀取，不存入案件、不記入稽核。
/// </summary>
public sealed class SpecTables
{
    public const string Shared = "shared", Plants = "plants";
    public const string Reviewed = "已審核", Pending = "待確認";

    /// <summary>作業流程圖的步驟（ADR-0021 第 10 點）。</summary>
    public const string FlowStep = "流程步驟";

    /// <summary>第二次轉寫的子資料夾（各廠補充的資料夾底下，檔名與第一次相同）：只用來比較，不用於查詢。</summary>
    public const string Compare = "比對";
    public static IReadOnlyList<string> Devices { get; } = ["RM", "STV", "AGC"];

    /// <summary>
    /// 各廠補充的設備種類（#261）：各廠專屬規格書可能描述 RM／STV／AGC 以外的設備或系統，名稱只能用英數字與「-」「_」（存成大寫）。
    /// 這些列只供面板搜尋，不依警報代碼查表（事件目前只對應得到 RM 與 STV）。
    /// </summary>
    static bool IsPlantDeviceName(string device) => device.Length > 0 && device.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    const string DeviceHeader = "設備種類", CategoryHeader = "類別", CodeHeader = "代碼或名稱", OriginalHeader = "意義（原文）",
        ChineseHeader = "意義（中文）", SourceHeader = "出處", VersionHeader = "規格書版本", StatusHeader = "狀態",
        ReviewerHeader = "審核者", ReviewedAtHeader = "審核日期", TelegramHeader = "電文", FieldHeader = "欄位",
        FlowNameHeader = "流程名稱", ConditionHeader = "條件", NextHeader = "下一步",
        SendHeader = "發送電文", ItemsHeader = "資料項目", LogKeywordHeader = "LOG關鍵字"; // 標題不計空白（「LOG 關鍵字」）

    readonly List<(SpecEntry Entry, string Code, string Text)> _normalized;

    SpecTables(List<SpecEntry> entries, List<SpecIssue> issues, List<string> files, CompareCounts? compared = null)
    {
        Entries = entries;
        Issues = issues;
        Files = files;
        Compared = compared;
        _normalized = entries.Select(e => (e, Key(e.Code),
            TextNormalizer.Normalize(string.Join("\n", e.Device, e.Category, e.Telegram, e.Field, e.FlowName, e.Code, e.Condition, e.Next, e.Send, e.Items, e.LogKeyword,
                e.Original, e.Chinese, e.Source)))).ToList();
    }

    public static SpecTables Empty { get; } = new([], [], []);

    /// <summary>兩次轉寫的比較結果（步驟數）；沒有第二次轉寫的檔案時為 null。</summary>
    public CompareCounts? Compared { get; }

    /// <summary>兩次轉寫比較的步驟數：一致、不一致（條件、下一步、發送電文或資料項目不同）、只在其中一次中。已審核的步驟不比較。</summary>
    public sealed record CompareCounts(int Same, int Different, int OnlyOnce);

    public static bool IsFlowCategory(string category) => TextNormalizer.Normalize(category.Trim()) == FlowStep;

    /// <summary>可以使用的列，依檔案與行的順序。</summary>
    public IReadOnlyList<SpecEntry> Entries { get; }

    /// <summary>沒有使用的列與原因，以及可以使用但需要注意的列（Warning）。</summary>
    public IReadOnlyList<SpecIssue> Issues { get; }

    /// <summary>讀到的檔案（相對於知識庫資料夾）。</summary>
    public IReadOnlyList<string> Files { get; }

    /// <summary>
    /// 統計（給工程師回報用，不含內容）：例如「對照表 3 個檔、120 筆（已審核 100、待確認 20；翻譯 40）；2 列有誤沒有使用；1 處需要注意」。
    /// </summary>
    public string Summary =>
        Files.Count == 0 ? "沒有對照表"
        : $"對照表 {Files.Count} 個檔、{Entries.Count:N0} 筆（已審核 {Entries.Count(e => e.IsReviewed):N0}、待確認 {Entries.Count(e => !e.IsReviewed):N0}；"
          + $"翻譯 {Entries.Count(e => e.IsTranslated):N0}）"
          + FlowSummary
          + (Issues.Count(i => !i.Warning) is > 0 and var bad ? $"；{bad:N0} 列有誤，沒有使用" : "")
          + (Issues.Count(i => i.Warning) is > 0 and var warn ? $"；{warn:N0} 處需要注意" : "");

    /// <summary>流程的統計：「流程 N 個、步驟 M 列；兩次轉寫：一致 a、不一致 b、只在一次中 c」；沒有流程步驟時為空字串。</summary>
    string FlowSummary
    {
        get
        {
            var steps = Entries.Where(e => e.IsFlowStep).ToList();
            if (steps.Count == 0) return "";
            int flows = steps.Select(e => Key(e.FlowName)).Distinct().Count();
            return $"；流程 {flows:N0} 個、步驟 {steps.Count:N0} 列；"
                + (Compared is { } c ? $"兩次轉寫：一致 {c.Same:N0}、不一致 {c.Different:N0}、只在一次中 {c.OnlyOnce:N0}" : "沒有第二次轉寫");
        }
    }

    static string Key(string code) => TextNormalizer.Normalize(code.Trim());

    /// <summary>比較兩次轉寫用：正規化並去掉所有空白。</summary>
    static string CompareKey(string text) => string.Concat(TextNormalizer.Normalize(text).Where(ch => !char.IsWhiteSpace(ch)));

    /// <summary>
    /// 以事件的警報代碼查表：代碼完全比對（不分大小寫、全形與半形相同）。devices 為事件對應到的設備種類；null 或空表示不限（對應不到元素時）。
    /// 有填電文或欄位的列是欄位值，不列出（ADR-0021 第 4 點 2026-11-18 補充；解析規則確定後改依電文＋欄位＋值查表）。
    /// </summary>
    public IReadOnlyList<SpecEntry> Lookup(string code, IReadOnlyCollection<string>? devices = null)
    {
        var key = Key(code);
        if (key.Length == 0) return [];
        return _normalized.Where(n => n.Code == key && !n.Entry.IsFieldValue && !n.Entry.IsFlowStep && Devices.Contains(n.Entry.Device)
                && (devices is not { Count: > 0 } || devices.Contains(n.Entry.Device)))
            .Select(n => n.Entry).ToList();
    }

    /// <summary>以空白分隔的關鍵字搜尋：部分比對、每個關鍵字都要包含；沒有關鍵字時傳回全部。</summary>
    public IReadOnlyList<SpecEntry> Search(string keywords)
    {
        var terms = keywords.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(TextNormalizer.Normalize).ToList();
        return _normalized.Where(n => terms.All(t => n.Text.Contains(t, StringComparison.Ordinal))).Select(n => n.Entry).ToList();
    }

    /// <summary>同一流程中，下一步是這一步的步驟（前一步）；依檔案與行的順序。</summary>
    public IReadOnlyList<SpecEntry> Previous(SpecEntry step)
    {
        if (!step.IsFlowStep) return [];
        string flow = Key(step.FlowName), code = Key(step.Code);
        return Entries.Where(e => e.IsFlowStep && Key(e.FlowName) == flow && e.Next.Length > 0 && Key(e.Next) == code).ToList();
    }

    /// <summary>
    /// 讀取知識庫資料夾中的對照表：<c>shared\&lt;設備種類&gt;\*.csv</c> 與 <c>plants\&lt;plant&gt;\*.csv</c>；
    /// <c>plants\&lt;plant&gt;\比對\*.csv</c> 是第二次轉寫，只用來和同名的檔案比較（ADR-0021 第 10 點）。
    /// 資料夾不存在時傳回空的對照表。
    /// </summary>
    public static SpecTables Load(string knowledgeRoot, string? plant)
    {
        var files = new List<(string Name, byte[] Bytes, string? FolderDevice)>();
        var seconds = new List<(string Name, byte[] Bytes, string First)>();
        foreach (var device in Devices)
        {
            var dir = Path.Combine(knowledgeRoot, Shared, device);
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.csv").Order(StringComparer.OrdinalIgnoreCase))
                    files.Add((Path.GetRelativePath(knowledgeRoot, f), File.ReadAllBytes(f), device));
        }
        if (!string.IsNullOrWhiteSpace(plant))
        {
            var dir = Path.Combine(knowledgeRoot, Plants, plant);
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.csv").Order(StringComparer.OrdinalIgnoreCase))
                    files.Add((Path.GetRelativePath(knowledgeRoot, f), File.ReadAllBytes(f), null));
            var second = Path.Combine(dir, Compare);
            if (Directory.Exists(second))
                foreach (var f in Directory.EnumerateFiles(second, "*.csv").Order(StringComparer.OrdinalIgnoreCase))
                    seconds.Add((Path.GetRelativePath(knowledgeRoot, f), File.ReadAllBytes(f), Path.GetRelativePath(knowledgeRoot, Path.Combine(dir, Path.GetFileName(f)))));
        }
        return Parse(files, seconds);
    }

    /// <summary>
    /// 解析多個對照表檔。folderDevice：共用資料夾的設備種類（該檔的「設備種類」可以空白，填了要相同）；
    /// 各廠補充為 null（必須填，可以是 RM／STV／AGC 以外的英數名稱，#261）。
    /// 編碼同知識庫：UTF-8（可有 BOM），不是有效的 UTF-8 時改用 Big5。
    /// </summary>
    public static SpecTables Parse(IEnumerable<(string Name, byte[] Bytes, string? FolderDevice)> files) => Parse(files, []);

    /// <summary>
    /// 解析對照表檔，並和第二次轉寫比較（ADR-0021 第 10 點）。seconds：第二次轉寫的檔案與它對應的第一次的檔名。
    /// 第二次轉寫有誤的列、和第一次不一致的步驟都列為需要注意，不影響查詢。
    /// </summary>
    public static SpecTables Parse(IEnumerable<(string Name, byte[] Bytes, string? FolderDevice)> files, IEnumerable<(string Name, byte[] Bytes, string First)> seconds)
    {
        var (entries, issues, names) = ParseFiles(files);
        var secondList = seconds.ToList();
        if (secondList.Count == 0) return new(entries, issues, names);
        var (secondEntries, secondIssues, _) = ParseFiles(secondList.Select(f => (f.Name, f.Bytes, (string?)null)));
        foreach (var i in secondIssues)
            issues.Add(i with { Reason = $"第二次轉寫：{i.Reason}（不影響查詢）", Warning = true });
        var counts = CompareTranscriptions(entries, secondEntries, secondList, names, issues);
        return new(entries, issues, names, counts);
    }

    /// <summary>
    /// 依「流程名稱＋步驟」比較兩次轉寫的條件、下一步、發送電文與資料項目（同一步驟有分支時比較整組），每個步驟一筆結果。
    /// 第一次的步驟全部已審核時不比較。
    /// </summary>
    static CompareCounts CompareTranscriptions(List<SpecEntry> first, List<SpecEntry> second,
        List<(string Name, byte[] Bytes, string First)> seconds, List<string> firstFiles, List<SpecIssue> issues)
    {
        int same = 0, different = 0, onlyOnce = 0;
        foreach (var (name, _, firstName) in seconds)
        {
            if (!firstFiles.Contains(firstName, StringComparer.OrdinalIgnoreCase))
            {
                issues.Add(new(name, 1, $"第二次轉寫沒有對應的檔案（{firstName}），沒有比較", Warning: true));
                continue;
            }
            static ILookup<(string, string), SpecEntry> Steps(IEnumerable<SpecEntry> rows) =>
                rows.Where(e => e.IsFlowStep).ToLookup(e => (CompareKey(e.FlowName), CompareKey(e.Code)));
            var a = Steps(first.Where(e => string.Equals(e.File, firstName, StringComparison.OrdinalIgnoreCase)));
            var b = Steps(second.Where(e => e.File == name));
            static string Label(SpecEntry e) => $"流程「{e.FlowName}」步驟「{e.Code}」";
            // 一個箭頭：條件、下一步、發送電文、資料項目（LOG 關鍵字由工程師填，不比較）
            static (string, string, string, string) Arrow(SpecEntry e) => (CompareKey(e.Condition), CompareKey(e.Next), CompareKey(e.Send), CompareKey(e.Items));
            foreach (var group in a)
            {
                if (group.All(e => e.IsReviewed)) continue;
                var first0 = group.First();
                var other = b[group.Key].ToList();
                if (other.Count == 0)
                {
                    onlyOnce++;
                    issues.Add(new(first0.File, first0.Line, $"兩次轉寫：{Label(first0)}只在第一次中", Warning: true));
                    continue;
                }
                var x = group.Select(Arrow).ToHashSet();
                var y = other.Select(Arrow).ToHashSet();
                if (x.SetEquals(y)) same++;
                else
                {
                    different++;
                    issues.Add(new(first0.File, first0.Line, $"兩次轉寫：{Label(first0)}的條件、下一步或發送資料不一致（第二次在 {name} 第 {other[0].Line} 行）", Warning: true));
                }
            }
            foreach (var group in b)
            {
                if (a[group.Key].Any()) continue;
                onlyOnce++;
                var e = group.First();
                issues.Add(new(e.File, e.Line, $"兩次轉寫：{Label(e)}只在第二次中", Warning: true));
            }
        }
        return new(same, different, onlyOnce);
    }

    static (List<SpecEntry> Entries, List<SpecIssue> Issues, List<string> Names) ParseFiles(IEnumerable<(string Name, byte[] Bytes, string? FolderDevice)> files)
    {
        var entries = new List<SpecEntry>();
        var issues = new List<SpecIssue>();
        var names = new List<string>();
        var seen = new Dictionary<(string, string, string, string, string), SpecEntry>();
        foreach (var (name, bytes, folderDevice) in files)
        {
            names.Add(name);
            var (records, unclosedAt) = KnowledgeBase.ReadRecords(KnowledgeBase.Decode(bytes));
            if (records.Count == 0)
            {
                issues.Add(new(name, 1, "沒有標題列"));
                continue;
            }
            var header = records[0].Fields.Select(HeaderName).ToList();
            int Column(string h) => header.IndexOf(h);
            var missing = new[] { CodeHeader, OriginalHeader, SourceHeader, StatusHeader }
                .Concat(folderDevice is null ? [DeviceHeader] : []).Where(h => Column(h) < 0).ToList();
            if (missing.Count > 0)
            {
                issues.Add(new(name, records[0].Line, $"標題列缺少「{string.Join("」「", missing)}」欄"));
                continue;
            }
            int device = Column(DeviceHeader), category = Column(CategoryHeader), code = Column(CodeHeader), original = Column(OriginalHeader),
                chinese = Column(ChineseHeader), source = Column(SourceHeader), version = Column(VersionHeader), status = Column(StatusHeader),
                reviewer = Column(ReviewerHeader), reviewedAt = Column(ReviewedAtHeader), telegram = Column(TelegramHeader), field = Column(FieldHeader),
                flowName = Column(FlowNameHeader), condition = Column(ConditionHeader), next = Column(NextHeader),
                send = Column(SendHeader), items = Column(ItemsHeader), logKeyword = Column(LogKeywordHeader);
            foreach (var (line, fields) in records.Skip(1))
            {
                if (fields.All(string.IsNullOrWhiteSpace)) continue;
                string Get(int i) => i >= 0 && i < fields.Count ? fields[i].Trim() : "";
                var dev = Get(device).ToUpperInvariant();
                if (dev.Length == 0 && folderDevice is not null) dev = folderDevice;
                var e = new SpecEntry(name, line, dev, Get(category), Get(code), Get(original), Get(chinese), Get(source), Get(version),
                    Get(status), Get(reviewer), Get(reviewedAt), Get(telegram), Get(field), Get(flowName), Get(condition), Get(next),
                    Get(send), Get(items), Get(logKeyword));
                string? problem =
                    e.Code.Length == 0 ? "沒有填代碼或名稱"
                    : e.Original.Length == 0 ? "沒有填意義（原文）"
                    : e.Source.Length == 0 ? "沒有填出處"
                    : folderDevice is not null && !Devices.Contains(e.Device) ? $"設備種類「{e.Device}」不是 RM、STV 或 AGC"
                    : folderDevice is not null && e.Device != folderDevice ? $"設備種類「{e.Device}」和資料夾「{folderDevice}」不同"
                    : folderDevice is null && e.Device.Length == 0 ? "沒有填設備種類"
                    : folderDevice is null && !IsPlantDeviceName(e.Device) ? $"設備種類「{e.Device}」只能用英數字（與「-」「_」）"
                    : e.Status is not (Reviewed or Pending) ? $"狀態「{e.Status}」必須是「{Reviewed}」或「{Pending}」"
                    : e.IsFlowStep && e.FlowName.Length == 0 ? $"{FlowStep}沒有填流程名稱"
                    : null;
                if (problem is not null)
                {
                    issues.Add(new(name, line, problem));
                    continue;
                }
                // 重複判斷：設備＋類別＋電文＋欄位＋代碼（不同電文的同一代碼不是重複）；
                // 流程步驟為設備＋類別＋流程名稱＋步驟＋條件與下一步（同一步驟的不同分支不是重複）
                var key = e.IsFlowStep
                    ? (e.Device, FlowStep, Key(e.FlowName), Key(e.Code), Key(e.Condition) + "\u0001" + Key(e.Next))
                    : (e.Device, TextNormalizer.Normalize(e.Category), Key(e.Telegram), Key(e.Field), Key(e.Code));
                if (seen.TryGetValue(key, out var first))
                {
                    if (TextNormalizer.Normalize(first.Original) == TextNormalizer.Normalize(e.Original))
                    {
                        issues.Add(new(name, line, $"和 {first.File} 第 {first.Line} 行重複，沒有使用"));
                        continue;
                    }
                    issues.Add(new(name, line, e.IsFlowStep
                        ? $"和 {first.File} 第 {first.Line} 行同一步驟但意義不同（兩列都會顯示，請確認）"
                        : $"和 {first.File} 第 {first.Line} 行同一代碼但意義不同（兩列都會顯示，請確認）", Warning: true));
                }
                else seen[key] = e;
                if (e.Version.Length == 0) issues.Add(new(name, line, "沒有填規格書版本", Warning: true));
                entries.Add(e);
            }
            if (unclosedAt is { } at) issues.Add(new(name, at, "雙引號沒有結束"));
        }
        return (entries, issues, names);
    }

    /// <summary>標題的寫法：不計空白，半形括號視為全形（「意義(原文)」＝「意義（原文）」、「LOG 關鍵字」＝「LOG關鍵字」）。</summary>
    static string HeaderName(string h) => string.Concat(h.Where(c => !char.IsWhiteSpace(c))).Replace('(', '（').Replace(')', '）');
}
