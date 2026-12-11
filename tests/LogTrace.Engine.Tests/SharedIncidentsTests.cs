using LogTrace.Engine.Incidents;
using LogTrace.Engine.Knowledge;
using LogTrace.Engine.Plants;
using LogTrace.Tests.Support;

namespace LogTrace.Engine.Tests;

// 多廠共用：候選與去除廠別資訊（#169，ADR-0023 第 3 點 2026-12-11 補充）。所有廠名、設備編號與內容都是虛構的。
public sealed class SharedIncidentsTests : IDisposable
{
    readonly TempFolder _tmp = new();

    public void Dispose() => _tmp.Dispose();

    static readonly DateTimeOffset T0 = new(2030, 1, 11, 9, 0, 0, TimeSpan.FromHours(8));

    static IncidentContent Content(string plant, string device, string[] codes, string symptom = "RM 走行中停止（虛構）") => new()
    {
        Symptom = symptom,
        OccurredFrom = "2030-01-11 08:00:00",
        OccurredTo = "2030-01-11 08:30:00",
        Plant = plant,
        CaseName = "虛構案件",
        Events = [new(12, "PLC/x.txt#40", "2030-01-11 08:15:00.000", "PLC", "警報發生（虛構）")],
        AlarmCodes = codes,
        Devices = [device],
        Downtime = "約 30 分鐘",
        Handler = "王小明（虛構）",
        Cause = "走行馬達過載（虛構）",
        Disposal = "復歸後確認走行軌道無異物（虛構）",
        Executor = "工程師",
        Result = "復歸後正常（虛構）",
    };

    static IncidentRecord Reviewed(string id, IncidentContent content) =>
        IncidentWorkflow.Approve(IncidentWorkflow.Create(IncidentSource.Case, content, "甲", T0, id), "乙", T0.AddHours(1));

    static List<LayoutElement> Layout(string rm, string vehicle, params string[] rmAliases) =>
    [
        new() { Id = rm, Type = LayoutElementType.Rm, Aliases = [.. rmAliases] },
        new() { Id = vehicle, Type = LayoutElementType.Vehicle },
        new() { Id = "CV01", Type = LayoutElementType.Conv },
    ];

    static PlantIncidents Plant(string key, string name, List<LayoutElement> layout, params IncidentRecord[] records) => new(key, name, records, layout);

    // 甲廠與乙廠各有一筆 RM 的 E101；丙廠一筆 STV 的 E101（種類不同）；甲廠另一筆 RM 的 E101（同廠）
    static List<PlantIncidents> ThreePlants() =>
    [
        Plant("plant-a", "虛構甲廠", Layout("RMA1", "STVA1", "A-RM1"),
            Reviewed("IR-A1", Content("虛構甲廠", "RMA1", ["E101"])),
            Reviewed("IR-A2", Content("虛構甲廠", "A-RM1", ["e101"]))),
        Plant("plant-b", "虛構乙廠", Layout("RMB1", "STVB1"),
            Reviewed("IR-B1", Content("虛構乙廠", "RMB1", ["Ｅ１０１"]))),
        Plant("plant-c", "虛構丙廠", Layout("RMC1", "STVC1"),
            Reviewed("IR-C1", Content("虛構丙廠", "STVC1", ["E101"]))),
    ];

    [Fact]
    public void 設備種類_依Layout的編號或別名推得_推不出或多種時為null()
    {
        var layout = Layout("RMA1", "STVA1", "A-RM1");
        Assert.Equal("RM", SharedIncidents.DeviceTypeOf(new IncidentContent { Devices = ["rma1"] }, layout));
        Assert.Equal("RM", SharedIncidents.DeviceTypeOf(new IncidentContent { Devices = ["A-RM1"] }, layout));
        Assert.Equal("STV", SharedIncidents.DeviceTypeOf(new IncidentContent { Devices = ["STVA1", "CV01"] }, layout));
        Assert.Null(SharedIncidents.DeviceTypeOf(new IncidentContent { Devices = ["RMA1", "STVA1"] }, layout));
        Assert.Null(SharedIncidents.DeviceTypeOf(new IncidentContent { Devices = ["不存在"] }, layout));
        Assert.Null(SharedIncidents.DeviceTypeOf(new IncidentContent(), layout));
    }

