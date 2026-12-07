package com.glintbox.android.core.parser

import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.SubscriptionProfile
import com.glintbox.android.model.SubscriptionUserInfo
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import java.net.InetSocketAddress
import java.net.Proxy
import java.security.SecureRandom
import java.security.cert.X509Certificate
import java.time.Instant
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

data class SubscriptionFetchResult(
    var success: Boolean = false,
    var error: String? = null,
    var formatDetected: String = "",
    var userInfo: SubscriptionUserInfo? = null,
    val nodes: MutableList<NodeProfile> = mutableListOf(),
    val warnings: MutableList<String> = mutableListOf(),
    var updatedAllowInsecureTls: Boolean? = null
)

object SubscriptionFetcher {
    suspend fun fetch(
        profile: SubscriptionProfile,
        localMixedProxyPort: Int? = null
    ): SubscriptionFetchResult = withContext(Dispatchers.IO) {
        val result = SubscriptionFetchResult()
        if (profile.url.isBlank()) {
            result.error = "订阅链接不能为空"
            return@withContext result
        }

        try {
            executeAttempt(profile, localMixedProxyPort, profile.allowInsecureTls, result)
        } catch (ex: Exception) {
            if (!profile.allowInsecureTls && isSslException(ex)) {
                try {
                    executeAttempt(profile, localMixedProxyPort, allowInsecureTls = true, result)
                    result.updatedAllowInsecureTls = true
                    result.warnings.add("订阅服务器使用自签名证书，已自动兼容跳过 SSL 校验")
                } catch (retryEx: Exception) {
                    result.error = retryEx.cause?.message ?: retryEx.message ?: "订阅拉取失败"
                }
            } else {
                result.error = ex.cause?.message ?: ex.message ?: "订阅拉取失败"
            }
        }

        result
    }

    private fun executeAttempt(
        profile: SubscriptionProfile,
        localMixedProxyPort: Int?,
        allowInsecureTls: Boolean,
        result: SubscriptionFetchResult
    ) {
        val builder = OkHttpClient.Builder()
            .connectTimeout(25, TimeUnit.SECONDS)
            .readTimeout(25, TimeUnit.SECONDS)

        if (profile.useProxyToUpdate && localMixedProxyPort != null && localMixedProxyPort > 0) {
            builder.proxy(Proxy(Proxy.Type.HTTP, InetSocketAddress("127.0.0.1", localMixedProxyPort)))
        } else {
            builder.proxy(Proxy.NO_PROXY)
        }

        if (allowInsecureTls) {
            val trustAll = arrayOf<TrustManager>(
                object : X509TrustManager {
                    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
                    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
                    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
                }
            )
            val sslContext = SSLContext.getInstance("TLS")
            sslContext.init(null, trustAll, SecureRandom())
            builder.sslSocketFactory(sslContext.socketFactory, trustAll[0] as X509TrustManager)
            builder.hostnameVerifier { _, _ -> true }
        }

        val client = builder.build()
        val request = Request.Builder()
            .url(profile.url)
            .header("User-Agent", "GlintBox/1.1 sing-box/1.14.8 clash.meta")
            .get()
            .build()

        client.newCall(request).execute().use { resp ->
            if (!resp.isSuccessful) {
                result.error = "HTTP ${resp.code} ${resp.message}"
                return
            }

            val userInfoHeader = resp.headers("Subscription-Userinfo").joinToString(";")
            if (userInfoHeader.isNotBlank()) {
                result.userInfo = parseUserInfoHeader(userInfoHeader)
            }

            val content = resp.body?.string().orEmpty()
            parsePayload(content, profile.id, result)
            result.success = result.nodes.isNotEmpty() || (result.error == null && result.warnings.isEmpty())
            if (!result.success && result.error == null) {
                result.error = "订阅未解析出任何有效节点"
            }
        }
    }

    fun parsePayload(content: String, subscriptionId: String?, result: SubscriptionFetchResult) {
        val trimmed = content.trim()
        if (trimmed.isEmpty()) {
            result.error = "订阅返回内容为空"
            return
        }

        if (trimmed.startsWith('{') || trimmed.startsWith('[')) {
            result.formatDetected = "sing-box JSON"
            val jsonRes = SingBoxJsonImporter.parse(trimmed, subscriptionId)
            result.nodes.addAll(jsonRes.nodes)
            result.warnings.addAll(jsonRes.errors)
            return
        }

        if (trimmed.contains("proxies:")) {
            result.formatDetected = "Clash / Mihomo YAML"
            val yamlRes = ClashYamlConverter.convert(trimmed, subscriptionId)
            result.nodes.addAll(yamlRes.nodes)
            result.warnings.addAll(yamlRes.errors)
            return
        }

        if (containsShareUriScheme(trimmed)) {
            result.formatDetected = "节点分享链接列表"
            val batch = ShareLinkParser.parseBatch(trimmed, subscriptionId)
            result.nodes.addAll(batch.nodes)
            result.warnings.addAll(batch.errors)
            return
        }

        try {
            val decoded = ShareLinkParser.decodeBase64Flexible(trimmed)
            if (decoded.contains("proxies:")) {
                result.formatDetected = "Base64 Clash YAML"
                val yamlRes = ClashYamlConverter.convert(decoded, subscriptionId)
                result.nodes.addAll(yamlRes.nodes)
                result.warnings.addAll(yamlRes.errors)
                return
            }

            result.formatDetected = "Base64 分享链接订阅"
            val batch = ShareLinkParser.parseBatch(decoded, subscriptionId)
            result.nodes.addAll(batch.nodes)
            result.warnings.addAll(batch.errors)
        } catch (e: Exception) {
            result.error = "无法识别订阅格式: ${e.message}"
        }
    }

    fun parseUserInfoHeader(header: String?): SubscriptionUserInfo? {
        if (header.isNullOrBlank()) return null
        var upload: Long? = null
        var download: Long? = null
        var total: Long? = null
        var expireAt: String? = null
        var any = false

        for (part in header.split(';')) {
            val trimmed = part.trim()
            val eq = trimmed.indexOf('=')
            if (eq <= 0) continue
            val key = trimmed.substring(0, eq).trim().lowercase()
            val valLong = trimmed.substring(eq + 1).trim().toLongOrNull() ?: continue
            when (key) {
                "upload" -> { upload = valLong; any = true }
                "download" -> { download = valLong; any = true }
                "total" -> { total = valLong; any = true }
                "expire" -> {
                    if (valLong > 0L) {
                        expireAt = Instant.ofEpochSecond(valLong).toString()
                    }
                    any = true
                }
            }
        }
        return if (any) SubscriptionUserInfo(upload, download, total, expireAt) else null
    }

    private fun isSslException(ex: Exception): Boolean {
        var cur: Throwable? = ex
        while (cur != null) {
            if (cur is SSLException) return true
            val msg = cur.message.orEmpty()
            if (msg.contains("SSL", ignoreCase = true) || msg.contains("certificate", ignoreCase = true)) {
                return true
            }
            cur = cur.cause
        }
        return false
    }

    private fun containsShareUriScheme(text: String): Boolean {
        val schemes = listOf(
            "vless://", "vmess://", "trojan://", "ss://", "hysteria2://",
            "hy2://", "tuic://", "anytls://", "wireguard://", "wg://", "socks5://"
        )
        return schemes.any { text.contains(it, ignoreCase = true) }
    }
}
