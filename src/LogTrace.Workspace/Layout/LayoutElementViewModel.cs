using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using LogTrace.Engine.Plants;

namespace LogTrace.Workspace.Layout;

/// <summary>自訂屬性的一列（鍵＝值，值一律是文字；ADR-0006 第 6 點）。</summary>
public sealed partial class PropertyItemViewModel(string key, string value) : ObservableObject
{
    [ObservableProperty]
    public partial string Key { get; set; } = key;

    [ObservableProperty]
    public partial string Value { get; set; } = value;
}

/// <summary>
/// Layout 編輯器中的一個元素。單位為公尺；X、Y 為未旋轉時左上角的位置，W 為寬、H 為深，旋轉以中心點為準。
/// 輸送線沒有位置與尺寸，畫面上以 Line* 連接兩端元素的中心；連到搬送機的那一端改畫到交接點。
/// </summary>
public sealed partial class LayoutElementViewModel : ObservableObject
{
    readonly Dictionary<string, JsonElement>? _extra;

    public LayoutElementViewModel(LayoutElement e)
    {
        Id = e.Id;
        Type = e.Type;
        Name = e.Name ?? "";
        Floor = e.Floor ?? "";
        IsUpperDeck = e.Deck == LayoutDeck.Upper;
        X = e.X ?? 0;
        Y = e.Y ?? 0;
        W = e.W ?? 0;
        H = e.H ?? 0;
        Rotation = e.Rotation ?? 0;
        Height = e.Height ?? 0;
        Row = e.Row ?? "";
        ColFrom = e.ColFrom ?? 1;
        ColTo = e.ColTo ?? 1;
        Levels = e.Levels ?? 1;
        LevelHeight = e.LevelHeight ?? 0;
        From = e.From;
        To = e.To;
        Bidirectional = e.Bidirectional == true;
        FromPoint = e.FromPoint;
        ToPoint = e.ToPoint;
        Aliases = new ObservableCollection<string>(e.Aliases ?? []);
        Props = new ObservableCollection<PropertyItemViewModel>((e.Props ?? []).Select(p => new PropertyItemViewModel(p.Key, p.Value)));
        Aliases.CollectionChanged += (_, _) => OnPropertyChanged(nameof(AliasesText));
        DoorState = e.DoorState;
        RailPoints = e.Points ?? [];
        Closed = e.Closed == true;
        Rail = e.Rail;
        Owner = e.Owner;
        IsBinBcr = e.Reads == BcrReads.Bin;
        ServedFloors = e.ServedFloors ?? [];
        Conveyors = new ObservableCollection<string>(e.Conveyors ?? []);
        Conveyors.CollectionChanged += (_, _) => OnPropertyChanged(nameof(Conveyors));
        _extra = e.Extra;
    }

    /// <summary>畫布與清單上顯示的別名；沒有別名時為 null（不顯示）。</summary>
    public string? AliasesText => Aliases.Count == 0 ? null : string.Join("・", Aliases);

    /// <summary>是否為編輯器中選取的元素（畫面以框線標出）。</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public string Id { get; }
    public LayoutElementType Type { get; }
    public string TypeLabel => LayoutElementTypes.Label(Type);

    public bool CanHaveAliases => LayoutElement.CanHaveAliases(Type);
    public bool IsRack => Type == LayoutElementType.Rack;
    public bool IsConveyor => Type == LayoutElementType.Conveyor;
    /// <summary>有位置與尺寸（x、y、w、h、rotation）的元素；輸送線與導軌沒有。</summary>
    public bool HasGeometry => !IsConveyor && !IsPath;
    public bool IsFireDoor => Type == LayoutElementType.FireDoor;
    public bool IsRail => Type == LayoutElementType.Rail;
    /// <summary>以折線編輯的元素：導軌與圍欄（ADR-0020）。</summary>
    public bool IsPath => LayoutElement.HasPath(Type);
    public bool IsFence => Type == LayoutElementType.Fence;
    public bool IsVehicle => Type == LayoutElementType.Vehicle;
    public bool IsRm => Type == LayoutElementType.Rm;

    /// <summary>可以指定所走的導軌：搬送機（STV）、RM（ADR-0019）與 Conv（ADR-0028，位置依貨物推估）。</summary>
    public bool CanHaveRail => LayoutElement.CanHaveRail(Type);
    public bool IsElevator => Type == LayoutElementType.Elevator;

