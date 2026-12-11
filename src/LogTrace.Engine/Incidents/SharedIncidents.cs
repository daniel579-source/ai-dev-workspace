using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LogTrace.Engine.Knowledge;
using LogTrace.Engine.Plants;
using LogTrace.Engine.Search;

namespace LogTrace.Engine.Incidents;

/// <summary>
/// 一個廠的資料（多廠共用用）：設定檔名（不含 .json，識別用）、廠別名稱、異常紀錄、Layout 元素（設備編號、別名、種類）。
/// </summary>
public sealed record PlantIncidents(string PlantKey, string PlantName, IReadOnlyList<IncidentRecord> Records, IReadOnlyList<LayoutElement> Elements);

/// <summary>可以成為候選的一筆紀錄：所屬的廠、紀錄、目前有效的一版、推得的設備種類（推不出時為 null）。</summary>
public sealed record SharedCandidateItem(string PlantKey, string PlantName, IncidentRecord Record, IncidentVersion Version, string? DeviceType);

/// <summary>
/// 一個候選組（ADR-0023 第 3 點補充 3）：同一設備種類，且彼此以相同警報代碼或現象相似度達門檻相連，至少 2 個廠。
/// </summary>
public sealed record SharedCandidateGroup(string DeviceType, IReadOnlyList<SharedCandidateItem> Items, IReadOnlyList<string> CommonAlarmCodes, float? BestSimilarity)
{
    public int PlantCount => Items.Select(i => i.PlantKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
}

/// <summary>共用條目對應的一筆來源紀錄：廠（設定檔名）、紀錄編號、當時有效的版本。</summary>
public sealed record SharedSourceRef(string PlantKey, string IncidentId, int Rev);

/// <summary>
/// 共用條目的來源對照（ADR-0023 第 3 點）：只放在有權限的工程師電腦（Knowledge 以外的 shared-sources\），不隨共用層發佈。
/// </summary>
public sealed record SharedSourceMap
{
    public const int CurrentFormatVersion = 1;
    public int FormatVersion { get; init; } = CurrentFormatVersion;
    public required string Id { get; init; }
    public required string DeviceType { get; init; }
    public IReadOnlyList<SharedSourceRef> Sources { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; }
    public string CreatedBy { get; init; } = "";
}

/// <summary>
/// 多廠共用（ADR-0023 第 3 點，2026-12-11 補充，#169）：找候選、建立去除廠別資訊的共用條目、掃描自由文字、存放與來源對照。
/// <list type="bullet">
/// <item>候選只用目前有效的已審核版本（補充 2）。</item>
/// <item>設備種類依設備編號與該廠 Layout 推得：RM 元素為 RM、搬送機為 STV；推不出時由工程師選（補充 4）。</item>
/// <item>刪除廠名、設備編號、案件、相關事件、處理人、發生時間（補充 5）。</item>
/// <item>掃描以完整詞比對（前後不是英數字），2 個字以上才比對（補充 7）。</item>
/// </list>
/// </summary>
public static class SharedIncidents
{
    /// <summary>共用層的資料夾名稱（ADR-0021 第 3 點）、共用條目的子資料夾、來源對照的資料夾。</summary>
    public const string SharedFolder = "shared", IncidentsFolder = "incidents", SourcesFolder = "shared-sources";

    /// <summary>
    /// 現象相似度門檻的預設值（補充 8，可以調整）。相似度分組預設不使用、工程師勾選後才加入（使用者 2026-12-11 決定）；
    /// 虛構多廠情境集的量測見 validation/results/shared-threshold-169-dev-pc.md。
    /// </summary>
    public const double DefaultThreshold = 0.80;

    /// <summary>掃描廠別資訊時，名稱、編號、別名最少的字數（補充 7）。</summary>
    public const int MinScanLength = 2;

    /// <summary>可以選的設備種類（共用層依設備種類分資料夾，ADR-0021 第 3 點）。</summary>
    public static IReadOnlyList<string> DeviceTypes { get; } = ["RM", "STV", "AGC"];

