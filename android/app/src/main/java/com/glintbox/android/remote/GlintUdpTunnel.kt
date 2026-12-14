package com.glintbox.android.remote

import java.io.Closeable
import java.io.EOFException
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import java.util.ArrayDeque
import java.util.concurrent.Executors
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference

data class GlintUdpHeader(
    val type: Byte,
    val connId: Long,
    val seq: Long,
    val ack: Long,
    val sackMask: Long,
    val recvWin: Int,
    val payloadLen: Int
)

object GlintUdpProtocol {
    const val MAGIC_0: Byte = 0x47 // 'G'
    const val MAGIC_1: Byte = 0x55 // 'U'
    const val HEADER_SIZE = 24
    const val MSS = 1176
    const val MAX_PACKET_SIZE = HEADER_SIZE + MSS

    const val TYPE_PUNCH: Byte = 0x01
    const val TYPE_PUNCH_ACK: Byte = 0x02
    const val TYPE_DATA: Byte = 0x10
    const val TYPE_ACK: Byte = 0x11
    const val TYPE_PING: Byte = 0x12
    const val TYPE_CLOSE: Byte = 0x13

    fun computeConnId(sessionId: String): Long {
        val trimmed = sessionId.trim()
        if (trimmed.isEmpty()) return 0L
        val hash = MessageDigest.getInstance("SHA-256")
            .digest(trimmed.toByteArray(StandardCharsets.UTF_8))
        return ((hash[0].toLong() and 0xFFL) shl 24) or
            ((hash[1].toLong() and 0xFFL) shl 16) or
            ((hash[2].toLong() and 0xFFL) shl 8) or
            (hash[3].toLong() and 0xFFL)
    }

    fun seqDiff(a: Long, b: Long): Int = a.toInt() - b.toInt()

    fun buildPacket(
        type: Byte,
        connId: Long,
        seq: Long,
        ack: Long,
        sackMask: Long,
        recvWin: Int,
        payload: ByteArray = ByteArray(0),
        payloadOffset: Int = 0,
        payloadLength: Int = payload.size
    ): ByteArray {
        require(payloadLength in 0..MSS) { "Payload $payloadLength exceeds MSS $MSS" }
        val packet = ByteArray(HEADER_SIZE + payloadLength)
        val bb = ByteBuffer.wrap(packet).order(ByteOrder.BIG_ENDIAN)
        bb.put(MAGIC_0)
        bb.put(MAGIC_1)
        bb.put(type)
        bb.put(0.toByte())
        bb.putInt(connId.toInt())
        bb.putInt(seq.toInt())
        bb.putInt(ack.toInt())
        bb.putInt(sackMask.toInt())
        bb.putShort(recvWin.coerceIn(0, 65535).toShort())
        bb.putShort(payloadLength.toShort())
        if (payloadLength > 0) {
            System.arraycopy(payload, payloadOffset, packet, HEADER_SIZE, payloadLength)
        }
        return packet
    }

    fun tryParseHeader(src: ByteArray, length: Int = src.size): GlintUdpHeader? {
        if (length < HEADER_SIZE || length > src.size) return null
        if (src[0] != MAGIC_0 || src[1] != MAGIC_1) return null
        val bb = ByteBuffer.wrap(src, 0, length).order(ByteOrder.BIG_ENDIAN)
        bb.position(2)
        val type = bb.get()
        bb.get() // flags
        val connId = bb.int.toLong() and 0xFFFFFFFFL
        val seq = bb.int.toLong() and 0xFFFFFFFFL
        val ack = bb.int.toLong() and 0xFFFFFFFFL
        val sackMask = bb.int.toLong() and 0xFFFFFFFFL
        val recvWin = bb.short.toInt() and 0xFFFF
        val payloadLen = bb.short.toInt() and 0xFFFF
        if (payloadLen > MSS || HEADER_SIZE + payloadLen > length) return null
        return GlintUdpHeader(type, connId, seq, ack, sackMask, recvWin, payloadLen)
    }
}

class LoopbackUdpBridge(
    val clientSocket: Socket,
    private val peerSocket: Socket,
    private val tunnel: GlintUdpTunnel,
    private val extraCloseable: Closeable? = null
) : Closeable {
    private val closed = AtomicBoolean(false)

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        runCatching { clientSocket.close() }
        runCatching { peerSocket.close() }
        runCatching { tunnel.close() }
        runCatching { extraCloseable?.close() }
    }
}

