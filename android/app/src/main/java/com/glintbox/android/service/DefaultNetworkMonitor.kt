package com.glintbox.android.service

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.Looper
import android.system.Os
import io.nekohasekai.libbox.InterfaceUpdateListener
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger

/**
 * Tracks the active physical default network (Wi-Fi / Cellular / Ethernet) and bridges
 * changes to sing-box libbox's [InterfaceUpdateListener] and [AndroidReconnectSupervisor].
 */
object DefaultNetworkMonitor {
    @Volatile
    var defaultNetwork: Network? = null
        private set

    @Volatile
    private var appContext: Context? = null

    @Volatile
    private var listener: InterfaceUpdateListener? = null

    @Volatile
    private var onNetworkSwitched: ((String?) -> Unit)? = null

    @Volatile
    private var lastInterfaceName: String? = null

    private val syntheticIndices = ConcurrentHashMap<String, Int>()
    private val nextSyntheticIndex = AtomicInteger(10000)

    fun resolveInterfaceIndex(interfaceName: String): Int {
        if (interfaceName.isBlank()) return -1
        val osIdx = runCatching { Os.if_nametoindex(interfaceName) }.getOrDefault(0)
        if (osIdx > 0) return osIdx
        val javaIdx = runCatching { java.net.NetworkInterface.getByName(interfaceName)?.index ?: 0 }.getOrDefault(0)
        if (javaIdx > 0) return javaIdx
        return syntheticIndices.computeIfAbsent(interfaceName) { nextSyntheticIndex.getAndIncrement() }
    }

    suspend fun start(context: Context, onPhysicalNetworkChanged: (String?) -> Unit) {
        val ctx = context.applicationContext
        appContext = ctx
        onNetworkSwitched = onPhysicalNetworkChanged
        lastInterfaceName = null

        val connectivity = ctx.getSystemService(ConnectivityManager::class.java)
        defaultNetwork = findBestPhysicalNetwork(connectivity)

        DefaultNetworkListener.start(ctx, this) { network ->
            val resolved = network ?: findBestPhysicalNetwork(connectivity)
            defaultNetwork = resolved
            checkDefaultInterfaceUpdate(ctx, resolved)
        }
        checkDefaultInterfaceUpdate(ctx, defaultNetwork)
    }

    suspend fun stop() {
        listener = null
        onNetworkSwitched = null
        lastInterfaceName = null
        defaultNetwork = null
        DefaultNetworkListener.stop(this)
    }

    fun setListener(context: Context, newListener: InterfaceUpdateListener?) {
        val ctx = context.applicationContext
        appContext = ctx
        listener = newListener
        if (newListener != null) {
            checkDefaultInterfaceUpdate(ctx, defaultNetwork ?: requirePhysicalNetwork(ctx))
        }
    }

    fun requirePhysicalNetwork(context: Context): Network? {
        val cached = defaultNetwork
        if (cached != null && isUsablePhysicalNetwork(context, cached)) return cached
        val connectivity = context.applicationContext.getSystemService(ConnectivityManager::class.java)
        return findBestPhysicalNetwork(connectivity)?.also { defaultNetwork = it }
    }

    private fun isUsablePhysicalNetwork(context: Context, network: Network): Boolean {
        val connectivity = context.applicationContext.getSystemService(ConnectivityManager::class.java) ?: return false
        val caps = runCatching { connectivity.getNetworkCapabilities(network) }.getOrNull() ?: return false
        return caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
            caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
            !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
    }

    private fun checkDefaultInterfaceUpdate(context: Context, network: Network?) {
        val currentListener = listener
        if (network == null) {
            currentListener?.updateDefaultInterface("", -1, false, false)
            return
        }

        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        val canSleep = Looper.myLooper() != Looper.getMainLooper()
        var linkProps: android.net.LinkProperties? = null
        var interfaceName: String? = null

        val attempts = if (canSleep) 8 else 1
        for (i in 0 until attempts) {
            linkProps = runCatching { connectivity?.getLinkProperties(network) }.getOrNull()
            interfaceName = linkProps?.interfaceName?.takeIf { it.isNotBlank() }
            if (interfaceName != null) break
            if (canSleep && i < attempts - 1) {
                runCatching { Thread.sleep(100) }
            }
        }

        if (interfaceName.isNullOrBlank()) {
            currentListener?.updateDefaultInterface("", -1, false, false)
            return
        }

        val caps = runCatching { connectivity?.getNetworkCapabilities(network) }.getOrNull()
        if (caps != null && (caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) ||
                !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN))
        ) {
            return
        }

        val interfaceIndex = resolveInterfaceIndex(interfaceName)
        val isExpensive = caps?.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED) == false
        val isConstrained = false

        currentListener?.updateDefaultInterface(interfaceName, interfaceIndex, isExpensive, isConstrained)

        val previous = lastInterfaceName
        if (previous != null && previous != interfaceName) {
            onNetworkSwitched?.invoke(interfaceName)
        }
        lastInterfaceName = interfaceName
    }

    @Suppress("DEPRECATION")
    private fun findBestPhysicalNetwork(connectivity: ConnectivityManager?): Network? {
        if (connectivity == null) return null
        val active = runCatching { connectivity.activeNetwork }.getOrNull()
        if (active != null) {
            val activeCaps = runCatching { connectivity.getNetworkCapabilities(active) }.getOrNull()
            if (activeCaps != null &&
                activeCaps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                activeCaps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                !activeCaps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
            ) {
                return active
            }
        }
        return runCatching {
            connectivity.allNetworks.firstOrNull { net ->
                val caps = connectivity.getNetworkCapabilities(net) ?: return@firstOrNull false
                caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                    caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                    !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
            }
        }.getOrNull()
    }
}
