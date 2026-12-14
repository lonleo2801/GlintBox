package com.glintbox.android

import com.glintbox.android.remote.ControlCommandMessage
import com.glintbox.android.remote.GlintUdpProtocol
import com.glintbox.android.remote.GlintUdpTunnel
import com.glintbox.android.remote.HostStateMessage
import com.glintbox.android.remote.RelaySignalingClient
import com.glintbox.android.remote.RemoteFrameType
import com.glintbox.android.remote.RemotePairingOffer
import com.glintbox.android.remote.RemoteProtocol
import com.glintbox.android.remote.ui.RemoteTouchMath
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.ServerSocket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import java.util.Random
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference

class RemoteProtocolTest {

    @Test
    fun frameRoundtripEncodeAndRead() {
        val payload = """{"action":"tap","virtualKey":27}""".toByteArray(Charsets.UTF_8)
        val wire = RemoteProtocol.encodeFrame(RemoteFrameType.INPUT_KEY, 0x02, payload)

        assertEquals(RemoteProtocol.HEADER_SIZE + payload.size, wire.size)
        assertEquals(RemoteFrameType.INPUT_KEY, wire[0])
        assertEquals(0x02.toByte(), wire[1])

        val input = ByteArrayInputStream(wire)
        val parsed = RemoteProtocol.readFrame(input)!!
        assertEquals(RemoteFrameType.INPUT_KEY, parsed.type)
        assertEquals(0x02.toByte(), parsed.flags)
        assertArrayEquals(payload, parsed.payload)
        assertNull(RemoteProtocol.readFrame(input))
    }

    @Test
    fun decodeVideoAndAudioPayloadsMatchWindowsLayout() {
        val annexB = byteArrayOf(0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1E)
        val videoBuf = ByteBuffer.allocate(9 + annexB.size).order(ByteOrder.BIG_ENDIAN)
        videoBuf.putLong(123_456_789L)
        videoBuf.put(RemoteProtocol.VIDEO_FLAG_KEYFRAME.toByte())
        videoBuf.put(annexB)

        val video = RemoteProtocol.decodeVideoPayload(videoBuf.array())
        assertEquals(123_456_789L, video.ptsUs)
        assertTrue(video.isKeyframe)
        assertArrayEquals(annexB, video.annexBData)

        val aacAu = byteArrayOf(0x21, 0x10, 0x04, 0x60)
        val audioBuf = ByteBuffer.allocate(8 + aacAu.size).order(ByteOrder.BIG_ENDIAN)
        audioBuf.putLong(987_654L)
        audioBuf.put(aacAu)

        val audio = RemoteProtocol.decodeAudioPayload(audioBuf.array())
        assertEquals(987_654L, audio.ptsUs)
        assertArrayEquals(aacAu, audio.rawAacAu)
    }

    @Test
    fun parsePairingUriValidatesRequiredFields() {
        val fp = "0123456789ABCDEF".repeat(4)
        val uri = "glintbox-rd://pair?v=1&hostId=h123&hostName=My%20PC&fp=$fp&token=tok_abc_123&port=19789&ips=192.168.1.50,10.0.0.8"

        val parsed = RemoteProtocol.run { RemotePairingOffer.parseUri(uri).getOrThrow() }
        assertEquals("h123", parsed.hostId)
        assertEquals("My PC", parsed.hostName)
        assertEquals(fp, parsed.certFingerprintSha256)
        assertEquals("tok_abc_123", parsed.token)
        assertEquals(19789, parsed.port)
        assertEquals(listOf("192.168.1.50", "10.0.0.8"), parsed.lanIps)
        assertEquals(6, parsed.shortCode.length)
        assertTrue(parsed.shortCode.all { it.isDigit() })

        assertTrue(RemotePairingOffer.parseUri("https://example.com").isFailure)
        assertTrue(RemotePairingOffer.parseUri("glintbox-rd://pair?hostId=a&fp=bad&token=t").isFailure)
    }

