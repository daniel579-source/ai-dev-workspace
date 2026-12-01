using LogTrace.Engine.Events;
using LogTrace.Engine.Playback;

namespace LogTrace.Workspace.Playback;

/// <summary>時間軸細部的一個刻度。</summary>
/// <param name="Fraction">在細部視窗中的位置（0～1）。</param>
/// <param name="IsChange">狀態變化（長刻度）；其他事件為短刻度。</param>
/// <param name="ModuleIndex">模組在案件模組順序中的位置（決定顏色）。</param>
public readonly record struct TimelineTick(double Fraction, bool IsChange, int ModuleIndex);

/// <summary>時間軸總覽上的一段警報期間（位置為 0～1）；Stalled 為「可能卡住（推估）」的時段（和警報同一列，以不同顏色區分，#142）。</summary>
public readonly record struct TimelineSpan(double From, double To, string Label, bool NeverReset, bool Stalled = false);

/// <summary>時間軸總覽上，一個模組沒有 LOG 的時段（位置為 0～1；Row 為模組的列）。</summary>
public readonly record struct TimelineGap(int Row, double From, double To, LogGap Gap);

/// <summary>
/// 時間軸（ADR-0008 第 3 點）。
/// <list type="bullet">
/// <item>總覽：整個案件的事件密度、警報期間（沒有復歸時延伸到案件結束）、時間不確定的位置、搜尋符合的位置、
/// 各模組沒有 LOG 的時段（每個模組一列，#84）。</item>
/// <item>細部：目前時刻前後 30 秒；狀態變化為長刻度、其他事件為短刻度，顏色代表模組。</item>
/// </list>
/// 位置一律以 0～1 表示，畫面依寬度換算；點擊或拖曳時把位置換回時間。資料改變時觸發 Changed。
/// </summary>
public sealed class TimelineViewModel
{
    /// <summary>總覽的事件密度分格數。</summary>
    public const int DensityBins = 240;

    /// <summary>總覽上標記位置的解析度：同一格內的標記只畫一條（ADR-0031：十幾萬筆搜尋結果時逐筆畫線會讓畫面停住）。</summary>
    public const int MarkResolution = 4096;

    /// <summary>細部顯示目前時刻前後幾秒。</summary>
    public static readonly TimeSpan DetailHalfWidth = TimeSpan.FromSeconds(30);

    EventIndex _index = EventIndex.Empty;
    Dictionary<string, int> _moduleIndex = new(StringComparer.Ordinal);
    HashSet<long> _changes = [];

    public event EventHandler? Changed;

    public bool HasData => _index.Count > 0;
    public DateTime Start { get; private set; }
    public DateTime End { get; private set; }

    /// <summary>事件密度（每格的事件數除以最多的一格，0～1）。</summary>
    public IReadOnlyList<double> Density { get; private set; } = [];

    public IReadOnlyList<TimelineSpan> AlarmSpans { get; private set; } = [];

    /// <summary>時間不確定的位置：時間倒退、時間無效（時間為沿用）的事件。</summary>
    public IReadOnlyList<double> UncertainMarks { get; private set; } = [];

    /// <summary>搜尋符合的位置（與搜尋結果一致）。</summary>
    public IReadOnlyList<double> SearchMarks { get; private set; } = [];

    /// <summary>沒有 LOG 的時段的列（模組，依案件的模組順序）。</summary>
    public IReadOnlyList<string> GapRows { get; private set; } = [];

    /// <summary>各模組沒有 LOG 的時段（FR-037）。</summary>
    public IReadOnlyList<TimelineGap> Gaps { get; private set; } = [];

    /// <summary>可能卡住（推估）的時段，含與沒有 LOG 重疊而不判定的（滑鼠提示用，#142）。</summary>
    public IReadOnlyList<Stall> Stalls { get; private set; } = [];

    /// <summary>目前時刻在總覽上的位置。</summary>
    public double Cursor { get; private set; }

    public DateTime Current { get; private set; }

    public IReadOnlyList<TimelineTick> DetailTicks { get; private set; } = [];

    public void Clear()
    {
        _index = EventIndex.Empty;
        Density = [];
        AlarmSpans = [];
        UncertainMarks = [];
        SearchMarks = [];
        DetailTicks = [];
        GapRows = [];
        Gaps = [];
        Stalls = [];
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <param name="index">依事件序號（時間）排列的所有事件（精簡資料，ADR-0031）。</param>
    /// <param name="changes">會改變狀態的事件序號。</param>
    /// <param name="alarms">警報期間（開始與結束的事件序號；沒有復歸時結束為 null）。</param>
    /// <param name="modules">案件的模組（依模組順序），每個模組一列。</param>
    /// <param name="gaps">沒有 LOG 的時段（LogGaps.Find）。</param>
    /// <param name="stalls">可能卡住的時段（Stalls.Find）；與沒有 LOG 重疊的不畫，只在滑鼠提示中說明。</param>
    public void Load(EventIndex index, IEnumerable<long> changes,
        IEnumerable<(string Label, long Start, long? End)> alarms,
        IReadOnlyList<string>? modules = null, IEnumerable<LogGap>? gaps = null, IEnumerable<Stall>? stalls = null)
    {
        _index = index;
        _changes = changes.ToHashSet();
        _moduleIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int m = 0; m < (modules?.Count ?? 0); m++) _moduleIndex.TryAdd(modules![m], m);
        if (index.Count == 0)
        {
            Clear();
            return;
        }
        Start = index.TimeAt(0);
        End = index.TimeAt(index.Count - 1);

        var bins = new int[DensityBins];
        for (int i = 0; i < index.Count; i++) bins[Math.Min(DensityBins - 1, (int)(FractionOf(index.TimeAt(i)) * DensityBins))]++;
        int max = Math.Max(1, bins.Max());
        Density = bins.Select(b => (double)b / max).ToList();

        AlarmSpans = alarms
            .Where(a => index.TimeOf(a.Start) is not null)
            .Select(a => new TimelineSpan(FractionOf(index.TimeOf(a.Start)!.Value),
                a.End is { } e && index.TimeOf(e) is { } end ? FractionOf(end) : 1.0, a.Label, a.End is null))
            .ToList();
        Stalls = (stalls ?? []).ToList();
        AlarmSpans = [.. AlarmSpans, .. Stalls.Where(s => !s.OverlapsNoLog)
            .Select(s => new TimelineSpan(FractionOf(s.From), FractionOf(s.To), "可能卡住（推估）：" + s.Reason, false, Stalled: true))];
        UncertainMarks = Marks(Enumerable.Range(0, index.Count).Where(i => (index.FlagsAt(i) & (EventFlags.TimeBackward | EventFlags.TimeInvalid)) != 0)
            .Select(i => FractionOf(index.TimeAt(i))));
        SearchMarks = [];
        GapRows = modules ?? [];
        Gaps = (gaps ?? [])
            .Select(g => new TimelineGap(GapRows.ToList().IndexOf(g.Module), FractionOf(g.From), FractionOf(g.To), g))
            .Where(g => g.Row >= 0)
            .ToList();
        SetCurrent(Start);
    }

