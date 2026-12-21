using System.Text;
using System.Text.Json;
using LogTrace.Engine.Cases;
using LogTrace.Engine.Events;
using LogTrace.Engine.Incidents;
using LogTrace.Engine.Knowledge;
using LogTrace.Engine.Plants;
using LogTrace.Mcp.Protocol;
using LogTrace.Mcp.Security;
using LogTrace.Mcp.Server;

namespace LogTrace.Mcp.Tests;

/// <summary>
/// MCP Server 協定與資安防線測試（全數使用虛構測試資料，ADR-0009、ADR-0033）。
/// </summary>
public sealed class McpServerSecurityTests : IDisposable
{
    readonly string _tempRoot;
    readonly string _casesRoot;
    readonly string _plantsRoot;
    readonly string _auditPath;
    const string SyntheticPlantName = "虛構測試廠";
    const string SyntheticCaseName = "虛構案件A";
    const string SyntheticPhone = "0912-345-678";
    const string MaskedPhone = "09xx-xxx-xxx";

    public McpServerSecurityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "LogTraceMcpTests_" + Guid.NewGuid().ToString("N")[..8]);
        _casesRoot = Path.Combine(_tempRoot, "Cases");
        _plantsRoot = Path.Combine(_tempRoot, "Plants");
        _auditPath = Path.Combine(_tempRoot, "mcp-audit.jsonl");
        Directory.CreateDirectory(_casesRoot);
        Directory.CreateDirectory(_plantsRoot);
        SeedSyntheticData();
    }

    void SeedSyntheticData()
    {
        var plantDoc = new PlantConfigDocument
        {
            Plant = SyntheticPlantName,
            Revision = 1,
            Layout = new LayoutSection
            {
                Elements =
                [
                    new LayoutElement { Id = "conv-1", Type = LayoutElementType.Conv, Name = "入庫站 A-01", Aliases = ["A-01"] },
                    new LayoutElement { Id = "stv-1", Type = LayoutElementType.Vehicle, Name = "搬運車 STVA01", Aliases = ["STVA01"] },
                ],
            },
        };
        var plantPath = Path.Combine(_plantsRoot, "synthetic-plant.json");
        PlantConfigFile.Save(plantDoc, plantPath);

        // 虛構知識庫（*.kb.csv）
        var kbPath = KnowledgeBase.PathBeside(plantPath);
        File.WriteAllText(kbPath,
            "代碼,說明,處置,出處\n" +
            "E101,虛構感測器逾時,請檢查虛構光電開關清潔度,虛構手冊 p.12\n",
            new UTF8Encoding(false));

        // 虛構異常紀錄：1 筆已審核、1 筆草稿、1 筆停用、1 筆已過時
        var incStore = new IncidentStore(IncidentStore.FolderBeside(plantPath));
        var now = DateTimeOffset.UtcNow;

        var reviewedContent = new IncidentContent
        {
            Symptom = $"虛構異常現象，聯絡電話 {SyntheticPhone}",
            AlarmCodes = ["E101"],
            Devices = ["A-01"],
            Cause = "虛構感測器髒污",
            Disposal = "清潔感測器後復歸",
            Executor = "限工程師",
            Result = "已恢復正常",
            Events = [new IncidentEvent(1, "PLC/20300107/20300107/PLC/PLCLOG.txt#1", "2030-01-07 08:00:01", "PLC", $"聯絡 {SyntheticPhone}")],
        };
        var reviewed = new IncidentRecord
        {
            Id = "IR-20300107-080000-0001",
            Source = IncidentSource.Case,
            Status = IncidentStatus.Reviewed,
            Author = "engineer-a",
            CreatedAt = now,
            Versions = [new IncidentVersion(1, reviewedContent, [], "senior-b", now, [])],
        };
        incStore.Save(reviewed, null);

        var draft = IncidentWorkflow.Create(IncidentSource.Case, new IncidentContent
        {
            Symptom = "未審核草稿絕不應外流",
            AlarmCodes = ["E101"],
            Cause = "未確認猜測",
        }, "engineer-a", now, "IR-20300107-080000-0002");
        incStore.Save(draft, null);

        var disabled = reviewed with { Id = "IR-20300107-080000-0003", Status = IncidentStatus.Disabled, DisabledReason = "有誤" };
        incStore.Save(disabled, null);

        var obsolete = reviewed with { Id = "IR-20300107-080000-0004", Status = IncidentStatus.Obsolete, ObsoleteReason = "已過時" };
        incStore.Save(obsolete, null);

        // 虛構 LOG 檔（含電話號碼與基本事件）
        var logSource = Path.Combine(_tempRoot, "synthetic-logs", "20300107", "PLC-2030-01-07");
        Directory.CreateDirectory(logSource);
        var logText = string.Join("\r\n",
            $"2030-01-07 08:00:01.1000 | INFO | PLCLOG | [A-01][Station_Status_Change] => 在席 = ON 簡訊通知 {SyntheticPhone}",
            "2030-01-07 08:00:05.2000 | WARN | PLCLOG | [A-01] 命令 00012345 棧板命令 = 900000001 設備 STVA01",
            "2030-01-07 08:12:00.0000 | ERROR | PLCLOG | [A-01] 虛構警報 E101 發生",
            "2030-01-07 08:12:05.0000 | INFO | PLCLOG | [A-01][Station_Status_Change] => 在席 = OFF") + "\r\n";
        File.WriteAllText(Path.Combine(logSource, "PLCLOG.txt"), logText, new UTF8Encoding(false));

        var library = new CaseLibrary(_casesRoot);
        using var c = library.Create(SyntheticCaseName, plantDoc.ToPlantConfig(), plantDoc, plantPath);
        c.Import(Path.Combine(_tempRoot, "synthetic-logs"));
    }

    McpServerHost CreateHost(bool allowKnowledge = false, bool allowIncidents = false, int maxResults = 50, int maxResponseChars = 64_000)
    {
        var host = new McpServerHost(new McpServerSecurityOptions
        {
            CasesRoot = _casesRoot,
            PlantsRoot = _plantsRoot,
            AllowKnowledgeBase = allowKnowledge,
            AllowIncidents = allowIncidents,
            MaxResultsPerCall = maxResults,
            MaxResponseChars = maxResponseChars,
            AuditLogPath = _auditPath,
        });
        var init = host.HandleMessage("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
        Assert.NotNull(init);
        Assert.Null(init!.Error);
        return host;
    }

    static JsonDocument CallTool(McpServerHost host, string name, object? arguments = null)
    {
        var req = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new { name, arguments = arguments ?? new { } },
        });
        var resp = host.HandleMessage(req);
        Assert.NotNull(resp);
        Assert.Null(resp!.Error);
        var callResult = Assert.IsType<McpCallToolResult>(resp.Result);
        return JsonDocument.Parse(callResult.Content[0].Text);
    }

    [Fact]
    public void Protocol_RejectsInvalidJsonAndUninitializedCalls()
    {
        var host = new McpServerHost(new McpServerSecurityOptions { CasesRoot = _casesRoot, PlantsRoot = _plantsRoot });

        var parseErr = host.HandleMessage("{not-json");
        Assert.Equal(McpProtocol.ErrorCodes.ParseError, parseErr!.Error!.Code);

        var uninit = host.HandleMessage("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        Assert.Equal(McpProtocol.ErrorCodes.InvalidParams, uninit!.Error!.Code);

        var unknown = host.HandleMessage("""{"jsonrpc":"2.0","id":2,"method":"nonexistent/method"}""");
        Assert.Equal(McpProtocol.ErrorCodes.MethodNotFound, unknown!.Error!.Code);
    }

    [Fact]
    public void Engine_OpenReadOnly_BlocksMutations()
    {
        var caseFolder = new CaseLibrary(_casesRoot).List().Single().Folder;
        using var ro = Case.OpenReadOnly(caseFolder);
        Assert.True(ro.IsReadOnly);
        Assert.True(ro.EventCount >= 4);
        Assert.Throws<InvalidOperationException>(() => ro.SetTimeCorrection(TimeCorrection.Create(TimeSpan.FromSeconds(5), [])));
        Assert.Throws<InvalidOperationException>(() => ro.ReparseFields([]));
        Assert.Throws<InvalidOperationException>(() => ro.DeleteIndex());
    }

    [Fact]
    public void Security_DefaultTools_HideConfidentialToolsAndNeverExposeUnmask()
    {
        var host = CreateHost(allowKnowledge: false, allowIncidents: false);
        var listResp = host.HandleMessage("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var list = Assert.IsType<McpListToolsResult>(listResp!.Result);

        var names = list.Tools.Select(t => t.Name).ToHashSet();
        Assert.Contains("list_cases", names);
        Assert.Contains("search_events", names);
        Assert.DoesNotContain("lookup_knowledge", names);
        Assert.DoesNotContain("search_incidents", names);
        Assert.DoesNotContain(names, n => n.Contains("unmask", StringComparison.OrdinalIgnoreCase));
        Assert.All(list.Tools, t =>
        {
            Assert.True(t.Annotations?.ReadOnlyHint);
            Assert.False(t.Annotations?.DestructiveHint);
        });

        // 即使直接呼叫被關閉的工具也會被資安政策封鎖
        using var kbDoc = CallTool(host, "lookup_knowledge", new { caseName = SyntheticCaseName, code = "E101" });
        Assert.True(kbDoc.RootElement.GetProperty("blockedBySecurityPolicy").GetBoolean());

        using var incDoc = CallTool(host, "search_incidents", new { caseName = SyntheticCaseName });
        Assert.True(incDoc.RootElement.GetProperty("blockedBySecurityPolicy").GetBoolean());
    }

    [Fact]
    public void Security_EnforcesPhoneMaskingAcrossSearchContextAndRawLines()
    {
        var host = CreateHost();

        using var searchDoc = CallTool(host, "search_events", new { caseName = SyntheticCaseName, allOf = "在席" });
        var searchJson = searchDoc.RootElement.GetRawText();
        Assert.DoesNotContain(SyntheticPhone, searchJson);
        Assert.Contains(MaskedPhone, searchJson);

        long firstSeq = searchDoc.RootElement.GetProperty("events")[0].GetProperty("sequence").GetInt64();
        using var ctxDoc = CallTool(host, "get_event_context", new
        {
            caseName = SyntheticCaseName,
            sequence = firstSeq,
            includeRawLines = true,
        });
        var ctxJson = ctxDoc.RootElement.GetRawText();
        Assert.DoesNotContain(SyntheticPhone, ctxJson);
        Assert.Contains(MaskedPhone, ctxJson);
        Assert.True(ctxDoc.RootElement.GetProperty("rawLines").GetProperty("piiMasked").GetBoolean());
    }

    [Fact]
    public void Security_RejectsPathTraversalAndDoesNotLeakHostPaths()
    {
        var host = CreateHost();

        using var listDoc = CallTool(host, "list_cases");
        Assert.DoesNotContain(_casesRoot, listDoc.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);

        foreach (var badName in new[] { "../Cases", @"C:\Windows", "a/b", @"a\b" })
        {
            using var doc = CallTool(host, "get_case_summary", new { caseName = badName });
            Assert.True(doc.RootElement.GetProperty("blockedBySecurityPolicy").GetBoolean());
        }
    }

    [Fact]
    public void Security_IncidentsOnlyReturnReviewedEffectiveVersionsAndMaskPii()
    {
        var host = CreateHost(allowKnowledge: true, allowIncidents: true);

        using var kbDoc = CallTool(host, "lookup_knowledge", new { caseName = SyntheticCaseName, code = "e101" });
        Assert.Equal(1, kbDoc.RootElement.GetProperty("returned").GetInt32());
        Assert.Equal("E101", kbDoc.RootElement.GetProperty("entries")[0].GetProperty("code").GetString());

        using var incDoc = CallTool(host, "search_incidents", new { caseName = SyntheticCaseName, alarmCode = "E101" });
        var json = incDoc.RootElement.GetRawText();
        Assert.Equal(1, incDoc.RootElement.GetProperty("returned").GetInt32());
        Assert.Equal("IR-20300107-080000-0001", incDoc.RootElement.GetProperty("records")[0].GetProperty("id").GetString());
        Assert.DoesNotContain("未審核草稿絕不應外流", json);
        Assert.DoesNotContain(SyntheticPhone, json);
        Assert.Contains(MaskedPhone, json);
    }

    [Fact]
    public void Security_EnforcesResultLimitAndResponseSizeAndSafeAuditLog()
    {
        var host = CreateHost(maxResults: 2, maxResponseChars: 64_000);
        using var doc = CallTool(host, "search_events", new { caseName = SyntheticCaseName, limit = 9999 });
        Assert.Equal(2, doc.RootElement.GetProperty("limit").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("returned").GetInt32());
        Assert.True(doc.RootElement.GetProperty("hasMore").GetBoolean());

        // 稽核紀錄有寫入，且不含任何真實/虛構個資或 LOG 原文
        Assert.True(File.Exists(_auditPath));
        var auditText = File.ReadAllText(_auditPath);
        Assert.Contains("search_events", auditText);
        Assert.DoesNotContain(SyntheticPhone, auditText);
        Assert.DoesNotContain("簡訊通知", auditText);

        // 回應大小上限守門
        var tinyHost = CreateHost(maxResults: 50, maxResponseChars: 2048);
        using var summary = CallTool(tinyHost, "get_case_summary", new { caseName = SyntheticCaseName });
        Assert.True(summary.RootElement.ValueKind == JsonValueKind.Object);
    }

    [Fact]
    public void Tools_CaseSummaryDetectsNoLogGapAndWorldStateWorksReadOnly()
    {
        var host = CreateHost();

        using var summary = CallTool(host, "get_case_summary", new { caseName = SyntheticCaseName });
        Assert.True(summary.RootElement.GetProperty("totalGapCount").GetInt32() >= 1);

        using var world = CallTool(host, "get_world_state", new { caseName = SyntheticCaseName });
        Assert.True(world.RootElement.GetProperty("sequence").GetInt64() >= 4);
        Assert.Contains("不等於因果", world.RootElement.GetProperty("notice").GetString());

        using var flow = CallTool(host, "compare_normal_flow", new { caseName = SyntheticCaseName });
        Assert.Contains("不代表已確認真因", flow.RootElement.GetProperty("notice").GetString());
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // 測試暫存目錄清理失敗不影響斷言
        }
    }
}
