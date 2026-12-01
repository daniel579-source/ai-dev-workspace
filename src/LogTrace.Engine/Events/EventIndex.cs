namespace LogTrace.Engine.Events;

/// <summary>
/// 案件所有事件的精簡資料（ADR-0031 第 1 點）：每筆只保留序號、時間、檔案、旗標，依事件序號排列（與事件清單相同，也就是校正後的時間順序）。
/// 訊息等完整內容要顯示時才從案件資料庫讀取。每筆約 24 bytes。
/// </summary>
public sealed class EventIndex
{
    readonly long[] _sequences;
    readonly long[] _ticks;
    readonly int[] _files;
    readonly int[] _flags;
    readonly string[] _fileModules;
    readonly string[] _filePaths;

    public static EventIndex Empty { get; } = new([], [], [], [], [], [], 0);

    /// <param name="files">每筆事件的檔案編號（<paramref name="fileModules"/>、<paramref name="filePaths"/> 的位置）。</param>
    public EventIndex(long[] sequences, long[] ticks, int[] files, int[] flags, string[] fileModules, string[] filePaths, int count)
    {
        _sequences = sequences;
        _ticks = ticks;
        _files = files;
        _flags = flags;
        _fileModules = fileModules;
        _filePaths = filePaths;
        Count = count;
    }

    public int Count { get; }

    /// <summary>由已在記憶體中的事件建立（測試與少量資料用）；事件依序號排列。</summary>
    public static EventIndex From(IEnumerable<LogEvent> events)
    {
        var list = events.OrderBy(e => e.Sequence).ToList();
        var files = new List<(string Module, string Path)>();
        var fileIndex = new Dictionary<(string, string), int>();
        var file = new int[list.Count];
        for (int i = 0; i < list.Count; i++)
        {
            var key = (list[i].Module, list[i].Source.RelativePath);
            if (!fileIndex.TryGetValue(key, out var f))
            {
                fileIndex[key] = f = files.Count;
                files.Add(key);
            }
            file[i] = f;
        }
        return new EventIndex([.. list.Select(e => e.Sequence)], [.. list.Select(e => e.Timestamp.Ticks)], file,
            [.. list.Select(e => (int)e.Flags)], [.. files.Select(f => f.Module)], [.. files.Select(f => f.Path)], list.Count);
    }

    public long SequenceAt(int position) => _sequences[position];
    public DateTime TimeAt(int position) => new(_ticks[position]);
    public EventFlags FlagsAt(int position) => (EventFlags)_flags[position];
    public string ModuleAt(int position) => _fileModules[_files[position]];

    /// <summary>原始檔的相對路徑（與 <see cref="EventSource.RelativePath"/> 相同）。</summary>
    public string PathAt(int position) => _filePaths[_files[position]];

    /// <summary>事件序號在清單中的位置；沒有時為 -1。</summary>
    public int IndexOf(long sequence)
    {
        int i = Array.BinarySearch(_sequences, 0, Count, sequence);
        return i >= 0 ? i : -1;
    }

    public DateTime? TimeOf(long sequence) => IndexOf(sequence) is var i and >= 0 ? TimeAt(i) : null;

    /// <summary>時間在 <paramref name="time"/>（含）之前的事件數，也就是之後第一筆的位置（事件依時間排列）。</summary>
    public int CountAtOrBefore(DateTime time)
    {
        long t = time.Ticks;
        int lo = 0, hi = Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_ticks[mid] <= t) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>時間早於 <paramref name="time"/> 的事件數，也就是時間在它（含）之後第一筆的位置。</summary>
    public int CountBefore(DateTime time)
    {
        long t = time.Ticks;
        int lo = 0, hi = Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_ticks[mid] < t) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
