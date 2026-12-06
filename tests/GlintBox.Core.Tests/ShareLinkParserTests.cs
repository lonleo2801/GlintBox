using System.Text;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;

namespace GlintBox.Core.Tests;

public class ShareLinkParserTests
{
    [Fact]
    public void ParseVlessReality_AndRoundTrip_Works()
    {
        var link = "vless://11111111-2222-3333-4444-555555555555@us-lax.example.com:443?encryption=none&flow=xtls-rprx-vision&security=reality&sni=www.microsoft.com&fp=chrome&pbk=AbCdEf1234567890&sid=a1b2c3d4&type=tcp#%E7%BE%8E%E5%9B%BD%20Reality";
        var node = ShareLinkParser.ParseSingle(link)!;

        Assert.Equal(NodeProtocol.Vless, node.Protocol);
        Assert.Equal("us-lax.example.com", node.Server);
        Assert.Equal(443, node.Port);
        Assert.Equal("11111111-2222-3333-4444-555555555555", node.Uuid);
        Assert.Equal("xtls-rprx-vision", node.Flow);
        Assert.True(node.Tls.Enabled);
        Assert.True(node.Tls.RealityEnabled);
        Assert.Equal("AbCdEf1234567890", node.Tls.RealityPublicKey);
        Assert.Equal("a1b2c3d4", node.Tls.RealityShortId);
        Assert.Equal("www.microsoft.com", node.Tls.ServerName);
        Assert.Equal("US", node.RegionCode);

        var exported = ShareLinkParser.ToShareLink(node)!;
        var reparsed = ShareLinkParser.ParseSingle(exported)!;
        Assert.Equal(node.Uuid, reparsed.Uuid);
        Assert.Equal(node.Tls.RealityPublicKey, reparsed.Tls.RealityPublicKey);
        Assert.Equal(node.Flow, reparsed.Flow);
    }

    [Fact]
    public void ParseVmessV2RayNJson_AndRoundTrip_Works()
    {
        var json = """{"v":"2","ps":"日本东京 WS","add":"jp.example.com","port":"443","id":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee","aid":"0","scy":"auto","net":"ws","host":"cdn.jp.example.com","path":"/ws","tls":"tls","sni":"cdn.jp.example.com","fp":"chrome"}""";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        var node = ShareLinkParser.ParseSingle($"vmess://{b64}")!;

        Assert.Equal(NodeProtocol.Vmess, node.Protocol);
        Assert.Equal("日本东京 WS", node.Name);
        Assert.Equal("JP", node.RegionCode);
        Assert.Equal("ws", node.Transport.Network);
        Assert.Equal("/ws", node.Transport.Path);
        Assert.Equal("cdn.jp.example.com", node.Transport.Host);
        Assert.True(node.Tls.Enabled);

        var exported = ShareLinkParser.ToShareLink(node)!;
        var reparsed = ShareLinkParser.ParseSingle(exported)!;
        Assert.Equal(node.Uuid, reparsed.Uuid);
        Assert.Equal(node.Server, reparsed.Server);
    }

    [Fact]
    public void ParseShadowsocks_Sip002AndLegacy_Works()
    {
        var userB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("2022-blake3-aes-128-gcm:mySecretKey123")).TrimEnd('=');
        var sip002 = $"ss://{userB64}@sg.example.com:8388#%E6%96%B0%E5%8A%A0%E5%9D%A1SS";
        var node1 = ShareLinkParser.ParseSingle(sip002)!;
        Assert.Equal(NodeProtocol.Shadowsocks, node1.Protocol);
        Assert.Equal("2022-blake3-aes-128-gcm", node1.Method);
        Assert.Equal("mySecretKey123", node1.Password);
        Assert.Equal("SG", node1.RegionCode);

