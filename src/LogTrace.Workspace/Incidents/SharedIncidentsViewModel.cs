using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogTrace.Engine.Incidents;
using LogTrace.Engine.Knowledge;
using LogTrace.Engine.Plants;

namespace LogTrace.Workspace.Incidents;

/// <summary>候選組的一列。</summary>
public sealed record SharedGroupRowViewModel(SharedCandidateGroup Group, string Text);

/// <summary>可以成為候選的一筆紀錄（手動組成時可以勾選）。</summary>
public sealed partial class SharedItemRowViewModel(SharedCandidateItem item) : ObservableObject
{
    public SharedCandidateItem Item { get; } = item;

    public string Text { get; } = $"{item.PlantName}｜{item.Record.Id}（第 {item.Version.Rev} 版）｜{item.DeviceType ?? "設備種類？"}｜"
        + $"{string.Join("、", item.Version.Content.AlarmCodes)}｜{item.Version.Content.Symptom}";

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}

/// <summary>共用條目的一列。</summary>
public sealed record SharedEntryRowViewModel(string DeviceType, StoredIncident Stored, string Text);

/// <summary>
/// 「多廠共用」視窗（ADR-0023 第 3 點，2026-12-11 補充，#169）：在存有多個廠異常紀錄的電腦上，
/// 列出候選組或手動組成、建立去除廠別資訊的共用條目草稿、編輯、掃描廠別資訊、工程師確認後審核。
/// 共用條目存在 <c>Knowledge\shared\&lt;設備種類&gt;\incidents\</c>；來源對照存在 Knowledge 以外的 <c>shared-sources\</c>。
/// </summary>
public sealed partial class SharedIncidentsViewModel : ObservableObject
{
    readonly PlantConfigLibrary _library;
    readonly string _knowledgeRoot;
    readonly string _sourcesRoot;
    readonly Func<string, string, bool> _confirm;
    List<PlantIncidents> _plants = [];
    List<SharedCandidateItem> _items = [];
    float[][]? _vectors;

    /// <param name="knowledgeRoot">知識庫資料夾（共用層在其下的 shared\）。</param>
    /// <param name="sourcesRoot">來源對照的資料夾（Knowledge 以外，不隨共用層發佈）。</param>
    public SharedIncidentsViewModel(PlantConfigLibrary library, string knowledgeRoot, string sourcesRoot, IEmbedder? embedder, Func<string, string, bool> confirm)
    {
        _library = library;
        _knowledgeRoot = knowledgeRoot;
        _sourcesRoot = sourcesRoot;
        Embedder = embedder;
        _confirm = confirm;
    }

    public IEmbedder? Embedder { get; }

    /// <summary>目前時間（測試時可以替換）。</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    public IReadOnlyList<string> DeviceTypes => SharedIncidents.DeviceTypes;

    [ObservableProperty]
    public partial string UserName { get; set; } = Environment.UserName;

    /// <summary>
    /// 加入現象相似度分組（預設不勾選，只依警報代碼；使用者 2026-12-11 決定，#169）：
    /// 虛構情境集的量測中，只看現象文字時同一種異常與不同異常的相似度重疊很多，所以相似度分組只是提示。
    /// </summary>
    [ObservableProperty]
    public partial bool UseSimilarity { get; set; }

    /// <summary>現象相似度門檻（0～1，可以調整；補充 8）；勾選「加入現象相似度」時才使用。</summary>
    [ObservableProperty]
    public partial string ThresholdText { get; set; } = SharedIncidents.DefaultThreshold.ToString("0.00", CultureInfo.InvariantCulture);

    [ObservableProperty]
    public partial string Status { get; private set; } = "按「重新整理」讀取各廠的異常紀錄。";

    /// <summary>讀不了的設定檔或紀錄：「檔名：原因」。</summary>
    public ObservableCollection<string> Issues { get; } = [];

    public ObservableCollection<SharedGroupRowViewModel> Groups { get; } = [];

    /// <summary>所有可以成為候選的紀錄（手動組成時勾選）。</summary>
    public ObservableCollection<SharedItemRowViewModel> Items { get; } = [];

