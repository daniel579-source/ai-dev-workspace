using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogTrace.Engine.Cases;
using LogTrace.Engine.Events;
using LogTrace.Engine.Flows;
using LogTrace.Engine.Incidents;
using LogTrace.Engine.Knowledge;
using LogTrace.Engine.Plants;
using LogTrace.Engine.Playback;
using LogTrace.Engine.Search;
using LogTrace.Mcp.Protocol;
using LogTrace.Mcp.Security;

namespace LogTrace.Mcp.Server;

/// <summary>
/// LogTrace 的唯讀 MCP 工具集（ADR-0033）：
/// <list type="bullet">
/// <item>100% 唯讀（案件一律以 <see cref="Case.OpenReadOnly"/> 開啟，不寫入 SQLite、不修改原始 LOG）。</item>
/// <item>所有事件訊息、原始 LOG 行、解析欄位與異常紀錄文字一律經 <see cref="McpMaskingGuard"/> 強制遮罩，不提供解除遮罩介面。</item>
/// <item>機密知識庫（*.kb.csv）與異常紀錄（*.incidents\）預設關閉，須由啟動參數明確核准才列出與開放。</item>
/// <item>每筆輸出保留可追溯資訊（事件序號、穩定識別碼、原始檔與行號、時間偏移與缺口提示），並明確註記「相關不等於因果」。</item>
/// </list>
/// </summary>
public sealed class LogTraceMcpTools
{
    readonly McpServerSecurityOptions _options;
    readonly McpAuditLogger _audit;

    public LogTraceMcpTools(McpServerSecurityOptions options)
    {
        _options = options;
        _audit = new McpAuditLogger(options.AuditLogPath);
    }

