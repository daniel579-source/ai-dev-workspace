using LogTrace.Tests.Support;

namespace LogTrace.Workspace.Tests;

// 記憶體保護（ADR-0031 第 4 點，#237）。系統剩餘記憶體以假的數值模擬；案件資料：tests/fixtures（虛構）
public sealed class MemoryGuardTests : IDisposable
{
    const long GB = 1024L * 1024 * 1024;

    sealed class FakeMemory(long bytes) : ISystemMemory
    {
        public long AvailableBytes { get; set; } = bytes;
    }

    readonly TempFolder _tmp = new();
    readonly FakeUserInteraction _ui = new();
    readonly FakeMemory _memory = new(16 * GB);
    readonly MainViewModel _vm;

    public MemoryGuardTests()
    {
        _vm = new MainViewModel(new SettingsStore(Path.Combine(_tmp.Path, "settings.json")), _ui, Path.Combine(_tmp.Path, "Cases"), _ => false)
        {
            IndexDiskLimitRatio = 10_000, // 測試資料很小，SQLite 的固定開銷就超過 5 倍
        };
        _vm.SystemMemory = _memory;
    }

    public void Dispose()
    {
        _vm.Dispose();
        _tmp.Dispose();
    }

    [Fact]
    public async Task 低於門檻時取消_開始前就不足時立即取消_說明剩餘多少()
    {
        var memory = new FakeMemory(8 * GB);
        using var cts = new CancellationTokenSource();
        using (var guard = MemoryGuard.Watch(memory, 4 * GB, cts, TimeSpan.FromMilliseconds(20)))
        {
            await Task.Delay(100);
            Assert.False(cts.IsCancellationRequested);
            memory.AvailableBytes = 3 * GB + GB / 2;
            Assert.True(SpinWait.SpinUntil(() => cts.IsCancellationRequested, TimeSpan.FromSeconds(5)));
            Assert.True(guard.Tripped);
            Assert.Equal("系統記憶體不足（剩餘 3.5 GB，低於 4 GB），已停止搜尋。請關閉其他程式後再試。", guard.Describe("搜尋"));
        }

        using var cts2 = new CancellationTokenSource();
        using var already = MemoryGuard.Watch(new FakeMemory(GB), 4 * GB, cts2);
        Assert.True(cts2.IsCancellationRequested);
        Assert.True(already.Tripped);
    }

    async Task Import()
    {
        _vm.NewCaseName = "案件一";
        _vm.CreateCaseCommand.Execute(null);
        _vm.ImportSource = TempFolder.Fixture("multi-day");
        await _vm.ImportCommand.ExecuteAsync(null);
        await _vm.WaitForIndexAsync();
    }

    [Fact]
    public async Task 匯入_記憶體不足時停止_案件維持匯入前的狀態()
    {
        _memory.AvailableBytes = 2 * GB;
        await Import();

        Assert.Contains("系統記憶體不足", _vm.Status);
        Assert.Contains("已停止匯入", _vm.Status);
        Assert.Contains("案件維持匯入前的狀態", _vm.Status);
        Assert.Empty(_vm.Events);
        Assert.False(_vm.IsBusy);

        _memory.AvailableBytes = 16 * GB; // 記憶體足夠後可以再匯入
        await _vm.ImportCommand.ExecuteAsync(null);
        Assert.NotEmpty(_vm.Events);
    }

    [Fact]
    public async Task 搜尋_記憶體不足時停止_顯示這次已找到的結果()
    {
        await Import();
        _vm.SearchAllOf = "CMD_NO";
        await _vm.SearchCommand.ExecuteAsync(null);
        Assert.True(_vm.MatchCount > 0);

        // 開始前就不足：這次一筆都還沒找到，清單為空（ADR-0031 第 2 點：取消時顯示這次已找到的，使用者決定）
        _memory.AvailableBytes = 2 * GB;
        _vm.SearchAllOf = "完全不同的字";
        await _vm.SearchCommand.ExecuteAsync(null);

        Assert.Equal("系統記憶體不足（剩餘 2.0 GB，低於 4 GB），已停止搜尋。請關閉其他程式後再試。以下是已找到的 0 筆。", _vm.SearchStatus);
        Assert.Equal(0, _vm.MatchCount);
        Assert.Empty(_vm.Events);
        Assert.False(_vm.IsBusy);
        Assert.False(_vm.IsSearching);
    }

    [Fact]
    public async Task 建立索引_記憶體不足時停止並說明()
    {
        await Import();
        _memory.AvailableBytes = 2 * GB;
        _vm.RebuildIndexCommand.Execute(null);
        await _vm.WaitForIndexAsync();
        await Task.Delay(50); // 完成狀態在沒有畫面執行緒時直接更新

        Assert.StartsWith("全文索引：系統記憶體不足", _vm.IndexStatus);
        Assert.Contains("已停止建立", _vm.IndexStatus);
        Assert.False(_vm.IsIndexing);
    }

    [Fact]
    public async Task 關閉程式時取消所有背景工作_不丟出例外()
    {
        _vm.CancelAll(); // 沒有工作時
        await Import();
        _vm.CancelAll();
    }
}