    /// <summary>搜尋結果改變時：符合的事件在事件索引中的位置（沒有搜尋時傳入空的）。</summary>
    public void SetSearchMatches(IReadOnlyList<int> positions)
    {
        SearchMarks = Marks(positions.Where(p => p >= 0 && p < _index.Count).Select(p => FractionOf(_index.TimeAt(p))));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetCurrent(DateTime time)
    {
        Current = time;
        Cursor = FractionOf(time);
        DateTime from = time - DetailHalfWidth, to = time + DetailHalfWidth;
        var ticks = new List<TimelineTick>();
        int i = LowerBound(from);
        for (; i < _index.Count && _index.TimeAt(i) <= to; i++)
            ticks.Add(new TimelineTick((_index.TimeAt(i) - from).Ticks / (double)(to - from).Ticks, _changes.Contains(_index.SequenceAt(i)),
                _moduleIndex.TryGetValue(_index.ModuleAt(i), out var m) ? m : 0));
        DetailTicks = ticks;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>時刻落在其中的時段（不含兩端），依模組順序。</summary>
    public IReadOnlyList<LogGap> GapsAt(DateTime time) => Gaps.Where(g => g.Gap.Contains(time)).OrderBy(g => g.Row).Select(g => g.Gap).ToList();

    /// <summary>總覽上某個位置（0～1）的時段（滑鼠提示用），依模組順序。</summary>
    public IReadOnlyList<LogGap> GapsAtPosition(double fraction) =>
        Gaps.Where(g => g.From <= fraction && fraction <= g.To).OrderBy(g => g.Row).Select(g => g.Gap).ToList();

    /// <summary>滑鼠提示，例如「模組 PLC：08:10:00～08:20:00 沒有 LOG（10 分鐘；可能是閒置或缺漏）」。</summary>
    /// <summary>總覽上某個位置（0～1）的可能卡住（滑鼠提示用），含與沒有 LOG 重疊而不判定的。</summary>
    public IReadOnlyList<Stall> StallsAtPosition(double fraction) =>
        Stalls.Where(s => FractionOf(s.From) <= fraction && fraction <= FractionOf(s.To)).ToList();

    /// <summary>可能卡住的說明；與沒有 LOG 重疊時說明不判定。</summary>
    public static string Describe(Stall stall) => stall.OverlapsNoLog
        ? $"{stall.Reason}；這段時間有模組沒有 LOG，不判定為可能卡住（可能只是 LOG 缺漏）"
        : $"可能卡住（推估）：{stall.Reason}";

    public static string Describe(LogGap gap) =>
        $"模組 {gap.Module}：{gap.From:HH:mm:ss}～{gap.To:HH:mm:ss} 沒有 LOG（{LogGap.FormatLength(gap.Length)}；可能是閒置或缺漏）";

    public double FractionOf(DateTime t) =>
        End <= Start ? 0 : Math.Clamp((t - Start).Ticks / (double)(End - Start).Ticks, 0, 1);

    /// <summary>總覽上的位置換成時間。</summary>
    public DateTime OverviewTime(double fraction) =>
        Start + TimeSpan.FromTicks((long)((End - Start).Ticks * Math.Clamp(fraction, 0, 1)));

    /// <summary>細部上的位置換成時間（以目前時刻為中心）。</summary>
    public DateTime DetailTime(double fraction) =>
        Current - DetailHalfWidth + TimeSpan.FromTicks((long)(DetailHalfWidth.Ticks * 2 * Math.Clamp(fraction, 0, 1)));

    int LowerBound(DateTime t) => _index.CountBefore(t);

    /// <summary>位置（0～1）依 <see cref="MarkResolution"/> 合併，每格取格子的中心，依位置排列。</summary>
    static IReadOnlyList<double> Marks(IEnumerable<double> fractions)
    {
        var cells = new SortedSet<int>();
        foreach (var f in fractions) cells.Add(Math.Min(MarkResolution - 1, (int)(f * MarkResolution)));
        return cells.Select(c => (c + 0.5) / MarkResolution).ToList();
    }
}
