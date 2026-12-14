package com.glintbox.android.remote

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.withContext
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException
import java.nio.charset.StandardCharsets
import java.util.concurrent.ConcurrentHashMap

class LanDiscoveryClient(private val context: Context) {
    companion object {
        const val DEFAULT_DISCOVERY_PORT = 19788
        private const val DISCOVER_PROBE = "GLINTBOX_RD_DISCOVER_V1"
        private const val NSD_SERVICE_TYPE = "_glintbox-rd._tcp."
    }

    private val _discoveredHosts = MutableStateFlow<List<DiscoveredLanHost>>(emptyList())
    val discoveredHosts: StateFlow<List<DiscoveredLanHost>> = _discoveredHosts.asStateFlow()

    private val _isScanning = MutableStateFlow(false)
    val isScanning: StateFlow<Boolean> = _isScanning.asStateFlow()

    private val foundMap = ConcurrentHashMap<String, DiscoveredLanHost>()

    suspend fun scanNow(discoveryPort: Int = DEFAULT_DISCOVERY_PORT) = withContext(Dispatchers.IO) {
        if (_isScanning.value) return@withContext
        _isScanning.value = true
        foundMap.clear()

        val wifi = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val multicastLock = runCatching {
            wifi?.createMulticastLock("glintbox_rd_scan")?.apply {
                setReferenceCounted(false)
                acquire()
            }
        }.getOrNull()

        val nsdManager = runCatching {
            context.applicationContext.getSystemService(Context.NSD_SERVICE) as? NsdManager
        }.getOrNull()
        var nsdListener: NsdManager.DiscoveryListener? = null

        try {
            if (nsdManager != null) {
                nsdListener = startNsdDiscovery(nsdManager)
            }

            DatagramSocket().use { sock ->
                sock.broadcast = true
                sock.soTimeout = 350

                val probeBytes = DISCOVER_PROBE.toByteArray(StandardCharsets.UTF_8)
                val targets = collectBroadcastTargets()
                for (addr in targets) {
                    runCatching {
                        val pkt = DatagramPacket(probeBytes, probeBytes.size, addr, discoveryPort)
                        sock.send(pkt)
                    }
                }

                val deadline = System.currentTimeMillis() + 2400L
                val buf = ByteArray(4096)
                while (System.currentTimeMillis() < deadline) {
                    val pkt = DatagramPacket(buf, buf.size)
                    try {
                        sock.receive(pkt)
                        val jsonStr = String(pkt.data, pkt.offset, pkt.length, StandardCharsets.UTF_8).trim()
                        val announcement = runCatching {
                            RemoteProtocol.json.decodeFromString(LanHostAnnouncement.serializer(), jsonStr)
                        }.getOrNull() ?: continue

                        if (announcement.hostId.isBlank() || announcement.fingerprintSha256.length != 64) {
                            continue
                        }

                        val senderIp = pkt.address?.hostAddress?.takeIf { it.isNotBlank() }
                        val mergedIps = buildList {
                            if (senderIp != null && senderIp != "0.0.0.0") add(senderIp)
                            addAll(announcement.lanIps)
                        }.distinct()

                        val item = DiscoveredLanHost(
                            hostId = announcement.hostId,
                            hostName = announcement.hostName.ifBlank { "Windows 主机" },
                            port = announcement.port.coerceIn(1, 65535),
                            fingerprintSha256 = announcement.fingerprintSha256.uppercase(),
                            lanIps = mergedIps,
                            sourceAddress = senderIp.orEmpty()
                        )
                        foundMap[item.hostId] = item
                        publishSorted()
                    } catch (_: SocketTimeoutException) {
                        // Resend probe once midway if nothing found yet
                        if (foundMap.isEmpty()) {
                            for (addr in targets) {
                                runCatching {
                                    sock.send(DatagramPacket(probeBytes, probeBytes.size, addr, discoveryPort))
                                }
                            }
                        }
                    } catch (_: Throwable) {
                        break
                    }
                }
            }
            publishSorted()
        } finally {
            if (nsdManager != null && nsdListener != null) {
                runCatching { nsdManager.stopServiceDiscovery(nsdListener) }
            }
            runCatching {
                if (multicastLock?.isHeld == true) multicastLock.release()
            }
            _isScanning.value = false
        }
    }

    private fun startNsdDiscovery(nsdManager: NsdManager): NsdManager.DiscoveryListener? {
        val listener = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(regType: String) {}
            override fun onDiscoveryStopped(serviceType: String) {}
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {}
            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {}
            override fun onServiceLost(serviceInfo: NsdServiceInfo) {}
            override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                if (!serviceInfo.serviceType.contains("glintbox-rd")) return
                runCatching {
                    @Suppress("DEPRECATION")
                    nsdManager.resolveService(serviceInfo, object : NsdManager.ResolveListener {
                        override fun onResolveFailed(info: NsdServiceInfo, errorCode: Int) {}
                        override fun onServiceResolved(resolved: NsdServiceInfo) {
                            @Suppress("DEPRECATION")
                            val ip = resolved.host?.hostAddress ?: return
                            val attrs = resolved.attributes
                            val hostId = attrs["hostId"]?.toString(StandardCharsets.UTF_8)?.trim().orEmpty()
                            val fp = attrs["fp"]?.toString(StandardCharsets.UTF_8)?.trim()?.uppercase().orEmpty()
                            if (hostId.isBlank() || fp.length != 64) return
                            val name = attrs["name"]?.toString(StandardCharsets.UTF_8)?.trim()
                                ?: resolved.serviceName.ifBlank { "Windows 主机" }
                            val port = resolved.port.takeIf { it in 1..65535 } ?: 19789
                            val prev = foundMap[hostId]
                            val mergedIps = (listOf(ip) + prev?.lanIps.orEmpty()).distinct()
                            foundMap[hostId] = DiscoveredLanHost(
                                hostId = hostId,
                                hostName = name,
                                port = port,
                                fingerprintSha256 = fp,
                                lanIps = mergedIps,
                                sourceAddress = ip
                            )
                            publishSorted()
                        }
                    })
                }
            }
        }

        return runCatching {
            nsdManager.discoverServices(NSD_SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, listener)
            listener
        }.getOrNull()
    }

    private fun publishSorted() {
        _discoveredHosts.value = foundMap.values.sortedBy { it.hostName.lowercase() }
    }

    private fun collectBroadcastTargets(): List<InetAddress> {
        val out = LinkedHashSet<InetAddress>()
        runCatching { out.add(InetAddress.getByName("255.255.255.255")) }
        runCatching {
            val ifaces = NetworkInterface.getNetworkInterfaces()
            while (ifaces.hasMoreElements()) {
                val iface = ifaces.nextElement()
                if (!iface.isUp || iface.isLoopback) continue
                for (ifAddr in iface.interfaceAddresses) {
                    if (ifAddr.address is Inet4Address) {
                        ifAddr.broadcast?.let { out.add(it) }
                    }
                }
            }
        }
        return out.toList()
    }
}
