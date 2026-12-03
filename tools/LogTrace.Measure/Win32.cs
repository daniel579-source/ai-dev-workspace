using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LogTrace.Measure;

#pragma warning disable SYSLIB1054 // 只有數值參數，以 DllImport 宣告
static class Win32
{
    const uint WM_NULL = 0x0000, WM_CLOSE = 0x0010, SMTO_NORMAL = 0x0000;

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>送一個空訊息給視窗並等它處理完；傳回花費的時間（畫面執行緒忙碌時會等到它空下來）。</summary>
    public static TimeSpan Ping(IntPtr hwnd, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        SendMessageTimeout(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_NORMAL, (uint)timeout.TotalMilliseconds, out _);
        return clock.Elapsed;
    }

    public static void Close(IntPtr hwnd) => PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
}
#pragma warning restore SYSLIB1054

/// <summary>
/// 在背景每 50 毫秒對主視窗送空訊息（Jev 0.60）並記錄回應時間，同時記錄處理程序的 private 記憶體峰值。
/// 最長的回應時間就是畫面最長的無回應時間（精度約 50 毫秒）。
/// </summary>
sealed class Monitor : IDisposable
{
    readonly Process _process;
    readonly IntPtr _hwnd;
    readonly Thread _thread;
    volatile bool _stop;
    long _maxHangTicks, _peakPrivate, _lastPrivate, _lastBusyTicks;
    readonly Stopwatch _clock = Stopwatch.StartNew();

    public Monitor(Process process, IntPtr hwnd)
    {
        _process = process;
        _hwnd = hwnd;
        _process.Refresh();
        _peakPrivate = _lastPrivate = _process.PrivateMemorySize64;
        _thread = new Thread(Run) { IsBackground = true, Name = "量測" };
        _thread.Start();
    }

    void Run()
    {
        while (!_stop && !_process.HasExited)
        {
            var hang = Win32.Ping(_hwnd, TimeSpan.FromMinutes(10));
            if (hang.Ticks > Interlocked.Read(ref _maxHangTicks)) Interlocked.Exchange(ref _maxHangTicks, hang.Ticks);
            try
            {
                _process.Refresh();
                var p = _process.PrivateMemorySize64;
                // 畫面回應慢、或記憶體還在變化：視為還在忙
                if (hang > TimeSpan.FromMilliseconds(150) || Math.Abs(p - Interlocked.Read(ref _lastPrivate)) > 10L * 1024 * 1024)
                    Interlocked.Exchange(ref _lastBusyTicks, _clock.Elapsed.Ticks);
                Interlocked.Exchange(ref _lastPrivate, p);
                if (p > Interlocked.Read(ref _peakPrivate)) Interlocked.Exchange(ref _peakPrivate, p);
            }
            catch (InvalidOperationException)
            {
                return;
            }
            Thread.Sleep(50);
        }
    }

    /// <summary>等到至少 minimum 之後，畫面與記憶體平穩 quiet 為止（最多 timeout）。</summary>
    public void WaitQuiet(TimeSpan minimum, TimeSpan quiet, TimeSpan timeout)
    {
        while (_clock.Elapsed < timeout && !_process.HasExited)
        {
            var now = _clock.Elapsed;
            if (now >= minimum && now - TimeSpan.FromTicks(Interlocked.Read(ref _lastBusyTicks)) >= quiet) return;
            Thread.Sleep(100);
        }
    }

    public TimeSpan MaxHang => TimeSpan.FromTicks(Interlocked.Read(ref _maxHangTicks));
    public long PeakPrivate => Interlocked.Read(ref _peakPrivate);
    public long LastPrivate => Interlocked.Read(ref _lastPrivate);

    public void Dispose()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromMinutes(1));
    }
}