    public ObservableCollection<SharedEntryRowViewModel> Entries { get; } = [];

    [ObservableProperty]
    public partial SharedGroupRowViewModel? SelectedGroup { get; set; }

    /// <summary>目前要建立共用條目的一組（候選組或手動組成）。</summary>
    [ObservableProperty]
    public partial SharedCandidateGroup? PendingGroup { get; private set; }

    public ObservableCollection<SharedItemRowViewModel> PendingItems { get; } = [];

    /// <summary>作為底稿的紀錄（現象、原因、處置等從這一筆開始編輯）。</summary>
    [ObservableProperty]
    public partial SharedItemRowViewModel? BaseItem { get; set; }

    /// <summary>共用條目的設備種類：候選組帶入推得的種類，可以改；手動組成時要選。</summary>
    [ObservableProperty]
    public partial string? DeviceType { get; set; }

    [ObservableProperty]
    public partial SharedEntryRowViewModel? SelectedEntry { get; set; }

    // 編輯中的共用條目欄位
    [ObservableProperty] public partial string Symptom { get; set; } = "";
    [ObservableProperty] public partial string AlarmCodes { get; set; } = "";
    [ObservableProperty] public partial string Downtime { get; set; } = "";
    [ObservableProperty] public partial string Cause { get; set; } = "";
    [ObservableProperty] public partial string Disposal { get; set; } = "";
    [ObservableProperty] public partial string Executor { get; set; } = "";
    [ObservableProperty] public partial string Result { get; set; } = "";

    [ObservableProperty]
    public partial bool CanEdit { get; private set; }

    /// <summary>工程師確認不含廠別資訊（審核時要勾選；內容改過或換一筆時取消）。</summary>
    [ObservableProperty]
    public partial bool ConfirmedNoPlantInfo { get; set; }

    /// <summary>掃描到的廠別資訊（每項一行）；空白表示沒有找到。</summary>
    [ObservableProperty]
    public partial string ScanText { get; private set; } = "";

    /// <summary>審核檢查：擋下的原因與提醒。</summary>
    [ObservableProperty]
    public partial string CheckText { get; private set; } = "";

    [ObservableProperty]
    public partial bool CanApprove { get; private set; }

    [ObservableProperty]
    public partial string Detail { get; private set; } = "";

    // ---------- 讀取與候選 ----------

    /// <summary>重新讀取各廠的設定檔與異常紀錄，計算候選組，並讀取已有的共用條目。</summary>
    [RelayCommand]
    async Task RefreshAsync()
    {
        Issues.Clear();
        _plants = [];
        foreach (var path in _library.List())
        {
            var key = Path.GetFileNameWithoutExtension(path);
            try
            {
                var doc = PlantConfigFile.Load(path);
                var (records, issues) = new IncidentStore(IncidentStore.FolderBeside(path)).LoadAll();
                foreach (var i in issues) Issues.Add($"{key}.incidents\\{i.FileName}：{i.Reason}");
                _plants.Add(new(key, doc.Plant, records.Select(r => r.Record).ToList(), doc.Layout.Elements));
            }
            catch (Exception ex) when (ex is PlantConfigFormatException or IOException or UnauthorizedAccessException)
            {
                Issues.Add($"{Path.GetFileName(path)}：{ex.Message}");
            }
        }
        _items = SharedIncidents.Eligible(_plants).ToList();
        Items.Clear();
        foreach (var i in _items) Items.Add(new(i));
        _vectors = null;
        _vectorNote = "";
        LoadEntries();
        await RecomputeAsync();
    }

    string _vectorNote = "";

