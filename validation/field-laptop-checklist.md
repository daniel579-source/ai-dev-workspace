# 現場筆電的量測總清單（#47 A、E 類；#55）

把一次到現場筆電要做的量測集中在這裡：

| 部分 | 內容 | 依據 | 詳細步驟 |
|---|---|---|---|
| 一 | 升級機制的實機確認 | #47 E 類、ADR-0030 | 本文件第 2 節 |
| 二 | LogTrace 效能與手感 | #47 A 類、ADR-0007、ADR-0010、ADR-0011 | [`engineer-pc-checklist.md`](engineer-pc-checklist.md)，本文件第 3 節只列差異 |
| 三 | 本機 LLM 自然語言轉搜尋條件（**只量 CPU**） | #55、ADR-0013 第 8 點 | 本文件第 4 節 |

- 現場筆電：MSI Prestige 16 AI Evo B1MG（ADR-0013 第 8 點補充）。工程師電腦也是這個型號，所以 A 類也在這台做。
- 內顯與 NPU 這次**不量**（使用者決定 2026-11-30）。要量的話，得先決定改用哪一種 ONNX Runtime 套件，屬於技術選型。
- 所有測試資料都是**虛構**的，結果可以寫進 repo。不用真實 LOG；如果另外試了真實 LOG，只記秒數與筆數，不記內容（ADR-0009、CLAUDE.md 第 13 條）。
- 量測用的資料夾都和工程師自己的 `D:\LogTrace` 分開，不會動到工程師的案件與設定。

## 0. 準備（在開發電腦上）

### 0.1 要帶的檔案

