using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using GlintBox.Core.Models;

namespace GlintBox.Core.Runtime;

public sealed class ClashApiClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private int _port = 9090;
    private string _secret = string.Empty;
    private CancellationTokenSource? _wsCts;

    public event Action<TrafficSample>? TrafficReceived;
    public event Action<List<ActiveConnectionItem>, long, long>? ConnectionsUpdated;
    public event Action<LogEntryItem>? LogReceived;

    public void Configure(int port, string secret)
    {
        _port = port;
        _secret = secret ?? string.Empty;
        _http.DefaultRequestHeaders.Authorization = string.IsNullOrEmpty(_secret)
            ? null
            : new AuthenticationHeaderValue("Bearer", _secret);
    }

    public void StartStreaming()
    {
        StopStreaming();
        _wsCts = new CancellationTokenSource();
        var token = _wsCts.Token;
        _ = Task.Run(() => StreamTrafficLoopAsync(token), token);
        _ = Task.Run(() => StreamConnectionsLoopAsync(token), token);
    }

    public void StopStreaming()
    {
        try
        {
            _wsCts?.Cancel();
            _wsCts?.Dispose();
        }
        catch { }
        _wsCts = null;
    }

    public async Task<bool> SwitchProxyAsync(string selectorGroup, string nodeTag, CancellationToken ct = default)
    {
        try
        {
            var url = $"http://127.0.0.1:{_port}/proxies/{Uri.EscapeDataString(selectorGroup)}";
            var payload = JsonSerializer.Serialize(new { name = nodeTag });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PutAsync(url, content, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> GetCurrentModeAsync(CancellationToken ct = default)
    {
        try
        {
            var url = $"http://127.0.0.1:{_port}/configs";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("mode", out var m) ? m.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> SetModeAsync(RoutingMode mode, CancellationToken ct = default)
    {
        try
        {
            var modeStr = mode switch
            {
                RoutingMode.Global => "global",
                RoutingMode.Direct => "direct",
                _ => "rule"
            };
            var url = $"http://127.0.0.1:{_port}/configs";
            var payload = JsonSerializer.Serialize(new { mode = modeStr });
            using var req = new HttpRequestMessage(HttpMethod.Patch, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<int> TestDelayAsync(string nodeTag, string testUrl, int timeoutMs = 5000, CancellationToken ct = default)
    {
        try
        {
            var url = $"http://127.0.0.1:{_port}/proxies/{Uri.EscapeDataString(nodeTag)}/delay?timeout={timeoutMs}&url={Uri.EscapeDataString(testUrl)}";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return -1;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("delay", out var delayEl) && delayEl.TryGetInt32(out var delay))
            {
                return delay > 0 ? delay : 1;
            }
            return -1;
        }
        catch
        {
            return -1;
        }
    }

    public async Task<bool> CloseConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        try
        {
            var url = $"http://127.0.0.1:{_port}/connections/{Uri.EscapeDataString(connectionId)}";
            using var resp = await _http.DeleteAsync(url, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> CloseAllConnectionsAsync(CancellationToken ct = default)
    {
        try
        {
            var url = $"http://127.0.0.1:{_port}/connections";
            using var resp = await _http.DeleteAsync(url, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task StreamTrafficLoopAsync(CancellationToken ct)
    {
        await RunWsLoopAsync("/traffic", msg =>
        {
            using var doc = JsonDocument.Parse(msg);
            var up = doc.RootElement.TryGetProperty("up", out var u) ? u.GetInt64() : 0;
            var down = doc.RootElement.TryGetProperty("down", out var d) ? d.GetInt64() : 0;
            TrafficReceived?.Invoke(new TrafficSample
            {
                UploadBytesPerSec = up,
                DownloadBytesPerSec = down,
                Timestamp = DateTimeOffset.Now
            });
        }, ct).ConfigureAwait(false);
    }

    private async Task StreamConnectionsLoopAsync(CancellationToken ct)
    {
        await RunWsLoopAsync("/connections", msg =>
        {
            using var doc = JsonDocument.Parse(msg);
            var root = doc.RootElement;
            var totalUp = root.TryGetProperty("uploadTotal", out var ut) ? ut.GetInt64() : 0;
            var totalDown = root.TryGetProperty("downloadTotal", out var dt) ? dt.GetInt64() : 0;
            var list = new List<ActiveConnectionItem>();

            if (root.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in conns.EnumerateArray())
                {
                    var item = new ActiveConnectionItem
                    {
                        Id = c.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "",
                        UploadBytes = c.TryGetProperty("upload", out var upEl) ? upEl.GetInt64() : 0,
                        DownloadBytes = c.TryGetProperty("download", out var dnEl) ? dnEl.GetInt64() : 0,
                        Rule = c.TryGetProperty("rule", out var ruleEl) ? ruleEl.GetString() ?? "" : "",
                        StartTime = c.TryGetProperty("start", out var stEl) && DateTimeOffset.TryParse(stEl.GetString(), out var dtParsed)
                            ? dtParsed
                            : DateTimeOffset.Now
                    };

                    if (c.TryGetProperty("chains", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
                    {
                        var chains = chEl.EnumerateArray().Select(x => x.GetString()).Where(s => !string.IsNullOrEmpty(s)).ToList();
                        item.Outbound = string.Join(" → ", chains);
                    }

                    if (c.TryGetProperty("metadata", out var md) && md.ValueKind == JsonValueKind.Object)
                    {
                        item.Host = md.TryGetProperty("host", out var h) ? h.GetString() ?? "" : "";
                        item.DestinationIp = md.TryGetProperty("destinationIP", out var dip) ? dip.GetString() ?? "" : "";
                        item.DestinationPort = md.TryGetProperty("destinationPort", out var dp) ? dp.GetString() ?? "" : "";
                        item.Network = md.TryGetProperty("network", out var net) ? net.GetString() ?? "" : "";
                        item.Type = md.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                        item.ProcessPath = md.TryGetProperty("processPath", out var pp) ? pp.GetString() ?? "" : "";
                        item.ProcessName = !string.IsNullOrWhiteSpace(item.ProcessPath)
                            ? Path.GetFileName(item.ProcessPath)
                            : (md.TryGetProperty("sourceIP", out var sip) ? sip.GetString() ?? "" : "");
                    }

                    list.Add(item);
                }
            }

            ConnectionsUpdated?.Invoke(list, totalUp, totalDown);
        }, ct).ConfigureAwait(false);
    }

    private async Task StreamLogsLoopAsync(CancellationToken ct)
    {
        await RunWsLoopAsync("/logs?level=info", msg =>
        {
            using var doc = JsonDocument.Parse(msg);
            var typeStr = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() ?? "info" : "info";
            var payload = doc.RootElement.TryGetProperty("payload", out var p) ? p.GetString() ?? "" : "";
            var lvl = typeStr.ToLowerInvariant() switch
            {
                "error" => GlintLogLevel.Error,
                "warning" or "warn" => GlintLogLevel.Warn,
                "debug" => GlintLogLevel.Debug,
                _ => GlintLogLevel.Info
            };

            LogReceived?.Invoke(new LogEntryItem
            {
                Timestamp = DateTimeOffset.Now,
                Level = lvl,
                Source = "ClashAPI",
                Message = payload
            });
        }, ct).ConfigureAwait(false);
    }

    private async Task RunWsLoopAsync(string path, Action<string> onMessage, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            try
            {
                if (!string.IsNullOrEmpty(_secret))
                {
                    ws.Options.SetRequestHeader("Authorization", $"Bearer {_secret}");
                }
                var sep = path.Contains('?') ? "&" : "?";
                var uri = new Uri($"ws://127.0.0.1:{_port}{path}{sep}token={Uri.EscapeDataString(_secret)}");
                await ws.ConnectAsync(uri, ct).ConfigureAwait(false);

                var buf = new byte[65536];
                var sb = new StringBuilder();
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    sb.Clear();
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close) break;
                        sb.Append(Encoding.UTF8.GetString(buf, 0, res.Count));
                    }
                    while (!res.EndOfMessage);

                    if (res.MessageType == WebSocketMessageType.Close) break;
                    var text = sb.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        try { onMessage(text); } catch { }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Backoff before retrying WebSocket connection
            }

            try
            {
                await Task.Delay(1500, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        StopStreaming();
        _http.Dispose();
    }
}
