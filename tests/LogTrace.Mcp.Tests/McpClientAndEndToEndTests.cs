using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogTrace.Engine.Cases;
using LogTrace.Engine.Plants;
using LogTrace.Mcp.Client;
using LogTrace.Mcp.Protocol;
using LogTrace.Mcp.Security;

namespace LogTrace.Mcp.Tests;

/// <summary>
/// MCP Client 資安守門與真實 stdio Server↔Client 端對端整合測試（僅使用虛構資料，ADR-0033）。
/// </summary>
public sealed class McpClientAndEndToEndTests : IDisposable
{
    readonly string _tempRoot;
    readonly string _casesRoot;
    readonly string _plantsRoot;
    const string SyntheticCaseName = "端對端虛構案件";
    const string SyntheticPhone = "0988-777-666";
    const string MaskedPhone = "09xx-xxx-xxx";

    public McpClientAndEndToEndTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "LogTraceMcpE2E_" + Guid.NewGuid().ToString("N")[..8]);
        _casesRoot = Path.Combine(_tempRoot, "Cases");
        _plantsRoot = Path.Combine(_tempRoot, "Plants");
        Directory.CreateDirectory(_casesRoot);
        Directory.CreateDirectory(_plantsRoot);

        var logSource = Path.Combine(_tempRoot, "logs", "20300108", "PLC-2030-01-08");
        Directory.CreateDirectory(logSource);
        File.WriteAllText(Path.Combine(logSource, "PLCLOG.txt"),
            $"2030-01-08 09:00:01.0000 | INFO | PLCLOG | [A-01] 端對端測試事件 聯絡 {SyntheticPhone}\r\n" +
            "2030-01-08 09:00:02.0000 | WARN | PLCLOG | [A-01] 命令 00099999 測試告警\r\n",
            new UTF8Encoding(false));

        var library = new CaseLibrary(_casesRoot);
        using var c = library.Create(SyntheticCaseName, PlantConfig.Default);
        c.Import(Path.Combine(_tempRoot, "logs"));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    [InlineData("sse")]
    [InlineData("websocket")]
    public void ClientConfig_RejectsNonStdioTransports(string transport)
    {
        var config = new McpClientConfig
        {
            Servers = [new McpServerEntry { Id = "bad", Transport = transport, Command = "LogTrace.Mcp.Server.exe" }],
        };
        Assert.Throws<McpSecurityException>(() => McpClientConfig.Validate(config));
    }

    [Theory]
    [InlineData("cmd.exe")]
    [InlineData("powershell.exe")]
    [InlineData("pwsh")]
    [InlineData("bash")]
    [InlineData("https://example.com/mcp")]
    public void ClientConfig_BlocksShellInterpretersAndUrlsByDefault(string command)
    {
        var config = new McpClientConfig
        {
            Servers = [new McpServerEntry { Id = "bad", Transport = "stdio", Command = command }],
        };
        Assert.Throws<McpSecurityException>(() => McpClientConfig.Validate(config));
    }

    [Fact]
    public void ClientConfig_EnforcesAllowedExecutableRoots()
    {
        var config = new McpClientConfig
        {
            AllowedExecutableRoots = [Path.Combine(_tempRoot, "Approved")],
            Servers =
            [
                new McpServerEntry
                {
                    Id = "unapproved",
                    Transport = "stdio",
                    Command = Path.Combine(_tempRoot, "Other", "tool.exe"),
                },
            ],
        };
        Assert.Throws<McpSecurityException>(() => McpClientConfig.Validate(config));
    }

    [Fact]
    public async Task ClientManager_GracefullyDegradesWhenConfigMissingOrDisabled()
    {
        await using var missing = McpClientManager.FromFile(Path.Combine(_tempRoot, "does-not-exist.json"));
        Assert.False(missing.HasEnabledServers);
        Assert.Empty(missing.GetStatuses());

        var disabledConfig = new McpClientConfig
        {
            Servers = [new McpServerEntry { Id = "s1", Command = "tool.exe", Enabled = false }],
        };
        await using var disabled = new McpClientManager(disabledConfig);
        Assert.False(disabled.HasEnabledServers);
        await Assert.ThrowsAsync<McpSecurityException>(() => disabled.GetOrConnectAsync("s1"));
    }

    [Fact]
    public async Task Client_BlocksNonReadOnlyToolsAndSanitizesOutboundArguments()
    {
        // 建立雙向記憶體管線模擬外部 MCP Server，檢查 Client 的防線
        using var c2sServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var c2sClient = new AnonymousPipeClientStream(PipeDirection.Out, c2sServer.ClientSafePipeHandle);
        using var s2cServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var s2cClient = new AnonymousPipeClientStream(PipeDirection.In, s2cServer.ClientSafePipeHandle);

        string? capturedArgs = null;

        var fakeServerTask = Task.Run(async () =>
        {
            var transport = new JsonRpcStdioTransport(c2sServer, s2cServer);
            while (await transport.ReadLineAsync() is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var method = doc.RootElement.GetProperty("method").GetString();
                if (!doc.RootElement.TryGetProperty("id", out var idEl)) continue;
                var idNode = JsonNode.Parse(idEl.GetRawText());

                if (method == "initialize")
                {
                    await transport.WriteAsync(JsonRpcResponse.Ok(idNode, new McpInitializeResult(
                        McpProtocol.LatestProtocolVersion,
                        new McpServerCapabilities(new McpToolsCapability()),
                        new McpImplementationInfo("fake-server", "0.1.0"))));
                }
                else if (method == "tools/list")
                {
                    var tools = new McpListToolsResult([
                        new McpToolDefinition("safe_read", "唯讀查詢", new JsonObject { ["type"] = "object" },
                            new McpToolAnnotations(ReadOnlyHint: true, DestructiveHint: false)),
                        new McpToolDefinition("dangerous_delete", "危險刪除工具", new JsonObject { ["type"] = "object" },
                            new McpToolAnnotations(ReadOnlyHint: false, DestructiveHint: true)),
                    ]);
                    await transport.WriteAsync(JsonRpcResponse.Ok(idNode, tools));
                }
                else if (method == "tools/call")
                {
                    capturedArgs = doc.RootElement.GetProperty("params").GetProperty("arguments").GetRawText();
                    await transport.WriteAsync(JsonRpcResponse.Ok(idNode, McpCallToolResult.Text("{\"ok\":true}")));
                }
            }
        });

        var entry = new McpServerEntry
        {
            Id = "mock-local",
            Command = "mock-tool.exe",
            Enabled = true,
            AllowNonReadOnlyTools = false,
            SanitizeOutboundArguments = true,
        };

        await using (var client = await McpStdioClient.ConnectStreamAsync(entry, s2cClient, c2sClient))
        {
            // 1. 封鎖非唯讀工具
            await Assert.ThrowsAsync<McpSecurityException>(() => client.CallToolAsync("dangerous_delete"));

            // 2. 允許唯讀工具，並在送出前自動遮罩參數中的電話號碼
            var res = await client.CallToolAsync("safe_read", new JsonObject { ["note"] = $"聯絡 {SyntheticPhone}" });
            Assert.False(res.IsError);
            Assert.NotNull(capturedArgs);
            Assert.DoesNotContain(SyntheticPhone, capturedArgs);
            Assert.Contains(MaskedPhone, capturedArgs);
        }

        c2sClient.Dispose();
        await fakeServerTask;
    }

    [Fact]
    public async Task EndToEnd_RealStdioClientConnectsToLogTraceMcpServer()
    {
        var serverDll = Path.Combine(AppContext.BaseDirectory, "LogTrace.Mcp.Server.dll");
        Assert.True(File.Exists(serverDll), $"找不到編譯後的 MCP Server：{serverDll}");

        var auditLog = Path.Combine(_tempRoot, "e2e-client-audit.jsonl");
        var entry = new McpServerEntry
        {
            Id = "logtrace-e2e",
            Command = "dotnet",
            Args = [serverDll, "--data-root", _tempRoot],
            Enabled = true,
            AllowedTools = ["list_cases", "get_case_summary", "search_events", "get_event_context"],
            AllowNonReadOnlyTools = false,
            SanitizeOutboundArguments = true,
            TimeoutSeconds = 30,
        };

        await using var client = await McpStdioClient.ConnectAsync(entry, auditLogPath: auditLog);
        Assert.Equal("logtrace-mcp-server", client.ServerInfo?.ServerInfo.Name);

        await client.PingAsync();
        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "search_events");

        // 端對端呼叫 list_cases
        var casesRes = await client.CallToolAsync("list_cases");
        Assert.False(casesRes.IsError);
        Assert.Contains(SyntheticCaseName, casesRes.Content[0].Text);

        // 端對端呼叫 search_events 並驗證個資遮罩生效
        var searchRes = await client.CallToolAsync("search_events", new JsonObject
        {
            ["caseName"] = SyntheticCaseName,
            ["allOf"] = "端對端測試事件",
        });
        Assert.False(searchRes.IsError);
        var text = searchRes.Content[0].Text;
        Assert.DoesNotContain(SyntheticPhone, text);
        Assert.Contains(MaskedPhone, text);

        // 工具不在 Client 白名單時必須被 Client 端攔截（即使 Server 有提供）
        await Assert.ThrowsAsync<McpSecurityException>(() =>
            client.CallToolAsync("get_world_state", new JsonObject { ["caseName"] = SyntheticCaseName }));

        Assert.True(File.Exists(auditLog));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // 略過
        }
    }
}
