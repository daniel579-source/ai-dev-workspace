using LogTrace.Engine.Cases;
using LogTrace.Engine.Events;
using LogTrace.Engine.Plants;
using LogTrace.Tests.Support;

namespace LogTrace.Engine.Tests;

// 事件的精簡資料與分頁讀取（ADR-0031 第 1 點，#234）。測試資料：tests/fixtures/multi-day（虛構）。
public sealed class EventIndexTests : IDisposable
{
    readonly TempFolder _tmp = new();
    readonly Case _case;
    readonly List<LogEvent> _events;

    public EventIndexTests()
    {
        _case = new CaseLibrary(Path.Combine(_tmp.Path, "Cases")).Create("精簡資料", PlantConfig.Default);
        _case.Import(TempFolder.Fixture("multi-day"));
        _events = _case.GetEvents(1, int.MaxValue).ToList();
    }

    public void Dispose()
    {
        _case.Dispose();
        _tmp.Dispose();
    }

    [Fact]
    public void 精簡資料與完整事件的序號_時間_模組_路徑_旗標相同()
    {
        var index = _case.LoadEventIndex();
        Assert.Equal(_events.Count, index.Count);
        Assert.True(index.Count > 10);
        for (int i = 0; i < index.Count; i++)
        {
            var e = _events[i];
            Assert.Equal(e.Sequence, index.SequenceAt(i));
            Assert.Equal(e.Timestamp, index.TimeAt(i));
            Assert.Equal(e.Module, index.ModuleAt(i));
            Assert.Equal(e.Source.RelativePath, index.PathAt(i));
            Assert.Equal(e.Flags, index.FlagsAt(i));
            Assert.Equal(i, index.IndexOf(e.Sequence));
            Assert.Equal(e.Timestamp, index.TimeOf(e.Sequence));
        }
        Assert.Equal(-1, index.IndexOf(_events[^1].Sequence + 1));
        Assert.Null(index.TimeOf(0));
    }

    [Fact]
    public void 時間二分搜尋_與逐筆比對相同()
    {
        var index = _case.LoadEventIndex();
        foreach (var t in _events.Select(e => e.Timestamp).Concat([_events[0].Timestamp.AddTicks(-1), _events[^1].Timestamp.AddDays(1)]))
        {
            Assert.Equal(_events.Count(e => e.Timestamp <= t), index.CountAtOrBefore(t));
            Assert.Equal(_events.Count(e => e.Timestamp < t), index.CountBefore(t));
        }
    }

    [Fact]
    public void 由記憶體中的事件建立_與資料庫讀出的相同()
    {
        var fromDb = _case.LoadEventIndex();
        var fromEvents = EventIndex.From(_events);
        Assert.Equal(fromDb.Count, fromEvents.Count);
        for (int i = 0; i < fromDb.Count; i++)
        {
            Assert.Equal(fromDb.SequenceAt(i), fromEvents.SequenceAt(i));
            Assert.Equal(fromDb.ModuleAt(i), fromEvents.ModuleAt(i));
            Assert.Equal(fromDb.PathAt(i), fromEvents.PathAt(i));
        }
    }

    [Fact]
    public void 另一條唯讀連線讀出的事件相同()
    {
        using var reader = _case.OpenEventReader();
        Assert.Equal(_events, reader.GetEvents(1, int.MaxValue));
        Assert.Equal(_events.Skip(3).Take(2), reader.GetEvents(_events[3].Sequence, 2));
    }

    [Fact]
    public void 穩定識別碼_文字往返_找得到事件序號()
    {
        foreach (var e in _events)
        {
            Assert.True(StableEventId.TryParse(e.Id.ToString(), out var id));
            Assert.Equal(e.Id, id);
            Assert.Equal(e.Sequence, _case.FindSequence(id));
        }
        Assert.False(StableEventId.TryParse("沒有井號", out _));
        Assert.False(StableEventId.TryParse("PLC/只有兩段#3", out _));
        Assert.Null(_case.FindSequence(_events[0].Id with { LineStart = 999_999 }));
    }

    [Fact]
    public void Logger與等級_不含空白_依字元排序()
    {
        var (loggers, levels) = _case.GetLoggersAndLevels();
        Assert.Equal(_events.Select(e => e.Logger).Where(l => l.Length > 0).Distinct().Order(StringComparer.Ordinal), loggers);
        Assert.Equal(_events.Select(e => e.Level).Where(l => l.Length > 0).Distinct().Order(StringComparer.Ordinal), levels);
    }
}
