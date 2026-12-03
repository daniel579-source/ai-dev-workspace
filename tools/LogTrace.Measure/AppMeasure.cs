using System.Diagnostics;
using System.Drawing;
using FlaUI.Core.Input;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;

namespace LogTrace.Measure;

/// <summary>
/// 量實際程式（ADR-0031 第 7 點）。準備（開啟或匯入案件、填搜尋條件、取得按鈕位置）交給 UI Automation 輔助處理程序（<see cref="UiHelper"/>），
/// 這個處理程序本身不連 UI Automation，只用滑鼠與鍵盤操作並量測。
/// 有 UI Automation 用戶端時 WPF 會替清單項目建立無障礙物件、每次整批更新都通知它，量到的不是使用者的情況（#234、#238）。
/// </summary>
public sealed class AppMeasure(string appExe, string dataRoot, string logs, Action<string> log)
{
    static readonly TimeSpan Long = TimeSpan.FromMinutes(30);

    /// <summary>開啟後、量記憶體前等待的時間。</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(10);

    public List<MeasureRow> Run(IReadOnlyList<MeasureQuery> queries)
    {
        var rows = new List<MeasureRow>();
        var proc = Process.Start(new ProcessStartInfo(appExe) { ArgumentList = { "--data-root", dataRoot } })
            ?? throw new InvalidOperationException("無法啟動 " + appExe);
        try
        {
            var hwnd = MainWindow(proc);
            log("開啟或匯入案件（第一次匯入七天份約 5 分鐘）…");
            log(UiHelper.Call(proc.Id, "open", logs));
            log("等全文索引建立完成…");
            log(UiHelper.Call(proc.Id, "wait-index"));

            // 1. 開啟後的記憶體：等畫面空下來
            Thread.Sleep(Settle);
            proc.Refresh();
            var openPrivate = proc.PrivateMemorySize64;
            rows.Add(new("開啟七天份後的 private 記憶體", Gb(openPrivate), $"{Targets.OpenPrivateGb} GB 以內", openPrivate <= Targets.OpenPrivateGb * GB));
            log($"開啟後 private {Gb(openPrivate)}");

            // 2. 搜尋：每一項量畫面最長無回應、記憶體增加
            foreach (var q in queries)
            {
                var points = UiHelper.Call(proc.Id, "prep", q.AllOf, q.AnyOf, q.NoneOf).Split(' ').Select(ParsePoint).ToArray();
                var (hang, increase) = Click(proc, hwnd, points[0]);
                var status = UiHelper.Call(proc.Id, "status"); // 還在搜尋時等它完成；已量到的數字不受影響
                log($"搜尋 {q.Name}：無回應最長 {hang.TotalSeconds:N2} 秒，記憶體增加 {Mb(increase)}；{status}");
                rows.Add(new($"搜尋 {q.Name}：畫面最長無回應", $"{hang.TotalSeconds:N2} 秒", $"{Targets.HangSeconds} 秒以內", hang.TotalSeconds <= Targets.HangSeconds, status));
                rows.Add(new($"搜尋 {q.Name}：記憶體增加（峰值）", Mb(increase), $"{Targets.SearchIncreaseGb} GB 以內", increase <= Targets.SearchIncreaseGb * GB));
                var (clearHang, _) = Click(proc, hwnd, points[1]);
                log($"清除搜尋 {q.Name}：無回應最長 {clearHang.TotalSeconds:N2} 秒");
                rows.Add(new($"清除搜尋 {q.Name}：畫面最長無回應", $"{clearHang.TotalSeconds:N2} 秒", $"{Targets.HangSeconds} 秒以內", clearHang.TotalSeconds <= Targets.HangSeconds));
            }

            // 3. 方向鍵：點第一列後按 ↓ 30 次，每一步量到畫面處理完為止
            var first = ParsePoint(UiHelper.Call(proc.Id, "first-row"));
            Thread.Sleep(TimeSpan.FromSeconds(3));
            Win32.SetForegroundWindow(hwnd);
            Mouse.Click(first);
            Thread.Sleep(TimeSpan.FromSeconds(2));
            var steps = new List<double>();
            for (int i = 0; i < 30; i++)
            {
                var clock = Stopwatch.StartNew();
                Keyboard.Press(VirtualKeyShort.DOWN);
                Keyboard.Release(VirtualKeyShort.DOWN);
                Thread.Sleep(30); // 讓按鍵先進入畫面執行緒，之後的空訊息要等它處理完
                Win32.Ping(hwnd, TimeSpan.FromSeconds(30));
                steps.Add(clock.Elapsed.TotalSeconds);
                Thread.Sleep(300);
            }
            steps.Sort();
            double median = steps[steps.Count / 2], max = steps[^1];
            rows.Add(new("方向鍵 ↓ 每一步（中位數／最慢，30 步）", $"{median:N3}／{max:N3} 秒", $"約 {Targets.ArrowStepSeconds} 秒", max <= Targets.ArrowStepSeconds,
                "從按鍵到畫面執行緒處理完（含 30 毫秒等待）；不含畫面實際繪出的時間"));
            log($"方向鍵：中位數 {median:N3} 秒、最慢 {max:N3} 秒");

            // 4. 時間軸拖曳（#252）：實際程式的時間軸沒有縮放與平移，總覽與細部都是點擊或拖曳跳到該時刻
            var ends = UiHelper.Call(proc.Id, "timeline").Split(' ').Select(ParsePoint).ToArray();
            foreach (var (name, from, to) in new[] { ("總覽", ends[0], ends[1]), ("細部", ends[2], ends[3]) })
            {
                var before = UiHelper.Call(proc.Id, "moment");
                var drag = Drag(hwnd, from, to, DragSteps);
                var after = UiHelper.Call(proc.Id, "moment");
                if (before == after) throw new InvalidOperationException($"時間軸拖曳（{name}）後目前時刻沒有改變：{after}");
                drag.Sort();
                double dMedian = drag[drag.Count / 2], p95 = drag[(int)Math.Ceiling(drag.Count * 0.95) - 1], dMax = drag[^1];
                rows.Add(new($"時間軸拖曳（{name}）每一步（中位數／P95／最慢，{DragSteps} 步）", $"{dMedian:N3}／{p95:N3}／{dMax:N3} 秒", $"最慢 {Targets.TimelineDragStepSeconds} 秒以內", dMax <= Targets.TimelineDragStepSeconds,
                    $"從滑鼠移動到畫面執行緒處理完（含 {DragWait.TotalMilliseconds:N0} 毫秒等待）；不含畫面實際繪出的時間；{before} → {after}"));
                log($"時間軸拖曳（{name}）：{before} → {after}；中位數 {dMedian:N3} 秒、P95 {p95:N3} 秒、最慢 {dMax:N3} 秒");
            }

            // 5. 關閉視窗到程式結束
            var exit = Stopwatch.StartNew();
            Win32.Close(hwnd);
            bool exited = proc.WaitForExit(TimeSpan.FromSeconds(30));
            exit.Stop();
            rows.Add(new("關閉視窗到程式結束", exited ? $"{exit.Elapsed.TotalSeconds:N1} 秒" : "30 秒內沒有結束", $"{Targets.ExitSeconds} 秒以內",
                exited && exit.Elapsed.TotalSeconds <= Targets.ExitSeconds));
            log($"關閉：{exit.Elapsed.TotalSeconds:N1} 秒");
            return rows;
        }
        finally
        {
            if (!proc.HasExited) proc.Kill();
        }
    }