    @Test
    fun clipboardSha256DeduplicationIsDeterministic() {
        val s1 = RemoteProtocol.sha256Hex("你好 GlintBox 远程桌面")
        val s2 = RemoteProtocol.sha256Hex("你好 GlintBox 远程桌面")
        val s3 = RemoteProtocol.sha256Hex("不同内容")
        assertEquals(64, s1.length)
        assertEquals(s1, s2)
        assertNotEquals(s1, s3)
        assertFalse(s1.isBlank())
    }

    @Test
    fun touchMathMapsLetterboxedZoomedAndPannedCoordinates() {
        // Landscape stage 2400x1080 displaying 16:9 1920x1080 -> fittedW=1920, fittedH=1080, side black bars of 240px each
        val center = RemoteTouchMath.screenToNormalizedVideo(
            touchX = 1200f,
            touchY = 540f,
            stageWidth = 2400f,
            stageHeight = 1080f,
            videoWidth = 1920,
            videoHeight = 1080,
            zoomScale = 1f,
            panX = 0f,
            panY = 0f
        )
        assertEquals(0.5, center.x, 1e-4)
        assertEquals(0.5, center.y, 1e-4)

        val leftBar = RemoteTouchMath.screenToNormalizedVideo(100f, 540f, 2400f, 1080f, 1920, 1080, 1f, 0f, 0f)
        assertEquals(0.0, leftBar.x, 1e-4)

        // At 2x zoom with zero pan, touching right edge of unzoomed box (1200 + 960 = 2160) hits normX = 0.75
        val zoomed = RemoteTouchMath.screenToNormalizedVideo(2160f, 540f, 2400f, 1080f, 1920, 1080, 2f, 0f, 0f)
        assertEquals(0.75, zoomed.x, 1e-4)

        // Panning image +480px right brings left-of-center content under screen center: normX = 0.375
        val panned = RemoteTouchMath.screenToNormalizedVideo(1200f, 540f, 2400f, 1080f, 1920, 1080, 2f, 480f, 0f)
        assertEquals(0.375, panned.x, 1e-4)
    }

    @Test
    fun controlCommandSerializesQualityFpsAndBitrate() {
        val cmd = ControlCommandMessage(command = "set_quality", intValue = 0, fps = 60, bitrateKbps = 20000)
        val raw = RemoteProtocol.json.encodeToString(ControlCommandMessage.serializer(), cmd)
        val decoded = RemoteProtocol.json.decodeFromString(ControlCommandMessage.serializer(), raw)
        assertEquals("set_quality", decoded.command)
        assertEquals(0, decoded.intValue)
        assertEquals(60, decoded.fps)
        assertEquals(20000, decoded.bitrateKbps)
    }

    @Test
    fun parsePairingUriSupportsOptionalRelayAndPreservesV1Compatibility() {
        val fp = "0123456789ABCDEF".repeat(4)
        val v1Uri = "glintbox-rd://pair?v=1&hostId=h1&hostName=PC&fp=$fp&token=t1&port=19789&ips=192.168.1.2"
        val v1 = RemotePairingOffer.parseUri(v1Uri).getOrThrow()
        assertNull(v1.relayServer)
        assertNull(v1.relayToken)

        val relayUri = "$v1Uri&relay=203.0.113.10%3A19790&rtok=my_tok_42"
        val parsed = RemotePairingOffer.parseUri(relayUri).getOrThrow()
        assertEquals("203.0.113.10:19790", parsed.relayServer)
        assertEquals("my_tok_42", parsed.relayToken)
    }

    @Test
    fun relayHmacVectorMatchesWindowsImplementation() {
        val mac = RelaySignalingClient.computeAuthMacBase64(
            accessToken = "secret-key-01",
            nonce = "nonce_abc",
            msgType = "query_hosts",
            subjectId = "client_99"
        )
        assertEquals("EGusndQHEeo2WJzE45jvPea2wgDlnODlrsz+TFszYOE=", mac)
    }

