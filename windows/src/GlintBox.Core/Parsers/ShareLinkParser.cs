using System.Collections.Specialized;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using GlintBox.Core.Models;

namespace GlintBox.Core.Parsers;

public sealed class ShareLinkBatchResult
{
    public List<NodeProfile> Nodes { get; } = new();
    public List<string> Errors { get; } = new();
}

public static class ShareLinkParser
{
    public static ShareLinkBatchResult ParseBatch(string rawText, string? subscriptionId = null)
    {
        var result = new ShareLinkBatchResult();
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return result;
        }

        var lines = rawText.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            try
            {
                var node = ParseSingle(line, subscriptionId);
                if (node is not null)
                {
                    result.Nodes.Add(node);
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"第 {i + 1} 行解析失败: {ex.Message}");
            }
        }

        return result;
    }

    public static NodeProfile? ParseSingle(string uriString, string? subscriptionId = null)
    {
        uriString = uriString.Trim();
        var schemeEnd = uriString.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            throw new FormatException("缺少协议头 (例如 vless://, vmess://, ss://)");
        }

        var scheme = uriString[..schemeEnd].ToLowerInvariant();
        NodeProfile node = scheme switch
        {
            "vless" => ParseVless(uriString),
            "vmess" => ParseVmess(uriString),
            "trojan" => ParseTrojan(uriString),
            "ss" => ParseShadowsocks(uriString),
            "hysteria2" or "hy2" => ParseHysteria2(uriString),
            "tuic" => ParseTuic(uriString),
            "anytls" => ParseAnyTls(uriString),
            "wireguard" or "wg" => ParseWireGuard(uriString),
            "socks" or "socks5" or "socks5h" => ParseSocks(uriString),
            "http" or "https" => ParseHttp(uriString, scheme == "https"),
            _ => throw new NotSupportedException($"暂不支持协议: {scheme}")
        };

        node.SubscriptionId = subscriptionId;
        var (code, display) = RegionDetector.Detect(node.Name, node.Server);
        node.RegionCode = code;
        node.RegionDisplay = display;
        return node;
    }

    private static NodeProfile ParseVless(string raw)
    {
        var (userInfo, host, port, query, fragment) = SplitUri(raw);
        var node = new NodeProfile
        {
            Protocol = NodeProtocol.Vless,
            Name = string.IsNullOrWhiteSpace(fragment) ? $"{host}:{port}" : fragment,
            Server = host,
            Port = port,
            Uuid = Uri.UnescapeDataString(userInfo),
            Flow = NullIfEmpty(query["flow"]),
            PacketEncoding = NullIfEmpty(query["packetEncoding"])
        };

        ApplyTransportAndTls(node, query, defaultTls: false);
        return node;
    }

    private static NodeProfile ParseVmess(string raw)
    {
        var body = raw["vmess://".Length..];
        var hashIdx = body.IndexOf('#');
        var outerFragment = hashIdx >= 0 ? Uri.UnescapeDataString(body[(hashIdx + 1)..]) : null;
        var payloadPart = hashIdx >= 0 ? body[..hashIdx] : body;

        // Standard URI format: vmess://uuid@host:port?...
        if (payloadPart.Contains('@'))
        {
            var (userInfo, host, port, query, fragment) = SplitUri(raw);
            var node = new NodeProfile
            {
                Protocol = NodeProtocol.Vmess,
                Name = string.IsNullOrWhiteSpace(fragment) ? $"{host}:{port}" : fragment,
                Server = host,
                Port = port,
                Uuid = Uri.UnescapeDataString(userInfo),
                Method = NullIfEmpty(query["encryption"]) ?? "auto",
                AlterId = int.TryParse(query["aid"], out var aid) ? aid : 0
            };
            ApplyTransportAndTls(node, query, defaultTls: false);
            return node;
        }

        // Legacy v2rayN Base64 JSON format
        var jsonStr = DecodeBase64Flexible(payloadPart);
        using var doc = JsonDocument.Parse(jsonStr);
        var root = doc.RootElement;

        var hostVal = GetJsonString(root, "add") ?? throw new FormatException("VMess 缺少 add 服务器地址");
        var portVal = GetJsonInt(root, "port");
        if (portVal <= 0) throw new FormatException("VMess 端口无效");

        var ps = GetJsonString(root, "ps");
        var net = (GetJsonString(root, "net") ?? "tcp").ToLowerInvariant();
        var tlsStr = (GetJsonString(root, "tls") ?? "").ToLowerInvariant();
        var sni = NullIfEmpty(GetJsonString(root, "sni")) ?? NullIfEmpty(GetJsonString(root, "host"));
        var alpnRaw = GetJsonString(root, "alpn");

        var vmess = new NodeProfile
        {
            Protocol = NodeProtocol.Vmess,
            Name = !string.IsNullOrWhiteSpace(ps) ? ps : (!string.IsNullOrWhiteSpace(outerFragment) ? outerFragment : $"{hostVal}:{portVal}"),
            Server = hostVal,
            Port = portVal,
            Uuid = GetJsonString(root, "id") ?? string.Empty,
            AlterId = GetJsonInt(root, "aid"),
            Method = NullIfEmpty(GetJsonString(root, "scy")) ?? "auto",
            Transport = new TransportOptions
            {
                Network = net switch
                {
                    "ws" or "websocket" => "ws",
                    "grpc" => "grpc",
                    "httpupgrade" => "httpupgrade",
                    "h2" or "http" => "http",
                    _ => "tcp"
                },
                Host = NullIfEmpty(GetJsonString(root, "host")),
                Path = NullIfEmpty(GetJsonString(root, "path")),
                ServiceName = net == "grpc" ? NullIfEmpty(GetJsonString(root, "path")) : null
            },
            Tls = new TlsOptions
            {
                Enabled = tlsStr is "tls" or "xtls" or "true" or "1",
                ServerName = sni,
                Fingerprint = NullIfEmpty(GetJsonString(root, "fp")),
                Alpn = SplitCsv(alpnRaw),
                Insecure = GetJsonBool(root, "allowInsecure") || GetJsonBool(root, "skip-cert-verify")
            }
        };

        return vmess;
    }

    private static NodeProfile ParseTrojan(string raw)
    {
        var (userInfo, host, port, query, fragment) = SplitUri(raw);
        var node = new NodeProfile
        {
            Protocol = NodeProtocol.Trojan,
            Name = string.IsNullOrWhiteSpace(fragment) ? $"{host}:{port}" : fragment,
            Server = host,
            Port = port,
            Password = Uri.UnescapeDataString(userInfo)
        };
        ApplyTransportAndTls(node, query, defaultTls: true);
        return node;
    }

    private static NodeProfile ParseShadowsocks(string raw)
    {
        var body = raw["ss://".Length..];
        var hashIdx = body.IndexOf('#');
        var fragment = hashIdx >= 0 ? Uri.UnescapeDataString(body[(hashIdx + 1)..]) : string.Empty;
        var main = hashIdx >= 0 ? body[..hashIdx] : body;

        var qIdx = main.IndexOf('?');
        var queryStr = qIdx >= 0 ? main[(qIdx + 1)..] : string.Empty;
        var core = qIdx >= 0 ? main[..qIdx] : main;

        string method;
        string password;
        string host;
        int port;

        if (core.Contains('@'))
        {
            // SIP002: base64(method:password)@host:port OR plain method:password@host:port
            var atIdx = core.LastIndexOf('@');
            var userPart = core[..atIdx];
            var addrPart = core[(atIdx + 1)..];
            (host, port) = ParseHostPort(addrPart);

            var decodedUser = userPart.Contains(':') ? Uri.UnescapeDataString(userPart) : DecodeBase64Flexible(userPart);
            var colonIdx = decodedUser.IndexOf(':');
            if (colonIdx <= 0) throw new FormatException("SS 用户凭据格式无效");
            method = decodedUser[..colonIdx];
            password = decodedUser[(colonIdx + 1)..];
        }
        else
        {
            // Legacy: base64(method:password@host:port)
            var decoded = DecodeBase64Flexible(core);
            var atIdx = decoded.LastIndexOf('@');
            if (atIdx <= 0) throw new FormatException("SS Legacy 格式缺少 @");
            var creds = decoded[..atIdx];
            var addrPart = decoded[(atIdx + 1)..];
            (host, port) = ParseHostPort(addrPart);
            var colonIdx = creds.IndexOf(':');
            if (colonIdx <= 0) throw new FormatException("SS 加密方式或密码格式无效");
            method = creds[..colonIdx];
            password = creds[(colonIdx + 1)..];
        }

        _ = queryStr; // plugin handled via extra if needed later
        return new NodeProfile
        {
            Protocol = NodeProtocol.Shadowsocks,
            Name = string.IsNullOrWhiteSpace(fragment) ? $"{host}:{port}" : fragment,
            Server = host,
            Port = port,
            Method = method,
            Password = password
        };
    }

    private static NodeProfile ParseHysteria2(string raw)
    {
        var (userInfo, host, port, query, fragment) = SplitUri(raw);
        var sni = NullIfEmpty(query["sni"]) ?? host;
        var node = new NodeProfile
        {
            Protocol = NodeProtocol.Hysteria2,
            Name = string.IsNullOrWhiteSpace(fragment) ? $"{host}:{port}" : fragment,
            Server = host,
            Port = port,
            Password = Uri.UnescapeDataString(userInfo),
            ObfsType = NullIfEmpty(query["obfs"]),
            ObfsPassword = NullIfEmpty(query["obfs-password"]),
            UpMbps = ParseMbps(query["upmbps"] ?? query["up"]),
            DownMbps = ParseMbps(query["downmbps"] ?? query["down"]),
            Tls = new TlsOptions
            {
                Enabled = true,
                ServerName = sni,
                Insecure = ParseInsecureFlag(query, sni, defaultTrueForRawIp: true),
                Alpn = SplitCsv(query["alpn"])
            }
        };
        return node;
    }

    private static NodeProfile ParseTuic(string raw)
    {
        var (userInfo, host, port, query, fragment) = SplitUri(raw);
        var decodedUser = Uri.UnescapeDataString(userInfo);
        var colonIdx = decodedUser.IndexOf(':');
        var uuid = colonIdx >= 0 ? decodedUser[..colonIdx] : decodedUser;
        var password = colonIdx >= 0 ? decodedUser[(colonIdx + 1)..] : string.Empty;
        var sni = NullIfEmpty(query["sni"]) ?? host;

        return new NodeProfile
        {
            Protocol = NodeProtocol.Tuic,
            Name = string.IsNullOrWhiteSpace(fragment) ? $"{host}:{port}" : fragment,
            Server = host,
            Port = port,
            Uuid = uuid,
            Password = password,
            CongestionControl = NullIfEmpty(query["congestion_control"]) ?? "bbr",
            UdpRelayMode = NullIfEmpty(query["udp_relay_mode"]) ?? "native",
            Tls = new TlsOptions
            {
                Enabled = true,
                ServerName = sni,
                Insecure = ParseInsecureFlag(query, sni, defaultTrueForRawIp: true),
                Alpn = SplitCsv(query["alpn"]) ?? new List<string> { "h3" }
            }
        };
    }

    private static NodeProfile ParseAnyTls(string raw)
    {
        var (userInfo, host, port, query, fragment) = SplitUri(raw);
        var sni = NullIfEmpty(query["sni"]) ?? host;
        return new NodeProfile
        {
            Protocol = NodeProtocol.AnyTls,
            Name = string.IsNullOrWhiteSpace(fragment) ? $"{host}:{port}" : fragment,
            Server = host,
            Port = port,
            Password = Uri.UnescapeDataString(userInfo),
            Tls = new TlsOptions
            {
                Enabled = true,
                ServerName = sni,
                Insecure = ParseInsecureFlag(query, sni, defaultTrueForRawIp: false),
                Fingerprint = NullIfEmpty(query["fp"]),
                Alpn = SplitCsv(query["alpn"])
            }
        };
    }

    private static NodeProfile ParseWireGuard(string raw)
    {
        var (userInfo, host, port, query, fragment) = SplitUri(raw);
        var localAddrs = SplitCsv(query["address"]) ?? new List<string> { "10.0.0.2/32" };
        var reservedInts = SplitCsv(query["reserved"])?
            .Select(s => int.TryParse(s, out var v) ? (int?)v : null)
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();

        return new NodeProfile
        {
            Protocol = NodeProtocol.WireGuard,
            Name = string.IsNullOrWhiteSpace(fragment) ? $"WG {host}:{port}" : fragment,
            Server = host,
            Port = port,
            WireGuard = new WireGuardOptions
            {
                PrivateKey = Uri.UnescapeDataString(userInfo),
                PeerPublicKey = NullIfEmpty(query["publickey"]) ?? NullIfEmpty(query["pbk"]) ?? string.Empty,
                PreSharedKey = NullIfEmpty(query["presharedkey"]) ?? NullIfEmpty(query["psk"]),
                LocalAddresses = localAddrs,
                Reserved = reservedInts is { Count: > 0 } ? reservedInts : null,
                Mtu = int.TryParse(query["mtu"], out var mtu) && mtu > 0 ? mtu : 1408
            }
        };
    }

    private static NodeProfile ParseSocks(string raw)
    {
        var (userInfo, host, port, _, fragment) = SplitUri(raw);
        var (username, password) = ParseUserPass(userInfo, allowBase64: true);
        return new NodeProfile
        {
            Protocol = NodeProtocol.Socks5,
            Name = string.IsNullOrWhiteSpace(fragment) ? $"SOCKS5 {host}:{port}" : fragment,
            Server = host,
            Port = port,
            Username = username,
            Password = password
        };
    }

    private static NodeProfile ParseHttp(string raw, bool useTls)
    {
        var (userInfo, host, port, query, fragment) = SplitUri(raw);
        var (username, password) = ParseUserPass(userInfo, allowBase64: false);
        return new NodeProfile
        {
            Protocol = NodeProtocol.Http,
            Name = string.IsNullOrWhiteSpace(fragment) ? $"HTTP {host}:{port}" : fragment,
            Server = host,
            Port = port,
            Username = username,
            Password = password,
            Tls = new TlsOptions
            {
                Enabled = useTls,
                ServerName = useTls ? (NullIfEmpty(query["sni"]) ?? host) : null,
                Insecure = IsTruthy(query["insecure"])
            }
        };
    }

    public static string? ToShareLink(NodeProfile node)
    {
        var nameEsc = Uri.EscapeDataString(node.Name);
        switch (node.Protocol)
        {
            case NodeProtocol.Vless:
            {
                var q = BuildQuery(new Dictionary<string, string?>
                {
                    ["encryption"] = "none",
                    ["type"] = node.Transport.Network,
                    ["security"] = node.Tls.RealityEnabled ? "reality" : (node.Tls.Enabled ? "tls" : "none"),
                    ["sni"] = node.Tls.ServerName,
                    ["fp"] = node.Tls.Fingerprint,
                    ["pbk"] = node.Tls.RealityPublicKey,
                    ["sid"] = node.Tls.RealityShortId,
                    ["flow"] = node.Flow,
                    ["alpn"] = node.Tls.Alpn is { Count: > 0 } ? string.Join(",", node.Tls.Alpn) : null,
                    ["host"] = node.Transport.Host,
                    ["path"] = node.Transport.Path,
                    ["serviceName"] = node.Transport.ServiceName,
                    ["allowInsecure"] = node.Tls.Insecure ? "1" : null
                });
                return $"vless://{Uri.EscapeDataString(node.Uuid ?? "")}@{FormatHostForUri(node.Server)}:{node.Port}{q}#{nameEsc}";
            }
            case NodeProtocol.Vmess:
            {
                var obj = new Dictionary<string, object?>
                {
                    ["v"] = "2",
                    ["ps"] = node.Name,
                    ["add"] = node.Server,
                    ["port"] = node.Port.ToString(),
                    ["id"] = node.Uuid ?? "",
                    ["aid"] = node.AlterId.ToString(),
                    ["scy"] = node.Method ?? "auto",
                    ["net"] = node.Transport.Network,
                    ["type"] = "none",
                    ["host"] = node.Transport.Host ?? "",
                    ["path"] = node.Transport.Network == "grpc" ? (node.Transport.ServiceName ?? "") : (node.Transport.Path ?? ""),
                    ["tls"] = node.Tls.Enabled ? "tls" : "",
                    ["sni"] = node.Tls.ServerName ?? "",
                    ["alpn"] = node.Tls.Alpn is { Count: > 0 } ? string.Join(",", node.Tls.Alpn) : "",
                    ["fp"] = node.Tls.Fingerprint ?? ""
                };
                var json = JsonSerializer.Serialize(obj);
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
                return $"vmess://{b64}";
            }
            case NodeProtocol.Trojan:
            {
                var q = BuildQuery(new Dictionary<string, string?>
                {
                    ["type"] = node.Transport.Network,
                    ["sni"] = node.Tls.ServerName,
                    ["fp"] = node.Tls.Fingerprint,
                    ["alpn"] = node.Tls.Alpn is { Count: > 0 } ? string.Join(",", node.Tls.Alpn) : null,
                    ["host"] = node.Transport.Host,
                    ["path"] = node.Transport.Path,
                    ["serviceName"] = node.Transport.ServiceName,
                    ["allowInsecure"] = node.Tls.Insecure ? "1" : null
                });
                return $"trojan://{Uri.EscapeDataString(node.Password ?? "")}@{FormatHostForUri(node.Server)}:{node.Port}{q}#{nameEsc}";
            }
            case NodeProtocol.Shadowsocks:
            {
                var cred = $"{node.Method ?? "aes-256-gcm"}:{node.Password ?? ""}";
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(cred)).TrimEnd('=');
                return $"ss://{b64}@{FormatHostForUri(node.Server)}:{node.Port}#{nameEsc}";
            }
            case NodeProtocol.Hysteria2:
            {
                var q = BuildQuery(new Dictionary<string, string?>
                {
                    ["sni"] = node.Tls.ServerName,
                    ["insecure"] = node.Tls.Insecure ? "1" : null,
                    ["obfs"] = node.ObfsType,
                    ["obfs-password"] = node.ObfsPassword,
                    ["upmbps"] = node.UpMbps?.ToString(),
                    ["downmbps"] = node.DownMbps?.ToString(),
                    ["alpn"] = node.Tls.Alpn is { Count: > 0 } ? string.Join(",", node.Tls.Alpn) : null
                });
                return $"hysteria2://{Uri.EscapeDataString(node.Password ?? "")}@{FormatHostForUri(node.Server)}:{node.Port}{q}#{nameEsc}";
            }
            case NodeProtocol.Tuic:
            {
                var q = BuildQuery(new Dictionary<string, string?>
                {
                    ["sni"] = node.Tls.ServerName,
                    ["congestion_control"] = node.CongestionControl,
                    ["udp_relay_mode"] = node.UdpRelayMode,
                    ["allow_insecure"] = node.Tls.Insecure ? "1" : null,
                    ["alpn"] = node.Tls.Alpn is { Count: > 0 } ? string.Join(",", node.Tls.Alpn) : null
                });
                return $"tuic://{Uri.EscapeDataString(node.Uuid ?? "")}:{Uri.EscapeDataString(node.Password ?? "")}@{FormatHostForUri(node.Server)}:{node.Port}{q}#{nameEsc}";
            }
            case NodeProtocol.AnyTls:
            {
                var q = BuildQuery(new Dictionary<string, string?>
                {
                    ["sni"] = node.Tls.ServerName,
                    ["fp"] = node.Tls.Fingerprint,
                    ["insecure"] = node.Tls.Insecure ? "1" : null,
                    ["alpn"] = node.Tls.Alpn is { Count: > 0 } ? string.Join(",", node.Tls.Alpn) : null
                });
                return $"anytls://{Uri.EscapeDataString(node.Password ?? "")}@{FormatHostForUri(node.Server)}:{node.Port}{q}#{nameEsc}";
            }
            case NodeProtocol.WireGuard when node.WireGuard is not null:
            {
                var q = BuildQuery(new Dictionary<string, string?>
                {
                    ["publickey"] = node.WireGuard.PeerPublicKey,
                    ["presharedkey"] = node.WireGuard.PreSharedKey,
                    ["address"] = string.Join(",", node.WireGuard.LocalAddresses),
                    ["mtu"] = node.WireGuard.Mtu.ToString(),
                    ["reserved"] = node.WireGuard.Reserved is { Count: > 0 } ? string.Join(",", node.WireGuard.Reserved) : null
                });
                return $"wireguard://{Uri.EscapeDataString(node.WireGuard.PrivateKey ?? "")}@{FormatHostForUri(node.Server)}:{node.Port}{q}#{nameEsc}";
            }
            case NodeProtocol.Socks5:
            {
                var auth = !string.IsNullOrEmpty(node.Username)
                    ? $"{Uri.EscapeDataString(node.Username)}:{Uri.EscapeDataString(node.Password ?? "")}@"
                    : "";
                return $"socks5://{auth}{FormatHostForUri(node.Server)}:{node.Port}#{nameEsc}";
            }
            case NodeProtocol.Http:
            {
                var scheme = node.Tls.Enabled ? "https" : "http";
                var auth = !string.IsNullOrEmpty(node.Username)
                    ? $"{Uri.EscapeDataString(node.Username)}:{Uri.EscapeDataString(node.Password ?? "")}@"
                    : "";
                return $"{scheme}://{auth}{FormatHostForUri(node.Server)}:{node.Port}#{nameEsc}";
            }
            default:
                return null;
        }
    }

    private static void ApplyTransportAndTls(NodeProfile node, NameValueCollection query, bool defaultTls)
    {
        var net = (query["type"] ?? "tcp").ToLowerInvariant();
        node.Transport.Network = net switch
        {
            "ws" or "websocket" => "ws",
            "grpc" => "grpc",
            "httpupgrade" => "httpupgrade",
            "h2" or "http" => "http",
            _ => "tcp"
        };
        node.Transport.Host = NullIfEmpty(query["host"]);
        node.Transport.Path = NullIfEmpty(query["path"]);
        node.Transport.ServiceName = NullIfEmpty(query["serviceName"]) ?? NullIfEmpty(query["servicename"]);

        var sec = (query["security"] ?? "").ToLowerInvariant();
        var isReality = sec == "reality" || !string.IsNullOrWhiteSpace(query["pbk"]);
        var isTls = defaultTls || sec is "tls" or "reality" or "xtls" || isReality;

        node.Tls.Enabled = isTls;
        node.Tls.RealityEnabled = isReality;
        node.Tls.RealityPublicKey = NullIfEmpty(query["pbk"]);
        node.Tls.RealityShortId = NullIfEmpty(query["sid"]);
        node.Tls.ServerName = NullIfEmpty(query["sni"]) ?? NullIfEmpty(query["peer"]) ?? (isTls ? node.Server : null);
        node.Tls.Fingerprint = NullIfEmpty(query["fp"]);
        node.Tls.Alpn = SplitCsv(query["alpn"]);
        node.Tls.Insecure = ParseInsecureFlag(query, node.Tls.ServerName ?? node.Server, defaultTrueForRawIp: false);
    }

    private static bool ParseInsecureFlag(NameValueCollection query, string? serverOrSni, bool defaultTrueForRawIp)
    {
        string[] keys = { "insecure", "allowInsecure", "allow_insecure", "skip-cert-verify", "skip_cert_verify" };
        foreach (var k in keys)
        {
            var val = query[k];
            if (!string.IsNullOrWhiteSpace(val))
            {
                return IsTruthy(val);
            }
        }
        return defaultTrueForRawIp && !string.IsNullOrWhiteSpace(serverOrSni) && IPAddress.TryParse(serverOrSni, out _);
    }

    private static (string UserInfo, string Host, int Port, NameValueCollection Query, string Fragment) SplitUri(string raw)
    {
        var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
        var rest = raw[(schemeEnd + 3)..];

        var hashIdx = rest.IndexOf('#');
        var fragment = hashIdx >= 0 ? Uri.UnescapeDataString(rest[(hashIdx + 1)..]) : string.Empty;
        var withoutFrag = hashIdx >= 0 ? rest[..hashIdx] : rest;

        var qIdx = withoutFrag.IndexOf('?');
        var queryStr = qIdx >= 0 ? withoutFrag[(qIdx + 1)..] : string.Empty;
        var authority = qIdx >= 0 ? withoutFrag[..qIdx] : withoutFrag;

        // Remove optional trailing path after host:port
        var slashIdx = authority.IndexOf('/');
        if (slashIdx >= 0)
        {
            authority = authority[..slashIdx];
        }

        string userInfo = string.Empty;
        string hostPort = authority;
        var atIdx = authority.LastIndexOf('@');
        if (atIdx >= 0)
        {
            userInfo = authority[..atIdx];
            hostPort = authority[(atIdx + 1)..];
        }

        var (host, port) = ParseHostPort(hostPort);
        var query = HttpUtility.ParseQueryString(queryStr);
        return (userInfo, host, port, query, fragment);
    }

    private static (string Host, int Port) ParseHostPort(string hostPort)
    {
        hostPort = hostPort.Trim();
        string host;
        string portStr;

        if (hostPort.StartsWith('['))
        {
            var closeBracket = hostPort.IndexOf(']');
            if (closeBracket < 0) throw new FormatException("IPv6 地址缺少 ]");
            host = hostPort[1..closeBracket];
            var after = hostPort[(closeBracket + 1)..];
            portStr = after.StartsWith(':') ? after[1..] : string.Empty;
        }
        else
        {
            var lastColon = hostPort.LastIndexOf(':');
            if (lastColon <= 0) throw new FormatException($"端口缺失: {hostPort}");
            host = hostPort[..lastColon];
            portStr = hostPort[(lastColon + 1)..];
        }

        if (!int.TryParse(portStr, out var port) || port <= 0 || port > 65535)
        {
            throw new FormatException($"端口无效: {portStr}");
        }

        return (host, port);
    }

    private static (string? Username, string? Password) ParseUserPass(string userInfo, bool allowBase64)
    {
        if (string.IsNullOrWhiteSpace(userInfo))
        {
            return (null, null);
        }

        var raw = userInfo;
        if (allowBase64 && !raw.Contains(':') && !raw.Contains('%'))
        {
            try
            {
                raw = DecodeBase64Flexible(raw);
            }
            catch
            {
                // Treat as plain username
            }
        }
        else
        {
            raw = Uri.UnescapeDataString(raw);
        }

        var colon = raw.IndexOf(':');
        if (colon < 0) return (raw, null);
        return (raw[..colon], raw[(colon + 1)..]);
    }

    public static string DecodeBase64Flexible(string input)
    {
        var s = input.Trim().Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        var bytes = Convert.FromBase64String(s);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string FormatHostForUri(string host)
    {
        return host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
    }

    private static string BuildQuery(Dictionary<string, string?> pairs)
    {
        var items = pairs
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}")
            .ToList();
        return items.Count == 0 ? string.Empty : "?" + string.Join("&", items);
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsTruthy(string? value) =>
        value is not null && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static List<string>? SplitCsv(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var list = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return list.Count > 0 ? list : null;
    }

    private static int? ParseMbps(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var digits = new string(value.TakeWhile(c => char.IsDigit(c)).ToArray());
        return int.TryParse(digits, out var v) && v > 0 ? v : null;
    }

    private static string? GetJsonString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return null;
        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString(),
            JsonValueKind.Number => val.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int GetJsonInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return 0;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var n)) return n;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out var s)) return s;
        return 0;
    }

    private static bool GetJsonBool(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return false;
        if (val.ValueKind == JsonValueKind.True) return true;
        if (val.ValueKind == JsonValueKind.String) return IsTruthy(val.GetString());
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var n)) return n != 0;
        return false;
    }
}
