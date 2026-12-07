using System.Net;
using GlintBox.Core.Models;
using YamlDotNet.Serialization;

namespace GlintBox.Core.Parsers;

public static class ClashYamlConverter
{
    public static ShareLinkBatchResult Convert(string yamlContent, string? subscriptionId = null)
    {
        var result = new ShareLinkBatchResult();
        if (string.IsNullOrWhiteSpace(yamlContent))
        {
            return result;
        }

        var deserializer = new DeserializerBuilder().Build();
        object? parsedObj;
        try
        {
            parsedObj = deserializer.Deserialize<object>(yamlContent);
        }
        catch (Exception ex)
        {
            result.Errors.Add($"YAML 解析失败: {ex.Message}");
            return result;
        }

        if (parsedObj is not Dictionary<object, object> root)
        {
            result.Errors.Add("YAML 根节点不是有效映射对象");
            return result;
        }

        if (!TryGetValue(root, "proxies", out var proxiesObj) || proxiesObj is not List<object> proxyList)
        {
            result.Errors.Add("YAML 中未找到 proxies 列表");
            return result;
        }

        for (var i = 0; i < proxyList.Count; i++)
        {
            if (proxyList[i] is not Dictionary<object, object> item)
            {
                continue;
            }

            try
            {
                var node = ConvertProxyItem(item, subscriptionId);
                if (node is not null)
                {
                    result.Nodes.Add(node);
                }
            }
            catch (Exception ex)
            {
                var name = GetString(item, "name") ?? $"#{i + 1}";
                result.Errors.Add($"Clash 节点 [{name}] 转换失败: {ex.Message}");
            }
        }

        return result;
    }

    private static NodeProfile? ConvertProxyItem(Dictionary<object, object> map, string? subscriptionId)
    {
        var type = (GetString(map, "type") ?? string.Empty).ToLowerInvariant();
        var name = GetString(map, "name") ?? "未命名节点";
        var server = GetString(map, "server") ?? throw new FormatException("缺少 server");
        var port = GetInt(map, "port");
        if (port <= 0) throw new FormatException("端口无效");

        var node = new NodeProfile
        {
            Name = name,
            Server = server,
            Port = port,
            SubscriptionId = subscriptionId
        };

        switch (type)
        {
            case "vless":
                node.Protocol = NodeProtocol.Vless;
                node.Uuid = GetString(map, "uuid") ?? throw new FormatException("VLESS 缺少 uuid");
                node.Flow = GetString(map, "flow");
                node.PacketEncoding = GetString(map, "packet-encoding");
                ApplyClashTlsAndTransport(node, map, defaultTls: false);
                break;

            case "vmess":
                node.Protocol = NodeProtocol.Vmess;
                node.Uuid = GetString(map, "uuid") ?? throw new FormatException("VMess 缺少 uuid");
                node.AlterId = GetInt(map, "alterId");
                node.Method = GetString(map, "cipher") ?? "auto";
                ApplyClashTlsAndTransport(node, map, defaultTls: false);
                break;

            case "trojan":
                node.Protocol = NodeProtocol.Trojan;
                node.Password = GetString(map, "password") ?? throw new FormatException("Trojan 缺少 password");
                ApplyClashTlsAndTransport(node, map, defaultTls: true);
                break;

            case "ss":
                node.Protocol = NodeProtocol.Shadowsocks;
                node.Method = GetString(map, "cipher") ?? "aes-256-gcm";
                node.Password = GetString(map, "password") ?? string.Empty;
                break;

            case "hysteria2":
                node.Protocol = NodeProtocol.Hysteria2;
                node.Password = GetString(map, "password") ?? string.Empty;
                node.ObfsType = GetString(map, "obfs");
                node.ObfsPassword = GetString(map, "obfs-password");
                node.UpMbps = ParseSpeedMbps(GetString(map, "up"));
                node.DownMbps = ParseSpeedMbps(GetString(map, "down"));
                ApplyClashTlsAndTransport(node, map, defaultTls: true);
                break;

            case "tuic":
                node.Protocol = NodeProtocol.Tuic;
                node.Uuid = GetString(map, "uuid") ?? string.Empty;
                node.Password = GetString(map, "password") ?? string.Empty;
                node.CongestionControl = GetString(map, "congestion-controller") ?? "bbr";
                node.UdpRelayMode = GetString(map, "udp-relay-mode") ?? "native";
                ApplyClashTlsAndTransport(node, map, defaultTls: true);
                break;

            case "anytls":
                node.Protocol = NodeProtocol.AnyTls;
                node.Password = GetString(map, "password") ?? string.Empty;
                ApplyClashTlsAndTransport(node, map, defaultTls: true);
                break;

            case "wireguard":
                node.Protocol = NodeProtocol.WireGuard;
                var localAddrs = new List<string>();
                var ip4 = GetString(map, "ip");
                var ip6 = GetString(map, "ipv6");
                if (!string.IsNullOrWhiteSpace(ip4)) localAddrs.Add(ip4.Contains('/') ? ip4 : $"{ip4}/32");
                if (!string.IsNullOrWhiteSpace(ip6)) localAddrs.Add(ip6.Contains('/') ? ip6 : $"{ip6}/128");
                if (localAddrs.Count == 0) localAddrs.Add("10.0.0.2/32");

                node.WireGuard = new WireGuardOptions
                {
                    PrivateKey = GetString(map, "private-key") ?? string.Empty,
                    PeerPublicKey = GetString(map, "public-key") ?? string.Empty,
                    PreSharedKey = GetString(map, "pre-shared-key") ?? GetString(map, "preshared-key"),
                    LocalAddresses = localAddrs,
                    Mtu = GetInt(map, "mtu") > 0 ? GetInt(map, "mtu") : 1408,
                    Reserved = GetIntList(map, "reserved")
                };
                break;

            case "socks5":
                node.Protocol = NodeProtocol.Socks5;
                node.Username = GetString(map, "username");
                node.Password = GetString(map, "password");
                break;

            case "http":
                node.Protocol = NodeProtocol.Http;
                node.Username = GetString(map, "username");
                node.Password = GetString(map, "password");
                ApplyClashTlsAndTransport(node, map, defaultTls: false);
                break;

            default:
                return null;
        }

        var (code, display) = RegionDetector.Detect(node.Name, node.Server);
        node.RegionCode = code;
        node.RegionDisplay = display;
        return node;
    }

