using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogTrace.Engine.Events;
using LogTrace.Engine.Search;

namespace LogTrace.Workspace;

/// <summary>可以勾選的項目（模組、Logger、等級、旗標）。</summary>
public sealed partial class SelectableItem(string name, string label) : ObservableObject
{
    public string Name { get; } = name;
    public string Label { get; } = label;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>
/// 搜尋（ADR-0010）：三個輸入框、篩選條件、兩種結果模式、符合筆數與醒目標示、最近的搜尋。
/// 按「搜尋」才查詢；已建好全文索引的日期依規則用索引，其餘掃描（ADR-0011 第 6 點）。搜尋時顯示進度，可以取消。
/// 邊找邊顯示（ADR-0031 第 2 點）：引擎每完成一批就送出，畫面最多每 0.5 秒整批更新；取消時保留已找到的結果。
/// </summary>
public sealed partial class MainViewModel
{
    const string TimeFormat = "yyyy-MM-dd HH:mm:ss.ffff";

    /// <summary>搜尋途中整批更新畫面的間隔（ADR-0031 第 2 點：最多每 0.5 秒）。</summary>
    public TimeSpan SearchRefreshInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>符合的事件的位置（位元集合，判斷一列是否符合）。</summary>
    PositionSet _matchSet = PositionSet.Empty;

    /// <summary>符合的事件在 <see cref="EventIndex"/> 中的位置（遞增）。</summary>
    int[] _matchPositions = [];
    SearchQuery? _lastQuery;

    [ObservableProperty]
    public partial string SearchAllOf { get; set; } = "";

    [ObservableProperty]
    public partial string SearchAnyOf { get; set; } = "";

    [ObservableProperty]
    public partial string SearchNoneOf { get; set; } = "";

    [ObservableProperty]
    public partial bool SearchCaseSensitive { get; set; }

    /// <summary>正規表示式（進階選項，預設關閉）：三個輸入框中的每個關鍵字都是正規表示式。</summary>
    [ObservableProperty]
    public partial bool SearchRegex { get; set; }

    CancellationTokenSource? _searchCts;

    /// <summary>搜尋中（可以取消）。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelSearchCommand))]
    public partial bool IsSearching { get; private set; }

    /// <summary>搜尋的進度（0～1）。</summary>
    [ObservableProperty]
    public partial double SearchProgress { get; private set; }

    bool CanCancelSearch() => IsSearching;

    /// <summary>取消搜尋；之前的結果維持不變。</summary>
    [RelayCommand(CanExecute = nameof(CanCancelSearch))]
    void CancelSearch() => _searchCts?.Cancel();

    /// <summary>時間區間（含起點、不含終點），格式 yyyy-MM-dd HH:mm:ss（可以省略時間或小數）；空白表示不限。</summary>
    [ObservableProperty]
    public partial string SearchFrom { get; set; } = "";

    [ObservableProperty]
    public partial string SearchTo { get; set; } = "";

    public ObservableCollection<SelectableItem> ModuleChoices { get; } = [];
    public ObservableCollection<SelectableItem> LoggerChoices { get; } = [];
    public ObservableCollection<SelectableItem> LevelChoices { get; } = [];
    public ObservableCollection<SelectableItem> FlagChoices { get; } =
        new(FlagInfo.All.Select(f => new SelectableItem(((int)f.Flag).ToString(CultureInfo.InvariantCulture), $"{f.Glyph} {f.Name}")));