    public IReadOnlyList<McpToolDefinition> ListTools()
    {
        var tools = new List<McpToolDefinition>
        {
            Tool("list_cases",
                "列出授權案件資料夾內的可用案件摘要（僅回傳案件名稱、廠別、建立時間與是否需要重建，不揭露本機完整檔案系統路徑）。",
                Schema()),

            Tool("get_case_summary",
                "以唯讀方式取得單一案件的總覽資訊：事件數、時間範圍、時區、時間偏移量、模組／Logger／等級清單、沒有 LOG 的時段（LogGaps），以及跨模組排序不確定性提醒。",
                Schema(
                    required: ["caseName"],
                    ("caseName", "string", "案件名稱（由 list_cases 取得）。"))),

            Tool("search_events",
                "以唯讀方式依條件搜尋案件事件（支援 AND／OR／NOT 關鍵字、時間區間、模組、Logger、等級、解析欄位與正規表示式）。所有事件內容一律強制套用個資遮罩並受筆數與回應大小上限保護。",
                Schema(
                    required: ["caseName"],
                    ("caseName", "string", "案件名稱。"),
                    ("allOf", "string", "全部包含（AND）關鍵字，以空白分隔，片語可用雙引號。"),
                    ("anyOf", "string", "任一包含（OR）關鍵字。"),
                    ("noneOf", "string", "不包含（NOT）關鍵字。"),
                    ("from", "string", "起始時間（含，ISO 8601 或 yyyy-MM-dd HH:mm:ss）。"),
                    ("to", "string", "結束時間（不含，ISO 8601 或 yyyy-MM-dd HH:mm:ss）。"),
                    ("modules", "array", "限定的模組名稱清單（例如 [\"PLC\", \"EXE\"]）。"),
                    ("loggers", "array", "限定的 Logger 名稱清單。"),
                    ("levels", "array", "限定的等級清單（例如 [\"ERROR\", \"WARN\"]）。"),
                    ("fieldKinds", "array", "解析欄位種類清單（例如 [\"command\", \"conv\", \"vehicle\"]）。"),
                    ("fieldValues", "array", "解析欄位值清單（不分大小寫）。"),
                    ("regex", "boolean", "是否以正規表示式比對關鍵字（預設 false）。"),
                    ("caseSensitive", "boolean", "是否區分大小寫（預設 false）。"),
                    ("offset", "integer", "分頁位移（從 0 起算，預設 0）。"),
                    ("limit", "integer", $"單次最多回傳筆數（預設 30，上限 {_options.EffectiveMaxResults}）。"))),

            Tool("get_event_context",
                "依事件序號（sequence）或穩定識別碼（stableId）讀取單筆事件詳情、解析欄位、前後鄰近事件與（選用）遮罩後的原始 LOG 行。",
                Schema(
                    required: ["caseName"],
                    ("caseName", "string", "案件名稱。"),
                    ("sequence", "integer", "事件序號（與 stableId 擇一提供）。"),
                    ("stableId", "string", "穩定識別碼（例如 PLC/20300107/20300107/PLC/PLCLOG.txt#12，與 sequence 擇一提供）。"),
                    ("before", "integer", $"往前取幾筆鄰近事件（預設 5，上限 {McpServerSecurityOptions.HardMaxContextNeighbors}）。"),
                    ("after", "integer", $"往後取幾筆鄰近事件（預設 5，上限 {McpServerSecurityOptions.HardMaxContextNeighbors}）。"),
                    ("includeRawLines", "boolean", "是否附帶原始 LOG 檔案行（一律經個資遮罩；預設 false）。"),
                    ("rawContextLines", "integer", $"原始 LOG 前後各附幾行（預設 5，總行數上限 {McpServerSecurityOptions.HardMaxRawLines}）。"))),

            Tool("get_world_state",
                "以唯讀方式重播案件世界模型，取得指定事件序號或時刻的設備狀態（站點／Conv、搬送機、未復歸警報、貨物、命令、電梯、防火門、BCR、磅秤）與推估的可能卡住時段。注意：時間窗與上下游關聯僅代表可能相關，不等於因果。",
                Schema(
                    required: ["caseName"],
                    ("caseName", "string", "案件名稱。"),
                    ("sequence", "integer", "目標事件序號（未提供且未提供 timestamp 時取案件最後狀態）。"),
                    ("timestamp", "string", "目標時刻（ISO 8601 或 yyyy-MM-dd HH:mm:ss；會取該時刻（含）之前最後一筆事件序號）。"),
                    ("includeStalls", "boolean", "是否計算並列出「可能卡住（推估）」（預設 true）。"),
                    ("stallThresholdSeconds", "integer", "卡住判定門檻秒數（預設 300）。"))),

            Tool("compare_normal_flow",
                "依廠別已學習的正常流程樣板（*.flows.json）比對案件中的「可能卡住（推估）」段落，列出缺少訊號、順序不同或 LOG 缺漏之差異（僅陳述差異，不斷定真因）。",
                Schema(
                    required: ["caseName"],
                    ("caseName", "string", "案件名稱。"),
                    ("command", "string", "選填：只比對指定命令編號。"),
                    ("stallThresholdSeconds", "integer", "卡住判定門檻秒數（預設 300）。"))),
        };

        if (_options.AllowKnowledgeBase)
        {
            tools.Add(Tool("lookup_knowledge",
                "查詢指定案件所屬廠別的知識庫（*.kb.csv，僅於明確啟用 --allow-knowledge 時可用）：支援警報代碼精確查表與關鍵字搜尋，保留原始檔案與行號出處。",
                Schema(
                    required: ["caseName"],
                    ("caseName", "string", "案件名稱（用以對應所屬廠別）。"),
                    ("code", "string", "警報代碼（完全比對，不分大小寫與全半形）。"),
                    ("keywords", "string", "關鍵字搜尋（空白分隔，可與 code 擇一或併用）。"),
                    ("limit", "integer", $"最多回傳條目數（預設 20，上限 {_options.EffectiveMaxResults}）。"))));
        }

        if (_options.AllowIncidents)
        {
            tools.Add(Tool("search_incidents",
                "查詢指定案件所屬廠別的「已審核」異常紀錄（*.incidents\\，僅於明確啟用 --allow-incidents 時可用）。嚴格過濾草稿、停用與已過時紀錄，並套用個資遮罩。",
                Schema(
                    required: ["caseName"],
                    ("caseName", "string", "案件名稱（用以對應所屬廠別）。"),
                    ("alarmCode", "string", "選填：依警報代碼篩選（不分大小寫）。"),
                    ("device", "string", "選填：依相關設備篩選（不分大小寫）。"),
                    ("keywords", "string", "選填：依現象、原因、處置關鍵字篩選。"),
                    ("limit", "integer", $"最多回傳紀錄數（預設 20，上限 {_options.EffectiveMaxResults}）。"))));
        }

        return tools;
    }

    public McpCallToolResult Invoke(string toolName, JsonElement? arguments, CancellationToken ct = default)
    {
        var args = arguments is { ValueKind: JsonValueKind.Object } el ? el : default;
        string targetCase = TryGetString(args, "caseName") ?? "-";

        try
        {
            McpCallToolResult result = toolName switch
            {
                "list_cases" => ListCases(),
                "get_case_summary" => GetCaseSummary(args),
                "search_events" => SearchEvents(args, ct),
                "get_event_context" => GetEventContext(args),
                "get_world_state" => GetWorldState(args),
                "compare_normal_flow" => CompareNormalFlow(args),
                "lookup_knowledge" => LookupKnowledge(args),
                "search_incidents" => SearchIncidents(args),
                _ => throw new ArgumentException($"未知的工具名稱：{toolName}"),
            };

            _audit.Record("server", toolName, targetCase, result.IsError ? "error" : "ok");
            return result;
        }
        catch (McpSecurityException ex)
        {
            _audit.Record("server", toolName, targetCase, "blocked", ex.Message);
            return McpCallToolResult.Text(
                JsonSerializer.Serialize(new { error = ex.Message, blockedBySecurityPolicy = true }, McpProtocol.JsonOptions),
                isError: true);
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or InvalidDataException or InvalidOperationException or FormatException)
        {
            _audit.Record("server", toolName, targetCase, "error", ex.GetType().Name);
            return McpCallToolResult.Text(
                JsonSerializer.Serialize(new { error = ex.Message }, McpProtocol.JsonOptions),
                isError: true);
        }
    }

