using System.Globalization;
using System.Text;
using System.Text.Json;
using LogTrace.Engine.Incidents;
using LogTrace.Engine.Knowledge;
using LogTrace.Engine.Plants;

namespace LogTrace.Measure;

/// <summary>
/// 多廠共用的現象相似度門檻量測（#169，ADR-0023 第 3 點補充 8）。只用虛構情境集（validation/shared-threshold/scenarios.json），
/// 經本機 Ollama 的 bge-m3 產生向量，對每個門檻計算：
/// 跨廠、同設備種類的兩兩配對的精確率與召回率，以及 FindGroups 的分組結果（完整找到的異常數、混入其他異常的組數）。
/// 用法：LogTrace.Measure --shared-threshold &lt;scenarios.json&gt; --out &lt;結果 .md&gt;
/// </summary>
static class SharedThreshold
{
    sealed record Scenario(string Issue, string Type, string Plant, string Symptom);
    sealed record ScenarioFile(string Note, List<Scenario> Items);

    public static async Task<int> RunAsync(string scenarioPath, string output)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var file = JsonSerializer.Deserialize<ScenarioFile>(File.ReadAllText(scenarioPath), options) ?? throw new FormatException("情境集是空的");
        var embedder = new OllamaEmbedder();
        var status = await embedder.CheckAsync();
        if (!status.Available)
        {
            Console.WriteLine("向量服務不能用：" + status.Message);
            return 1;
        }

        // 每個虛構廠一個 PlantIncidents；設備編號依種類與廠名產生，讓 DeviceTypeOf 推得種類
        var t0 = new DateTimeOffset(2030, 1, 11, 9, 0, 0, TimeSpan.FromHours(8));
        var plants = file.Items.GroupBy(s => s.Plant).Select(g =>
        {
            var elements = new List<LayoutElement>
            {
                new() { Id = "RM-" + g.Key, Type = LayoutElementType.Rm },
                new() { Id = "STV-" + g.Key, Type = LayoutElementType.Vehicle },
            };
            var records = g.Select((s, i) => IncidentWorkflow.Approve(IncidentWorkflow.Create(IncidentSource.Maintenance, new IncidentContent
            {
                Symptom = s.Symptom,
                Devices = [s.Type + "-" + g.Key],
                Cause = "虛構",
                Disposal = "虛構",
                Executor = "虛構",
                Result = "虛構",
            }, "量測", t0, $"IR-{g.Key}-{i}"), "量測", t0.AddHours(1))).ToList();
            return new PlantIncidents(g.Key, g.Key + "廠（虛構）", records, elements);
        }).ToList();
        var items = SharedIncidents.Eligible(plants);
        var issueOf = items.ToDictionary(i => i.Record.Id, i => file.Items.First(s => s.Symptom == i.Version.Content.Symptom).Issue);
        var vectors = await embedder.EmbedAsync(items.Select(i => i.Version.Content.Symptom).ToList());

        // 應該成組的異常：同一個 issue 有至少 2 個廠
        var expected = items.GroupBy(i => issueOf[i.Record.Id]).Where(g => g.Select(i => i.PlantKey).Distinct().Count() >= 2).Select(g => g.Key).ToHashSet();

        var pairs = new List<(float Sim, bool Same)>();
        for (int a = 0; a < items.Count; a++)
            for (int b = a + 1; b < items.Count; b++)
                if (items[a].PlantKey != items[b].PlantKey && items[a].DeviceType == items[b].DeviceType)
                    pairs.Add((Vectors.Dot(vectors[a], vectors[b]), issueOf[items[a].Record.Id] == issueOf[items[b].Record.Id]));

