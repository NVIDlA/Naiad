using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Tideway.Core.Interfaces;
using Tideway.Core.Models;

namespace Tideway.Infrastructure.Transport;

public sealed class MihomoApiClient : IMihomoClient
{
    private readonly TransportType _transport;
    private readonly string _endpoint;
    private readonly string? _secret;
    private readonly HttpClient _http;

    public MihomoApiClient(TransportType transport, string endpoint, string? secret = null)
    {
        _transport = transport;
        _endpoint = endpoint;
        _secret = secret;
        _http = transport == TransportType.NamedPipe
            ? NamedPipeHttpFactory.CreatePipeHttpClient(endpoint)
            : NamedPipeHttpFactory.CreateStandardHttpClient(endpoint, secret);
    }

    public async Task<MihomoVersionInfo> GetVersionAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("/version", ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var meta = root.TryGetProperty("meta", out var m) && m.ValueKind == JsonValueKind.True;
        var ver = root.TryGetProperty("version", out var v) ? v.GetString() ?? "unknown" : "unknown";
        return new MihomoVersionInfo(meta, ver);
    }

    public async Task<MihomoConfigSnapshot> GetConfigAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("/configs", ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var mode = GetStringProp(root, "mode", "rule");
        var mixedPort = GetIntProp(root, "mixed-port", GetIntProp(root, "port", 7890));
        var allowLan = GetBoolProp(root, "allow-lan", false);
        var findProcess = GetStringProp(root, "find-process-mode", "strict");
        var tunEnabled = false;
        if (root.TryGetProperty("tun", out var tunElem) && tunElem.ValueKind == JsonValueKind.Object)
        {
            tunEnabled = GetBoolProp(tunElem, "enable", false);
        }

        return new MihomoConfigSnapshot(mode, mixedPort, tunEnabled, findProcess, allowLan, json);
    }

