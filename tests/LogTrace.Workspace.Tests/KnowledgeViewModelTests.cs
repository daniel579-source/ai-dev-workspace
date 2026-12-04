using LogTrace.Tests.Support;

namespace LogTrace.Workspace.Tests;

// 知識庫第一版（#80，ADR-0013 第 2 點）。測試資料：tests/fixtures/playback-prototype 的 plant.json 與 plant.kb.csv（虛構）
public sealed class KnowledgeViewModelTests : IDisposable
{
    readonly TempFolder _tmp = new();
    readonly MainViewModel _vm;
    readonly string _plants;

    public KnowledgeViewModelTests()
    {
        _vm = new MainViewModel(new SettingsStore(Path.Combine(_tmp.Path, "settings.json")), new FakeUserInteraction(), Path.Combine(_tmp.Path, "Cases"), _ => false);
        _plants = Directory.CreateDirectory(Path.Combine(_tmp.Path, "Plants")).FullName;
    }

    public void Dispose()
    {
        _vm.Dispose();
        _tmp.Dispose();
    }

    string KbPath => Path.Combine(_plants, "範例廠.kb.csv");

    async Task OpenCase(bool withKnowledge = true, bool builtIn = false)
    {
        var fixture = TempFolder.Fixture("playback-prototype");
        if (!builtIn) File.Copy(Path.Combine(fixture, "plant.json"), Path.Combine(_plants, "範例廠.json")); // 有設定檔時選內建預設會先詢問
        if (withKnowledge) File.Copy(Path.Combine(fixture, "plant.kb.csv"), KbPath);
        _vm.RefreshPlants();
        _vm.SelectedPlant = builtIn ? _vm.Plants.Single(p => p.Path is null) : _vm.Plants.Single(p => p.Path is not null);
        _vm.NewCaseName = "知識庫";
        _vm.CreateCaseCommand.Execute(null);
        _vm.ImportSource = Path.Combine(fixture, "logs");
        await _vm.ImportCommand.ExecuteAsync(null);
    }

    void Select(string text) => _vm.SelectedEvent = _vm.Events.First(e => e.Event.Message.Contains(text));

    [Fact]
    public async Task 開啟案件時讀取廠別的知識庫_面板列出全部()
    {
        await OpenCase();

        Assert.Equal(["E101", "E101", "E301"], _vm.KnowledgeResults.Select(e => e.Code));
        Assert.Contains("3 筆", _vm.KnowledgeStatus);
        Assert.Contains("範例廠.kb.csv", _vm.KnowledgeStatus);
        Assert.Empty(_vm.KnowledgeIssues);
    }

    [Fact]
    public async Task 詳細資訊顯示警報代碼的說明處置與出處_同一代碼多列都顯示()
    {
        await OpenCase();

        Select("警報發生 SSCA01 E101");

        var detail = _vm.SelectedDetail;
        Assert.Contains("知識庫（警報代碼 E101）：", detail);
        Assert.Contains("說明：搬送機行走馬達過載（虛構）", detail);
        Assert.Contains("處置：停止搬送機後檢查行走馬達與減速機", detail);
        Assert.Contains("出處：虛構維修手冊 第 3 章", detail);
        Assert.Contains("說明：站點輸送馬達過載（虛構；站點發生時）", detail);
        Assert.EndsWith("警報發生 SSCA01 E101", detail.TrimEnd()); // 訊息仍在最後（醒目標示的位置依此計算）
    }

    [Fact]
    public async Task 代碼不在知識庫中_明確說明_不推測()
    {
        await OpenCase();

        Select("警報發生 A-02 E205");

        Assert.Contains("知識庫（警報代碼 E205）：知識庫中沒有這個代碼", _vm.SelectedDetail);
        Assert.DoesNotContain("說明：", _vm.SelectedDetail);
    }

    [Fact]
    public async Task 沒有警報代碼的事件_不顯示知識庫()
    {
        await OpenCase();

        Select("讀到棧板條碼 PLT-EX-0001");

        Assert.DoesNotContain("知識庫", _vm.SelectedDetail);
    }