        var md = new StringBuilder();
        md.AppendLine("# 多廠共用的現象相似度門檻量測（#169，虛構情境集）");
        md.AppendLine();
        md.AppendLine($"- 時間：{DateTime.Now:yyyy-MM-dd HH:mm}");
        md.AppendLine($"- 模型：{embedder.Model}（{status.Version}）");
        md.AppendLine($"- 情境集：{Path.GetFileName(scenarioPath)}，{items.Count} 筆紀錄、{plants.Count} 個虛構廠；應成組的異常 {expected.Count} 種");
        md.AppendLine($"- 跨廠同設備種類的配對 {pairs.Count} 對，其中同一種異常 {pairs.Count(p => p.Same)} 對");
        md.AppendLine($"- 同一種異常的相似度：最低 {pairs.Where(p => p.Same).Min(p => p.Sim):0.000}、中位數 {Median(pairs.Where(p => p.Same).Select(p => p.Sim)):0.000}");
        md.AppendLine($"- 不同異常的相似度：最高 {pairs.Where(p => !p.Same).Max(p => p.Sim):0.000}、中位數 {Median(pairs.Where(p => !p.Same).Select(p => p.Sim)):0.000}");
        md.AppendLine();
        md.AppendLine("| 門檻 | 配對精確率 | 配對召回率 | F1 | 候選組數 | 完整找到的異常 | 混入其他異常的組 |");
        md.AppendLine("|---|---|---|---|---|---|---|");
        for (var t = 0.50; t <= 0.951; t += 0.05)
        {
            int tp = pairs.Count(p => p.Same && p.Sim >= t), fp = pairs.Count(p => !p.Same && p.Sim >= t), fn = pairs.Count(p => p.Same && p.Sim < t);
            double precision = tp + fp == 0 ? 1 : (double)tp / (tp + fp), recall = (double)tp / (tp + fn);
            double f1 = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
            var groups = SharedIncidents.FindGroups(items, vectors, t);
            var mixed = groups.Count(g => g.Items.Select(i => issueOf[i.Record.Id]).Distinct().Count() > 1);
            var complete = expected.Count(issue => groups.Any(g =>
                g.Items.Select(i => issueOf[i.Record.Id]).Distinct().SequenceEqual([issue])
                && g.Items.Count == items.Count(i => issueOf[i.Record.Id] == issue)));
            md.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {t:0.00} | {precision:0.00} | {recall:0.00} | {f1:0.00} | {groups.Count} | {complete}/{expected.Count} | {mixed} |"));
        }
        md.AppendLine();
        md.AppendLine("## 比較：組內每一對都要達門檻（complete-linkage，未實作於程式，只在量測中比較）");
        md.AppendLine();
        md.AppendLine("| 門檻 | 候選組數 | 完整找到的異常 | 部分找到（純一種異常） | 混入其他異常的組 |");
        md.AppendLine("|---|---|---|---|---|");
        for (var t = 0.50; t <= 0.951; t += 0.05)
        {
            var groups = CompleteLinkage(items, vectors, t);
            var issues = groups.Select(g => g.Select(i => issueOf[items[i].Record.Id]).Distinct().ToList()).ToList();
            var mixed = issues.Count(x => x.Count > 1);
            var complete = expected.Count(issue => groups.Any(g => g.All(i => issueOf[items[i].Record.Id] == issue)
                && g.Count == items.Count(i => issueOf[i.Record.Id] == issue)));
            var partial = issues.Where(x => x.Count == 1).Select(x => x[0]).Distinct().Count() - complete;
            md.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {t:0.00} | {groups.Count} | {complete}/{expected.Count} | {partial} | {mixed} |"));
        }
        md.AppendLine();
        md.AppendLine("配對精確率與召回率只看現象相似度（情境集不寫警報代碼）；候選組依 FindGroups（相連的紀錄成為一組，所以一對誤連就會讓兩種異常併成一組）。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, md.ToString(), new UTF8Encoding(false));
        Console.WriteLine(md.ToString());
        return 0;
    }

    /// <summary>同設備種類內，每次合併「兩組間跨廠配對的最低相似度」最高的兩組，直到最低相似度低於門檻；留下至少 2 個廠的組。</summary>
    static List<List<int>> CompleteLinkage(IReadOnlyList<SharedCandidateItem> items, IReadOnlyList<float[]> vectors, double t)
    {
        var result = new List<List<int>>();
        foreach (var type in items.Select((item, i) => (item, i)).GroupBy(x => x.item.DeviceType))
        {
            var clusters = type.Select(x => new List<int> { x.i }).ToList();
            while (true)
            {
                (int A, int B, float Link) best = (-1, -1, float.MinValue);
                for (int a = 0; a < clusters.Count; a++)
                    for (int b = a + 1; b < clusters.Count; b++)
                    {
                        // 只看跨廠的配對；兩組之間沒有跨廠配對（同一個廠）時不合併
                        var cross = clusters[a].SelectMany(x => clusters[b].Where(y => items[x].PlantKey != items[y].PlantKey).Select(y => Vectors.Dot(vectors[x], vectors[y]))).ToList();
                        if (cross.Count == 0) continue;
                        var link = cross.Min();
                        if (link > best.Link) best = (a, b, link);
                    }
                if (best.A < 0 || best.Link < t) break;
                clusters[best.A].AddRange(clusters[best.B]);
                clusters.RemoveAt(best.B);
            }
            result.AddRange(clusters.Where(c => c.Select(i => items[i].PlantKey).Distinct().Count() >= 2));
        }
        return result;
    }

    static double Median(IEnumerable<float> values)
    {
        var v = values.Order().ToList();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2.0;
    }
}
