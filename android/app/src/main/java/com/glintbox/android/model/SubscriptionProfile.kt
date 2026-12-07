package com.glintbox.android.model

import kotlinx.serialization.Serializable
import java.util.UUID

@Serializable
data class SubscriptionUserInfo(
    val uploadBytes: Long? = null,
    val downloadBytes: Long? = null,
    val totalBytes: Long? = null,
    val expireAt: String? = null
) {
    val usedBytes: Long
        get() = (uploadBytes ?: 0L) + (downloadBytes ?: 0L)

    val remainingBytes: Long?
        get() = totalBytes?.let { (it - usedBytes).coerceAtLeast(0L) }

    val usagePercentage: Double
        get() = if (totalBytes != null && totalBytes > 0L) {
            (usedBytes.toDouble() / totalBytes.toDouble() * 100.0).coerceIn(0.0, 100.0)
        } else {
            0.0
        }
}

@Serializable
data class SubscriptionProfile(
    val id: String = UUID.randomUUID().toString().replace("-", "").take(12),
    val name: String = "新订阅",
    val url: String = "",
    val enabled: Boolean = true,
    val autoUpdateHours: Int = 24,
    val useProxyToUpdate: Boolean = false,
    val allowInsecureTls: Boolean = false,
    val lastUpdatedAt: String? = null,
    val lastError: String? = null,
    val formatDetected: String? = null,
    val userInfo: SubscriptionUserInfo? = null
)