    @Test
    fun relayParseHostPortHandlesIpv4Ipv6TlsAndDefaults() {
        val ep1 = RelaySignalingClient.parseHostPort("1.2.3.4:19790")
        assertNotNull(ep1)
        assertEquals("1.2.3.4", ep1!!.host)
        assertEquals(19790, ep1.port)
        assertFalse(ep1.useTls)

        val ep2 = RelaySignalingClient.parseHostPort("relay.example.com")
        assertNotNull(ep2)
        assertEquals("relay.example.com", ep2!!.host)
        assertEquals(RelaySignalingClient.DEFAULT_PORT, ep2.port)

        val ep3 = RelaySignalingClient.parseHostPort("[240e:1234::1]:19800")
        assertNotNull(ep3)
        assertEquals("240e:1234::1", ep3!!.host)
        assertEquals(19800, ep3.port)

        val ep4 = RelaySignalingClient.parseHostPort("tls://relay.example.com")
        assertNotNull(ep4)
        assertEquals("relay.example.com", ep4!!.host)
        assertEquals(443, ep4.port)
        assertTrue(ep4.useTls)

        assertNull(RelaySignalingClient.parseHostPort(""))
    }

    @Test
    fun relayBindDataTunnelHasZeroOverReadBeforeTls() {
        val tlsSentinel = byteArrayOf(0x16, 0x03, 0x01, 0x00, 0x05, 0x11, 0x22, 0x33, 0x44, 0x55)
        val server = ServerSocket(0)
        val executor = Executors.newSingleThreadExecutor()
        try {
            val port = server.localPort
            val future = executor.submit<String> {
                server.accept().use { client ->
                    val hello = """{"type":"hello","version":1,"nonce":"n123","observedIp":"127.0.0.1","udpPort":0}"""
                    RelaySignalingClient.writeFrameBytes(client.outputStream, hello.toByteArray(StandardCharsets.UTF_8))

                    val reqBytes = RelaySignalingClient.readFrameBytes(client.inputStream)!!
                    val reqJson = String(reqBytes, StandardCharsets.UTF_8)

                    val bound = """{"type":"bound","ok":true,"sessionId":"sess1"}"""
                        .toByteArray(StandardCharsets.UTF_8)
                    val frame = ByteArray(4 + bound.size + tlsSentinel.size)
                    ByteBuffer.wrap(frame, 0, 4).order(ByteOrder.BIG_ENDIAN).putInt(bound.size)
                    System.arraycopy(bound, 0, frame, 4, bound.size)
                    System.arraycopy(tlsSentinel, 0, frame, 4 + bound.size, tlsSentinel.size)
                    client.outputStream.write(frame)
                    client.outputStream.flush()
                    reqJson
                }
            }

            val sock = RelaySignalingClient.bindDataTunnel(
                serverAddress = "127.0.0.1:$port",
                accessToken = "tok-xyz",
                sessionId = "sess1",
                role = "client",
                bindToken = "btok1"
            )
            sock.use { s ->
                val actual = ByteArray(tlsSentinel.size)
                var read = 0
                while (read < actual.size) {
                    val n = s.inputStream.read(actual, read, actual.size - read)
                    assertTrue(n > 0)
                    read += n
                }
                assertArrayEquals(tlsSentinel, actual)
            }
            val capturedReq = future.get()
            assertTrue(capturedReq.contains("\"bind_tunnel\""))
            assertTrue(capturedReq.contains("\"sess1\""))
        } finally {
            server.close()
            executor.shutdownNow()
        }
    }

