using System.Text;
using System.Text.Json.Nodes;

namespace TechValidation.LlmQuery;

/// <summary>提示詞與 JSON schema（ADR-0013 第 5 點：LLM 只把句子轉成搜尋條件，條件顯示在畫面上讓工程師修改）。</summary>
public static class Prompt
{
    public static readonly string[] Modules = ["EXE", "PLC", "Server"];
    public static readonly string[] Levels = ["ERROR", "WARN", "INFO", "DEBUG"];

    /// <summary>解析欄位的種類與說明（LogTrace.Engine.Parsing.FieldKinds 的子集）。</summary>
    public static readonly (string Kind, string Description)[] Kinds =
    [
        ("conv", "Conv（輸送設備）編號，例如 1203、A-12"),
        ("vehicle", "搬送機編號，例如 SSCA01、SRCA02"),
        ("rm", "RM（堆高起重機）編號，例如 RM01"),
        ("elevator", "電梯編號，例如 EV01"),
        ("eq", "EQ（其他公司的設備）編號，例如 9001"),
        ("fireDoor", "防火門編號，例如 FD03"),
        ("command", "命令編號，例如 CMD-0042"),
        ("pallet", "棧板編號，例如 PLT00123"),
        ("bin", "桶編號，例如 BIN0456"),
        ("storage", "儲位編號（7 碼數字），例如 0201503"),
        ("signal", "訊號名稱，例如 X0103"),
        ("alarmCode", "警報代碼，例如 E-501"),
        ("bcr", "條碼讀取器名稱，例如 BCR01"),
        ("barcode", "條碼內容，例如 BC778812"),
        ("scale", "磅秤編號，例如 SC01"),
    ];

