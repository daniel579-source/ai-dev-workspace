using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Tools;
using FlaUI.UIA3;
using LogTrace.Tests.Support;

namespace LogTrace.App.SmokeTests;

// 關閉保證（ADR-0031 第 5 點，#237）：開著案件、背景還在建立索引時關閉視窗，5 秒內程式結束。測試資料：tests/fixtures/multi-day（虛構）
[Trait("Category", "UI")]
public sealed class ExitSmokeTests : IDisposable
{
    readonly TempFolder _tmp = new();

    public void Dispose() => _tmp.Dispose();

    [Fact]
    public void 開著案件時關閉視窗_5秒內程式結束()
    {
        var dataRoot = Path.Combine(_tmp.Path, "AppData");
        var app = FlaUI.Core.Application.Launch(new ProcessStartInfo(ImportSmokeTests.AppExe(), $"--data-root \"{dataRoot}\""));
        var process = Process.GetProcessById(app.ProcessId);
        try
        {
            using var automation = new UIA3Automation();
            var main = app.WaitMainWindow(automation, TimeSpan.FromSeconds(30))!;
            var cf = main.ConditionFactory;
            AutomationElement In(string id) =>
                Retry.WhileNull(() => main.FindFirstDescendant(cf.ByAutomationId(id)), TimeSpan.FromSeconds(10)).Result
                ?? throw new InvalidOperationException($"找不到 {id}");

            In("NewCaseName").AsTextBox().Text = "關閉測試";
            In("CreateCase").AsButton().Invoke();
            In("ImportSource").AsTextBox().Text = TempFolder.Fixture("multi-day");
            In("Import").AsButton().Invoke();
            Assert.True(Retry.WhileFalse(() => In("Status").Name.Contains("筆事件"), TimeSpan.FromSeconds(30)).Result);

            var clock = Stopwatch.StartNew();
            main.Close();
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(5) + TimeSpan.FromSeconds(1)), "關閉視窗後 5 秒內程式應該結束");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), $"花了 {clock.Elapsed.TotalSeconds:N1} 秒");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            app.Dispose();
        }
    }
}
