using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using LogTrace.Engine.Events;
using LogTrace.Engine.Storage;

namespace LogTrace.Workspace;

/// <summary>
/// 依位置讀取完整事件（ADR-0031 第 1 點）：以獨立的唯讀連線，每頁 512 筆，快取最近 64 頁。
/// 位置是 <see cref="EventIndex"/> 中的位置；執行緒安全。
/// </summary>
public sealed class EventPages : IDisposable
{
    public const int PageSize = 512;
    public const int MaxPages = 64;

    readonly object _lock = new();
    readonly EventIndex _index;
    readonly IEventReader? _reader;
    readonly Dictionary<int, LinkedListNode<(int Page, IReadOnlyList<LogEvent> Events)>> _pages = [];
    readonly LinkedList<(int Page, IReadOnlyList<LogEvent> Events)> _recent = [];

    public static EventPages Empty { get; } = new(EventIndex.Empty, null);

    public EventPages(EventIndex index, IEventReader? reader)
    {
        _index = index;
        _reader = reader;
    }

    public EventIndex Index => _index;

    /// <summary>目前快取的頁數（測試與量測用）。</summary>
    public int CachedPages
    {
        get { lock (_lock) return _pages.Count; }
    }

    public LogEvent Get(int position)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(position, _index.Count);
        int page = position / PageSize, offset = position % PageSize;
        lock (_lock)
        {
            if (_pages.TryGetValue(page, out var node))
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
            }
            else
            {
                var events = _reader!.GetEvents(_index.SequenceAt(page * PageSize), PageSize);
                node = _recent.AddFirst((page, events));
                _pages[page] = node;
                if (_pages.Count > MaxPages)
                {
                    var last = _recent.Last!;
                    _recent.RemoveLast();
                    _pages.Remove(last.Value.Page);
                }
            }
            var list = node.Value.Events;
            long sequence = _index.SequenceAt(position);
            if (offset < list.Count && list[offset].Sequence == sequence) return list[offset];
            // 案件資料庫與精簡資料不一致時（不應發生），改為單筆讀取
            return _reader!.GetEvents(sequence, 1) is [var e] && e.Sequence == sequence
                ? e
                : throw new InvalidOperationException($"找不到事件 #{sequence}");
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _pages.Clear();
            _recent.Clear();
            _reader?.Dispose();
        }
    }
}

/// <summary>
/// 事件清單的虛擬資料來源（ADR-0031 第 1 點）：顯示全部事件或其中一部分（依位置），列物件在讀取時才建立。
/// 只發出整批更新（Reset）。位置依事件序號排列，所以清單也依序號（時間）排列。
/// </summary>
public sealed class EventListView : IList<EventRowViewModel>, IReadOnlyList<EventRowViewModel>, IList, INotifyCollectionChanged, INotifyPropertyChanged
{
    EventIndex _index = EventIndex.Empty;
    Func<int, EventRowViewModel>? _create;
    int[]? _positions;

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>載入案件的事件，顯示全部。</summary>
    /// <param name="create">由位置建立列物件。</param>
    public void Load(EventIndex index, Func<int, EventRowViewModel> create)
    {
        _index = index;
        _create = create;
        _positions = null;
        Reset();
    }

    public void Clear()
    {
        _index = EventIndex.Empty;
        _create = null;
        _positions = null;
        Reset();
    }

    /// <summary>顯示全部事件。</summary>
    public void ShowAll()
    {
        _positions = null;
        Reset();
    }

    /// <summary>只顯示這些位置（遞增排列）的事件。</summary>
    public void Show(int[] positions)
    {
        _positions = positions;
        Reset();
    }

    /// <summary>列的內容（例如搜尋的醒目標示）改變時，讓畫面重新讀取。</summary>
    public void Refresh() => Reset();

    /// <summary>只顯示一部分事件。</summary>
    public bool IsFiltered => _positions is not null;

    public int Count => _positions?.Length ?? _index.Count;

