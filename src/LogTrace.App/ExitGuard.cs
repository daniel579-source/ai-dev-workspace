using System.Diagnostics;

namespace LogTrace.App;

/// <summary>
/// 關閉保證（ADR-0031 第 5 點）：關閉主視窗時啟動；之後 5 秒內程式還沒結束（例如背景工作或釋放資源卡住），就強制結束，
/// 不讓程式在使用者看不到的地方繼續佔著記憶體。案件資料庫以交易寫入，中斷時維持寫入前的狀態。
/// </summary>
static class ExitGuard
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    static int _armed;

    public static void Arm()
    {
        if (Interlocked.Exchange(ref _armed, 1) == 1) return;
        new Thread(() =>
        {
            Thread.Sleep(Timeout);
            Kill();
        }) { IsBackground = true, Name = "LogTrace 關閉保證" }.Start();
    }

    /// <summary>立即強制結束程式（「處理中」視窗的「結束程式」也用這個）。</summary>
    public static void Kill() => Process.GetCurrentProcess().Kill();
}