    [Fact]
    public void 候選只用目前有效的已審核版本()
    {
        var draft = IncidentWorkflow.Create(IncidentSource.Case, Content("虛構甲廠", "RMA1", ["E101"]), "甲", T0, "IR-D");
        var disabled = IncidentWorkflow.Disable(Reviewed("IR-X", Content("虛構甲廠", "RMA1", ["E101"])), "寫錯（虛構）", "甲", T0.AddHours(2));
        var obsolete = IncidentWorkflow.MarkObsolete(Reviewed("IR-O", Content("虛構甲廠", "RMA1", ["E101"])), null, "甲", T0.AddHours(2));
        var revising = IncidentWorkflow.Revise(Reviewed("IR-R", Content("虛構甲廠", "RMA1", ["E101"])), "甲", T0.AddHours(2));
        var plant = Plant("plant-a", "虛構甲廠", Layout("RMA1", "STVA1"), Reviewed("IR-A1", Content("虛構甲廠", "RMA1", ["E101"])), draft, disabled, obsolete, revising);

        var items = SharedIncidents.Eligible([plant]);

        Assert.Equal(["IR-A1", "IR-R"], items.Select(i => i.Record.Id));
        Assert.All(items, i => Assert.Equal("RM", i.DeviceType));
        Assert.Equal(1, items.Single(i => i.Record.Id == "IR-R").Version.Rev); // 修訂中以上一版為準
    }

    [Fact]
    public void 候選組_同設備種類且同警報代碼_至少2個廠_代碼不分大小寫與全半形()
    {
        var items = SharedIncidents.Eligible(ThreePlants());

        var group = Assert.Single(SharedIncidents.FindGroups(items, null, SharedIncidents.DefaultThreshold));

        Assert.Equal("RM", group.DeviceType);
        Assert.Equal(2, group.PlantCount);
        Assert.Equal(["IR-A1", "IR-A2", "IR-B1"], group.Items.Select(i => i.Record.Id).Order());
        Assert.Equal(["E101"], group.CommonAlarmCodes);
        Assert.Null(group.BestSimilarity);
    }

    [Fact]
    public void 候選組_只有一個廠或設備種類推不出時不列出()
    {
        var plants = new List<PlantIncidents>
        {
            Plant("plant-a", "虛構甲廠", Layout("RMA1", "STVA1"),
                Reviewed("IR-A1", Content("虛構甲廠", "RMA1", ["E101"])), Reviewed("IR-A2", Content("虛構甲廠", "RMA1", ["E101"]))),
            Plant("plant-b", "虛構乙廠", Layout("RMB1", "STVB1"), Reviewed("IR-B1", Content("虛構乙廠", "不在Layout", ["E101"]))),
        };

        Assert.Empty(SharedIncidents.FindGroups(SharedIncidents.Eligible(plants), null, SharedIncidents.DefaultThreshold));
    }

    [Fact]
    public void 候選組_代碼不同但現象相似度達門檻時成組_未達時不成組()
    {
        var plants = new List<PlantIncidents>
        {
            Plant("plant-a", "虛構甲廠", Layout("RMA1", "STVA1"), Reviewed("IR-A1", Content("虛構甲廠", "RMA1", ["E101"], "RM 走行中突然停止（虛構）"))),
            Plant("plant-b", "虛構乙廠", Layout("RMB1", "STVB1"), Reviewed("IR-B1", Content("虛構乙廠", "RMB1", ["E202"], "RM 行走時停住（虛構）"))),
        };
        var items = SharedIncidents.Eligible(plants);
        float[][] similar = [Vectors.Normalize([1f, 0.2f]), Vectors.Normalize([1f, 0.25f])];
        float[][] different = [Vectors.Normalize([1f, 0f]), Vectors.Normalize([0f, 1f])];

        var group = Assert.Single(SharedIncidents.FindGroups(items, similar, 0.8));
        Assert.Empty(group.CommonAlarmCodes);
        Assert.True(group.BestSimilarity > 0.99f);
        Assert.Empty(SharedIncidents.FindGroups(items, different, 0.8));
        Assert.Empty(SharedIncidents.FindGroups(items, null, 0.8)); // 向量搜尋不能用時只依代碼
    }