    /// <summary>以「所屬 Conv」指定位置意義的元素：BCR 與磅秤（ADR-0027）。</summary>
    public bool HasOwner => LayoutElement.HasOwner(Type);
    public bool IsBcr => Type == LayoutElementType.Bcr;

    /// <summary>BCR 與磅秤所屬的 Conv（元素 id）；沒有指定時為 null。</summary>
    [ObservableProperty]
    public partial string? Owner { get; set; }

    /// <summary>BCR 讀桶的條碼（桶 BCR）；false＝棧板 BCR。</summary>
    [ObservableProperty]
    public partial bool IsBinBcr { get; set; }

    /// <summary>電梯服務的樓層（ADR-0006 第 15 點）；每次修改整個換掉。電梯不使用 Floor。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> ServedFloors { get; set; }

    // ---- 導軌（ADR-0006 第 14 點） ----

    /// <summary>導軌的點與各段的凸度（樓層座標，公尺）；每次修改整個換掉。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<RailPoint> RailPoints { get; set; }

    /// <summary>導軌是否頭尾相接。</summary>
    [ObservableProperty]
    public partial bool Closed { get; set; }

    /// <summary>搬送機所走的導軌 id；沒有時為 null。</summary>
    [ObservableProperty]
    public partial string? Rail { get; set; }

    /// <summary>導軌在畫面上的路徑（WPF 路徑語法，公尺，含樓層位移；由編輯器更新）。</summary>
    [ObservableProperty]
    public partial string? RailPathData { get; set; }

    /// <summary>選取導軌時畫出的把手（點與每段的中點，畫面上的公尺；由編輯器更新）。</summary>
    public System.Collections.ObjectModel.ObservableCollection<RailHandleViewModel> RailHandles { get; } = [];

    public RailPath Path() => new(RailPoints, Closed);

    /// <summary>防火門的平時狀態（編輯器手動設定）；null＝不設定。回放時還沒有 LOG 事件就以它為推估。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DoorStateText), nameof(DoorStateIndex))]
    public partial DoorState? DoorState { get; set; }

    /// <summary>屬性面板下拉選單的位置：0＝不設定、1＝開、2＝關（<see cref="DoorStates.Choices"/> 的順序）。</summary>
    public int DoorStateIndex
    {
        get => DoorStates.Choices.ToList().IndexOf(DoorState);
        set
        {
            if (value >= 0 && value < DoorStates.Choices.Count) DoorState = DoorStates.Choices[value];
        }
    }

    /// <summary>畫布上顯示的平時狀態；不是防火門或沒有設定時為 null。</summary>
    public string? DoorStateText => IsFireDoor && DoorState is not null ? "平時" + DoorStates.Text(DoorState) : null;

    /// <summary>防火門關聯的輸送線 id（穿過這扇門的輸送線）。</summary>
    public ObservableCollection<string> Conveyors { get; }

    [ObservableProperty]
    public partial string Name { get; set; }

    /// <summary>所屬樓層的名稱（ADR-0006 第 13 點）；輸送線不使用（畫在兩端的樓層）。</summary>
    [ObservableProperty]
    public partial string Floor { get; set; }

    /// <summary>是否在同一樓層的上層（false＝下層）；輸送線取起點的層段，電梯不使用。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeckName), nameof(DeckText))]
    public partial bool IsUpperDeck { get; set; }

    /// <summary>屬性面板的層段（「下層」或「上層」）。</summary>
    public string DeckName
    {
        get => LayoutFloors.DeckLabel(IsUpperDeck ? LayoutDeck.Upper : LayoutDeck.Lower);
        set => IsUpperDeck = value == LayoutFloors.DeckLabel(LayoutDeck.Upper);
    }

    /// <summary>元素清單顯示的層段：上層顯示「上層」，下層不顯示。</summary>
    public string DeckText => IsUpperDeck ? LayoutFloors.DeckLabel(LayoutDeck.Upper) : "";