    McpCallToolResult ListCases()
    {
        var library = new CaseLibrary(_options.CasesRoot);
        var cases = library.List()
            .Where(c => McpPathGuard.IsPathInside(c.Folder, _options.CasesRoot) && !McpPathGuard.IsReparsePoint(c.Folder))
            .Select(c => new
            {
                caseName = c.Name,
                plantName = c.PlantName,
                createdAt = c.CreatedAt,
                lastModifiedAt = c.LastWriteTime,
                needsRebuild = c.NeedsRebuild,
            })
            .ToList();

        return JsonResult(new
        {
            count = cases.Count,
            cases,
            securityPolicy = new
            {
                readOnly = true,
                piiMaskingEnforced = true,
                knowledgeBaseEnabled = _options.AllowKnowledgeBase,
                incidentsEnabled = _options.AllowIncidents,
            },
        });
    }

    McpCallToolResult GetCaseSummary(JsonElement args)
    {
        using var c = OpenCaseReadOnly(args);
        var index = c.LoadEventIndex();
        var (loggers, levels) = c.GetLoggersAndLevels();
        var activeFiles = c.GetFiles().Where(f => f.Active).ToList();
        var gapThresholds = c.PlantSnapshot?.GapThresholds;
        var gaps = LogGaps.Find(index, gapThresholds);

        DateTime? firstTime = index.Count > 0 ? index.TimeAt(0) : null;
        DateTime? lastTime = index.Count > 0 ? index.TimeAt(index.Count - 1) : null;

        var modules = activeFiles.Select(f => f.Module).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();
        var flagCounts = CountFlags(index);

        return JsonResult(new
        {
            caseName = c.Info.Name,
            plant = new
            {
                name = c.Info.Plant.Name,
                revision = c.Info.Plant.Revision,
                timeZone = c.Info.Plant.TimeZone,
                timeZoneLabel = PlantConfig.TimeZoneLabel(c.Info.Plant.TimeZone),
            },
            createdAt = c.Info.CreatedAt,
            eventCount = c.EventCount,
            timeRange = new { from = firstTime, to = lastTime },
            timeCorrection = new
            {
                hasCorrection = !c.Info.Correction.IsZero,
                description = c.Info.Correction.Describe(),
                caseOffsetSeconds = c.Info.Correction.CaseOffset.TotalSeconds,
                moduleOffsetSeconds = c.Info.Correction.ModuleOffsets.ToDictionary(kv => kv.Key, kv => kv.Value.TotalSeconds),
            },
            activeFileCount = activeFiles.Count,
            modules,
            loggers,
            levels,
            flagCounts,
            noLogGaps = gaps.Take(100).Select(g => new
            {
                module = g.Module,
                from = g.From,
                to = g.To,
                durationSeconds = Math.Round(g.Length.TotalSeconds, 1),
                description = g.Describe(),
            }).ToList(),
            totalGapCount = gaps.Count,
            notices = new[]
            {
                "時間為廠別當地時間（若已設偏移量則為校正後時間）；原始時間字串與原始檔行號皆保留供追溯。",
                "跨模組同時間戳記之先後順序具不確定性，排序依廠別模組順序決定，不代表絕對因果。",
                "沒有 LOG 的時段（noLogGaps）僅代表該模組無事件紀錄，可能是閒置或缺漏。",
            },
        });
    }