class GlintUdpTunnel(
    val connId: Long,
    private val sendRawPacket: (ByteArray, Int) -> Unit,
    private val onClosed: (() -> Unit)? = null
) : Closeable {

    companion object {
        private const val INITIAL_CWND = 24.0
        private const val MIN_CWND = 12.0
        private const val MAX_CWND = 128.0
        private const val INITIAL_RTO_MS = 150
        private const val MIN_RTO_MS = 25
        private const val MAX_RTO_MS = 350
        private const val TIMER_INTERVAL_MS = 8L
        private const val MIN_TLP_MS = 25L
        private const val MAX_TLP_MS = 75L
        private const val PACE_BUCKET_CAPACITY = 10.0
        private const val PACE_PACKETS_PER_MS = 6.0
        private const val PING_INTERVAL_MS = 4000L
        private const val DEAD_PEER_TIMEOUT_MS = 25000L
        private const val MAX_RECV_PACKETS = 512
        private val EOF_SENTINEL = ByteArray(0)

        private fun nowMs(): Long = System.nanoTime() / 1_000_000L

        fun punchAndConnect(
            socket: DatagramSocket,
            sessionId: String,
            peerUdpEndpoint: String?,
            punchCookie: String,
            timeoutMs: Int = 2200,
            extraPeerEndpoints: List<String> = emptyList()
        ): Pair<GlintUdpTunnel, InetSocketAddress>? {
            val trimmedCookie = punchCookie.trim()
            if (trimmedCookie.isEmpty()) return null

            val rawCandidates = buildList {
                if (!peerUdpEndpoint.isNullOrBlank()) add(peerUdpEndpoint)
                addAll(extraPeerEndpoints)
            }
            val candidateEps = mutableListOf<InetSocketAddress>()
            val seenEps = HashSet<String>()
            for (raw in rawCandidates) {
                val ep = RelaySignalingClient.parseHostPort(raw) ?: continue
                if (ep.port !in 1..65535) continue
                val addr = runCatching {
                    val addrs = InetAddress.getAllByName(ep.host)
                    addrs.firstOrNull { it is Inet4Address } ?: addrs.first()
                }.getOrNull() ?: continue
                val sockAddr = InetSocketAddress(addr, ep.port)
                val key = "${addr.hostAddress}:${ep.port}"
                if (seenEps.add(key)) {
                    candidateEps.add(sockAddr)
                }
            }
            if (candidateEps.isEmpty()) return null

            val connId = GlintUdpProtocol.computeConnId(sessionId)
            val cookieBytes = trimmedCookie.toByteArray(StandardCharsets.UTF_8)
            val punchPkt = GlintUdpProtocol.buildPacket(
                GlintUdpProtocol.TYPE_PUNCH, connId, 0L, 0L, 0L, 512, cookieBytes
            )
            val punchAckPkt = GlintUdpProtocol.buildPacket(
                GlintUdpProtocol.TYPE_PUNCH_ACK, connId, 0L, 0L, 0L, 512, cookieBytes
            )

            val stopSending = AtomicBoolean(false)
            val targetLock = Any()
            var lockedEp: InetSocketAddress? = null
            val sendThread = Thread({
                while (!stopSending.get()) {
                    val locked = synchronized(targetLock) { lockedEp }
                    if (locked != null) {
                        runCatching {
                            socket.send(DatagramPacket(punchPkt, punchPkt.size, locked.address, locked.port))
                        }
                    } else {
                        for (ep in candidateEps) {
                            runCatching {
                                socket.send(DatagramPacket(punchPkt, punchPkt.size, ep.address, ep.port))
                            }
                        }
                    }
                    runCatching { Thread.sleep(80L) }
                }
            }, "GlintUdpPunchTx").apply {
                isDaemon = true
                start()
            }

            var gotPunch = false
            var gotAck = false
            var initialDataPkt: ByteArray? = null
            val deadline = System.currentTimeMillis() + timeoutMs.toLong()
            val buf = ByteArray(GlintUdpProtocol.MAX_PACKET_SIZE + 64)

            try {
                while (System.currentTimeMillis() < deadline) {
                    val rem = (deadline - System.currentTimeMillis()).toInt().coerceIn(1, 150)
                    socket.soTimeout = rem
                    val dp = DatagramPacket(buf, buf.size)
                    try {
                        socket.receive(dp)
                    } catch (_: SocketTimeoutException) {
                        continue
                    }

                    val header = GlintUdpProtocol.tryParseHeader(dp.data, dp.length) ?: continue
                    if (header.connId != connId) continue

                    val payloadMatch = header.payloadLen == cookieBytes.size &&
                        payloadEquals(dp.data, GlintUdpProtocol.HEADER_SIZE, cookieBytes)

                    when (header.type) {
                        GlintUdpProtocol.TYPE_PUNCH -> {
                            if (!payloadMatch) continue
                            gotPunch = true
                            val senderEp = InetSocketAddress(dp.address, dp.port)
                            synchronized(targetLock) { lockedEp = senderEp }
                            runCatching {
                                socket.send(DatagramPacket(punchAckPkt, punchAckPkt.size, senderEp.address, senderEp.port))
                                socket.send(DatagramPacket(punchAckPkt, punchAckPkt.size, senderEp.address, senderEp.port))
                            }
                        }

                        GlintUdpProtocol.TYPE_PUNCH_ACK -> {
                            if (!payloadMatch) continue
                            val senderEp = InetSocketAddress(dp.address, dp.port)
                            synchronized(targetLock) { lockedEp = senderEp }
                            gotAck = true
                            runCatching {
                                socket.send(DatagramPacket(punchAckPkt, punchAckPkt.size, senderEp.address, senderEp.port))
                            }
                            break
                        }

                        GlintUdpProtocol.TYPE_DATA -> {
                            if (!gotPunch) continue
                            val senderEp = InetSocketAddress(dp.address, dp.port)
                            synchronized(targetLock) { lockedEp = senderEp }
                            initialDataPkt = dp.data.copyOf(dp.length)
                            gotAck = true
                            break
                        }
                    }
                }
            } catch (_: Throwable) {
            } finally {
                stopSending.set(true)
                runCatching { sendThread.interrupt() }
                runCatching { sendThread.join(250) }
            }

            if (!gotAck) {
                return null
            }

            runCatching {
                socket.sendBufferSize = 1024 * 1024
                socket.receiveBufferSize = 1024 * 1024
                socket.soTimeout = 0
            }

            val finalEp = synchronized(targetLock) { lockedEp } ?: candidateEps.first()
            val remoteEpRef = AtomicReference(finalEp)

            val closedFlag = AtomicBoolean(false)
            val tunnel = GlintUdpTunnel(
                connId = connId,
                sendRawPacket = { pkt, len ->
                    if (!closedFlag.get()) {
                        val ep = remoteEpRef.get()
                        runCatching {
                            socket.send(DatagramPacket(pkt, len, ep.address, ep.port))
                        }
                    }
                },
                onClosed = {
                    if (closedFlag.compareAndSet(false, true)) {
                        runCatching { socket.close() }
                    }
                }
            )

            initialDataPkt?.let { tunnel.onDatagramReceived(it, it.size) }

            Thread({
                val rxBuf = ByteArray(GlintUdpProtocol.MAX_PACKET_SIZE + 64)
                try {
                    while (!closedFlag.get() && !socket.isClosed) {
                        val dp = DatagramPacket(rxBuf, rxBuf.size)
                        socket.receive(dp)
                        val hdr = GlintUdpProtocol.tryParseHeader(dp.data, dp.length) ?: continue
                        if (hdr.connId != connId) continue
                        if (hdr.type == GlintUdpProtocol.TYPE_PUNCH &&
                            hdr.payloadLen == cookieBytes.size &&
                            payloadEquals(dp.data, GlintUdpProtocol.HEADER_SIZE, cookieBytes)
                        ) {
                            remoteEpRef.set(InetSocketAddress(dp.address, dp.port))
                            runCatching {
                                socket.send(DatagramPacket(punchAckPkt, punchAckPkt.size, dp.address, dp.port))
                            }
                        }
                        tunnel.onDatagramReceived(dp.data, dp.length)
                    }
                } catch (_: Throwable) {
                    tunnel.close()
                }
            }, "GlintUdpRx").apply {
                isDaemon = true
                start()
            }

            return tunnel to finalEp
        }

        private fun payloadEquals(src: ByteArray, offset: Int, expected: ByteArray): Boolean {
            if (offset + expected.size > src.size) return false
            for (i in expected.indices) {
                if (src[offset + i] != expected[i]) return false
            }
            return true
        }
    }

    private class SentSegment(
        val seq: Long,
        val data: ByteArray,
        val firstSentMs: Long,
        var lastSentMs: Long,
        var currentRtoMs: Int,
        var txCount: Int = 1,
        var fastAckSkips: Int = 0
    )

    private val lock = Object()
    private val paceLock = Any()
    private val recvQueue = LinkedBlockingQueue<ByteArray>()
    private val unacked = LinkedHashMap<Long, SentSegment>()
    private val sendOrder = ArrayDeque<Long>()

    private var nextSendSeq = 1L
    private var lastObservedAck = 0L
    private var cwnd = INITIAL_CWND
    private var peerRecvWin = 512
    private var lastCwndCutMs = 0L
    private var lastAckAdvanceMs = nowMs()
    private var hasRttSample = false
    private var srttMs = 0.0
    private var rttVarMs = 0.0
    private var rtoMs = INITIAL_RTO_MS
    private var paceTokens = PACE_BUCKET_CAPACITY
    private var lastPaceRefillMs = lastAckAdvanceMs

    private val ooo = HashMap<Long, ByteArray>()
    private var recvNextSeq = 1L
    private val queuedReadSegments = AtomicInteger(0)
    private var contiguousSinceLastAck = 0
    private var oooAckBaseSeq = 0L
    private var oooPacketsForBase = 0
    private var lastSentSackMask = 0L
    private var lastOooAckMs = 0L
    private var ackDirty = false
    private var peerClosed = false
    private var fatalError: Throwable? = null
    private var disposed = false

    private var lastTxMs = lastAckAdvanceMs
    private var lastRxMs = lastAckAdvanceMs
    private val txBytesCounter = AtomicLong(0)
    private val rxBytesCounter = AtomicLong(0)
    private val retransmitsCounter = AtomicLong(0)

    val txBytes: Long get() = txBytesCounter.get()
    val rxBytes: Long get() = rxBytesCounter.get()
    val retransmits: Long get() = retransmitsCounter.get()
    val smoothedRttMs: Int get() = synchronized(lock) { if (hasRttSample) kotlin.math.round(srttMs).toInt() else 0 }
    val inFlightPackets: Int get() = synchronized(lock) { getInFlightSpanLocked() }

    private val timerExecutor = Executors.newSingleThreadScheduledExecutor { r ->
        Thread(r, "GlintUdpTimer").apply { isDaemon = true }
    }

    init {
        timerExecutor.scheduleWithFixedDelay(
            { runTimerTick() },
            TIMER_INTERVAL_MS,
            TIMER_INTERVAL_MS,
            TimeUnit.MILLISECONDS
        )
    }

    private fun getInFlightSpanLocked(): Int {
        while (sendOrder.isNotEmpty() && !unacked.containsKey(sendOrder.first())) {
            sendOrder.removeFirst()
        }
        if (sendOrder.isEmpty()) return 0
        val oldest = sendOrder.first()
        return maxOf(0, GlintUdpProtocol.seqDiff(nextSendSeq, oldest))
    }

    fun write(data: ByteArray, offset: Int = 0, length: Int = data.size) {
        if (length <= 0) return
        var pos = offset
        val end = offset + length
        while (pos < end) {
            val chunkLen = minOf(GlintUdpProtocol.MSS, end - pos)
            val payload = data.copyOfRange(pos, pos + chunkLen)
            pos += chunkLen

            var packet: ByteArray
            synchronized(lock) {
                while (true) {
                    if (disposed) throw IOException("UDP tunnel closed")
                    fatalError?.let { throw IOException("UDP tunnel faulted", it) }
                    if (peerClosed) throw IOException("UDP tunnel closed by peer")

                    val inFlightSpan = getInFlightSpanLocked()
                    val rwin = if (peerRecvWin == 0) 1 else peerRecvWin
                    val effectiveWin = maxOf(1, minOf(cwnd.toInt(), rwin))
                    val maxSpan = minOf(effectiveWin, MAX_RECV_PACKETS - 16)
                    if (inFlightSpan < maxSpan && unacked.size < effectiveWin) {
                        val now = nowMs()
                        if (unacked.isEmpty()) {
                            lastAckAdvanceMs = now
                        }
                        val seq = nextSendSeq
                        nextSendSeq = (nextSendSeq + 1L) and 0xFFFFFFFFL
                        unacked[seq] = SentSegment(
                            seq = seq,
                            data = payload,
                            firstSentMs = now,
                            lastSentMs = now,
                            currentRtoMs = rtoMs
                        )
                        sendOrder.addLast(seq)

                        val ack = (recvNextSeq - 1L) and 0xFFFFFFFFL
                        val sack = buildSackMaskLocked(ack)
                        val advWin = buildRecvWinLocked()
                        ackDirty = false
                        contiguousSinceLastAck = 0
                        lastTxMs = now

                        packet = GlintUdpProtocol.buildPacket(
                            GlintUdpProtocol.TYPE_DATA,
                            connId,
                            seq,
                            ack,
                            sack,
                            advWin,
                            payload
                        )
                        break
                    }
                    try {
                        lock.wait(25)
                    } catch (ie: InterruptedException) {
                        throw IOException("UDP tunnel write interrupted", ie)
                    }
                }
            }

            txBytesCounter.addAndGet(payload.size.toLong())
            sendRawSafe(packet)

            if (pos < end) {
                var shouldPaceDelay: Boolean
                synchronized(paceLock) {
                    val nowPace = nowMs()
                    val elapsed = maxOf(0L, nowPace - lastPaceRefillMs)
                    if (elapsed > 0L) {
                        paceTokens = minOf(PACE_BUCKET_CAPACITY, paceTokens + elapsed * PACE_PACKETS_PER_MS)
                        lastPaceRefillMs = nowPace
                    }
                    paceTokens -= 1.0
                    shouldPaceDelay = paceTokens < 0.0
                    if (shouldPaceDelay) {
                        paceTokens = 0.0
                        lastPaceRefillMs = nowPace
                    }
                }
                if (shouldPaceDelay) {
                    try {
                        Thread.sleep(1L)
                    } catch (ie: InterruptedException) {
                        throw IOException("UDP tunnel write interrupted", ie)
                    }
                }
            }
        }
    }

    fun readChunk(): ByteArray? {
        val chunk = try {
            recvQueue.take()
        } catch (_: InterruptedException) {
            return null
        }
        if (chunk === EOF_SENTINEL) {
            // Re-put EOF sentinel for any trailing reader checks
            recvQueue.offer(EOF_SENTINEL)
            val err = synchronized(lock) { fatalError }
            if (err != null && !disposed) {
                throw IOException("UDP tunnel closed with error", err)
            }
            return null
        }
        queuedReadSegments.decrementAndGet()
        return chunk
    }

    fun createLoopbackSocketBridge(extraCloseable: Closeable? = null): LoopbackUdpBridge {
        val serverSock = ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"))
        val clientSock = Socket()
        val connectErr = arrayOfNulls<Throwable>(1)
        val connectThread = Thread({
            try {
                clientSock.connect(InetSocketAddress("127.0.0.1", serverSock.localPort), 2500)
            } catch (t: Throwable) {
                connectErr[0] = t
            }
        }, "GlintUdpLoopbackConn").apply {
            isDaemon = true
            start()
        }

        val peerSock: Socket
        try {
            serverSock.soTimeout = 2500
            peerSock = serverSock.accept()
            connectThread.join(2500)
            connectErr[0]?.let { throw it }
        } finally {
            runCatching { serverSock.close() }
        }

        runCatching {
            clientSock.tcpNoDelay = true
            clientSock.receiveBufferSize = 256 * 1024
            clientSock.sendBufferSize = 256 * 1024
            peerSock.tcpNoDelay = true
            peerSock.receiveBufferSize = 256 * 1024
            peerSock.sendBufferSize = 256 * 1024
        }

        val bridge = LoopbackUdpBridge(clientSock, peerSock, this, extraCloseable)

        // Uplink pump: SslStream -> Loopback peerSock -> UDP Tunnel
        Thread({
            val buf = ByteArray(16 * 1024)
            try {
                val input = peerSock.inputStream
                while (true) {
                    val n = input.read(buf)
                    if (n <= 0) break
                    write(buf, 0, n)
                }
            } catch (_: Throwable) {
            } finally {
                runCatching { bridge.close() }
            }
        }, "GlintUdpBridgeUp").apply {
            isDaemon = true
            start()
        }

        // Downlink pump: UDP Tunnel -> Loopback peerSock -> SslStream
        Thread({
            try {
                val output = peerSock.outputStream
                while (true) {
                    val first = readChunk() ?: break
                    output.write(first)
                    // Drain any already queued packets cleanly before flush
                    var batched = 0
                    while (batched < 16) {
                        val next = recvQueue.peek()
                        if (next == null || next === EOF_SENTINEL) break
                        val polled = recvQueue.poll() ?: break
                        if (polled === EOF_SENTINEL) {
                            recvQueue.offer(EOF_SENTINEL)
                            break
                        }
                        queuedReadSegments.decrementAndGet()
                        output.write(polled)
                        batched++
                    }
                    output.flush()
                }
                runCatching { peerSock.shutdownOutput() }
            } catch (_: Throwable) {
            } finally {
                runCatching { bridge.close() }
            }
        }, "GlintUdpBridgeDown").apply {
            isDaemon = true
            start()
        }

        return bridge
    }

    fun onDatagramReceived(datagram: ByteArray, length: Int = datagram.size) {
        val hdr = GlintUdpProtocol.tryParseHeader(datagram, length) ?: return
        if (hdr.connId != connId) return

        val now = nowMs()
        val fastRetransmits = ArrayList<ByteArray>()
        var immediateAck: ByteArray? = null

        synchronized(lock) {
            if (disposed) return
            lastRxMs = now
            if (GlintUdpProtocol.seqDiff(hdr.ack, lastObservedAck) >= 0) {
                peerRecvWin = hdr.recvWin
            }

            if (hdr.type == GlintUdpProtocol.TYPE_DATA ||
                hdr.type == GlintUdpProtocol.TYPE_ACK ||
                hdr.type == GlintUdpProtocol.TYPE_PING ||
                hdr.type == GlintUdpProtocol.TYPE_CLOSE
            ) {
                processAckAndSackLocked(hdr.ack, hdr.sackMask, now, fastRetransmits)
            }

            when (hdr.type) {
                GlintUdpProtocol.TYPE_DATA -> {
                    if (hdr.payloadLen > 0) {
                        val payload = datagram.copyOfRange(
                            GlintUdpProtocol.HEADER_SIZE,
                            GlintUdpProtocol.HEADER_SIZE + hdr.payloadLen
                        )
                        rxBytesCounter.addAndGet(hdr.payloadLen.toLong())

                        val diff = GlintUdpProtocol.seqDiff(hdr.seq, recvNextSeq)
                        if (diff == 0) {
                            var deliveredCount = 1
                            if (recvQueue.offer(payload)) {
                                queuedReadSegments.incrementAndGet()
                            }
                            recvNextSeq = (recvNextSeq + 1L) and 0xFFFFFFFFL
                            while (true) {
                                val nextBuf = ooo.remove(recvNextSeq) ?: break
                                deliveredCount++
                                if (recvQueue.offer(nextBuf)) {
                                    queuedReadSegments.incrementAndGet()
                                }
                                recvNextSeq = (recvNextSeq + 1L) and 0xFFFFFFFFL
                            }

                            oooPacketsForBase = 0
                            lastSentSackMask = 0L
                            contiguousSinceLastAck++
                            immediateAck = if (contiguousSinceLastAck >= 2 || deliveredCount > 1) {
                                buildAckPacketLocked(GlintUdpProtocol.TYPE_ACK, now)
                            } else {
                                ackDirty = true
                                null
                            }
                        } else if (diff in 1 until MAX_RECV_PACKETS) {
                            if (!ooo.containsKey(hdr.seq)) {
                                ooo[hdr.seq] = payload
                            }
                            if (oooAckBaseSeq != recvNextSeq) {
                                oooAckBaseSeq = recvNextSeq
                                oooPacketsForBase = 0
                                lastSentSackMask = 0L
                            }
                            oooPacketsForBase++
                            val curSack = buildSackMaskLocked((recvNextSeq - 1L) and 0xFFFFFFFFL)
                            if (oooPacketsForBase <= 3 ||
                                (curSack != lastSentSackMask && (now - lastOooAckMs) >= 2L) ||
                                (oooPacketsForBase % 2 == 0 && (now - lastOooAckMs) >= 4L)
                            ) {
                                immediateAck = buildAckPacketLocked(GlintUdpProtocol.TYPE_ACK, now)
                                lastSentSackMask = curSack
                                lastOooAckMs = now
                            } else {
                                ackDirty = true
                            }
                        } else {
                            immediateAck = buildAckPacketLocked(GlintUdpProtocol.TYPE_ACK, now)
                        }
                    }
                }

                GlintUdpProtocol.TYPE_PING -> {
                    immediateAck = buildAckPacketLocked(GlintUdpProtocol.TYPE_ACK, now)
                }

                GlintUdpProtocol.TYPE_CLOSE -> {
                    peerClosed = true
                    recvQueue.offer(EOF_SENTINEL)
                    lock.notifyAll()
                }
            }
        }

        immediateAck?.let { sendRawSafe(it) }
        for (rtx in fastRetransmits) {
            sendRawSafe(rtx)
        }
    }

    private fun processAckAndSackLocked(
        ack: Long,
        sackMask: Long,
        now: Long,
        fastRetransmits: MutableList<ByteArray>
    ) {
        var newlyAcked = 0
        while (sendOrder.isNotEmpty()) {
            val oldest = sendOrder.first()
            if (GlintUdpProtocol.seqDiff(oldest, ack) > 0) break
            sendOrder.removeFirst()
            val seg = unacked.remove(oldest)
            if (seg != null) {
                newlyAcked++
                if (seg.txCount == 1) {
                    updateRttSampleLocked(now - seg.firstSentMs)
                }
            }
        }

        var maxSackedSeq = 0L
        var hasSack = false
        if (sackMask != 0L && unacked.isNotEmpty()) {
            for (bit in 0 until 32) {
                if (((sackMask ushr bit) and 1L) == 0L) continue
                val sackedSeq = (ack + 2L + bit.toLong()) and 0xFFFFFFFFL
                if (!hasSack || GlintUdpProtocol.seqDiff(sackedSeq, maxSackedSeq) > 0) {
                    maxSackedSeq = sackedSeq
                    hasSack = true
                }
                val seg = unacked.remove(sackedSeq)
                if (seg != null) {
                    newlyAcked++
                    if (seg.txCount == 1) {
                        updateRttSampleLocked(now - seg.firstSentMs)
                    }
                }
            }
            while (sendOrder.isNotEmpty() && !unacked.containsKey(sendOrder.first())) {
                sendOrder.removeFirst()
            }
        }

        if (newlyAcked > 0) {
            cwnd = if (cwnd < 48.0) {
                minOf(MAX_CWND, cwnd + 0.5 * newlyAcked)
            } else {
                minOf(MAX_CWND, cwnd + newlyAcked / maxOf(1.0, cwnd))
            }
        }

        if (GlintUdpProtocol.seqDiff(ack, lastObservedAck) > 0) {
            lastObservedAck = ack
            lastAckAdvanceMs = now
        }

        if (hasSack && unacked.isNotEmpty()) {
            val repeatCooldownMs = if (hasRttSample) {
                maxOf(20L, kotlin.math.ceil(srttMs * 1.1).toLong() + 10L)
            } else {
                40L
            }
            val cwndCooldownMs = maxOf(80L, if (hasRttSample) srttMs.toLong() else 80L)
            val cleanSackMask = sackMask and 0xFFFFFFFFL

            for (seq in sendOrder) {
                if (fastRetransmits.size >= 8) break
                val seg = unacked[seq] ?: continue
                if (GlintUdpProtocol.seqDiff(seg.seq, maxSackedSeq) >= 0) break

                val relBit = GlintUdpProtocol.seqDiff(seg.seq, ack) - 2
                val aboveMask = when {
                    relBit < 0 -> cleanSackMask
                    relBit >= 31 -> 0L
                    else -> cleanSackMask ushr (relBit + 1)
                }
                val sackedAbove = java.lang.Long.bitCount(aboveMask)

                seg.fastAckSkips++
                val cooldownOk = seg.txCount == 1 || (now - seg.lastSentMs) >= repeatCooldownMs
                if ((seg.fastAckSkips >= 2 || sackedAbove >= 2) && cooldownOk) {
                    seg.fastAckSkips = 0
                    seg.lastSentMs = now
                    seg.txCount++
                    retransmitsCounter.incrementAndGet()

                    val curAck = (recvNextSeq - 1L) and 0xFFFFFFFFL
                    fastRetransmits.add(
                        GlintUdpProtocol.buildPacket(
                            GlintUdpProtocol.TYPE_DATA,
                            connId,
                            seg.seq,
                            curAck,
                            buildSackMaskLocked(curAck),
                            buildRecvWinLocked(),
                            seg.data
                        )
                    )
                    lastTxMs = now

                    if ((now - lastCwndCutMs) >= cwndCooldownMs) {
                        cwnd = maxOf(MIN_CWND, cwnd * 0.85)
                        lastCwndCutMs = now
                    }
                }
            }
        }

        val remainingSpan = getInFlightSpanLocked()
        if (newlyAcked > 0 || remainingSpan < minOf(cwnd.toInt(), MAX_RECV_PACKETS - 16)) {
            lock.notifyAll()
        }
    }

    private fun updateRttSampleLocked(sampleMs: Long) {
        if (sampleMs < 0L || sampleMs > 10_000L) return
        val s = maxOf(1.0, sampleMs.toDouble())
        if (!hasRttSample) {
            hasRttSample = true
            srttMs = s
            rttVarMs = maxOf(4.0, s * 0.5)
        } else {
            rttVarMs = 0.75 * rttVarMs + 0.25 * kotlin.math.abs(srttMs - s)
            srttMs = 0.875 * srttMs + 0.125 * s
        }
        rtoMs = kotlin.math.round(srttMs * 1.5 + 2.5 * rttVarMs + 12.0).toInt().coerceIn(MIN_RTO_MS, MAX_RTO_MS)
    }

    private fun buildSackMaskLocked(ack: Long): Long {
        if (ooo.isEmpty()) return 0L
        var mask = 0L
        for (seq in ooo.keys) {
            val bit = GlintUdpProtocol.seqDiff(seq, ack) - 2
            if (bit in 0 until 32) {
                mask = mask or (1L shl bit)
            }
        }
        return mask
    }

    private fun buildRecvWinLocked(): Int {
        val used = ooo.size + queuedReadSegments.get()
        return (MAX_RECV_PACKETS - used).coerceIn(0, MAX_RECV_PACKETS)
    }

    private fun buildAckPacketLocked(type: Byte, now: Long): ByteArray {
        val ack = (recvNextSeq - 1L) and 0xFFFFFFFFL
        ackDirty = false
        contiguousSinceLastAck = 0
        lastTxMs = now
        return GlintUdpProtocol.buildPacket(
            type = type,
            connId = connId,
            seq = 0L,
            ack = ack,
            sackMask = buildSackMaskLocked(ack),
            recvWin = buildRecvWinLocked()
        )
    }

    private fun runTimerTick() {
        val now = nowMs()
        val toSend = ArrayList<ByteArray>()
        var timedOut = false

        synchronized(lock) {
            if (disposed) return
            if (now - lastRxMs >= DEAD_PEER_TIMEOUT_MS) {
                if (fatalError == null) {
                    fatalError = IOException("UDP P2P peer heartbeat timed out")
                }
                timedOut = true
                lock.notifyAll()
            } else {
                while (sendOrder.isNotEmpty() && !unacked.containsKey(sendOrder.first())) {
                    sendOrder.removeFirst()
                }

                var cutApplied = false
                for (seq in sendOrder) {
                    val seg = unacked[seq] ?: continue
                    if (now - seg.lastSentMs >= seg.currentRtoMs) {
                        seg.lastSentMs = now
                        seg.currentRtoMs = minOf(MAX_RTO_MS, (seg.currentRtoMs * 1.5).toInt() + 10)
                        seg.txCount++
                        seg.fastAckSkips = 0
                        retransmitsCounter.incrementAndGet()

                        val ack = (recvNextSeq - 1L) and 0xFFFFFFFFL
                        toSend.add(
                            GlintUdpProtocol.buildPacket(
                                GlintUdpProtocol.TYPE_DATA,
                                connId,
                                seg.seq,
                                ack,
                                buildSackMaskLocked(ack),
                                buildRecvWinLocked(),
                                seg.data
                            )
                        )
                        lastTxMs = now
                        ackDirty = false
                        contiguousSinceLastAck = 0

                        if (!cutApplied && (now - lastCwndCutMs) >= maxOf(80, rtoMs).toLong()) {
                            cwnd = maxOf(MIN_CWND, cwnd * 0.75)
                            lastCwndCutMs = now
                            cutApplied = true
                        }
                        if (toSend.size >= 12) break
                    }
                }

                // Tail Loss Probe (TLP): resend the oldest unacked blocker early instead of stalling for full RTO
                if (toSend.isEmpty() && sendOrder.isNotEmpty()) {
                    val oldestSeg = unacked[sendOrder.first()]
                    if (oldestSeg != null) {
                        val baseTlpMs = if (hasRttSample) {
                            kotlin.math.round(srttMs * 1.5 + 15.0).toLong().coerceIn(MIN_TLP_MS, MAX_TLP_MS)
                        } else {
                            45L
                        }
                        val effectiveTlpMs = if (oldestSeg.txCount <= 2) {
                            baseTlpMs
                        } else {
                            minOf(MAX_RTO_MS.toLong(), baseTlpMs * oldestSeg.txCount)
                        }
                        if ((now - oldestSeg.lastSentMs) >= effectiveTlpMs && (now - lastAckAdvanceMs) >= effectiveTlpMs) {
                            oldestSeg.lastSentMs = now
                            oldestSeg.txCount++
                            oldestSeg.fastAckSkips = 0
                            retransmitsCounter.incrementAndGet()

                            val ack = (recvNextSeq - 1L) and 0xFFFFFFFFL
                            toSend.add(
                                GlintUdpProtocol.buildPacket(
                                    GlintUdpProtocol.TYPE_DATA,
                                    connId,
                                    oldestSeg.seq,
                                    ack,
                                    buildSackMaskLocked(ack),
                                    buildRecvWinLocked(),
                                    oldestSeg.data
                                )
                            )
                            lastTxMs = now
                            ackDirty = false
                            contiguousSinceLastAck = 0

                            if (oldestSeg.txCount > 2 && (now - lastCwndCutMs) >= maxOf(80, rtoMs).toLong()) {
                                cwnd = maxOf(MIN_CWND, cwnd * 0.85)
                                lastCwndCutMs = now
                            }
                        }
                    }
                }

                if (ackDirty) {
                    toSend.add(buildAckPacketLocked(GlintUdpProtocol.TYPE_ACK, now))
                } else if (now - lastTxMs >= PING_INTERVAL_MS) {
                    toSend.add(buildAckPacketLocked(GlintUdpProtocol.TYPE_PING, now))
                }
            }
        }

        if (timedOut) {
            recvQueue.offer(EOF_SENTINEL)
            return
        }

        for (pkt in toSend) {
            sendRawSafe(pkt)
        }
    }

    private fun sendRawSafe(pkt: ByteArray) {
        if (disposed) return
        runCatching { sendRawPacket(pkt, pkt.size) }
    }

    override fun close() {
        val closePkt: ByteArray
        synchronized(lock) {
            if (disposed) return
            disposed = true
            closePkt = buildAckPacketLocked(GlintUdpProtocol.TYPE_CLOSE, nowMs())
            lock.notifyAll()
        }

        recvQueue.offer(EOF_SENTINEL)
        runCatching { sendRawPacket(closePkt, closePkt.size) }
        runCatching { timerExecutor.shutdownNow() }
        runCatching { onClosed?.invoke() }
    }
}
