package com.glintbox.android.service

import android.annotation.TargetApi
import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ObsoleteCoroutinesApi
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.channels.actor
import kotlinx.coroutines.runBlocking

object DefaultNetworkListener {
    private sealed class NetworkMessage {
        class Start(val key: Any, val listener: (Network?) -> Unit) : NetworkMessage()
        class Get : NetworkMessage() {
            val response = CompletableDeferred<Network>()
        }
        class Stop(val key: Any) : NetworkMessage()
        class Put(val network: Network) : NetworkMessage()
        class Update(val network: Network) : NetworkMessage()
        class Lost(val network: Network) : NetworkMessage()
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
    @Volatile
    private lateinit var connectivity: ConnectivityManager
    private var fallback = false

    @OptIn(ObsoleteCoroutinesApi::class)
    private val networkActor = scope.actor<NetworkMessage> {
        val listeners = mutableMapOf<Any, (Network?) -> Unit>()
        var currentNetwork: Network? = null
        val pendingRequests = mutableListOf<NetworkMessage.Get>()

        for (msg in channel) {
            when (msg) {
                is NetworkMessage.Start -> {
                    if (listeners.isEmpty()) register()
                    listeners[msg.key] = msg.listener
                    if (currentNetwork != null) msg.listener(currentNetwork)
                }

                is NetworkMessage.Get -> {
                    if (fallback) {
                        val active = findPhysicalActiveNetwork()
                        if (active != null) msg.response.complete(active)
                        else msg.response.completeExceptionally(IllegalStateException("missing default network"))
                    } else if (currentNetwork != null) {
                        msg.response.complete(currentNetwork)
                    } else {
                        pendingRequests.add(msg)
                    }
                }

                is NetworkMessage.Stop -> {
                    if (listeners.isNotEmpty() && listeners.remove(msg.key) != null && listeners.isEmpty()) {
                        currentNetwork = null
                        unregister()
                    }
                }

                is NetworkMessage.Put -> {
                    currentNetwork = msg.network
                    pendingRequests.forEach { it.response.complete(msg.network) }
                    pendingRequests.clear()
                    listeners.values.forEach { it(currentNetwork) }
                }

                is NetworkMessage.Update -> {
                    if (currentNetwork == msg.network) {
                        listeners.values.forEach { it(currentNetwork) }
                    }
                }

                is NetworkMessage.Lost -> {
                    if (currentNetwork == msg.network) {
                        currentNetwork = null
                        listeners.values.forEach { it(null) }
                    }
                }
            }
        }
    }

    fun init(context: Context) {
        connectivity = context.applicationContext.getSystemService(ConnectivityManager::class.java)
    }

    suspend fun start(context: Context, key: Any, listener: (Network?) -> Unit) {
        init(context)
        networkActor.send(NetworkMessage.Start(key, listener))
    }

    suspend fun get(context: Context): Network {
        init(context)
        return if (fallback) {
            findPhysicalActiveNetwork() ?: error("missing default network")
        } else {
            NetworkMessage.Get().run {
                networkActor.send(this)
                response.await()
            }
        }
    }

    suspend fun stop(key: Any) = networkActor.send(NetworkMessage.Stop(key))

    private fun isPhysicalNetwork(network: Network): Boolean {
        val caps = runCatching { connectivity.getNetworkCapabilities(network) }.getOrNull() ?: return true
        return caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
            !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
    }

    @Suppress("DEPRECATION")
    private fun findPhysicalActiveNetwork(): Network? {
        val active = runCatching { connectivity.activeNetwork }.getOrNull()
        if (active != null && isPhysicalNetwork(active)) {
            return active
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

    private object Callback : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) = runBlocking {
            if (isPhysicalNetwork(network)) {
                networkActor.send(NetworkMessage.Put(network))
            }
        }

        override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) {
            if (!networkCapabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) ||
                networkCapabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
            ) {
                return
            }
            runBlocking { networkActor.send(NetworkMessage.Update(network)) }
        }

        override fun onLost(network: Network) = runBlocking {
            networkActor.send(NetworkMessage.Lost(network))
        }
    }

    private val request = NetworkRequest.Builder().apply {
        addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
        addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_RESTRICTED)
    }.build()

    private val callbackHandler by lazy {
        Handler(HandlerThread("glintbox-net-cb").apply { start() }.looper)
    }

    private fun register() {
        fallback = false
        try {
            when {
                Build.VERSION.SDK_INT >= Build.VERSION_CODES.S -> {
                    @TargetApi(31)
                    connectivity.registerBestMatchingNetworkCallback(request, Callback, callbackHandler)
                }
                Build.VERSION.SDK_INT >= Build.VERSION_CODES.P -> {
                    connectivity.requestNetwork(request, Callback, callbackHandler)
                }
                Build.VERSION.SDK_INT >= Build.VERSION_CODES.O -> {
                    connectivity.registerDefaultNetworkCallback(Callback, callbackHandler)
                }
                else -> {
                    connectivity.registerDefaultNetworkCallback(Callback)
                }
            }
        } catch (_: Throwable) {
            try {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    connectivity.registerDefaultNetworkCallback(Callback, callbackHandler)
                } else {
                    connectivity.registerDefaultNetworkCallback(Callback)
                }
            } catch (_: Throwable) {
                fallback = true
            }
        }
    }

    private fun unregister() {
        runCatching { connectivity.unregisterNetworkCallback(Callback) }
    }
}
