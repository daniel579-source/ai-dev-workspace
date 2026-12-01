using LogTrace.Engine.Events;
using LogTrace.Engine.Storage;

namespace LogTrace.Workspace.Tests;

// 虛擬事件清單與分頁讀取（ADR-0031 第 1 點，#234）。事件是程式產生的虛構資料。
public sealed class EventListTests
{
    static readonly DateTime T0 = new(2030, 1, 7, 8, 0, 0);

    /// <summary>序號從 10 起、每次加 2（序號不連續）；每 3 筆同一個時間。</summary>
    static List<LogEvent> Events(int count) => Enumerable.Range(0, count).Select(i =>
    {
        long seq = 10 + i * 2L;
        return new LogEvent(seq, new StableEventId("PLC", "20300107", "20300107/PLC/PLCLOG.txt", i + 1), T0.AddSeconds(i / 3),
            "08:00:00", "INFO", "PLC", "", $"虛構訊息 {i}", new EventSource("20300107/PLC/PLCLOG.txt", i + 1, i + 1, i * 10, 10), EventFlags.None);
    }).ToList();

    sealed class FakeReader(List<LogEvent> events) : IEventReader
    {
        public int Reads { get; private set; }
        public bool Disposed { get; private set; }

        public IReadOnlyList<LogEvent> GetEvents(long fromSequence, int maxCount)
        {
            Reads++;
            return events.Where(e => e.Sequence >= fromSequence).Take(maxCount).ToList();
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void 分頁讀取_跨頁正確_只快取最近64頁_Dispose關閉連線()
    {
        var events = Events(EventPages.PageSize * (EventPages.MaxPages + 3));
        var reader = new FakeReader(events);
        var pages = new EventPages(EventIndex.From(events), reader);

        for (int i = 0; i < events.Count; i += 97) Assert.Same(events[i], pages.Get(i));
        Assert.Equal(EventPages.MaxPages, pages.CachedPages);

        int reads = reader.Reads;
        pages.Get(events.Count - 1); // 最近讀過的頁，不再讀取
        Assert.Equal(reads, reader.Reads);
        Assert.Same(events[EventPages.PageSize - 1], pages.Get(EventPages.PageSize - 1)); // 最早的頁已移出，重新讀取
        Assert.Equal(reads + 1, reader.Reads);

        Assert.Throws<ArgumentOutOfRangeException>(() => pages.Get(events.Count));
        pages.Dispose();
        Assert.True(reader.Disposed);
    }

    static (EventListView View, List<LogEvent> Events) View(int count)
    {
        var events = Events(count);
        var index = EventIndex.From(events);
        var pages = new EventPages(index, new FakeReader(events));
        var view = new EventListView();
        view.Load(index, p => new EventRowViewModel(pages.Get(p)));
        return (view, events);
    }

    [Fact]
    public void 全部顯示_依位置建立列_序號相同視為同一列()
    {
        var (view, events) = View(10);
        Assert.Equal(10, view.Count);
        Assert.Equal(events.Select(e => e.Sequence), view.Select(r => r.Sequence));
        Assert.Equal(view[3], view[3]); // 每次讀取都是新物件，但視為同一列
        Assert.NotSame(view[3], view[3]);
        Assert.Equal(3, view.IndexOf(view[3]));
        Assert.Equal(-1, view.IndexOfSequence(11));
        Assert.False(view.IsFiltered);
    }

    [Fact]
    public void 只顯示一部分_位置與前後移動()
    {
        var (view, events) = View(10); // 序號 10,12,...,28
        int changes = 0;
        view.CollectionChanged += (_, e) =>
        {
            Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, e.Action);
            changes++;
        };
        view.Show([1, 4, 7]); // 序號 12, 18, 24
        Assert.Equal(1, changes);
        Assert.True(view.IsFiltered);
        Assert.Equal([12L, 18L, 24L], view.Select(r => r.Sequence));
        Assert.Equal(1, view.IndexOfSequence(18));
        Assert.Equal(-1, view.IndexOfSequence(14));
        Assert.False(view.ContainsSequence(10));

        Assert.Equal(0, view.FirstAfter(0));
        Assert.Equal(1, view.FirstAfter(12));
        Assert.Equal(1, view.FirstAfter(13));
        Assert.Equal(3, view.FirstAfter(24)); // 沒有：Count
        Assert.Equal(-1, view.LastBefore(12));
        Assert.Equal(0, view.LastBefore(18));
        Assert.Equal(2, view.LastBefore(99));

        // 時間：位置 0～2 同一秒、3～5 下一秒…；序號 18（位置 4）在第 1 秒
        Assert.Equal(-1, view.LastAtOrBefore(T0.AddTicks(-1)));
        Assert.Equal(0, view.LastAtOrBefore(T0)); // 位置 1
        Assert.Equal(1, view.LastAtOrBefore(T0.AddSeconds(1))); // 位置 4
        Assert.Equal(2, view.LastAtOrBefore(T0.AddHours(1)));

        view.ShowAll();
        Assert.Equal(events.Count, view.Count);
        Assert.Equal(1, view.FirstAfter(10));
        Assert.Equal(2, changes);

        view.Clear();
        Assert.Empty(view);
    }

    [Fact]
    public void 清單不能直接修改()
    {
        var (view, _) = View(3);
        Assert.True(view.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => view.Add(view[0]));
        Assert.Throws<NotSupportedException>(() => view.RemoveAt(0));
    }
}
