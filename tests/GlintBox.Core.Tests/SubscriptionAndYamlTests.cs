using System.Text;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;

namespace GlintBox.Core.Tests;

public class SubscriptionAndYamlTests
{
    [Fact]
    public void ClashYamlConverter_ParsesAllCommonProtocols()
    {
        var yaml = """
            proxies:
              - name: "🇺🇸 美国 VLESS"
                type: vless
                server: us1.example.com
                port: 443
                uuid: 11111111-2222-3333-4444-555555555555
                tls: true
                servername: us1.example.com
                client-fingerprint: chrome
                reality-opts:
                  public-key: pubkey123
                  short-id: abcd
              - name: "🇯🇵 日本 Hy2"
                type: hysteria2
                server: jp1.example.com
                port: 443
                password: hypw
                up: "50 Mbps"
                down: "300 Mbps"
                obfs: salamander
                obfs-password: obfsp
              - name: "🇭🇰 香港 SS"
                type: ss
                server: hk1.example.com
                port: 8388
                cipher: aes-256-gcm
                password: sspw
              - name: "🇸🇬 新加坡 WG"
                type: wireguard
                server: sg1.example.com
                port: 51820
                ip: 10.10.0.2
                private-key: privk
                public-key: pubk
                mtu: 1400
            """;

        var res = ClashYamlConverter.Convert(yaml, "sub1");
        Assert.Empty(res.Errors);
        Assert.Equal(4, res.Nodes.Count);
        Assert.Equal("US", res.Nodes[0].RegionCode);
        Assert.True(res.Nodes[0].Tls.RealityEnabled);
        Assert.Equal(NodeProtocol.Hysteria2, res.Nodes[1].Protocol);
        Assert.Equal(300, res.Nodes[1].DownMbps);
        Assert.True(RegionDetector.IsClaudeRestrictedRegion(res.Nodes[2].RegionCode)); // HK is restricted
        Assert.Equal(NodeProtocol.WireGuard, res.Nodes[3].Protocol);
    }

    [Fact]
    public void SubscriptionFetcher_ParsesUserInfoAndBase64Payload()
    {
        var info = SubscriptionFetcher.ParseUserInfoHeader("upload=1073741824; download=2147483648; total=10737418240; expire=1893456000");
        Assert.NotNull(info);
        Assert.Equal(3L * 1024 * 1024 * 1024, info!.UsedBytes);
        Assert.Equal(7L * 1024 * 1024 * 1024, info.RemainingBytes);
        Assert.NotNull(info.ExpireAt);

        var links = "trojan://pw@jp.example.com:443#日本节点\nvless://11111111-1111-1111-1111-111111111111@us.example.com:443?security=tls#美国节点";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(links));
        var fetchRes = new SubscriptionFetchResult();
        SubscriptionFetcher.ParsePayload(b64, "sub2", fetchRes);

        Assert.Equal(2, fetchRes.Nodes.Count);
        Assert.Equal("Base64 分享链接订阅", fetchRes.FormatDetected);
    }

    [Fact]
    public void SingBoxJsonImporter_ExtractsOutboundsAndEndpoints()
    {
        var json = """
            {
              "inbounds": [{"type": "mixed", "tag": "mixed-in", "listen": "127.0.0.1", "listen_port": 7890}],
              "endpoints": [
                {
                  "type": "wireguard",
                  "tag": "SG WireGuard",
                  "address": ["10.0.0.2/32"],
                  "private_key": "priv==",
                  "peers": [{"address": "sg.example.com", "port": 51820, "public_key": "pub=="}]
                }
              ],
              "outbounds": [
                {"type": "direct", "tag": "direct"},
                {"type": "vless", "tag": "US Node", "server": "us.example.com", "server_port": 443, "uuid": "11111111-1111-1111-1111-111111111111", "tls": {"enabled": true}}
              ]
            }
            """;

        Assert.True(SingBoxJsonImporter.LooksLikeFullConfig(json));
        var res = SingBoxJsonImporter.Parse(json);
        Assert.Empty(res.Errors);
        Assert.Equal(2, res.Nodes.Count);
        Assert.Contains(res.Nodes, n => n.Protocol == NodeProtocol.Vless && n.RegionCode == "US");
        Assert.Contains(res.Nodes, n => n.Protocol == NodeProtocol.WireGuard && n.RegionCode == "SG");
    }
}
