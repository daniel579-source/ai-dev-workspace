using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;

namespace LogTrace.App.SmokeTests;

static class SmokeApp
{
    /// <summary>UIA 第一次連到剛啟動的程式時的逾時（FlaUI 預設只有幾秒）。</summary>
    static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 取得剛啟動的程式的主視窗（#267）。FlaUI 的 GetMainWindow 只等視窗 handle 出現，
    /// 接著第一次 UIA 連線（FromHandle）在程式剛啟動、整個方案的測試同時執行搶 CPU 時會逾時，而且不重試。
    /// 這裡加長連線逾時，並在 timeout 內遇到 UIA 逾時就重試；只處理啟動這一步，測試中途的逾時照樣失敗。
    /// </summary>
    public static Window WaitMainWindow(this Application app, AutomationBase automation, TimeSpan timeout)
    {
        automation.ConnectionTimeout = ConnectionTimeout;
        var clock = Stopwatch.StartNew();
        Exception? last = null;
        while (true)
        {
            var remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            try
            {
                if (app.GetMainWindow(automation, remaining) is { } window) return window;
            }
            catch (Exception ex) when (ex is TimeoutException or COMException)
            {
                last = ex;
            }
            if (app.HasExited) throw new InvalidOperationException($"程式在取得主視窗前結束（結束代碼 {app.ExitCode}）", last);
            Thread.Sleep(500);
        }
        throw new TimeoutException($"{timeout.TotalSeconds:0} 秒內取不到主視窗", last);
    }

    /// <summary>
    /// 等下拉選單有第 index 項再選（#267）：前一個操作剛改變選單的來源時，負載高的情況下項目可能還沒更新，
    /// 直接 Select(index) 會 IndexOutOfRangeException。
    /// </summary>
    public static void SelectWhenReady(this ComboBox combo, int index, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(10);
        if (!FlaUI.Core.Tools.Retry.WhileFalse(() => combo.Items.Length > index, wait).Result)
            throw new TimeoutException($"{wait.TotalSeconds:0} 秒內下拉選單「{combo.AutomationId}」沒有第 {index} 項（目前 {combo.Items.Length} 項）");
        combo.Select(index);
    }
}
