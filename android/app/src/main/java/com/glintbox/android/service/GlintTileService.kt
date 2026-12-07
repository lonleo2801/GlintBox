package com.glintbox.android.service

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.net.VpnService
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import androidx.core.content.ContextCompat
import com.glintbox.android.MainActivity
import com.glintbox.android.core.storage.ConfigStore
import com.glintbox.android.model.VpnStatus
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch

class GlintTileService : TileService() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var collectorJob: Job? = null

    override fun onStartListening() {
        super.onStartListening()
        VpnBridge.bind(applicationContext)
        collectorJob?.cancel()
        collectorJob = scope.launch {
            VpnBridge.vpnStatus.collect { status ->
                updateTile(status)
            }
        }
    }

    override fun onStopListening() {
        collectorJob?.cancel()
        collectorJob = null
        super.onStopListening()
    }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }

    override fun onClick() {
        super.onClick()
        val current = VpnBridge.vpnStatus.value
        if (current == VpnStatus.CONNECTED || current == VpnStatus.STARTING ||
            current == VpnStatus.RECONNECTING || current == VpnStatus.TEMPORARY_FAILOVER
        ) {
            VpnBridge.stopVpn(applicationContext)
            return
        }

        if (VpnService.prepare(this) != null) {
            val intent = Intent(this, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP
                putExtra(MainActivity.EXTRA_REQUEST_CONNECT, true)
            }
            if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                val pi = android.app.PendingIntent.getActivity(
                    this,
                    100,
                    intent,
                    android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_IMMUTABLE
                )
                startActivityAndCollapse(pi)
            } else {
                @Suppress("DEPRECATION")
                startActivityAndCollapse(intent)
            }
            return
        }

        val svcIntent = Intent(applicationContext, GlintVpnService::class.java).apply {
            action = VpnBridge.ACTION_START
        }
        ContextCompat.startForegroundService(applicationContext, svcIntent)
    }

    private fun updateTile(status: VpnStatus) {
        val tile = qsTile ?: return
        val store = ConfigStore(applicationContext.filesDir)
        val state = store.loadState()
        val activeName = state.nodes.firstOrNull { it.id == state.activeNodeId }?.name ?: "GlintBox"

        when (status) {
            VpnStatus.CONNECTED, VpnStatus.TEMPORARY_FAILOVER -> {
                tile.state = Tile.STATE_ACTIVE
                tile.label = activeName
            }
            VpnStatus.STARTING, VpnStatus.RECONNECTING -> {
                tile.state = Tile.STATE_ACTIVE
                tile.label = status.label
            }
            VpnStatus.DISCONNECTED, VpnStatus.FAULTED, VpnStatus.STOPPING -> {
                tile.state = Tile.STATE_INACTIVE
                tile.label = "GlintBox"
            }
        }
        tile.updateTile()
    }

    companion object {
        fun requestTileSync(context: Context) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
                runCatching {
                    requestListeningState(
                        context.applicationContext,
                        ComponentName(context.applicationContext, GlintTileService::class.java)
                    )
                }
            }
        }
    }
}
