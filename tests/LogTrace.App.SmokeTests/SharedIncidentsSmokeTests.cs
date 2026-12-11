using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Tools;
using FlaUI.UIA3;
using LogTrace.Tests.Support;

namespace LogTrace.App.SmokeTests;

// 「多廠共用」視窗（#169，ADR-0023 第 3 點）：從「工具」選單開啟，沒有廠別設定時讀取完成、沒有候選組。
[Trait("Category", "UI")]
public sealed class SharedIncidentsSmokeTests : IDisposable
{
    readonly TempFolder _tmp = new();

    public void Dispose() => _tmp.Dispose();

    [Fact]
    public void 從工具選單開啟多廠共用視窗()
    {
        var dataRoot = Path.Combine(_tmp.Path, "AppData");
        using var app = FlaUI.Core.Application.Launch(new ProcessStartInfo(ImportSmokeTests.AppExe(), $"--data-root \"{dataRoot}\""));
        using var automation = new UIA3Automation();
        try
        {
            var main = app.WaitMainWindow(automation, TimeSpan.FromSeconds(30));
            Assert.NotNull(main);
            var cf = main.ConditionFactory;
            var desktop = automation.GetDesktop();
            AutomationElement In(AutomationElement root, string id) =>
                Retry.WhileNull(() => root.FindFirstDescendant(cf.ByAutomationId(id)), TimeSpan.FromSeconds(10)).Result
                ?? throw new InvalidOperationException($"找不到 {id}");

            In(main, "ToolsMenu").AsMenuItem().Expand();
            In(desktop, "OpenSharedIncidents").AsMenuItem().Invoke();
            var shared = Retry.WhileNull(() => main.FindFirstChild(cf.ByAutomationId("SharedIncidents")) ?? desktop.FindFirstChild(cf.ByAutomationId("SharedIncidents")),
                TimeSpan.FromSeconds(10)).Result ?? throw new InvalidOperationException("找不到多廠共用視窗");

            Assert.True(Retry.WhileFalse(() => In(shared, "SharedStatus").Name.Contains("0 個廠"), TimeSpan.FromSeconds(10)).Result,
                In(shared, "SharedStatus").Name);
            shared.AsWindow().Close();
        }
        finally
        {
            app.Close();
            if (!app.HasExited) app.Kill();
        }
    }
}