    /// <summary>可以設定層段的元素：輸送線（取起點的層段）與電梯（以服務的樓層表示）以外。</summary>
    public bool CanHaveDeck => !IsConveyor && !IsElevator;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CenterX), nameof(ViewX))]
    public partial double X { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CenterY), nameof(ViewY))]
    public partial double Y { get; set; }

    // 畫面上的位置（由編輯器更新）：並排檢視時加上所在樓層區域的位移；單層檢視時其他樓層的元素不顯示

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewX))]
    public partial double OffsetX { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewY))]
    public partial double OffsetY { get; set; }

    /// <summary>畫布上的左上角（公尺）＝ X ＋ 所在樓層的位移。</summary>
    public double ViewX => X + OffsetX;

    public double ViewY => Y + OffsetY;

    /// <summary>是否畫在畫布上：單層檢視時只畫目前樓層的元素。</summary>
    [ObservableProperty]
    public partial bool IsOnCanvas { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CenterX))]
    public partial double W { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CenterY))]
    public partial double H { get; set; }

    /// <summary>0、90、180、270 度。</summary>
    [ObservableProperty]
    public partial int Rotation { get; set; }

    [ObservableProperty]
    public partial double Height { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RackSummary))]
    public partial string Row { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RackSummary))]
    public partial int ColFrom { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RackSummary))]
    public partial int ColTo { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RackSummary), nameof(RackHeight))]
    public partial int Levels { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RackHeight))]
    public partial double LevelHeight { get; set; }

    /// <summary>料架的高度＝層數 × 每層高度（ADR-0006 第 5 點）。</summary>
    public double RackHeight => Levels * LevelHeight;

    public string RackSummary => $"排 {Row}　列 {ColFrom}～{ColTo}　{Levels} 層";

    [ObservableProperty]
    public partial string? From { get; set; }

    [ObservableProperty]
    public partial string? To { get; set; }

    /// <summary>輸送線是否雙向；否則方向為起點 → 終點。</summary>
    [ObservableProperty]
    public partial bool Bidirectional { get; set; }

    /// <summary>起點是搬送機時的交接點（公尺）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFromPoint), nameof(TransferPointsText))]
    public partial LayoutPoint? FromPoint { get; set; }

    /// <summary>終點是搬送機時的交接點（公尺）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToPoint), nameof(TransferPointsText))]
    public partial LayoutPoint? ToPoint { get; set; }

    public bool HasFromPoint => FromPoint is not null;
    public bool HasToPoint => ToPoint is not null;

    /// <summary>屬性面板顯示的交接點；沒有連到搬送機時為 null。</summary>
    public string? TransferPointsText =>
        FromPoint is null && ToPoint is null ? null
        : string.Join("　", new[] { FromPoint is { } f ? $"起點 ({f.X:0.##}, {f.Y:0.##})" : null, ToPoint is { } t ? $"終點 ({t.X:0.##}, {t.Y:0.##})" : null }.OfType<string>());

    public ObservableCollection<string> Aliases { get; }
    public ObservableCollection<PropertyItemViewModel> Props { get; }

    /// <summary>存檔檢查時發現問題（例如別名重複），畫面上以醒目的框線標出。</summary>
    [ObservableProperty]
    public partial bool HasIssue { get; set; }

    public double CenterX => X + W / 2;
    public double CenterY => Y + H / 2;

    // 輸送線：兩端元素的中心（由編輯器更新）
    [ObservableProperty]
    public partial double LineX1 { get; set; }

    [ObservableProperty]
    public partial double LineY1 { get; set; }

    [ObservableProperty]
    public partial double LineX2 { get; set; }

    [ObservableProperty]
    public partial double LineY2 { get; set; }

    public LayoutElement ToModel()
    {
        if (IsPath)
            return new LayoutElement
            {
                Id = Id, Type = Type, Name = Name, Floor = string.IsNullOrWhiteSpace(Floor) ? null : Floor,
                Deck = IsUpperDeck ? LayoutDeck.Upper : null,
                Points = [.. RailPoints], Closed = Closed ? true : null, Props = PropsModel(), Extra = _extra,
            };
        if (IsConveyor)
            return new LayoutElement
            {
                Id = Id, Type = Type, Name = string.IsNullOrWhiteSpace(Name) ? null : Name, From = From, To = To, // 輸送線不存樓層
                Bidirectional = Bidirectional ? true : null, FromPoint = FromPoint, ToPoint = ToPoint, Props = PropsModel(), Extra = _extra,
            };
        return new LayoutElement
        {
            Id = Id,
            Type = Type,
            Name = Name,
            Floor = IsElevator || string.IsNullOrWhiteSpace(Floor) ? null : Floor,
            Deck = IsUpperDeck && !IsElevator ? LayoutDeck.Upper : null,
            ServedFloors = IsElevator ? [.. ServedFloors] : null,
            Aliases = CanHaveAliases ? [.. Aliases] : null,
            X = X,
            Y = Y,
            W = W,
            H = H,
            Rotation = Rotation,
            Height = IsRack ? null : Height,
            Row = IsRack ? Row : null,
            ColFrom = IsRack ? ColFrom : null,
            ColTo = IsRack ? ColTo : null,
            Levels = IsRack ? Levels : null,
            LevelHeight = IsRack ? LevelHeight : null,
            DoorState = IsFireDoor ? DoorState : null,
            Rail = CanHaveRail && !string.IsNullOrEmpty(Rail) ? Rail : null,
            Owner = HasOwner && !string.IsNullOrEmpty(Owner) ? Owner : null,
            Reads = IsBcr && IsBinBcr ? BcrReads.Bin : null,
            Conveyors = IsFireDoor && Conveyors.Count > 0 ? [.. Conveyors] : null,
            Props = PropsModel(),
            Extra = _extra,
        };
    }

    List<KeyValuePair<string, string>>? PropsModel() =>
        Props.Count == 0 ? null : Props.Select(p => new KeyValuePair<string, string>(p.Key.Trim(), p.Value)).ToList();
}

