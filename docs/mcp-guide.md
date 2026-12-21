# LogTrace MCP 使用與資安設定指南

本文件說明如何設定與使用 LogTrace 的 **MCP Server**（讓核准的 AI 客戶端查詢 LogTrace）與 **MCP Client**（讓 LogTrace 或本機工具安全連線至核准的本機 MCP Server）。完整架構決策與風險評估見 [ADR-0033](adr/0033-mcp-server-and-client.md)。

> **資安提醒（ADR-0009、ADR-0021）**：
> - **絕不可**將未經公司核准的外部雲端 AI 客戶端接上含有真實現場 LOG 或機密仕樣書對照表的 MCP Server。
> - 本專案的 MCP 預設採**最小權限**：本機 stdio（不開網路埠）、100% 唯讀、強制個資遮罩、機密知識庫與異常紀錄預設關閉。

---

## 1. 模組組成

| 專案 | 用途 |
|---|---|
| `src/LogTrace.Mcp` | 純 .NET 10（無外部相依）的 MCP JSON-RPC 2.0 協定層、資安守門、Server 工具實作與 Client 管理器 |
| `src/LogTrace.Mcp.Server` | 獨立執行的本機 stdio MCP Server CLI（同時提供 `--self-check` 與 `--client-check` 驗證模式） |
| `tests/LogTrace.Mcp.Tests` | 協定、資安防線與 Server↔Client 端對端整合測試（僅使用虛構資料） |

---

## 2. MCP Server：讓核准的 AI 查詢 LogTrace

### 2.1 預設資安防線

1. **只走本機 stdio**：不監聽任何 TCP／HTTP 埠，所有診斷只寫向 `stderr`，不污染 `stdout` JSON-RPC 串流。
2. **引擎層強制唯讀**：透過 `Case.OpenReadOnly` 以 SQLite `ReadOnly` 模式開啟案件，絕不修改 `case.db`、不更動原始 LOG，也可與桌面版 `LogTrace.App` 安全並發查詢。
3. **強制個資遮罩（不可停用）**：一律合併系統預設台灣手機規則（`TextMasker.DefaultPatterns`）、廠別 `maskPatterns` 與額外規則，遮罩事件訊息、原始 LOG 行、解析欄位與異常紀錄，且**不提供解除遮罩工具**。
4. **機密分級預設關閉**：
   - `lookup_knowledge`（廠別 `*.kb.csv`）：預設關閉，需明確加 `--allow-knowledge` 才會列出與開放（ADR-0021）。
   - `search_incidents`（廠別 `*.incidents\`）：預設關閉，需明確加 `--allow-incidents`；即使開啟也**僅回傳已審核的有效版本**，絕不回傳草稿、停用或已過時紀錄（ADR-0014、ADR-0016）。
5. **防路徑遍歷與符號連結逃逸**：不接受呼叫端傳入任意檔案系統路徑，所有案件名稱僅從授權 `CasesRoot` 清單比對，並封鎖 `..` 與 Reparse Point（符號連結）。
6. **筆數與回應大小配額**：單次搜尋預設上限 50 筆（硬上限 200）、單次回應上限 64,000 字元，保護記憶體與 AI context（ADR-0031）。
7. **可追溯性與非因果聲明**：每筆事件附序號、`stableId`、原始檔相對路徑與行號、時間偏移量與沒有 LOG 的時段（`noLogGaps`），並提醒「相關不等於因果」。

### 2.2 可用工具清單（全部標示 `readOnlyHint: true`、`destructiveHint: false`）

| 工具名稱 | 預設啟用 | 說明 |
|---|---|---|
| `list_cases` | 是 | 列出授權目錄內的案件摘要（不揭露完整主機路徑） |
| `get_case_summary` | 是 | 案件時間範圍、時區、時間偏移、模組／Logger／等級與沒有 LOG 的時段 |
| `search_events` | 是 | 依關鍵字（AND／OR／NOT／Regex）、時間、模組、等級、解析欄位搜尋（分頁＋遮罩） |
| `get_event_context` | 是 | 依序號或 `stableId` 取得事件詳情、解析欄位、前後鄰近事件與遮罩後原始 LOG 行 |
| `get_world_state` | 是 | 重播指定序號或時刻的世界模型狀態與推估的「可能卡住」 |
| `compare_normal_flow` | 是 | 比對「可能卡住」與廠別正常流程樣板（僅列差異，不斷定真因） |
| `lookup_knowledge` | **否**（需 `--allow-knowledge`） | 查詢廠別知識庫（代碼精確比對＋關鍵字搜尋，附檔案與行號出處） |
| `search_incidents` | **否**（需 `--allow-incidents`） | 查詢已審核之歷史異常紀錄（不含草稿／停用／已過時） |

### 2.3 自我檢查與接上 AI 客戶端

```powershell
# 1. 自我檢查目前資安設定與開放的工具清單（輸出至 stderr）
dotnet run --project src/LogTrace.Mcp.Server -- --data-root D:/temp/lt --self-check
```

若要將核准的本機 AI 客戶端接上 `LogTrace.Mcp.Server`，可參考範例檔 [docs/examples/ai-client-mcp.example.json](examples/ai-client-mcp.example.json)，將 `command` 與 `--data-root` 改為本機實際位置（請勿將含真實路徑的設定檔提交到 GitHub）。

---

## 3. MCP Client：讓 LogTrace 安全呼叫核准的本機 MCP Server

### 3.1 設定檔位置（不進 repo）

範例樣板見 [docs/examples/mcp-servers.example.json](examples/mcp-servers.example.json)。實際使用時請複製到本機設定資料夾（例如 `%LOCALAPPDATA%\LogTrace\mcp-servers.json` 或測試用的 `--data-root` 下），修改為實際路徑後再將 `enabled` 設為 `true`。找不到設定檔時會自動優雅降級，不影響 LogTrace 既有功能。

### 3.2 MCP Client 強制資安守門

1. **僅允許本機 stdio**：設定檔中若出現 `http`、`https`、`sse`、`ws` 或網址形式之 `command`，驗證階段立即拒絕（ADR-0001、ADR-0009）。
2. **禁止直接啟動 Shell 解譯器**：預設封鎖 `cmd`、`powershell`、`pwsh`、`bash`、`sh`、`wscript`、`mshta` 等解譯器，且以 `UseShellExecute = false` 與 `ArgumentList` 傳遞參數，防止命令注入。
3. **可執行檔目錄白名單（`allowedExecutableRoots`）**：若設定，所有 MCP Server 可執行檔都必須位於核准目錄內。
4. **工具白名單與強制唯讀**：呼叫前先取得遠端 `tools/list`，若工具不在 `allowedTools` 內，或未宣告 `readOnlyHint: true` 且 `destructiveHint: false`（在 `allowNonReadOnlyTools: false` 預設下），一律阻擋並寫入稽核紀錄。
5. **送出參數個資遮罩（`sanitizeOutboundArguments: true`）**：送出工具參數前自動遞迴套用 `TextMasker`，避免手機號碼等個資意外外送。
6. **逾時、大小上限與行程樹清理**：強制呼叫逾時與回應位元組上限，關閉時終止整個子行程樹，不殘留背景行程。

### 3.3 驗證 MCP Client 設定檔

```powershell
dotnet run --project src/LogTrace.Mcp.Server -- --client-check D:/temp/lt/mcp-servers.json
```