    [Fact]
    public async Task 廠別沒有知識庫檔時_面板與詳細資訊都說明_其他功能照常()
    {
        await OpenCase(withKnowledge: false);

        Assert.Contains("這個廠別沒有知識庫", _vm.KnowledgeStatus);
        Assert.Contains("範例廠.kb.csv", _vm.KnowledgeStatus); // 告訴使用者可以放在哪裡
        Assert.Empty(_vm.KnowledgeResults);
        Select("警報發生 SSCA01 E101");
        Assert.Contains("知識庫：這個廠別沒有知識庫", _vm.SelectedDetail);
    }

    [Fact]
    public async Task 內建預設的案件沒有知識庫()
    {
        await OpenCase(builtIn: true);

        Assert.Contains("這個廠別沒有知識庫", _vm.KnowledgeStatus);
    }

    [Fact]
    public async Task 關鍵字搜尋_不分大小寫與全半形()
    {
        await OpenCase();

        _vm.KnowledgeQuery = "馬達 ｅ101";
        _vm.SearchKnowledgeCommand.Execute(null);

        Assert.Equal(2, _vm.KnowledgeResults.Count);
        Assert.Contains("符合 2 筆", _vm.KnowledgeStatus);

        _vm.KnowledgeQuery = "";
        _vm.SearchKnowledgeCommand.Execute(null);
        Assert.Equal(3, _vm.KnowledgeResults.Count);
    }

    [Fact]
    public async Task 別名或俗稱_可以搜尋到_詳細資訊不顯示()
    {
        // #190：別名只用於搜尋（ADR-0022 第 5 點 2026-11-18 補充）
        await OpenCase();
        File.WriteAllText(KbPath, "代碼,說明,處置,出處,別名或俗稱\nE205,站點輸送逾時（虛構）,,,輸送卡卡、跑不動\n");
        _vm.ReloadKnowledgeCommand.Execute(null);

        _vm.KnowledgeQuery = "跑不動";
        _vm.SearchKnowledgeCommand.Execute(null);
        Assert.Equal(["E205"], _vm.KnowledgeResults.Select(e => e.Code));

        Select("警報發生 A-02 E205");
        Assert.Contains("說明：站點輸送逾時（虛構）", _vm.SelectedDetail);
        Assert.DoesNotContain("跑不動", _vm.SelectedDetail);
        Assert.DoesNotContain("輸送卡卡", _vm.SelectedDetail);
    }

    [Fact]
    public async Task 重新載入_讀到修改後的內容_格式有誤的列列出行號與原因()
    {
        await OpenCase();

        File.WriteAllText(KbPath, "代碼,說明,處置,出處\nE205,站點輸送逾時（虛構）,,\nE999,,,\n");
        _vm.ReloadKnowledgeCommand.Execute(null);

        Assert.Equal(["E205"], _vm.KnowledgeResults.Select(e => e.Code));
        Assert.Equal(["第 3 行：沒有填說明"], _vm.KnowledgeIssues);
        Assert.Equal("第 3 行：沒有填說明", _vm.KnowledgeIssuesText); // 畫面上可以選取、複製
        Assert.Contains("1 列格式有誤", _vm.KnowledgeStatus);
        Select("警報發生 A-02 E205");
        Assert.Contains("說明：站點輸送逾時（虛構）", _vm.SelectedDetail);
    }

    [Fact]
    public async Task 關閉案件後清空()
    {
        await OpenCase();

        _vm.CloseCaseCommand.Execute(null);

        Assert.Empty(_vm.KnowledgeResults);
        Assert.Equal("請開啟案件。", _vm.KnowledgeStatus);
        Assert.False(_vm.ReloadKnowledgeCommand.CanExecute(null));
    }

    // ---- 電文／代碼對照表（ADR-0021，#156）：內容全部是虛構的 ----

    const string SpecHeader = "設備種類,類別,代碼或名稱,意義（原文）,意義（中文）,出處,規格書版本,狀態,審核者,審核日期";

