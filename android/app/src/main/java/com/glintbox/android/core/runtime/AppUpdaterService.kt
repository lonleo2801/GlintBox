package com.glintbox.android.core.runtime

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.longOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import java.io.File
import java.net.InetSocketAddress
import java.net.Proxy
import java.security.MessageDigest
import java.util.concurrent.TimeUnit

data class AppReleaseInfo(
    val tagName: String,
    val version: String,
    val name: String,
    val releaseNotes: String,
    val htmlUrl: String,
    val publishedAt: String?,
    val assetName: String,
    val downloadUrl: String?,
    val assetSizeBytes: Long,
    val sha256SumsUrl: String?,
    val expectedSha256: String?
)

data class AppUpdateCheckResult(
    val success: Boolean,
    val hasUpdate: Boolean,
    val currentVersion: String,
    val release: AppReleaseInfo? = null,
    val message: String
)

object AppUpdaterService {
    const val DEFAULT_REPOSITORY = "lonleo2801/GlintBox"
    private val repoRegex = Regex("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")
    private val checksumLineRegex = Regex("""^\s*([A-Fa-f0-9]{64})\s+\*?(.+?)\s*$""")
    private val markdownHeadingRegex = Regex("""^\s*(#{1,6})\s+(.+?)\s*#*\s*$""")
    private val winWordRegex = Regex("""\bwin\b""", RegexOption.IGNORE_CASE)
    private val jsonParser = Json { ignoreUnknownKeys = true }

    fun normalizeVersion(raw: String?): String {
        if (raw.isNullOrBlank()) return ""
        var s = raw.trim()
        if (s.startsWith('v', ignoreCase = true)) s = s.substring(1)
        val plusIdx = s.indexOf('+')
        if (plusIdx >= 0) s = s.substring(0, plusIdx)
        val dashIdx = s.indexOf("-debug", ignoreCase = true)
        if (dashIdx >= 0) s = s.substring(0, dashIdx)
        return s.trim()
    }

    fun isNewerVersion(currentVersion: String, candidateTag: String): Boolean {
        val cur = parseSemVer(currentVersion) ?: return false
        val cand = parseSemVer(candidateTag) ?: return false
        val coreCmp = compareVersionTuple(cand.first, cur.first)
        if (coreCmp != 0) return coreCmp > 0
        val curPre = cur.second
        val candPre = cand.second
        if (curPre.isEmpty() && candPre.isEmpty()) return false
        if (candPre.isEmpty()) return true
        if (curPre.isEmpty()) return false
        return candPre.compareTo(curPre, ignoreCase = true) > 0
    }

    fun parseReleaseJson(
        json: String,
        supportedAbis: List<String> = listOf("arm64-v8a", "armeabi-v7a", "x86_64")
    ): AppReleaseInfo? {
        val root = jsonParser.parseToJsonElement(json) as? JsonObject ?: return null
        if ((root["draft"] as? JsonPrimitive)?.booleanOrNull == true) return null

        val tag = (root["tag_name"] as? JsonPrimitive)?.content.orEmpty()
        val version = normalizeVersion(tag)
        if (version.isBlank()) return null

        val name = (root["name"] as? JsonPrimitive)?.content?.takeIf { it.isNotBlank() } ?: tag
        val body = (root["body"] as? JsonPrimitive)?.content.orEmpty()
        val htmlUrl = (root["html_url"] as? JsonPrimitive)?.content.orEmpty()
        val publishedAt = (root["published_at"] as? JsonPrimitive)?.content

        data class ApkCandidate(val name: String, val url: String, val size: Long, val digest: String?)

        val apkCandidates = mutableListOf<ApkCandidate>()
        var shaSumsUrl: String? = null

        val assets = root["assets"] as? JsonArray
        if (assets != null) {
            for (el in assets) {
                val obj = el as? JsonObject ?: continue
                val assetName = (obj["name"] as? JsonPrimitive)?.content.orEmpty()
                val dlUrl = (obj["browser_download_url"] as? JsonPrimitive)?.content
                val size = (obj["size"] as? JsonPrimitive)?.longOrNull ?: 0L
                val digest = extractSha256Digest((obj["digest"] as? JsonPrimitive)?.content)

                if (assetName.equals("SHA256SUMS.txt", ignoreCase = true) ||
                    assetName.endsWith(".sha256", ignoreCase = true)
                ) {
                    if (shaSumsUrl == null) shaSumsUrl = dlUrl
                    continue
                }

                if (!dlUrl.isNullOrBlank() && assetName.endsWith(".apk", ignoreCase = true)) {
                    apkCandidates.add(ApkCandidate(assetName, dlUrl, size, digest))
                }
            }
        }

        val chosen = selectBestApk(apkCandidates, supportedAbis) { it.name }
        return AppReleaseInfo(
            tagName = tag,
            version = version,
            name = name,
            releaseNotes = extractPlatformReleaseNotes(body, "android"),
            htmlUrl = htmlUrl,
            publishedAt = publishedAt,
            assetName = chosen?.name ?: "GlintBox-$version-android-universal.apk",
            downloadUrl = chosen?.url,
            assetSizeBytes = chosen?.size ?: 0L,
            sha256SumsUrl = shaSumsUrl,
            expectedSha256 = chosen?.digest
        )
    }

