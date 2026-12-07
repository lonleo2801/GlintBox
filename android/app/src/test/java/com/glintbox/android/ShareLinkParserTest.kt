package com.glintbox.android

import com.glintbox.android.core.parser.ShareLinkParser
import com.glintbox.android.model.NodeProtocol
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.io.encoding.Base64
import kotlin.io.encoding.ExperimentalEncodingApi

class ShareLinkParserTest {
    @Test
    fun parseAndRoundTrip_AllSupportedProtocols() {
        val vlessUri = "vless://11111111-2222-3333-4444-555555555555@us.example.com:443?encryption=none&flow=xtls-rprx-vision&security=reality&sni=www.microsoft.com&fp=chrome&pbk=PUBKEY123&sid=abcd&type=tcp#%E7%BE%8E%E5%9B%BD%20Reality"
        val vless = ShareLinkParser.parseSingle(vlessUri)!!
        assertEquals(NodeProtocol.VLESS, vless.protocol)
        assertEquals("US", vless.regionCode)
        assertTrue(vless.tls.realityEnabled)
        assertEquals("PUBKEY123", vless.tls.realityPublicKey)
        val vlessRound = ShareLinkParser.parseSingle(ShareLinkParser.toShareLink(vless)!!)!!
        assertEquals(vless.uuid, vlessRound.uuid)
        assertEquals(vless.tls.realityPublicKey, vlessRound.tls.realityPublicKey)

        @OptIn(ExperimentalEncodingApi::class)
        val vmessJson = """{"v":"2","ps":"日本 Tokyo WS","add":"jp.example.com","port":"443","id":"22222222-3333-4444-5555-666666666666","aid":"0","net":"ws","host":"jp.example.com","path":"/ws","tls":"tls","sni":"jp.example.com"}"""
        @OptIn(ExperimentalEncodingApi::class)
        val vmessUri = "vmess://" + Base64.encode(vmessJson.toByteArray(Charsets.UTF_8))
        val vmess = ShareLinkParser.parseSingle(vmessUri)!!
        assertEquals(NodeProtocol.VMESS, vmess.protocol)
        assertEquals("JP", vmess.regionCode)
        assertEquals("ws", vmess.transport.network)
        val vmessRound = ShareLinkParser.parseSingle(ShareLinkParser.toShareLink(vmess)!!)!!
        assertEquals(vmess.uuid, vmessRound.uuid)

        val trojan = ShareLinkParser.parseSingle("trojan://secret123@hk.example.com:443?sni=hk.example.com&type=grpc&serviceName=tun#香港%20gRPC")!!
        assertEquals(NodeProtocol.TROJAN, trojan.protocol)
        assertEquals("HK", trojan.regionCode)
        assertEquals("grpc", trojan.transport.network)

        @OptIn(ExperimentalEncodingApi::class)
        val ssCred = Base64.encode("aes-256-gcm:sspass".toByteArray(Charsets.UTF_8)).trimEnd('=')
        val ss = ShareLinkParser.parseSingle("ss://$ssCred@sg.example.com:8388#狮城%20SS")!!
        assertEquals(NodeProtocol.SHADOWSOCKS, ss.protocol)
        assertEquals("SG", ss.regionCode)
        assertEquals("aes-256-gcm", ss.method)

        val hy2 = ShareLinkParser.parseSingle("hy2://hypass@198.51.100.10:8443?obfs=salamander&obfs-password=opw&upmbps=50&downmbps=200#HY2")!!
        assertEquals(NodeProtocol.HYSTERIA2, hy2.protocol)
        assertEquals(50, hy2.upMbps)
        assertEquals(200, hy2.downMbps)
        assertTrue(hy2.tls.insecure)

        val tuic = ShareLinkParser.parseSingle("tuic://aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee:tuicpw@de.example.com:443?congestion_control=bbr&alpn=h3#德国%20TUIC")!!
        assertEquals(NodeProtocol.TUIC, tuic.protocol)
        assertEquals("DE", tuic.regionCode)

        val anyTls = ShareLinkParser.parseSingle("anytls://anypw@nl.example.com:443?sni=nl.example.com#荷兰")!!
        assertEquals(NodeProtocol.ANYTLS, anyTls.protocol)
        assertEquals("NL", anyTls.regionCode)

        val wg = ShareLinkParser.parseSingle("wg://PRIVKEY@198.51.100.20:51820?publickey=PEERKEY&address=10.0.0.2/32&mtu=1400&reserved=1,2,3#WG%20US")!!
        assertEquals(NodeProtocol.WIREGUARD, wg.protocol)
        assertNotNull(wg.wireGuard)
        assertEquals(listOf(1, 2, 3), wg.wireGuard?.reserved)
        val wgRound = ShareLinkParser.parseSingle(ShareLinkParser.toShareLink(wg)!!)!!
        assertEquals("PEERKEY", wgRound.wireGuard?.peerPublicKey)

        val socks = ShareLinkParser.parseSingle("socks5://user:pass@127.0.0.1:1080#LocalSocks")!!
        assertEquals(NodeProtocol.SOCKS5, socks.protocol)
        assertEquals("user", socks.username)

        val http = ShareLinkParser.parseSingle("https://u:p@proxy.example.com:8443#HTTPS")!!
        assertEquals(NodeProtocol.HTTP, http.protocol)
        assertTrue(http.tls.enabled)
    }
}