    /// <summary>共用條目的資料夾：<c>Knowledge\shared\&lt;設備種類&gt;\incidents\</c>。</summary>
    public static string IncidentFolder(string knowledgeRoot, string deviceType) =>
        Path.Combine(knowledgeRoot, SharedFolder, deviceType, IncidentsFolder);

    /// <summary>來源對照的檔案：<c>&lt;資料根目錄&gt;\shared-sources\&lt;設備種類&gt;\&lt;編號&gt;.json</c>（Plants 資料夾旁邊，不在 Knowledge 內）。</summary>
    public static string SourceMapPath(string sourcesRoot, string deviceType, string id) =>
        Path.Combine(sourcesRoot, deviceType, id + ".json");

    /// <summary>時間編號：SI-年月日-時分秒-4 碼亂數（和廠別紀錄的 IR- 區分）。</summary>
    public static string NewId(DateTimeOffset now) => $"SI-{now:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}";

    // ---------- 候選 ----------

    /// <summary>
    /// 依紀錄的設備編號與該廠 Layout 推得設備種類：編號或別名完全比對（不分大小寫）；RM 元素為 RM、搬送機為 STV。
    /// 對到的種類只有一種時傳回它；沒有對到或對到多種時傳回 null（由工程師選）。
    /// </summary>
    public static string? DeviceTypeOf(IncidentContent content, IReadOnlyList<LayoutElement> elements)
    {
        var types = content.Devices
            .Select(d => elements.FirstOrDefault(e => Same(e.Id, d) || (e.Aliases ?? []).Any(a => Same(a, d))))
            .Select(e => e?.Type switch { LayoutElementType.Rm => "RM", LayoutElementType.Vehicle => "STV", _ => null })
            .OfType<string>().Distinct().ToList();
        return types.Count == 1 ? types[0] : null;
    }

    static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>可以成為候選的紀錄：目前有效的已審核版本（已審核、修訂中的上一版）；草稿、停用、已過時不列。</summary>
    public static IReadOnlyList<SharedCandidateItem> Eligible(IEnumerable<PlantIncidents> plants) =>
        plants.SelectMany(p => p.Records
                .Where(r => r.Source != IncidentSource.Shared)
                .Select(r => (r, v: IncidentWorkflow.Effective(r)))
                .Where(x => x.v is not null)
                .Select(x => new SharedCandidateItem(p.PlantKey, p.PlantName, x.r, x.v!, DeviceTypeOf(x.v!.Content, p.Elements))))
            .ToList();

    /// <summary>警報代碼的比較用文字（不分大小寫、全形與半形相同，和對照表查詢一致）。</summary>
    static string CodeKey(string code) => TextNormalizer.Normalize(code.Trim());