    [Fact]
    public void 手動組成_至少2個廠_設備種類必須是RM_STV_AGC()
    {
        var items = SharedIncidents.Eligible(ThreePlants());
        var aOnly = items.Where(i => i.PlantKey == "plant-a").ToList();

        Assert.Throws<InvalidOperationException>(() => SharedIncidents.ManualGroup(aOnly, "RM"));
        Assert.Throws<ArgumentException>(() => SharedIncidents.ManualGroup(items, "電梯"));
        var g = SharedIncidents.ManualGroup(items.Where(i => i.Record.Id is "IR-A1" or "IR-C1").ToList(), "AGC");
        Assert.Equal(2, g.PlantCount);
        Assert.Equal("AGC", g.DeviceType);
    }

    [Fact]
    public void 建立共用條目_清掉廠別欄位與處理人和發生時間_代碼取聯集_記涵蓋廠數與來源對照()
    {
        var plants = ThreePlants();
        var group = SharedIncidents.FindGroups(SharedIncidents.Eligible(plants), null, SharedIncidents.DefaultThreshold)[0];
        var baseItem = group.Items.First(i => i.Record.Id == "IR-B1");

        var (record, map) = SharedIncidents.Create(group, baseItem, "RM", "跨廠工程師", T0.AddDays(1), "SI-1");

        Assert.Equal(IncidentSource.Shared, record.Source);
        Assert.Equal(IncidentStatus.Draft, record.Status);
        Assert.Equal(2, record.PlantCount);
        var w = record.Work!;
        Assert.Equal("", w.Plant);
        Assert.Equal("", w.CaseName);
        Assert.Empty(w.Events);
        Assert.Empty(w.Devices);
        Assert.Equal("", w.Handler);
        Assert.Equal("", w.OccurredFrom + w.OccurredTo);
        Assert.Equal("約 30 分鐘", w.Downtime);
        Assert.Equal("走行馬達過載（虛構）", w.Cause);
        Assert.Equal(["E101"], w.AlarmCodes); // E101、e101、Ｅ１０１ 是同一個代碼，只留組內第一筆的寫法
        Assert.Equal("RM", map.DeviceType);
        Assert.Equal(["plant-a/IR-A1/1", "plant-a/IR-A2/1", "plant-b/IR-B1/1"], map.Sources.Select(s => $"{s.PlantKey}/{s.IncidentId}/{s.Rev}").Order());
        Assert.Throws<ArgumentException>(() => SharedIncidents.Create(group, baseItem, "", "跨廠工程師", T0));
    }

    [Fact]
    public void 掃描_找到廠名_設備編號與別名_完整詞比對_2字以上()
    {
        var plants = ThreePlants();
        var clean = SharedIncidents.Strip(Content("虛構甲廠", "RMA1", ["E101"]));
        Assert.Empty(SharedIncidents.ScanPlantInfo(clean, plants));

        var dirty = clean with
        {
            Symptom = "虛構乙廠的 RMB1 停止",
            Cause = "A-RM1 的馬達過載",
            Disposal = "檢查 RMA10 與 XRMC1 的軌道", // RMA10、XRMC1 不是完整詞，不算
        };
        var hits = SharedIncidents.ScanPlantInfo(dirty, plants);

        Assert.Contains("「現象」含有廠別名稱「虛構乙廠」", hits);
        Assert.Contains("「現象」含有設備編號「RMB1」", hits);
        Assert.Contains("「原因」含有設備別名「A-RM1」", hits);
        Assert.DoesNotContain(hits, h => h.StartsWith("「處置」", StringComparison.Ordinal));
    }