    McpCallToolResult SearchEvents(JsonElement args, CancellationToken ct)
    {
        using var c = OpenCaseReadOnly(args);
        var masker = CreateMasker(c);

        var query = new SearchQuery
        {
            AllOf = TryGetString(args, "allOf") ?? "",
            AnyOf = TryGetString(args, "anyOf") ?? "",
            NoneOf = TryGetString(args, "noneOf") ?? "",
            From = TryGetDateTime(args, "from"),
            To = TryGetDateTime(args, "to"),
            Modules = TryGetStringList(args, "modules"),
            Loggers = TryGetStringList(args, "loggers"),
            Levels = TryGetStringList(args, "levels"),
            FieldKinds = TryGetStringList(args, "fieldKinds"),
            FieldValues = TryGetStringList(args, "fieldValues"),
            Regex = TryGetBool(args, "regex") ?? false,
            CaseSensitive = TryGetBool(args, "caseSensitive") ?? false,
        };

        if (query.Validate() is { } problem)
            throw new ArgumentException(problem);

        int offset = Math.Max(0, TryGetInt(args, "offset") ?? 0);
        int requestedLimit = TryGetInt(args, "limit") ?? 30;
        int limit = Math.Clamp(requestedLimit, 1, _options.EffectiveMaxResults);

        var outcome = c.Search(query, SearchPath.Auto, null, ct);
        var pageSeqs = outcome.Sequences.Skip(offset).Take(limit).ToList();

        var events = new List<object>(pageSeqs.Count);
        using (var reader = c.OpenEventReader())
        {
            foreach (var seq in pageSeqs)
            {
                var ev = reader.GetEvents(seq, 1).FirstOrDefault();
                if (ev is null || ev.Sequence != seq) continue;
                events.Add(SerializeMaskedEvent(ev, masker));
            }
        }

        var index = c.LoadEventIndex();
        var gaps = LogGaps.Find(index, c.PlantSnapshot?.GapThresholds);
        var overlappingGaps = gaps
            .Where(g => (query.From is null || g.To > query.From.Value) && (query.To is null || g.From < query.To.Value))
            .Take(20)
            .Select(g => new { g.Module, g.From, g.To, description = g.Describe() })
            .ToList();

        return JsonResult(new
        {
            caseName = c.Info.Name,
            totalMatches = outcome.Sequences.Count,
            offset,
            limit,
            returned = events.Count,
            hasMore = offset + events.Count < outcome.Sequences.Count,
            piiMasked = true,
            events,
            overlappingNoLogGaps = overlappingGaps,
        });
    }

    McpCallToolResult GetEventContext(JsonElement args)
    {
        using var c = OpenCaseReadOnly(args);
        var masker = CreateMasker(c);

        long? seq = TryGetLong(args, "sequence");
        if (seq is null && TryGetString(args, "stableId") is { Length: > 0 } stableText)
        {
            if (!StableEventId.TryParse(stableText, out var stableId))
                throw new ArgumentException($"無法解析穩定識別碼：{stableText}");
            seq = c.FindSequence(stableId) ?? throw new FileNotFoundException($"案件中找不到穩定識別碼：{stableText}");
        }
        if (seq is null or <= 0)
            throw new ArgumentException("請提供有效的 sequence（正整數）或 stableId。");

        int before = Math.Clamp(TryGetInt(args, "before") ?? 5, 0, McpServerSecurityOptions.HardMaxContextNeighbors);
        int after = Math.Clamp(TryGetInt(args, "after") ?? 5, 0, McpServerSecurityOptions.HardMaxContextNeighbors);
        bool includeRaw = TryGetBool(args, "includeRawLines") ?? false;
        int rawRadius = Math.Clamp(TryGetInt(args, "rawContextLines") ?? 5, 0, McpServerSecurityOptions.HardMaxRawLines / 2);

        if (includeRaw && !_options.AllowRawLines)
            throw new McpSecurityException("目前的 MCP Server 資安設定已停用原始 LOG 行讀取（AllowRawLines=false）。");

        long fromSeq = Math.Max(1, seq.Value - before);
        int fetchCount = (int)Math.Min(before + after + 1, 1 + McpServerSecurityOptions.HardMaxContextNeighbors * 2);
        var batch = c.GetEvents(fromSeq, fetchCount);
        var target = batch.FirstOrDefault(e => e.Sequence == seq.Value)
            ?? throw new FileNotFoundException($"案件中找不到事件序號 #{seq.Value}。");

        var fields = c.GetFields(target.Sequence)
            .Select(f => new { kind = f.Kind, value = masker.Mask(f.Value) })
            .ToList();

        object? rawLines = null;
        if (includeRaw)
        {
            int firstLine = Math.Max(1, target.Source.LineStart - rawRadius);
            int span = Math.Min(McpServerSecurityOptions.HardMaxRawLines, (target.Source.LineEnd - target.Source.LineStart + 1) + rawRadius * 2);
            var lines = c.ReadRawLines(target.Source.RelativePath, firstLine, span);
            rawLines = new
            {
                relativePath = target.Source.RelativePath,
                firstLine,
                returned = lines.Count,
                piiMasked = true,
                lines = lines.Select(l => new { lineNo = l.LineNo, text = masker.Mask(l.Text) }).ToList(),
            };
        }

        return JsonResult(new
        {
            caseName = c.Info.Name,
            piiMasked = true,
            target = SerializeMaskedEvent(target, masker),
            parsedFields = fields,
            neighbors = batch.Select(e => SerializeMaskedEvent(e, masker)).ToList(),
            rawLines,
        });
    }

