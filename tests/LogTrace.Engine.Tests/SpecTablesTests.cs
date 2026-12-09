using System.Text;
using LogTrace.Engine.Knowledge;
using LogTrace.Tests.Support;

namespace LogTrace.Engine.Tests;

// 電文／代碼對照表（ADR-0021）。內容全部是虛構的，不是任何真實規格書。
public sealed class SpecTablesTests
{
    const string Header = "設備種類,類別,代碼或名稱,意義（原文）,意義（中文）,出處,規格書版本,狀態,審核者,審核日期";

    static (string, byte[], string?) File(string name, string? folderDevice, params string[] lines) =>
        (name, Encoding.UTF8.GetBytes(string.Join("\r\n", lines)), folderDevice);

    [Fact]
    public void 共用與各廠補充_讀取後依代碼查詢_依設備種類過濾_翻譯與待確認可以分辨()
    {
        var t = SpecTables.Parse(
        [
            File(@"shared\RM\rm.csv", "RM", Header,
                ",錯誤碼,E01,荷役異常（虛構）,貨叉動作異常（虛構）,虛構 RM 通信仕樣書 第 5 章 p.42,v1.0,已審核,工程師甲,2030-01-10",
                "RM,狀態碼,S10,運転中（虛構）,運轉中（虛構）,虛構 RM 通信仕樣書 第 4 章 p.30,v1.0,待確認,,"),
            File(@"shared\STV\stv.csv", "STV", Header,
                "STV,錯誤碼,E01,走行異常（虛構）,,虛構 STV 通信仕樣書 3.2 節 p.18,v2.1,已審核,工程師乙,2030-01-11"),
            File(@"plants\範例廠\plant.csv", null, Header,
                "STV,錯誤碼,E99,本廠自訂（虛構）,,虛構廠內說明 p.1,2030-01,已審核,工程師丙,2030-01-12"),
        ]);

        Assert.Empty(t.Issues);
        Assert.Equal(4, t.Entries.Count);
        Assert.Equal(["RM", "STV"], t.Lookup("e01").Select(e => e.Device)); // 不分大小寫；沒有指定設備時兩種都列出
        var rm = Assert.Single(t.Lookup("Ｅ０１", ["RM"])); // 全形半形相同；只查 RM
        Assert.Equal(("RM", "貨叉動作異常（虛構）", true, true), (rm.Device, rm.Chinese, rm.IsTranslated, rm.IsReviewed));
        Assert.False(t.Lookup("S10").Single().IsReviewed);
        Assert.Equal("E99", Assert.Single(t.Search("本廠")).Code);
        Assert.Equal("對照表 3 個檔、4 筆（已審核 3、待確認 1；翻譯 2）", t.Summary);
    }

    [Fact]
    public void 各廠補充可以用其他設備種類_只供搜尋不依警報代碼顯示_共用資料夾仍限三種()
    {
        // #261：各廠專屬規格書描述 RM／STV／AGC 以外的設備或系統（名稱為虛構）
        var t = SpecTables.Parse(
        [
            File(@"shared\RM\rm.csv", "RM", Header,
                "XCV,錯誤碼,E01,意義（虛構）,,p.1,v1,已審核,,"),                  // 第 2 行：共用資料夾仍限三種
            File(@"plants\範例廠\wcs.csv", null, Header,
                "xcv,錯誤碼,E01,輸送異常（虛構）,,虛構廠軟體規格書 p.3,v1,待確認,,",  // 小寫也可以，存成大寫
                "LIFT-2,狀態碼,S01,待機（虛構）,,虛構廠軟體規格書 p.4,v1,待確認,,",
                ",錯誤碼,E02,意義（虛構）,,p.5,v1,待確認,,",                         // 第 4 行：各廠補充必填
                "輸送機,錯誤碼,E03,意義（虛構）,,p.6,v1,待確認,,",                   // 第 5 行：只能用英數字
                "STV,錯誤碼,E01,走行異常（虛構）,,虛構廠軟體規格書 p.7,v1,待確認,,"),
        ]);

        var errors = t.Issues.Where(i => !i.Warning).Select(i => (i.File, i.Line, i.Reason)).ToList();
        Assert.Contains((@"shared\RM\rm.csv", 2, "設備種類「XCV」不是 RM、STV 或 AGC"), errors);
        Assert.Contains((@"plants\範例廠\wcs.csv", 4, "沒有填設備種類"), errors);
        Assert.Contains(errors, e => e.Line == 5 && e.Reason.Contains("只能用英數字"));
        Assert.Equal(3, errors.Count);
        Assert.Equal(["XCV", "LIFT-2", "STV"], t.Entries.Select(e => e.Device));
        Assert.Equal(["STV"], t.Lookup("E01").Select(e => e.Device)); // 對應不到設備時也不列出其他設備種類
        Assert.Empty(t.Lookup("S01"));
        Assert.Equal("XCV", Assert.Single(t.Search("輸送異常")).Device); // 面板搜尋找得到
    }

