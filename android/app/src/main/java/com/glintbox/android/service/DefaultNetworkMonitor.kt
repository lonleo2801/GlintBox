package com.glintbox.android.service

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import io.nekohasekai.libbox.InterfaceUpdateListener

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
            checkDefaultInterfaceUpdate(ctx, defaultNetwork)
        }
    }

    fun requirePhysicalNetwork(context: Context): Network? {
        val cached = defaultNetwork
        if (cached != null) return cached
        val connectivity = context.applicationContext.getSystemService(ConnectivityManager::class.java)
        return findBestPhysicalNetwork(connectivity)?.also { defaultNetwork = it }
    }

    private fun checkDefaultInterfaceUpdate(context: Context, network: Network?) {
        val currentListener = listener
        if (network == null) {
            currentListener?.updateDefaultInterface("", -1, false, false)
            return
        }

        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        val linkProps = runCatching { connectivity.getLinkProperties(network) }.getOrNull()
        val caps = runCatching { connectivity.getNetworkCapabilities(network) }.getOrNull()
        val interfaceName = linkProps?.interfaceName
        if (interfaceName.isNullOrBlank()) {
            currentListener?.updateDefaultInterface("", -1, false, false)
            return
        }

        val interfaceIndex = runCatching {
            java.net.NetworkInterface.getByName(interfaceName)?.index ?: -1
        }.getOrDefault(-1)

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
        val active = connectivity.activeNetwork
        if (active != null) {
            val activeCaps = runCatching { connectivity.getNetworkCapabilities(active) }.getOrNull()
            if (activeCaps != null &&
                activeCaps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                activeCaps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            ) {
                return active
            }
        }
        return runCatching {
            connectivity.allNetworks.firstOrNull { net ->
                val caps = connectivity.getNetworkCapabilities(net) ?: return@firstOrNull false
                caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                    caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            }
        }.getOrNull()
    }
}