    /// <summary>清單第 <paramref name="i"/> 列在 <see cref="EventIndex"/> 中的位置。</summary>
    public int PositionAt(int i) => _positions is { } p ? p[i] : i;

    public long SequenceAt(int i) => _index.SequenceAt(PositionAt(i));

    public EventRowViewModel this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            return _create!(PositionAt(index));
        }
        set => throw new NotSupportedException();
    }

    /// <summary>事件序號在清單中的位置；不在清單中時為 -1。</summary>
    public int IndexOfSequence(long sequence)
    {
        int position = _index.IndexOf(sequence);
        if (position < 0 || _positions is null) return position;
        int i = Array.BinarySearch(_positions, position);
        return i >= 0 ? i : -1;
    }

    public bool ContainsSequence(long sequence) => IndexOfSequence(sequence) >= 0;

    /// <summary>序號大於 <paramref name="sequence"/> 的第一列；沒有時為 Count。</summary>
    public int FirstAfter(long sequence) => FirstAtOrAfterPosition(PositionAfter(sequence));

    /// <summary>序號小於 <paramref name="sequence"/> 的最後一列；沒有時為 -1。</summary>
    public int LastBefore(long sequence) => FirstAtOrAfterPosition(PositionAfter(sequence - 1)) - 1;

    /// <summary>時間在 <paramref name="time"/>（含）之前的最後一列；沒有時為 -1。</summary>
    public int LastAtOrBefore(DateTime time) => FirstAtOrAfterPosition(_index.CountAtOrBefore(time)) - 1;

    /// <summary>事件清單中序號大於 <paramref name="sequence"/> 的第一個位置。</summary>
    int PositionAfter(long sequence)
    {
        int lo = 0, hi = _index.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_index.SequenceAt(mid) <= sequence) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>位置大於等於 <paramref name="position"/> 的第一列。</summary>
    int FirstAtOrAfterPosition(int position)
    {
        if (_positions is null) return position;
        int i = Array.BinarySearch(_positions, position);
        return i >= 0 ? i : ~i;
    }

    public int IndexOf(EventRowViewModel item) => item is null ? -1 : IndexOfSequence(item.Sequence);
    public bool Contains(EventRowViewModel item) => IndexOf(item) >= 0;

    public IEnumerator<EventRowViewModel> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void CopyTo(EventRowViewModel[] array, int arrayIndex)
    {
        for (int i = 0; i < Count; i++) array[arrayIndex + i] = this[i];
    }

    public bool IsReadOnly => true;
    bool IList.IsFixedSize => false;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    int IList.IndexOf(object? value) => value is EventRowViewModel r ? IndexOf(r) : -1;
    bool IList.Contains(object? value) => value is EventRowViewModel r && Contains(r);
    void ICollection.CopyTo(Array array, int index)
    {
        for (int i = 0; i < Count; i++) array.SetValue(this[i], index + i);
    }

    public void Add(EventRowViewModel item) => throw new NotSupportedException();
    public void Insert(int index, EventRowViewModel item) => throw new NotSupportedException();
    public bool Remove(EventRowViewModel item) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
    void ICollection<EventRowViewModel>.Clear() => throw new NotSupportedException();
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();

    void Reset()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// 事件位置的位元集合（ADR-0031 第 2 點）：「顯示全部並標示符合的」時判斷一列是否符合；七天份約 1 MB。
/// </summary>
public sealed class PositionSet(int capacity)
{
    readonly ulong[] _bits = new ulong[(Math.Max(0, capacity) + 63) / 64];

    public static PositionSet Empty { get; } = new(0);

    public bool Contains(int position) =>
        position >= 0 && (position >> 6) < _bits.Length && (_bits[position >> 6] & (1UL << (position & 63))) != 0;

    public void Add(int position)
    {
        if (position >= 0 && (position >> 6) < _bits.Length) _bits[position >> 6] |= 1UL << (position & 63);
    }
}