/// <summary>元素種類的名稱與新增時的預設值（沿用 Layout 編輯器原型）。</summary>
public static class LayoutElementTypes
{
    /// <summary>新增按鈕的分組（ADR-0026 第 6 點）：本公司設備、其他公司、輔助。</summary>
    public static IReadOnlyList<LayoutElementTypeGroup> Groups { get; } =
    [
        new("本公司設備", [LayoutElementType.Conv, LayoutElementType.Workstation, LayoutElementType.Vehicle, LayoutElementType.Rm, LayoutElementType.Elevator,
            LayoutElementType.Rack, LayoutElementType.FireDoor, LayoutElementType.Bcr, LayoutElementType.Scale]),
        new("其他公司", [LayoutElementType.Eq]),
        new("輔助", [LayoutElementType.Conveyor, LayoutElementType.Rail, LayoutElementType.Fence, LayoutElementType.FenceGate, LayoutElementType.Area, LayoutElementType.Label]),
        new("現場擺設", [LayoutElementType.ServerCabinet, LayoutElementType.ApServerCabinet, LayoutElementType.StationPc, LayoutElementType.Kiosk]), // ADR-0032
    ];

    /// <summary>可以新增的種類（依分組的順序）。</summary>
    public static IReadOnlyList<LayoutElementType> Addable { get; } = [.. Groups.SelectMany(g => g.Types)];

    /// <summary>
    /// 元素清單與下拉選單的顯示順序：先依類型（新增按鈕的順序），同類型再依名稱（自然排序）；
    /// 名稱空白的排在同類型最前面，名稱相同時依 id。
    /// </summary>
    public static IComparer<LayoutElementViewModel> ListOrder { get; } = Comparer<LayoutElementViewModel>.Create((a, b) =>
    {
        int c = TypeRank(a.Type).CompareTo(TypeRank(b.Type));
        if (c == 0) c = NaturalCompare(a.Name.Trim(), b.Name.Trim());
        return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
    });

    static int TypeRank(LayoutElementType type)
    {
        for (int i = 0; i < Addable.Count; i++)
            if (Addable[i] == type) return i;
        return int.MaxValue;
    }