    internal fun <T> selectBestApk(
        candidates: List<T>,
        supportedAbis: List<String>,
        getName: (T) -> String
    ): T? {
        if (candidates.isEmpty()) return null
        for (abi in supportedAbis) {
            val hit = candidates.firstOrNull { getName(it).contains(abi, ignoreCase = true) }
            if (hit != null) return hit
        }
        return candidates.firstOrNull { getName(it).contains("universal", ignoreCase = true) }
            ?: candidates.first()
    }

    fun parseSha256FromChecksums(checksumsText: String, assetName: String): String? {
        if (checksumsText.isBlank() || assetName.isBlank()) return null
        for (rawLine in checksumsText.split('\r', '\n')) {
            val trimmed = rawLine.trim()
            if (trimmed.isEmpty()) continue
            val m = checksumLineRegex.matchEntire(trimmed) ?: continue
            val hash = m.groupValues[1]
            val file = m.groupValues[2].trim().substringAfterLast('/').substringAfterLast('\\')
            if (file.equals(assetName, ignoreCase = true)) {
                return hash.uppercase()
            }
        }
        return null
    }

    fun extractPlatformReleaseNotes(rawBody: String?, targetPlatform: String = "android"): String {
        if (rawBody.isNullOrBlank()) return ""

        val target = targetPlatform.trim().lowercase()
        val lines = rawBody.replace("\r\n", "\n").replace('\r', '\n').split('\n')
        var foundAnyPlatformSection = false
        var currentSection: String? = null
        var currentSectionLevel = Int.MAX_VALUE
        val targetLines = mutableListOf<String>()
        val commonLines = mutableListOf<String>()

        for (line in lines) {
            val m = markdownHeadingRegex.matchEntire(line)
            if (m != null) {
                val level = m.groupValues[1].length
                val title = m.groupValues[2].trim()
                val classified = classifyPlatformHeading(title)

                if (classified == "windows" || classified == "android") {
                    foundAnyPlatformSection = true
                    currentSection = classified
                    currentSectionLevel = level
                    continue
                }

                if (classified == "common") {
                    currentSection = "common"
                    currentSectionLevel = level
                    continue
                }

                if (currentSection != null && level <= currentSectionLevel) {
                    currentSection = null
                    currentSectionLevel = Int.MAX_VALUE
                } else if (currentSection != null) {
                    if (currentSection == target) targetLines.add(line)
                    else if (currentSection == "common") commonLines.add(line)
                }
                continue
            }

            if (currentSection == target) targetLines.add(line)
            else if (currentSection == "common") commonLines.add(line)
        }

        if (!foundAnyPlatformSection) {
            return rawBody.trim()
        }

        val targetText = targetLines.joinToString("\n").trim()
        val commonText = commonLines.joinToString("\n").trim()
        return when {
            targetText.isNotEmpty() && commonText.isNotEmpty() -> "$targetText\n\n$commonText"
            targetText.isNotEmpty() -> targetText
            commonText.isNotEmpty() -> commonText
            else -> ""
        }
    }

    private fun classifyPlatformHeading(title: String): String? {
        val lower = title.trim().lowercase()
        val isWin = lower.contains("windows") ||
            lower.contains("桌面端") ||
            lower.contains("电脑端") ||
            lower.contains("pc端") ||
            winWordRegex.containsMatchIn(lower)
        val isAndroid = lower.contains("android") || lower.contains("安卓")

        if (isWin && isAndroid) return null
        if (isWin) return "windows"
        if (isAndroid) return "android"
        if (lower.contains("common") ||
            lower.contains("shared") ||
            lower.contains("通用") ||
            lower.contains("双端") ||
            lower.contains("全平台")
        ) {
            return "common"
        }
        return null
    }

