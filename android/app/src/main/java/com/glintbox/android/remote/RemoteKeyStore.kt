package com.glintbox.android.remote

import android.content.Context
import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.Signature
import java.security.cert.X509Certificate
import java.security.spec.ECGenParameterSpec
import java.util.UUID

class RemoteKeyStore(context: Context) {
    companion object {
        private const val KEYSTORE_PROVIDER = "AndroidKeyStore"
        private const val KEY_ALIAS = "glintbox_remote_client_p256"
        private const val PREFS_NAME = "glintbox_remote_identity"
        private const val KEY_DEVICE_ID = "device_id"
    }

    private val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    val deviceId: String by lazy {
        val existing = prefs.getString(KEY_DEVICE_ID, null)?.trim()
        if (!existing.isNullOrEmpty()) {
            existing
        } else {
            val generated = "android-${UUID.randomUUID().toString().replace("-", "").take(12)}"
            prefs.edit().putString(KEY_DEVICE_ID, generated).apply()
            generated
        }
    }

    val deviceName: String
        get() {
            val brand = Build.MANUFACTURER.orEmpty().trim()
            val model = Build.MODEL.orEmpty().trim()
            val combined = if (model.startsWith(brand, ignoreCase = true)) model else "$brand $model".trim()
            return combined.ifEmpty { "Android 设备" }
        }

    private fun ensureKeyPair(): KeyStore.PrivateKeyEntry {
        val ks = KeyStore.getInstance(KEYSTORE_PROVIDER).apply { load(null) }
        val existing = ks.getEntry(KEY_ALIAS, null) as? KeyStore.PrivateKeyEntry
        if (existing != null) return existing

        val kpg = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, KEYSTORE_PROVIDER)
        val spec = KeyGenParameterSpec.Builder(
            KEY_ALIAS,
            KeyProperties.PURPOSE_SIGN or KeyProperties.PURPOSE_VERIFY
        )
            .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
            .setDigests(KeyProperties.DIGEST_SHA256)
            .build()
        kpg.initialize(spec)
        kpg.generateKeyPair()
        return ks.getEntry(KEY_ALIAS, null) as KeyStore.PrivateKeyEntry
    }

    fun publicKeySpkiBase64(): String {
        val entry = ensureKeyPair()
        return Base64.encodeToString(entry.certificate.publicKey.encoded, Base64.NO_WRAP)
    }

    fun signDer(data: ByteArray): ByteArray {
        val privateKey: PrivateKey = ensureKeyPair().privateKey
        val sig = Signature.getInstance("SHA256withECDSA")
        sig.initSign(privateKey)
        sig.update(data)
        return sig.sign()
    }

    fun verifyHostSignature(cert: X509Certificate, data: ByteArray, derSignature: ByteArray): Boolean =
        runCatching {
            val sig = Signature.getInstance("SHA256withECDSA")
            sig.initVerify(cert.publicKey)
            sig.update(data)
            sig.verify(derSignature)
        }.getOrDefault(false)

    fun certSha256Hex(cert: X509Certificate): String = RemoteProtocol.sha256Hex(cert.encoded)
}
