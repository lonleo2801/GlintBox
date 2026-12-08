package com.glintbox.android.service

import android.content.Context
import android.net.DnsResolver
import android.os.Build
import android.os.CancellationSignal
import android.system.ErrnoException
import android.system.OsConstants
import io.nekohasekai.libbox.ExchangeContext
import io.nekohasekai.libbox.LocalDNSTransport
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.asExecutor
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.suspendCancellableCoroutine
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress
import java.net.UnknownHostException
import kotlin.coroutines.resume

/**
 * Platform DNS resolver implementation for sing-box [LocalDNSTransport].
 * Uses Android Q+ [DnsResolver.rawQuery] when available and falls back to network-bound
 * [InetAddress] resolution on API 24-28 so local queries never loop into the TUN interface.
 */
class LocalResolver(context: Context) : LocalDNSTransport {
    private val appContext = context.applicationContext

    override fun raw(): Boolean = Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q

    override fun exchange(ctx: ExchangeContext?, message: ByteArray?) {
        if (ctx == null || message == null || Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            ctx?.errnoCode(OsConstants.EOPNOTSUPP)
            return
        }

        val physicalNet = DefaultNetworkMonitor.requirePhysicalNetwork(appContext)
        if (physicalNet == null) {
            ctx.errnoCode(OsConstants.ENETUNREACH)
            return
        }

        runBlocking {
            suspendCancellableCoroutine<Unit> { cont ->
                val signal = CancellationSignal()
                ctx.onCancel {
                    signal.cancel()
                    if (cont.isActive) cont.resume(Unit)
                }
                cont.invokeOnCancellation { signal.cancel() }

                DnsResolver.getInstance().rawQuery(
                    physicalNet,
                    message,
                    DnsResolver.FLAG_NO_RETRY,
                    Dispatchers.IO.asExecutor(),
                    signal,
                    object : DnsResolver.Callback<ByteArray> {
                        override fun onAnswer(answer: ByteArray, rcode: Int) {
                            if (rcode == 0) {
                                ctx.rawSuccess(answer)
                            } else {
                                ctx.errorCode(rcode)
                            }
                            if (cont.isActive) cont.resume(Unit)
                        }

                        override fun onError(error: DnsResolver.DnsException) {
                            val errno = (error.cause as? ErrnoException)?.errno ?: OsConstants.ECONNREFUSED
                            ctx.errnoCode(errno)
                            if (cont.isActive) cont.resume(Unit)
                        }
                    }
                )
            }
        }
    }

    override fun lookup(ctx: ExchangeContext?, network: String?, domain: String?) {
        if (ctx == null || domain.isNullOrBlank()) return
        val host = domain.trim().trimEnd('.')
        if (host.isEmpty()) {
            ctx.errorCode(3)
            return
        }

        val physicalNet = DefaultNetworkMonitor.requirePhysicalNetwork(appContext)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            if (physicalNet == null) {
                ctx.errnoCode(OsConstants.ENETUNREACH)
                return
            }
            val qType = when {
                network?.endsWith("4") == true -> DnsResolver.TYPE_A
                network?.endsWith("6") == true -> DnsResolver.TYPE_AAAA
                else -> null
            }

            runBlocking {
                suspendCancellableCoroutine<Unit> { cont ->
                    val signal = CancellationSignal()
                    ctx.onCancel {
                        signal.cancel()
                        if (cont.isActive) cont.resume(Unit)
                    }
                    cont.invokeOnCancellation { signal.cancel() }

                    val cb = object : DnsResolver.Callback<List<InetAddress>> {
                        override fun onAnswer(answer: List<InetAddress>, rcode: Int) {
                            if (rcode == 0) {
                                val lines = answer.mapNotNull { it.hostAddress }.filter { it.isNotBlank() }
                                if (lines.isEmpty()) {
                                    ctx.errorCode(3)
                                } else {
                                    ctx.success(lines.joinToString("\n"))
                                }
                            } else {
                                ctx.errorCode(rcode)
                            }
                            if (cont.isActive) cont.resume(Unit)
                        }

                        override fun onError(error: DnsResolver.DnsException) {
                            val errno = (error.cause as? ErrnoException)?.errno ?: OsConstants.ECONNREFUSED
                            ctx.errnoCode(errno)
                            if (cont.isActive) cont.resume(Unit)
                        }
                    }

                    if (qType != null) {
                        DnsResolver.getInstance().query(
                            physicalNet,
                            host,
                            qType,
                            DnsResolver.FLAG_NO_RETRY,
                            Dispatchers.IO.asExecutor(),
                            signal,
                            cb
                        )
                    } else {
                        DnsResolver.getInstance().query(
                            physicalNet,
                            host,
                            DnsResolver.FLAG_NO_RETRY,
                            Dispatchers.IO.asExecutor(),
                            signal,
                            cb
                        )
                    }
                }
            }
            return
        }

        try {
            val all = if (physicalNet != null) {
                physicalNet.getAllByName(host)
            } else {
                InetAddress.getAllByName(host)
            }
            val filtered = when (network) {
                "ip4" -> all.filterIsInstance<Inet4Address>()
                "ip6" -> all.filterIsInstance<Inet6Address>()
                else -> all.toList()
            }
            val joined = filtered.mapNotNull { it.hostAddress }.joinToString("\n")
            if (joined.isBlank()) {
                ctx.errorCode(3)
            } else {
                ctx.success(joined)
            }
        } catch (_: UnknownHostException) {
            ctx.errorCode(3)
        } catch (_: Exception) {
            ctx.errnoCode(OsConstants.EIO)
        }
    }
}
