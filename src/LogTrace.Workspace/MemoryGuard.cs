using System.Runtime;
using System.Runtime.InteropServices;

namespace LogTrace.Workspace;

/// <summary>系統剩餘的實體記憶體（ADR-0031 第 4 點）。測試時可以替換。</summary>
public interface ISystemMemory
{
    long AvailableBytes { get; }
}

/// <summary>以 Windows 的 GlobalMemoryStatusEx 取得剩餘的實體記憶體。</summary>
public sealed class WindowsSystemMemory : ISystemMemory
{
    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    // 結構只含數值欄位，不需要 unsafe 程式碼；以 DllImport 宣告
#pragma warning disable SYSLIB1054
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);
#pragma warning restore SYSLIB1054

    public long AvailableBytes
    {
        get
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            // 取不到時視為足夠，不因為查詢失敗而停止工作
            return GlobalMemoryStatusEx(ref status) ? (long)Math.Min(status.AvailPhys, long.MaxValue) : long.MaxValue;
        }
    }
}

/// <summary>
/// 記憶體保護（ADR-0031 第 4 點）：工作進行中每秒檢查系統剩餘記憶體，低於門檻時取消該工作，
/// 不讓整台電腦的記憶體用完。工作開始前已經低於門檻時，<see cref="Watch"/> 立即取消。
/// </summary>
public sealed class MemoryGuard : IDisposable
{
    /// <summary>門檻：系統剩餘記憶體低於 4 GB 時停止（ADR-0031 第 4 點）。</summary>
    public const long DefaultThresholdBytes = 4L * 1024 * 1024 * 1024;

    readonly ISystemMemory _memory;
    readonly long _threshold;
    readonly CancellationTokenSource _cts;
    readonly Timer _timer;
    int _tripped;

    MemoryGuard(ISystemMemory memory, long threshold, CancellationTokenSource cts, TimeSpan interval)
    {
        _memory = memory;
        _threshold = threshold;
        _cts = cts;
        Check();
        _timer = new Timer(_ => Check(), null, interval, interval);
    }

    /// <summary>監看到 Dispose 為止；低於門檻時取消 <paramref name="cts"/>。</summary>
    public static MemoryGuard Watch(ISystemMemory memory, long threshold, CancellationTokenSource cts, TimeSpan? interval = null) =>
        new(memory, threshold, cts, interval ?? TimeSpan.FromSeconds(1));

    /// <summary>因記憶體不足而取消了工作。</summary>
    public bool Tripped => Volatile.Read(ref _tripped) == 1;

    /// <summary>取消時的系統剩餘記憶體。</summary>
    public long AvailableAtTrip { get; private set; }

    void Check()
    {
        if (Tripped) return;
        long available = _memory.AvailableBytes;
        if (available >= _threshold) return;
        AvailableAtTrip = available;
        if (Interlocked.Exchange(ref _tripped, 1) == 1) return;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>給使用者看的說明，例如「系統記憶體不足（剩餘 3.2 GB，低於 4 GB），已停止搜尋。」</summary>
    public string Describe(string work) =>
        $"系統記憶體不足（剩餘 {AvailableAtTrip / 1073741824.0:N1} GB，低於 {_threshold / 1073741824.0:0.#} GB），已停止{work}。請關閉其他程式後再試。";

    public void Dispose() => _timer.Dispose();
}

/// <summary>歸還記憶體（ADR-0031 第 6 點）：關閉案件後做一次完整回收並壓縮（含大型物件堆積），讓 Windows 可以收回。</summary>
public static class MemoryRelease
{
    public static void Compact()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }
}