    @Test
    fun hostStateMessageParsesOptionalTextInputFocusFieldsSafely() {
        val legacyJson = """{"privacyCurtainActive":false,"audioEnabled":true}"""
        val legacy = RemoteProtocol.json.decodeFromString(HostStateMessage.serializer(), legacyJson)
        assertFalse(legacy.textInputFocused)
        assertEquals(0L, legacy.textInputFocusSeq)

        val focusJson = """{"privacyCurtainActive":false,"audioEnabled":true,"textInputFocused":true,"textInputFocusSeq":7}"""
        val focused = RemoteProtocol.json.decodeFromString(HostStateMessage.serializer(), focusJson)
        assertTrue(focused.textInputFocused)
        assertEquals(7L, focused.textInputFocusSeq)
    }

    @Test
    fun udpProtocolComputeConnIdAndHeaderRoundtripMatchesWindowsSpec() {
        // Must equal C# GlintUdpProtocol.ComputeConnId("abc") == 0xBA7816BFu
        val connId = GlintUdpProtocol.computeConnId("abc")
        assertEquals(0xBA7816BFL, connId)

        val payload = "hello-kotlin-udp".toByteArray(StandardCharsets.UTF_8)
        val pkt = GlintUdpProtocol.buildPacket(
            type = GlintUdpProtocol.TYPE_DATA,
            connId = connId,
            seq = 17L,
            ack = 15L,
            sackMask = 0x80000003L,
            recvWin = 420,
            payload = payload
        )
        assertEquals(GlintUdpProtocol.HEADER_SIZE + payload.size, pkt.size)
        assertEquals(GlintUdpProtocol.MAGIC_0, pkt[0])
        assertEquals(GlintUdpProtocol.MAGIC_1, pkt[1])

        val hdr = GlintUdpProtocol.tryParseHeader(pkt)
        assertNotNull(hdr)
        assertEquals(GlintUdpProtocol.TYPE_DATA, hdr!!.type)
        assertEquals(connId, hdr.connId)
        assertEquals(17L, hdr.seq)
        assertEquals(15L, hdr.ack)
        assertEquals(0x80000003L, hdr.sackMask)
        assertEquals(420, hdr.recvWin)
        assertEquals(payload.size, hdr.payloadLen)
    }

    @Test
    fun udpPunchAndLoopbackSocketBridgeTransfer128KbCleanly() {
        val localhost = InetAddress.getByName("127.0.0.1")
        val sockA = DatagramSocket(0, localhost)
        val sockB = DatagramSocket(0, localhost)
        val epA = "127.0.0.1:${sockA.localPort}"
        val epB = "127.0.0.1:${sockB.localPort}"
        val sessionId = "android-loopback-p2p-session"
        val cookie = "punch-cookie-9876"

        val pool = Executors.newFixedThreadPool(4)
        try {
            val fA = pool.submit<Pair<GlintUdpTunnel, java.net.InetSocketAddress>?> {
                GlintUdpTunnel.punchAndConnect(sockA, sessionId, epB, cookie, timeoutMs = 3000)
            }
            val fB = pool.submit<Pair<GlintUdpTunnel, java.net.InetSocketAddress>?> {
                GlintUdpTunnel.punchAndConnect(sockB, sessionId, epA, cookie, timeoutMs = 3000)
            }

            val resA = fA.get()
            val resB = fB.get()
            assertNotNull(resA)
            assertNotNull(resB)

            val tunnelA = resA!!.first
            val tunnelB = resB!!.first
            val bridgeA = tunnelA.createLoopbackSocketBridge()

            val payload = ByteArray(128 * 1024)
            Random(13579).nextBytes(payload)

            val recvFuture = pool.submit<ByteArray> {
                val out = ByteArray(payload.size)
                var off = 0
                while (off < out.size) {
                    val chunk = tunnelB.readChunk() ?: break
                    System.arraycopy(chunk, 0, out, off, chunk.size)
                    off += chunk.size
                }
                assertEquals(out.size, off)
                out
            }

            bridgeA.clientSocket.outputStream.write(payload)
            bridgeA.clientSocket.outputStream.flush()

            val actual = recvFuture.get()
            val expectedSha = MessageDigest.getInstance("SHA-256").digest(payload)
            val actualSha = MessageDigest.getInstance("SHA-256").digest(actual)
            assertArrayEquals(expectedSha, actualSha)

            bridgeA.close()
            tunnelB.close()
        } finally {
            runCatching { sockA.close() }
            runCatching { sockB.close() }
            pool.shutdownNow()
        }
    }

