# 本機 LLM：自然語言轉搜尋條件（#55，ADR-0013）

- 量測：2026-11-28 02:16，開發電腦（16 執行緒），裝置 CPU，ONNX Runtime GenAI 0.20.0，貪婪解碼。
- 題目：虛構；可轉換 50 題、不能轉換（應回答 unsupported）6 題；有範例時附 12 個不在測試題中的範例（`llm-query/questions.json`）。
- **注意**：第六輪：依序為第五輪（基準）、r6a 提示詞加「延伸詞只能放原文沒有的字」（已撤回）、r6b schema 屬性順序改為 modules、levels 在前（只重跑 schema 限制，只用提示詞與第五輪相同）。量測時 CPU 負載不同，速度數字不能比較；正確率不受影響（貪婪解碼）
- 第三輪：LLM 另外輸出延伸詞；「完全正確」為程式檢查後（關鍵字、模組、等級必須在問題原文出現；單一 anyOf 改為 allOf），括號內另列檢查前；延伸詞到虛構案件 LOG（`llm-query/case-log.json`）部分比對，有出現才算建議。
- 混合做法：時間與設備編號由規則抽出並換成佔位符，LLM 只處理關鍵字、模組、等級與 unsupported；from、to、fields 是規則的結果（模型回答 unsupported 時整題算 unsupported）。
- 「完全正確」：關鍵字三框、時間起訖、模組、等級、解析欄位、unsupported 全部與預期相同（關鍵字不分大小寫、不計順序）。

## 正確率

| 模型 | 組合 | 完全正確（可轉換 50） | 不能轉換時回答 unsupported（6） | 可轉換卻回答 unsupported | 輸出不是有效 JSON | allOf | anyOf | noneOf | from | to | modules | levels | fields |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| Qwen3-4B | 只用提示詞／有範例 | 80%（40；檢查前 25） | 6／6 | 2 | 0 | 92% | 98% | 94% | 98% | 98% | 98% | 96% | 96% |
| Qwen3-4B | schema 限制／有範例 | 76%（38；檢查前 24） | 6／6 | 2 | 0 | 92% | 98% | 90% | 98% | 98% | 98% | 96% | 96% |
| Qwen3-4B | 只用提示詞／有範例 | 72%（36；檢查前 28） | 6／6 | 5 | 0 | 90% | 98% | 94% | 98% | 98% | 96% | 94% | 90% |
| Qwen3-4B | schema 限制／有範例 | 68%（34；檢查前 26） | 6／6 | 5 | 0 | 88% | 98% | 90% | 98% | 98% | 98% | 94% | 90% |
| Qwen3-4B | schema 限制／有範例 | 72%（36；檢查前 21） | 6／6 | 2 | 0 | 92% | 96% | 92% | 98% | 98% | 90% | 90% | 96% |

各部分的比例只算可轉換的 50 題。

## 延伸詞建議

| 模型 | 組合 | 有預期用語的題目：建議中有正確用語 | 建議中正確的比例 | 每題平均建議數（有預期用語的題目） | 每題平均建議數（其他題目） | 延伸詞被案件 LOG 擋掉的比例 | 模組／等級提示次數 |
|---|---|---|---|---|---|---|---|
| Qwen3-4B | 只用提示詞／有範例 | － | － | － | 0.0 | 75% | 3 |
| Qwen3-4B | schema 限制／有範例 | － | － | － | 0.1 | 67% | 3 |
| Qwen3-4B | 只用提示詞／有範例 | － | － | － | 0.0 | 75% | 4 |
| Qwen3-4B | schema 限制／有範例 | － | － | － | 0.1 | 57% | 4 |
| Qwen3-4B | schema 限制／有範例 | － | － | － | 0.1 | 81% | 6 |

延伸詞被擋掉：模型提出、但案件 LOG 中沒有出現（或與原文關鍵字相同）的字，不顯示給工程師。

## 速度與記憶體

| 模型 | 載入（秒） | 峰值記憶體（MB） | 組合 | 提示詞 token（中位數） | 第一個 token（秒，中位數） | 每題總時間（秒，中位數／最大） | 產生速度（token/秒，中位數） |
|---|---|---|---|---|---|---|---|
| Qwen3-4B | 4.1 | 4,615 | 只用提示詞／有範例 | 985 | 76.10 | 82.3／92.8 | 1.3 |
| Qwen3-4B | 4.1 | 4,615 | schema 限制／有範例 | 985 | 76.17 | 84.1／96.7 | 1.3 |
| Qwen3-4B | 4.3 | 4,679 | 只用提示詞／有範例 | 1,024 | 19.01 | 20.6／22.7 | 6.1 |
| Qwen3-4B | 4.3 | 4,679 | schema 限制／有範例 | 1,024 | 80.60 | 86.7／102.3 | 1.2 |
| Qwen3-4B | 6.5 | 4,610 | schema 限制／有範例 | 985 | 76.94 | 86.7／98.7 | 1.2 |

## 錯誤的題目

- **Qwen3-4B／只用提示詞／有範例**：q03（unsupported、from、to、fields）；q08（unsupported、fields）；q16（allOf、levels）；q19（allOf）；q21（noneOf）；q34（noneOf）；q35（allOf）；q39（modules）；q45（allOf、anyOf）；q47（noneOf、levels）
- **Qwen3-4B／schema 限制／有範例**：q03（unsupported、from、to、fields）；q06（noneOf）；q08（unsupported、fields）；q16（allOf、levels）；q19（allOf）；q21（noneOf）；q34（noneOf）；q35（allOf）；q39（modules）；q44（noneOf）；q45（allOf、anyOf）；q47（noneOf、levels）
- **Qwen3-4B／只用提示詞／有範例**：q03（unsupported、from、to、fields）；q08（unsupported、fields）；q10（unsupported、fields）；q16（allOf、levels）；q19（allOf）；q21（noneOf）；q28（unsupported、fields）；q32（unsupported、fields）；q34（noneOf）；q35（allOf）；q39（modules）；q44（allOf、levels）；q45（allOf、anyOf、modules）；q47（noneOf、levels）
- **Qwen3-4B／schema 限制／有範例**：q03（unsupported、from、to、fields）；q06（noneOf）；q08（unsupported、fields）；q10（unsupported、fields）；q16（allOf、levels）；q19（allOf）；q21（noneOf）；q26（allOf、noneOf）；q28（unsupported、fields）；q32（unsupported、fields）；q34（noneOf）；q35（allOf）；q39（modules）；q44（allOf、levels）；q45（allOf、anyOf）；q47（noneOf、levels）
- **Qwen3-4B／schema 限制／有範例**：q03（unsupported、from、to、fields）；q08（unsupported、fields）；q11（anyOf、modules）；q16（allOf、levels）；q19（allOf）；q21（noneOf）；q26（modules、levels）；q30（levels）；q34（noneOf、levels）；q35（allOf）；q39（modules）；q43（noneOf、modules）；q45（allOf、anyOf、modules）；q47（noneOf、levels）