        var legacyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:pass123@hk.example.com:9000")).TrimEnd('=');
        var node2 = ShareLinkParser.ParseSingle($"ss://{legacyB64}#香港SS")!;
        Assert.Equal("hk.example.com", node2.Server);
        Assert.Equal(9000, node2.Port);
        Assert.Equal("HK", node2.RegionCode);
    }

    [Fact]
    public void ParseTrojanHysteria2TuicAnyTlsWireGuardSocksHttp_Works()
    {
        var batch = """
            trojan://trojanpass@uk.example.com:443?sni=uk.example.com&type=grpc&serviceName=grpc_svc#英国Trojan
            hy2://hy2pass@jp.example.com:8443?sni=jp.example.com&obfs=salamander&obfs-password=obfspw&upmbps=50&downmbps=200#日本Hy2
            tuic://12345678-1234-1234-1234-123456789012:tuicpass@us.example.com:443?congestion_control=bbr&udp_relay_mode=native&alpn=h3#美国TUIC
            anytls://anypass@de.example.com:443?sni=de.example.com&fp=chrome#德国AnyTLS
            wg://privateKeyBase64%3D@1.2.3.4:51820?publickey=peerPubKeyBase64%3D&address=10.0.0.2/32&mtu=1420#美国WireGuard
            socks5://user1:pass1@127.0.0.1:1080#本地SOCKS
            https://user2:pass2@proxy.example.com:8443#HTTPS代理
            invalid-line-without-scheme
            """;

        var res = ShareLinkParser.ParseBatch(batch);
        Assert.Equal(7, res.Nodes.Count);
        Assert.Single(res.Errors);

        Assert.Equal(NodeProtocol.Trojan, res.Nodes[0].Protocol);
        Assert.Equal("grpc", res.Nodes[0].Transport.Network);
        Assert.Equal("grpc_svc", res.Nodes[0].Transport.ServiceName);

        Assert.Equal(NodeProtocol.Hysteria2, res.Nodes[1].Protocol);
        Assert.Equal("salamander", res.Nodes[1].ObfsType);
        Assert.Equal(50, res.Nodes[1].UpMbps);
        Assert.Equal(200, res.Nodes[1].DownMbps);

        Assert.Equal(NodeProtocol.Tuic, res.Nodes[2].Protocol);
        Assert.Equal("bbr", res.Nodes[2].CongestionControl);

        Assert.Equal(NodeProtocol.AnyTls, res.Nodes[3].Protocol);
        Assert.Equal("DE", res.Nodes[3].RegionCode);

        Assert.Equal(NodeProtocol.WireGuard, res.Nodes[4].Protocol);
        Assert.NotNull(res.Nodes[4].WireGuard);
        Assert.Equal(1420, res.Nodes[4].WireGuard!.Mtu);

        Assert.Equal(NodeProtocol.Socks5, res.Nodes[5].Protocol);
        Assert.Equal(NodeProtocol.Http, res.Nodes[6].Protocol);
        Assert.True(res.Nodes[6].Tls.Enabled);

        foreach (var node in res.Nodes)
        {
            var uri = ShareLinkParser.ToShareLink(node);
            Assert.False(string.IsNullOrWhiteSpace(uri));
            var re = ShareLinkParser.ParseSingle(uri!);
            Assert.NotNull(re);
            Assert.Equal(node.Protocol, re!.Protocol);
        }
    }

    [Fact]
    public void ParseHysteria2_RawIpDefaultsInsecure_AndHonorsAliases()
    {
        var rawIpHy2 = ShareLinkParser.ParseSingle("hy2://pw123@198.51.100.20:40928?sni=198.51.100.20&obfs=salamander&obfs-password=obfs#IP-HY2")!;
        Assert.True(rawIpHy2.Tls.Insecure);

        var explicitFalse = ShareLinkParser.ParseSingle("hy2://pw123@198.51.100.20:40928?insecure=0#ExplicitSecure")!;
        Assert.False(explicitFalse.Tls.Insecure);

        var aliasAllowInsecure = ShareLinkParser.ParseSingle("vless://11111111-2222-3333-4444-555555555555@host.example.com:443?security=tls&allow_insecure=1#Alias")!;
        Assert.True(aliasAllowInsecure.Tls.Insecure);
    }
}