    [Fact]
    public void 掃描_不分大小寫與全半形_1個字的編號不比對_應刪欄位有內容時提醒()
    {
        var plants = new List<PlantIncidents> { Plant("p", "虛構廠", [new() { Id = "R", Type = LayoutElementType.Rm }, new() { Id = "RMZ9", Type = LayoutElementType.Rm }]) };
        var content = new IncidentContent { Symptom = "R 停止；ｒｍｚ９ 也停止", Handler = "某人（虛構）", Devices = ["RMZ9"] };

        var hits = SharedIncidents.ScanPlantInfo(content, plants);

        Assert.Contains("「現象」含有設備編號「RMZ9」", hits);
        Assert.DoesNotContain(hits, h => h.Contains("「R」", StringComparison.Ordinal));
        Assert.Contains("「處理人」應該空白", hits);
        Assert.Contains("「相關設備」應該空白", hits);
    }

    [Fact]
    public void 審核_掃描到廠別資訊或沒有確認時擋下_確認後可以通過並記入經過()
    {
        var plants = ThreePlants();
        var group = SharedIncidents.FindGroups(SharedIncidents.Eligible(plants), null, SharedIncidents.DefaultThreshold)[0];
        var (record, _) = SharedIncidents.Create(group, group.Items[0], "RM", "跨廠工程師", T0.AddDays(1), "SI-1");

        Assert.Contains("工程師還沒有確認不含廠別資訊", SharedIncidents.Check(record, "審核者", plants, false).Blocks);
        var dirty = IncidentWorkflow.SaveWork(record, record.Work! with { Symptom = "RMB1 停止" }, "跨廠工程師", T0.AddDays(1));
        Assert.Contains(SharedIncidents.Check(dirty, "審核者", plants, true).Blocks, b => b.Contains("RMB1", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => SharedIncidents.Approve(dirty, "審核者", plants, true, T0.AddDays(2)));

        var approved = SharedIncidents.Approve(record, "審核者", plants, true, T0.AddDays(2));

        Assert.Equal(IncidentStatus.Reviewed, approved.Status);
        Assert.Contains("已確認不含廠別資訊", approved.History[^1].Note);
        Assert.Equal("2 個廠的異常紀錄彙整；審核：審核者，2030-01-13", SharedIncidents.SourceText(approved));
    }

    [Fact]
    public void 存放_共用條目格式版本3_舊版程式讀到時提示更新_來源對照存在Knowledge以外()
    {
        var plants = ThreePlants();
        var group = SharedIncidents.FindGroups(SharedIncidents.Eligible(plants), null, SharedIncidents.DefaultThreshold)[0];
        var (record, map) = SharedIncidents.Create(group, group.Items[0], "RM", "跨廠工程師", T0.AddDays(1), "SI-1");
        var knowledge = Path.Combine(_tmp.Path, "Knowledge");
        var sources = Path.Combine(_tmp.Path, SharedIncidents.SourcesFolder);

        var store = new IncidentStore(SharedIncidents.IncidentFolder(knowledge, "RM"));
        store.Save(record, null);
        SharedIncidents.SaveSourceMap(sources, map);

        Assert.True(File.Exists(Path.Combine(knowledge, "shared", "RM", "incidents", "SI-1.json")));
        Assert.Contains("\"formatVersion\": 3", File.ReadAllText(store.PathOf("SI-1")));
        Assert.Contains("\"plantCount\": 2", File.ReadAllText(store.PathOf("SI-1")));
        var loaded = Assert.Single(store.LoadAll().Records).Record;
        Assert.Equal(IncidentSource.Shared, loaded.Source);
        Assert.Equal(2, loaded.PlantCount);
        Assert.Equal(3, SharedIncidents.LoadSourceMap(sources, "RM", "SI-1")!.Sources.Count);
        Assert.DoesNotContain(Directory.EnumerateFiles(knowledge, "*", SearchOption.AllDirectories),
            f => File.ReadAllText(f).Contains("IR-A1", StringComparison.Ordinal)); // 原始紀錄編號不在共用層
        Assert.Throws<IOException>(() => SharedIncidents.SaveSourceMap(sources, map));
        Assert.Contains("\"formatVersion\": 1", IncidentStore.Serialize(Reviewed("IR-Z", Content("虛構甲廠", "RMA1", ["E101"]))));
    }
}
