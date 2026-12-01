using LogTrace.Engine.Events;
using LogTrace.Engine.Playback;
using LogTrace.Engine.Plants;
using LogTrace.Workspace.Playback;

namespace LogTrace.Workspace.Tests;

/// <summary>
/// 測試用：以少量虛構事件的清單載入回放。程式本身不再有「全部事件清單」的載入方式（ADR-0031 第 3 點，#236），
/// 一律以事件序號查時間與事件。
/// </summary>
static class PlaybackTestExtensions
{
    public static void Load(this PlaybackViewModel playback, WorldModel model, LayoutSection layout, IReadOnlyList<LogEvent> events, bool hasStateRules,
        IReadOnlyList<KeyValuePair<string, string>>? stationModeNames = null, IReadOnlyList<Stall>? stalls = null)
    {
        var bySeq = events.ToDictionary(e => e.Sequence);
        playback.Load(model, layout, s => bySeq.TryGetValue(s, out var e) ? e.Timestamp : null, s => bySeq.GetValueOrDefault(s),
            hasStateRules, stationModeNames, stalls);
    }
}
