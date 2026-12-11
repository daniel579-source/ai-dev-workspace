using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogTrace.Engine.Cases;
using LogTrace.Engine.Events;
using LogTrace.Engine.Import;
using LogTrace.Engine.Parsing;
using LogTrace.Engine.Playback;
using LogTrace.Engine.Search;
using LogTrace.Workspace.Playback;
using LogTrace.Engine.Plants;

namespace LogTrace.Workspace;

/// <summary>
/// 主畫面：案件管理（存放位置、案件清單、建立、開啟、關閉、刪除）、匯入、
/// 事件清單（混合／分軌檢視）與選取、原始 LOG 面板。
/// 「目前時刻」、搜尋、回放等狀態在後續 ticket 加入。
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>原始 LOG 面板顯示選取事件前後各幾行。</summary>
    public const int RawContextLines = 50;

    readonly SettingsStore _settingsStore;
    readonly IUserInteraction _ui;
    readonly string _defaultCasesRoot;
    readonly Func<string, bool> _isInOneDrive;
    readonly string _defaultPlantsRoot;
    string _plantsRoot;
    AppSettings _settings;
    CaseLibrary _library;
    Case? _case;
    /// <summary>事件的精簡資料與分頁讀取（ADR-0031 第 1 點）；全部事件不放在記憶體。</summary>
    EventPages _pages = EventPages.Empty;
    EventIndex Index => _pages.Index;
    TextMasker _masker = TextMasker.None;
    IReadOnlyList<EventField> _selectedFields = [];

    /// <param name="defaultCasesRoot">設定中沒有指定存放位置時使用（預設 %LOCALAPPDATA%\LogTrace\Cases）。</param>
    /// <param name="isInOneDrive">判斷位置是否在 OneDrive 同步資料夾內；預設依本機環境判斷。</param>
    /// <param name="plantsRoot">設定中沒有指定時的廠別設定檔存放位置；預設與預設案件位置同一層的 Plants。</param>
    public MainViewModel(SettingsStore settingsStore, IUserInteraction ui, string defaultCasesRoot, Func<string, bool>? isInOneDrive = null,
        string? plantsRoot = null)
    {
        _defaultPlantsRoot = plantsRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(defaultCasesRoot))!, "Plants");
        _settingsStore = settingsStore;
        _ui = ui;
        _defaultCasesRoot = defaultCasesRoot;
        _isInOneDrive = isInOneDrive ?? OneDriveDetector.IsInOneDrive;
        _settings = settingsStore.Load();
        Playback.UseViewSettings(_settings.PlaybackFloorView, view => SaveSettings(_settings with { PlaybackFloorView = view }));
        _library = new CaseLibrary(_settings.CasesRoot ?? defaultCasesRoot);
        _plantsRoot = Path.GetFullPath(_settings.PlantsRoot ?? _defaultPlantsRoot);
        UpdateCasesRoot();
        RefreshCases();
        RefreshPlants();
        Playback.GoToEvent = GoToEvent;
        Incidents = new Incidents.IncidentsViewModel(ui.Confirm) { PickEvent = PickIncidentEvent, GoToStableId = GoToStableId };
        LoadRecentSearches();
    }

    /// <summary>異常紀錄面板（ADR-0016，#110）。</summary>
    public Incidents.IncidentsViewModel Incidents { get; }

    /// <summary>異常紀錄引用的訊息最多保存的字數（遮罩後）。</summary>
    const int IncidentMessageLength = 300;

    /// <summary>
    /// 給異常紀錄的選取事件：時間、模組與遮罩後的訊息（不論目前是否顯示敏感資訊，一律遮罩，ADR-0009），
    /// 以及事件的警報代碼與設備編號。
    /// </summary>
    Incidents.IncidentEventPick? PickIncidentEvent()
    {
        if (SelectedEvent is not { Event: var e }) return null;
        var message = _masker.Mask(e.Message).ReplaceLineEndings(" ");
        if (message.Length > IncidentMessageLength) message = message[..IncidentMessageLength] + "…";
        return new(new LogTrace.Engine.Incidents.IncidentEvent(e.Sequence, e.Id.ToString(), e.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"), e.Module, message),
            _selectedFields.Where(f => f.Kind == FieldKinds.AlarmCode).Select(f => f.Value).Distinct().ToList(),
            _selectedFields.Where(f => FieldKinds.Identifiers.Contains(f.Kind)).Select(f => f.Value).Distinct().ToList());
    }

    /// <summary>以穩定識別碼選取目前案件中的事件；找不到時傳回 false。</summary>
    bool GoToStableId(string stableId)
    {
        if (_case is null || !StableEventId.TryParse(stableId, out var id) || _case.FindSequence(id) is not { } sequence) return false;
        GoToEvent(sequence);
        return true;
    }

    /// <summary>Layout 回放（ADR-0008 第 6 點）；目前時刻＝事件清單選取的事件。</summary>
    public PlaybackViewModel Playback { get; } = new();

    /// <summary>選取指定的事件（例如從 Layout 回放跳到造成狀態的事件）；不在搜尋結果中時改為「顯示全部並標示符合的」。</summary>
    void GoToEvent(long sequence)
    {
        int position = Index.IndexOf(sequence);
        if (position < 0) return;
        if (!Events.ContainsSequence(sequence)) ShowAllWithMarks = true;
        if (!Events.ContainsSequence(sequence)) ChangeEventList(Events.ShowAll);
        SelectedEvent = Row(position);
    }

    // ---- 案件管理 ----

    /// <summary>案件存放位置（ADR-0011 第 3 點）。</summary>
    [ObservableProperty]
    public partial string CasesRoot { get; private set; } = "";

    /// <summary>存放位置在 OneDrive 同步資料夾內時的警告；沒有問題時為 null。</summary>
    [ObservableProperty]
    public partial string? CasesRootWarning { get; private set; }

    /// <summary>廠別設定檔的存放位置（ADR-0006 第 7 點）。</summary>
    [ObservableProperty]
    public partial string PlantsRoot { get; private set; } = "";

    /// <summary>廠別設定檔存放位置的問題（例如所在的磁碟不存在）；沒有問題時為 null。</summary>
    [ObservableProperty]
    public partial string? PlantsRootWarning { get; private set; }

    /// <summary>案件清單：最近使用的在前（依使用順序），其餘依名稱。</summary>
    public ObservableCollection<CaseListItemViewModel> Cases { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenSelectedCaseCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedCaseCommand))]
    public partial CaseListItemViewModel? SelectedCase { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCaseCommand))]
    public partial string NewCaseName { get; set; } = "";

    /// <summary>建立案件時可以選的廠別（ADR-0002 第 7 點）：內建預設值，以及存放位置下的廠別設定檔。</summary>
    public ObservableCollection<PlantChoiceViewModel> Plants { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCaseCommand))]
    public partial PlantChoiceViewModel? SelectedPlant { get; set; }

    /// <summary>目前案件所屬的廠別與修訂號。</summary>
    [ObservableProperty]
    public partial string? CurrentCasePlant { get; private set; }

    [ObservableProperty]
    public partial string? CurrentCaseName { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CloseCaseCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenCaseFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditTimeCorrectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(RebuildIndexCommand))]
    public partial string? CurrentCaseFolder { get; private set; }

    // ---- 匯入 ----

    /// <summary>匯入來源：資料夾、7z 或 zip（ADR-0002 第 2 點）。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    public partial string ImportSource { get; set; } = "";

    [ObservableProperty]
    public partial string Status { get; private set; } = "請建立或開啟案件。";

    /// <summary>由畫面回報的訊息（例如版面檔無法使用）。</summary>
    public void ShowStatus(string message) => Status = message;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCaseCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenSelectedCaseCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedCaseCommand))]
    [NotifyCanExecuteChangedFor(nameof(CloseCaseCommand))]
    [NotifyCanExecuteChangedFor(nameof(ChangeCasesRootCommand))]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyNewerPlantCommand), nameof(DismissNewerPlantCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditTimeCorrectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(RebuildIndexCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportFlowsCommand), nameof(ImportFlowsCommand))]
    public partial bool IsBusy { get; private set; }

    // ---- 事件清單與原始 LOG ----

    /// <summary>系統剩餘記憶體（ADR-0031 第 4 點）；測試時替換。</summary>
    public ISystemMemory SystemMemory { get; set; } = new WindowsSystemMemory();

    /// <summary>系統剩餘記憶體低於這個值時，停止匯入、搜尋、建立索引（ADR-0031 第 4 點，4 GB）。</summary>
    public long MemoryThresholdBytes { get; set; } = MemoryGuard.DefaultThresholdBytes;

    CancellationTokenSource? _importCts;

    /// <summary>
    /// 關閉程式時：取消所有背景工作（搜尋、匯入、建立索引；ADR-0031 第 5 點）。不等待。
    /// </summary>
    public void CancelAll()
    {
        try { _searchCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _importCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _indexCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>事件清單（虛擬：列在顯示時才從案件資料庫讀取，ADR-0031 第 1 點）。</summary>
    public EventListView Events { get; } = new();

    /// <summary>案件模組的順序（混合檢視的底色）；與 Modules 相同，但可以在背景執行緒讀取。</summary>
    IReadOnlyList<string> _moduleOrder = [];

    /// <summary>由事件的位置建立事件清單的一列；搜尋的醒目標示依目前的搜尋結果。</summary>
    EventRowViewModel Row(int position)
    {
        var e = _pages.Get(position);
        var row = new EventRowViewModel(e, IndexOfModule(e.Module), _masker);
        Decorate(row, position);
        return row;
    }

    int IndexOfModule(string module)
    {
        for (int i = 0; i < _moduleOrder.Count; i++)
            if (string.Equals(_moduleOrder[i], module, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>案件中出現的模組，依廠別設定的模組順序；分軌檢視每個模組一欄。</summary>
    public ObservableCollection<string> Modules { get; } = [];

    /// <summary>旗標圖例（ADR-0008 第 5 點）。</summary>
    public IReadOnlyList<FlagInfo> FlagLegend => FlagInfo.All;

    /// <summary>false＝混合檢視（預設，所有模組依時間混合）；true＝分軌檢視（每個模組一欄）。切換時選取的事件不變。</summary>
    [ObservableProperty]
    public partial bool IsTrackView { get; set; }

    /// <summary>原始 LOG 面板：選取事件所在檔案中，事件附近的行，依原始行序。</summary>
    public ObservableCollection<RawLineViewModel> RawLines { get; } = [];

    [ObservableProperty]
    public partial string? RawFile { get; private set; }

    /// <summary>原始 LOG 面板中，選取事件的起始行；畫面捲動到這一行。</summary>
    [ObservableProperty]
    public partial RawLineViewModel? RawSelectedLine { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDetail), nameof(SelectedDetailSegments), nameof(SelectedHasMasked))]
    public partial EventRowViewModel? SelectedEvent { get; set; }

    /// <summary>選取事件的詳細資訊：原始位置、穩定識別碼、旗標、解析欄位與完整訊息。</summary>
    public string SelectedDetail => SelectedEvent is not { Event: var e } row
        ? ""
        : $"來源：{EventRowViewModel.FormatSource(e.Source)}\n識別碼：{e.Id}\n原始時間：{e.RawTimestamp}"
          + (_case?.Info.Correction.For(e.Module) is { } offset && offset != TimeSpan.Zero
              ? $"\n已校正：{LogTrace.Engine.Events.TimeCorrection.Format(offset)}（校正前 {e.Timestamp - offset:yyyy-MM-dd HH:mm:ss.ffff}，校正後 {e.Timestamp:yyyy-MM-dd HH:mm:ss.ffff}）"
              : "")
          + (row.Flags.Count == 0 ? "" : "\n旗標：" + string.Join("、", row.Flags.Select(f => $"{f.Glyph} {f.Name}")))
          + (_selectedFields.Count == 0 ? "" : "\n解析欄位：" + string.Join("、", _selectedFields.Select(f => $"{FieldKinds.Label(f.Kind)} {f.Value}")))
          + (GapNotice is { } gap ? "\n" + gap : "")
          + KnowledgeDetail()
          + FlowDetail()
          + (row.MatchNote is { } note ? $"\n搜尋：{note}" : "")
          + $"\n\n{Display(e.Message)}";

    /// <summary>詳細資訊分成一般與醒目的片段（搜尋的關鍵字醒目標示，ADR-0010 第 4 點）。</summary>
    public IReadOnlyList<TextSegment> SelectedDetailSegments
    {
        get
        {
            if (SelectedEvent is not { } row) return [];
            var detail = SelectedDetail;
            int offset = detail.Length - row.Event.Message.Length; // 訊息在最後，長度與原文相同
            return EventRowViewModel.Segments(detail, row.Highlights.Select(h => (h.Start + offset, h.Length)).ToList());
        }
    }

    partial void OnSelectedEventChanged(EventRowViewModel? value)
    {
        if (IsRestoringSelection) return; // 整批更新清單時暫時取消再選回同一筆（ChangeEventList）
        RevealSensitive = false;
        _selectedFields = value is not null && _case is not null ? _case.GetFields(value.Sequence) : [];
        UpdateRawLog(value);
        OnSelectionMovedMoment(value);
        Playback.FollowEvent(_selectedFields); // 開啟跟隨時切到事件中元素的樓層（ADR-0006 第 13 點）
    }

    /// <summary>
    /// 案件所用的廠別設定（含 Layout）：案件保存的快照（ADR-0006 第 8 點）。
    /// 快照功能加入前建立的案件沒有快照，改從存放位置依廠別名稱找同一修訂的設定檔；找不到時為 null。
    /// </summary>
    PlantConfigDocument? FindPlantDocument(Case c)
    {
        if (c.PlantSnapshot is { } snapshot) return snapshot;
        if (c.Info.Plant.Revision == 0) return null;
        foreach (var path in new PlantConfigLibrary(_plantsRoot).List())
        {
            try
            {
                var doc = PlantConfigFile.Load(path);
                if (string.Equals(doc.Plant, c.Info.Plant.Name, StringComparison.Ordinal)) return doc;
            }
            catch (Exception ex) when (ex is PlantConfigFormatException or IOException or UnauthorizedAccessException)
            {
                // 讀不了的設定檔略過
            }
        }
        return null;
    }

    /// <summary>列出有別名的元素（篩選用）。</summary>
    void LoadElementChoices(PlantConfigDocument? doc)
    {
        ElementChoices.Clear();
        SelectedFilterElement = null;
        foreach (var e in doc?.Layout.Elements.Where(e => e.Aliases is { Count: > 0 }) ?? [])
            ElementChoices.Add(new ElementChoiceViewModel(e.Name ?? e.Id, Layout.LayoutElementTypes.Label(e.Type), e.Aliases!));
    }

    /// <summary>原始 LOG 面板與選取的事件同步（ADR-0008 第 4 點）：依原始行序顯示事件前後各 RawContextLines 行。</summary>
    void UpdateRawLog(EventRowViewModel? row)
    {
        RawSelectedLine = null;
        RawLines.Clear();
        if (row is null || _case is null)
        {
            RawFile = null;
            return;
        }
        var src = row.Event.Source;
        RawFile = src.RelativePath;
        try
        {
            int first = Math.Max(1, src.LineStart - RawContextLines);
            int count = src.LineEnd + RawContextLines - first + 1;
            foreach (var line in _case.ReadRawLines(src.RelativePath, first, count))
            {
                var vm = new RawLineViewModel(line.LineNo, Display(line.Text),
                    line.LineNo >= src.LineStart && line.LineNo <= src.LineEnd);
                RawLines.Add(vm);
                if (line.LineNo == src.LineStart) RawSelectedLine = vm;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = "讀取原始 LOG 失敗：" + ex.Message;
        }
    }

    // ---- 案件管理的命令 ----

    void UpdateCasesRoot()
    {
        CasesRoot = _library.Root;
        CasesRootWarning = DriveMissing(_library.Root, "案件")
            ?? (_isInOneDrive(_library.Root)
                ? "案件存放位置在 OneDrive 同步資料夾內。案件開啟時資料一直在變動，同步可能產生不完整的複本，也會把真實 LOG 上傳到雲端；建議改到不同步的位置。"
                : null);
        PlantsRoot = _plantsRoot;
        PlantsRootWarning = DriveMissing(_plantsRoot, "廠別設定");
    }

    /// <summary>存放位置所在的磁碟不存在時的提示（例如沒有 D 槽，#57）。</summary>
    static string? DriveMissing(string root, string what) =>
        Path.GetPathRoot(root) is { Length: > 0 } drive && !Directory.Exists(drive)
            ? $"{what}存放位置所在的磁碟（{drive.TrimEnd(Path.DirectorySeparatorChar)}）不存在，無法存檔；請按「變更…」改到其他位置。"
            : null;

    void RefreshCases()
    {
        var recent = _settings.RecentCases;
        int? Rank(string folder)
        {
            for (int i = 0; i < recent.Count; i++)
                if (string.Equals(recent[i], folder, StringComparison.OrdinalIgnoreCase)) return i;
            return null;
        }
        var selected = SelectedCase?.Folder;
        Cases.Clear();
        foreach (var item in _library.List().Select(s => new CaseListItemViewModel(s, Rank(s.Folder)))
                     .OrderBy(c => c.RecentRank ?? int.MaxValue).ThenBy(c => c.Name, StringComparer.CurrentCulture))
            Cases.Add(item);
        SelectedCase = Cases.FirstOrDefault(c => string.Equals(c.Folder, selected, StringComparison.OrdinalIgnoreCase));
    }

    void SaveSettings(AppSettings settings)
    {
        _settings = settings;
        try
        {
            _settingsStore.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = "儲存設定失敗：" + ex.Message;
        }
    }

    bool CanChangeCasesRoot() => !IsBusy;

    /// <summary>變更案件存放位置（ADR-0011 第 3 點）。已有的案件不會搬移。</summary>
    [RelayCommand(CanExecute = nameof(CanChangeCasesRoot))]
    void ChangeCasesRoot()
    {
        if (_ui.PickFolder("選擇案件存放位置") is not { } folder) return;
        _library = new CaseLibrary(folder);
        SaveSettings(_settings with { CasesRoot = _library.Root });
        UpdateCasesRoot();
        RefreshCases();
        Status = $"案件存放位置改為 {_library.Root}。已有的案件不會搬移。";
    }

    /// <summary>變更廠別設定檔的存放位置（ADR-0006 第 7 點）。已有的設定檔不會搬移。</summary>
    [RelayCommand(CanExecute = nameof(CanChangeCasesRoot))]
    void ChangePlantsRoot()
    {
        if (_ui.PickFolder("選擇廠別設定的存放位置") is not { } folder) return;
        _plantsRoot = Path.GetFullPath(folder);
        SaveSettings(_settings with { PlantsRoot = _plantsRoot });
        UpdateCasesRoot();
        RefreshPlants();
        Status = $"廠別設定的存放位置改為 {_plantsRoot}。已有的設定檔不會搬移。";
    }

    /// <summary>
    /// 舊的預設位置（#57 之前的 %LOCALAPPDATA%\LogTrace\Cases 與 Plants）還有資料時，詢問是否搬到目前的位置。
    /// 只處理仍使用預設位置的項目（設定中自行指定過位置的不動）。同意時逐項複製、核對後才刪除舊位置；
    /// 不同意時改為繼續使用舊位置，之後不再詢問，使用者可以自行變更位置。
    /// </summary>
    public void OfferRelocation(string oldCasesRoot, string oldPlantsRoot)
    {
        var items = new List<(string Label, string From, string To, Func<string, AppSettings> UseOld)>();
        if (_settings.CasesRoot is null && DataRelocation.HasData(oldCasesRoot) && !DataRelocation.SameFolder(oldCasesRoot, _library.Root))
            items.Add(("案件", oldCasesRoot, _library.Root, old => _settings with { CasesRoot = old }));
        if (_settings.PlantsRoot is null && DataRelocation.HasData(oldPlantsRoot) && !DataRelocation.SameFolder(oldPlantsRoot, _plantsRoot))
            items.Add(("廠別設定", oldPlantsRoot, _plantsRoot, old => _settings with { PlantsRoot = old }));
        if (items.Count == 0) return;

        var list = string.Join("\n", items.Select(i => $"・{i.Label}：{i.From} → {i.To}"));
        var driveOk = items.All(i => DriveMissing(i.To, "") is null);
        var move = driveOk && _ui.Confirm("搬移資料",
            $"預設存放位置已改為 D 槽（公司備份不包含 AppData\\Local，請自行備份 D 槽）。舊位置還有資料：\n{list}\n\n" +
            "要搬到新位置嗎？每個檔案複製並核對後，才會刪除舊位置的資料。選「否」會繼續使用舊位置。");
        if (!move)
        {
            foreach (var i in items) SaveSettings(i.UseOld(Path.GetFullPath(i.From)));
            ApplyRoots();
            Status = driveOk
                ? "繼續使用舊位置；可以在案件面板按「變更…」改到其他位置。"
                : "新位置所在的磁碟不存在，繼續使用舊位置；可以在案件面板按「變更…」改到其他位置。";
            return;
        }

        var report = new List<string>();
        foreach (var i in items)
        {
            var r = DataRelocation.Move(i.From, i.To);
            report.Add($"{i.Label}：搬移 {r.Moved.Count} 項"
                + (r.Skipped.Count > 0 ? $"；新位置已有同名項目、留在舊位置 {r.Skipped.Count} 項（{string.Join("、", r.Skipped)}）" : "")
                + (r.Failed.Count > 0 ? $"；失敗 {r.Failed.Count} 項（{string.Join("；", r.Failed.Select(f => $"{f.Name}：{f.Error}"))}）" : ""));
        }
        ApplyRoots();
        Status = string.Join("。", report) + "。";
    }

    void ApplyRoots()
    {
        _library = new CaseLibrary(_settings.CasesRoot ?? _defaultCasesRoot);
        _plantsRoot = Path.GetFullPath(_settings.PlantsRoot ?? _defaultPlantsRoot);
        UpdateCasesRoot();
        RefreshCases();
        RefreshPlants();
    }

    /// <summary>
    /// 重新列出廠別設定檔（例如在 Layout 編輯器中新增或改名之後）；保留原本的選擇。
    /// 沒有選擇（或原本的已不存在）時，選上次建立案件所用的廠別，再來是第一個廠別設定檔，都沒有才選內建預設（ADR-0002 第 7 點，#72）。
    /// </summary>
    public void RefreshPlants()
    {
        var current = SelectedPlant;
        var hadFiles = Plants.Count > 1; // 有設定檔時選了內建預設，視為刻意的選擇
        Plants.Clear();
        Plants.Add(PlantChoiceViewModel.BuiltIn);
        foreach (var path in new PlantConfigLibrary(_plantsRoot).List())
            Plants.Add(new PlantChoiceViewModel(Path.GetFileNameWithoutExtension(path), path));
        var keep = current is null ? null
            : current.Path is null ? (hadFiles ? PlantChoiceViewModel.BuiltIn : null)
            : FindPlant(current.Path);
        SelectedPlant = keep ?? FindPlant(_settings.LastPlant) ?? Plants.Skip(1).FirstOrDefault() ?? Plants[0];
        CheckNewerPlant();
    }

    PlantChoiceViewModel? FindPlant(string? path) =>
        path is null ? null : Plants.FirstOrDefault(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));

    // ---- 廠別設定的新版（ADR-0006 第 8 點） ----

    (PlantConfigDocument Document, string Path)? _newerPlant;
    int _dismissedRevision;

    /// <summary>目前案件的廠別設定有新版時的提示；沒有新版或選擇不套用時為 null。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyNewerPlantCommand), nameof(DismissNewerPlantCommand))]
    public partial string? NewerPlantNotice { get; private set; }

    /// <summary>檢查目前案件的廠別設定是否有新版（開啟案件、回到主畫面時）。</summary>
    void CheckNewerPlant()
    {
        _newerPlant = _case?.FindNewerPlant(new PlantConfigLibrary(_plantsRoot));
        NewerPlantNotice = _newerPlant is { } n && n.Document.Revision > _dismissedRevision
            ? $"廠別「{n.Document.Plant}」的設定有新版（修訂 {_case!.Info.Plant.Revision} → {n.Document.Revision}）。要套用到這個案件嗎？套用後會依新的設定重新解析事件。"
            : null;
    }

    bool CanAnswerNewerPlant() => NewerPlantNotice is not null && !IsBusy;

    /// <summary>套用新版：以新的設定重建事件、解析欄位與世界模型（稽核紀錄記下修訂號）。</summary>
    [RelayCommand(CanExecute = nameof(CanAnswerNewerPlant))]
    async Task ApplyNewerPlantAsync()
    {
        if (_newerPlant is not { } newer || _case is not { } c) return;
        StopIndexBuild(); // 案件內容將改變
        IsBusy = true;
        Status = "套用新版的廠別設定中…";
        try
        {
            await Task.Run(() => c.ApplyPlant(newer.Document, newer.Path));
            _masker = new TextMasker(c.Info.Plant.MaskPatterns);
            CurrentCasePlant = $"{c.Info.Plant.Name}（修訂 {c.Info.Plant.Revision}）";
            LoadKnowledge(); // 快照的來源路徑可能改變
            await LoadEventsAsync(c);
            Status = $"已套用廠別設定修訂 {c.Info.Plant.Revision}：{Events.Count:N0} 筆事件。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            Status = "套用失敗：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
            CheckNewerPlant();
        }
    }

    /// <summary>不套用：維持案件的快照；同一個修訂不再提示（有更新的修訂時再提示）。</summary>
    [RelayCommand(CanExecute = nameof(CanAnswerNewerPlant))]
    void DismissNewerPlant()
    {
        _dismissedRevision = _newerPlant?.Document.Revision ?? 0;
        NewerPlantNotice = null;
    }

    bool CanCreateCase() => !IsBusy && !string.IsNullOrWhiteSpace(NewCaseName) && SelectedPlant is not null;

    /// <summary>以所選的廠別建立案件；之後的匯入使用該廠別的模組順序、已知 LOG 種類與編碼設定。</summary>
    [RelayCommand(CanExecute = nameof(CanCreateCase))]
    void CreateCase()
    {
        try
        {
            var path = SelectedPlant!.Path;
            // 有廠別設定檔卻選內建預設：先確認，避免建出沒有 Layout 的案件（ADR-0002 第 7 點，#72）
            if (path is null && Plants.Count > 1 && !_ui.Confirm("建立案件",
                    "存放位置有廠別設定檔，但這個案件選了「內建預設」：案件不會有 Layout，回放無法顯示 Conv 與設備。\n\n仍要以內建預設建立嗎？"))
            {
                Status = "未建立案件。請在「廠別」選擇要使用的廠別設定。";
                return;
            }
            var doc = path is null ? null : PlantConfigFile.Load(path);
            var plant = doc?.ToPlantConfig() ?? PlantConfig.Default;
            CloseCurrent();
            var c = _library.Create(NewCaseName, plant, doc, path); // 保存廠別設定的快照（ADR-0006 第 8 點）
            SaveSettings(_settings with { LastPlant = path });
            SetCurrent(c);
            Status = $"已建立案件「{c.Info.Name}」（廠別：{plant.Name}）。請選擇要匯入的 LOG（資料夾、7z 或 zip）。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException
                                       or PlantConfigFormatException)
        {
            Status = "建立案件失敗：" + ex.Message;
        }
    }

    bool CanUseSelectedCase() => !IsBusy && SelectedCase is not null;

    /// <summary>格式較舊的案件：開啟前提示重建（ADR-0030 第 6 點）。</summary>
    bool ConfirmRebuild(CaseListItemViewModel item) => _ui.Confirm("重建案件資料庫",
        $"案件「{item.Name}」是較舊版本的程式建立的，資料庫格式與目前的程式不同，需要重建才能開啟。\n\n" +
        $"・舊的資料庫會先備份到 {CaseUpgrade.BackupFolder(_library.BackupsRoot, item.Folder)}（每個案件只保留最近一份）。\n" +
        "・依案件內保留的原始 LOG 重新解析事件；案件名稱、時間偏移量、廠別設定快照、匯入紀錄與稽核紀錄都保留。\n" +
        "・事件多時需要一些時間。重建失敗時案件維持原狀，下次開啟時再試。\n\n" +
        "要現在重建嗎？");

    [RelayCommand(CanExecute = nameof(CanUseSelectedCase))]
    async Task OpenSelectedCaseAsync()
    {
        var item = SelectedCase!;
        var folder = item.Folder;
        var notice = "";
        if (item.NeedsRebuild && !ConfirmRebuild(item)) return;
        CloseCurrent();
        IsBusy = true;
        Status = item.NeedsRebuild ? "重建案件資料庫中（依原始 LOG 重新解析）…" : "開啟案件中…";
        try
        {
            if (item.NeedsRebuild)
            {
                try
                {
                    var backup = await Task.Run(() => CaseUpgrade.Rebuild(folder, _library.BackupsRoot));
                    RefreshCases();
                    SelectedCase = Cases.FirstOrDefault(x => string.Equals(x.Folder, folder, StringComparison.OrdinalIgnoreCase));
                    notice = $"已重建案件資料庫，舊的資料庫備份在 {backup}。";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
                                               or Microsoft.Data.Sqlite.SqliteException or OperationCanceledException)
                {
                    // 失敗時 case.db 不變，案件仍標示需要重建，下次開啟時再試（ADR-0030 第 6 點，2026-11-27 使用者選 Q25）
                    Status = $"重建案件資料庫失敗，案件維持原狀（仍標示需要重建，下次開啟時再試）：{ex.Message}";
                    return;
                }
            }
            var c = await Task.Run(() => Case.Open(folder));
            SetCurrent(c);
            await LoadEventsAsync(c);
            Status = $"{notice}已開啟案件「{c.Info.Name}」：{Events.Count:N0} 筆事件。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            Status = "開啟案件失敗：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    bool CanCloseCase() => !IsBusy && CurrentCaseFolder is not null;

    /// <summary>關閉案件：之後可以安全地複製案件資料夾作為備份（ADR-0009 第 6 點）。</summary>
    [RelayCommand(CanExecute = nameof(CanCloseCase))]
    void CloseCase()
    {
        var name = CurrentCaseName;
        CloseCurrent();
        Status = $"已關閉案件「{name}」。現在可以複製案件資料夾作為備份。";
    }

    /// <summary>刪除案件（需確認）。只刪除案件中的複本，使用者原本的 LOG 不受影響（ADR-0009 第 6 點）。</summary>
    [RelayCommand(CanExecute = nameof(CanUseSelectedCase))]
    void DeleteSelectedCase()
    {
        var item = SelectedCase!;
        if (!_ui.Confirm("刪除案件",
                $"確定要刪除案件「{item.Name}」？\n\n位置：{item.Folder}\n\n" +
                "案件中的原始 LOG 複本、匯入紀錄都會刪除，無法復原。你原本的 LOG 檔案不受影響。"))
            return;
        try
        {
            if (string.Equals(CurrentCaseFolder, item.Folder, StringComparison.OrdinalIgnoreCase)) CloseCurrent();
            _library.Delete(item.Folder);
            SaveSettings(_settings.WithoutRecent(item.Folder));
            RefreshCases();
            Status = $"已刪除案件「{item.Name}」。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Status = "刪除案件失敗：" + ex.Message;
        }
    }

    bool CanOpenCaseFolder() => CurrentCaseFolder is not null;

    [RelayCommand(CanExecute = nameof(CanOpenCaseFolder))]
    void OpenCaseFolder() => _ui.OpenFolder(CurrentCaseFolder!);

    void SetCurrent(Case c)
    {
        _case = c;
        _masker = new TextMasker(c.Info.Plant.MaskPatterns);
        CurrentCaseName = c.Info.Name;
        CurrentCasePlant = c.Info.Plant.Revision == 0 ? c.Info.Plant.Name : $"{c.Info.Plant.Name}（修訂 {c.Info.Plant.Revision}）";
        CurrentCaseFolder = c.Folder;
        SaveSettings(_settings.WithRecent(c.Folder));
        _dismissedRevision = 0;
        CheckNewerPlant();
        ClearKnowledge();
        UpdateTimeTexts();
        RefreshCases();
        SelectedCase = Cases.FirstOrDefault(i => string.Equals(i.Folder, c.Folder, StringComparison.OrdinalIgnoreCase));
    }

    void CloseCurrent()
    {
        SelectedEvent = null;
        Events.Clear();
        _pages.Dispose();
        _pages = EventPages.Empty;
        _moduleOrder = [];
        ResetSearch();
        ElementChoices.Clear();
        Playback.Clear("請開啟案件。");
        ClearMoment();
        Modules.Clear();
        StopIndexBuild();
        IndexStatus = null;
        _case?.Dispose();
        _case = null;
        CurrentCaseName = null;
        CurrentCasePlant = null;
        CurrentCaseFolder = null;
        _newerPlant = null;
        NewerPlantNotice = null;
        _flowCase = null;
        _stalls = [];
        ClearKnowledge();
        UpdateTimeTexts();
        MemoryRelease.Compact(); // 歸還記憶體（ADR-0031 第 6 點）
    }

    // ---- 匯入的命令 ----

    bool CanImport() => !IsBusy && CurrentCaseFolder is not null && !string.IsNullOrWhiteSpace(ImportSource);

    /// <summary>
    /// 匯入（ADR-0002）：先準備（複製或解開、分類每個檔案），有內容衝突時讓使用者逐檔選擇，再套用並重新排序。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanImport))]
    async Task ImportAsync()
    {
        var c = _case!;
        var source = ImportSource.Trim();
        IsBusy = true;
        Status = "匯入中…";
        PreparedImport? prepared = null;
        using var cts = _importCts = new CancellationTokenSource();
        using var guard = MemoryGuard.Watch(SystemMemory, MemoryThresholdBytes, cts); // ADR-0031 第 4 點
        try
        {
            prepared = await Task.Run(() => c.PrepareImport(source, cts.Token));
            IReadOnlySet<string> useNew = new HashSet<string>();
            if (prepared.Conflicts.Count > 0)
            {
                if (_ui.ResolveConflicts(prepared.Conflicts) is not { } chosen)
                {
                    Status = "已取消匯入，案件沒有變更。";
                    return;
                }
                useNew = chosen;
            }
            var p = prepared;
            StopIndexBuild(); // 案件內容將改變
            var result = await Task.Run(() => c.ApplyImport(p, useNew, cts.Token));
            await LoadEventsAsync(c);
            Status = Summarize(result);
            if (await CollectFlowsAsync() is { Length: > 0 } flows) Status += flows; // ADR-0024：匯入後自動計入正常流程樣本
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or PlatformNotSupportedException or SevenZip.SevenZipException)
        {
            Status = "匯入失敗：" + ex.Message;
        }
        catch (OperationCanceledException)
        {
            // 匯入只在最後一次寫入案件資料庫，中途停止時案件維持匯入前的狀態
            Status = (guard.Tripped ? guard.Describe("匯入") : "已停止匯入。") + "案件維持匯入前的狀態。";
            if (_case == c) StartIndexBuild(c);
        }
        finally
        {
            _importCts = null;
            prepared?.Dispose();
            IsBusy = false;
        }
    }

    static string Summarize(ImportResult r)
    {
        var parts = new List<string> { $"新增 {r.NewFiles}" };
        if (r.IdenticalFiles > 0) parts.Add($"相同略過 {r.IdenticalFiles}");
        if (r.ExtendedFiles > 0) parts.Add($"改用較完整的新檔 {r.ExtendedFiles}");
        if (r.ConflictsUsedNew > 0) parts.Add($"衝突改用新檔 {r.ConflictsUsedNew}");
        if (r.ConflictsKeptOld > 0) parts.Add($"衝突保留舊檔 {r.ConflictsKeptOld}");
        return $"已匯入 {r.FileCount} 個檔案（{string.Join("、", parts)}）；案件共 {r.EventCount:N0} 筆事件，耗時 {r.Elapsed.TotalSeconds:N1} 秒。"
            + (r.UnparsableFileCount == 0 ? "" : $"無法解析的檔案 {r.UnparsableFileCount} 個（沒有產生事件）。");
    }

    async Task LoadEventsAsync(Case c)
    {
        var (modules, index, choices) = await Task.Run(() => (LoadModules(c), c.LoadEventIndex(), c.GetLoggersAndLevels()));
        SelectedEvent = null;
        Events.Clear();
        _pages.Dispose();
        _pages = new EventPages(index, c.OpenEventReader());
        Modules.Clear();
        foreach (var m in modules) Modules.Add(m);
        _moduleOrder = modules;
        LoadSearchChoices(choices, modules);
        Events.Load(index, Row);
        var doc = FindPlantDocument(c);
        LoadElementChoices(doc);
        await LoadPlaybackAsync(c, doc, index);
        SelectedEvent = Events.Count > 0 ? Events[0] : null;
        SearchCommand.NotifyCanExecuteChanged();
        StartIndexBuild(c); // 全文索引在背景建立（ADR-0011 第 4 點）
    }

    /// <summary>建立世界模型（開啟案件時在記憶體中建立快照）並載入 Layout 回放。</summary>
    async Task LoadPlaybackAsync(Case c, PlantConfigDocument? doc, EventIndex index)
    {
        _flowCase = null;
        _stalls = [];
        _findings.Clear();
        var effects = await Task.Run(() => c.GetEffects());
        var changes = effects.Select(e => e.Sequence).ToList();
        var gaps = await Task.Run(() => LogGaps.Find(index, doc?.GapThresholds)); // FR-037（#84）
        if (doc is null)
        {
            Playback.Clear(c.Info.Plant.Revision == 0
                ? "這個案件使用內建預設的廠別設定，沒有 Layout。請在 Layout 編輯器建立廠別設定，並以它建立案件。"
                : $"找不到廠別「{c.Info.Plant.Name}」的設定檔，無法顯示 Layout。");
            LoadMoment(changes, [], gaps);
            return;
        }
        var presence = c.Info.Plant.PresenceSignal;
        var model = await Task.Run(() => new WorldModel(effects, doc.Layout, presence));
        // 可能卡住（推估，ADR-0005 第 5 點 2026-11-16 補充，#142）
        var stalls = index.Count == 0 ? [] : await Task.Run(() =>
            Stalls.Find(model, index.TimeOf, index.TimeAt(index.Count - 1), doc.EffectiveStallThresholdSeconds, gaps));
        // 正常流程比對（ADR-0024）：事件的時間、模組與來源檔雜湊（派送事件所在檔案的 sha256，#192）
        _stalls = stalls;
        _flowCase = await Task.Run(() =>
        {
            var hashes = c.GetFiles().Where(f => f.Active).GroupBy(f => f.RelativePath, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last().Sha256, StringComparer.Ordinal);
            return new LogTrace.Engine.Flows.FlowCase(model,
                index.TimeOf,
                s => index.IndexOf(s) is var i and >= 0 ? index.ModuleAt(i) : null,
                s => index.IndexOf(s) is var i and >= 0 && hashes.TryGetValue(index.PathAt(i), out var h) ? h : null,
                stalls, gaps);
        });
        var hasStateRules = c.Info.Plant.ParseRules.Any(r => r.Effect is { } e && e != EffectKinds.Signal);
        var pages = _pages;
        Playback.Load(model, doc.Layout, index.TimeOf, s => index.IndexOf(s) is var i and >= 0 ? pages.Get(i) : null,
            hasStateRules, doc.StationModeNames, stalls);
        var names = doc.Layout.Elements.ToDictionary(e => e.Id, e => e.Name ?? e.Id);
        // 時間軸的異常時段：警報，以及 BCR 讀取失敗（到下一次讀到或手動輸入，ADR-0027）
        var periods = model.AlarmPeriods().Select(a => ($"{names.GetValueOrDefault(a.ElementId, a.ElementId)} {a.Code}", a.StartSequence, a.EndSequence))
            .Concat(model.BcrFailurePeriods().Select(b => ($"{names.GetValueOrDefault(b.ElementId, b.ElementId)} 讀取失敗{(b.Code is null ? "" : " " + b.Code)}", b.StartSequence, b.EndSequence)))
            .OrderBy(p => p.Item2).ToList();
        LoadMoment(changes, periods, gaps, stalls);
    }

    /// <summary>案件中出現的模組，依廠別設定的模組順序。</summary>
    static List<string> LoadModules(Case c)
    {
        var order = c.Info.Plant.ModuleOrder.ToList();
        return c.GetFiles().Where(f => f.Active).Select(f => f.Module).Distinct(StringComparer.Ordinal)
            .OrderBy(m => order.Contains(m) ? order.IndexOf(m) : order.Count).ThenBy(m => m, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>開啟 Layout 編輯器，編輯廠別設定檔（ADR-0006）。</summary>
    [RelayCommand]
    void OpenLayoutEditor() => _ui.ShowLayoutEditor(new Layout.LayoutEditorViewModel(new PlantConfigLibrary(_plantsRoot), _ui, _library,
        _settings.EditorFloorView, view => SaveSettings(_settings with { EditorFloorView = view })));

    /// <summary>開啟「多廠共用」視窗（ADR-0023 第 3 點，#169）：共用條目在 Knowledge\shared\，來源對照在 Plants 旁的 shared-sources\。</summary>
    [RelayCommand]
    void OpenSharedIncidents()
    {
        var dataRoot = Path.GetDirectoryName(_plantsRoot) ?? _plantsRoot;
        _ui.ShowSharedIncidents(new Incidents.SharedIncidentsViewModel(new PlantConfigLibrary(_plantsRoot), KnowledgeRoot,
            Path.Combine(dataRoot, LogTrace.Engine.Incidents.SharedIncidents.SourcesFolder), Embedder, _ui.Confirm));
    }

    [RelayCommand]
    async Task BrowseImportFolderAsync()
    {
        if (_ui.PickFolder("選擇要匯入的 LOG 資料夾") is { } folder) await ImportPickedAsync(folder);
    }

    [RelayCommand]
    async Task BrowseImportArchiveAsync()
    {
        if (_ui.PickArchive("選擇要匯入的 LOG 壓縮檔（7z 或 zip）") is { } file) await ImportPickedAsync(file);
    }

    /// <summary>
    /// 瀏覽選好匯入來源後直接匯入，不需要再按「匯入」（#270）。不能匯入時只填入路徑並提示；
    /// 「匯入」按鈕保留給直接輸入或貼上的路徑、重新匯入同一個來源。
    /// </summary>
    async Task ImportPickedAsync(string source)
    {
        ImportSource = source;
        if (ImportCommand.CanExecute(null)) await ImportCommand.ExecuteAsync(null);
        else Status = CurrentCaseFolder is null
            ? "已選好匯入來源；請先建立或開啟案件，再按「匯入」。"
            : "已選好匯入來源；目前的工作完成後請按「匯入」。";
    }

    public void Dispose()
    {
        StopIndexBuild();
        _pages.Dispose();
        _case?.Dispose();
    }
}