    /// <summary>
    /// 找候選組：設備種類相同的紀錄中，不同廠的兩筆有相同警報代碼，或現象相似度（vectors 的內積）≥ threshold 時相連；
    /// 相連的紀錄成為一組，組內至少 2 個廠才列出。推不出設備種類的紀錄不自動分組（可以手動組成）。
    /// vectors 為 null（向量搜尋不能用）時只依警報代碼。依涵蓋廠數、筆數由多到少排序。
    /// </summary>
    public static IReadOnlyList<SharedCandidateGroup> FindGroups(IReadOnlyList<SharedCandidateItem> items, IReadOnlyList<float[]>? vectors, double threshold)
    {
        if (vectors is not null && vectors.Count != items.Count) throw new ArgumentException("向量數與紀錄數不同", nameof(vectors));
        var groups = new List<SharedCandidateGroup>();
        foreach (var byType in items.Select((item, index) => (item, index)).Where(x => x.item.DeviceType is not null).GroupBy(x => x.item.DeviceType!))
        {
            var members = byType.ToList();
            var parent = Enumerable.Range(0, members.Count).ToArray();
            int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
            var best = new Dictionary<(int, int), float>();
            for (int a = 0; a < members.Count; a++)
                for (int b = a + 1; b < members.Count; b++)
                {
                    var (x, y) = (members[a], members[b]);
                    if (string.Equals(x.item.PlantKey, y.item.PlantKey, StringComparison.OrdinalIgnoreCase)) continue;
                    var codes = x.item.Version.Content.AlarmCodes.Select(CodeKey).Intersect(y.item.Version.Content.AlarmCodes.Select(CodeKey)).Any();
                    var sim = vectors is null ? (float?)null : Vectors.Dot(vectors[x.index], vectors[y.index]);
                    if (codes || sim >= threshold)
                    {
                        parent[Find(a)] = Find(b);
                        if (sim is { } s) best[(a, b)] = s;
                    }
                }
            foreach (var component in Enumerable.Range(0, members.Count).GroupBy(Find))
            {
                var idx = component.ToList();
                var group = idx.Select(i => members[i].item).ToList();
                if (group.Select(i => i.PlantKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2) continue;
                var bestSim = best.Where(kv => idx.Contains(kv.Key.Item1) && idx.Contains(kv.Key.Item2)).Select(kv => (float?)kv.Value).Max();
                groups.Add(new(byType.Key, group, CommonCodes(group), bestSim));
            }
        }
        return groups.OrderByDescending(g => g.PlantCount).ThenByDescending(g => g.Items.Count)
            .ThenBy(g => g.DeviceType, StringComparer.Ordinal).ThenBy(g => g.Items[0].Record.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>組內至少 2 個廠出現的警報代碼（保留第一次出現的寫法）。</summary>
    static IReadOnlyList<string> CommonCodes(IReadOnlyList<SharedCandidateItem> items) =>
        items.SelectMany(i => i.Version.Content.AlarmCodes.Select(c => (Code: c.Trim(), i.PlantKey)))
            .GroupBy(x => CodeKey(x.Code))
            .Where(g => g.Select(x => x.PlantKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2)
            .Select(g => g.First().Code).ToList();

    /// <summary>手動組成一組（ADR-0023：工程師自己發現後提出）：至少 2 個廠，否則拋出例外；設備種類由工程師選。</summary>
    public static SharedCandidateGroup ManualGroup(IReadOnlyList<SharedCandidateItem> items, string deviceType)
    {
        if (!DeviceTypes.Contains(deviceType)) throw new ArgumentException($"設備種類必須是 {string.Join("、", DeviceTypes)}", nameof(deviceType));
        if (items.Select(i => i.PlantKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2)
            throw new InvalidOperationException("共用條目至少要有 2 個廠的紀錄");
        return new(deviceType, items, CommonCodes(items), null);
    }

    // ---------- 建立共用條目 ----------

    /// <summary>
    /// 去除廠別資訊（補充 5）：清掉廠名、案件、相關事件、設備編號、處理人、發生時間；其他欄位保留，再由掃描與工程師確認自由文字。
    /// </summary>
    public static IncidentContent Strip(IncidentContent c) => c with
    {
        Plant = "",
        CaseName = "",
        Events = [],
        Devices = [],
        Handler = "",
        OccurredFrom = "",
        OccurredTo = "",
    };

    /// <summary>
    /// 建立共用條目的草稿：以 base（組內選一筆）的有效版本為底、去除廠別資訊，警報代碼改為組內所有紀錄的聯集；
    /// 涵蓋廠數為組內的廠數。同時傳回來源對照（每筆的廠、編號、當時的版本）。
    /// </summary>
    public static (IncidentRecord Record, SharedSourceMap Sources) Create(SharedCandidateGroup group, SharedCandidateItem baseItem, string deviceType,
        string author, DateTimeOffset now, string? id = null)
    {
        if (!group.Items.Contains(baseItem)) throw new ArgumentException("作為底稿的紀錄不在這一組", nameof(baseItem));
        if (!DeviceTypes.Contains(deviceType)) throw new ArgumentException($"請選設備種類（{string.Join("、", DeviceTypes)}）", nameof(deviceType));
        if (group.PlantCount < 2) throw new InvalidOperationException("共用條目至少要有 2 個廠的紀錄");
        var codes = group.Items.SelectMany(i => i.Version.Content.AlarmCodes.Select(c => c.Trim()))
            .Where(c => c.Length > 0).GroupBy(CodeKey).Select(g => g.First()).ToList();
        var content = Strip(baseItem.Version.Content) with { AlarmCodes = codes };
        var record = IncidentWorkflow.Create(IncidentSource.Shared, content, author, now, id ?? NewId(now)) with { PlantCount = group.PlantCount };
        var map = new SharedSourceMap
        {
            Id = record.Id,
            DeviceType = deviceType,
            Sources = group.Items.Select(i => new SharedSourceRef(i.PlantKey, i.Record.Id, i.Version.Rev)).ToList(),
            CreatedAt = now,
            CreatedBy = author.Trim(),
        };
        return (record, map);
    }

    // ---------- 掃描廠別資訊 ----------

    /// <summary>
    /// 掃描自由文字（現象、原因、處置、結果、停機時間、執行者）中的廠別資訊（補充 7）：各廠的廠別名稱、設定檔名、
    /// Layout 元素的編號與別名；以完整詞比對（前後不是英數字），2 個字以上才比對，不分大小寫、全形與半形相同。
    /// 也檢查應已刪除的欄位是否仍有內容。傳回每一項找到的說明；空清單表示沒有找到。
    /// </summary>
    public static IReadOnlyList<string> ScanPlantInfo(IncidentContent c, IEnumerable<PlantIncidents> plants)
    {
        var hits = new List<string>();
        foreach (var (key, value) in new[] { (IncidentFields.Plant, c.Plant), (IncidentFields.CaseName, c.CaseName), (IncidentFields.Handler, c.Handler),
                     (IncidentFields.Occurred, c.OccurredFrom + c.OccurredTo) })
            if (!string.IsNullOrWhiteSpace(value)) hits.Add($"「{IncidentFields.Label(key)}」應該空白");
        if (c.Devices.Count > 0) hits.Add($"「{IncidentFields.Label(IncidentFields.Devices)}」應該空白");
        if (c.Events.Count > 0) hits.Add($"「{IncidentFields.Label(IncidentFields.Events)}」應該空白");

        var terms = new List<(string Term, string Kind)>();
        foreach (var p in plants)
        {
            terms.Add((p.PlantName, "廠別名稱"));
            terms.Add((p.PlantKey, "廠別設定檔名"));
            foreach (var e in p.Elements)
            {
                terms.Add((e.Id, "設備編號"));
                foreach (var a in e.Aliases ?? []) terms.Add((a, "設備別名"));
            }
        }
        var unique = terms.Select(t => (Term: t.Term.Trim(), t.Kind)).Where(t => t.Term.Length >= MinScanLength)
            .GroupBy(t => TextNormalizer.Normalize(t.Term)).Select(g => g.First()).ToList();
        foreach (var (key, text) in new[] { (IncidentFields.Symptom, c.Symptom), (IncidentFields.Cause, c.Cause), (IncidentFields.Disposal, c.Disposal),
                     (IncidentFields.Result, c.Result), (IncidentFields.Downtime, c.Downtime), (IncidentFields.Executor, c.Executor) })
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            var normalized = TextNormalizer.Normalize(text);
            foreach (var (term, kind) in unique)
                if (ContainsWord(normalized, TextNormalizer.Normalize(term)))
                    hits.Add($"「{IncidentFields.Label(key)}」含有{kind}「{term}」");
        }
        return hits;
    }

    /// <summary>完整詞比對：找到的位置前後不是英數字（中文字不算英數字，所以中文名稱只要包含就算）。</summary>
    static bool ContainsWord(string text, string term)
    {
        for (int i = text.IndexOf(term, StringComparison.Ordinal); i >= 0; i = text.IndexOf(term, i + 1, StringComparison.Ordinal))
        {
            bool before = i > 0 && char.IsAsciiLetterOrDigit(text[i - 1]) && char.IsAsciiLetterOrDigit(term[0]);
            int end = i + term.Length;
            bool after = end < text.Length && char.IsAsciiLetterOrDigit(text[end]) && char.IsAsciiLetterOrDigit(term[^1]);
            if (!before && !after) return true;
        }
        return false;
    }

    // ---------- 審核 ----------

    /// <summary>
    /// 共用條目的審核檢查：異常紀錄的檢查（IncidentWorkflow.Check），加上掃描到廠別資訊時擋下（補充：ADR-0023 第 3 點），
    /// 以及工程師沒有確認「不含廠別資訊」時擋下。
    /// </summary>
    public static ReviewCheck Check(IncidentRecord r, string? reviewer, IEnumerable<PlantIncidents> plants, bool confirmedNoPlantInfo)
    {
        var basic = IncidentWorkflow.Check(r, reviewer);
        if (r.Work is not { } w || !IncidentWorkflow.IsEditable(r)) return basic;
        var blocks = basic.Blocks.ToList();
        blocks.AddRange(ScanPlantInfo(w, plants).Select(h => "可能含有廠別資訊：" + h));
        if (!confirmedNoPlantInfo) blocks.Add("工程師還沒有確認不含廠別資訊");
        return new(blocks, basic.Warnings);
    }

    /// <summary>審核通過共用條目：有擋下的原因時拋出例外；經過記錄工程師確認不含廠別資訊。</summary>
    public static IncidentRecord Approve(IncidentRecord r, string reviewer, IEnumerable<PlantIncidents> plants, bool confirmedNoPlantInfo, DateTimeOffset now)
    {
        if (r.Source != IncidentSource.Shared) throw new InvalidOperationException("這不是共用條目");
        var check = Check(r, reviewer, plants, confirmedNoPlantInfo);
        if (!check.CanApprove) throw new InvalidOperationException("不能審核通過：" + string.Join("；", check.Blocks));
        var approved = IncidentWorkflow.Approve(r, reviewer, now);
        var last = approved.History[^1];
        return approved with { History = [.. approved.History.Take(approved.History.Count - 1), last with { Note = JoinNote(last.Note, "已確認不含廠別資訊") }] };
    }

    static string JoinNote(string a, string b) => a.Length == 0 ? b : a + "；" + b;

    /// <summary>出處（ADR-0023 第 3 點）：只寫「N 個廠的異常紀錄彙整、審核者、日期」，不寫廠名與原始紀錄編號。</summary>
    public static string SourceText(IncidentRecord r) =>
        IncidentWorkflow.Effective(r) is { } v
            ? $"{r.PlantCount} 個廠的異常紀錄彙整；審核：{v.Reviewer}，{v.ReviewedAt:yyyy-MM-dd}"
            : $"{r.PlantCount} 個廠的異常紀錄彙整；尚未審核";

    // ---------- 來源對照 ----------

    static readonly JsonSerializerOptions MapOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>寫入來源對照（先寫暫存檔再取代）。已存在時拋出例外（同一個編號不會建立兩次）。</summary>
    public static void SaveSourceMap(string sourcesRoot, SharedSourceMap map)
    {
        var path = SourceMapPath(sourcesRoot, map.DeviceType, map.Id);
        if (File.Exists(path)) throw new IOException($"來源對照 {map.Id} 已經存在");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(map with { FormatVersion = SharedSourceMap.CurrentFormatVersion }, MapOptions)));
        File.Move(tmp, path);
    }

    /// <summary>讀取來源對照；不存在時傳回 null；格式較新或內容有誤時拋出 FormatException。</summary>
    public static SharedSourceMap? LoadSourceMap(string sourcesRoot, string deviceType, string id)
    {
        var path = SourceMapPath(sourcesRoot, deviceType, id);
        if (!File.Exists(path)) return null;
        try
        {
            var map = JsonSerializer.Deserialize<SharedSourceMap>(File.ReadAllText(path), MapOptions) ?? throw new FormatException("內容是空的");
            if (map.FormatVersion > SharedSourceMap.CurrentFormatVersion) throw new FormatException($"格式版本 {map.FormatVersion} 較新，請更新程式");
            return map;
        }
        catch (JsonException ex)
        {
            throw new FormatException("來源對照的內容有誤：" + ex.Message, ex);
        }
    }
}
