using System.Text.Json;
using GlintBox.Core.Models;

namespace GlintBox.Core.Parsers;

public sealed class SingBoxImportResult
{
    public bool IsFullConfig { get; set; }
    public List<NodeProfile> Nodes { get; } = new();
    public List<string> Errors { get; } = new();
}

public static class SingBoxJsonImporter
{
    private static readonly HashSet<string> SkippedOutboundTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "direct", "block", "dns", "selector", "urltest"
    };

    public static bool LooksLikeFullConfig(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var root = doc.RootElement;
            return root.TryGetProperty("inbounds", out _) ||
                   root.TryGetProperty("route", out _) ||
                   root.TryGetProperty("dns", out _);
        }
        catch
        {
            return false;
        }
    }

    public static SingBoxImportResult Parse(string json, string? subscriptionId = null)
    {
        var result = new SingBoxImportResult();
        if (string.IsNullOrWhiteSpace(json)) return result;

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                ParseOutboundArray(root, result, subscriptionId);
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                result.IsFullConfig = root.TryGetProperty("inbounds", out _) ||
                                      root.TryGetProperty("route", out _) ||
                                      root.TryGetProperty("dns", out _);

                if (root.TryGetProperty("outbounds", out var outbounds) && outbounds.ValueKind == JsonValueKind.Array)
                {
                    ParseOutboundArray(outbounds, result, subscriptionId);
                }

                if (root.TryGetProperty("endpoints", out var endpoints) && endpoints.ValueKind == JsonValueKind.Array)
                {
                    ParseEndpointsArray(endpoints, result, subscriptionId);
                }

                if (!root.TryGetProperty("outbounds", out _) && !root.TryGetProperty("endpoints", out _) && root.TryGetProperty("type", out _))
                {
                    TryParseSingleOutbound(root, result, subscriptionId);
                }
            }
        }
        catch (Exception ex)
        {
            result.Errors.Add($"JSON 解析失败: {ex.Message}");
        }

        return result;
    }

    private static void ParseOutboundArray(JsonElement arr, SingBoxImportResult result, string? subscriptionId)
    {
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            TryParseSingleOutbound(item, result, subscriptionId);
        }
    }

    private static void ParseEndpointsArray(JsonElement arr, SingBoxImportResult result, string? subscriptionId)
    {
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = GetString(item, "type")?.ToLowerInvariant();
            if (type != "wireguard") continue;

            try
            {
                var tag = GetString(item, "tag") ?? "WireGuard";
                string server = string.Empty;
                int port = 51820;
                string peerPub = string.Empty;
                string? psk = null;
                List<int>? reserved = null;

                if (item.TryGetProperty("peers", out var peers) && peers.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in peers.EnumerateArray())
                    {
                        server = GetString(p, "address") ?? string.Empty;
                        port = GetInt(p, "port", 51820);
                        peerPub = GetString(p, "public_key") ?? string.Empty;
                        psk = GetString(p, "pre_shared_key");
                        if (p.TryGetProperty("reserved", out var resEl) && resEl.ValueKind == JsonValueKind.Array)
                        {
                            reserved = resEl.EnumerateArray().Where(x => x.TryGetInt32(out _)).Select(x => x.GetInt32()).ToList();
                        }
                        break;
                    }
                }

                var localAddrs = GetStringArray(item, "address") ?? new List<string> { "10.0.0.2/32" };
                var node = new NodeProfile
                {
                    Name = tag,
                    Protocol = NodeProtocol.WireGuard,
                    Server = server,
                    Port = port,
                    SubscriptionId = subscriptionId,
                    WireGuard = new WireGuardOptions
                    {
                        PrivateKey = GetString(item, "private_key") ?? string.Empty,
                        PeerPublicKey = peerPub,
                        PreSharedKey = psk,
                        LocalAddresses = localAddrs,
                        Reserved = reserved,
                        Mtu = GetInt(item, "mtu", 1408)
                    }
                };
                var (code, display) = RegionDetector.Detect(node.Name, node.Server);
                node.RegionCode = code;
                node.RegionDisplay = display;
                result.Nodes.Add(node);
            }
            catch (Exception ex)
            {
                result.Errors.Add($"WireGuard endpoint 解析失败: {ex.Message}");
            }
        }
    }

    private static void TryParseSingleOutbound(JsonElement item, SingBoxImportResult result, string? subscriptionId)
    {
        var type = GetString(item, "type")?.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(type) || SkippedOutboundTypes.Contains(type))
        {
            return;
        }

        var tag = GetString(item, "tag") ?? type.ToUpperInvariant();
        try
        {
            var server = GetString(item, "server") ?? string.Empty;
            var port = GetInt(item, "server_port", 0);

            var node = new NodeProfile
            {
                Name = tag,
                Server = server,
                Port = port,
                SubscriptionId = subscriptionId
            };

            switch (type)
            {
                case "vless":
                    node.Protocol = NodeProtocol.Vless;
                    node.Uuid = GetString(item, "uuid");
                    node.Flow = GetString(item, "flow");
                    node.PacketEncoding = GetString(item, "packet_encoding");
                    break;
                case "vmess":
                    node.Protocol = NodeProtocol.Vmess;
                    node.Uuid = GetString(item, "uuid");
                    node.Method = GetString(item, "security") ?? "auto";
                    node.AlterId = GetInt(item, "alter_id", 0);
                    break;
                case "trojan":
                    node.Protocol = NodeProtocol.Trojan;
                    node.Password = GetString(item, "password");
                    break;
                case "shadowsocks":
                    node.Protocol = NodeProtocol.Shadowsocks;
                    node.Method = GetString(item, "method");
                    node.Password = GetString(item, "password");
                    break;
                case "hysteria2":
                    node.Protocol = NodeProtocol.Hysteria2;
                    node.Password = GetString(item, "password");
                    node.UpMbps = GetInt(item, "up_mbps", 0) is > 0 and var u ? u : null;
                    node.DownMbps = GetInt(item, "down_mbps", 0) is > 0 and var d ? d : null;
                    if (item.TryGetProperty("obfs", out var obfs) && obfs.ValueKind == JsonValueKind.Object)
                    {
                        node.ObfsType = GetString(obfs, "type");
                        node.ObfsPassword = GetString(obfs, "password");
                    }
                    break;
                case "tuic":
                    node.Protocol = NodeProtocol.Tuic;
                    node.Uuid = GetString(item, "uuid");
                    node.Password = GetString(item, "password");
                    node.CongestionControl = GetString(item, "congestion_control");
                    node.UdpRelayMode = GetString(item, "udp_relay_mode");
                    break;
                case "anytls":
                    node.Protocol = NodeProtocol.AnyTls;
                    node.Password = GetString(item, "password");
                    break;
                case "wireguard":
                    node.Protocol = NodeProtocol.WireGuard;
                    node.WireGuard = new WireGuardOptions
                    {
                        PrivateKey = GetString(item, "private_key"),
                        PeerPublicKey = GetString(item, "peer_public_key"),
                        PreSharedKey = GetString(item, "pre_shared_key"),
                        LocalAddresses = GetStringArray(item, "local_address") ?? new List<string> { "10.0.0.2/32" },
                        Mtu = GetInt(item, "mtu", 1408)
                    };
                    break;
                case "socks":
                    node.Protocol = NodeProtocol.Socks5;
                    node.Username = GetString(item, "username");
                    node.Password = GetString(item, "password");
                    break;
                case "http":
                    node.Protocol = NodeProtocol.Http;
                    node.Username = GetString(item, "username");
                    node.Password = GetString(item, "password");
                    break;
                default:
                    return;
            }

            if (item.TryGetProperty("tls", out var tlsEl) && tlsEl.ValueKind == JsonValueKind.Object)
            {
                node.Tls.Enabled = GetBool(tlsEl, "enabled");
                node.Tls.ServerName = GetString(tlsEl, "server_name");
                node.Tls.Insecure = GetBool(tlsEl, "insecure");
                node.Tls.Alpn = GetStringArray(tlsEl, "alpn");
                if (tlsEl.TryGetProperty("utls", out var utls) && utls.ValueKind == JsonValueKind.Object && GetBool(utls, "enabled"))
                {
                    node.Tls.Fingerprint = GetString(utls, "fingerprint");
                }
                if (tlsEl.TryGetProperty("reality", out var reality) && reality.ValueKind == JsonValueKind.Object && GetBool(reality, "enabled"))
                {
                    node.Tls.RealityEnabled = true;
                    node.Tls.RealityPublicKey = GetString(reality, "public_key");
                    node.Tls.RealityShortId = GetString(reality, "short_id");
                }
            }

            if (item.TryGetProperty("transport", out var trEl) && trEl.ValueKind == JsonValueKind.Object)
            {
                node.Transport.Network = GetString(trEl, "type") ?? "tcp";
                node.Transport.Path = GetString(trEl, "path");
                node.Transport.ServiceName = GetString(trEl, "service_name");
                if (trEl.TryGetProperty("headers", out var hdrEl) && hdrEl.ValueKind == JsonValueKind.Object)
                {
                    node.Transport.Headers = new Dictionary<string, string>();
                    foreach (var p in hdrEl.EnumerateObject())
                    {
                        node.Transport.Headers[p.Name] = p.Value.ToString();
                    }
                    if (node.Transport.Headers.TryGetValue("Host", out var h))
                    {
                        node.Transport.Host = h;
                    }
                }
                if (string.IsNullOrEmpty(node.Transport.Host) && trEl.TryGetProperty("host", out var hostArr) && hostArr.ValueKind == JsonValueKind.Array)
                {
                    node.Transport.Host = hostArr.EnumerateArray().FirstOrDefault().GetString();
                }
            }

            var (code, display) = RegionDetector.Detect(node.Name, node.Server);
            node.RegionCode = code;
            node.RegionDisplay = display;
            result.Nodes.Add(node);
        }
        catch (Exception ex)
        {
            result.Errors.Add($"sing-box 节点 [{tag}] 解析失败: {ex.Message}");
        }
    }

    private static string? GetString(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p)) return null;
        return p.ValueKind == JsonValueKind.String ? p.GetString() : (p.ValueKind == JsonValueKind.Number ? p.ToString() : null);
    }

    private static int GetInt(JsonElement el, string name, int def)
    {
        if (!el.TryGetProperty(name, out var p)) return def;
        return p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : def;
    }

    private static bool GetBool(JsonElement el, string name)
    {
        return el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
    }

    private static List<string>? GetStringArray(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.Array) return null;
        var list = p.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
        return list.Count > 0 ? list : null;
    }
}
