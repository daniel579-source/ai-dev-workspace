using LogTrace.Engine.Events;
using LogTrace.Engine.Parsing;
using Microsoft.Data.Sqlite;

namespace LogTrace.Engine.Storage;

/// <summary>
/// 分批排序的暫存事件（ADR-0031 第 9 點）：匯入、時間校正、套用新版廠別設定、案件重建時，事件逐條紀錄寫進案件資料夾
/// staging\ 的暫存資料庫，不把整個案件的事件同時放進記憶體；寫完後由 SQLite 依排序鍵排序（超過記憶體上限的部分放在暫存檔）。
/// 案件資料庫在同一個交易中依排序結果寫入（<see cref="IEventStore.SaveImport"/>、<see cref="IEventStore.Rebuild"/>）。
/// Dispose 時刪除暫存資料庫。
/// </summary>
public sealed class StagedEvents : IDisposable
{
    /// <summary>暫存資料庫附加到案件資料庫連線時的名稱。</summary>
    internal const string Schema = "staged_import";

    readonly SqliteConnection _conn;
    SqliteTransaction? _tx;
    SqliteCommand? _insert;
    SqliteParameter[] _p = [];
    bool _sorted;

    internal StagedEvents(string folder)
    {
        Directory.CreateDirectory(folder);
        Path = System.IO.Path.Combine(folder, $"sort-{Guid.NewGuid():N}.db");
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false, // 完成後檔案要能刪除
        }.ToString());
        _conn.Open();
        // 暫存資料：不需要日誌；排序時多用一些快取以減少暫存檔的合併次數
        Exec("""
            PRAGMA page_size=8192;
            PRAGMA journal_mode=OFF;
            PRAGMA synchronous=OFF;
            PRAGMA cache_size=-65536;
            CREATE TABLE staged(
                file_no INTEGER NOT NULL, ts INTEGER NOT NULL, module_rank INTEGER NOT NULL, key_rank INTEGER NOT NULL,
                line_start INTEGER NOT NULL, line_end INTEGER NOT NULL, byte_offset INTEGER NOT NULL, byte_len INTEGER NOT NULL,
                raw_ts TEXT NOT NULL, level TEXT NOT NULL, logger TEXT NOT NULL, message TEXT NOT NULL, flags INTEGER NOT NULL);
            CREATE TABLE ord(seq INTEGER PRIMARY KEY, r INTEGER NOT NULL);
            CREATE TABLE same_ts(ts INTEGER PRIMARY KEY) WITHOUT ROWID;
            """);
        _tx = _conn.BeginTransaction();
        _insert = _conn.CreateCommand();
        _insert.CommandText = "INSERT INTO staged VALUES($f,$ts,$mr,$kr,$ls,$le,$bo,$bl,$raw,$lv,$lg,$msg,$fl)";
        _p = new[] { "$f", "$ts", "$mr", "$kr", "$ls", "$le", "$bo", "$bl", "$raw", "$lv", "$lg", "$msg", "$fl" }
            .Select(n => _insert.Parameters.Add(new SqliteParameter { ParameterName = n })).ToArray();
        _insert.Prepare();
    }

    /// <summary>暫存資料庫的路徑（案件資料夾 staging\ 之下）。</summary>
    public string Path { get; }

    /// <summary>事件數。</summary>
    public long Count { get; private set; }

    /// <summary>
    /// 加入一筆事件（依原本的順序：同一條紀錄的事件連續加入）。
    /// 排序鍵：校正後的時間、模組順位、檔案排序鍵（模組、Logger、日期資料夾、StreamKey）的順位、行號，最後是加入的順序。
    /// </summary>
    /// <param name="fileNo">檔案在案件檔案清單中的位置（寫入案件資料庫時對應到檔案）。</param>
    internal void Add(int fileNo, DateTime time, int moduleRank, int keyRank, ParsedEvent e, string logger, EventFlags flags)
    {
        if (_insert is null) throw new InvalidOperationException("暫存事件已經排序，不能再加入。");
        _p[0].Value = fileNo;
        _p[1].Value = time.Ticks;
        _p[2].Value = moduleRank;
        _p[3].Value = keyRank;
        _p[4].Value = e.LineStart;
        _p[5].Value = e.LineEnd;
        _p[6].Value = e.ByteOffset;
        _p[7].Value = e.ByteLength;
        _p[8].Value = e.RawTimestamp;
        _p[9].Value = e.Level;
        _p[10].Value = logger;
        _p[11].Value = e.Message;
        _p[12].Value = (int)flags;
        _insert.ExecuteNonQuery();
        Count++;
    }

    /// <summary>
    /// 排序並編事件序號（ord：序號 → 暫存列），找出「同時間戳記」的時間（有效時間相同的事件超過 1 筆；時間為沿用的不算），
    /// 之後關閉暫存資料庫的連線，讓案件資料庫附加它。
    /// </summary>
    internal void Sort(CancellationToken ct)
    {
        if (_sorted) return;
        ct.ThrowIfCancellationRequested();
        _insert?.Dispose();
        _insert = null;
        // 排序只放排序鍵與列號，不放訊息文字；INSERT…SELECT…ORDER BY 依序指定 seq（1 起）
        Exec($"""
            INSERT INTO ord(r) SELECT rowid FROM staged ORDER BY ts, module_rank, key_rank, line_start, rowid;
            INSERT INTO same_ts(ts) SELECT ts FROM staged WHERE (flags & {(int)EventFlags.TimeInvalid}) = 0 GROUP BY ts HAVING count(*) > 1;
            """);
        ct.ThrowIfCancellationRequested();
        _tx!.Commit();
        _tx.Dispose();
        _tx = null;
        _conn.Close();
        _sorted = true;
    }

    void Exec(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _insert?.Dispose();
        _tx?.Dispose();
        _conn.Dispose();
        foreach (var f in new[] { Path, Path + "-journal" })
            if (File.Exists(f)) File.Delete(f);
        // staging\ 也放壓縮檔解開的暫存；空了才刪
        var folder = System.IO.Path.GetDirectoryName(Path)!;
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }
}
