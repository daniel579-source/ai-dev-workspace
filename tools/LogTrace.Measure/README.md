# LogTrace.Measure：ADR-0031 第 7 點的量測（#238）

以虛構七天份資料（`tv-data\logs`，692 萬筆事件）量實際程式：

| 項目 | 目標 | 量法 |
|---|---|---|
| 開啟後的程式記憶體（private） | 2 GB 以內 | 開啟（第一次為匯入）、全文索引建好、斷開 UI Automation 10 秒後 |
| 搜尋期間記憶體增加 | 1 GB 以內 | 每 50 毫秒取 private 記憶體，峰值減去搜尋前 |
| 第一批搜尋結果出現 | 2 秒以內 | 不含畫面（`MainViewModel`，與實際程式同一套搜尋與畫面邏輯） |
| 畫面無回應 | 1 秒以內 | 每 50 毫秒對主視窗送空訊息（`SendMessageTimeout` WM_NULL），取最長的回應時間 |
| 方向鍵每一步 | 約 0.3 秒 | 點第一列後按 ↓ 30 次；每一步從按鍵到畫面執行緒處理完（不含實際繪出） |
| 時間軸拖曳每一步（總覽、細部，#252） | 最慢 0.1 秒以內 | 按住左鍵從左端 5% 拖到右端 5%，分 60 步直接移動滑鼠；每一步從移動到畫面執行緒處理完（含 15 毫秒等待，不含實際繪出）；拖曳前後讀「目前時刻」，沒有改變時算失敗 |
| 關閉視窗到程式結束 | 5 秒以內 | 對主視窗送 WM_CLOSE 到處理程序結束 |

搜尋：`engineer-pc-checklist.md` 第 4 步的第 1、2、6、7 項（上次現場筆電在 2、6、7 項記憶體用完）。

**量測方式的重點**：有 UI Automation 用戶端時，WPF 會替清單項目建立無障礙物件、每次整批更新清單都通知它（#238 量到每次多 3～4 秒），而且同一個處理程序釋放連線後仍可能繼續。所以準備（開啟案件、填搜尋條件、取得按鈕位置）交給另一個處理程序（`--ui-helper`，做完就結束），量測的處理程序完全不連 UI Automation，只以滑鼠與鍵盤操作。量測期間不要操作滑鼠與鍵盤。

空訊息量不到畫面執行緒在等待跨處理程序呼叫（例如 COM）的時間：那段期間 Windows 仍會替它處理送來的訊息。

## 執行

```powershell
LogTrace.Measure --app <LogTrace.exe> --data-root <量測用資料夾> --logs <虛構七天份 LOG> --out <結果 .md>
```

- `--data-root` 中還沒有案件時先匯入（約 5 分鐘，案件約 25 GB），之後重跑直接開啟第一個案件。
- `--app` 要指向主程式（例如 `Program\app-0.21.0\LogTrace.exe`），不是啟動程式：量測要直接取得主程式的處理程序。
- 結束碼：0 全部達標、3 有未達標、1 某個階段失敗、2 參數錯誤。`.log` 檔記錄過程。

開發電腦也可以用測試執行（`Category=Perf`，同一套程式碼）：

```powershell
$env:LOGTRACE_PERF7_SOURCE = 'D:\_case\tv-data\logs'; $env:LOGTRACE_PERF_WORK = 'D:\_case\tv-data\work'
dotnet test tests/LogTrace.App.SmokeTests --filter "FullyQualifiedName~MemoryResponsePerfTests"
```

## 發佈給現場筆電（免安裝）

```powershell
dotnet publish tools/LogTrace.Measure -c Release -r win-x64 --self-contained true -o <field-kit>\Measure
```