    [Fact]
    public void 格式有誤的列不使用_重複不使用_同一代碼意義不同兩列都留下並提醒_沒有版本提醒()
    {
        var t = SpecTables.Parse(
        [
            File(@"shared\AGC\agc.csv", "AGC", Header,
                "AGC,錯誤碼,,意義（虛構）,,p.1,v1,已審核,,",             // 第 2 行：沒有代碼
                "AGC,錯誤碼,A1,,,p.1,v1,已審核,,",                         // 第 3 行：沒有原文
                "AGC,錯誤碼,A2,意義（虛構）,,,v1,已審核,,",                 // 第 4 行：沒有出處
                "RM,錯誤碼,A3,意義（虛構）,,p.1,v1,已審核,,",               // 第 5 行：設備和資料夾不同
                "AGC,錯誤碼,A4,意義（虛構）,,p.1,v1,完成,,",                // 第 6 行：狀態不對
                "AGC,錯誤碼,A5,停止（虛構）,,p.2,v1,已審核,,",
                "AGC,錯誤碼,A5,停止（虛構）,,p.2,v1,已審核,,",              // 第 8 行：重複
                "AGC,錯誤碼,A5,暫停（虛構）,,p.3,v1,待確認,,",              // 第 9 行：同一代碼意義不同
                "AGC,錯誤碼,A6,意義（虛構）,,p.4,,已審核,,"),               // 第 10 行：沒有版本
            File(@"plants\範例廠\x.csv", null, "類別,代碼或名稱,意義（原文）,出處,狀態", "錯誤碼,B1,意義,p.1,已審核"), // 缺設備種類欄
        ]);

        var errors = t.Issues.Where(i => !i.Warning).Select(i => (i.Line, i.Reason)).ToList();
        Assert.Contains((2, "沒有填代碼或名稱"), errors);
        Assert.Contains((3, "沒有填意義（原文）"), errors);
        Assert.Contains((4, "沒有填出處"), errors);
        Assert.Contains(errors, e => e.Line == 5 && e.Reason.Contains("和資料夾「AGC」不同"));
        Assert.Contains(errors, e => e.Line == 6 && e.Reason.Contains("狀態「完成」"));
        Assert.Contains(errors, e => e.Line == 8 && e.Reason.Contains("重複"));
        Assert.Contains(t.Issues, i => i.File.EndsWith("x.csv") && i.Reason.Contains("標題列缺少「設備種類」欄"));
        var warnings = t.Issues.Where(i => i.Warning).Select(i => i.Line).ToList();
        Assert.Equal([9, 10], warnings);
        Assert.Equal(2, t.Lookup("A5").Count); // 意義不同的兩列都顯示
        Assert.Contains("7 列有誤，沒有使用；2 處需要注意", t.Summary); // 6 列＋缺標題欄的檔案
    }

