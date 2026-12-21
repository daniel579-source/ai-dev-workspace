# ADR-0033：MCP Server 與 MCP Client 的架構與資安防護

- 日期：2026-12-21
- 狀態：已接受（第一版唯讀本機 stdio 實作；納入正式發佈包與主畫面面板整合待另行確認）
- 確認者：repo owner（2026-12-21 指示依建議設定並套上 MCP Server 與 MCP Client，特別重視資安）
- 相關 ADR：ADR-0001（離線單機）、ADR-0003（時間策略）、ADR-0004（事件模型與可追溯性）、ADR-0009（敏感資訊與存取權限）、ADR-0013（知識庫與本機 LLM）、ADR-0014（第一線安全規則）、ADR-0015（相關不等於因果）、ADR-0016（異常紀錄審核流程）、ADR-0021（機密規格書知識庫）、ADR-0024（正常流程比對）、ADR-0031（記憶體保護）

## 背景

專案已將無畫面的案件引擎獨立於 `src/LogTrace.Engine`，未來若要串接本機離線 AI 客戶端、公司內部核准的 AI Agent，或讓 LogTrace 呼叫其他核准的本機工具，需要一套標準、可替換且具備嚴格資安防線的 Model Context Protocol（MCP）介面。

本專案的關鍵限制：

- 現場為離線單機 Windows 環境，不架設伺服器、不連外網（ADR-0001）。
- LOG 含個人資料（電話號碼）與內網設備資訊，禁止提交到未經核准的外部 AI 服務（ADR-0009）。
- 廠別知識庫（`*.kb.csv`）與仕樣書衍生對照表具公司機密性（ADR-0021）；異常紀錄需經工程師審核才能使用（ADR-0014、ADR-0016）。
- 單日 LOG 量級大（100 MB～10 GB），須避免一次回傳過大結果撐爆記憶體或 LLM context（ADR-0031）。
- 專案採零不必要相依與完整授權管理（ADR-0007、`THIRD-PARTY-NOTICES.md`）。

## 決策

1. **獨立選配模組、純 .NET 10 實作**：
   - 新增 `src/LogTrace.Mcp`（協定層、資安守門、Server 工具與 Client 管理器）與 `src/LogTrace.Mcp.Server`（stdio 執行檔），不引入外部 NuGet 套件，直接以 .NET 10 標準程式庫實作 MCP JSON-RPC 2.0（支援 `2025-03-26`／`2024-11-05`）。
   - 不影響既有的 `LogTrace.App` 啟動、打包與升級流程（ADR-0030），找不到 MCP 設定時自動優雅降級（ADR-0013 第 6 點）。
2. **傳輸協定限本機 stdio**：
   - Server 與 Client 皆僅支援本機標準輸入／輸出（stdio）單行 JSON-RPC 2.0，不開放 TCP／HTTP／SSE 網路埠。
   - Server 的所有診斷訊息一律寫向 `stderr`，不污染 `stdout` 協定串流。
3. **Engine 層強制唯讀並發存取**：
   - `LogTrace.Engine` 新增 `Case.OpenReadOnly(folder)`（以 SQLite `ReadOnly` 開啟，`EnsureSearchText`、`GetContentVersion`、`GetDays` 在唯讀模式下絕不寫入資料庫，並阻擋所有寫入型方法）。
   - MCP Server 一律只透過 `Case.OpenReadOnly` 讀取案件，不刪除、不修改原始 LOG 或資料庫，可與 `LogTrace.App` 安全並發讀取。
