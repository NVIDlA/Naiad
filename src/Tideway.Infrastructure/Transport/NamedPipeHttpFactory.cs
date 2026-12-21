using System.IO.Pipes;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace Tideway.Infrastructure.Transport;

public static class NamedPipeHttpFactory
{
    public static string StripPipePrefix(string pipeEndpoint)
    {
        var trimmed = pipeEndpoint.Trim();
        const string prefix = @"\\.\pipe\";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[prefix.Length..]
            : trimmed;
    }

    public static HttpClient CreatePipeHttpClient(string pipeEndpoint, TimeSpan? timeout = null)
    {
        var pipeName = StripPipePrefix(pipeEndpoint);
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            ConnectCallback = async (_, ct) =>
            {
                var pipe = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: pipeName,
                    direction: PipeDirection.InOut,
                    options: PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(3000, ct).ConfigureAwait(false);
                    return pipe;
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
        };

        return new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost"),
            Timeout = timeout ?? TimeSpan.FromSeconds(10)
        };
    }

    public static HttpClient CreateStandardHttpClient(string baseUrl, string? secret, TimeSpan? timeout = null)
    {
        var normalized = baseUrl.Trim();
        if (!normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "http://" + normalized;
        }

        var client = new HttpClient
        {
            BaseAddress = new Uri(normalized),
            Timeout = timeout ?? TimeSpan.FromSeconds(10)
        };

        if (!string.IsNullOrWhiteSpace(secret))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret.Trim());
        }

        return client;
    }

    /// <summary>
    /// 在 .NET 8 上通过 Windows Named Pipe 建立标准 RFC 6455 WebSocket 连接。
    /// </summary>
    public static async Task<(WebSocket Socket, IDisposable TransportOwner)> ConnectPipeWebSocketAsync(
        string pipeEndpoint,
        string pathAndQuery,
        CancellationToken ct)
    {
        var pipeName = StripPipePrefix(pipeEndpoint);
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await pipe.ConnectAsync(3000, ct).ConfigureAwait(false);

            var keyBytes = RandomNumberGenerator.GetBytes(16);
            var wsKey = Convert.ToBase64String(keyBytes);

            var path = pathAndQuery.StartsWith('/') ? pathAndQuery : "/" + pathAndQuery;
            var handshake =
                $"GET {path} HTTP/1.1\r\n" +
                "Host: localhost\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Key: {wsKey}\r\n" +
                "Sec-WebSocket-Version: 13\r\n\r\n";

            var reqBytes = Encoding.ASCII.GetBytes(handshake);
            await pipe.WriteAsync(reqBytes, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);

            // 逐字节读取 HTTP 响应头直到 \r\n\r\n，绝不多读后续 WebSocket 帧字节
            var headerBuf = new List<byte>(256);
            var single = new byte[1];
            while (headerBuf.Count < 8192)
            {
                var read = await pipe.ReadAsync(single, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException("Named Pipe 在 WebSocket 握手期间被关闭。");
                }
                headerBuf.Add(single[0]);
                var n = headerBuf.Count;
                if (n >= 4 &&
                    headerBuf[n - 4] == (byte)'\r' &&
                    headerBuf[n - 3] == (byte)'\n' &&
                    headerBuf[n - 2] == (byte)'\r' &&
                    headerBuf[n - 1] == (byte)'\n')
                {
                    break;
                }
            }

            var headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            if (!headerText.StartsWith("HTTP/1.1 101", StringComparison.OrdinalIgnoreCase))
            {
                var firstLine = headerText.Split('\r', '\n').FirstOrDefault() ?? "Unknown response";
                throw new WebSocketException($"Named Pipe WebSocket 握手失败: {firstLine}");
            }

            var ws = WebSocket.CreateFromStream(pipe, new WebSocketCreationOptions
            {
                IsServer = false,
                KeepAliveInterval = TimeSpan.FromSeconds(20)
            });

            return (ws, pipe);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