    [Fact]
    public void 電文與欄位_參與重複判斷_警報代碼查表不列欄位值_搜尋可以找到()
    {
        const string h = "設備種類,類別,電文,欄位,代碼或名稱,意義（原文）,出處,規格書版本,狀態";
        var t = SpecTables.Parse(
        [
            File(@"shared\STV\stv.csv", "STV", h,
                "STV,結果碼,T20～T30,結果碼,00,正常完成（虛構）,p.17,v1,待確認",  // 第 2 行：共用的代碼表只列一次
                "STV,結果碼,T40,結果碼,00,搬送中止（虛構）,p.18,v1,待確認",       // 第 3 行：不同電文的同一代碼，不是重複
                "STV,結果碼,T40,狀態,00,待機（虛構）,p.18,v1,待確認",             // 第 4 行：同電文不同欄位
                "STV,結果碼,t40,結果碼,00,搬送中止（虛構）,p.18,v1,待確認",       // 第 5 行：完全重複（不分大小寫）
                "STV,結果碼,T40,結果碼,00,另一個意義（虛構）,p.19,v1,待確認",     // 第 6 行：同電文同欄位意義不同
                "STV,錯誤碼,,,00,走行異常（虛構）,p.20,v1,待確認"),               // 第 7 行：沒有電文與欄位（警報代碼）
        ]);

        Assert.Equal([(5, false), (6, true)], t.Issues.Select(i => (i.Line, i.Warning)));
        Assert.Contains(@"和 shared\STV\stv.csv 第 3 行重複", t.Issues[0].Reason);
        Assert.Equal(5, t.Entries.Count);
        Assert.Equal(("T20～T30", "結果碼"), (t.Entries[0].Telegram, t.Entries[0].Field));
        Assert.Equal("走行異常（虛構）", Assert.Single(t.Lookup("00")).Original); // 欄位值不當作警報代碼
        Assert.Equal([2], t.Search("t20").Select(e => e.Line));
        Assert.Equal([4], t.Search("T40 狀態").Select(e => e.Line));
    }