    public async Task PatchModeAsync(ProxyRunMode mode, CancellationToken ct = default)
    {
        var modeStr = mode switch
        {
            ProxyRunMode.Global => "global",
            ProxyRunMode.Direct => "direct",
            _ => "rule"
        };

        var payload = JsonSerializer.Serialize(new Dictionary<string, string> { ["mode"] = modeStr });
        using var req = new HttpRequestMessage(HttpMethod.Patch, "/configs")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task ReloadConfigFromPathAsync(string absoluteConfigPath, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = absoluteConfigPath });
        using var req = new HttpRequestMessage(HttpMethod.Put, "/configs?force=true")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Mihomo 配置重载失败 ({(int)resp.StatusCode}): {errBody}");
        }
    }

    public async Task ReloadConfigFromPayloadAsync(string yamlPayload, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["path"] = "",
            ["payload"] = yamlPayload
        });
        using var req = new HttpRequestMessage(HttpMethod.Put, "/configs?force=true")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Mihomo 内存热重载失败 ({(int)resp.StatusCode}): {errBody}");
        }
    }

    public async Task<IReadOnlyList<MihomoProxyGroup>> GetProxyGroupsAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("/proxies", ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);

        var groups = new List<MihomoProxyGroup>();
        if (!doc.RootElement.TryGetProperty("proxies", out var proxiesElem) ||
            proxiesElem.ValueKind != JsonValueKind.Object)
        {
            return groups;
        }

        var groupTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Selector", "URLTest", "Fallback", "LoadBalance"
        };

        foreach (var prop in proxiesElem.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            var type = GetStringProp(prop.Value, "type", "");
            if (!groupTypes.Contains(type)) continue;
            if (string.Equals(prop.Name, "GLOBAL", StringComparison.OrdinalIgnoreCase)) continue;

            var now = GetStringProp(prop.Value, "now", "");
            var all = new List<string>();
            if (prop.Value.TryGetProperty("all", out var allArr) && allArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in allArr.EnumerateArray())
                {
                    var n = item.GetString();
                    if (!string.IsNullOrWhiteSpace(n)) all.Add(n);
                }
            }

            groups.Add(new MihomoProxyGroup(prop.Name, type, string.IsNullOrEmpty(now) ? null : now, all));
        }

        // Selector 组排在前面，便于用户在 UI 选择主策略组
        return groups
            .OrderByDescending(g => string.Equals(g.Type, "Selector", StringComparison.OrdinalIgnoreCase))
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task SelectProxyAsync(string groupName, string nodeName, CancellationToken ct = default)
    {
        var encodedGroup = Uri.EscapeDataString(groupName);
        var payload = JsonSerializer.Serialize(new Dictionary<string, string> { ["name"] = nodeName });
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/proxies/{encodedGroup}")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<MihomoConnectionsSnapshot> GetConnectionsSnapshotAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("/connections", ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseConnectionsJson(json);
    }

    public async Task CloseConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"/connections/{Uri.EscapeDataString(connectionId)}", ct).ConfigureAwait(false);
        // 404 说明连接已经自然关闭，忽略即可
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 404)
        {
            resp.EnsureSuccessStatusCode();
        }
    }

    public async Task CloseAllConnectionsAsync(CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync("/connections", ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async IAsyncEnumerable<MihomoConnectionsSnapshot> StreamConnectionsAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        WebSocket? ws = null;
        IDisposable? transportOwner = null;

        try
        {
            if (_transport == TransportType.NamedPipe)
            {
                (ws, transportOwner) = await NamedPipeHttpFactory
                    .ConnectPipeWebSocketAsync(_endpoint, "/connections", ct)
                    .ConfigureAwait(false);
            }
            else
            {
                var cws = new ClientWebSocket();
                if (!string.IsNullOrWhiteSpace(_secret))
                {
                    cws.Options.SetRequestHeader("Authorization", $"Bearer {_secret.Trim()}");
                }

                var wsBase = _endpoint.Trim()
                    .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
                    .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase);
                if (!wsBase.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
                    !wsBase.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
                {
                    wsBase = "ws://" + wsBase;
                }

                var uri = new Uri($"{wsBase.TrimEnd('/')}/connections");
                await cws.ConnectAsync(uri, ct).ConfigureAwait(false);
                ws = cws;
            }

            var buffer = new byte[32 * 1024];
            using var ms = new MemoryStream(64 * 1024);

            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        yield break;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text && ms.Length > 0)
                {
                    var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    MihomoConnectionsSnapshot? parsed = null;
                    try
                    {
                        parsed = ParseConnectionsJson(text);
                    }
                    catch
                    {
                        // 单帧损坏时跳过，保持流不中断
                    }

                    if (parsed is not null)
                    {
                        yield return parsed;
                    }
                }
            }
        }
        finally
        {
            try { ws?.Dispose(); } catch { }
            try { transportOwner?.Dispose(); } catch { }
        }
    }

    public static MihomoConnectionsSnapshot ParseConnectionsJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var downTotal = GetLongProp(root, "downloadTotal");
        var upTotal = GetLongProp(root, "uploadTotal");
        var memory = GetLongProp(root, "memory");

        var list = new List<MihomoConnection>();
        if (root.TryGetProperty("connections", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var id = GetStringProp(item, "id", "");
                if (string.IsNullOrEmpty(id)) continue;

                var upload = GetLongProp(item, "upload");
                var download = GetLongProp(item, "download");
                var startStr = GetStringProp(item, "start", "");
                var start = DateTimeOffset.TryParse(startStr, out var dt) ? dt : DateTimeOffset.UtcNow;
                var rule = GetStringProp(item, "rule", "");
                var rulePayload = GetStringProp(item, "rulePayload", "");

                var chains = new List<string>();
                if (item.TryGetProperty("chains", out var chainsElem) && chainsElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in chainsElem.EnumerateArray())
                    {
                        var cs = c.GetString();
                        if (!string.IsNullOrEmpty(cs)) chains.Add(cs);
                    }
                }

                MihomoConnectionMetadata meta;
                if (item.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object)
                {
                    meta = new MihomoConnectionMetadata(
                        GetStringProp(m, "network", "tcp"),
                        GetStringProp(m, "type", ""),
                        GetStringProp(m, "sourceIP", ""),
                        GetStringProp(m, "sourcePort", ""),
                        GetStringProp(m, "destinationIP", ""),
                        GetStringProp(m, "destinationPort", ""),
                        GetStringProp(m, "inboundIP", ""),
                        GetStringProp(m, "inboundPort", ""),
                        GetStringProp(m, "host", ""),
                        GetStringProp(m, "sniffHost", ""),
                        GetStringProp(m, "process", ""),
                        GetStringProp(m, "processPath", ""));
                }
                else
                {
                    meta = new MihomoConnectionMetadata("tcp", "", "", "", "", "", "", "", "", "", "", "");
                }

                list.Add(new MihomoConnection(id, upload, download, start, chains, rule, rulePayload, meta));
            }
        }

        return new MihomoConnectionsSnapshot(downTotal, upTotal, memory, list);
    }

    private static string GetStringProp(JsonElement elem, string name, string fallback = "")
    {
        if (elem.TryGetProperty(name, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.String) return prop.GetString() ?? fallback;
            if (prop.ValueKind == JsonValueKind.Number) return prop.ToString();
        }
        return fallback;
    }

    private static long GetLongProp(JsonElement elem, string name)
    {
        if (elem.TryGetProperty(name, out var prop) && prop.TryGetInt64(out var val)) return val;
        return 0;
    }

    private static int GetIntProp(JsonElement elem, string name, int fallback = 0)
    {
        if (elem.TryGetProperty(name, out var prop) && prop.TryGetInt32(out var val)) return val;
        return fallback;
    }

    private static bool GetBoolProp(JsonElement elem, string name, bool fallback = false)
    {
        if (elem.TryGetProperty(name, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.True) return true;
            if (prop.ValueKind == JsonValueKind.False) return false;
        }
        return fallback;
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
