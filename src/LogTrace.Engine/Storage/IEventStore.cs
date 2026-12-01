using LogTrace.Engine.Events;

namespace LogTrace.Engine.Storage;

/// <summary>
/// 案件內的一個原始檔版本（ADR-0002 第 4、5 點）。同一個相對路徑可以有多個版本（重複匯入時內容不同），
/// 舊版本永遠保留；同一時間只有一個版本參與查詢（Active）。
/// </summary>
/// <param name="RelativePath">從日期資料夾起算的路徑，例如 20300107/PLC-2030-01-07/PLCLOG.txt；也是穩定識別碼的一部分。</param>
/// <param name="Version">版本，從 1 起算。</param>
/// <param name="StoragePath">複本在案件 raw\ 下的路徑：第 1 版與相對路徑相同，之後的版本放在 _versions\&lt;版本&gt;\ 下。</param>
/// <param name="StreamKey">同一 Logger 的輪替順序（見 SourceFile.StreamKey）。</param>
/// <param name="Encoding">解碼使用的編碼（UTF-8 或 Big5）。</param>
/// <param name="Unparsable">整個檔案不符合共通格式，沒有產生事件（ADR-0004 第 6 點），可以用原始文字的方式開啟。</param>
/// <param name="SourcePath">匯入時的原始位置（資料夾中的檔案，或「壓縮檔路徑|壓縮檔內的路徑」）。</param>
public sealed record StoredFile(
    string RelativePath, int Version, string StoragePath, bool Active,
    string Module, string DayFolder, string Logger, string StreamKey,
    long Size, string Sha256, string Encoding, int EventCount, bool Unparsable,
    long ImportId, string SourcePath, DateTimeOffset ImportedAt);

/// <summary>一次匯入（ADR-0002 第 4 點：記錄原始路徑與匯入時間；壓縮檔另存一份在案件的 sources\ 下）。</summary>
/// <param name="ArchiveCopy">壓縮檔在案件 sources\ 下的檔名；來源是資料夾時為 null。</param>
public sealed record ImportRecord(long Id, DateTimeOffset Time, string SourcePath, string SourceKind, string? ArchiveSha256, string? ArchiveCopy);

/// <summary>稽核紀錄的一筆（ADR-0009 第 5 點）：操作人（作業系統帳號）、時間、操作種類、對象與內容。</summary>
public sealed record AuditEntry(DateTimeOffset Time, string User, string Action, string Target, string Detail)
{
    public static string CurrentUser => $@"{Environment.UserDomainName}\{Environment.UserName}";

    public static AuditEntry Now(string action, string target, string detail = "") =>
        new(DateTimeOffset.Now, CurrentUser, action, target, detail);
}

/// <summary>案件的中繼資料。Plant 是建立案件時所選廠別設定的匯入相關部分（ADR-0002 第 7 點）。</summary>
public sealed record CaseInfo(string Name, LogTrace.Engine.Plants.PlantConfig Plant, DateTimeOffset CreatedAt)
{
    /// <summary>案件的時間偏移量（ADR-0003 第 5 點）。</summary>
    public TimeCorrection Correction { get; init; } = TimeCorrection.None;
}

/// <summary>
/// 儲存層介面（ADR-0001：儲存層要可以替換；ADR-0011：目前實作為 SQLite）。
/// 事件依事件序號儲存與讀取。
/// </summary>
public interface IEventStore : IDisposable
{
    void SaveInfo(CaseInfo info);
    CaseInfo LoadInfo(bool requireCurrentSchema = true);

    long NextImportId();

    /// <summary>保存建立案件時所用廠別設定檔的完整快照（含 Layout）與來源路徑（ADR-0006 第 8 點）。</summary>
    void SavePlantSnapshot(string json, string? sourcePath);

    /// <summary>廠別設定檔的快照與來源路徑；沒有快照（內建預設或之前建立的案件）時為 null。</summary>
    (string? Json, string? SourcePath) LoadPlantSnapshot();

    /// <summary>
    /// 以重建的內容取代案件的事件等，並更新案件資訊與稽核紀錄（單一交易）。
    /// snapshotJson 不為 null 時（套用新版廠別設定）一併更新快照與來源路徑。
    /// 事件依暫存的排序結果寫入，解析欄位與效果以 extractor 分頁產生（ADR-0031 第 9 點）；取消時案件維持原狀。
    /// </summary>
    void Rebuild(IReadOnlyList<StoredFile> files, StagedEvents events, Parsing.FieldExtractor extractor, CaseInfo info,
        string? snapshotJson, string? sourcePath, AuditEntry audit, CancellationToken ct = default);

