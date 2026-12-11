using LogTrace.Engine.Incidents;
using LogTrace.Engine.Plants;
using LogTrace.Tests.Support;
using LogTrace.Workspace.Incidents;

namespace LogTrace.Workspace.Tests;

// 「多廠共用」視窗（#169，ADR-0023 第 3 點）。測試資料：tests/fixtures/playback-prototype 的 plant.json（虛構），複製成兩個虛構廠。
public sealed class SharedIncidentsViewModelTests : IDisposable
{
    readonly TempFolder _tmp = new();
    readonly string _plants;
    readonly SharedIncidentsViewModel _vm;
    readonly FakeEmbedder _embedder = new();
    static readonly DateTimeOffset T0 = new(2030, 1, 11, 9, 0, 0, TimeSpan.FromHours(8));

    public SharedIncidentsViewModelTests()
    {
        _plants = Directory.CreateDirectory(Path.Combine(_tmp.Path, "Plants")).FullName;
        AddPlant("plant-a", "虛構甲廠", ("IR-A1", "vh-1", "E101"));
        AddPlant("plant-b", "虛構乙廠", ("IR-B1", "vh-2", "e101"));
        _vm = new SharedIncidentsViewModel(new PlantConfigLibrary(_plants), Path.Combine(_tmp.Path, "Knowledge"),
            Path.Combine(_tmp.Path, SharedIncidents.SourcesFolder), _embedder, (_, _) => true)
        { Clock = () => T0.AddDays(1), UserName = "跨廠工程師" };
    }

    public void Dispose() => _tmp.Dispose();

    void AddPlant(string key, string name, params (string Id, string Device, string Code)[] records)
    {
        var path = Path.Combine(_plants, key + ".json");
        File.Copy(Path.Combine(TempFolder.Fixture("playback-prototype"), "plant.json"), path);
        var doc = PlantConfigFile.Load(path);
        doc.Plant = name;
        PlantConfigFile.Save(doc, path);
        var store = new IncidentStore(IncidentStore.FolderBeside(path));
        foreach (var (id, device, code) in records)
        {
            var content = new IncidentContent
            {
                Symptom = "搬送機停在站點前（虛構）",
                Plant = name,
                CaseName = "虛構案件",
                Events = [new(12, "PLC/x.txt#40", "2030-01-11 08:15:00.000", "PLC", "警報發生（虛構）")],
                AlarmCodes = [code],
                Devices = [device],
                Handler = "王小明（虛構）",
                OccurredFrom = "2030-01-11 08:00:00",
                Cause = "行走馬達過載（虛構）",
                Disposal = "檢查行走馬達（虛構）",
                Executor = "工程師",
                Result = "復歸後正常（虛構）",
            };
            store.Save(IncidentWorkflow.Approve(IncidentWorkflow.Create(IncidentSource.Case, content, "甲", T0, id), "乙", T0.AddHours(1)), null);
        }
    }

    [Fact]
    public async Task 重新整理_列出跨廠候選組_設備種類由Layout推得()
    {
        await _vm.RefreshCommand.ExecuteAsync(null);

        var group = Assert.Single(_vm.Groups);
        Assert.Equal("STV", group.Group.DeviceType);
        Assert.Equal(2, group.Group.PlantCount);
        Assert.Contains("共同代碼 E101", group.Text);
        Assert.Equal(2, _vm.Items.Count);
        Assert.Contains("只依警報代碼分組", _vm.Status);
        Assert.Empty(_embedder.Embedded); // 預設不加入現象相似度，不產生向量
    }

    [Fact]
    public async Task 勾選加入現象相似度後_代碼不同但現象相同的紀錄也併入()
    {
        AddPlant("plant-c", "虛構丙廠", ("IR-C1", "vh-1", "E999"));
        await _vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(2, Assert.Single(_vm.Groups).Group.PlantCount);

        _vm.UseSimilarity = true;
        await _vm.RecomputeCommand.ExecuteAsync(null);

        var group = Assert.Single(_vm.Groups);
        Assert.Equal(3, group.Group.PlantCount);
        Assert.Contains("最高相似度 1.00", group.Text);
        Assert.Contains("相似度只是提示", _vm.Status);
        Assert.Equal(3, _embedder.Embedded.Count);
    }