    suspend fun checkLatestRelease(
        repo: String?,
        currentVersion: String,
        useProxy: Boolean,
        mixedPort: Int?,
        supportedAbis: List<String>
    ): AppUpdateCheckResult = withContext(Dispatchers.IO) {
        val curVer = normalizeVersion(currentVersion).ifBlank { "1.1.0" }
        val normalizedRepo = repo?.trim()?.takeIf { it.isNotEmpty() } ?: DEFAULT_REPOSITORY
        if (!repoRegex.matches(normalizedRepo)) {
            return@withContext AppUpdateCheckResult(
                success = false,
                hasUpdate = false,
                currentVersion = curVer,
                message = "GitHub 仓库格式无效: $normalizedRepo"
            )
        }

        val apiUrl = "https://api.github.com/repos/$normalizedRepo/releases/latest"
        try {
            val (code, body) = getStringWithProxyFallback(apiUrl, useProxy, mixedPort, 15_000L)
            if (code == 404) {
                return@withContext AppUpdateCheckResult(true, false, curVer, message = "当前仓库尚未发布正式 Release")
            }
            if (code !in 200..299) {
                return@withContext AppUpdateCheckResult(false, false, curVer, message = "检查更新失败 (HTTP $code)")
            }

            val release = parseReleaseJson(body, supportedAbis)
            if (release == null) {
                return@withContext AppUpdateCheckResult(true, false, curVer, message = "暂未找到已发布的版本信息")
            }
            val hasUpdate = isNewerVersion(curVer, release.tagName)
            AppUpdateCheckResult(
                success = true,
                hasUpdate = hasUpdate,
                currentVersion = curVer,
                release = release,
                message = if (hasUpdate) "发现新版本 v${release.version}" else "当前已是最新版本 (v$curVer)"
            )
        } catch (e: Exception) {
            AppUpdateCheckResult(false, false, curVer, message = "检查更新失败: ${e.message}")
        }
    }

    suspend fun downloadApk(
        release: AppReleaseInfo,
        cacheDir: File,
        useProxy: Boolean,
        mixedPort: Int?,
        onProgress: (Long, Long) -> Unit = { _, _ -> }
    ): File = withContext(Dispatchers.IO) {
        val url = release.downloadUrl
            ?: throw IllegalStateException("该 Release 未附带适用于安卓的安装包 (.apk)")

        val updateDir = File(cacheDir, "updates").apply { mkdirs() }
        val safeName = release.assetName.substringAfterLast('/').substringAfterLast('\\')
            .ifBlank { "GlintBox-${release.version}-android.apk" }
        val targetFile = File(updateDir, safeName)
        val partFile = File(updateDir, "$safeName.part")

        try {
            executeWithFallback(buildClient(useProxy, mixedPort, 600_000L), url, useProxy, mixedPort, 600_000L).use { resp ->
                if (!resp.isSuccessful) throw IllegalStateException("下载失败 HTTP ${resp.code}")
                val body = resp.body ?: throw IllegalStateException("下载响应体为空")
                val totalBytes = body.contentLength().takeIf { it > 0 } ?: release.assetSizeBytes

                partFile.outputStream().use { out ->
                    body.byteStream().use { input ->
                        val buf = ByteArray(65536)
                        var downloaded = 0L
                        while (true) {
                            val read = input.read(buf)
                            if (read <= 0) break
                            out.write(buf, 0, read)
                            downloaded += read
                            onProgress(downloaded, totalBytes)
                        }
                    }
                }
            }

            verifyApkHeaderAndSize(partFile)

            var expectedSha = release.expectedSha256
            if (expectedSha.isNullOrBlank() && !release.sha256SumsUrl.isNullOrBlank()) {
                expectedSha = tryFetchExpectedSha256(release.sha256SumsUrl, safeName, useProxy, mixedPort)
            }
            if (!expectedSha.isNullOrBlank()) {
                val actualSha = computeSha256(partFile)
                if (!actualSha.equals(expectedSha, ignoreCase = true)) {
                    throw IllegalStateException("APK SHA256 校验不匹配（期望 ${expectedSha.take(12)}...，实际 ${actualSha.take(12)}...）")
                }
            }

            if (targetFile.exists()) targetFile.delete()
            if (!partFile.renameTo(targetFile)) {
                partFile.copyTo(targetFile, overwrite = true)
                partFile.delete()
            }
            targetFile
        } catch (e: Exception) {
            runCatching { partFile.delete() }
            runCatching { targetFile.delete() }
            throw e
        }
    }