全部放進一個資料夾，例如隨身碟上的 `field-kit\`，再整個複製到筆電的 `D:\field-kit\`。

| 放在 `field-kit\` 底下 | 來源（開發電腦） | 大小 | 用在 |
|---|---|---|---|
| `upgrade\LogTrace-0.19.0-win-x64.zip` | `publish\LogTrace-0.19.0-win-x64.zip`（含啟動程式的完整包） | 372 MB | 一 |
| `upgrade\LogTrace-0.20.0-app.zip` | `publish\LogTrace-0.20.0-app.zip`（程式包） | 64 MB | 一 |
| `upgrade\scenario-logs\` | `validation\knowledge-scenarios\logs\`（虛構，一天份、很小） | 60 KB | 一 |
| `perf-logs\` | `tv-data\logs`（虛構，`20300107`～`20300113`） | 3.5 GB | 二 |
| （選用）`perf-1500\` | 見 `engineer-pc-checklist.md` 第 0 節的產生指令 | 1.5 GB | 二 |
| `tv-uispike.zip` | `tv-data\tv-uispike.zip` | 59 MB | 二 |
| `LlmQuery\` | 下面 0.2 發佈的量測程式（免安裝） | 129 MB | 三 |
| `llm-query\` | `validation\llm-query\`（虛構題目與虛構案件 LOG） | 64 KB | 三 |
| `models\qwen3-4b-cpu-int4\` | `D:\_case\models\qwen3-4b-cpu-int4\`（ADR-0013；來源見 `validation/README.md`） | 2.7 GB | 三 |
| `baseline\` | `validation\results\llm-query-55-r6-main-dev-pc.md`、`-r6-holdout4-`、`-r7-words-`、`-r7-words2-` 四個 md，以及每題輸出的 JSON：`llm-query-55-r5-main-qwen-dev-pc.json`、`-r5-holdout4-`、`-r7-words-`、`-r7-words2-qwen-dev-pc.json`（r6 報告第 1 列「只用提示詞」就是第五輪的結果） | 小 | 三（對照） |

合計約 7 GB。筆電要有約 **35 GB** 可用空間：A 類約 25 GB，加上這些檔案與 LLM 結果。

- 這次升級測試是從 0.19.0 升到 0.20.0，用的就是開發電腦實測過的那一組包（ADR-0030 第 8 點）。0.19.0 主程式帶的 .NET 執行環境 10.0.13 有已知弱點（CVE-2026-111497），但筆電離線、0.19.0 只在測試資料夾裡開幾分鐘，升級後就換成 10.0.15；測完可以整個刪除。
- 一 做完以後，二 直接用升級後的程式，所以**不用另外帶 0.20.0 的完整包**。

### 0.2 發佈 LLM 量測程式（免安裝）

量測程式的專案設定是 `SelfContained=false`，筆電沒有 .NET，所以發佈時要加上 `--self-contained`：

```powershell
cd validation
dotnet publish src/TechValidation.LlmQuery -c Release --self-contained true -o <field-kit>\LlmQuery
```

2026-11-30 在開發電腦確認過：發佈出來的執行檔可以在沒有 `dotnet run` 的情況下執行，規則檢查（`--check-rules --hybrid --family qwen --questions llm-query\questions-holdout4.json --examples llm-query\questions.json`）的結果是 25／25。同一天也以發佈版在開發電腦跑過第二批延伸詞題組（`questions-expand2.json`、`case-log2.json`，20 題）：每題的輸出（含第二次呼叫）與 `results/llm-query-55-r7-words2-qwen-dev-pc.json` **完全相同**，只有秒數不同（每題中位數 24.5 秒；當時為 26.1 秒）；完全正確 15／20、建議命中 11／20、無效 JSON 0、峰值記憶體約 4.5 GB。

## 1. 當天的順序

| 順序 | 做什麼 | 大約時間 | 要不要有人在旁邊 |
|---|---|---|---|
| 1 | 記錄電腦規格（`engineer-pc-checklist.md` 第 1 節） | 5 分鐘 | 要 |
| 2 | 一：升級（本文件第 2 節） | 20 分鐘 | 要 |
| 3 | 二：一天份匯入、搜尋、偏移量、手感（`engineer-pc-checklist.md` 第 3～6 節） | 30～40 分鐘 | 要 |
| 4 | 二：七天份匯入、熱快取搜尋（`engineer-pc-checklist.md` 第 7 節第 1～2 步） | 20～30 分鐘 | 前後要 |
| 5 | 重新開機，二：冷快取（`engineer-pc-checklist.md` 第 7 節第 3～5 步） | 10 分鐘 | 要 |
| 6 | 三：LLM 四個題組（本文件第 4 節） | 約 1 小時 | 不用，跑完再看 |
| 7 | 二：正規化（`engineer-pc-checklist.md` 第 9 節）；可攜性（第 8 節）需要第二台電腦，沒有就之後再做 | 10 分鐘 | 要 |
| 8 | 整理結果、清除量測資料（第 5、6 節） | 10 分鐘 | 要 |

全部都要**接電源**（筆電用電池時可能降頻），並記下電源模式。

## 2. 一：升級機制的實機確認（#47 E 類、ADR-0030）

開發電腦的實測紀錄見 ADR-0030 第 8 點。這裡在筆電上走一次同樣的流程，另外加上「放入壞掉的升級包」與「稍後」兩種情況。

用獨立的資料夾 `D:\LT-uptest\`，以 `--data-root` 指定資料位置。啟動程式會把命令列參數原樣交給主程式，所以不會用到工程師的 `D:\LogTrace`。

| 步驟 | 做法 | 預期結果（每項記「符合／不符合」，不符合時記下畫面文字或截圖） |
|---|---|---|
| E-1 首次安裝 | 把 `LogTrace-0.19.0-win-x64.zip` 解壓到 `D:\LT-uptest\`，得到 `D:\LT-uptest\Program\` | 有 `LogTrace.exe`、`launcher.json`、`app-0.19.0\`、`runtimes\webview2-157.0.4341.60\`、`updates\` |
| E-2 啟動舊版 | 在 PowerShell 執行 `D:\LT-uptest\Program\LogTrace.exe --data-root D:\LT-uptest\data` | LogTrace 開啟；`launcher.json` 指向 0.19.0 |
| E-3 3D 畫面 | 選單「版面」→「回放（Layout 為主）」 | Layout 面板可以顯示（沒有 Layout 時是空的場景也可以），沒有錯誤訊息。這一步確認從 `..\runtimes\` 載入 WebView2 |
| E-4 建立案件 | 建立案件「upg」（內建預設），匯入 `D:\field-kit\upgrade\scenario-logs\20300113`；搜尋 `卸貨`，記下筆數。然後關閉 LogTrace | 匯入成功 |
| E-5 壞掉的升級包 | 在 PowerShell 做一個截短的副本（只取前 10 MB）：<br>`$b = New-Object byte[] 10MB; $f = [IO.File]::OpenRead('D:\field-kit\upgrade\LogTrace-0.20.0-app.zip'); [void]$f.Read($b, 0, $b.Length); $f.Close(); [IO.File]::WriteAllBytes('D:\LT-uptest\Program\updates\LogTrace-0.20.0-app.zip', $b)`<br>再用 E-2 的指令啟動 | 不詢問升級，直接以 0.19.0 開啟；壞掉的包被移到 `updates\rejected\`，旁邊有說明原因的文字檔（記下原因文字） |
| E-6 清掉 | 關閉 LogTrace，刪除 `updates\rejected\` 裡的檔案 | — |
| E-7 稍後 | 把正確的 `LogTrace-0.20.0-app.zip` 複製到 `updates\`，用 E-2 的指令啟動，確認畫面按「否」（稍後） | 確認畫面顯示目前版本 0.19.0、新版本 0.20.0 與 0.20.0 的更新說明；按「否」後以 0.19.0 開啟，升級包還在 `updates\` |
| E-8 套用 | 關閉 LogTrace，用 E-2 的指令啟動，確認畫面按「是」。用碼表記錄從按「是」到 LogTrace 畫面出現的時間 | 出現只有說明文字與進度列的視窗；完成後開啟 LogTrace；多了 `app-0.20.0\`；`launcher.json` 指向 0.20.0；`updates\` 裡的升級包已刪除；`app-0.19.0\` 仍在 |
| E-9 新版本可以用 | 選單「視窗」（0.19.0 起就有）；「版面」→「回放（Layout 為主）」；開啟案件「upg」，搜尋 `卸貨` | 3D 畫面正常；案件可以開啟（如果案件清單標示「需要重建」，記下來並照提示重建）；筆數和 E-4 相同 |
| E-10 啟動程式替換 | 關閉 LogTrace，看 `Program\` 是否有 `LogTrace.old.exe`；再用 E-2 的指令啟動一次 | 第二次啟動不詢問升級；`LogTrace.old.exe` 被刪除 |
| E-11 防毒 | 整個過程中 | 沒有出現防毒或 Windows SmartScreen 的阻擋（IT 已表示不會阻擋，這裡是實機確認） |

**通過條件**：E-1～E-11 全部符合。任何一項不符合，記下畫面文字、`updates\rejected\` 的原因檔與資料夾內容，回來再分析。

做完以後，`D:\LT-uptest\Program\LogTrace.exe` 就是 0.20.0，二 直接用它。

## 3. 二：LogTrace 效能與手感（#47 A 類）

照 [`engineer-pc-checklist.md`](engineer-pc-checklist.md) 做，只有下面幾點不同：

- **第 0 節**：檔案已在 `D:\field-kit\`（`perf-logs\`、`perf-1500\`、`tv-uispike.zip`）。
- **第 2 節**：不用另外解壓發佈版，改用升級後的程式：

  ```powershell
  D:\LT-uptest\Program\LogTrace.exe --data-root D:\perf\lt
  ```

  LOG 的路徑改為 `D:\field-kit\perf-logs\`。
- **第 7 節**重新開機後，也用上面這行指令啟動。
- 結果照該清單最後的格式，填進本次的結果檔（第 5 節）。

**通過條件**照原清單：

- 一天份 2 分鐘內可以瀏覽；1.5 GB 在 3 分鐘內；一天份一般關鍵字搜尋 2 秒內；七天份冷快取第一次搜尋 10 秒內。
- 搜尋筆數與開發電腦的 `validation/results/search-21-dev-pc.md` **完全相同**（同一份虛構資料）。只要有一項不同，就要回來查原因。
- 事件清單手感每項記「順／可接受／不順」，只要有「不順」，就另開 ticket 討論（ADR-0007）。
- UiSpike 自我檢查：`nfkc_ok=true`、`fts5_trigram_ok=true`。

## 4. 三：本機 LLM（#55，只量 CPU）

量的是目前的候選設定：延伸詞模式、只用提示詞、延伸詞另外再問一次（兩次呼叫），Qwen3-4B，貪婪解碼（ADR-0013 第 8 點補充，2026-11-29 使用者決定）。四個題組都是虛構資料。

### 4.1 執行

在 PowerShell 進入 `D:\field-kit`（虛構案件 LOG 的預設路徑以目前資料夾為準），關掉其他程式，接電源：

```powershell
cd D:\field-kit
mkdir results
$exe = '.\LlmQuery\TechValidation.LlmQuery.exe'
$m = @('--expand', '--model', 'D:\field-kit\models\qwen3-4b-cpu-int4', '--family', 'qwen', '--name', 'Qwen3-4B', '--examples', 'llm-query\questions.json')