    McpCallToolResult GetWorldState(JsonElement args)
    {
        using var c = OpenCaseReadOnly(args);
        var masker = CreateMasker(c);
        var index = c.LoadEventIndex();
        var layout = c.PlantSnapshot?.Layout ?? new LayoutSection();
        var model = new WorldModel(c.GetEffects(), layout, c.Info.Plant.PresenceSignal);

        long targetSeq;
        if (TryGetLong(args, "sequence") is { } s)
        {
            targetSeq = Math.Max(0, s);
        }
        else if (TryGetDateTime(args, "timestamp") is { } ts)
        {
            int countBeforeOrAt = index.CountAtOrBefore(ts);
            targetSeq = countBeforeOrAt > 0 ? index.SequenceAt(countBeforeOrAt - 1) : 0;
        }
        else
        {
            targetSeq = index.Count > 0 ? index.SequenceAt(index.Count - 1) : 0;
        }

        var state = model.StateAt(targetSeq);
        bool includeStalls = TryGetBool(args, "includeStalls") ?? true;
        int stallThreshold = Math.Clamp(TryGetInt(args, "stallThresholdSeconds") ?? Stalls.DefaultThresholdSeconds, 1, 86_400);

        object? stallsOut = null;
        if (includeStalls && index.Count > 0)
        {
            var gaps = LogGaps.Find(index, c.PlantSnapshot?.GapThresholds);
            var stalls = Stalls.Find(model, index.TimeOf, index.TimeAt(index.Count - 1), stallThreshold, gaps);
            stallsOut = stalls.Take(50).Select(st => new
            {
                kind = st.Kind.ToString(),
                command = st.Command,
                pallet = st.Pallet,
                lastSequence = st.LastSequence,
                lastTime = st.LastTime,
                from = st.From,
                to = st.To,
                nextSequence = st.NextSequence,
                overlapsNoLog = st.OverlapsNoLog,
                estimatedReason = masker.Mask(st.Reason),
            }).ToList();
        }

        return JsonResult(new
        {
            caseName = c.Info.Name,
            sequence = state.Sequence,
            timestamp = index.TimeOf(state.Sequence),
            notice = "狀態由已解析之 LOG 效果推導；未記錄的值為 null（未知），卡住與位置內插均為推估，相關不等於因果（ADR-0005、ADR-0015）。",
            activeAlarms = state.Alarms.Select(kv => new
            {
                elementId = kv.Key,
                code = kv.Value.Code,
                causeSequence = kv.Value.Cause,
                neverResetInCase = model.IsAlarmNeverReset(kv.Key, kv.Value),
            }).ToList(),
            stations = state.Stations.Take(100).Select(kv => new
            {
                elementId = kv.Key,
                presence = kv.Value.Presence,
                presenceCause = kv.Value.PresenceCause,
                mode = kv.Value.Mode,
                status = kv.Value.Status,
                inconsistentPresence = state.IsInconsistent(kv.Key),
            }).ToList(),
            vehicles = state.Vehicles.Take(100).Select(kv => new
            {
                elementId = kv.Key,
                connection = kv.Value.Connection,
                mode = kv.Value.Mode,
                work = kv.Value.Work.ToString(),
                command = kv.Value.Command,
                destination = kv.Value.Destination,
                workCause = kv.Value.WorkCause,
            }).ToList(),
            pallets = state.Pallets.Take(100).Select(kv => new
            {
                palletId = kv.Key,
                location = kv.Value.Location.ToString(),
                locationId = kv.Value.LocationId,
                locationCause = kv.Value.LocationCause,
                preexisting = kv.Value.Preexisting,
                bins = kv.Value.Bins,
            }).ToList(),
            commands = state.Commands.Take(100).Select(kv => new
            {
                commandId = kv.Key,
                type = kv.Value.Type,
                pallet = kv.Value.Pallet,
                source = kv.Value.Source,
                destination = kv.Value.Destination,
                status = kv.Value.Status.ToString(),
                statusCause = kv.Value.StatusCause,
                segment = kv.Value.Segment,
                vehicle = kv.Value.Vehicle,
                segmentDestination = kv.Value.SegmentDestination,
                unfinishedInCase = model.IsUnfinishedInCase(kv.Key),
            }).ToList(),
            elevators = state.Elevators.Take(50).Select(kv => new
            {
                elementId = kv.Key,
                work = kv.Value.Work.ToString(),
                floor = kv.Value.Floor,
                floorBasis = kv.Value.FloorBasis?.ToString(),
                command = kv.Value.Command,
                destination = kv.Value.Destination,
            }).ToList(),
            estimatedStalls = stallsOut,
        });
    }