    @Test
    fun udpPunchAndConnectWinsViaExtraCandidateWhenPrimaryEndpointUnreachable() {
        val localhost = InetAddress.getByName("127.0.0.1")
        val sockA = DatagramSocket(0, localhost)
        val sockB = DatagramSocket(0, localhost)
        val epA = "127.0.0.1:${sockA.localPort}"
        val epB = "127.0.0.1:${sockB.localPort}"
        val sessionId = "android-extra-cand-p2p"
        val cookie = "cand-cookie-1122"

        val pool = Executors.newFixedThreadPool(2)
        try {
            val fA = pool.submit<Pair<GlintUdpTunnel, java.net.InetSocketAddress>?> {
                GlintUdpTunnel.punchAndConnect(
                    socket = sockA,
                    sessionId = sessionId,
                    peerUdpEndpoint = "127.0.0.1:1",
                    punchCookie = cookie,
                    timeoutMs = 3000,
                    extraPeerEndpoints = listOf(epB)
                )
            }
            val fB = pool.submit<Pair<GlintUdpTunnel, java.net.InetSocketAddress>?> {
                GlintUdpTunnel.punchAndConnect(
                    socket = sockB,
                    sessionId = sessionId,
                    peerUdpEndpoint = "127.0.0.1:2",
                    punchCookie = cookie,
                    timeoutMs = 3000,
                    extraPeerEndpoints = listOf(epA)
                )
            }

            val resA = fA.get()
            val resB = fB.get()
            assertNotNull(resA)
            assertNotNull(resB)

            val msg = "LAN-Candidate-Win".toByteArray(StandardCharsets.UTF_8)
            resA!!.first.write(msg)
            val chunk = resB!!.first.readChunk()
            assertNotNull(chunk)
            assertArrayEquals(msg, chunk)

            resA.first.close()
            resB.first.close()
        } finally {
            runCatching { sockA.close() }
            runCatching { sockB.close() }
            pool.shutdownNow()
        }
    }

    @Test
    fun glintUdpTunnelTailLossProbeRecoversFast() {
        val connId = GlintUdpProtocol.computeConnId("kotlin-tlp-tail-recovery")
        val pool = Executors.newCachedThreadPool()
        val tunnelARef = AtomicReference<GlintUdpTunnel?>(null)
        val tunnelBRef = AtomicReference<GlintUdpTunnel?>(null)
        val dropTailOnce = AtomicBoolean(false)

        val tunnelA = GlintUdpTunnel(
            connId = connId,
            sendRawPacket = { pkt, len ->
                val copy = pkt.copyOf(len)
                val hdr = GlintUdpProtocol.tryParseHeader(copy)
                if (hdr != null &&
                    hdr.type == GlintUdpProtocol.TYPE_DATA &&
                    hdr.seq == 3L &&
                    dropTailOnce.compareAndSet(true, false)
                ) {
                    return@GlintUdpTunnel
                }
                pool.execute {
                    Thread.sleep(4L)
                    tunnelBRef.get()?.onDatagramReceived(copy, copy.size)
                }
            }
        )
        val tunnelB = GlintUdpTunnel(
            connId = connId,
            sendRawPacket = { pkt, len ->
                val copy = pkt.copyOf(len)
                pool.execute {
                    Thread.sleep(4L)
                    tunnelARef.get()?.onDatagramReceived(copy, copy.size)
                }
            }
        )
        tunnelARef.set(tunnelA)
        tunnelBRef.set(tunnelB)

        try {
            val warmup = ByteArray(GlintUdpProtocol.MSS + 100)
            Random(111).nextBytes(warmup)
            tunnelA.write(warmup)
            var warmRead = 0
            while (warmRead < warmup.size) {
                val c = tunnelB.readChunk()!!
                warmRead += c.size
            }
            Thread.sleep(35L)

            dropTailOnce.set(true)
            val tail = ByteArray(120)
            Random(222).nextBytes(tail)

            val startNs = System.nanoTime()
            tunnelA.write(tail)
            val received = tunnelB.readChunk()!!
            val elapsedMs = (System.nanoTime() - startNs) / 1_000_000L

            assertArrayEquals(tail, received)
            assertTrue("Expected TLP retransmit, actual=${tunnelA.retransmits}", tunnelA.retransmits >= 1L)
            assertTrue("Tail loss recovery took ${elapsedMs}ms, expected < 250ms via TLP", elapsedMs < 250L)
        } finally {
            tunnelA.close()
            tunnelB.close()
            pool.shutdownNow()
        }
    }