    private static void ApplyClashTlsAndTransport(NodeProfile node, Dictionary<object, object> map, bool defaultTls)
    {
        var tlsEnabled = defaultTls || GetBool(map, "tls");
        var sni = GetString(map, "servername") ?? GetString(map, "sni");
        var fp = GetString(map, "client-fingerprint");
        var explicitSkip = GetString(map, "skip-cert-verify") ?? GetString(map, "allow-insecure") ?? GetString(map, "insecure");
        var skipVerify = explicitSkip is not null
            ? (explicitSkip.Equals("true", StringComparison.OrdinalIgnoreCase) || explicitSkip == "1")
            : (node.Protocol is NodeProtocol.Hysteria2 or NodeProtocol.Tuic &&
               IPAddress.TryParse(sni ?? node.Server, out _));
        var alpn = GetStringList(map, "alpn");

        node.Tls.Enabled = tlsEnabled;
        node.Tls.ServerName = sni ?? (tlsEnabled ? node.Server : null);
        node.Tls.Fingerprint = fp;
        node.Tls.Insecure = skipVerify;
        node.Tls.Alpn = alpn;

        if (TryGetMap(map, "reality-opts", out var reality))
        {
            node.Tls.Enabled = true;
            node.Tls.RealityEnabled = true;
            node.Tls.RealityPublicKey = GetString(reality, "public-key");
            node.Tls.RealityShortId = GetString(reality, "short-id");
        }

        var net = (GetString(map, "network") ?? "tcp").ToLowerInvariant();
        node.Transport.Network = net switch
        {
            "ws" => "ws",
            "grpc" => "grpc",
            "http" => "http",
            "h2" => "http",
            _ => "tcp"
        };

        if (net == "ws" && TryGetMap(map, "ws-opts", out var wsOpts))
        {
            node.Transport.Path = GetString(wsOpts, "path") ?? "/";
            if (TryGetMap(wsOpts, "headers", out var hdrMap))
            {
                node.Transport.Headers = hdrMap.ToDictionary(
                    k => k.Key.ToString() ?? string.Empty,
                    v => v.Value?.ToString() ?? string.Empty);
                if (node.Transport.Headers.TryGetValue("Host", out var h))
                {
                    node.Transport.Host = h;
                }
            }
        }
        else if (net == "grpc" && TryGetMap(map, "grpc-opts", out var grpcOpts))
        {
            node.Transport.ServiceName = GetString(grpcOpts, "grpc-service-name");
        }
        else if ((net == "http" || net == "h2") && TryGetMap(map, "h2-opts", out var h2Opts))
        {
            var hosts = GetStringList(h2Opts, "host");
            node.Transport.Host = hosts?.FirstOrDefault();
            node.Transport.Path = GetString(h2Opts, "path");
        }
    }

    private static bool TryGetValue(Dictionary<object, object> map, string key, out object? value)
    {
        if (map.TryGetValue(key, out value)) return true;
        foreach (var kv in map)
        {
            if (string.Equals(kv.Key?.ToString(), key, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryGetMap(Dictionary<object, object> map, string key, out Dictionary<object, object> sub)
    {
        if (TryGetValue(map, key, out var obj) && obj is Dictionary<object, object> d)
        {
            sub = d;
            return true;
        }
        sub = default!;
        return false;
    }

    private static string? GetString(Dictionary<object, object> map, string key)
    {
        if (!TryGetValue(map, key, out var val) || val is null) return null;
        var str = val.ToString()?.Trim();
        return string.IsNullOrEmpty(str) ? null : str;
    }

    private static int GetInt(Dictionary<object, object> map, string key)
    {
        var s = GetString(map, key);
        return int.TryParse(s, out var n) ? n : 0;
    }

    private static bool GetBool(Dictionary<object, object> map, string key)
    {
        var s = GetString(map, key);
        return s is not null && (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1");
    }

    private static List<string>? GetStringList(Dictionary<object, object> map, string key)
    {
        if (!TryGetValue(map, key, out var obj) || obj is not List<object> list) return null;
        var res = list.Select(x => x?.ToString() ?? string.Empty).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        return res.Count > 0 ? res : null;
    }

    private static List<int>? GetIntList(Dictionary<object, object> map, string key)
    {
        if (!TryGetValue(map, key, out var obj) || obj is not List<object> list) return null;
        var res = list.Select(x => int.TryParse(x?.ToString(), out var v) ? (int?)v : null)
            .Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return res.Count > 0 ? res : null;
    }

    private static int? ParseSpeedMbps(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var digits = new string(s.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var v) && v > 0 ? v : null;
    }
}
