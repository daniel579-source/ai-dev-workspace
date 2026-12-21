using System.Text;
using System.Text.Json;

namespace LogTrace.Mcp.Protocol;

/// <summary>
/// 單行 JSON-RPC 2.0 stdio 傳輸層（MCP stdio 規範：每則訊息為單行 JSON、以 LF 分隔，絕不在 stdout 輸出非協定內容）。
/// 強制訊息位元組上限，防止惡意或異常超大輸入耗盡記憶體。
/// </summary>
public sealed class JsonRpcStdioTransport(Stream input, Stream output, int maxMessageBytes = JsonRpcStdioTransport.DefaultMaxMessageBytes)
{
    public const int DefaultMaxMessageBytes = 4 * 1024 * 1024; // 4 MB

    readonly Stream _input = input;
    readonly Stream _output = output;
    readonly int _maxMessageBytes = Math.Clamp(maxMessageBytes, 1024, 32 * 1024 * 1024);
    readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>
    /// 讀取下一行 JSON 訊息；串流結束（EOF）時傳回 null。
    /// 若單行超過上限則丟出 <see cref="InvalidDataException"/>（並把該行剩餘位元組排空，避免污染下一則訊息）。
    /// </summary>
    public async Task<string?> ReadLineAsync(CancellationToken ct = default)
    {
        var buffer = new MemoryStream();
        var single = new byte[1];
        bool exceeded = false;

        while (true)
        {
            int read = await _input.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (buffer.Length == 0 && !exceeded) return null;
                break;
            }

            byte b = single[0];
            if (b == (byte)'\n') break;
            if (b == (byte)'\r') continue;

            if (!exceeded)
            {
                if (buffer.Length >= _maxMessageBytes)
                {
                    exceeded = true;
                    buffer.SetLength(0);
                }
                else
                {
                    buffer.WriteByte(b);
                }
            }
        }

        if (exceeded)
            throw new InvalidDataException($"JSON-RPC 訊息超過位元組上限（{_maxMessageBytes} bytes）。");

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>以單行 UTF-8（無 BOM）寫出 JSON-RPC 訊息並立即 Flush。</summary>
    public async Task WriteAsync<T>(T message, CancellationToken ct = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, McpProtocol.JsonOptions);
        if (bytes.Length > _maxMessageBytes)
            throw new InvalidDataException($"寫出的 JSON-RPC 訊息超過位元組上限（{_maxMessageBytes} bytes）。");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _output.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
            await _output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