    /// <summary>取得各廠紀錄現象的向量（沿用各廠的 symptoms.vec）；向量搜尋不能用時只依警報代碼分組。</summary>
    async Task<string> LoadVectorsAsync()
    {
        _vectors = null;
        if (_items.Count == 0) return "";
        if (Embedder is not { } embedder) return "向量搜尋沒有設定，只依警報代碼分組。";
        var status = await embedder.CheckAsync();
        if (!status.Available) return $"向量搜尋無法使用（{status.Message}），只依警報代碼分組。";
        try
        {
            var vectors = new float[_items.Count][];
            foreach (var plant in _items.Select((item, index) => (item, index)).GroupBy(x => x.item.PlantKey, StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.Combine(IncidentStore.FolderBeside(Path.Combine(_library.Root, plant.Key + PlantConfigFile.Extension)), IncidentsViewModel.VectorFileName);
                var list = plant.ToList();
                var (v, _) = await SimilarSearch.EnsureAsync(embedder, status.Version, list.Select(x => x.item.Version.Content.Symptom).ToList(), path);
                for (int j = 0; j < list.Count; j++) vectors[list[j].index] = v[j];
            }
            _vectors = vectors;
            return "";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return $"向量搜尋無法使用（{ex.Message}），只依警報代碼分組。";
        }
    }

    bool TryThreshold(out double threshold) =>
        double.TryParse(ThresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out threshold) && threshold is > 0 and <= 1;

    /// <summary>
    /// 重新分組（不重新讀檔）：預設只依警報代碼；勾選「加入現象相似度」時，第一次先取得向量，再依門檻加入相似度分組。
    /// </summary>
    [RelayCommand]
    async Task RecomputeAsync()
    {
        Groups.Clear();
        var threshold = 1.0;
        if (UseSimilarity)
        {
            if (!TryThreshold(out threshold))
            {
                Status = "相似度門檻要是 0 到 1 之間的數字（例如 0.80）。";
                return;
            }
            if (_vectors is null) _vectorNote = await LoadVectorsAsync();
        }
        var vectors = UseSimilarity ? _vectors : null;
        foreach (var g in SharedIncidents.FindGroups(_items, vectors, threshold))
            Groups.Add(new(g, $"{g.DeviceType}｜{g.PlantCount} 個廠、{g.Items.Count} 筆"
                + (g.CommonAlarmCodes.Count > 0 ? $"｜共同代碼 {string.Join("、", g.CommonAlarmCodes)}" : "")
                + (g.BestSimilarity is { } s ? $"｜最高相似度 {s:0.00}" : "")
                + $"｜{g.Items[0].Version.Content.Symptom}"));
        Status = $"{_plants.Count} 個廠、{_items.Count} 筆已審核的紀錄；候選組 {Groups.Count} 組。"
            + (!UseSimilarity ? "只依警報代碼分組；勾選「加入現象相似度」後按「重新分組」，可以加入意思相近的紀錄（只是提示）。"
                : vectors is null ? _vectorNote
                : "已加入現象相似度分組：相似度只是提示，請逐筆確認是不是同一種異常。");
    }

    partial void OnSelectedGroupChanged(SharedGroupRowViewModel? value)
    {
        if (value is not null) SetPending(value.Group);
    }

    void SetPending(SharedCandidateGroup group)
    {
        PendingGroup = group;
        PendingItems.Clear();
        foreach (var i in group.Items) PendingItems.Add(new(i));
        BaseItem = PendingItems.FirstOrDefault();
        DeviceType = group.DeviceType;
    }

    /// <summary>手動組成：勾選的紀錄（至少 2 個廠）；設備種類用目前選的，沒有選時用勾選紀錄推得的唯一種類。</summary>
    [RelayCommand]
    void ManualGroup()
    {
        var picked = Items.Where(i => i.IsChecked).Select(i => i.Item).ToList();
        var type = DeviceType ?? (picked.Select(i => i.DeviceType).Distinct().ToList() is [{ } only] ? only : null);
        if (type is null)
        {
            Status = "請先選設備種類（RM、STV 或 AGC），再按「手動組成」。";
            return;
        }
        try
        {
            SelectedGroup = null;
            SetPending(SharedIncidents.ManualGroup(picked, type));
            Status = $"已手動組成：{PendingGroup!.PlantCount} 個廠、{picked.Count} 筆。";
        }
        catch (InvalidOperationException ex)
        {
            Status = ex.Message;
        }
    }

    /// <summary>建立共用條目的草稿：去除廠別資訊，存入共用層，來源對照存在 shared-sources\。</summary>
    [RelayCommand]
    void CreateDraft()
    {
        if (PendingGroup is not { } group || BaseItem is not { } baseItem)
        {
            Status = "請先選一個候選組或手動組成，並選作為底稿的紀錄。";
            return;
        }
        if (DeviceType is not { } type || !SharedIncidents.DeviceTypes.Contains(type))
        {
            Status = "請選設備種類（RM、STV 或 AGC）。";
            return;
        }
        try
        {
            var (record, map) = SharedIncidents.Create(group, baseItem.Item, type, UserName, Clock());
            var stored = new IncidentStore(SharedIncidents.IncidentFolder(_knowledgeRoot, type)).Save(record, null);
            SharedIncidents.SaveSourceMap(_sourcesRoot, map);
            LoadEntries();
            SelectedEntry = Entries.FirstOrDefault(e => e.Stored.Record.Id == stored.Record.Id);
            Status = $"已建立共用條目草稿 {record.Id}（{type}，涵蓋 {record.PlantCount} 個廠）。廠名、設備編號、案件、相關事件、處理人、發生時間已清掉；請檢查自由文字後審核。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IncidentConflictException or InvalidOperationException or ArgumentException)
        {
            Status = "建立失敗：" + ex.Message;
        }
    }

    // ---------- 共用條目 ----------

    void LoadEntries()
    {
        var keep = SelectedEntry?.Stored.Record.Id;
        Entries.Clear();
        foreach (var type in SharedIncidents.DeviceTypes)
        {
            var (records, issues) = new IncidentStore(SharedIncidents.IncidentFolder(_knowledgeRoot, type)).LoadAll();
            foreach (var i in issues) Issues.Add($"shared\\{type}\\incidents\\{i.FileName}：{i.Reason}");
            foreach (var s in records)
            {
                var r = s.Record;
                var symptom = (IncidentWorkflow.Effective(r)?.Content ?? r.Work ?? r.Versions.LastOrDefault()?.Content)?.Symptom ?? "";
                Entries.Add(new(type, s, $"{type}｜{r.Id}｜{StatusText(r)}｜涵蓋 {r.PlantCount} 個廠｜{symptom}"));
            }
        }
        SelectedEntry = keep is null ? null : Entries.FirstOrDefault(e => e.Stored.Record.Id == keep);
    }

    static string StatusText(IncidentRecord r) => r.Status switch
    {
        IncidentStatus.Draft => "草稿",
        IncidentStatus.Reviewed => "已審核",
        IncidentStatus.Revising => "修訂中",
        IncidentStatus.Disabled => "停用",
        _ => "已過時",
    };

    bool _loading;

    partial void OnSelectedEntryChanged(SharedEntryRowViewModel? value)
    {
        _loading = true;
        var c = value?.Stored.Record is { } r ? r.Work ?? IncidentWorkflow.Effective(r)?.Content ?? r.Versions.LastOrDefault()?.Content : null;
        Symptom = c?.Symptom ?? "";
        AlarmCodes = c is null ? "" : string.Join("、", c.AlarmCodes);
        Downtime = c?.Downtime ?? "";
        Cause = c?.Cause ?? "";
        Disposal = c?.Disposal ?? "";
        Executor = c?.Executor ?? "";
        Result = c?.Result ?? "";
        CanEdit = value is not null && IncidentWorkflow.IsEditable(value.Stored.Record);
        ConfirmedNoPlantInfo = false;
        _loading = false;
        Detail = value is null ? "" : SharedIncidents.SourceText(value.Stored.Record) + "\n" + IncidentsViewModel.DetailText(value.Stored.Record);
        UpdateCheck();
    }

    partial void OnSymptomChanged(string value) => Edited();
    partial void OnAlarmCodesChanged(string value) => Edited();
    partial void OnDowntimeChanged(string value) => Edited();
    partial void OnCauseChanged(string value) => Edited();
    partial void OnDisposalChanged(string value) => Edited();
    partial void OnExecutorChanged(string value) => Edited();
    partial void OnResultChanged(string value) => Edited();
    partial void OnConfirmedNoPlantInfoChanged(bool value) => UpdateCheck();
    partial void OnUserNameChanged(string value) => UpdateCheck();

    void Edited()
    {
        if (_loading) return;
        ConfirmedNoPlantInfo = false; // 內容改過要重新確認
        UpdateCheck();
    }

    static readonly char[] ListSeparators = [',', '，', '、', ';', '；', '\n', '\r', '\t', ' '];

    /// <summary>編輯中的內容：以選取的紀錄為底，套用畫面上的欄位（廠別相關欄位維持原本的空白）。</summary>
    IncidentContent? Edited(IncidentRecord r) => r.Work is { } w
        ? w with
        {
            Symptom = Symptom.Trim(),
            AlarmCodes = AlarmCodes.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList(),
            Downtime = Downtime.Trim(),
            Cause = Cause.Trim(),
            Disposal = Disposal.Trim(),
            Executor = Executor.Trim(),
            Result = Result.Trim(),
        }
        : null;

    void UpdateCheck()
    {
        if (SelectedEntry?.Stored.Record is not { } r || !IncidentWorkflow.IsEditable(r) || Edited(r) is not { } content)
        {
            ScanText = "";
            CheckText = "";
            CanApprove = false;
            return;
        }
        var hits = SharedIncidents.ScanPlantInfo(content, _plants);
        ScanText = hits.Count == 0 ? "沒有找到各廠的廠別名稱、設備編號或別名。" : string.Join("\n", hits);
        var check = SharedIncidents.Check(r with { Work = content }, UserName, _plants, ConfirmedNoPlantInfo);
        CanApprove = check.CanApprove;
        CheckText = (check.CanApprove ? "可以審核通過。" : "不能審核：" + string.Join("；", check.Blocks))
            + (check.Warnings.Count == 0 ? "" : "\n提醒：" + string.Join("；", check.Warnings));
    }

    /// <summary>存檔編輯中的共用條目。</summary>
    [RelayCommand]
    void Save()
    {
        if (SelectedEntry is not { } e || Edited(e.Stored.Record) is not { } content) return;
        Store(e, IncidentWorkflow.SaveWork(e.Stored.Record, content, UserName, Clock()), "已存檔。");
    }

    /// <summary>審核通過：先存檔，再檢查（掃描、確認、必填）；可以通過時成為新的一版。</summary>
    [RelayCommand]
    void Approve()
    {
        if (SelectedEntry is not { } e || Edited(e.Stored.Record) is not { } content) return;
        var confirmed = ConfirmedNoPlantInfo;
        var saved = IncidentWorkflow.SaveWork(e.Stored.Record, content, UserName, Clock());
        try
        {
            var approved = SharedIncidents.Approve(saved, UserName, _plants, confirmed, Clock());
            Store(e, approved, $"已審核通過（第 {approved.Versions[^1].Rev} 版）。");
        }
        catch (InvalidOperationException ex)
        {
            Status = ex.Message;
        }
    }

    /// <summary>修訂已審核的共用條目（舊版繼續有效）。</summary>
    [RelayCommand]
    void Revise()
    {
        if (SelectedEntry is not { } e || e.Stored.Record.Status != IncidentStatus.Reviewed) return;
        Store(e, IncidentWorkflow.Revise(e.Stored.Record, UserName, Clock()), "開始修訂；審核通過前仍以目前的版本為準。");
    }

    /// <summary>停用共用條目（不刪除）。</summary>
    [RelayCommand]
    void Disable()
    {
        if (SelectedEntry is not { } e || e.Stored.Record.Status == IncidentStatus.Disabled) return;
        if (!_confirm("停用共用條目", $"要停用 {e.Stored.Record.Id} 嗎？停用後不再列出，可以恢復。")) return;
        Store(e, IncidentWorkflow.Disable(e.Stored.Record, "停用（多廠共用視窗）", UserName, Clock()), "已停用。");
    }

    void Store(SharedEntryRowViewModel e, IncidentRecord record, string message)
    {
        try
        {
            new IncidentStore(SharedIncidents.IncidentFolder(_knowledgeRoot, e.DeviceType)).Save(record, e.Stored.Stamp);
            LoadEntries();
            Status = $"{record.Id}：{message}";
        }
        catch (Exception ex) when (ex is IncidentConflictException or IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }
}
