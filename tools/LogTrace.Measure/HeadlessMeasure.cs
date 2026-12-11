using System.ComponentModel;
using System.Diagnostics;
using LogTrace.Engine.Import;
using LogTrace.Workspace;
using LogTrace.Workspace.Layout;

namespace LogTrace.Measure;

/// <summary>
/// 不含畫面的量測（Jev 0.77）：與實際程式相同的搜尋與畫面邏輯（MainViewModel），量第一批搜尋結果出現的時間與總時間。
/// 開啟實際程式量過的同一個案件（實際程式要先關閉）。
/// </summary>
public sealed class HeadlessMeasure(string dataRoot, Action<string> log)
{
    public async Task<List<MeasureRow>> RunAsync(IReadOnlyList<MeasureQuery> queries)
    {
        var rows = new List<MeasureRow>();
        var work = Path.Combine(dataRoot, "headless");
        Directory.CreateDirectory(work);
        using var vm = new MainViewModel(new SettingsStore(Path.Combine(work, "settings.json")), new NoInteraction(), Path.Combine(dataRoot, "Cases"), _ => false);
        vm.SelectedCase = vm.Cases.FirstOrDefault() ?? throw new InvalidOperationException("沒有案件；先執行實際程式的量測（會匯入）。");
        await vm.OpenSelectedCaseCommand.ExecuteAsync(null);
        await vm.WaitForIndexAsync();
        log($"不含畫面：{vm.Status}");
        foreach (var q in queries)
        {
            (vm.SearchAllOf, vm.SearchAnyOf, vm.SearchNoneOf) = (q.AllOf, q.AnyOf, q.NoneOf);
            var clock = Stopwatch.StartNew();
            double first = -1;
            void Changed(object? s, PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(MainViewModel.MatchCount) && vm.MatchCount > 0 && first < 0) first = clock.Elapsed.TotalSeconds;
            }
            vm.PropertyChanged += Changed;
            await vm.SearchCommand.ExecuteAsync(null);
            vm.PropertyChanged -= Changed;
            var total = clock.Elapsed.TotalSeconds;
            log($"不含畫面 搜尋 {q.Name}：第一批 {first:N2} 秒、全部 {total:N2} 秒；{vm.SearchStatus}");
            rows.Add(new($"搜尋 {q.Name}：第一批結果出現（不含畫面）", first < 0 ? "沒有符合" : $"{first:N2} 秒", $"{Targets.FirstBatchSeconds} 秒以內",
                first < 0 ? null : first <= Targets.FirstBatchSeconds, $"全部完成 {total:N2} 秒；{vm.SearchStatus}"));
            vm.ClearSearchCommand.Execute(null);
        }
        vm.CloseCaseCommand.Execute(null);
        return rows;
    }

    /// <summary>量測不會開啟任何對話框。</summary>
    sealed class NoInteraction : IUserInteraction
    {
        public string? PickFolder(string title) => null;
        public string? PickArchive(string title) => null;
        public bool Confirm(string title, string message) => false;
        public IReadOnlySet<string>? ResolveConflicts(IReadOnlyList<ImportItem> conflicts) => null;
        public void OpenFolder(string folder) { }
        public string? PickPlantConfigFile(string initialFolder) => null;
        public string? PickPlantConfigSavePath(string initialFolder, string suggestedFileName) => null;
        public string? PickFlowFile(string initialFolder) => null;
        public string? PickFlowSavePath(string initialFolder, string suggestedFileName) => null;
        public void ShowLayoutEditor(LayoutEditorViewModel editor) { }
        public void ShowSharedIncidents(LogTrace.Workspace.Incidents.SharedIncidentsViewModel shared) { }
        public bool EditTimeCorrection(TimeCorrectionViewModel editor) => false;
    }
}
