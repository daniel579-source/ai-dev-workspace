using System.Text;
using LogTrace.Measure;

// ADR-0031 第 7 點的量測（#238）。只用虛構資料。
// 用法：LogTrace.Measure --app <LogTrace.exe> --data-root <量測用資料夾> --logs <虛構七天份 LOG> --out <結果 .md> [--skip-app] [--skip-headless]
// 資料夾中還沒有案件時先匯入（約 5 分鐘）；之後重跑直接開啟。量測期間不要操作滑鼠與鍵盤。
Console.OutputEncoding = Encoding.UTF8;
if (args.Length > 0 && args[0] == "--ui-helper") return UiHelper.Run(args); // UI Automation 輔助處理程序（AppMeasure 呼叫）
string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
// 多廠共用的現象相似度門檻（#169）：LogTrace.Measure --shared-threshold <scenarios.json> --out <結果 .md>
if (Arg("--shared-threshold") is { } scenarios) return await SharedThreshold.RunAsync(scenarios, Arg("--out") ?? "shared-threshold.md");
var app = Arg("--app");
var dataRoot = Arg("--data-root");
var logs = Arg("--logs");
var output = Arg("--out");
if (app is null || dataRoot is null || logs is null || output is null)
{
    Console.WriteLine("用法：LogTrace.Measure --app <LogTrace.exe> --data-root <量測用資料夾> --logs <虛構七天份 LOG> --out <結果 .md> [--skip-app] [--skip-headless]");
    return 2;
}

var logFile = Path.ChangeExtension(output, ".log");
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
void Log(string line)
{
    var text = $"{DateTime.Now:HH:mm:ss} {line}";
    Console.WriteLine(text);
    File.AppendAllText(logFile, text + Environment.NewLine, Encoding.UTF8);
}

var rows = new List<MeasureRow>();
var failed = new List<string>();
if (!args.Contains("--skip-app"))
{
    try
    {
        Log("實際程式：開始（量測期間請不要操作滑鼠與鍵盤）");
        rows.AddRange(new AppMeasure(Path.GetFullPath(app), Path.GetFullPath(dataRoot), Path.GetFullPath(logs), Log).Run(MeasureQuery.Default));
    }
    catch (Exception ex)
    {
        Log("實際程式的量測失敗：" + ex);
        failed.Add("實際程式：" + ex.Message);
    }
}
if (!args.Contains("--skip-headless"))
{
    try
    {
        rows.AddRange(await new HeadlessMeasure(Path.GetFullPath(dataRoot), Log).RunAsync(MeasureQuery.Default));
    }
    catch (Exception ex)
    {
        Log("不含畫面的量測失敗：" + ex);
        failed.Add("不含畫面：" + ex.Message);
    }
}

var md = new StringBuilder();
md.AppendLine("# ADR-0031 第 7 點量測（虛構七天份）");
md.AppendLine();
md.AppendLine($"- 時間：{DateTime.Now:yyyy-MM-dd HH:mm}");
md.AppendLine($"- 電腦：{Environment.ProcessorCount} 個邏輯處理器、{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0:N1} GB 記憶體、{Environment.OSVersion.VersionString}");
md.AppendLine($"- 程式：`{app}`");
md.AppendLine("- 方法：實際程式的準備（開啟案件、填搜尋條件、取得按鈕位置）由另一個以 UI Automation 操作、做完即結束的處理程序負責，量測的處理程序不連 UI Automation，只以滑鼠與鍵盤操作；畫面無回應以每 50 毫秒送空訊息量（精度約 50 毫秒；畫面執行緒在等待跨處理程序呼叫時仍會回應空訊息，這種等待量不到）。第一批結果以不含畫面的方式量（同一套搜尋與畫面邏輯）。");
md.AppendLine();
md.AppendLine("| 項目 | 結果 | 目標 | 判定 | 備註 |");
md.AppendLine("|---|---|---|---|---|");
foreach (var r in rows)
    md.AppendLine($"| {r.Item} | {r.Value} | {r.Target} | {(r.Pass switch { true => "通過", false => "**未達標**", null => "—" })} | {r.Note.Replace("|", "／")} |");
if (failed.Count > 0)
{
    md.AppendLine();
    md.AppendLine("量測失敗：");
    foreach (var f in failed) md.AppendLine($"- {f}");
}
File.WriteAllText(output, md.ToString(), Encoding.UTF8);
Log($"結果：{output}（{rows.Count(r => r.Pass == true)} 項通過、{rows.Count(r => r.Pass == false)} 項未達標、{failed.Count} 個階段失敗）");
return failed.Count > 0 ? 1 : rows.Any(r => r.Pass == false) ? 3 : 0;
