using LogTrace.Engine.Plants;
using LogTrace.Tests.Support;
using LogTrace.Workspace.Layout;
using LogTrace.Workspace.Playback;

namespace LogTrace.Workspace.Tests;

// 現場擺設：Server 機櫃、AP Server 機櫃、工站電腦、自助機（ADR-0032）。內容全部是虛構的。
public sealed class SiteFixtureTests : IDisposable
{
    readonly TempFolder _tmp = new();

    public void Dispose() => _tmp.Dispose();

    [Fact]
    public void 新增按鈕另開一組現場擺設_排在輔助之後()
    {
        var groups = LayoutElementTypes.Groups;
        Assert.Equal(["本公司設備", "其他公司", "輔助", "現場擺設"], groups.Select(g => g.Title));
        Assert.Equal([LayoutElementType.ServerCabinet, LayoutElementType.ApServerCabinet, LayoutElementType.StationPc, LayoutElementType.Kiosk], groups[^1].Types);
        Assert.Equal(["Server 機櫃", "AP Server 機櫃", "工站電腦", "自助機"], groups[^1].Types.Select(LayoutElementTypes.Label));
    }

    [Fact]
    public void 編輯器_新增時用預設尺寸_沒有別名_id不重複()
    {
        var vm = new LayoutEditorViewModel(new PlantConfigLibrary(Path.Combine(_tmp.Path, "Plants")), new FakeUserInteraction());

        (string, double, double, double) Add(LayoutElementType t)
        {
            vm.AddElementCommand.Execute(t);
            var e = vm.SelectedElement!;
            Assert.False(e.CanHaveAliases);
            return (e.TypeLabel, e.W, e.H, e.ToModel().Height!.Value);
        }

        Assert.Equal(("Server 機櫃", 0.6, 1.2, 2.0), Add(LayoutElementType.ServerCabinet));
        Assert.Equal(("AP Server 機櫃", 0.6, 1.2, 2.0), Add(LayoutElementType.ApServerCabinet));
        Assert.Equal(("工站電腦", 0.6, 0.6, 1.8), Add(LayoutElementType.StationPc));
        Assert.Equal(("自助機", 0.6, 0.5, 1.6), Add(LayoutElementType.Kiosk));
        Add(LayoutElementType.ServerCabinet);
        Assert.Equal(vm.Elements.Count, vm.Elements.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void 場景與回放_種類名稱與預設高度_不推導狀態()
    {
        var layout = new LayoutSection
        {
            Elements =
            [
                new() { Id = "svr-1", Type = LayoutElementType.ServerCabinet, Name = "機櫃", X = 0, Y = 0, W = 0.6, H = 1.2, Rotation = 0 },
                new() { Id = "aps-1", Type = LayoutElementType.ApServerCabinet, Name = "AP", X = 1, Y = 0, W = 0.6, H = 1.2, Rotation = 0 },
                new() { Id = "wpc-1", Type = LayoutElementType.StationPc, Name = "電腦", X = 2, Y = 0, W = 0.6, H = 0.6, Rotation = 0 },
                new() { Id = "ksk-1", Type = LayoutElementType.Kiosk, Name = "自助機", X = 3, Y = 0, W = 0.6, H = 0.5, Rotation = 90, Height = 1.7 },
            ],
        };

        var scene = PlaybackScene.LayoutOf(layout);

        Assert.Equal([("serverCabinet", 2.0), ("apServerCabinet", 2.0), ("stationPc", 1.8), ("kiosk", 1.7)], scene.Elements.Select(e => (e.Type, e.Height)));
        var byId = layout.Elements.ToDictionary(e => e.Id);
        var floors = LayoutFloors.Of(layout);
        Assert.All(layout.Elements, e => Assert.True(new PlaybackElementViewModel(e, byId, floors).IsAuxiliary));
    }
}