    const int DragSteps = 60;
    static readonly TimeSpan DragWait = TimeSpan.FromMilliseconds(15);

    /// <summary>按住左鍵從 from 拖到 to，分 steps 步；每一步量從移動滑鼠到畫面執行緒處理完的秒數。</summary>
    static List<double> Drag(IntPtr hwnd, Point from, Point to, int steps)
    {
        Thread.Sleep(TimeSpan.FromSeconds(3));
        Win32.SetForegroundWindow(hwnd);
        Mouse.Position = from;
        Thread.Sleep(300);
        Mouse.Down(MouseButton.Left);
        Win32.Ping(hwnd, TimeSpan.FromSeconds(30));
        var times = new List<double>();
        try
        {
            for (int i = 1; i <= steps; i++)
            {
                var clock = Stopwatch.StartNew();
                Mouse.Position = new Point(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps); // 直接移動（不是平滑移動）
                Thread.Sleep(DragWait); // 讓滑鼠移動先進入畫面執行緒，之後的空訊息要等它處理完
                Win32.Ping(hwnd, TimeSpan.FromSeconds(30));
                times.Add(clock.Elapsed.TotalSeconds);
            }
        }
        finally
        {
            Mouse.Up(MouseButton.Left);
        }
        return times;
    }

    const long GB = 1024L * 1024 * 1024;
    static string Gb(long bytes) => $"{bytes / (double)GB:N2} GB";
    static string Mb(long bytes) => $"{bytes / 1048576.0:N0} MB";

    static Point ParsePoint(string text)
    {
        var xy = text.Split(',');
        return new(int.Parse(xy[0], System.Globalization.CultureInfo.InvariantCulture), int.Parse(xy[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    static IntPtr MainWindow(Process proc)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromMinutes(1))
        {
            proc.Refresh();
            if (proc.MainWindowHandle != IntPtr.Zero) return proc.MainWindowHandle;
            if (proc.HasExited) throw new InvalidOperationException($"LogTrace 結束了（結束碼 {proc.ExitCode}）");
            Thread.Sleep(200);
        }
        throw new TimeoutException("1 分鐘內沒有出現 LogTrace 的主視窗");
    }

    /// <summary>點一下，量到畫面與記憶體都平穩 3 秒為止：最長無回應、記憶體增加的峰值。</summary>
    static (TimeSpan Hang, long Increase) Click(Process proc, IntPtr hwnd, Point point)
    {
        Thread.Sleep(TimeSpan.FromSeconds(3));
        proc.Refresh();
        long before = proc.PrivateMemorySize64;
        using var monitor = new Monitor(proc, hwnd);
        Win32.SetForegroundWindow(hwnd);
        Mouse.Click(point);
        monitor.WaitQuiet(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), Long);
        return (monitor.MaxHang, Math.Max(0, monitor.PeakPrivate - before));
    }
}