    [Fact]
    public async Task 建立草稿_清掉廠別欄位_來源對照在Knowledge以外_掃描與確認後才能審核()
    {
        await _vm.RefreshCommand.ExecuteAsync(null);
        _vm.SelectedGroup = _vm.Groups[0];
        Assert.Equal("STV", _vm.DeviceType);

        _vm.CreateDraftCommand.Execute(null);

        var entry = Assert.Single(_vm.Entries);
        Assert.Same(entry, _vm.SelectedEntry);
        var record = entry.Stored.Record;
        Assert.Equal(IncidentSource.Shared, record.Source);
        Assert.Equal(2, record.PlantCount);
        Assert.Empty(record.Work!.Devices);
        Assert.Equal("", record.Work.Handler);
        Assert.True(File.Exists(Path.Combine(_tmp.Path, "Knowledge", "shared", "STV", "incidents", record.Id + ".json")));
        Assert.NotNull(SharedIncidents.LoadSourceMap(Path.Combine(_tmp.Path, SharedIncidents.SourcesFolder), "STV", record.Id));
        Assert.False(_vm.CanApprove); // 還沒有確認

        _vm.Cause = "vh-1 的行走馬達過載（虛構）";
        _vm.ConfirmedNoPlantInfo = true;
        Assert.Contains("「原因」含有設備編號「vh-1」", _vm.ScanText);
        Assert.False(_vm.CanApprove);

        _vm.Cause = "行走馬達過載（虛構）";
        Assert.False(_vm.ConfirmedNoPlantInfo); // 內容改過要重新確認
        _vm.ConfirmedNoPlantInfo = true;
        Assert.True(_vm.CanApprove);
        _vm.ApproveCommand.Execute(null);

        var approved = Assert.Single(_vm.Entries).Stored.Record;
        Assert.Equal(IncidentStatus.Reviewed, approved.Status);
        Assert.Contains("已確認不含廠別資訊", approved.History[^1].Note);
        Assert.Contains("2 個廠的異常紀錄彙整", _vm.Detail);
        Assert.DoesNotContain("虛構甲廠", File.ReadAllText(Path.Combine(_tmp.Path, "Knowledge", "shared", "STV", "incidents", approved.Id + ".json")));
    }

    [Fact]
    public async Task 手動組成_只勾同一個廠時不成組_勾兩個廠時成組()
    {
        await _vm.RefreshCommand.ExecuteAsync(null);
        _vm.Items[0].IsChecked = true;

        _vm.ManualGroupCommand.Execute(null);
        Assert.Null(_vm.PendingGroup);
        Assert.Contains("至少要有 2 個廠", _vm.Status);

        _vm.Items[1].IsChecked = true;
        _vm.ManualGroupCommand.Execute(null);
        Assert.Equal(2, _vm.PendingGroup!.PlantCount);
        Assert.Equal(2, _vm.PendingItems.Count);
    }

    [Fact]
    public async Task 加入現象相似度且門檻格式不對時不分組()
    {
        await _vm.RefreshCommand.ExecuteAsync(null);
        _vm.UseSimilarity = true;
        _vm.ThresholdText = "abc";

        await _vm.RecomputeCommand.ExecuteAsync(null);

        Assert.Empty(_vm.Groups);
        Assert.Contains("相似度門檻", _vm.Status);
    }

    [Fact]
    public void 主畫面的工具選單開啟多廠共用視窗()
    {
        var ui = new FakeUserInteraction();
        using var main = new MainViewModel(new SettingsStore(Path.Combine(_tmp.Path, "settings.json")), ui, Path.Combine(_tmp.Path, "Cases"), _ => false);

        main.OpenSharedIncidentsCommand.Execute(null);

        Assert.NotNull(ui.ShownShared);
    }
}