    /// <summary>自然排序：連續的數字依數值比較（站點2 在 站點10 之前），其餘依目前語系、不分大小寫。</summary>
    public static int NaturalCompare(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            int si = i, sj = j, c;
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                var (x, y) = (a[si..i].TrimStart('0'), b[sj..j].TrimStart('0'));
                c = x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);
            }
            else
            {
                while (i < a.Length && !char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && !char.IsAsciiDigit(b[j])) j++;
                c = string.Compare(a[si..i], b[sj..j], StringComparison.CurrentCultureIgnoreCase);
            }
            if (c != 0) return c;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    public static string Label(LayoutElementType type) => type switch
    {
        LayoutElementType.Conv => "Conv", // 原本的站點與原本的 Conv（dock）合併（ADR-0026）
        LayoutElementType.Rack => "料架",
        LayoutElementType.Vehicle => "搬送機",
        LayoutElementType.Rm => "RM",
        LayoutElementType.FireDoor => "防火門",
        LayoutElementType.Rail => "導軌",
        LayoutElementType.Elevator => "電梯",
        LayoutElementType.Conveyor => "輸送線",
        LayoutElementType.Area => "區域",
        LayoutElementType.Label => "文字",
        LayoutElementType.Workstation => "工站點",
        LayoutElementType.Fence => "圍欄",
        LayoutElementType.FenceGate => "圍欄門",
        LayoutElementType.Eq => "EQ",
        LayoutElementType.Bcr => "BCR",
        LayoutElementType.Scale => "磅秤",
        LayoutElementType.ServerCabinet => "Server 機櫃",
        LayoutElementType.ApServerCabinet => "AP Server 機櫃",
        LayoutElementType.StationPc => "工站電腦",
        LayoutElementType.Kiosk => "自助機",
        _ => type.ToString(),
    };

    public static string IdPrefix(LayoutElementType type) => type switch
    {
        LayoutElementType.Conv => "st",
        LayoutElementType.Rack => "rk",
        LayoutElementType.Vehicle => "vh",
        LayoutElementType.Rm => "rm",
        LayoutElementType.FireDoor => "fd",
        LayoutElementType.Rail => "rl",
        LayoutElementType.Elevator => "ev",
        LayoutElementType.Conveyor => "cv",
        LayoutElementType.Area => "ar",
        LayoutElementType.Label => "tx",
        LayoutElementType.Workstation => "ws",
        LayoutElementType.Fence => "fc",
        LayoutElementType.FenceGate => "fg",
        LayoutElementType.Eq => "eqp", // 舊設定檔中原本的 Conv（dock）是 eq 開頭
        LayoutElementType.Bcr => "bc",
        LayoutElementType.Scale => "sc",
        LayoutElementType.ServerCabinet => "svr",
        LayoutElementType.ApServerCabinet => "aps",
        LayoutElementType.StationPc => "wpc",
        LayoutElementType.Kiosk => "ksk",
        _ => "el",
    };

    /// <summary>預設尺寸（寬、深、高，公尺）。</summary>
    public static (double W, double H, double Height) DefaultSize(LayoutElementType type) => type switch
    {
        LayoutElementType.Conv => (2, 2, 0.8),
        LayoutElementType.Workstation => (2, 2, 0.8),
        LayoutElementType.FenceGate => (1, 0.1, 2.5),
        LayoutElementType.Eq => (1.5, 1.5, 1.8),
        LayoutElementType.Rack => (12, 1.5, 0),
        LayoutElementType.Vehicle => (2.5, 1.2, 0.8),
        LayoutElementType.Rm => (2, 1.2, 12.5), // 與新料架預設的高度相同（5 層 × 2.5 公尺，#123 使用者決定）
        LayoutElementType.FireDoor => (2, 0.5, 3),
        LayoutElementType.Elevator => (2, 2, 3),
        LayoutElementType.Area => (6, 4, 0),
        LayoutElementType.Label => (3, 1, 0),
        LayoutElementType.Bcr => (0.5, 0.5, 1.2),
        LayoutElementType.Scale => (1.5, 1.5, 0.1),
        LayoutElementType.ServerCabinet or LayoutElementType.ApServerCabinet => (0.6, 1.2, 2.0), // 一般 42U 機櫃（ADR-0032）
        LayoutElementType.StationPc => (0.6, 0.6, 1.8),
        LayoutElementType.Kiosk => (0.6, 0.5, 1.6),
        _ => (0, 0, 0),
    };
}

/// <summary>防火門平時狀態的選項與文字。</summary>
public static class DoorStates
{
    /// <summary>編輯器的選項：不設定、開、關。</summary>
    public static IReadOnlyList<DoorState?> Choices { get; } = [null, Engine.Plants.DoorState.Open, Engine.Plants.DoorState.Closed];

    public static string Text(DoorState? state) => state switch
    {
        Engine.Plants.DoorState.Open => "開",
        Engine.Plants.DoorState.Closed => "關",
        _ => "不設定",
    };
}

/// <summary>導軌的把手：點（拖曳移動那一點）或某一段的中點（拖曳調整彎度）。座標是畫面上的公尺。</summary>
public sealed partial class RailHandleViewModel(LayoutElementViewModel rail, bool isPoint, int index, double x, double y) : ObservableObject
{
    public LayoutElementViewModel Rail { get; } = rail;
    public bool IsPoint { get; } = isPoint;
    public int Index { get; } = index;
    public double X { get; } = x;
    public double Y { get; } = y;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>新增按鈕的一組：標題與種類。</summary>
public sealed record LayoutElementTypeGroup(string Title, IReadOnlyList<LayoutElementType> Types);
