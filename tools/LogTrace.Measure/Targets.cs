namespace LogTrace.Measure;

/// <summary>ADR-0031 第 7 點的驗收目標。</summary>
public static class Targets
{
    public const double OpenPrivateGb = 2.0;
    public const double SearchIncreaseGb = 1.0;
    public const double FirstBatchSeconds = 2.0;
    public const double HangSeconds = 1.0;
    public const double ArrowStepSeconds = 0.3;
    public const double ExitSeconds = 5.0;
    /// <summary>時間軸拖曳每一步最慢（#252，使用者決定 2026-12-03）。</summary>
    public const double TimelineDragStepSeconds = 0.1;
}

/// <summary>量測用的搜尋（engineer-pc-checklist.md 第 4 步的第 1、2、6、7 項；上次現場筆電在 2、6、7 項記憶體用完）。</summary>
public sealed record MeasureQuery(string Name, string AllOf, string AnyOf = "", string NoneOf = "")
{
    public static IReadOnlyList<MeasureQuery> Default { get; } =
    [
        new("1 卸貨", "卸貨"),
        new("2 CMD_NO", "CMD_NO"),
        new("6 任一包含", "", "出庫循環 卸貨完成"),
        new("7 不包含", "CMD_NO", "", "卸貨"),
    ];
}

/// <summary>一項量測結果。</summary>
public sealed record MeasureRow(string Item, string Value, string Target, bool? Pass, string Note = "");
