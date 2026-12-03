using LogTrace.Measure;
using Xunit.Abstractions;

namespace LogTrace.App.SmokeTests;

/// <summary>
/// ADR-0031 第 7 點的量測（#238）：虛構七天份案件的記憶體、畫面無回應、第一批搜尋結果、方向鍵、關閉時間。
/// 與現場筆電用的 LogTrace.Measure 是同一套程式碼。資料量大、會操作滑鼠與鍵盤，設定環境變數後才執行：
/// <list type="bullet">
/// <item>LOGTRACE_PERF7_SOURCE：虛構七天份 LOG（技術驗證產生的 tv-data\logs）。</item>
/// <item>LOGTRACE_PERF_WORK：量測用的資料夾（第一次會匯入，約 25 GB）；保留以便重跑時直接開啟。</item>
/// </list>
/// </summary>
[Trait("Category", "Perf")]
public sealed class MemoryResponsePerfTests(ITestOutputHelper output)
{
    [Fact]
    public async Task 虛構七天份_ADR0031第7點全部達標()
    {
        var source = Environment.GetEnvironmentVariable("LOGTRACE_PERF7_SOURCE");
        var work = Environment.GetEnvironmentVariable("LOGTRACE_PERF_WORK");
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(work))
        {
            output.WriteLine("未設定 LOGTRACE_PERF7_SOURCE／LOGTRACE_PERF_WORK，略過。");
            return;
        }
        var dataRoot = Path.Combine(work, "measure-7day");
        void Log(string line) => output.WriteLine(line);

        var rows = new AppMeasure(ImportSmokeTests.AppExe(), dataRoot, source, Log).Run(MeasureQuery.Default);
        rows.AddRange(await new HeadlessMeasure(dataRoot, Log).RunAsync(MeasureQuery.Default));

        foreach (var r in rows) output.WriteLine($"{r.Item}：{r.Value}（目標 {r.Target}）{(r.Pass == false ? " 未達標" : "")} {r.Note}");
        Assert.Empty(rows.Where(r => r.Pass == false).Select(r => $"{r.Item}：{r.Value}（目標 {r.Target}）"));
    }
}
