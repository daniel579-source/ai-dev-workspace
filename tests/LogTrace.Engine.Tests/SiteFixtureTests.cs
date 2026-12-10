using LogTrace.Engine.Plants;

namespace LogTrace.Engine.Tests;

// 現場擺設：Server 機櫃、AP Server 機櫃、工站電腦、自助機（ADR-0032）。配置全部是虛構的。
public sealed class SiteFixtureTests
{
    static readonly LayoutElementType[] Fixtures =
        [LayoutElementType.ServerCabinet, LayoutElementType.ApServerCabinet, LayoutElementType.StationPc, LayoutElementType.Kiosk];

    [Fact]
    public void 用到現場擺設時格式版本為14_讀寫往返_沒用到時照舊()
    {
        var doc = new PlantConfigDocument { Plant = "虛構廠" };
        doc.Layout.Elements = [new() { Id = "fc-1", Type = LayoutElementType.Fence, Name = "圍欄", Points = [new RailPoint(0, 0), new RailPoint(5, 0)] }];
        Assert.Equal(8, doc.RequiredFormatVersion());

        doc.Layout.Elements = [.. Fixtures.Select((t, i) => new LayoutElement { Id = $"fx-{i}", Type = t, Name = $"擺設{i}", X = i * 2, Y = 0, W = 0.6, H = 1.2, Rotation = 0 })];
        Assert.Equal(14, doc.RequiredFormatVersion());
        Assert.Empty(PlantConfigFile.Validate(doc));

        var json = PlantConfigFile.Serialize(doc);
        foreach (var name in new[] { "serverCabinet", "apServerCabinet", "stationPc", "kiosk" })
            Assert.Contains($"\"type\": \"{name}\"", json);
        Assert.Equal(Fixtures, PlantConfigFile.Deserialize(json).Layout.Elements.Select(e => e.Type));
    }

    [Fact]
    public void 現場擺設不能有別名_不能當輸送線的端點_也不是站點()
    {
        foreach (var t in Fixtures)
        {
            Assert.True(LayoutElement.IsFixture(t));
            Assert.False(LayoutElement.CanHaveAliases(t));
            Assert.False(LayoutElement.CanBeConveyorEnd(t));
            Assert.False(LayoutElement.IsStationLike(t));
            Assert.False(LayoutElement.HasPath(t));
        }
        Assert.False(LayoutElement.IsFixture(LayoutElementType.Workstation));
        Assert.False(LayoutElement.IsFixture(LayoutElementType.FenceGate));
    }
}
