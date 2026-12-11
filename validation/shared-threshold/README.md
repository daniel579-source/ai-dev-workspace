# 多廠共用的現象相似度門檻情境集（#169，ADR-0023 第 3 點補充 8）

**本資料夾的內容全部是虛構的**（範例／虛構：廠名、現象描述都由開發者編寫），不來自任何真實設備、LOG、規格書或異常紀錄。

- `scenarios.json`：3 個虛構廠（甲、乙、丙）、48 筆現象。14 種異常由 3 個廠各用不同說法描述（同義詞、口語、日式用語），另有 6 筆用詞相近但不同的異常作為干擾。刻意不寫警報代碼，只量現象相似度。
- 量測程式：`tools/LogTrace.Measure` 的 `--shared-threshold`，使用產品的 `OllamaEmbedder`（bge-m3）與 `SharedIncidents.FindGroups`。執行方式見 `validation/README.md`；結果在 `validation/results/shared-threshold-169-dev-pc.md`。