    [Fact]
    public void 沒有電文與欄位的舊格式照常讀取()
    {
        var t = SpecTables.Parse([File(@"shared\RM
m.csv", "RM", Header, "RM,錯誤碼,E01,異常（虛構）,,p.1,v1,已審核,,")]);
        var e = Assert.Single(t.Entries);
        Assert.Equal(("", ""), (e.Telegram, e.Field));
        Assert.Single(t.Lookup("E01"));
    }

    [Fact]
    public void 從知識庫資料夾讀取_半形括號標題_Big5_資料夾不存在時為空()
    {
        using var tmp = new TempFolder();
        Assert.Equal("沒有對照表", SpecTables.Load(tmp.Path, "範例廠").Summary);

        var rm = Directory.CreateDirectory(Path.Combine(tmp.Path, "shared", "RM")).FullName;
        System.IO.File.WriteAllText(Path.Combine(rm, "a.csv"), "代碼或名稱,意義(原文),出處,狀態\r\nE01,異常（虛構）,p.1,已審核", Encoding.UTF8);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var plant = Directory.CreateDirectory(Path.Combine(tmp.Path, "plants", "範例廠")).FullName;
        System.IO.File.WriteAllBytes(Path.Combine(plant, "b.csv"),
            Encoding.GetEncoding(950).GetBytes("設備種類,代碼或名稱,意義（原文）,出處,狀態\r\nSTV,E02,走行停止（虛構）,p.2,待確認"));
        Directory.CreateDirectory(Path.Combine(tmp.Path, "plants", "別廠"));

        var t = SpecTables.Load(tmp.Path, "範例廠");

        Assert.Equal([@"shared\RM\a.csv", @"plants\範例廠\b.csv"], t.Files);
        Assert.Equal(("RM", "異常（虛構）"), (t.Lookup("E01").Single().Device, t.Lookup("E01").Single().Original));
        Assert.Equal("走行停止（虛構）", t.Lookup("E02").Single().Original);
        Assert.Contains("沒有填規格書版本", t.Issues.First().Reason);
    }

    [Fact]
    public void 指令包的虛構範例輸出_通過檢查_沒有有誤的列()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(Path.Combine(dir.FullName, "LogTrace.slnx"))) dir = dir.Parent;
        var examples = Path.Combine(dir!.FullName, "tools", "spec-extract", "examples");

        var t = SpecTables.Parse(
        [
            ("expected-rm.csv", System.IO.File.ReadAllBytes(Path.Combine(examples, "expected-rm.csv")), "RM"),
            ("expected-stv.csv", System.IO.File.ReadAllBytes(Path.Combine(examples, "expected-stv.csv")), "STV"),
        ]);

        Assert.Empty(t.Issues);
        Assert.Equal(13, t.Entries.Count);
        Assert.Equal("貨叉動作異常／處置：確認貨叉位置感測器", t.Lookup("E01", ["RM"]).Single().Chinese);
        // 共用的結果碼只列一次，電文照規格書寫法；欄位值不當作警報代碼
        Assert.Equal(["T20、T30"], t.Search("正常完成").Select(e => e.Telegram));
        Assert.Empty(t.Lookup("51", ["STV"]));
        Assert.All(t.Entries, e => Assert.Equal(SpecTables.Pending, e.Status)); // Copilot 輸出一律待確認
    }

    // ---- 作業流程圖的步驟（ADR-0021 第 10 點，#248）：內容全部是虛構的 ----

    const string FlowHeader = "設備種類,類別,流程名稱,代碼或名稱,條件,下一步,意義（原文）,出處,規格書版本,狀態";

    [Fact]
    public void 流程步驟_分支不是重複_缺流程名稱不使用_不和警報代碼比對_搜尋包含條件與下一步_列出前一步()
    {
        var t = SpecTables.Parse(
        [
            File(@"plants\範例廠\flow.csv", null, FlowHeader,
                "STV,流程步驟,虛構入庫流程,讀取條碼,讀取成功,指派儲位,讀取條碼（虛構）,虛構廠規格書 p.10,v1,待確認",
                "STV,流程步驟,虛構入庫流程,讀取條碼,讀取失敗,退回入庫站,讀取條碼（虛構）,虛構廠規格書 p.10,v1,待確認",    // 分支：不是重複
                "STV,流程步驟,虛構入庫流程,讀取條碼,讀取成功,指派儲位,讀取條碼（虛構）,虛構廠規格書 p.10,v1,待確認",    // 第 4 行：重複
                "STV,流程步驟,虛構入庫流程,指派儲位,,E01,指派儲位（虛構）,虛構廠規格書 p.11,v1,已審核",
                "STV,流程步驟,,搬送,,圖中未標示,搬送（虛構）,虛構廠規格書 p.11,v1,待確認",                              // 第 6 行：沒有流程名稱
                "STV,錯誤碼,,E01,,,走行異常（虛構）,虛構廠規格書 p.20,v1,已審核"),
        ]);

        Assert.Equal([(4, "和 plants\\範例廠\\flow.csv 第 2 行重複，沒有使用"), (6, "流程步驟沒有填流程名稱")],
            t.Issues.Select(i => (i.Line, i.Reason)));
        Assert.Equal(4, t.Entries.Count);
        Assert.Equal("E01", Assert.Single(t.Lookup("E01")).Code); // 流程步驟的內容不當作警報代碼
        Assert.Empty(t.Lookup("指派儲位"));
        Assert.Equal(2, t.Search("退回入庫站").Count + t.Search("讀取成功").Count); // 下一步、條件都可以搜尋
        Assert.Equal(2, t.Search("虛構入庫流程 讀取條碼").Count);

        var assign = t.Entries.Single(e => e.Code == "指派儲位");
        Assert.True(assign.IsFlowStep);
        Assert.Equal([2], t.Previous(assign).Select(e => e.Line)); // 只有「讀取成功」的分支以這一步為下一步
        Assert.Empty(t.Previous(t.Entries[0]));
        Assert.Equal("對照表 1 個檔、4 筆（已審核 2、待確認 2；翻譯 0）；流程 1 個、步驟 3 列；沒有第二次轉寫；2 列有誤，沒有使用", t.Summary);
    }

    [Fact]
    public void 兩次轉寫_比較條件與下一步_列出不一致與只在一次中的步驟_已審核的不比較_第二次的錯誤列為注意()
    {
        var t = SpecTables.Parse(
        [
            File(@"plants\範例廠\flow.csv", null, FlowHeader,
                "STV,流程步驟,虛構流程,步驟甲,條件 A,步驟乙,甲（虛構）,p.1,v1,待確認",
                "STV,流程步驟,虛構流程,步驟甲,條件 B,步驟丙,甲（虛構）,p.1,v1,待確認",
                "STV,流程步驟,虛構流程,步驟乙,,步驟丁,乙（虛構）,p.1,v1,待確認",
                "STV,流程步驟,虛構流程,步驟丙,,步驟丁,丙（虛構）,p.2,v1,待確認",
                "STV,流程步驟,虛構流程,步驟丁,,圖中未標示,丁（虛構）,p.2,v1,已審核",
                "STV,流程步驟,虛構流程,步驟戊,,圖中未標示,戊（虛構）,p.3,v1,待確認"),
        ],
        [
            (@"plants\範例廠\比對\flow.csv", Encoding.UTF8.GetBytes(string.Join("\r\n", FlowHeader,
                "STV,流程步驟,虛構流程,步驟甲,條件B,步驟丙,甲（虛構）,p.1,v1,待確認",     // 分支順序不同、空白不同：一致
                "STV,流程步驟,虛構流程,步驟甲,條件 a,步驟乙,甲（虛構）,p.1,v1,待確認",
                "STV,流程步驟,虛構流程,步驟乙,,步驟丙,乙（虛構）,p.1,v1,待確認",          // 第 4 行：下一步不同
                "STV,流程步驟,虛構流程,步驟丁,,步驟戊,丁（虛構）,p.2,v1,待確認",          // 第一次已審核：不比較
                "STV,流程步驟,虛構流程,步驟己,,圖中未標示,己（虛構）,p.3,v1,待確認",      // 第 6 行：只在第二次
                "STV,流程步驟,虛構流程,步驟庚,,,,p.3,v1,待確認")),                        // 第 7 行：沒有原文
             @"plants\範例廠\flow.csv"),
            (@"plants\範例廠\比對\other.csv", Encoding.UTF8.GetBytes(FlowHeader), @"plants\範例廠\other.csv"),
        ]);

        Assert.Equal(6, t.Entries.Count); // 第二次轉寫不用於查詢
        Assert.Equal(new SpecTables.CompareCounts(1, 1, 3), t.Compared); // 甲一致；乙不一致；丙、戊只在第一次，己只在第二次
        var warnings = t.Issues.Where(i => i.Warning).Select(i => $"{i.File} {i.Line} {i.Reason}").ToList();
        Assert.Contains(@"plants\範例廠\flow.csv 4 兩次轉寫：流程「虛構流程」步驟「步驟乙」的條件、下一步或發送資料不一致（第二次在 plants\範例廠\比對\flow.csv 第 4 行）", warnings);
        Assert.Contains(@"plants\範例廠\flow.csv 5 兩次轉寫：流程「虛構流程」步驟「步驟丙」只在第一次中", warnings);
        Assert.Contains(@"plants\範例廠\比對\flow.csv 6 兩次轉寫：流程「虛構流程」步驟「步驟己」只在第二次中", warnings);
        Assert.Contains(@"plants\範例廠\比對\flow.csv 7 第二次轉寫：沒有填意義（原文）（不影響查詢）", warnings);
        Assert.Contains(@"plants\範例廠\比對\other.csv 1 第二次轉寫沒有對應的檔案（plants\範例廠\other.csv），沒有比較", warnings);
        Assert.DoesNotContain(warnings, w => w.Contains("步驟丁"));
        Assert.All(t.Issues, i => Assert.True(i.Warning));
        Assert.EndsWith("；流程 1 個、步驟 6 列；兩次轉寫：一致 1、不一致 1、只在一次中 3；6 處需要注意", t.Summary);
    }

    [Fact]
    public void 讀取知識庫資料夾_比對子資料夾是第二次轉寫_不用於查詢()
    {
        using var tmp = new TempFolder();
        var plant = Directory.CreateDirectory(Path.Combine(tmp.Path, "plants", "範例廠")).FullName;
        Directory.CreateDirectory(Path.Combine(plant, SpecTables.Compare));
        System.IO.File.WriteAllText(Path.Combine(plant, "flow.csv"),
            FlowHeader + "\r\nSTV,流程步驟,虛構流程,步驟甲,,步驟乙,甲（虛構）,p.1,v1,待確認", Encoding.UTF8);
        System.IO.File.WriteAllText(Path.Combine(plant, SpecTables.Compare, "flow.csv"),
            FlowHeader + "\r\nSTV,流程步驟,虛構流程,步驟甲,,步驟乙,甲（虛構）,p.1,v1,待確認", Encoding.UTF8);

        var t = SpecTables.Load(tmp.Path, "範例廠");

        Assert.Equal([@"plants\範例廠\flow.csv"], t.Files);
        Assert.Single(t.Entries);
        Assert.Equal(new SpecTables.CompareCounts(1, 0, 0), t.Compared);
        Assert.Empty(t.Issues);
    }

    [Fact]
    public void 指令包的虛構流程範例輸出_通過檢查_兩次轉寫的範例找出不一致()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(Path.Combine(dir.FullName, "LogTrace.slnx"))) dir = dir.Parent;
        var examples = Path.Combine(dir!.FullName, "tools", "spec-extract", "examples");