    private fun tryFetchExpectedSha256(
        checksumsUrl: String,
        assetName: String,
        useProxy: Boolean,
        mixedPort: Int?
    ): String? = runCatching {
        val (code, text) = getStringWithProxyFallback(checksumsUrl, useProxy, mixedPort, 15_000L)
        if (code in 200..299) parseSha256FromChecksums(text, assetName) else null
    }.getOrNull()

    private fun getStringWithProxyFallback(
        url: String,
        useProxy: Boolean,
        mixedPort: Int?,
        timeoutMs: Long
    ): Pair<Int, String> {
        val resp = executeWithFallback(buildClient(useProxy, mixedPort, timeoutMs), url, useProxy, mixedPort, timeoutMs)
        resp.use {
            return it.code to (it.body?.string().orEmpty())
        }
    }

    private fun executeWithFallback(
        primaryClient: OkHttpClient,
        url: String,
        useProxy: Boolean,
        mixedPort: Int?,
        timeoutMs: Long
    ): Response {
        val req = Request.Builder()
            .url(url)
            .header("User-Agent", "GlintBox-Updater/1.1")
            .header("Accept", "application/vnd.github+json")
            .get()
            .build()
        if (useProxy && mixedPort != null && mixedPort > 0) {
            try {
                return primaryClient.newCall(req).execute()
            } catch (_: Exception) {
                // fallback to direct
            }
        }
        return buildClient(useProxy = false, mixedPort = null, timeoutMs = timeoutMs).newCall(req).execute()
    }

    private fun buildClient(useProxy: Boolean, mixedPort: Int?, timeoutMs: Long): OkHttpClient {
        val builder = OkHttpClient.Builder()
            .connectTimeout(15, TimeUnit.SECONDS)
            .readTimeout(timeoutMs, TimeUnit.MILLISECONDS)
        if (useProxy && mixedPort != null && mixedPort > 0) {
            builder.proxy(Proxy(Proxy.Type.HTTP, InetSocketAddress("127.0.0.1", mixedPort)))
        } else {
            builder.proxy(Proxy.NO_PROXY)
        }
        return builder.build()
    }

    private fun verifyApkHeaderAndSize(file: File) {
        if (!file.exists() || file.length() < 1024L * 1024L) {
            throw IllegalStateException("下载的 APK 文件不完整或体积异常")
        }
        val header = ByteArray(2)
        file.inputStream().use {
            if (it.read(header) < 2 || header[0] != 'P'.code.toByte() || header[1] != 'K'.code.toByte()) {
                throw IllegalStateException("下载的文件不是有效的 APK（缺少 ZIP/PK 文件头）")
            }
        }
    }

    private fun computeSha256(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        val buf = ByteArray(65536)
        file.inputStream().use { input ->
            while (true) {
                val r = input.read(buf)
                if (r <= 0) break
                digest.update(buf, 0, r)
            }
        }
        return digest.digest().joinToString("") { "%02X".format(it) }
    }

    private fun extractSha256Digest(raw: String?): String? {
        if (raw.isNullOrBlank()) return null
        var s = raw.trim()
        if (s.startsWith("sha256:", ignoreCase = true)) s = s.substring(7).trim()
        return if (s.length == 64) s.uppercase() else null
    }

    private fun parseSemVer(raw: String?): Pair<List<Int>, String>? {
        var s = normalizeVersion(raw)
        if (s.isEmpty()) return null
        var pre = ""
        val dashIdx = s.indexOf('-')
        if (dashIdx >= 0) {
            pre = s.substring(dashIdx + 1).trim()
            s = s.substring(0, dashIdx).trim()
        }
        val parts = s.split('.')
        if (parts.size !in 2..4) return null
        val nums = parts.map { it.toIntOrNull() ?: return null }
        val padded = List(4) { idx -> nums.getOrElse(idx) { 0 } }
        return padded to pre
    }

    private fun compareVersionTuple(a: List<Int>, b: List<Int>): Int {
        for (i in 0 until 4) {
            if (a[i] != b[i]) return a[i].compareTo(b[i])
        }
        return 0
    }
}
