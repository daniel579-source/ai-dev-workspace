using System.Globalization;
using System.Text.Json;
using LogTrace.Engine.Events;
using LogTrace.Engine.Parsing;
using LogTrace.Engine.Plants;
using LogTrace.Engine.Search;
using Microsoft.Data.Sqlite;

namespace LogTrace.Engine.Storage;

/// <summary>SQLite 實作（ADR-0011：case.db 屬於不可重建的資料）。</summary>
public sealed class SqliteEventStore : IEventStore
{
    /// <summary>
    /// 案件資料庫的結構版本；與程式不符時拒絕開啟。版本不同的案件在開啟時以原始 LOG 重建（ADR-0030 第 6 點，<see cref="Cases.CaseUpgrade"/>）。
    /// </summary>
    public const int SchemaVersion = 3;

    /// <summary>重建時保留的資料表（使用者資料）；事件、解析欄位、效果、搜尋用文字由原始 LOG 重新產生。</summary>
    static readonly string[] PreservedTables = ["meta", "imports", "files", "audit"];

    readonly SqliteConnection _conn;
    readonly string _path;
    readonly bool _readOnly;

    public SqliteEventStore(string databasePath, bool readOnly = false)
    {
        _path = databasePath;
        _readOnly = readOnly;
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false, // 關閉案件後不留下連線，案件資料夾可以安全複製（ADR-0011 風險）
        }.ToString());
        _conn.Open();
        if (readOnly) return;
        // 分頁大小只對新的資料庫有效（要在 WAL 之前設定），既有案件維持原本的分頁（#51）：
        // 長的多行事件（SQL、JSON、stack trace）跨頁存放時，4 KB 分頁浪費空間
        Exec("""
            PRAGMA page_size=8192;
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS imports(
                import_id INTEGER PRIMARY KEY, time TEXT NOT NULL, source_path TEXT NOT NULL, source_kind TEXT NOT NULL,
                archive_sha256 TEXT, archive_copy TEXT);
            CREATE TABLE IF NOT EXISTS files(
                file_id INTEGER PRIMARY KEY,
                rel_path TEXT NOT NULL, version INTEGER NOT NULL, storage_path TEXT NOT NULL, active INTEGER NOT NULL,
                module TEXT NOT NULL, day_folder TEXT NOT NULL, logger TEXT NOT NULL, stream_key TEXT NOT NULL,
                size INTEGER NOT NULL, sha256 TEXT NOT NULL, encoding TEXT NOT NULL, event_count INTEGER NOT NULL, unparsable INTEGER NOT NULL,
                import_id INTEGER NOT NULL, source_path TEXT NOT NULL, imported_at TEXT NOT NULL,
                UNIQUE(rel_path, version));
            CREATE TABLE IF NOT EXISTS events(
                seq INTEGER PRIMARY KEY,
                file_id INTEGER NOT NULL REFERENCES files(file_id),
                line_start INTEGER NOT NULL, line_end INTEGER NOT NULL,
                byte_offset INTEGER NOT NULL, byte_len INTEGER NOT NULL,
                ts INTEGER NOT NULL, raw_ts TEXT NOT NULL,
                level TEXT NOT NULL, logger TEXT NOT NULL, message TEXT NOT NULL, flags INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS event_fields(
                seq INTEGER NOT NULL, kind TEXT NOT NULL, value TEXT NOT NULL COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS event_fields_kind_value ON event_fields(kind, value);
            CREATE INDEX IF NOT EXISTS event_fields_seq ON event_fields(seq);
            CREATE TABLE IF NOT EXISTS event_effects(
                seq INTEGER NOT NULL, effect TEXT NOT NULL, params TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS event_effects_seq ON event_effects(seq);
            CREATE TABLE IF NOT EXISTS event_search(seq INTEGER PRIMARY KEY, norm TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS audit(
                audit_id INTEGER PRIMARY KEY, time TEXT NOT NULL, user TEXT NOT NULL,
                action TEXT NOT NULL, target TEXT NOT NULL, detail TEXT NOT NULL);
            """);
    }

    public void SaveInfo(CaseInfo info)
    {
        using var tx = _conn.BeginTransaction();
        WriteInfo(info);
        tx.Commit();
    }

    void WriteInfo(CaseInfo info)
    {
        SetMeta("schema_version", SchemaVersion.ToString(CultureInfo.InvariantCulture));
        SetMeta("name", info.Name);
        SetMeta("plant", info.Plant.Name);
        SetMeta("plant_revision", info.Plant.Revision.ToString(CultureInfo.InvariantCulture));
        SetMeta("module_order", JsonSerializer.Serialize(info.Plant.ModuleOrder));
        SetMeta("known_loggers", JsonSerializer.Serialize(info.Plant.KnownLoggers));
        SetMeta("encodings", JsonSerializer.Serialize(info.Plant.Encodings));
        SetMeta("parse_rules", JsonSerializer.Serialize(info.Plant.ParseRules));
        SetMeta("presence_signal", info.Plant.PresenceSignal);
        SetMeta("mask_patterns", JsonSerializer.Serialize(info.Plant.MaskPatterns));
        SetMeta("time_zone", info.Plant.TimeZone);
        SetMeta("created_at", Iso(info.CreatedAt));
        // 時間偏移量（ADR-0003 第 5 點）：以 tick 保存，避免小數誤差
        SetMeta("time_correction", JsonSerializer.Serialize(new CorrectionJson(
            info.Correction.CaseOffset.Ticks, info.Correction.ModuleOffsets.ToDictionary(m => m.Key, m => m.Value.Ticks))));
    }

    public void SavePlantSnapshot(string json, string? sourcePath)
    {
        using var tx = _conn.BeginTransaction();
        SetMeta("plant_snapshot", json);
        SetMeta("plant_source", sourcePath ?? "");
        tx.Commit();
    }

    public (string? Json, string? SourcePath) LoadPlantSnapshot() =>
        (TryGetMeta("plant_snapshot"), TryGetMeta("plant_source") is { Length: > 0 } p ? p : null);

    public void Rebuild(IReadOnlyList<StoredFile> files, StagedEvents events, FieldExtractor extractor, CaseInfo info,
        string? snapshotJson, string? sourcePath, AuditEntry audit, CancellationToken ct = default)
    {
        WithStaged(events, ct, () =>
        {
            using var tx = _conn.BeginTransaction();
            WriteContent(files, events, extractor, ct);
            WriteInfo(info);
            if (snapshotJson is not null)
            {
                SetMeta("plant_snapshot", snapshotJson);
                SetMeta("plant_source", sourcePath ?? "");
            }
            InsertAudit(audit);
            tx.Commit();
        });
    }

    /// <summary>排序暫存事件，附加到這條連線執行 write（在 write 中開始與完成交易），之後卸離。</summary>
    void WithStaged(StagedEvents events, CancellationToken ct, Action write)
    {
        events.Sort(ct);
        using (var attach = _conn.CreateCommand())
        {
            attach.CommandText = $"ATTACH DATABASE $p AS {StagedEvents.Schema}";
            attach.Parameters.AddWithValue("$p", events.Path);
            attach.ExecuteNonQuery();
        }
        try
        {
            write();
        }
        finally
        {
            Exec($"DETACH DATABASE {StagedEvents.Schema}");
        }
    }

    /// <summary>案件資料庫記錄的結構版本；沒有記錄或讀不了時為 null。</summary>
    public static int? ReadSchemaVersion(string databasePath)
    {
        try
        {
            using var store = new SqliteEventStore(databasePath, readOnly: true);
            return int.TryParse(store.TryGetMeta("schema_version"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    /// <summary>
    /// 從結構版本不同的舊資料庫複製使用者資料（meta、imports、files、audit 中兩邊都有的欄位），結構版本改為目前的版本。
    /// 只用在新建立的資料庫（ADR-0030 第 6 點）。
    /// </summary>
    public void CopyPreservedFrom(string oldDatabasePath)
    {
        using (var attach = _conn.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $p AS old";
            attach.Parameters.AddWithValue("$p", oldDatabasePath);
            attach.ExecuteNonQuery();
        }
        try
        {
            using var tx = _conn.BeginTransaction();
            foreach (var table in PreservedTables)
            {
                var mine = Columns("main", table);
                var theirs = Columns("old", table).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var common = mine.Where(theirs.Contains).Select(c => $"\"{c}\"").ToList();
                if (common.Count == 0) continue;
                var list = string.Join(",", common);
                Exec($"DELETE FROM main.{table}; INSERT INTO main.{table}({list}) SELECT {list} FROM old.{table};");
            }
            SetMeta("schema_version", SchemaVersion.ToString(CultureInfo.InvariantCulture));
            tx.Commit();
        }
        finally
        {
            Exec("DETACH DATABASE old");
        }
        _days = null;
    }

    List<string> Columns(string schema, string table)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT name FROM pragma_table_info('{table}', '{schema}')";
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>把 WAL 的內容寫回資料庫檔案，之後只複製 case.db 就是完整的資料。</summary>
    public void Checkpoint() => Exec("PRAGMA wal_checkpoint(TRUNCATE);");

    /// <param name="requireCurrentSchema">false 時不檢查結構版本（案件清單列出需要重建的舊案件時使用）。</param>
    public CaseInfo LoadInfo(bool requireCurrentSchema = true)
    {
        if (requireCurrentSchema && TryGetMeta("schema_version") != SchemaVersion.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("案件資料庫的版本與程式不符，需要以原始 LOG 重建。");
        // plant_revision、encodings 為 #34 加入；之前建立的案件沒有，視為內建預設（修訂 0、自動判斷編碼）
        var plant = new PlantConfig
        {
            Name = GetMeta("plant"),
            Revision = int.TryParse(TryGetMeta("plant_revision"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : 0,
            ModuleOrder = JsonSerializer.Deserialize<string[]>(GetMeta("module_order")) ?? [],
            KnownLoggers = JsonSerializer.Deserialize<string[]>(GetMeta("known_loggers")) ?? [],
            Encodings = TryGetMeta("encodings") is { } enc ? JsonSerializer.Deserialize<EncodingRule[]>(enc) ?? [] : [],
            // parse_rules 為 #23 加入；之前建立的案件使用初始規則
            ParseRules = TryGetMeta("parse_rules") is { } pr ? JsonSerializer.Deserialize<ParseRule[]>(pr) ?? [] : PlantConfig.DefaultParseRules,
            PresenceSignal = TryGetMeta("presence_signal") ?? PlantConfig.Default.PresenceSignal,
            MaskPatterns = TryGetMeta("mask_patterns") is { } mp ? JsonSerializer.Deserialize<string[]>(mp) ?? [] : TextMasker.DefaultPatterns,
            // time_zone、time_correction 為 #19 加入；之前建立的案件為預設時區、沒有偏移量
            TimeZone = TryGetMeta("time_zone") ?? PlantConfig.Default.TimeZone,
        };
        var correction = TryGetMeta("time_correction") is { } tc && JsonSerializer.Deserialize<CorrectionJson>(tc) is { } c
            ? TimeCorrection.Create(TimeSpan.FromTicks(c.CaseTicks), c.ModuleTicks.Select(m => KeyValuePair.Create(m.Key, TimeSpan.FromTicks(m.Value))))
            : TimeCorrection.None;
        return new(GetMeta("name"), plant, ParseIso(GetMeta("created_at"))) { Correction = correction };
    }

    public long NextImportId()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT coalesce(max(import_id), 0) + 1 FROM imports";
        return (long)cmd.ExecuteScalar()!;
    }

    public void SaveImport(ImportRecord import, IReadOnlyList<StoredFile> files, StagedEvents events, FieldExtractor extractor,
        IReadOnlyList<AuditEntry> audit, CancellationToken ct = default) =>
        WithStaged(events, ct, () => SaveImportCore(import, files, events, extractor, audit, ct));

    void SaveImportCore(ImportRecord import, IReadOnlyList<StoredFile> files, StagedEvents events, FieldExtractor extractor,
        IReadOnlyList<AuditEntry> audit, CancellationToken ct)
    {
        using var tx = _conn.BeginTransaction();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO imports VALUES($id,$t,$p,$k,$h,$c)";
            cmd.Parameters.AddWithValue("$id", import.Id);
            cmd.Parameters.AddWithValue("$t", Iso(import.Time));
            cmd.Parameters.AddWithValue("$p", import.SourcePath);
            cmd.Parameters.AddWithValue("$k", import.SourceKind);
            cmd.Parameters.AddWithValue("$h", (object?)import.ArchiveSha256 ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$c", (object?)import.ArchiveCopy ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        WriteContent(files, events, extractor, ct);
        foreach (var a in audit) InsertAudit(a);
        tx.Commit();
    }

    /// <summary>
    /// 以新的內容取代案件中所有的檔案版本、事件、解析欄位、效果與搜尋用文字（在呼叫端的交易中；暫存事件已附加）。
    /// 事件依暫存的排序結果寫入；解析欄位、效果與搜尋用文字依事件序號分頁讀出後產生，不把整個案件放進記憶體（ADR-0031 第 9 點）。
    /// </summary>
    void WriteContent(IReadOnlyList<StoredFile> files, StagedEvents events, FieldExtractor extractor, CancellationToken ct)
    {
        Exec("DELETE FROM events; DELETE FROM files; DELETE FROM event_fields; DELETE FROM event_effects; DELETE FROM event_search;");
        Exec("CREATE TEMP TABLE IF NOT EXISTS staged_file_map(file_no INTEGER PRIMARY KEY, file_id INTEGER NOT NULL); DELETE FROM temp.staged_file_map;");

        using (var map = _conn.CreateCommand())
        using (var cmd = _conn.CreateCommand())
        {
            map.CommandText = "INSERT INTO temp.staged_file_map VALUES($n,$id)";
            var mapNo = map.Parameters.Add(new SqliteParameter { ParameterName = "$n" });
            var mapId = map.Parameters.Add(new SqliteParameter { ParameterName = "$id" });
            cmd.CommandText = """
                INSERT INTO files(rel_path, version, storage_path, active, module, day_folder, logger, stream_key,
                                  size, sha256, encoding, event_count, unparsable, import_id, source_path, imported_at)
                VALUES($rp,$v,$sp,$a,$m,$d,$l,$sk,$s,$h,$e,$n,$u,$i,$src,$at) RETURNING file_id
                """;
            for (int i = 0; i < files.Count; i++)
            {
                var f = files[i];
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$rp", f.RelativePath);
                cmd.Parameters.AddWithValue("$v", f.Version);
                cmd.Parameters.AddWithValue("$sp", f.StoragePath);
                cmd.Parameters.AddWithValue("$a", f.Active);
                cmd.Parameters.AddWithValue("$m", f.Module);
                cmd.Parameters.AddWithValue("$d", f.DayFolder);
                cmd.Parameters.AddWithValue("$l", f.Logger);
                cmd.Parameters.AddWithValue("$sk", f.StreamKey);
                cmd.Parameters.AddWithValue("$s", f.Size);
                cmd.Parameters.AddWithValue("$h", f.Sha256);
                cmd.Parameters.AddWithValue("$e", f.Encoding);
                cmd.Parameters.AddWithValue("$n", f.EventCount);
                cmd.Parameters.AddWithValue("$u", f.Unparsable);
                cmd.Parameters.AddWithValue("$i", f.ImportId);
                cmd.Parameters.AddWithValue("$src", f.SourcePath);
                cmd.Parameters.AddWithValue("$at", Iso(f.ImportedAt));
                var id = (long)cmd.ExecuteScalar()!;
                (mapNo.Value, mapId.Value) = (i, id);
                map.ExecuteNonQuery();
            }
        }
        ct.ThrowIfCancellationRequested();

        // 依排序結果寫入（ord 依序號掃描，事件依序號順序加入）；「同時間戳記」在這裡加上
        const string s = StagedEvents.Schema;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandTimeout = 0;
            cmd.CommandText = $"""
                INSERT INTO events(seq, file_id, line_start, line_end, byte_offset, byte_len, ts, raw_ts, level, logger, message, flags)
                SELECT o.seq, m.file_id, x.line_start, x.line_end, x.byte_offset, x.byte_len, x.ts, x.raw_ts, x.level, x.logger, x.message,
                       x.flags | CASE WHEN (x.flags & {(int)EventFlags.TimeInvalid}) = 0 AND x.ts IN (SELECT ts FROM {s}.same_ts)
                                      THEN {(int)EventFlags.SameTimestamp} ELSE 0 END
                FROM {s}.ord o
                JOIN {s}.staged x ON x.rowid = o.r
                JOIN temp.staged_file_map m ON m.file_no = x.file_no
                ORDER BY o.seq
                """;
            cmd.ExecuteNonQuery();
        }
        Exec("DELETE FROM temp.staged_file_map;");

        // 解析欄位、效果與搜尋用文字：依事件序號分頁
        WriteFields(extractor, withSearchText: true, ct);

        // 全文索引依日分片：記錄每個日期資料夾的事件序號範圍；內容版本改變，舊的分片不再使用
        var days = new List<SearchDay>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT f.day_folder, min(e.seq), max(e.seq) FROM events e JOIN files f ON f.file_id = e.file_id
                GROUP BY f.day_folder
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var day = r.GetString(0);
                days.Add(new SearchDay(day, r.GetInt64(1), r.GetInt64(2), files.Where(f => f.Active && f.DayFolder == day).Sum(f => f.Size)));
            }
        }
        days = days.OrderBy(d => d.Day, StringComparer.Ordinal).ToList();
        SetMeta("search_days", JsonSerializer.Serialize(days));
        var version = Guid.NewGuid().ToString("N");
        SetMeta("content_version", version);
        // 搜尋用文字已與事件一起寫入：記錄對應的內容版本，開啟後第一次搜尋不必再掃過所有事件檢查（#238）
        SetMeta(SearchTextVersionKey, version);
        _days = days;
        _searchTextComplete = true;
    }

    /// <summary>正規化的搜尋用文字（ADR-0011 第 2 點：匯入時產生）。</summary>
    void InsertSearchText(IEnumerable<(long Sequence, string Message)> rows)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO event_search VALUES($s,$n)";
        var s = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$s" });
        var n = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$n" });
        cmd.Prepare();
        foreach (var (seq, message) in rows)
        {
            (s.Value, n.Value) = (seq, TextNormalizer.Normalize(message));
            cmd.ExecuteNonQuery();
        }
    }

    bool _searchTextComplete;

    /// <summary>搜尋用文字完整時對應的內容版本（meta）。</summary>
    const string SearchTextVersionKey = "search_text_version";

    public int EnsureSearchText()
    {
        // 唯讀連線不寫入資料表或 meta（供 MCP Server 等唯讀查詢端安全並發存取）
        if (_readOnly) return 0;
        // 寫入事件時一定同時寫入搜尋用文字，並記錄對應的內容版本：記錄與目前內容版本相同就不必檢查（#238）。
        // 沒有記錄的案件（之前的版本建立）檢查一次：要掃過所有事件（七天份冷快取十幾秒），之後補上記錄
        if (_searchTextComplete) return 0;
        _searchTextComplete = true;
        var version = GetContentVersion();
        if (TryGetMeta(SearchTextVersionKey) == version) return 0;
        using var count = _conn.CreateCommand();
        count.CommandText = "SELECT count(*) FROM events e WHERE NOT EXISTS (SELECT 1 FROM event_search s WHERE s.seq = e.seq)";
        if ((long)count.ExecuteScalar()! == 0)
        {
            SetMeta(SearchTextVersionKey, version);
            return 0;
        }
        var missing = new List<(long, string)>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT seq, message FROM events e WHERE NOT EXISTS (SELECT 1 FROM event_search s WHERE s.seq = e.seq)";
            using var r = cmd.ExecuteReader();
            while (r.Read()) missing.Add((r.GetInt64(0), r.GetString(1)));
        }
        using var tx = _conn.BeginTransaction();
        InsertSearchText(missing);
        SetMeta(SearchTextVersionKey, version);
        tx.Commit();
        return missing.Count;
    }

    /// <summary>
    /// 案件內容的版本：每次寫入事件（匯入、套用新版設定、修改偏移量）都會改變。全文索引的分片記錄建立時的版本。
    /// </summary>
    public string GetContentVersion()
    {
        if (TryGetMeta("content_version") is { } v) return v;
        if (_readOnly) return "";
        v = Guid.NewGuid().ToString("N"); // 之前建立的案件
        SetMeta("content_version", v);
        return v;
    }

    List<SearchDay>? _days;

    /// <summary>每個日期資料夾的事件序號範圍與原始 LOG 大小（寫入事件時記錄；之前建立的案件第一次使用時補上）。</summary>
    public IReadOnlyList<SearchDay> GetDays()
    {
        if (_days is not null) return _days;
        if (TryGetMeta("search_days") is { } json) return _days = JsonSerializer.Deserialize<List<SearchDay>>(json) ?? [];
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.day_folder, min(e.seq), max(e.seq), (SELECT sum(size) FROM files g WHERE g.active AND g.day_folder = f.day_folder)
            FROM events e JOIN files f ON f.file_id = e.file_id GROUP BY f.day_folder ORDER BY f.day_folder
            """;
        var list = new List<SearchDay>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) list.Add(new(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? 0 : r.GetInt64(3)));
        if (!_readOnly) SetMeta("search_days", JsonSerializer.Serialize(list));
        return _days = list;
    }

    /// <summary>以索引搜尋一天時，候選事件數的上限；估計超過時，這一天改用掃描（ADR-0011 第 6 點：常見詞用索引反而慢）。</summary>
    public const long IndexCandidateLimit = 50_000;

    /// <summary>掃描時每一片的事件數下限（一天也再分片，平行掃描）。</summary>
    const long MinScanChunk = 20_000;

    /// <summary>
    /// 掃描時每一片的事件數上限：每完成一片就送出一批結果，片太大時第一批要等很久
    /// （七天份原本一片約 21 萬筆，第一批 2.3 秒；ADR-0031 第 2、7 點，#238 使用者決定）。
    /// </summary>
    const long MaxScanChunk = 50_000;

    public SearchOutcome Search(SearchQuery query, SearchIndex? index, SearchPath path, Action<SearchBatch>? onBatch, CancellationToken ct)
    {
        if (query.Validate() is { } error) throw new ArgumentException(error, nameof(query));

        // 1. 有精確的篩選條件（解析欄位）：先用參照表縮小範圍，再比對其他條件
        if (query.FieldKinds.Count > 0 && query.FieldValues.Count > 0)
        {
            var found = Verify(query, FindSequences(query.FieldKinds, query.FieldValues), null, ct);
            found.Sort();
            onBatch?.Invoke(new SearchBatch(found, 1, 1, 1));
            return new(found, 0, 0, true);
        }

        // 2. 依日決定：已建好索引、而且有罕見的 3 字以上關鍵字的日期用索引；其餘依事件序號分片掃描
        var days = GetDays();
        var version = GetContentVersion();
        var (allTerms, anyTerms) = path == SearchPath.Auto && index is not null && !query.Regex ? IndexTerms(query) : ([], []);
        long total = days.Sum(d => d.LastSequence - d.FirstSequence + 1);
        long chunk = Math.Clamp(total / (Environment.ProcessorCount * 2) + 1, MinScanChunk, MaxScanChunk);
        // 工作依時間先後排列（日期依序、每天內依事件序號），執行時依序領取：較早的結果先出現（ADR-0031 第 2 點，使用者決定）
        var units = new List<(int Day, Func<CancellationToken, List<long>> Run)>();
        int indexed = 0, scanned = 0;
        for (int d = 0; d < days.Count; d++)
        {
            var day = days[d];
            var terms = allTerms.Count + anyTerms.Count > 0 && index!.IsBuilt(day.Day, version) ? ChooseTerms(index, day.Day, allTerms, anyTerms) : null;
            if (terms is not null)
            {
                indexed++;
                units.Add((d, token => Verify(query, index!.Candidates(day.Day, terms, token), day.Day, token)));
                continue;
            }
            scanned++;
            for (long lo = day.FirstSequence; lo <= day.LastSequence; lo += chunk)
            {
                long a = lo, b = Math.Min(day.LastSequence, lo + chunk - 1);
                units.Add((d, token =>
                {
                    using var conn = OpenReadOnly();
                    return SearchRange(conn, query, a, b, day.Day, token);
                }));
            }
        }

        // 每完成一個工作就送出一批（邊找邊顯示）；「已找完的天數」是該天所有工作都完成的天數
        var results = new List<long>[units.Count];
        var remaining = new int[days.Count];
        foreach (var u in units) remaining[u.Day]++;
        int daysDone = remaining.Count(r => r == 0), done = 0, next = -1;
        var report = new Lock();
        try
        {
            // 每條工作執行緒都是專用的（LongRunning）：掃描會長時間佔住執行緒，交給執行緒集區時，
            // 實際程式的第一次搜尋可能只分到少數執行緒，平行掃描變成幾乎單執行緒（七天份 27～39 秒，#238）
            int workers = Math.Min(Environment.ProcessorCount, Math.Max(1, units.Count));
            Task.WaitAll(Enumerable.Range(0, workers).Select(_ => Task.Factory.StartNew(() =>
            {
                int i;
                while ((i = Interlocked.Increment(ref next)) < units.Count)
                {
                    ct.ThrowIfCancellationRequested();
                    var found = units[i].Run(ct);
                    found.Sort();
                    results[i] = found;
                    lock (report)
                    {
                        done++;
                        if (--remaining[units[i].Day] == 0) daysDone++;
                        onBatch?.Invoke(new SearchBatch(found, daysDone, days.Count, (double)done / units.Count));
                    }
                }
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray()); // 取消時也等工作執行緒停下，之後不再送出結果
        }
        catch (AggregateException) when (ct.IsCancellationRequested)
        {
            // 取消後仍在比對中的那一筆可能先逾時；以取消為準
            throw new OperationCanceledException(ct);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            throw new OperationCanceledException(ct);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Any(e => e is System.Text.RegularExpressions.RegexMatchTimeoutException))
        {
            throw new ArgumentException(
                $"正規表示式太複雜：比對一筆事件超過 {SearchQuery.RegexTimeout.TotalSeconds:N0} 秒。請改寫得更精確，或改用一般關鍵字。", nameof(query));
        }
        var all = results.SelectMany(x => x).ToList();
        all.Sort();
        if (units.Count == 0) onBatch?.Invoke(new SearchBatch(all, days.Count, days.Count, 1));
        return new(all, indexed, scanned, false);
    }

    /// <summary>可以用索引的關鍵字（正規化後 3 字以上）：「全部包含」中的每一個；「任一包含」全部都可以用時才用。</summary>
    static (List<string> All, List<string> Any) IndexTerms(SearchQuery q)
    {
        var all = q.AllTerms.Select(t => TextNormalizer.Normalize(t)).Where(t => SearchIndex.Trigrams(t) is not null).ToList();
        var anyNorm = q.AnyTerms.Select(t => TextNormalizer.Normalize(t)).ToList();
        var any = anyNorm.Count > 0 && anyNorm.All(t => SearchIndex.Trigrams(t) is not null) ? anyNorm : [];
        return (all, any);
    }

    /// <summary>
    /// 這一天用哪些關鍵字從索引取候選（彼此為「任一」關係）：「全部包含」中估計最少的一個；
    /// 或「任一包含」的全部（估計合計）。估計超過上限時傳回 null（改用掃描）。
    /// </summary>
    static IReadOnlyList<string>? ChooseTerms(SearchIndex index, string day, List<string> all, List<string> any)
    {
        (long Estimate, IReadOnlyList<string> Terms)? best = null;
        foreach (var t in all)
            if (index.Estimate(day, t) is { } e && (best is null || e < best.Value.Estimate)) best = (e, [t]);
        if (any.Count > 0)
        {
            long sum = any.Sum(t => index.Estimate(day, t) ?? long.MaxValue / any.Count);
            if (best is null || sum < best.Value.Estimate) best = (sum, any);
        }
        return best is { } b && b.Estimate <= IndexCandidateLimit ? b.Terms : null;
    }

    SqliteConnection OpenReadOnly()
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        conn.Open();
        return conn;
    }

    /// <summary>以所有條件確認候選事件（索引或參照表找出的），傳回符合的事件序號。</summary>
    List<long> Verify(SearchQuery q, IReadOnlyList<long> candidates, string? day, CancellationToken ct)
    {
        var list = new List<long>();
        if (candidates.Count == 0) return list;
        using var conn = OpenReadOnly();
        const int batch = 500;
        for (int i = 0; i < candidates.Count; i += batch)
        {
            ct.ThrowIfCancellationRequested();
            list.AddRange(Query(conn, q, candidates.Skip(i).Take(batch).ToList(), null, null, day, ct));
        }
        return list;
    }

    static List<long> SearchRange(SqliteConnection conn, SearchQuery q, long firstSeq, long lastSeq, string? day, CancellationToken ct) =>
        Query(conn, q, null, firstSeq, lastSeq, day, ct);

    /// <summary>
    /// 在事件序號範圍內、或指定的事件序號中，找出符合所有條件的事件。
    /// 先以不分大小寫的搜尋用文字篩選；區分大小寫、「不包含」（區分大小寫時）與正規表示式在讀出原文後再判斷。
    /// </summary>
    static List<long> Query(SqliteConnection conn, SearchQuery q, IReadOnlyList<long>? seqs, long? firstSeq, long? lastSeq,
        string? day, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        var where = new List<string>();
        int n = 0;
        string P(object value)
        {
            var name = "$p" + n++;
            cmd.Parameters.AddWithValue(name, value);
            return name;
        }
        string In(IEnumerable<object> values) => string.Join(",", values.Select(P));
        string Has(string term) => $"instr(s.norm, {P(TextNormalizer.Normalize(term))}) > 0";

        if (seqs is not null) where.Add($"s.seq IN ({In(seqs.Cast<object>())})");
        if (firstSeq is { } first) where.Add($"s.seq >= {P(first)}");
        if (lastSeq is { } last) where.Add($"s.seq <= {P(last)}");
        if (day is not null) where.Add($"f.day_folder = {P(day)}");
        if (q.From is { } from) where.Add($"e.ts >= {P(from.Ticks)}");
        if (q.To is { } to) where.Add($"e.ts < {P(to.Ticks)}");
        if (!q.Regex)
        {
            foreach (var t in q.AllTerms) where.Add(Has(t));
            if (q.AnyTerms.Count > 0) where.Add("(" + string.Join(" OR ", q.AnyTerms.Select(Has)) + ")");
            if (!q.CaseSensitive && q.NoneTerms.Count > 0) where.Add("NOT (" + string.Join(" OR ", q.NoneTerms.Select(Has)) + ")");
        }
        if (q.Modules.Count > 0) where.Add($"f.module IN ({In(q.Modules)})");
        if (q.Loggers.Count > 0) where.Add($"e.logger IN ({In(q.Loggers)})");
        if (q.Levels.Count > 0) where.Add($"e.level IN ({In(q.Levels)})");
        if (q.Flags != EventFlags.None) where.Add($"(e.flags & {P((int)q.Flags)}) != 0");
        if (q.FieldKinds.Count > 0 && q.FieldValues.Count > 0)
            where.Add($"e.seq IN (SELECT seq FROM event_fields WHERE kind IN ({In([.. Parsing.FieldKinds.WithLegacy(q.FieldKinds)])}) AND value IN ({In(q.FieldValues)}))");
        if (where.Count == 0) where.Add("1");

        bool checkText = q.Regex || q.CaseSensitive;
        cmd.CommandText = $"""
            SELECT e.seq, {(checkText ? "e.message" : "NULL")} FROM event_search s CROSS JOIN events e ON e.seq = s.seq JOIN files f ON f.file_id = e.file_id
            WHERE {string.Join(" AND ", where)} ORDER BY s.seq
            """;
        var list = new List<long>();
        using var r = cmd.ExecuteReader();
        int k = 0;
        while (r.Read())
        {
            if ((++k & 255) == 0) ct.ThrowIfCancellationRequested();
            if (checkText && !q.MatchesText(r.GetString(1))) continue;
            list.Add(r.GetInt64(0));
        }
        return list;
    }

    public long ReplaceFields(FieldExtractor extractor, CaseInfo info, Func<long, AuditEntry> audit, CancellationToken ct = default)
    {
        using var tx = _conn.BeginTransaction();
        Exec("DELETE FROM event_fields; DELETE FROM event_effects;");
        var count = WriteFields(extractor, withSearchText: false, ct);
        SetMeta("parse_rules", JsonSerializer.Serialize(info.Plant.ParseRules));
        InsertAudit(audit(count));
        tx.Commit();
        return count;
    }

    /// <summary>每頁讀出的事件數（解析欄位、效果與搜尋用文字分頁產生，ADR-0031 第 9 點）。</summary>
    const int WritePageSize = 10_000;

    /// <summary>依事件序號分頁讀出案件的事件，寫入解析欄位與效果（及搜尋用文字）；傳回欄位值的數目。在呼叫端的交易中。</summary>
    long WriteFields(FieldExtractor extractor, bool withSearchText, CancellationToken ct)
    {
        long next = 1, count = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = ReadEvents(_conn, next, WritePageSize);
            if (page.Count == 0) break;
            var (fields, effects) = extractor.ExtractAllWithEffects(page);
            InsertFields(fields);
            InsertEffects(effects);
            if (withSearchText) InsertSearchText(page.Select(e => (e.Sequence, e.Message)));
            count += fields.Count;
            next = page[^1].Sequence + 1;
        }
        return count;
    }

    void InsertFields(IReadOnlyList<EventField> fields)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO event_fields VALUES($s,$k,$v)";
        var s = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$s" });
        var k = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$k" });
        var v = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$v" });
        cmd.Prepare();
        foreach (var f in fields)
        {
            (s.Value, k.Value, v.Value) = (f.Sequence, f.Kind, f.Value);
            cmd.ExecuteNonQuery();
        }
    }

    void InsertEffects(IReadOnlyList<EventEffect> effects)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO event_effects VALUES($s,$e,$p)";
        var s = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$s" });
        var e = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$e" });
        var p = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$p" });
        cmd.Prepare();
        foreach (var x in effects)
        {
            (s.Value, e.Value, p.Value) = (x.Sequence, x.Effect, JsonSerializer.Serialize(x.Params));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<EventEffect> GetEffects()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT seq, effect, params FROM event_effects ORDER BY seq, rowid";
        using var r = cmd.ExecuteReader();
        var list = new List<EventEffect>();
        // 共用相同的字串與相同內容的參數（ADR-0031 第 3 點，#236）：效果多半重複（同一條線的同一種信號），
        // 每筆各自一份時七天份約 538 MB。參數唯讀，可以共用；對照表讀完即丟棄
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        var paramsByJson = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>(StringComparer.Ordinal);
        string Share(string s) => strings.TryGetValue(s, out var shared) ? shared : strings[s] = s;
        while (r.Read())
        {
            var json = r.GetString(2);
            if (!paramsByJson.TryGetValue(json, out var parameters))
            {
                var p = JsonSerializer.Deserialize<Dictionary<string, string[]>>(json) ?? [];
                // 舊案件的參數可能是舊的欄位種類名稱（ADR-0026）：讀取時對應到新名稱
                parameters = p.GroupBy(kv => Parsing.FieldKinds.Canonical(kv.Key), StringComparer.Ordinal)
                    .ToDictionary(g => Share(g.Key), g => (IReadOnlyList<string>)[.. g.SelectMany(kv => kv.Value).Distinct().Select(Share)], StringComparer.Ordinal);
                paramsByJson[json] = parameters;
            }
            list.Add(new EventEffect(r.GetInt64(0), Share(r.GetString(1)), parameters));
        }
        list.Capacity = list.Count;
        return list;
    }

    public IReadOnlyList<EventField> GetFields(long sequence)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT seq, kind, value FROM event_fields WHERE seq = $s ORDER BY rowid";
        cmd.Parameters.AddWithValue("$s", sequence);
        using var r = cmd.ExecuteReader();
        var list = new List<EventField>();
        while (r.Read()) list.Add(new EventField(r.GetInt64(0), Parsing.FieldKinds.Canonical(r.GetString(1)), r.GetString(2)));
        return list;
    }

    public IReadOnlyList<(string Kind, string Value, long Count)> GetFieldValueCounts(IReadOnlyList<string> kinds)
    {
        kinds = [.. Parsing.FieldKinds.WithLegacy(kinds)]; // 舊案件的欄位種類名稱（ADR-0026）
        using var cmd = _conn.CreateCommand();
        var names = kinds.Select((k, i) => "$k" + i).ToList();
        cmd.CommandText = $"""
            SELECT kind, value, count(DISTINCT seq) FROM event_fields WHERE kind IN ({string.Join(",", names)})
            GROUP BY kind, value COLLATE NOCASE ORDER BY kind, count(DISTINCT seq) DESC, value
            """;
        for (int i = 0; i < kinds.Count; i++) cmd.Parameters.AddWithValue(names[i], kinds[i]);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, long)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
        return MergeLegacyKinds(list);
    }

    public IReadOnlyList<(string Kind, string Value, long Count)> GetFieldValueCounts(IReadOnlyList<string> kinds, long fromSequence, long toSequence)
    {
        kinds = [.. Parsing.FieldKinds.WithLegacy(kinds)]; // 舊案件的欄位種類名稱（ADR-0026）
        using var cmd = _conn.CreateCommand();
        var names = kinds.Select((k, i) => "$k" + i).ToList();
        cmd.CommandText = $"""
            SELECT kind, value, count(DISTINCT seq) FROM event_fields INDEXED BY event_fields_seq
            WHERE seq BETWEEN $from AND $to AND kind IN ({string.Join(",", names)})
            GROUP BY kind, value COLLATE NOCASE ORDER BY count(DISTINCT seq) DESC, value
            """;
        cmd.Parameters.AddWithValue("$from", fromSequence);
        cmd.Parameters.AddWithValue("$to", toSequence);
        for (int i = 0; i < kinds.Count; i++) cmd.Parameters.AddWithValue(names[i], kinds[i]);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, long)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
        return MergeLegacyKinds(list);
    }

    /// <summary>舊的欄位種類名稱對應到新名稱，同一個（種類、值）合併筆數；保持原本的排列順序。</summary>
    static List<(string Kind, string Value, long Count)> MergeLegacyKinds(List<(string Kind, string Value, long Count)> rows)
    {
        if (!rows.Any(x => Parsing.FieldKinds.Legacy.ContainsKey(x.Kind))) return rows;
        var merged = new List<(string Kind, string Value, long Count)>();
        var at = new Dictionary<(string, string), int>();
        foreach (var (kind, value, count) in rows)
        {
            var key = (Parsing.FieldKinds.Canonical(kind), value.ToUpperInvariant());
            if (at.TryGetValue(key, out var i)) merged[i] = (merged[i].Kind, merged[i].Value, merged[i].Count + count);
            else
            {
                at[key] = merged.Count;
                merged.Add((key.Item1, value, count));
            }
        }
        return merged;
    }

    public IReadOnlyList<long> FindSequences(IReadOnlyList<string> kinds, IReadOnlyList<string> values)
    {
        if (kinds.Count == 0 || values.Count == 0) return [];
        kinds = [.. Parsing.FieldKinds.WithLegacy(kinds)]; // 舊案件的欄位種類名稱（ADR-0026）
        using var cmd = _conn.CreateCommand();
        var kn = kinds.Select((_, i) => "$k" + i).ToList();
        var vn = values.Select((_, i) => "$v" + i).ToList();
        cmd.CommandText = $"""
            SELECT DISTINCT seq FROM event_fields
            WHERE kind IN ({string.Join(",", kn)}) AND value IN ({string.Join(",", vn)}) ORDER BY seq
            """;
        for (int i = 0; i < kinds.Count; i++) cmd.Parameters.AddWithValue(kn[i], kinds[i]);
        for (int i = 0; i < values.Count; i++) cmd.Parameters.AddWithValue(vn[i], values[i]);
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    public void AddAudit(AuditEntry entry) => InsertAudit(entry);

    void InsertAudit(AuditEntry a)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO audit(time, user, action, target, detail) VALUES($t,$u,$a,$o,$d)";
        cmd.Parameters.AddWithValue("$t", Iso(a.Time));
        cmd.Parameters.AddWithValue("$u", a.User);
        cmd.Parameters.AddWithValue("$a", a.Action);
        cmd.Parameters.AddWithValue("$o", a.Target);
        cmd.Parameters.AddWithValue("$d", a.Detail);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<AuditEntry> GetAudit()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT time, user, action, target, detail FROM audit ORDER BY audit_id";
        using var r = cmd.ExecuteReader();
        var list = new List<AuditEntry>();
        while (r.Read()) list.Add(new AuditEntry(ParseIso(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        return list;
    }

    public long GetEventCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM events";
        return (long)cmd.ExecuteScalar()!;
    }

    public IReadOnlyList<LogEvent> GetEvents(long fromSequence, int maxCount) => ReadEvents(_conn, fromSequence, maxCount);

    /// <summary>以另一條唯讀連線讀取事件（ADR-0031：畫面分頁讀取與背景工作可以同時進行）。</summary>
    public IEventReader OpenEventReader() => new Reader(OpenReadOnly());

    sealed class Reader(SqliteConnection conn) : IEventReader
    {
        readonly object _lock = new();

        public IReadOnlyList<LogEvent> GetEvents(long fromSequence, int maxCount)
        {
            lock (_lock) return ReadEvents(conn, fromSequence, maxCount);
        }

        public void Dispose()
        {
            lock (_lock) conn.Dispose();
        }
    }

    public EventIndex LoadEventIndex()
    {
        var fileIndex = new Dictionary<long, int>();
        var modules = new List<string>();
        var paths = new List<string>();
        using (var files = _conn.CreateCommand())
        {
            files.CommandText = "SELECT file_id, module, rel_path FROM files ORDER BY file_id";
            using var r = files.ExecuteReader();
            while (r.Read())
            {
                fileIndex[r.GetInt64(0)] = modules.Count;
                modules.Add(r.GetString(1));
                paths.Add(r.GetString(2));
            }
        }
        int n = checked((int)GetEventCount());
        var seq = new long[n];
        var ticks = new long[n];
        var file = new int[n];
        var flags = new int[n];
        int i = 0;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT seq, ts, file_id, flags FROM events ORDER BY seq";
            using var r = cmd.ExecuteReader();
            while (r.Read() && i < n)
            {
                seq[i] = r.GetInt64(0);
                ticks[i] = r.GetInt64(1);
                file[i] = fileIndex[r.GetInt64(2)];
                flags[i] = r.GetInt32(3);
                i++;
            }
        }
        return new EventIndex(seq, ticks, file, flags, [.. modules], [.. paths], i);
    }

    public (IReadOnlyList<string> Loggers, IReadOnlyList<string> Levels) GetLoggersAndLevels()
    {
        List<string> Distinct(string column)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"SELECT DISTINCT {column} FROM events WHERE {column} <> ''";
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read()) list.Add(r.GetString(0));
            list.Sort(StringComparer.Ordinal);
            return list;
        }
        return (Distinct("logger"), Distinct("level"));
    }

    public long? FindSequence(StableEventId id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.seq FROM events e JOIN files f ON f.file_id = e.file_id
            WHERE f.module = $m AND f.day_folder = $d AND f.rel_path = $p AND e.line_start = $l
            ORDER BY e.seq LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$m", id.Module);
        cmd.Parameters.AddWithValue("$d", id.DayFolder);
        cmd.Parameters.AddWithValue("$p", id.RelativePath);
        cmd.Parameters.AddWithValue("$l", id.LineStart);
        return cmd.ExecuteScalar() is long seq ? seq : null;
    }

    static List<LogEvent> ReadEvents(SqliteConnection conn, long fromSequence, int maxCount)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.seq, f.module, f.day_folder, f.rel_path, e.line_start, e.line_end, e.byte_offset, e.byte_len,
                   e.ts, e.raw_ts, e.level, e.logger, e.message, e.flags
            FROM events e JOIN files f ON f.file_id = e.file_id
            WHERE e.seq >= $from ORDER BY e.seq LIMIT $n
            """;
        cmd.Parameters.AddWithValue("$from", fromSequence);
        cmd.Parameters.AddWithValue("$n", maxCount);
        using var r = cmd.ExecuteReader();
        var list = new List<LogEvent>();
        while (r.Read())
        {
            string module = r.GetString(1), day = r.GetString(2), path = r.GetString(3);
            int lineStart = r.GetInt32(4);
            list.Add(new LogEvent(
                r.GetInt64(0),
                new StableEventId(module, day, path, lineStart),
                new DateTime(r.GetInt64(8)),
                r.GetString(9),
                r.GetString(10),
                module,
                r.GetString(11),
                r.GetString(12),
                new EventSource(path, lineStart, r.GetInt32(5), r.GetInt64(6), r.GetInt32(7)),
                (EventFlags)r.GetInt32(13)));
        }
        return list;
    }

    public IReadOnlyList<StoredFile> GetFiles()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT rel_path, version, storage_path, active, module, day_folder, logger, stream_key,
                   size, sha256, encoding, event_count, unparsable, import_id, source_path, imported_at
            FROM files ORDER BY rel_path, version
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<StoredFile>();
        while (r.Read())
            list.Add(new StoredFile(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetBoolean(3),
                r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7),
                r.GetInt64(8), r.GetString(9), r.GetString(10), r.GetInt32(11), r.GetBoolean(12),
                r.GetInt64(13), r.GetString(14), ParseIso(r.GetString(15))));
        return list;
    }

    public IReadOnlyList<ImportRecord> GetImports()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT import_id, time, source_path, source_kind, archive_sha256, archive_copy FROM imports ORDER BY import_id";
        using var r = cmd.ExecuteReader();
        var list = new List<ImportRecord>();
        while (r.Read())
            list.Add(new ImportRecord(r.GetInt64(0), ParseIso(r.GetString(1)), r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        return list;
    }

    public void Dispose() => _conn.Dispose();

    static string Iso(DateTimeOffset t) => t.ToString("o", CultureInfo.InvariantCulture);
    static DateTimeOffset ParseIso(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);

    void Exec(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    void SetMeta(string key, string value)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO meta VALUES($k,$v)";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    string GetMeta(string key) => TryGetMeta(key) ?? throw new InvalidDataException($"案件資料缺少 {key}");

    string? TryGetMeta(string key)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }
}

/// <summary>時間偏移量在案件資料庫中的格式（tick）。</summary>
sealed record CorrectionJson(long CaseTicks, Dictionary<string, long> ModuleTicks);