    @Test
    fun glintUdpTunnelInFlightSpanStaysBoundedUnderSackHole() {
        val connId = GlintUdpProtocol.computeConnId("kotlin-span-bound-sack-hole")
        val pool = Executors.newCachedThreadPool()
        val tunnelARef = AtomicReference<GlintUdpTunnel?>(null)
        val tunnelBRef = AtomicReference<GlintUdpTunnel?>(null)
        val heldSeq1 = AtomicReference<ByteArray?>(null)
        val seq1Released = AtomicBoolean(false)

        val tunnelA = GlintUdpTunnel(
            connId = connId,
            sendRawPacket = { pkt, len ->
                val copy = pkt.copyOf(len)
                val hdr = GlintUdpProtocol.tryParseHeader(copy)
                if (hdr != null &&
                    hdr.type == GlintUdpProtocol.TYPE_DATA &&
                    hdr.seq == 1L &&
                    !seq1Released.get()
                ) {
                    heldSeq1.compareAndSet(null, copy)
                    return@GlintUdpTunnel
                }
                pool.execute {
                    tunnelBRef.get()?.onDatagramReceived(copy, copy.size)
                }
            }
        )
        val tunnelB = GlintUdpTunnel(
            connId = connId,
            sendRawPacket = { pkt, len ->
                val copy = pkt.copyOf(len)
                pool.execute {
                    tunnelARef.get()?.onDatagramReceived(copy, copy.size)
                }
            }
        )
        tunnelARef.set(tunnelA)
        tunnelBRef.set(tunnelB)

        try {
            val payload = ByteArray(180 * 1024)
            Random(333).nextBytes(payload)

            val writeFuture = pool.submit {
                tunnelA.write(payload)
            }
            val readFuture = pool.submit<ByteArray> {
                val out = ByteArray(payload.size)
                var off = 0
                while (off < out.size) {
                    val c = tunnelB.readChunk() ?: break
                    System.arraycopy(c, 0, out, off, c.size)
                    off += c.size
                }
                assertEquals(out.size, off)
                out
            }

            Thread.sleep(90L)
            assertFalse("Sender must pause when seq 1 is unacked instead of overflowing receiver OOO window", writeFuture.isDone)
            val span = tunnelA.inFlightPackets
            assertTrue("Expected bounded inFlightPackets in 1..128, got $span", span in 1..128)

            seq1Released.set(true)
            val released = heldSeq1.getAndSet(null)
            assertNotNull(released)
            tunnelB.onDatagramReceived(released!!, released.size)

            writeFuture.get()
            val actual = readFuture.get()
            val shaExpected = MessageDigest.getInstance("SHA-256").digest(payload)
            val shaActual = MessageDigest.getInstance("SHA-256").digest(actual)
            assertArrayEquals(shaExpected, shaActual)
        } finally {
            tunnelA.close()
            tunnelB.close()
            pool.shutdownNow()
        }
    }
}