    void WriteSpec(string relative, params string[] rows)
    {
        var path = Path.Combine(_tmp.Path, "Knowledge", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\r\n", [SpecHeader, .. rows]), new System.Text.UTF8Encoding(true));
    }

    [Fact]
    public async Task 對照表_依事件對應到的設備種類查詢_翻譯與待確認標示_面板列出統計與有誤的列()
    {
        WriteSpec(@"shared\STV\stv.csv",
            "STV,錯誤碼,E101,走行モータ過負荷（虛構）,行走馬達過載（虛構）,虛構 STV 通信仕樣書 3.2 節 p.18,v2.1,已審核,工程師甲,2030-01-11",
            "STV,錯誤碼,,缺代碼（虛構）,,p.1,v2.1,已審核,,");
        WriteSpec(@"shared\RM\rm.csv",
            "RM,錯誤碼,E101,荷役異常（虛構）,,虛構 RM 通信仕樣書 p.42,v1.0,已審核,工程師乙,2030-01-10");
        WriteSpec(@"plants\範例廠\plant.csv",
            "STV,錯誤碼,E205,本廠自訂說明（虛構）,,虛構廠內文件 p.1,2030-01,待確認,,");
        await OpenCase();

        Select("警報發生 SSCA01 E101"); // SSCA01 是搬送機（STV）
        var detail = _vm.SelectedDetail;
        Assert.Contains("對照表（STV 錯誤碼 E101）：走行モータ過負荷（虛構）", detail);
        Assert.Contains("中文（翻譯）：行走馬達過載（虛構）", detail);
        Assert.Contains("出處：虛構 STV 通信仕樣書 3.2 節 p.18（規格書 v2.1）", detail);
        Assert.DoesNotContain("荷役異常", detail); // RM 的同一代碼不列出

        Select("警報發生 A-02 E205"); // 站點：對應不到 RM 或 STV，列出所有種類
        Assert.Contains("狀態：待確認（尚未審核，不當作確定的說明）", _vm.SelectedDetail);

        Assert.Contains("對照表 3 個檔、3 筆（已審核 2、待確認 1；翻譯 1）；1 列有誤，沒有使用", _vm.KnowledgeStatus);
        Assert.Contains(_vm.KnowledgeIssues, i => i.Contains(@"shared\STV\stv.csv 第 3 行：沒有填代碼或名稱"));
        Assert.Contains(_vm.KnowledgeResults, e => e.Code == "[RM] E101" && e.Source.Contains("（規格書 v1.0）"));
        _vm.KnowledgeQuery = "行走";
        _vm.SearchKnowledgeCommand.Execute(null);
        Assert.Equal(["E101", "[STV] E101"], _vm.KnowledgeResults.Select(e => e.Code)); // 知識庫與對照表一起搜尋
    }

    [Fact]
    public async Task 對照表的欄位值_面板顯示電文與欄位_不依警報代碼顯示在詳細資訊()
    {
        var path = Path.Combine(_tmp.Path, "Knowledge", @"shared\STV\stv.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "設備種類,類別,電文,欄位,代碼或名稱,意義（原文）,出處,規格書版本,狀態\r\n"
            + "STV,結果碼,T20～T30,結果碼,E101,欄位值（虛構）,虛構 STV 通信仕樣書 p.17,v2.1,待確認", new System.Text.UTF8Encoding(true));
        await OpenCase();

        Select("警報發生 SSCA01 E101");
        Assert.DoesNotContain("欄位值（虛構）", _vm.SelectedDetail); // 欄位值不當作警報代碼（ADR-0021 第 4 點 2026-11-18 補充）

        _vm.KnowledgeQuery = "T20";
        _vm.SearchKnowledgeCommand.Execute(null);
        var e = Assert.Single(_vm.KnowledgeResults);
        Assert.Equal("[STV] E101", e.Code);
        Assert.Equal("結果碼；電文 T20～T30；欄位 結果碼；待確認", e.Action);
    }

    [Fact]
    public async Task 流程步驟_面板搜尋顯示流程前一步與下一步_未審核提醒對照原文_統計含兩次轉寫_不依警報代碼顯示()
    {
        // ADR-0021 第 10 點（#248）：內容全部是虛構的
        const string header = "設備種類,類別,流程名稱,代碼或名稱,條件,下一步,意義（原文）,出處,規格書版本,狀態";
        string[] rows =
        [
            "STV,流程步驟,虛構入庫流程,讀取條碼,讀取成功,E101,讀取條碼（虛構）,虛構廠規格書 p.10,v1,已審核",
            "STV,流程步驟,虛構入庫流程,E101,到位,完成,E101 步驟（虛構）,虛構廠規格書 p.11,v1,待確認",
        ];
        foreach (var relative in new[] { @"plants\範例廠\flow.csv", @"plants\範例廠\比對\flow.csv" })
        {
            var path = Path.Combine(_tmp.Path, "Knowledge", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Join("\r\n", [header, .. rows]), new System.Text.UTF8Encoding(true));
        }
        await OpenCase();

        Assert.Contains("流程 1 個、步驟 2 列；兩次轉寫：一致 1、不一致 0、只在一次中 0", _vm.KnowledgeStatus);
        Select("警報發生 SSCA01 E101");
        Assert.DoesNotContain("E101 步驟", _vm.SelectedDetail); // 流程步驟不當作警報代碼

        _vm.KnowledgeQuery = "到位";
        _vm.SearchKnowledgeCommand.Execute(null);
        var e = Assert.Single(_vm.KnowledgeResults);
        Assert.Equal("[STV] E101", e.Code);
        Assert.Equal("流程步驟；流程「虛構入庫流程」；待確認（尚未審核，請對照原文頁碼）\n條件：到位\n前一步：讀取條碼（虛構廠規格書 p.10）\n下一步：完成", e.Action);
        Assert.Equal("虛構廠規格書 p.11（規格書 v1）", e.Source);
    }

    [Fact]
    public async Task 流程步驟的發送電文_面板顯示_在LOG中搜尋以LOG關鍵字或電文名稱放進全部包含_其他篩選保留()
    {
        // ADR-0021 第 10 點 2026-12-04 補充（#254）：內容全部是虛構的
        const string header = "設備種類,類別,流程名稱,代碼或名稱,條件,下一步,發送電文,資料項目,意義（原文）,出處,規格書版本,狀態,LOG 關鍵字";
        var path = Path.Combine(_tmp.Path, "Knowledge", @"plants\範例廠\flow.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\r\n", header,
            "STV,流程步驟,虛構回報流程,入庫完成,完成,更新庫存,虛構入庫完成回報,棧板號、儲位,入庫完成（虛構）,虛構廠規格書 p.20,v1,待確認,SSCA01",
            "STV,流程步驟,虛構回報流程,更新庫存,,圖中未標示,,,更新庫存（虛構）,虛構廠規格書 p.20,v1,待確認,"), new System.Text.UTF8Encoding(true));
        await OpenCase();
        _vm.SearchCaseSensitive = true;

        _vm.KnowledgeQuery = "虛構回報流程";
        _vm.SearchKnowledgeCommand.Execute(null);
        Assert.Equal(2, _vm.KnowledgeResults.Count);
        var send = _vm.KnowledgeResults[0];
        Assert.EndsWith("\n下一步：更新庫存\n發送：虛構入庫完成回報（棧板號、儲位）\nLOG 關鍵字：SSCA01", send.Action);

        Assert.False(_vm.SearchSendInLogCommand.CanExecute(null)); // 沒有選取
        _vm.SelectedKnowledgeResult = _vm.KnowledgeResults[1];
        Assert.False(_vm.SearchSendInLogCommand.CanExecute(null)); // 沒有發送電文
        _vm.SelectedKnowledgeResult = send;
        Assert.True(_vm.SearchSendInLogCommand.CanExecute(null));
        _vm.SearchAnyOf = "其他";
        _vm.SearchRegex = true;

        await _vm.SearchSendInLogCommand.ExecuteAsync(null);

        Assert.Equal(("SSCA01", "", "", false, true), (_vm.SearchAllOf, _vm.SearchAnyOf, _vm.SearchNoneOf, _vm.SearchRegex, _vm.SearchCaseSensitive));
        Assert.StartsWith("已在 LOG 中搜尋「SSCA01」（LOG 關鍵字）；結果在事件清單", _vm.KnowledgeStatus);
        Assert.Contains("符合", _vm.SearchStatus);
    }

    [Fact]
    public async Task 沒有對照表時_狀態列說明_詳細資訊不多出對照表段落()
    {
        await OpenCase();

        Assert.Contains("沒有對照表", _vm.KnowledgeStatus);
        Select("警報發生 SSCA01 E101");
        Assert.DoesNotContain("對照表", _vm.SelectedDetail);
    }
}