    McpCallToolResult CompareNormalFlow(JsonElement args)
    {
        using var c = OpenCaseReadOnly(args);
        var masker = CreateMasker(c);
        var index = c.LoadEventIndex();
        if (index.Count == 0)
            return JsonResult(new { caseName = c.Info.Name, findings = Array.Empty<object>(), notice = "案件沒有事件。" });

        var layout = c.PlantSnapshot?.Layout ?? new LayoutSection();
        var model = new WorldModel(c.GetEffects(), layout, c.Info.Plant.PresenceSignal);
        var gaps = LogGaps.Find(index, c.PlantSnapshot?.GapThresholds);
        int threshold = Math.Clamp(TryGetInt(args, "stallThresholdSeconds") ?? Stalls.DefaultThresholdSeconds, 1, 86_400);
        var stalls = Stalls.Find(model, index.TimeOf, index.TimeAt(index.Count - 1), threshold, gaps);

        var commandFilter = TryGetString(args, "command");
        if (!string.IsNullOrWhiteSpace(commandFilter))
            stalls = stalls.Where(s => string.Equals(s.Command, commandFilter.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

        var fileHashByPath = c.GetFiles().Where(f => f.Active).ToDictionary(f => f.RelativePath, f => f.Sha256, StringComparer.Ordinal);
        string? ModuleOf(long seq) => index.IndexOf(seq) is var i and >= 0 ? index.ModuleAt(i) : null;
        string? HashOf(long seq) => index.IndexOf(seq) is var i and >= 0 && fileHashByPath.TryGetValue(index.PathAt(i), out var h) ? h : null;

        FlowFile? flowFile = null;
        if (ResolvePlantConfigPath(c) is { } plantPath)
        {
            var flowPath = FlowStore.PathBeside(plantPath);
            if (File.Exists(flowPath) && McpPathGuard.IsPathInside(flowPath, _options.PlantsRoot) && !McpPathGuard.IsReparsePoint(flowPath))
                (flowFile, _) = FlowStore.Load(flowPath);
        }

        var flowCase = new FlowCase(model, index.TimeOf, ModuleOf, HashOf, stalls, gaps);
        var findings = new List<object>();
        foreach (var stall in stalls.Take(30))
        {
            var finding = NormalFlows.Analyze(stall, flowCase, flowFile, layout);
            if (finding is null) continue;
            findings.Add(new
            {
                command = stall.Command,
                pallet = stall.Pallet,
                stallFrom = stall.From,
                stallTo = stall.To,
                findingKind = finding.Kind.ToString(),
                segmentKind = finding.SegmentKind,
                summary = masker.Mask(finding.Text),
                sourceSequences = finding.Sequences,
            });
        }

        return JsonResult(new
        {
            caseName = c.Info.Name,
            hasFlowTemplate = flowFile is not null,
            stallCount = stalls.Count,
            findings,
            notice = "正常流程比對僅列出與歷史正常樣板的訊號差異，不代表已確認真因（ADR-0024）。",
        });
    }

    McpCallToolResult LookupKnowledge(JsonElement args)
    {
        if (!_options.AllowKnowledgeBase)
            throw new McpSecurityException("知識庫查詢目前未啟用（依 ADR-0021 預設關閉；需經核准並加上 --allow-knowledge 參數才開放）。");

        using var c = OpenCaseReadOnly(args);
        var plantConfigPath = ResolvePlantConfigPath(c);
        if (plantConfigPath is null)
            return JsonResult(new { caseName = c.Info.Name, plantName = c.Info.Plant.Name, available = false, message = "找不到對應的廠別設定檔與知識庫。" });

        var kbPath = KnowledgeBase.PathBeside(plantConfigPath);
        if (!McpPathGuard.IsPathInside(kbPath, _options.PlantsRoot) || McpPathGuard.IsReparsePoint(kbPath))
            throw new McpSecurityException("知識庫檔案路徑不在授權的 Plants 目錄內。");

        var kb = KnowledgeBase.Load(kbPath);
        if (kb is null)
            return JsonResult(new { caseName = c.Info.Name, plantName = c.Info.Plant.Name, available = false, message = "這個廠別沒有知識庫檔。" });

        var code = TryGetString(args, "code");
        var keywords = TryGetString(args, "keywords");
        int limit = Math.Clamp(TryGetInt(args, "limit") ?? 20, 1, _options.EffectiveMaxResults);

        IEnumerable<KnowledgeEntry> matched;
        if (!string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(keywords))
        {
            var byCode = kb.Lookup(code);
            var byKw = kb.Search(keywords).Select(e => e.Line).ToHashSet();
            matched = byCode.Where(e => byKw.Contains(e.Line));
        }
        else if (!string.IsNullOrWhiteSpace(code))
        {
            matched = kb.Lookup(code);
        }
        else if (!string.IsNullOrWhiteSpace(keywords))
        {
            matched = kb.Search(keywords);
        }
        else
        {
            matched = kb.Entries;
        }

        var list = matched.Take(limit).Select(e => new
        {
            file = Path.GetFileName(kbPath),
            line = e.Line,
            code = e.Code,
            description = e.Description,
            action = e.Action,
            source = e.Source,
        }).ToList();

        return JsonResult(new
        {
            caseName = c.Info.Name,
            plantName = c.Info.Plant.Name,
            available = true,
            knowledgeFile = Path.GetFileName(kbPath),
            totalEntriesInFile = kb.Entries.Count,
            returned = list.Count,
            entries = list,
            notice = "知識庫內容屬公司內部參考資料，請原文引用並保留出處（ADR-0013、ADR-0014、ADR-0021）。",
        });
    }

    McpCallToolResult SearchIncidents(JsonElement args)
    {
        if (!_options.AllowIncidents)
            throw new McpSecurityException("異常紀錄查詢目前未啟用（依 ADR-0014／ADR-0016 預設關閉；需經核准並加上 --allow-incidents 參數才開放）。");

        using var c = OpenCaseReadOnly(args);
        var masker = CreateMasker(c);
        var plantConfigPath = ResolvePlantConfigPath(c);
        if (plantConfigPath is null)
            return JsonResult(new { caseName = c.Info.Name, plantName = c.Info.Plant.Name, available = false, records = Array.Empty<object>() });

        var folder = IncidentStore.FolderBeside(plantConfigPath);
        if (!McpPathGuard.IsPathInside(folder, _options.PlantsRoot) || (Directory.Exists(folder) && McpPathGuard.IsReparsePoint(folder)))
            throw new McpSecurityException("異常紀錄資料夾不在授權的 Plants 目錄內。");

        var (stored, _) = new IncidentStore(folder).LoadAll();
        var alarmCode = TryGetString(args, "alarmCode")?.Trim();
        var device = TryGetString(args, "device")?.Trim();
        var keywords = TryGetString(args, "keywords")?.Trim();
        int limit = Math.Clamp(TryGetInt(args, "limit") ?? 20, 1, _options.EffectiveMaxResults);

        var terms = string.IsNullOrWhiteSpace(keywords)
            ? []
            : keywords.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(t => TextNormalizer.Normalize(t)).ToList();

        var results = new List<object>();
        foreach (var item in stored)
        {
            // 資安與品質守門（ADR-0014、ADR-0016）：只回傳已審核的有效版本，絕不回傳草稿、停用或已過時紀錄
            var effective = IncidentWorkflow.Effective(item.Record);
            if (effective is null) continue;
            var content = effective.Content;

            if (!string.IsNullOrEmpty(alarmCode)
                && !content.AlarmCodes.Any(a => string.Equals(a, alarmCode, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (!string.IsNullOrEmpty(device)
                && !content.Devices.Any(d => string.Equals(d, device, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (terms.Count > 0)
            {
                var hay = TextNormalizer.Normalize(string.Join("\n", content.Symptom, content.Cause, content.Disposal,
                    string.Join(" ", content.AlarmCodes), string.Join(" ", content.Devices)));
                if (!terms.All(t => hay.Contains(t, StringComparison.Ordinal))) continue;
            }

            results.Add(new
            {
                id = item.Record.Id,
                source = item.Record.Source.ToString(),
                status = item.Record.Status.ToString(),
                revision = effective.Rev,
                reviewedAt = effective.ReviewedAt,
                symptom = masker.Mask(content.Symptom),
                alarmCodes = content.AlarmCodes,
                devices = content.Devices,
                cause = masker.Mask(content.Cause),
                disposal = masker.Mask(content.Disposal),
                executor = string.IsNullOrWhiteSpace(content.Executor) ? "限工程師" : content.Executor,
                result = masker.Mask(content.Result),
                referencedEvents = content.Events.Select(e => new
                {
                    sequence = e.Sequence,
                    stableId = e.StableId,
                    time = e.Time,
                    module = e.Module,
                    message = masker.Mask(e.Message),
                }).ToList(),
            });

            if (results.Count >= limit) break;
        }

        return JsonResult(new
        {
            caseName = c.Info.Name,
            plantName = c.Info.Plant.Name,
            available = true,
            onlyReviewedEffectiveVersions = true,
            piiMasked = true,
            returned = results.Count,
            records = results,
            notice = "僅列出已審核之歷史相似異常；相似案例不代表本次為相同真因，未填執行者一律視為「限工程師」（ADR-0014、ADR-0016）。",
        });
    }

    Case OpenCaseReadOnly(JsonElement args)
    {
        var caseName = TryGetString(args, "caseName");
        McpPathGuard.EnsureSafeName(caseName, "caseName");

        var library = new CaseLibrary(_options.CasesRoot);
        var match = library.List().FirstOrDefault(c => string.Equals(c.Name, caseName!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException($"在授權案件資料夾中找不到案件：{caseName}");

        if (!McpPathGuard.IsPathInside(match.Folder, _options.CasesRoot) || McpPathGuard.IsReparsePoint(match.Folder))
            throw new McpSecurityException("案件資料夾位於授權目錄外或為不允許的符號連結。");
        if (match.NeedsRebuild)
            throw new InvalidDataException($"案件「{match.Name}」的資料庫版本較舊，請先於 LogTrace 桌面版開啟重建。");

        return Case.OpenReadOnly(match.Folder);
    }

    string? ResolvePlantConfigPath(Case c)
    {
        var plantsLib = new PlantConfigLibrary(_options.PlantsRoot);
        // 資安：不信任案件快照中指向 PlantsRoot 以外的任意外部路徑，僅從授權 PlantsRoot 解析
        var safeSnapshotSource = c.PlantSnapshotSource is { } src
            && McpPathGuard.IsPathInside(src, _options.PlantsRoot)
            && !McpPathGuard.IsReparsePoint(src)
            ? src
            : null;
        return KnowledgeBase.PlantConfigPathFor(c.Info.Plant.Name, safeSnapshotSource, plantsLib);
    }

    McpMaskingGuard CreateMasker(Case c) => new(c.Info.Plant.MaskPatterns, _options.ExtraMaskPatterns);

    McpCallToolResult JsonResult(object payload) => McpCallToolResult.Json(payload, _options.EffectiveMaxResponseChars);

    static object SerializeMaskedEvent(LogEvent ev, McpMaskingGuard masker) => new
    {
        sequence = ev.Sequence,
        stableId = ev.Id.ToString(),
        timestamp = ev.Timestamp,
        rawTimestamp = ev.RawTimestamp,
        level = ev.Level,
        module = ev.Module,
        logger = ev.Logger,
        message = masker.Mask(ev.Message),
        flags = ev.Flags == EventFlags.None ? Array.Empty<string>() : ev.Flags.ToString().Split(", "),
        source = new
        {
            relativePath = ev.Source.RelativePath,
            lineStart = ev.Source.LineStart,
            lineEnd = ev.Source.LineEnd,
        },
    };

    static Dictionary<string, int> CountFlags(EventIndex index)
    {
        int backward = 0, sameTs = 0, invalid = 0, unknown = 0, encoding = 0, corrected = 0;
        for (int i = 0; i < index.Count; i++)
        {
            var f = index.FlagsAt(i);
            if (f == EventFlags.None) continue;
            if (f.HasFlag(EventFlags.TimeBackward)) backward++;
            if (f.HasFlag(EventFlags.SameTimestamp)) sameTs++;
            if (f.HasFlag(EventFlags.TimeInvalid)) invalid++;
            if (f.HasFlag(EventFlags.UnknownKind)) unknown++;
            if (f.HasFlag(EventFlags.EncodingError)) encoding++;
            if (f.HasFlag(EventFlags.Corrected)) corrected++;
        }
        return new()
        {
            ["timeBackward"] = backward,
            ["sameTimestamp"] = sameTs,
            ["timeInvalid"] = invalid,
            ["unknownKind"] = unknown,
            ["encodingError"] = encoding,
            ["corrected"] = corrected,
        };
    }

    static McpToolDefinition Tool(string name, string description, JsonObject schema) =>
        new(name, description, schema, new McpToolAnnotations(
            Title: name,
            ReadOnlyHint: true,
            DestructiveHint: false,
            IdempotentHint: true,
            OpenWorldHint: false));

    static JsonObject Schema(string[]? required = null, params (string Name, string Type, string Description)[] props)
    {
        var properties = new JsonObject();
        foreach (var (name, type, desc) in props)
        {
            var prop = new JsonObject { ["type"] = type, ["description"] = desc };
            if (type == "array") prop["items"] = new JsonObject { ["type"] = "string" };
            properties[name] = prop;
        }
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false,
        };
        if (required is { Length: > 0 })
        {
            var req = new JsonArray();
            foreach (var r in required) req.Add(r);
            schema["required"] = req;
        }
        return schema;
    }

    static string? TryGetString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    static int? TryGetInt(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : null;

    static long? TryGetLong(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? n
            : null;

    static bool? TryGetBool(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    static DateTime? TryGetDateTime(JsonElement args, string name)
    {
        var text = TryGetString(args, name);
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateTime.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt))
            return dt;
        throw new ArgumentException($"時間格式無法解析（{name}）：{text}");
    }

    static IReadOnlyList<string> TryGetStringList(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                list.Add(s);
        return list;
    }
}
