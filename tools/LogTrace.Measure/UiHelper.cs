using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using FlaUI.UIA3;

namespace LogTrace.Measure;

/// <summary>
/// 以 UI Automation 準備畫面的輔助處理程序（<c>LogTrace.Measure --ui-helper &lt;pid&gt; &lt;動作&gt; ...</c>）：做完就結束，
/// 量測的處理程序完全不連 UI Automation。有 UI Automation 用戶端時，WPF 每次整批更新清單都會通知它（#238 量到每次多 3～4 秒），
/// 而且即使釋放了連線，同一個處理程序中的元件仍可能讓 WPF 繼續通知，所以改成另一個處理程序。
/// 輸出一行結果到標準輸出；失敗時結束碼非 0、原因寫到標準錯誤。
/// </summary>
static class UiHelper
{
    static readonly TimeSpan Long = TimeSpan.FromMinutes(30);

    public static int Run(string[] args)
    {
        try
        {
            using var automation = new UIA3Automation();
            var app = FlaUI.Core.Application.Attach(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture));
            var main = app.GetMainWindow(automation, TimeSpan.FromMinutes(1)) ?? throw new InvalidOperationException("找不到 LogTrace 的主視窗");
            var ui = new Ui(main);
            Console.WriteLine(args[2] switch
            {
                "open" => ui.OpenOrImport(args[3]),
                "wait-index" => ui.WaitIndex(),
                "prep" => ui.Prepare(args[3], args[4], args[5]),
                "status" => ui.SearchStatus(),
                "first-row" => ui.FirstEventRow(),
                "timeline" => ui.TimelineEnds(),
                "moment" => ui.CurrentTime(),
                _ => throw new ArgumentException("不認得的動作：" + args[2]),
            });
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    /// <summary>從量測的處理程序呼叫輔助處理程序。</summary>
    public static string Call(int pid, params string[] args)
    {
        var self = Path.Combine(AppContext.BaseDirectory, "LogTrace.Measure.exe");
        var start = File.Exists(self) ? new ProcessStartInfo(self) : new ProcessStartInfo("dotnet") { ArgumentList = { Path.Combine(AppContext.BaseDirectory, "LogTrace.Measure.dll") } };
        start.ArgumentList.Add("--ui-helper");
        start.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var a in args) start.ArgumentList.Add(a);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.StandardOutputEncoding = System.Text.Encoding.UTF8;
        start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        start.CreateNoWindow = true;
        using var p = Process.Start(start) ?? throw new InvalidOperationException("無法啟動輔助處理程序");
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"UI Automation 輔助處理程序（{string.Join(' ', args.Take(1))}）失敗：{error.Result}");
        return output;
    }

    sealed class Ui(Window main)
    {
        AutomationElement In(string id) =>
            Retry.WhileNull(() => main.FindFirstDescendant(main.ConditionFactory.ByAutomationId(id)), TimeSpan.FromSeconds(30)).Result
            ?? throw new InvalidOperationException($"找不到畫面元件 {id}");

        string Text(string id) => In(id).Name ?? "";

        void SetText(string id, string value) => In(id).AsTextBox().Text = value;

        static string Point(AutomationElement e, double dx = -1)
        {
            var b = e.BoundingRectangle;
            return $"{(int)(b.Left + (dx < 0 ? b.Width / 2 : Math.Min(dx, b.Width / 2)))},{(int)(b.Top + b.Height / 2)}";
        }

        void WaitFor(string id, Func<string, bool> done, TimeSpan timeout)
        {
            if (!Retry.WhileFalse(() => done(Text(id)), timeout, TimeSpan.FromMilliseconds(500)).Result)
                throw new TimeoutException($"{id} 等了 {timeout.TotalMinutes:N0} 分鐘：{Text(id)}");
        }

        /// <summary>把標題為 title 的面板切到前景（上次關閉時保存的版面可能讓其他面板在前景）。</summary>
        void ShowPanel(string title)
        {
            var cf = main.ConditionFactory;
            var tab = main.FindFirstDescendant(cf.ByAutomationId("title").And(cf.ByName(title)));
            for (var e = tab?.Parent; e is not null; e = e.Parent)
                if (e.Patterns.SelectionItem.PatternOrDefault is { } item)
                {
                    item.Select();
                    break;
                }
            Thread.Sleep(500);
        }

        /// <summary>案件清單中已有案件時開啟第一個；沒有時建立案件「perf7」並匯入。傳回狀態列。</summary>
        public string OpenOrImport(string logs)
        {
            ShowPanel("案件");
            var items = In("CaseList").FindAllChildren();
            if (items.Length > 0)
            {
                items[0].Patterns.SelectionItem.Pattern.Select();
                In("OpenSelectedCase").AsButton().Invoke();
                WaitFor("Status", s => s.Contains("已開啟案件") || s.Contains("失敗"), Long);
            }
            else
            {
                SetText("NewCaseName", "perf7");
                In("CreateCase").AsButton().Invoke();
                SetText("ImportSource", logs);
                In("Import").AsButton().Invoke();
                WaitFor("Status", s => s.Contains("筆事件") || s.Contains("失敗") || s.Contains("不足"), Long);
            }
            var status = Text("Status");
            if (!status.Contains("筆事件")) throw new InvalidOperationException("開啟或匯入沒有成功：" + status);
            return status;
        }

        /// <summary>等全文索引建立完成；傳回索引狀態。</summary>
        public string WaitIndex()
        {
            ShowPanel("搜尋"); // 全文索引的狀態在搜尋面板中
            WaitFor("IndexStatus", s => s.Contains("已建立") || s.Contains("失敗") || s.Contains("不足") || s.Contains("超過"), Long);
            return Text("IndexStatus");
        }

        /// <summary>填搜尋條件；傳回「搜尋」與「清除搜尋」按鈕的中心（x,y x,y）。</summary>
        public string Prepare(string allOf, string anyOf, string noneOf)
        {
            ShowPanel("搜尋");
            SetText("SearchAllOf", allOf);
            SetText("SearchAnyOf", anyOf);
            SetText("SearchNoneOf", noneOf);
            return $"{Point(In("Search"))} {Point(In("ClearSearch"))}";
        }

        /// <summary>等搜尋完成；傳回狀態列。</summary>
        public string SearchStatus()
        {
            WaitFor("SearchStatus", s => !s.Contains("搜尋中"), Long);
            return Text("SearchStatus");
        }

        /// <summary>事件清單第一列的位置。</summary>
        public string FirstEventRow()
        {
            var list = In("EventList");
            var cf = main.ConditionFactory;
            var row = Retry.WhileNull(() => list.FindFirstDescendant(cf.ByControlType(ControlType.DataItem).Or(cf.ByControlType(ControlType.ListItem))),
                TimeSpan.FromSeconds(30)).Result ?? throw new InvalidOperationException("事件清單沒有列");
            return Point(row, 60);
        }

        /// <summary>時間軸面板的「目前時刻：…」（確認拖曳確實改變了時刻，#252）。</summary>
        public string CurrentTime() => Text("CurrentTime");

        /// <summary>時間軸總覽與細部拖曳的起點與終點（左右各留 5%）：「x,y x,y x,y x,y」（#252）。</summary>
        public string TimelineEnds()
        {
            ShowPanel("時間軸");
            static string Ends(AutomationElement e)
            {
                var b = e.BoundingRectangle;
                int y = (int)(b.Top + b.Height / 2), margin = (int)(b.Width * 0.05);
                return $"{(int)b.Left + margin},{y} {(int)b.Right - margin},{y}";
            }
            return $"{Ends(In("OverviewTimeline"))} {Ends(In("DetailTimeline"))}";
        }
    }
}