& $exe @m --questions llm-query\questions.json          --out results\llm-query-55-field-main-qwen-<電腦名稱>.json
& $exe @m --questions llm-query\questions-holdout4.json --out results\llm-query-55-field-holdout4-qwen-<電腦名稱>.json
& $exe @m --questions llm-query\questions-expand.json   --out results\llm-query-55-field-words-qwen-<電腦名稱>.json
& $exe @m --questions llm-query\questions-expand2.json  --case-log llm-query\case-log2.json --out results\llm-query-55-field-words2-qwen-<電腦名稱>.json
```

每個題組結束時會印出「已寫入 …；峰值記憶體 … MB」。四個合計約 126 題，在開發電腦上每題中位數約 26 秒，預計 1 小時左右。

全部跑完後各產生一份報告：

```powershell
foreach ($s in 'main', 'holdout4', 'words', 'words2') {
  & $exe --summarize "results\llm-query-55-field-$s-qwen-<電腦名稱>.json" --report "results\llm-query-55-field-$s-<電腦名稱>.md" --note "現場筆電，CPU，接電源"
}
```

### 4.2 對照開發電腦的數字

開發電腦的數字取自 `baseline\` 中的報告，都是「只用提示詞／有範例」那一列。兩次呼叫不影響查詢條件，所以 main 與 holdout4 沿用一次呼叫時的數字。

| 題組 | 完全正確 | 不能轉換時回答 unsupported | 輸出不是有效 JSON | 延伸詞建議命中 | 開發電腦報告 |
|---|---|---|---|---|---|
| main（`questions.json`） | 40／50 | 6／6 | 0 | — | `r6-main` 第 1 列 |
| holdout4（`questions-holdout4.json`） | 21／25 | 5／5 | 0 | — | `r6-holdout4` 第 1 列 |
| words（`questions-expand.json`） | 14／20 | — | 0 | 11／20 | `r7-words` 第 3 列 |
| words2（`questions-expand2.json`、`case-log2.json`） | 15／20 | — | 0 | 11／20 | `r7-words2` 第 2 列 |

### 4.3 記錄與判斷

每個題組記下：完全正確、unsupported、無效 JSON、延伸詞建議命中、載入秒數、峰值記憶體、每題總時間（中位數／最大）、第一個 token 的秒數、產生速度。

- **無效 JSON 必須是 0**。不是 0 時，依 ADR-0013 第 8 點，要考慮「無效時改用 schema 重問」。
- **正確率**：各題組的完全正確題數與第 4.2 節相同即通過，不逐題比對（使用者決定 2026-12-01；Jev 選 b，信心度 0.28）。題數不同時，再回來逐題查原因。
- **每題的時間是否可以接受，由使用者判斷**：開發電腦 CPU 每題中位數約 26 秒（兩次呼叫）。
- **LogTrace 開著時不另外再量**（使用者決定 2026-12-01；Jev 0.59）。
- 筆電的 32 GB 記憶體與內顯共用（ADR-0013 第 8 點），峰值記憶體要和 A 類七天份案件開著時的記憶體一起看。

## 5. 結果

- 結果檔：`validation/results/field-laptop-<電腦名稱>.md`。開頭寫日期、量測者、電腦規格（第 1 節）、電源模式、LogTrace 版本，接著分三段：
  - 一：E-1～E-11 的符合／不符合與備註，加上 E-8 的秒數。
  - 二：照 `engineer-pc-checklist.md` 最後的格式。
  - 三：第 4.3 節的數字，與第 4.2 節的開發電腦數字並列。
- 第 4 節產生的 `llm-query-55-field-*` JSON 與 md 一起放進 `validation/results/`。
- 結果交回後，由 Claude 更新 ADR-0007、ADR-0010、ADR-0011、ADR-0013、ADR-0030、`docs/architecture.md`、#47 與 #55。

## 6. 結束

以下資料夾可以整個刪除：`D:\LT-uptest`、`D:\perf`、`D:\field-kit`。工程師自己的 `D:\LogTrace` 沒有被用到。

## 7. 第二次（#238、ADR-0031 第 8 點）

第一次（2026-12-01）中途因記憶體用完而重新開機，結果見 `results/field-laptop-partial-2026-12-01.md`。ADR-0031 處理後，以現場腳本 `field-retest.ps1`（「執行現場重測.bat」，可續跑，結果在 `D:\field-kit\results-2\`）重測：

| 部分 | 內容 |
|---|---|
| 一 | E-7、E-8 重測，這次是 0.20.0 → 0.21.0（筆電上已是第一次升級後的 0.20.0）；E-9 新版可以用、E-11 防毒 |
| 二 | `LogTrace.Measure`（`tools/LogTrace.Measure/README.md`）自動量 ADR-0031 第 7 點，約 20 分鐘，期間不碰滑鼠與鍵盤 |
| 二 | 上次當機與筆數不同的搜尋：七天份第 1、2、6、7 項，一天份第 7 項；邊找邊顯示、取消、關閉時間；七天份事件清單手感 |
| 二 | 正規化與 UiSpike（上次沒做） |
| 三 | LLM 四個題組（上次沒做） |

- **腳本修正**：問 Y／N 前先請使用者點一下腳本視窗並按 Enter；升級確認畫面一律用滑鼠按。上次 E-7 的按鍵 Y 被升級確認畫面當成「是」。
- **要帶的檔案**（筆電上已有的 `perf-logs\`、`LlmQuery\`、`llm-query\`、`models\`、`tv-uispike.zip` 不用再帶）：`upgrade\LogTrace-0.21.0-app.zip`、`Measure\`（發佈的量測程式）、`field-retest.ps1`、`執行現場重測.bat`。
- D 槽要有約 35 GB 可用空間（七天份量測約 25 GB）；不夠時先刪除 `D:\perf\lt` 以外不需要的資料。

**結果（2026-12-02～03）**：`results/field-laptop-retest-2026-12-03.md`。ADR-0031 第 7 點全部通過；E-7、E-8 因確認畫面在前景時按了 Enter 而不採用，改在開發電腦重做並符合（#251 把預設按鈕改成「否」）；正規化、LLM 依使用者決定算通過；時間軸縮放另開 #252。

- **下次到現場前**：`tv-uispike.zip` 是 UiSpike 原始碼 commit 之前的舊版（時間軸 5～8 fps），要從 repo 的 `validation/src/TechValidation.UiSpike` 重新建置後再帶（#252）。
