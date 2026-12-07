package com.glintbox.android.core.storage

import com.glintbox.android.model.AppState
import com.glintbox.android.model.BackupEnvelope
import com.glintbox.android.model.BackupImportMode
import kotlinx.serialization.encodeToString
import java.io.IOException
import java.security.GeneralSecurityException
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.PBEKeySpec
import javax.crypto.spec.SecretKeySpec
import kotlin.io.encoding.Base64
import kotlin.io.encoding.ExperimentalEncodingApi

class UnauthorizedBackupException(message: String) : SecurityException(message)

@OptIn(ExperimentalEncodingApi::class)
object BackupService {
    private const val PBKDF2_ITERATIONS = 100_000
    private const val SALT_BYTES = 16
    private const val NONCE_BYTES = 12
    private const val TAG_BYTES = 16
    private const val KEY_BITS = 256
    private val secureRandom = SecureRandom()

    fun exportBackup(state: AppState, password: String? = null): String {
        if (password.isNullOrEmpty()) {
            val envelope = BackupEnvelope(
                encrypted = false,
                plainState = state
            )
            return ConfigStore.jsonOptions.encodeToString(envelope)
        }

        val stateJson = ConfigStore.jsonOptions.encodeToString(state)
        val plaintext = stateJson.toByteArray(Charsets.UTF_8)

        val salt = ByteArray(SALT_BYTES).also { secureRandom.nextBytes(it) }
        val nonce = ByteArray(NONCE_BYTES).also { secureRandom.nextBytes(it) }
        val key = deriveKey(password, salt, PBKDF2_ITERATIONS)

        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(TAG_BYTES * 8, nonce))
        val cipherAndTag = cipher.doFinal(plaintext)

        val ctLen = cipherAndTag.size - TAG_BYTES
        val ciphertext = cipherAndTag.copyOfRange(0, ctLen)
        val tag = cipherAndTag.copyOfRange(ctLen, cipherAndTag.size)

        val encryptedEnvelope = BackupEnvelope(
            encrypted = true,
            kdf = "PBKDF2-SHA256",
            iterations = PBKDF2_ITERATIONS,
            saltBase64 = Base64.encode(salt),
            nonceBase64 = Base64.encode(nonce),
            tagBase64 = Base64.encode(tag),
            ciphertextBase64 = Base64.encode(ciphertext)
        )
        return ConfigStore.jsonOptions.encodeToString(encryptedEnvelope)
    }

    fun importBackup(
        backupJson: String,
        currentState: AppState,
        mode: BackupImportMode,
        password: String? = null
    ): AppState {
        val envelope = try {
            ConfigStore.jsonOptions.decodeFromString<BackupEnvelope>(backupJson)
        } catch (e: Exception) {
            throw IOException("无效的备份文件格式: ${e.message}", e)
        }

        val imported: AppState = if (!envelope.encrypted) {
            envelope.plainState ?: throw IOException("备份文件缺少配置内容")
        } else {
            if (password.isNullOrEmpty()) {
                throw UnauthorizedBackupException("该备份文件已加密，请提供解密密码")
            }

            val salt = Base64.decode(envelope.saltBase64 ?: throw IOException("缺少 Salt"))
            val nonce = Base64.decode(envelope.nonceBase64 ?: throw IOException("缺少 Nonce"))
            val tag = Base64.decode(envelope.tagBase64 ?: throw IOException("缺少 Tag"))
            val ciphertext = Base64.decode(envelope.ciphertextBase64 ?: throw IOException("缺少密文"))

            if (tag.size != TAG_BYTES) {
                throw IOException("无效的 GCM Tag 长度")
            }

            val iterations = if (envelope.iterations > 0) envelope.iterations else PBKDF2_ITERATIONS
            val key = deriveKey(password, salt, iterations)

            val combined = ByteArray(ciphertext.size + tag.size)
            System.arraycopy(ciphertext, 0, combined, 0, ciphertext.size)
            System.arraycopy(tag, 0, combined, ciphertext.size, tag.size)

            val plaintext = try {
                val cipher = Cipher.getInstance("AES/GCM/NoPadding")
                cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(TAG_BYTES * 8, nonce))
                cipher.doFinal(combined)
            } catch (_: GeneralSecurityException) {
                throw UnauthorizedBackupException("密码错误或备份文件已损坏")
            }

            val stateJson = String(plaintext, Charsets.UTF_8)
            try {
                ConfigStore.jsonOptions.decodeFromString<AppState>(stateJson)
            } catch (e: Exception) {
                throw IOException("解密后状态解析失败: ${e.message}", e)
            }
        }

        val normalizedImported = if (imported.ruleSets.isEmpty()) {
            imported.copy(ruleSets = AppState.createDefaultRuleSets())
        } else {
            imported
        }

        if (mode == BackupImportMode.OVERWRITE) {
            return normalizedImported
        }

        val mergedNodes = currentState.nodes.toMutableList()
        for (node in normalizedImported.nodes) {
            val dup = mergedNodes.any { existing ->
                existing.id == node.id ||
                    (existing.name == node.name && existing.server == node.server && existing.port == node.port)
            }
            if (!dup) {
                mergedNodes.add(node)
            }
        }

        val mergedSubs = currentState.subscriptions.toMutableList()
        for (sub in normalizedImported.subscriptions) {
            if (mergedSubs.none { it.url.equals(sub.url, ignoreCase = true) }) {
                mergedSubs.add(sub)
            }
        }

        val mergedRaw = currentState.rawProfiles.toMutableList()
        for (raw in normalizedImported.rawProfiles) {
            if (mergedRaw.none { it.id == raw.id }) {
                mergedRaw.add(raw)
            }
        }

        val mergedRules = currentState.customRules.toMutableList()
        var maxOrder = mergedRules.maxOfOrNull { it.order } ?: 0
        for (cr in normalizedImported.customRules) {
            val dup = mergedRules.any {
                it.matchType == cr.matchType && it.pattern == cr.pattern && it.action == cr.action
            }
            if (!dup) {
                maxOrder += 1
                mergedRules.add(cr.copy(order = maxOrder))
            }
        }

        val mergedClaudeDomains = currentState.claudePreset.customDomains.toMutableList()
        for (d in normalizedImported.claudePreset.customDomains) {
            if (mergedClaudeDomains.none { it.equals(d, ignoreCase = true) }) {
                mergedClaudeDomains.add(d)
            }
        }

        val mergedProtectedApps = currentState.killSwitch.protectedAppPaths.toMutableList()
        for (app in normalizedImported.killSwitch.protectedAppPaths) {
            if (mergedProtectedApps.none { it.equals(app, ignoreCase = true) }) {
                mergedProtectedApps.add(app)
            }
        }

        return currentState.copy(
            nodes = mergedNodes,
            subscriptions = mergedSubs,
            rawProfiles = mergedRaw,
            customRules = mergedRules,
            claudePreset = currentState.claudePreset.copy(customDomains = mergedClaudeDomains),
            killSwitch = currentState.killSwitch.copy(protectedAppPaths = mergedProtectedApps)
        )
    }

    fun isEncryptedBackup(backupJson: String): Boolean {
        return try {
            ConfigStore.jsonOptions.decodeFromString<BackupEnvelope>(backupJson).encrypted
        } catch (_: Exception) {
            false
        }
    }

    private fun deriveKey(password: String, salt: ByteArray, iterations: Int): ByteArray {
        val spec = PBEKeySpec(password.toCharArray(), salt, iterations, KEY_BITS)
        return try {
            SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).encoded
        } finally {
            spec.clearPassword()
        }
    }
}
