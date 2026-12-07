package com.glintbox.android.core.storage

import com.glintbox.android.model.AppState
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.io.File
import java.util.UUID

class ConfigStore(val appDataDir: File) {
    val stateFile: File get() = File(appDataDir, "state.json")
    val activeConfigFile: File get() = File(appDataDir, "active-sing-box.json")
    val candidateConfigFile: File get() = File(appDataDir, "candidate-sing-box.json")
    val lastGoodConfigFile: File get() = File(appDataDir, "last-good-sing-box.json")
    val cacheDbFile: File get() = File(appDataDir, "cache.db")
    val ruleSetsDir: File get() = File(appDataDir, "rulesets")

    init {
        appDataDir.mkdirs()
        ruleSetsDir.mkdirs()
    }

    @Synchronized
    fun loadState(): AppState {
        if (!stateFile.exists()) {
            val initial = AppState()
            saveState(initial)
            return initial
        }

        return try {
            val raw = stateFile.readText(Charsets.UTF_8)
            val parsed = jsonOptions.decodeFromString<AppState>(raw)
            var normalized = parsed
            if (normalized.ruleSets.isEmpty()) {
                normalized = normalized.copy(ruleSets = AppState.createDefaultRuleSets())
            }
            if (normalized.clashApiSecret.isBlank()) {
                normalized = normalized.copy(clashApiSecret = UUID.randomUUID().toString().replace("-", ""))
            }
            if (normalized.appUpdateRepo.isBlank() ||
                normalized.appUpdateRepo.equals("leon2801630/SparkBox", ignoreCase = true)
            ) {
                normalized = normalized.copy(appUpdateRepo = "lonleo2801/GlintBox")
            }
            normalized
        } catch (_: Exception) {
            AppState()
        }
    }

    @Synchronized
    fun saveState(state: AppState) {
        appDataDir.mkdirs()
        val encoded = jsonOptions.encodeToString(state)
        writeAtomic(stateFile, encoded)
    }

    fun saveLastGoodConfig(configJson: String) {
        writeAtomic(lastGoodConfigFile, configJson)
    }

    fun loadLastGoodConfig(): String? =
        if (lastGoodConfigFile.exists()) lastGoodConfigFile.readText(Charsets.UTF_8) else null

    companion object {
        private val writeLock = Any()

        val jsonOptions: Json = Json {
            prettyPrint = true
            ignoreUnknownKeys = true
            encodeDefaults = true
            coerceInputValues = true
        }

        fun writeAtomic(target: File, content: String) {
            target.parentFile?.mkdirs()
            val tmp = File(target.parentFile, "${target.name}.${UUID.randomUUID()}.tmp")
            synchronized(writeLock) {
                try {
                    tmp.writeText(content, Charsets.UTF_8)
                    if (target.exists() && !tmp.renameTo(target)) {
                        target.writeText(content, Charsets.UTF_8)
                        tmp.delete()
                    } else if (!target.exists() && !tmp.renameTo(target)) {
                        target.writeText(content, Charsets.UTF_8)
                        tmp.delete()
                    }
                } catch (e: Exception) {
                    runCatching { tmp.delete() }
                    throw e
                }
            }
        }
    }
}