    public static string System(string caseDate)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你負責把倉儲設備 LOG 回溯工具使用者的問題，轉成搜尋條件。只輸出一個 JSON 物件，不要任何說明。");
        sb.AppendLine($"案件日期是 {caseDate}，時間一律寫成 \"{caseDate}THH:mm:ss\"（當地時間）。");
        sb.AppendLine("JSON 的欄位（沒有提到的欄位不要寫）：");
        sb.AppendLine("- allOf：每一個都要出現的關鍵字（字串陣列）。「而且」「同時」「有」的關鍵字放這裡。");
        sb.AppendLine("- anyOf：出現其中一個就可以的關鍵字（字串陣列）。「或」「其中之一」放這裡。");
        sb.AppendLine("- noneOf：不能出現的關鍵字（字串陣列）。「不要」「排除」「不包含」「不是」放這裡。");
        sb.AppendLine("- from、to：時間區間的起點與終點。「A 到 B」寫 from=A、to=B；「A 以後」只寫 from；「A 以前」只寫 to。");
        sb.AppendLine($"- modules：模組，只能是 {string.Join("、", Modules)}。");
        sb.AppendLine($"- levels：等級，只能是 {string.Join("、", Levels)}。");
        sb.AppendLine("- fields：設備與資料的編號，陣列的每一項是 {\"kind\": 種類, \"value\": 編號}。種類只能是：");
        foreach (var (kind, desc) in Kinds) sb.AppendLine($"  - {kind}：{desc}");
        sb.AppendLine("規則：");
        sb.AppendLine("1. 編號一律放 fields，不要放進關鍵字。關鍵字照使用者的原文寫，不要翻譯、不要自己加同義詞。");
        sb.AppendLine("2. 問題如果不是在找 LOG 事件（例如問原因、怎麼處理、是不是壞了、要寫報告、問目前的數量），只輸出 {\"unsupported\": true}，不要編造條件。");
        return sb.ToString();
    }

    /// <summary>混合做法的系統提示詞：時間與編號已由程式換成佔位符，LLM 只處理關鍵字、模組、等級與 unsupported。</summary>
    public static string HybridSystem(bool expand = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你負責把倉儲設備 LOG 回溯工具使用者的問題，轉成搜尋條件。只輸出一個 JSON 物件，不要任何說明。");
        sb.AppendLine($"問題中的 {Rules.TimeMark} 與 {Rules.IdMark} 是程式已經處理好的時間與設備編號，不要放進任何欄位。");
        sb.AppendLine("JSON 的欄位（問題沒有明確提到的欄位不要寫；什麼都沒有就輸出 {}）：");
        sb.AppendLine("- allOf：每一個都要出現的關鍵字（字串陣列）。「而且」「同時」「有」的關鍵字放這裡。");
        sb.AppendLine(expand ? "- anyOf：出現其中一個就可以的關鍵字（字串陣列）。用「或」「或是」「其中之一」連接的字一律放這裡，不要放 allOf。" : "- anyOf：出現其中一個就可以的關鍵字（字串陣列）。「或」「其中之一」放這裡。");
        sb.AppendLine(expand ? "- noneOf：不能出現的關鍵字（字串陣列）。問題用「不要」「排除」「不包含」「不是」「沒有」表示，這些詞本身不是關鍵字，也不要放進 anyOf。" : "- noneOf：不能出現的關鍵字（字串陣列）。問題用「不要」「排除」「不包含」「不是」表示，這些詞本身不是關鍵字。");
        sb.AppendLine($"- modules：問題中有寫出模組名稱（{string.Join("、", Modules)}）時，只寫出現的那幾個；沒寫就不要這個欄位。");
        sb.AppendLine($"- levels：問題中有寫出等級（{string.Join("、", Levels)}）時，只寫出現的那幾個；沒寫就不要這個欄位。");
        if (expand)
            sb.AppendLine("- expansions：使用者的說法在 LOG 中可能的其他寫法（英文、縮寫、同義詞），字串陣列，最多 5 個；想不到就不要這個欄位。程式會到案件的 LOG 確認，只把實際出現的字當作建議給工程師。");
        sb.AppendLine("規則：");
        sb.AppendLine("1. 關鍵字照使用者的原文抄寫，不要翻譯、不要自己加同義詞；模組與等級的名稱不要放進關鍵字。「事件」「紀錄」「訊息」這類一般用語不是關鍵字。");
        sb.AppendLine("2. 只要是在找某些設備、某段時間或某些關鍵字的 LOG 事件，就照上面轉換。");
        if (expand)
        {
            sb.AppendLine($"   問某個{Rules.IdMark}什麼時候發生、經過哪裡、完整過程、做了什麼，也是在找 LOG 事件，不是 unsupported；沒有關鍵字就輸出 {{}}。");
            sb.AppendLine("   「做了什麼」「經過」「過程」「什麼時候」這類問法，以及時間的說法（例如「三點到四點」），都不是關鍵字。");
        }
        sb.AppendLine("3. 問題如果不是在找 LOG 事件（例如問原因、怎麼處理、是不是壞了、要寫報告、問目前的數量），只輸出 {\"unsupported\": true}，不要編造條件。");
        return sb.ToString();
    }

    /// <summary>--two-step 第二次呼叫：只問延伸詞（查詢條件的呼叫不變）。</summary>
    public const string ExpandSystem =
        "你負責提出倉儲設備 LOG 中可能的其他寫法。使用者會給你搜尋關鍵字；LOG 大多用英文寫。" +
        "列出這些關鍵字在 LOG 中可能出現的英文寫法、縮寫或同義詞，合計最多 5 個，不要重複使用者給的字。" +
        "程式會到案件的 LOG 確認，只把實際出現的字當作建議給工程師。只輸出一個 JSON 物件 {\"expansions\": [...]}，不要任何說明。";

    /// <summary>第二次呼叫的使用者訊息。</summary>
    public static string ExpandInput(IEnumerable<string> keywords) => "關鍵字：" + string.Join("、", keywords);

    /// <summary>第二次呼叫的範例（範例／虛構，不用測試題的字）。</summary>
    public static readonly (string Question, string Answer)[] ExpandExamples =
    [
        (ExpandInput(["卡料"]), "{\"expansions\": [\"jam\", \"jammed\", \"material jam\"]}"),
        (ExpandInput(["重啟"]), "{\"expansions\": [\"restart\", \"reboot\"]}"),
        (ExpandInput(["鎖定", "lock"]), "{\"expansions\": [\"locked\", \"locking\"]}"),
        (ExpandInput(["login"]), "{\"expansions\": [\"log in\", \"logon\", \"sign in\"]}"),
    ];

    /// <summary>混合做法的 JSON schema：關鍵字三框、模組、等級，或 {"unsupported": true}。</summary>
    public static string HybridSchema(bool expand = false)
    {
        JsonObject StrArray() => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } };
        JsonObject EnumArray(IEnumerable<string> values) =>
            new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) } };
        // 第六輪：限制解碼依宣告順序產生屬性，選填的屬性一旦跳過就不能再寫（第四、五輪 schema 模式寫了 modules 之後從沒出現關鍵字欄位）。
        // --expand 把 modules、levels 排在前面；但先寫關鍵字的題目反過來會漏掉 modules。全部設為必填試過（前 6 題全錯，模型硬填欄位），已撤回。
        var properties = expand
            ? new JsonObject
            {
                ["modules"] = EnumArray(Modules), ["levels"] = EnumArray(Levels),
                ["allOf"] = StrArray(), ["anyOf"] = StrArray(), ["noneOf"] = StrArray(),
                ["expansions"] = StrArray(),
            }
            : new JsonObject
            {
                ["allOf"] = StrArray(), ["anyOf"] = StrArray(), ["noneOf"] = StrArray(),
                ["modules"] = EnumArray(Modules), ["levels"] = EnumArray(Levels),
            };
        var query = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false,
        };
        var unsupported = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["unsupported"] = new JsonObject { ["type"] = "boolean", ["const"] = true } },
            ["required"] = new JsonArray("unsupported"),
            ["additionalProperties"] = false,
        };
        return new JsonObject { ["anyOf"] = new JsonArray(unsupported, query) }.ToJsonString();
    }

    public static string Answer(JsonNode? expect) =>
        expect is JsonValue v && v.TryGetValue<string>(out var s) && s == "unsupported" ? "{\"unsupported\": true}"
        : expect!.ToJsonString(new global::System.Text.Json.JsonSerializerOptions { Encoder = global::System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }); // 中文不跳脫，否則模型會照抄跳脫碼

    /// <summary>以模型的對話格式組出提示詞（few-shot 範例當作前面的對話）。</summary>
    public static string Build(ModelFamily family, string system, IReadOnlyList<(string Question, string Answer)> examples, string question)
    {
        var sb = new StringBuilder();
        switch (family)
        {
            case ModelFamily.Phi:
                sb.Append($"<|system|>{system}<|end|>");
                foreach (var (q, a) in examples) sb.Append($"<|user|>{q}<|end|><|assistant|>{a}<|end|>");
                sb.Append($"<|user|>{question}<|end|><|assistant|>");
                break;
            case ModelFamily.Qwen:
                sb.Append($"<|im_start|>system\n{system}<|im_end|>\n");
                foreach (var (q, a) in examples)
                    sb.Append($"<|im_start|>user\n{q}<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n{a}<|im_end|>\n");
                // 不使用思考模式：直接給空的 <think> 區塊（Qwen3 的 enable_thinking=false 寫法）
                sb.Append($"<|im_start|>user\n{question}<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n");
                break;
        }
        return sb.ToString();
    }

    /// <summary>限制輸出的 JSON schema（guidance）：搜尋條件或 {"unsupported": true}。</summary>
    public static string Schema(string caseDate)
    {
        JsonObject StrArray() => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } };
        JsonObject EnumArray(IEnumerable<string> values) =>
            new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) } };
        var time = new JsonObject { ["type"] = "string", ["pattern"] = $"^{caseDate}T[0-2][0-9]:[0-5][0-9]:[0-5][0-9]$" };
        var query = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["allOf"] = StrArray(), ["anyOf"] = StrArray(), ["noneOf"] = StrArray(),
                ["from"] = time.DeepClone(), ["to"] = time.DeepClone(),
                ["modules"] = EnumArray(Modules), ["levels"] = EnumArray(Levels),
                ["fields"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(Kinds.Select(k => (JsonNode)k.Kind).ToArray()) },
                            ["value"] = new JsonObject { ["type"] = "string" },
                        },
                        ["required"] = new JsonArray("kind", "value"),
                        ["additionalProperties"] = false,
                    },
                },
            },
            ["additionalProperties"] = false,
        };
        var unsupported = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["unsupported"] = new JsonObject { ["type"] = "boolean", ["const"] = true } },
            ["required"] = new JsonArray("unsupported"),
            ["additionalProperties"] = false,
        };
        return new JsonObject { ["anyOf"] = new JsonArray(unsupported, query) }.ToJsonString();
    }
}

public enum ModelFamily { Phi, Qwen }
