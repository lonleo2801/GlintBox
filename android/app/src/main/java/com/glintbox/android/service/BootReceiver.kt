package com.glintbox.android.service

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.net.VpnService
import androidx.core.content.ContextCompat
import com.glintbox.android.core.storage.ConfigStore

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        val action = intent?.action ?: return
        if (action != Intent.ACTION_BOOT_COMPLETED && action != Intent.ACTION_MY_PACKAGE_REPLACED) {
            return
        }

        val store = ConfigStore(context.filesDir)
        val state = store.loadState()
        val shouldStart = state.androidSettings.autoConnectOnBoot ||
            (state.autoConnectOnStart && state.wasConnectedLastSession)
        if (!shouldStart) return

        // Only start silently on boot if VPN permission was already granted by the user
        if (VpnService.prepare(context) == null) {
            val svcIntent = Intent(context, GlintVpnService::class.java).apply {
                this.action = VpnBridge.ACTION_START
            }
            ContextCompat.startForegroundService(context, svcIntent)
        }
    }
}
