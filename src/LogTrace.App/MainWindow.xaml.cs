using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using LogTrace.Workspace;

namespace LogTrace.App;

public partial class MainWindow : Window
{
    /// <summary>旗標欄：圖示＋滑鼠說明（ADR-0008 第 5 點）。</summary>
    static readonly DataTemplate FlagCell = (DataTemplate)XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
            <TextBlock Text="{Binding FlagGlyphs}" ToolTip="{Binding FlagToolTip}" Foreground="#B35C00" FontWeight="Bold" />
        </DataTemplate>
        """);

    /// <summary>訊息欄：搜尋符合處醒目標示（ADR-0010 第 4 點）。</summary>
    static readonly DataTemplate MessageCell = (DataTemplate)XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:local="clr-namespace:LogTrace.App;assembly=LogTrace">
            <TextBlock local:Highlight.Segments="{Binding MessageSegments}" ToolTip="{Binding MatchNote}" />
        </DataTemplate>
        """);

    MainViewModel? _vm;
    DockLayouts? _layouts;

    /// <summary>使用者保存的版面檔（依使用者保存，不依案件，ADR-0008 第 7 點）；null 時不保存。</summary>
    public string? LayoutFile { get; init; }

    /// <summary>
    /// 舊版程式的版面檔。預設版面改變時（0.13.0：知識庫移到主要區域）換一個版面檔名稱，
    /// 新版第一次開啟時改用新的預設版面一次，並刪除舊檔。
    /// </summary>
    public string? OldLayoutFile { get; init; }

    readonly System.Windows.Threading.DispatcherTimer _playTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    DateTime _lastTick;

    // 需要等待的工作：狀態列的經過秒數；畫面執行緒被佔住時由監看器另開「處理中」視窗
    readonly System.Windows.Threading.DispatcherTimer _busyTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly System.Diagnostics.Stopwatch _busyClock = new();
    BusyWatchdog? _watchdog;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as MainViewModel);
        OverviewTimeline.Seek = t => _vm?.SeekTime(t);
        DetailTimeline.Seek = t => _vm?.SeekTime(t);
        // 播放：以實際經過的時間推進目前時刻（ADR-0008 第 2 點）
        _playTimer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            _vm?.Tick(now - _lastTick);
            _lastTick = now;
        };
        _busyTimer.Tick += (_, _) => ShowBusyElapsed();
    }

    /// <summary>工作開始或結束：狀態列的經過秒數、滑鼠游標（箭頭加忙碌圖示，仍可按「取消」），並告訴監看器目前的工作。</summary>
    void UpdateBusy()
    {
        bool busy = _vm?.IsBusy == true;
        if (busy && !_busyClock.IsRunning)
        {
            _busyClock.Restart();
            ShowBusyElapsed();
            _busyTimer.Start();
        }
        else if (!busy && _busyClock.IsRunning)
        {
            _busyClock.Stop();
            _busyTimer.Stop();
        }
        Cursor = busy ? Cursors.AppStarting : null;
        if (_watchdog is not null) _watchdog.Activity = busy ? _vm!.Status : null;
    }

    void ShowBusyElapsed() => BusyElapsed.Text = $"已經過 {(int)_busyClock.Elapsed.TotalSeconds} 秒";

    /// <summary>
    /// 回放的按鍵（ADR-0008 第 1 點）：→／← 狀態變化、Shift 逐筆事件、Ctrl 符合篩選的事件、空白鍵播放、Home／End。
    /// 焦點在輸入框時不攔截，避免影響打字。
    /// </summary>
    void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_vm is null || Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or ComboBox or ComboBoxItem) return;
        var mods = Keyboard.Modifiers;
        System.Windows.Input.ICommand? command = (e.Key, mods) switch
        {
            (Key.Right, ModifierKeys.None) => _vm.NextChangeCommand,
            (Key.Left, ModifierKeys.None) => _vm.PreviousChangeCommand,
            (Key.Right, ModifierKeys.Shift) => _vm.NextEventCommand,
            (Key.Left, ModifierKeys.Shift) => _vm.PreviousEventCommand,
            (Key.Right, ModifierKeys.Control) => _vm.NextMatchCommand,
            (Key.Left, ModifierKeys.Control) => _vm.PreviousMatchCommand,
            (Key.Space, ModifierKeys.None) => _vm.TogglePlayCommand,
            (Key.Home, ModifierKeys.None) => _vm.GoToStartCommand,
            (Key.End, ModifierKeys.None) => _vm.GoToEndCommand,
            _ => null,
        };
        if (command is null) return;
        if (command.CanExecute(null)) command.Execute(null);
        e.Handled = true;
    }

    void Attach(MainViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelChanged;
            _vm.Modules.CollectionChanged -= OnModulesChanged;
        }
        _vm = vm;
        if (vm is null) return;
        vm.PropertyChanged += OnViewModelChanged;
        vm.Modules.CollectionChanged += OnModulesChanged;
        UpdateEventView();
    }

    void OnModulesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEventView();

    void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsPlaying):
                _lastTick = DateTime.UtcNow;
                if (_vm!.IsPlaying) _playTimer.Start();
                else _playTimer.Stop();
                break;
            case nameof(MainViewModel.SelectedEvent) when _vm?.SelectedEvent is { } selected && !_vm.IsRestoringSelection:
                EventList.ScrollIntoView(selected); // 目前時刻移動時（方向鍵、播放、時間軸），事件清單跟著捲動
                break;
            case nameof(MainViewModel.IsTrackView):
                UpdateEventView();
                break;
            case nameof(MainViewModel.IsBusy) or nameof(MainViewModel.Status):
                UpdateBusy();
                break;
            case nameof(MainViewModel.RawSelectedLine) when _vm?.RawSelectedLine is { } line:
                // 跳到原始 LOG 中對應的行
                Dispatcher.BeginInvoke(() => RawLog.ScrollIntoView(line));
                break;
        }
    }

    /// <summary>混合檢視：一欄訊息、以底色區分模組；分軌檢視：每個模組一欄（ADR-0008 第 5 點）。</summary>
    void UpdateEventView()
    {
        if (_vm is null) return;
        var view = new GridView();
        view.Columns.Add(Text("序號", nameof(EventRowViewModel.Sequence), 70));
        view.Columns.Add(Text("時間", nameof(EventRowViewModel.Time), 180));
        view.Columns.Add(new GridViewColumn { Header = "旗標", CellTemplate = FlagCell, Width = 60 });
        if (_vm.IsTrackView)
        {
            foreach (var module in _vm.Modules)
                view.Columns.Add(Text(module, $"[{module}]", 360));
        }
        else
        {
            view.Columns.Add(Text("模組", nameof(EventRowViewModel.Module), 60));
            view.Columns.Add(Text("Logger", nameof(EventRowViewModel.Logger), 120));
            view.Columns.Add(Text("等級", nameof(EventRowViewModel.Level), 60));
            view.Columns.Add(new GridViewColumn { Header = "訊息", CellTemplate = MessageCell, Width = 520 });
            view.Columns.Add(Text("來源", nameof(EventRowViewModel.Source), 320));
        }
        EventList.View = view;
        if (EventList.SelectedItem is { } selected) EventList.ScrollIntoView(selected);
    }

    /// <summary>啟動時還原上次的版面；沒有保存過時使用「回放」預設版面。</summary>
    void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _layouts = new DockLayouts(Dock);
        string? saved = null;
        try
        {
            if (LayoutFile is not null && File.Exists(LayoutFile)) saved = File.ReadAllText(LayoutFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        if (saved is null)
        {
            _layouts.ApplyPreset(DockLayouts.Playback);
            if (DeleteOldLayout()) _vm?.ShowStatus("版面已更新為新版的預設版面（知識庫移到主要區域）。可以從「版面」選單切換。");
        }
        else if (!_layouts.TryRestore(saved))
        {
            // 較新版本的程式寫的版面讀不了：改用預設版面，結束時不儲存，不覆寫原檔（ADR-0030 第 5 點，2026-11-27 使用者選 6a）
            _keepSavedLayout = LayoutWriterVersion() is { } writer && writer > AppVersion;
            _vm?.ShowStatus(_keepSavedLayout
                ? "保存的版面來自較新版本的程式，這個版本無法使用，已改用預設版面（不覆寫原本的版面檔，這次的版面調整不會保留）。"
                : "保存的版面無法使用（檔案損壞或來自其他版本的程式），已改用預設版面。");
        }
        _watchdog = new BusyWatchdog(this);
        UpdateBusy();
    }

    /// <summary>刪除舊版程式的版面檔；有舊檔時回傳 true。刪除失敗不影響啟動（下次仍會改用新的預設版面）。</summary>
    bool DeleteOldLayout()
    {
        if (OldLayoutFile is null || !File.Exists(OldLayoutFile)) return false;
        try
        {
            File.Delete(OldLayoutFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return true;
    }

    void Window_Closed(object? sender, EventArgs e)
    {
        _watchdog?.Dispose();
        Playback3D.Shutdown();
        // 等 WebView2 瀏覽器程序結束、放開使用者資料資料夾（#279）；不超過關閉保證的 5 秒（ADR-0031 第 5 點），
        // 保留時間給之後的釋放。負載高時可能等不到，照常結束
        Web3DView.WaitForBrowserExit(BrowserExitWait);
    }

    /// <summary>關閉時等 WebView2 瀏覽器程序結束的上限（#279）。</summary>
    static readonly TimeSpan BrowserExitWait = TimeSpan.FromSeconds(3);

    bool _keepSavedLayout;

    static Version AppVersion => typeof(MainWindow).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);

    /// <summary>寫入版面檔的程式版本（記在旁邊的 .version 檔）；沒有記錄（較舊的程式）時為 null。</summary>
    Version? LayoutWriterVersion()
    {
        try
        {
            return LayoutFile is not null && File.Exists(LayoutFile + ".version") && Version.TryParse(File.ReadAllText(LayoutFile + ".version").Trim(), out var v)
                ? v : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>關閉程式時保存目前的版面與程式版本；保存失敗不阻擋關閉。</summary>
    void Window_Closing(object? sender, CancelEventArgs e)
    {
        // 關閉保證（ADR-0031 第 5 點）：取消所有背景工作，5 秒內沒有結束就強制結束
        _vm?.CancelAll();
        ExitGuard.Arm();
        if (_layouts is null || LayoutFile is null || _keepSavedLayout) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LayoutFile)!);
            File.WriteAllText(LayoutFile, _layouts.Save());
            File.WriteAllText(LayoutFile + ".version", AppVersion.ToString(3));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // 切換回放／搜尋：只重新排列顯示中的面板，使用者關掉的維持關閉（ADR-0029 第 5 點）
    void PlaybackLayout_Click(object sender, RoutedEventArgs e) => _layouts?.ApplyPreset(DockLayouts.Playback, keepClosed: true);

    void SearchLayout_Click(object sender, RoutedEventArgs e) => _layouts?.ApplyPreset(DockLayouts.Search, keepClosed: true);

    /// <summary>還原預設：與初次啟動的版面（回放）相同，所有面板都顯示。</summary>
    void ResetLayout_Click(object sender, RoutedEventArgs e) => _layouts?.ApplyPreset(DockLayouts.Playback);

    /// <summary>「視窗」選單（ADR-0029）：13 個面板（勾選＝顯示中），點一下開啟或關閉；最後是「全部顯示」。</summary>
    void WindowMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu) || _layouts is not { } layouts) return;
        menu.Items.Clear();
        foreach (var id in DockLayouts.MenuOrder)
        {
            var item = new MenuItem { Header = layouts.TitleOf(id), IsCheckable = true, IsChecked = layouts.IsShown(id) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(item, "Window_" + id);
            item.Click += (_, _) => layouts.SetShown(id, item.IsChecked);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var all = new MenuItem { Header = "全部顯示" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(all, "WindowShowAll");
        all.Click += (_, _) => { foreach (var id in DockLayouts.MenuOrder) layouts.SetShown(id, true); };
        menu.Items.Add(all);
    }

    /// <summary>回到主畫面時（例如關閉 Layout 編輯器後）重新列出廠別設定。</summary>
    void Window_Activated(object? sender, EventArgs e) => _vm?.RefreshPlants();

    /// <summary>命令串起來的事件：點一筆跳到該時刻（ADR-0008 第 4 點）。</summary>
    void CommandEventList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CommandEventList.SelectedItem is EventRowViewModel row) _vm?.GoToCommandEventCommand.Execute(row);
    }

    void CaseList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_vm?.OpenSelectedCaseCommand.CanExecute(null) == true) _vm.OpenSelectedCaseCommand.Execute(null);
    }

    static GridViewColumn Text(string header, string path, double width) =>
        new() { Header = header, DisplayMemberBinding = new Binding(path), Width = width };
}

/// <summary>布林值反轉（混合檢視的選項按鈕）。</summary>
public sealed class NotConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is false;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is false;
}

/// <summary>true 時隱藏、false 時顯示。</summary>
public sealed class CollapsedWhenTrueConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
