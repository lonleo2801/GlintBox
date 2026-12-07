package com.glintbox.android.core.runtime

import android.content.res.AssetManager
import com.glintbox.android.core.storage.ConfigStore
import com.glintbox.android.model.AppState
import com.glintbox.android.model.RuleSetDefinition
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import java.io.File
import java.net.InetSocketAddress
import java.net.Proxy
import java.time.Instant
import java.util.UUID
import java.util.concurrent.TimeUnit

class RuleSetManager(private val store: ConfigStore) {

    fun ensureBundledRuleSetsCopied(assetManager: AssetManager?, state: AppState): AppState {
        store.ruleSetsDir.mkdirs()
        val updatedDefs = state.ruleSets.map { def ->
            val dest = File(store.ruleSetsDir, def.localFileName)
            if ((!dest.exists() || dest.length() < 16L) && assetManager != null) {
                runCatching {
                    val tmp = File(store.ruleSetsDir, "${def.localFileName}.${UUID.randomUUID()}.tmp")
                    assetManager.open("rulesets/${def.localFileName}").use { input ->
                        tmp.outputStream().use { output -> input.copyTo(output) }
                    }
                    if (!dest.exists() || dest.length() < 16L) {
                        if (!tmp.renameTo(dest)) {
                            tmp.copyTo(dest, overwrite = true)
                            tmp.delete()
                        }
                    } else {
                        tmp.delete()
                    }
                }
            }
            if (dest.exists()) {
                def.copy(
                    fileSizeBytes = dest.length(),
                    lastUpdatedAt = def.lastUpdatedAt ?: Instant.ofEpochMilli(dest.lastModified()).toString()
                )
            } else {
                def
            }
        }
        return state.copy(ruleSets = updatedDefs)
    }

    suspend fun updateAll(
        state: AppState,
        useProxy: Boolean,
        mixedPort: Int?
    ): Triple<AppState, Int, List<String>> = withContext(Dispatchers.IO) {
        var updatedCount = 0
        val errors = mutableListOf<String>()

        val clientBuilder = OkHttpClient.Builder()
            .connectTimeout(25, TimeUnit.SECONDS)
            .readTimeout(25, TimeUnit.SECONDS)

        if (useProxy && mixedPort != null && mixedPort > 0) {
            clientBuilder.proxy(Proxy(Proxy.Type.HTTP, InetSocketAddress("127.0.0.1", mixedPort)))
        } else {
            clientBuilder.proxy(Proxy.NO_PROXY)
        }

        val client = clientBuilder.build()
        val mirror = state.ruleSetMirrorPrefix?.trim()?.trimEnd('/')

        val nextDefs = mutableListOf<RuleSetDefinition>()
        for (def in state.ruleSets) {
            try {
                val url = if (mirror.isNullOrBlank()) def.remoteUrl else "$mirror/${def.remoteUrl}"
                val req = Request.Builder()
                    .url(url)
                    .header("User-Agent", "GlintBox-RuleUpdater/1.1")
                    .get()
                    .build()

                val bytes = client.newCall(req).execute().use { resp ->
                    if (!resp.isSuccessful) {
                        throw IllegalStateException("HTTP ${resp.code}")
                    }
                    resp.body?.bytes() ?: ByteArray(0)
                }

                if (bytes.size < 16) {
                    errors.add("${def.tag}: 返回文件过小")
                    nextDefs.add(def)
                    continue
                }

                val dest = File(store.ruleSetsDir, def.localFileName)
                val tmp = File(store.ruleSetsDir, "${def.localFileName}.tmp")
                tmp.writeBytes(bytes)
                if (!tmp.renameTo(dest)) {
                    dest.writeBytes(bytes)
                    tmp.delete()
                }
                updatedCount++
                nextDefs.add(
                    def.copy(
                        fileSizeBytes = bytes.size.toLong(),
                        lastUpdatedAt = Instant.now().toString()
                    )
                )
            } catch (e: Exception) {
                errors.add("${def.tag}: ${e.message}")
                nextDefs.add(def)
            }
        }

        Triple(state.copy(ruleSets = nextDefs), updatedCount, errors)
    }
}