    /// <summary>
    /// 以單一交易寫入一次匯入：匯入紀錄、案件中所有的檔案版本（取代原本的清單）、重新排序後的全部事件、稽核紀錄。
    /// 事件依暫存的排序結果寫入（以檔案在 files 中的位置對應），解析欄位與效果以 extractor 分頁產生（ADR-0031 第 9 點）；
    /// 取消時案件維持匯入前的狀態。
    /// </summary>
    void SaveImport(ImportRecord import, IReadOnlyList<StoredFile> files, StagedEvents events, Parsing.FieldExtractor extractor,
        IReadOnlyList<AuditEntry> audit, CancellationToken ct = default);

    /// <summary>
    /// 以新的解析規則重新抽出欄位與效果（依事件序號分頁，ADR-0031 第 9 點）取代原本的，並更新案件保存的規則（單一交易）；
    /// audit 依欄位值的數目產生稽核紀錄。傳回欄位值的數目。
    /// </summary>
    long ReplaceFields(Parsing.FieldExtractor extractor, CaseInfo info, Func<long, AuditEntry> audit, CancellationToken ct = default);

    /// <summary>補上缺少的搜尋用文字（之前建立的案件）；傳回補上的筆數。</summary>
    int EnsureSearchText();

    /// <summary>案件內容的版本：每次寫入事件都會改變（全文索引的分片以它判斷是否過期）。</summary>
    string GetContentVersion();

    /// <summary>每個日期資料夾的事件序號範圍與原始 LOG 大小。</summary>
    IReadOnlyList<Search.SearchDay> GetDays();

    /// <summary>
    /// 依條件搜尋事件（ADR-0010、ADR-0011 第 6 點），傳回事件序號（依時間排序）與執行方式。
    /// 已建好索引的日期依規則使用索引，其餘依事件序號分片平行掃描（依時間先後領取）。
    /// 每完成一個工作，onBatch 收到該批結果與進度（在背景執行緒、依序呼叫；邊找邊顯示，ADR-0031 第 2 點）。
    /// 正規表示式語法有誤時丟出 ArgumentException。
    /// </summary>
    Search.SearchOutcome Search(Search.SearchQuery query, SearchIndex? index, Search.SearchPath path, Action<Search.SearchBatch>? onBatch, CancellationToken ct);

    /// <summary>所有效果，依事件序號（世界模型的輸入，ADR-0005）。</summary>
    IReadOnlyList<Parsing.EventEffect> GetEffects();

    /// <summary>一筆事件的解析欄位。</summary>
    IReadOnlyList<Parsing.EventField> GetFields(long sequence);

    /// <summary>指定種類的欄位值與出現的事件數（值不分大小寫）。</summary>
    IReadOnlyList<(string Kind, string Value, long Count)> GetFieldValueCounts(IReadOnlyList<string> kinds);

    /// <summary>事件序號範圍內（含頭尾），指定種類的欄位值與出現的事件數。</summary>
    IReadOnlyList<(string Kind, string Value, long Count)> GetFieldValueCounts(IReadOnlyList<string> kinds, long fromSequence, long toSequence);

    /// <summary>有任一指定種類的欄位、值為任一指定值（不分大小寫）的事件序號，依序號排列。</summary>
    IReadOnlyList<long> FindSequences(IReadOnlyList<string> kinds, IReadOnlyList<string> values);

    void AddAudit(AuditEntry entry);
    IReadOnlyList<AuditEntry> GetAudit();

    long GetEventCount();
    IReadOnlyList<LogEvent> GetEvents(long fromSequence, int maxCount);

    /// <summary>以另一條唯讀連線讀取事件（ADR-0031）；呼叫端負責 Dispose。</summary>
    IEventReader OpenEventReader();

    /// <summary>所有事件的精簡資料（ADR-0031 第 1 點）。</summary>
    EventIndex LoadEventIndex();

    /// <summary>事件中出現的 Logger 與等級（不含空白），依字元排序。</summary>
    (IReadOnlyList<string> Loggers, IReadOnlyList<string> Levels) GetLoggersAndLevels();

    /// <summary>穩定識別碼對應的事件序號；沒有時為 null。</summary>
    long? FindSequence(StableEventId id);

    /// <summary>所有檔案版本（含不參與查詢的舊版本）。</summary>
    IReadOnlyList<StoredFile> GetFiles();
    IReadOnlyList<ImportRecord> GetImports();
}

/// <summary>依事件序號讀取事件的唯讀連線（執行緒安全）。</summary>
public interface IEventReader : IDisposable
{
    /// <summary>從指定事件序號起，依序號遞增讀取事件。</summary>
    IReadOnlyList<LogEvent> GetEvents(long fromSequence, int maxCount);
}
