using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LogTrace.Tests.Support;

/// <summary>測試用的暫存資料夾；結束時刪除（原始檔複本為唯讀，刪除前先解除）。</summary>
public sealed class TempFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LogTraceTests", Guid.NewGuid().ToString("N"));

    public TempFolder() => Directory.CreateDirectory(Path);

    public static string Fixture(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    /// <summary>檔案被佔用時，先等多久才強制結束佔用的 WebView2 程序。</summary>
    static readonly TimeSpan WaitBeforeKill = TimeSpan.FromSeconds(30);

    /// <summary>強制結束之後，再重試多久。</summary>
    static readonly TimeSpan WaitAfterKill = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 刪除資料夾。程式關閉後，3D 回放的瀏覽器程序（WebView2）可能還要一下子才結束並放開使用者資料資料夾；
    /// 電腦負載高時要幾十秒以上（#279）。所以檔案被佔用時先重試 30 秒，仍被佔用就強制結束佔用這個資料夾的 WebView2 程序
    /// （只結束 msedgewebview2，其他程序不動），再重試 10 秒。
    /// </summary>
    public void Dispose()
    {
        var clock = Stopwatch.StartNew();
        TimeSpan? killedAt = null;
        while (true)
        {
            if (!Directory.Exists(Path)) return;
            try
            {
                foreach (var f in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (killedAt is null && clock.Elapsed >= WaitBeforeKill)
                {
                    KillWebView2Lockers();
                    killedAt = clock.Elapsed;
                }
                else if (killedAt is { } t && clock.Elapsed - t >= WaitAfterKill)
                {
                    throw new IOException($"{ex.Message}（佔用的程序：{string.Join("、", Lockers().Select(Describe))}）", ex);
                }
                Thread.Sleep(200);
            }
        }
    }

    void KillWebView2Lockers()
    {
        foreach (var p in Lockers())
            using (p)
            {
                try
                {
                    if (p.ProcessName.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase)) p.Kill();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // 已經結束或無法結束：交給之後的重試
                }
            }
    }

    static string Describe(Process p)
    {
        try
        {
            return $"{p.ProcessName}（{p.Id}）";
        }
        catch (InvalidOperationException)
        {
            return $"已結束（{p.Id}）";
        }
    }

    /// <summary>以 Windows 的 Restart Manager 找出佔用這個資料夾內檔案的程序。</summary>
    List<Process> Lockers()
    {
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        if (files.Length == 0 || RmStartSession(out var session, 0, new System.Text.StringBuilder(33)) != 0) return [];
        try
        {
            if (RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null) != 0) return [];
            uint count = 0, reasons = 0;
            var result = RmGetList(session, out var needed, ref count, null, ref reasons);
            if (result != ErrorMoreData || needed == 0) return [];
            var info = new RmProcessInfo[needed];
            count = needed;
            if (RmGetList(session, out _, ref count, info, ref reasons) != 0) return [];
            var list = new List<Process>();
            foreach (var i in info.Take((int)count))
            {
                try
                {
                    list.Add(Process.GetProcessById(i.Process.ProcessId));
                }
                catch (ArgumentException)
                {
                    // 已經結束
                }
            }
            return list;
        }
        finally
        {
            RmEndSession(session);
        }
    }

    const int ErrorMoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    struct RmUniqueProcess
    {
        public int ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmStartSession(out uint session, int flags, System.Text.StringBuilder key); // key：輸出，至少 33 個字元

    [DllImport("rstrtmgr.dll")]
    static extern int RmEndSession(uint session);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmRegisterResources(uint session, uint files, string[] fileNames, uint applications, RmUniqueProcess[]? apps, uint services, string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RmProcessInfo[]? info, ref uint rebootReasons);
}