        var t = SpecTables.Parse(
            [("expected-flow.csv", System.IO.File.ReadAllBytes(Path.Combine(examples, "expected-flow.csv")), null)],
            [(@"比對\expected-flow.csv", System.IO.File.ReadAllBytes(Path.Combine(examples, "second-flow.csv")), "expected-flow.csv")]);

        Assert.DoesNotContain(t.Issues, i => !i.Warning);
        Assert.All(t.Entries, e => Assert.True(e.IsFlowStep));
        Assert.All(t.Entries, e => Assert.Equal(SpecTables.Pending, e.Status));
        // 兩張圖彙整成一份（#257）；第二次轉寫把一個分支的下一步讀錯，且沒有回答待確認問題（條件和電文沒有分開）
        Assert.Equal(2, t.Entries.Select(e => e.FlowName).Distinct().Count());
        Assert.Equal(10, t.Entries.Count);
        Assert.DoesNotContain(t.Entries, e => e.Original.Contains("請確認")); // 第一次轉寫的問題已在對話中確認
        Assert.Equal(new SpecTables.CompareCounts(7, 2, 0), t.Compared);
        Assert.Contains(t.Issues, i => i.Reason.Contains("步驟「讀取棧板條碼」的條件、下一步或發送資料不一致"));
        Assert.Contains(t.Issues, i => i.Reason.Contains("流程「虛構出庫作業」步驟「RM 出庫」的條件、下一步或發送資料不一致"));
        var send = t.Entries.Where(e => e.Send.Length > 0).ToList(); // 範例中箭頭上寫著送給上位的電文（#254）
        Assert.Equal([("RM 入庫", "完成回報", "入庫完成回報", "棧板號、儲位"), ("RM 出庫", "出庫完成", "出庫完成回報", "棧板號、出庫站")],
            send.Select(e => (e.Code, e.Condition, e.Send, e.Items)));
    }

    [Fact]
    public void 流程步驟的發送電文與資料項目_LOG關鍵字由工程師填_搜尋包含_兩次轉寫比較發送資料()
    {
        // ADR-0021 第 10 點 2026-12-04 補充（#254）：內容全部是虛構的；標題「LOG 關鍵字」不計空白
        const string header = "設備種類,類別,流程名稱,代碼或名稱,條件,下一步,發送電文,資料項目,意義（原文）,出處,規格書版本,狀態,LOG 關鍵字";
        var t = SpecTables.Parse(
        [
            File(@"plants\範例廠\flow.csv", null, header,
                "STV,流程步驟,虛構流程,步驟甲,完成,步驟乙,虛構完成回報,棧板號、儲位,甲（虛構）,p.1,v1,待確認,",
                "STV,流程步驟,虛構流程,步驟乙,,步驟丙,虛構狀態回報,設備號,乙（虛構）,p.1,v1,待確認,STATUS_RPT",
                "STV,流程步驟,虛構流程,步驟丙,,圖中未標示,,,丙（虛構）,p.2,v1,待確認,"),
        ],
        [
            (@"plants\範例廠\比對\flow.csv", Encoding.UTF8.GetBytes(string.Join("\r\n", header,
                "STV,流程步驟,虛構流程,步驟甲,完成,步驟乙,虛構完成回報,棧板號,甲（虛構）,p.1,v1,待確認,",   // 資料項目少一個
                "STV,流程步驟,虛構流程,步驟乙,,步驟丙,虛構狀態回報,設備號,乙（虛構）,p.1,v1,待確認,OTHER", // LOG 關鍵字不比較
                "STV,流程步驟,虛構流程,步驟丙,,圖中未標示,,,丙（虛構）,p.2,v1,待確認,")),
             @"plants\範例廠\flow.csv"),
        ]);

        Assert.DoesNotContain(t.Issues, i => !i.Warning);
        var a = t.Entries[0];
        Assert.Equal(("虛構完成回報", "棧板號、儲位", "", "虛構完成回報"), (a.Send, a.Items, a.LogKeyword, a.LogSearchTerm));
        var b = t.Entries[1];
        Assert.Equal(("STATUS_RPT", "STATUS_RPT"), (b.LogKeyword, b.LogSearchTerm)); // 有填 LOG 關鍵字時用它
        Assert.Equal("", t.Entries[2].LogSearchTerm);
        Assert.Equal([a], t.Search("完成回報"));
        Assert.Equal([b], t.Search("status_rpt"));
        Assert.Equal(new SpecTables.CompareCounts(2, 1, 0), t.Compared);
        Assert.Contains(t.Issues, i => i.Line == 2 && i.Reason.Contains("步驟「步驟甲」的條件、下一步或發送資料不一致"));
    }
}
