package com.glintbox.android.remote

import android.content.Context
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.builtins.ListSerializer
import java.io.File
import java.nio.charset.StandardCharsets

class RemoteTrustStore(context: Context) {
    private val file = File(context.filesDir, "remote_hosts.json")
    private val relayFile = File(context.filesDir, "remote_relay_settings.json")
    private val lock = Any()
    private val listSerializer = ListSerializer(PairedHostRecord.serializer())

    private val _hosts = MutableStateFlow(loadFromDisk())
    val hosts: StateFlow<List<PairedHostRecord>> = _hosts.asStateFlow()

    private val _relaySettings = MutableStateFlow(loadRelaySettingsFromDisk())
    val relaySettings: StateFlow<RelaySettings> = _relaySettings.asStateFlow()

    private fun loadFromDisk(): List<PairedHostRecord> = synchronized(lock) {
        if (!file.exists()) return emptyList()
        return runCatching {
            val raw = file.readText(StandardCharsets.UTF_8)
            RemoteProtocol.json.decodeFromString(listSerializer, raw)
                .sortedByDescending { it.lastConnectedMs }
        }.getOrDefault(emptyList())
    }

    private fun saveToDiskLocked(items: List<PairedHostRecord>) {
        val tmp = File(file.parentFile, "${file.name}.tmp")
        val json = RemoteProtocol.json.encodeToString(listSerializer, items)
        tmp.writeText(json, StandardCharsets.UTF_8)
        if (!tmp.renameTo(file)) {
            file.writeText(json, StandardCharsets.UTF_8)
            tmp.delete()
        }
    }

    private fun loadRelaySettingsFromDisk(): RelaySettings = synchronized(lock) {
        if (!relayFile.exists()) return RelaySettings()
        return runCatching {
            val raw = relayFile.readText(StandardCharsets.UTF_8)
            RemoteProtocol.json.decodeFromString(RelaySettings.serializer(), raw)
        }.getOrDefault(RelaySettings())
    }

    fun getRelaySettings(): RelaySettings = synchronized(lock) { _relaySettings.value }

    fun saveRelaySettings(settings: RelaySettings) {
        val normalized = settings.copy(
            serverAddress = settings.serverAddress.trim(),
            accessToken = settings.accessToken.trim()
        )
        synchronized(lock) {
            val tmp = File(relayFile.parentFile, "${relayFile.name}.tmp")
            val json = RemoteProtocol.json.encodeToString(RelaySettings.serializer(), normalized)
            tmp.writeText(json, StandardCharsets.UTF_8)
            if (!tmp.renameTo(relayFile)) {
                relayFile.writeText(json, StandardCharsets.UTF_8)
                tmp.delete()
            }
            _relaySettings.value = normalized
        }
    }

    fun findByHostId(hostId: String): PairedHostRecord? =
        _hosts.value.firstOrNull { it.hostId.equals(hostId, ignoreCase = true) }

    fun upsertHost(record: PairedHostRecord) {
        synchronized(lock) {
            val list = _hosts.value.toMutableList()
            val idx = list.indexOfFirst { it.hostId.equals(record.hostId, ignoreCase = true) }
            val merged = if (idx >= 0) {
                val prev = list[idx]
                record.copy(
                    pairedAtMs = prev.pairedAtMs,
                    lanIps = (record.lanIps + prev.lanIps).distinct(),
                    publicIpv6s = (record.publicIpv6s + prev.publicIpv6s).distinct(),
                    relayServer = record.relayServer?.takeIf { it.isNotBlank() } ?: prev.relayServer,
                    relayToken = record.relayToken?.takeIf { it.isNotBlank() } ?: prev.relayToken
                )
            } else {
                record
            }
            if (idx >= 0) list[idx] = merged else list.add(merged)
            val sorted = list.sortedByDescending { it.lastConnectedMs }
            saveToDiskLocked(sorted)
            _hosts.value = sorted
        }
    }

    fun updateHostEndpoint(hostId: String, primaryIp: String, port: Int) {
        val trimmedIp = primaryIp.trim()
        if (trimmedIp.isEmpty()) return
        synchronized(lock) {
            val list = _hosts.value.toMutableList()
            val idx = list.indexOfFirst { it.hostId.equals(hostId, ignoreCase = true) }
            if (idx < 0) return
            val existing = list[idx]
            val mergedIps = (listOf(trimmedIp) + existing.lanIps).distinct()
            list[idx] = existing.copy(
                port = port.coerceIn(1, 65535),
                lanIps = mergedIps
            )
            saveToDiskLocked(list)
            _hosts.value = list
        }
    }

    fun removeHost(hostId: String) {
        synchronized(lock) {
            val updated = _hosts.value.filterNot { it.hostId.equals(hostId, ignoreCase = true) }
            saveToDiskLocked(updated)
            _hosts.value = updated
        }
    }
}