4. **MCP Server 資安防線（預設最小權限）**：
   - **強制個資遮罩**：所有事件訊息、原始 LOG 行、解析欄位與異常紀錄文字一律經 `McpMaskingGuard` 遮罩（合併 `TextMasker.DefaultPatterns`、廠別 `maskPatterns` 與額外規則，只能加強、不可停用），且不提供解除遮罩工具。
   - **機密分級預設關閉**：`lookup_knowledge`（`*.kb.csv`）與 `search_incidents`（`*.incidents\`）預設關閉，須由啟動參數明確加上 `--allow-knowledge`、`--allow-incidents` 才會列出與開放；且 `search_incidents` 僅回傳已審核之有效版本（`IncidentWorkflow.Effective`），絕不回傳草稿、停用或已過時紀錄。
   - **防路徑遍歷與符號連結**：工具參數只接受安全案件名稱（從授權 `CasesRoot` 清單比對），禁止 `..`、路徑分隔符與 Reparse Point（符號連結），也不對外揭露完整主機路徑。
   - **配額與可追溯性**：搜尋筆數預設上限 50（硬上限 200）、鄰近事件上下各 20 筆、原始 LOG 每次上限 100 行、單次回應上限 64,000 字元；回應一律附事件序號、`stableId`、原始檔相對路徑與行號、時間偏移量、沒有 LOG 的時段（`LogGaps`），以及「相關不等於因果」與跨模組排序不確定性提醒（CLAUDE.md 3.4 節）。
   - **稽核紀錄**：支援 `--audit-log` 寫入本機 JSONL 稽核紀錄，只記錄時間、作業系統帳號、工具名稱、案件名稱與狀態，不記錄 LOG 原文。
5. **MCP Client 資安防線**：
   - 透過本機 `mcp-servers.json`（不進 repo；repo 僅提供虛構範例 `docs/examples/mcp-servers.example.json`）以白名單管理核准的本機 stdio MCP Server，預設 `enabled: false`。
   - 驗證階段強制拒絕非 `stdio` 傳輸（如 `http`/`https`/`sse`/`ws`）、網址型 `command`、以及未明確核准的 Shell 解譯器（`cmd`、`powershell`、`pwsh`、`bash`、`sh` 等）；若設定 `allowedExecutableRoots`，所有可執行檔必須位於核准目錄內。
   - 啟動子行程一律使用 `UseShellExecute = false` 與 `ArgumentList`（防止命令注入），關閉時終止整個行程樹避免殘留背景行程。
   - 呼叫工具前檢查工具白名單與唯讀宣告（`annotations.readOnlyHint == true && destructiveHint != true`），預設封鎖非唯讀工具；並預設在送出前對文字參數遞迴套用 `TextMasker` 個資遮罩（`sanitizeOutboundArguments: true`）。

## 理由

- 純 .NET 10 實作 MCP JSON-RPC 2.0 over stdio 結構單純、無第三方授權負擔與供應鏈風險，且每一行傳輸上限、行程啟動與遮罩檢查皆完全可控、可稽核。
- 以「預設最小權限、100% 唯讀、強制遮罩、機密預設關閉」設計，可在導入 AI 介面之前先把資安邊界鎖死，避免誤接未核准客戶端時造成資料外流或誤改案件。
- 同時具備 Server 與 Client，使系統既能對外提供標準查詢工具，未來也能安全呼叫其他核准的本機工具，並可在自動化測試中直接做真實雙向 stdio 端對端驗證。

## 考慮過的替代方案與捨棄原因

| 方案 | 捨棄原因 |
|---|---|
| 引入第三方／預覽版 MCP NuGet SDK（候選：`ModelContextProtocol`） | 增加多個相依套件、授權清查與弱點追蹤成本；本專案核心需求為單純且嚴格受控的本機 stdio 唯讀介面，純 .NET 10 實作更易審計且離線零相依。日後若需要進階協定擴充（如進度串流、Sampling）可再評估替換協定層 |
| 使用 HTTP／SSE 本機伺服器埠提供 MCP | 違反 ADR-0001 不架設伺服器原則，且同一主機其他程式可透過本機埠任意存取 |
| 預設開放知識庫與異常紀錄查詢 | 違反 ADR-0021 機密分級保護原則；改為明確 opt-in 並僅回傳已審核紀錄 |
| 允許 MCP 執行寫入操作（刪除案件、改偏移量、修改知識庫） | AI 誤操作會破壞稽核與原始分析結果；維持 100% 唯讀最安全 |

## 尚存風險

| 風險 | 影響 | 緩解方式 |
|---|---|---|
| 使用者將未經公司核准的雲端 AI 客戶端接上 `LogTrace.Mcp.Server` | 遮罩後的 LOG 片段仍可能送往外部服務 | 文件與 `--self-check` 明確警示；機密知識庫與異常紀錄預設關閉；依 ADR-0009 由使用者遵守公司資安規範 |
| LOG 中出現台灣手機號碼以外的個人資料（如人員姓名、帳號） | 預設規則未遮罩 | 合併廠別設定的 `maskPatterns` 與 `ExtraMaskPatterns`，可隨時擴充規則 |
| 本機 3～4B 小模型做多輪 MCP 工具呼叫的穩定度不足 | 呼叫參數錯誤或重試過多 | 每個工具皆具嚴格 JSON Schema 與友善錯誤回饋；正式接上本機模型前以虛構情境集實測（ADR-0013） |
| 未來 MCP 協定大幅改版 | 需同步更新協定層 | 協定層獨立於 `Protocol/`，集中維護且支援版本協商 |

## 後續驗證方式

- 以 `tests/LogTrace.Mcp.Tests`（僅虛構資料）自動化驗證：
  1. JSON-RPC 2.0 交握、無效輸入、超大訊息上限與錯誤碼。
  2. Server 資安：強制手機遮罩、無解除遮罩工具、知識庫與異常紀錄預設關閉、只回傳已審核異常紀錄、路徑遍歷阻擋、唯讀不修改 `case.db`、筆數與回應大小上限、稽核紀錄不洩漏 LOG 原文。
  3. Client 資安：拒絕非 stdio／URL／Shell 解譯器、目錄白名單、工具白名單、封鎖非唯讀工具、送出參數個資遮罩、設定檔不存在時優雅降級、關閉時子行程正確結束。
  4. Server ↔ Client 端對端整合測試：由 `McpStdioClient` 實際啟動 `LogTrace.Mcp.Server` 子行程，完整驗證交握與核心查詢工具。
- 正式將 `LogTrace.Mcp.Server.exe` 納入 `scripts/package.ps1` 發佈包或於 `LogTrace.App` 加入 UI 整合前，另依現場筆電規格評估並確認。
