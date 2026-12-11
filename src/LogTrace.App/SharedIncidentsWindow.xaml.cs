using System.Windows;
using LogTrace.Workspace.Incidents;

namespace LogTrace.App;

/// <summary>「多廠共用」視窗（ADR-0023 第 3 點，#169）：邏輯都在 SharedIncidentsViewModel；開啟時讀取各廠的紀錄。</summary>
public partial class SharedIncidentsWindow : Window
{
    public SharedIncidentsWindow(SharedIncidentsViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        Loaded += async (_, _) => await vm.RefreshCommand.ExecuteAsync(null);
    }
}
