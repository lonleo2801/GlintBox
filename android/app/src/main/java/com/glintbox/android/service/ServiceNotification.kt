package com.glintbox.android.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import androidx.core.app.NotificationCompat
import com.glintbox.android.MainActivity
import com.glintbox.android.R
import com.glintbox.android.core.util.FormatUtils
import com.glintbox.android.model.VpnStatus

class ServiceNotification(private val service: Service) {
    companion object {
        const val CHANNEL_ID = "glintbox_vpn_status"
        const val NOTIFICATION_ID = 1001
    }

    private val notificationManager = service.getSystemService(NotificationManager::class.java)
    private var lastUpdateMs = 0L

    fun ensureChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                "GlintBox 代理运行状态",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "显示 GlintBox VPN 隧道连接状态与实时网速"
                setShowBadge(false)
            }
            notificationManager.createNotificationChannel(channel)
        }
    }

    fun startForegroundCompat(title: String, body: String) {
        ensureChannel()
        val notif = buildNotification(title, body)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            service.startForeground(NOTIFICATION_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_SYSTEM_EXEMPTED)
        } else {
            service.startForeground(NOTIFICATION_ID, notif)
        }
    }

    fun update(status: VpnStatus, nodeName: String, upBps: Long, downBps: Long, showSpeed: Boolean, force: Boolean = false) {
        val now = System.currentTimeMillis()
        if (!force && now - lastUpdateMs < 1000L) return
        lastUpdateMs = now

        val title = when (status) {
            VpnStatus.CONNECTED -> "GlintBox · $nodeName"
            VpnStatus.TEMPORARY_FAILOVER -> "GlintBox · 备选 ($nodeName)"
            else -> "GlintBox · ${status.label}"
        }
        val body = if (status == VpnStatus.CONNECTED && showSpeed) {
            "↑ ${FormatUtils.formatSpeed(upBps)}  ↓ ${FormatUtils.formatSpeed(downBps)}"
        } else {
            status.label
        }
        notificationManager.notify(NOTIFICATION_ID, buildNotification(title, body))
    }

    fun cancel() {
        runCatching { notificationManager.cancel(NOTIFICATION_ID) }
    }

    private fun buildNotification(title: String, body: String): Notification {
        val flags = PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        val openAppIntent = PendingIntent.getActivity(
            service,
            0,
            Intent(service, MainActivity::class.java).apply {
                this.flags = Intent.FLAG_ACTIVITY_REORDER_TO_FRONT
            },
            flags
        )
        val stopIntent = PendingIntent.getBroadcast(
            service,
            1,
            Intent(VpnBridge.ACTION_STOP).setPackage(service.packageName),
            flags
        )

        return NotificationCompat.Builder(service, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_glintbox)
            .setContentTitle(title)
            .setContentText(body)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setShowWhen(false)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setContentIntent(openAppIntent)
            .addAction(0, "断开", stopIntent)
            .build()
    }
}