    // 解析欄位（#23）
    public IReadOnlyList<FieldFilterOption> FilterOptions => FieldFilterOption.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsElementFilter), nameof(IsValueFilter))]
    public partial FieldFilterOption SelectedFilter { get; set; } = FieldFilterOption.All[0];

    public bool IsElementFilter => SelectedFilter.Kind == FieldFilterKind.Element;
    public bool IsValueFilter => SelectedFilter.Kind is FieldFilterKind.Command or FieldFilterKind.Pallet or FieldFilterKind.Bin;

    /// <summary>命令、棧板、桶編號。</summary>
    [ObservableProperty]
    public partial string FilterValue { get; set; } = "";

    /// <summary>目前案件所屬廠別的 Layout 中，有別名的元素。</summary>
    public ObservableCollection<ElementChoiceViewModel> ElementChoices { get; } = [];

    [ObservableProperty]
    public partial ElementChoiceViewModel? SelectedFilterElement { get; set; }

    /// <summary>false＝只顯示符合的事件（預設）；true＝顯示全部事件並標示符合的（ADR-0010 第 4 點）。</summary>
    [ObservableProperty]
    public partial bool ShowAllWithMarks { get; set; }

    /// <summary>搜尋結果的說明（符合筆數、耗時）；沒有搜尋時為 null。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearSearchCommand), nameof(NextMatchCommand), nameof(PreviousMatchCommand))]
    public partial string? SearchStatus { get; private set; }

    [ObservableProperty]
    public partial long MatchCount { get; private set; }

    /// <summary>最近的搜尋（最多 20 次，依使用者保存）。</summary>
    public ObservableCollection<SavedSearch> RecentSearches { get; } = [];

    /// <summary>選擇一筆最近的搜尋：把條件填回輸入框（不會立即查詢）。</summary>
    [ObservableProperty]
    public partial SavedSearch? SelectedRecentSearch { get; set; }

    partial void OnSelectedRecentSearchChanged(SavedSearch? value)
    {
        if (value is null) return;
        (SearchAllOf, SearchAnyOf, SearchNoneOf, SearchCaseSensitive, SearchRegex, SearchFrom, SearchTo) =
            (value.AllOf, value.AnyOf, value.NoneOf, value.CaseSensitive, value.Regex, value.From, value.To);
        foreach (var m in ModuleChoices) m.IsSelected = value.Modules.Contains(m.Name);
        foreach (var l in LoggerChoices) l.IsSelected = value.Loggers.Contains(l.Name);
        foreach (var l in LevelChoices) l.IsSelected = value.Levels.Contains(l.Name);
        foreach (var f in FlagChoices) f.IsSelected = (value.Flags & int.Parse(f.Name, CultureInfo.InvariantCulture)) != 0;
        SelectedFilter = FieldFilterOption.Of(value.FieldKind);
        FilterValue = value.FieldKind == FieldFilterKind.Element ? "" : value.FieldValue;
        SelectedFilterElement = ElementChoices.FirstOrDefault(e => e.Name == value.FieldValue);
    }

    partial void OnShowAllWithMarksChanged(bool value)
    {
        if (_lastQuery is not null) ShowSearchResult();
    }

    void LoadRecentSearches()
    {
        RecentSearches.Clear();
        foreach (var s in _settings.RecentSearches) RecentSearches.Add(s);
    }

    /// <summary>開啟案件後，列出案件中有的模組、Logger、等級。</summary>
    void LoadSearchChoices((IReadOnlyList<string> Loggers, IReadOnlyList<string> Levels) choices, IReadOnlyList<string> modules)
    {
        void Fill(ObservableCollection<SelectableItem> target, IEnumerable<string> names)
        {
            target.Clear();
            foreach (var n in names) target.Add(new SelectableItem(n, n));
        }
        Fill(ModuleChoices, modules);
        Fill(LoggerChoices, choices.Loggers);
        Fill(LevelChoices, choices.Levels);
        ResetSearch();
    }

    void ResetSearch()
    {
        _matchSet = PositionSet.Empty;
        _matchPositions = [];
        _lastQuery = null;
        MatchCount = 0;
        SearchStatus = null;
        FocusedElement = null;
        Timeline.SetSearchMatches(_matchPositions);
        RefreshMatches();
    }

    /// <summary>依目前的搜尋結果設定一列的醒目標示（列在顯示時才建立，醒目標示也在這時才計算，ADR-0031）。</summary>
    void Decorate(EventRowViewModel row, int position)
    {
        row.IsMatch = _matchSet.Contains(position);
        row.Highlights = row.IsMatch && _lastQuery is { } q ? q.FindMatches(row.Event.Message) : [];
    }

    void Decorate(EventRowViewModel row) => Decorate(row, Index.IndexOf(row.Sequence));

    /// <summary>搜尋結果改變後：畫面重新讀取各列，選取中的列就地更新。</summary>
    void RefreshMatches()
    {
        ChangeEventList(Events.Refresh, selectFirst: false);
        if (SelectedEvent is { } selected)
        {
            Decorate(selected);
            OnPropertyChanged(nameof(SelectedDetail));
            OnPropertyChanged(nameof(SelectedDetailSegments));
        }
    }

    static bool TryParseTime(string text, out DateTime? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        string[] formats = ["yyyy-MM-dd HH:mm:ss.ffff", "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd"];
        if (!DateTime.TryParseExact(text.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return false;
        value = t;
        return true;
    }

    bool CanSearch() => _case is not null && !IsBusy;

    /// <summary>依目前的條件搜尋（ADR-0010）。結果依時間排序，與事件清單相同。</summary>
    [RelayCommand(CanExecute = nameof(CanSearch))]
    async Task SearchAsync()
    {
        if (!TryParseTime(SearchFrom, out var from) || !TryParseTime(SearchTo, out var to))
        {
            SearchStatus = "時間的格式不對，請用 yyyy-MM-dd HH:mm:ss（例如 2030-01-07 08:00:00）。";
            return;
        }
        IReadOnlyList<string> fieldValues = SelectedFilter.Kind switch
        {
            FieldFilterKind.Element => SelectedFilterElement?.Aliases ?? [],
            FieldFilterKind.None => [],
            _ => string.IsNullOrWhiteSpace(FilterValue) ? [] : [FilterValue.Trim()],
        };
        var query = new SearchQuery
        {
            AllOf = SearchAllOf, AnyOf = SearchAnyOf, NoneOf = SearchNoneOf, CaseSensitive = SearchCaseSensitive, Regex = SearchRegex,
            From = from, To = to,
            Modules = ModuleChoices.Where(m => m.IsSelected).Select(m => m.Name).ToList(),
            Loggers = LoggerChoices.Where(m => m.IsSelected).Select(m => m.Name).ToList(),
            Levels = LevelChoices.Where(m => m.IsSelected).Select(m => m.Name).ToList(),
            Flags = FlagChoices.Where(f => f.IsSelected).Aggregate(EventFlags.None, (a, f) => a | (EventFlags)int.Parse(f.Name, CultureInfo.InvariantCulture)),
            FieldKinds = fieldValues.Count > 0 ? SelectedFilter.FieldKinds : [],
            FieldValues = fieldValues,
        };
        if (SelectedFilter.Kind != FieldFilterKind.None && fieldValues.Count == 0)
        {
            SearchStatus = SelectedFilter.Kind == FieldFilterKind.Element ? "請選擇 Layout 元素。" : $"請輸入{SelectedFilter.Label}。";
            return;
        }

        if (query.Validate() is { } error)
        {
            SearchStatus = error;
            return;
        }

        var c = _case!;
        var index = Index;
        using var cts = _searchCts = new CancellationTokenSource();
        using var guard = MemoryGuard.Watch(SystemMemory, MemoryThresholdBytes, cts); // ADR-0031 第 4 點
        IsBusy = true;
        IsSearching = true;
        SearchProgress = 0;
        SearchStatus = "搜尋中…";

        // 邊找邊顯示（ADR-0031 第 2 點）：引擎在背景執行緒送出每一批（序號轉成位置），畫面依間隔整批合併
        var pending = new ConcurrentQueue<int[]>();
        SearchBatch? latest = null;
        var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnBatch(SearchBatch b)
        {
            var positions = new int[b.Sequences.Count];
            int n = 0;
            foreach (var seq in b.Sequences)
                if (index.IndexOf(seq) is var p and >= 0) positions[n++] = p;
            Array.Resize(ref positions, n);
            pending.Enqueue(positions);
            Volatile.Write(ref latest, b);
            firstArrived.TrySetResult();
        }
        bool started = false;
        void Apply()
        {
            var batches = new List<int[]>();
            while (pending.TryDequeue(out var b)) batches.Add(b);
            if (!started)
            {
                // 第一批到達時（或結束、取消時）才換成這次的結果
                if (batches.Count == 0) return;
                started = true;
                _matchSet = new PositionSet(index.Count);
                _matchPositions = [];
                _lastQuery = query;
                FocusedElement = null;
            }
            if (Volatile.Read(ref latest) is { } l)
            {
                SearchProgress = l.Fraction;
                SearchStatus = $"已找到 {_matchPositions.Length + batches.Sum(b => b.Length):N0} 筆，搜尋中…（{l.DaysDone}／{l.DaysTotal} 天）";
            }
            if (batches.Count == 0) return;
            foreach (var b in batches)
                foreach (var p in b) _matchSet.Add(p);
            _matchPositions = Merge(_matchPositions, batches);
            MatchCount = _matchPositions.Length;
            ShowSearchResult();
            RefreshMatches();
            Timeline.SetSearchMatches(_matchPositions);
        }
        void StartEmpty()
        {
            if (started) return;
            pending.Enqueue([]);
            Apply();
        }

        try
        {
            var clock = Stopwatch.StartNew();
            var search = Task.Run(() => c.Search(query, SearchPath.Auto, OnBatch, cts.Token));
            // 第一批一到就顯示（不等更新間隔，#238 使用者決定）；之後每隔 SearchRefreshInterval 整批更新
            while (true)
            {
                var tick = started ? Task.Delay(SearchRefreshInterval) : Task.WhenAny(Task.Delay(SearchRefreshInterval), firstArrived.Task);
                if (await Task.WhenAny(search, tick) == search) break;
                Apply();
            }
            SearchOutcome outcome;
            try
            {
                outcome = await search;
            }
            catch (OperationCanceledException)
            {
                // 取消（或記憶體不足）：保留這次已找到的結果，還沒找到任何一筆時清單為空（使用者決定）
                Apply();
                StartEmpty();
                var why = guard.Tripped ? guard.Describe("搜尋") : "已取消搜尋。";
                SearchStatus = $"{why}以下是已找到的 {MatchCount:N0} 筆。";
                return;
            }
            catch (ArgumentException ex)
            {
                Apply();
                SearchStatus = started ? $"{ex.Message}以下是已找到的 {MatchCount:N0} 筆。" : ex.Message;
                return;
            }
            clock.Stop();
            Apply();
            StartEmpty();
            SearchProgress = 1;
            var how = outcome.ByFields ? "先以解析欄位縮小範圍"
                : outcome.IndexedDays == 0 ? "掃描" : outcome.ScannedDays == 0 ? "全文索引" : $"全文索引 {outcome.IndexedDays} 天、掃描 {outcome.ScannedDays} 天";
            SearchStatus = $"符合 {MatchCount:N0} 筆（共 {Index.Count:N0} 筆，{clock.Elapsed.TotalSeconds:N2} 秒，{how}）";
            Remember(query);
        }
        finally
        {
            _searchCts = null;
            IsSearching = false;
            IsBusy = false;
        }
    }

    /// <summary>把遞增的 existing 與幾批遞增的位置合併成一個遞增陣列。</summary>
    static int[] Merge(int[] existing, List<int[]> batches)
    {
        var incoming = batches.Count == 1 ? batches[0] : batches.SelectMany(b => b).Order().ToArray();
        if (incoming.Length == 0) return existing;
        if (existing.Length == 0) return incoming;
        var merged = new int[existing.Length + incoming.Length];
        int i = 0, j = 0, k = 0;
        while (i < existing.Length && j < incoming.Length)
            merged[k++] = existing[i] <= incoming[j] ? existing[i++] : incoming[j++];
        while (i < existing.Length) merged[k++] = existing[i++];
        while (j < incoming.Length) merged[k++] = incoming[j++];
        return merged;
    }

    void Remember(SearchQuery q)
    {
        var saved = new SavedSearch
        {
            AllOf = q.AllOf, AnyOf = q.AnyOf, NoneOf = q.NoneOf, CaseSensitive = q.CaseSensitive, Regex = q.Regex,
            From = SearchFrom.Trim(), To = SearchTo.Trim(),
            Modules = q.Modules, Loggers = q.Loggers, Levels = q.Levels, Flags = (int)q.Flags,
            FieldKind = SelectedFilter.Kind,
            FieldValue = SelectedFilter.Kind == FieldFilterKind.Element ? SelectedFilterElement?.Name ?? "" : FilterValue.Trim(),
        };
        SaveSettings(_settings.WithSearch(saved));
        LoadRecentSearches();
    }

    /// <summary>依結果模式顯示：只顯示符合的，或顯示全部並標示符合的。選取的事件仍在清單中時保持選取。</summary>
    void ShowSearchResult()
    {
        ChangeEventList(() =>
        {
            if (ShowAllWithMarks) Events.ShowAll();
            else Events.Show(_matchPositions);
        });
    }

    /// <summary>暫時取消選取中（選回同一筆事件，不必重新讀取詳細資訊；畫面也不必捲動到它）。</summary>
    public bool IsRestoringSelection { get; private set; }

    /// <summary>
    /// 整批更新事件清單（ADR-0031，#238）：選取的事件仍在清單中時選回它，否則選第一筆（selectFirst 為 false 且原本沒有選取時維持不選）。
    /// WPF 整批更新時（Selector.LocateSelectedItems）若選取的事件位置改變，會從第一列逐筆讀到它；
    /// 選取的事件在第 30 萬列附近時畫面要停 1～2 秒。所以先暫時取消選取、更新後再選回（以二分搜尋找位置）。
    /// 以 SelectedItem 選回時 WPF 不記住位置，下一次整批更新又要從頭找，所以每一處整批更新都要經過這裡。
    /// </summary>
    void ChangeEventList(Action change, bool selectFirst = true)
    {
        var keep = SelectedEvent;
        if (keep is not null) Quietly(() => SelectedEvent = null);
        change();
        if (keep is not null && Events.ContainsSequence(keep.Sequence)) Quietly(() => SelectedEvent = keep);
        else if (keep is not null || selectFirst) SelectedEvent = Events.Count > 0 ? Events[0] : null;

        void Quietly(Action set)
        {
            IsRestoringSelection = true;
            try { set(); }
            finally { IsRestoringSelection = false; }
        }
    }

    bool CanClearSearch() => SearchStatus is not null;

    /// <summary>清除搜尋：顯示全部事件、取消醒目標示。輸入框的內容保留。</summary>
    [RelayCommand(CanExecute = nameof(CanClearSearch))]
    void ClearSearch()
    {
        ResetSearch();
        ChangeEventList(Events.ShowAll);
    }

    bool CanMoveMatch() => _lastQuery is not null && MatchCount > 0;

    /// <summary>下一筆符合的事件（Ctrl＋→，ADR-0008 第 1 點）。</summary>
    [RelayCommand(CanExecute = nameof(CanMoveMatch))]
    void NextMatch() => MoveMatch(+1);

    /// <summary>上一筆符合的事件（Ctrl＋←）。</summary>
    [RelayCommand(CanExecute = nameof(CanMoveMatch))]
    void PreviousMatch() => MoveMatch(-1);

    void MoveMatch(int direction)
    {
        // 符合的事件在兩種結果模式下都在清單中；依選取事件的位置找下一筆／上一筆符合的
        int current = SelectedEvent is { } s ? Index.IndexOf(s.Sequence) : (direction > 0 ? -1 : int.MaxValue);
        int i = Array.BinarySearch(_matchPositions, current);
        int next = i >= 0 ? i + direction : direction > 0 ? ~i : ~i - 1;
        if (next >= 0 && next < _matchPositions.Length) SelectedEvent = Row(_matchPositions[next]);
    }

    // ---- 個人資料遮罩（ADR-0009 第 1 點） ----

    /// <summary>選取的事件含有遮罩的個人資料（電話號碼）。</summary>
    public bool SelectedHasMasked => SelectedEvent is { } r && _masker.HasMatches(r.Event.Message);

    /// <summary>暫時顯示選取事件的完整電話號碼（點一下才顯示；換一筆事件就恢復遮罩）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDetail), nameof(SelectedDetailSegments))]
    public partial bool RevealSensitive { get; set; }

    partial void OnRevealSensitiveChanged(bool value) => UpdateRawLog(SelectedEvent);

    [RelayCommand]
    void ToggleReveal() => RevealSensitive = !RevealSensitive;

    string Display(string text) => RevealSensitive ? EventRowViewModel.DisplayText(text) : _masker.Mask(EventRowViewModel.DisplayText(text));
}
