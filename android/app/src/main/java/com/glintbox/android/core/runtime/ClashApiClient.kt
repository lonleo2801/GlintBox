package com.glintbox.android.core.runtime

import com.glintbox.android.model.ActiveConnectionItem
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.TrafficSample
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.longOrNull
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.net.URLEncoder
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

class ClashApiClient {
    private val jsonParser = Json { ignoreUnknownKeys = true }
    private val jsonMedia = "application/json; charset=utf-8".toMediaType()
    private val httpClient = OkHttpClient.Builder()
        .connectTimeout(5, TimeUnit.SECONDS)
        .readTimeout(15, TimeUnit.SECONDS)
        .build()

    @Volatile
    private var port: Int = 9090

    @Volatile
    private var secret: String = ""

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private var streamingJob: Job? = null
    private val isStreaming = AtomicBoolean(false)

    var onTrafficReceived: ((TrafficSample) -> Unit)? = null
    var onConnectionsUpdated: ((List<ActiveConnectionItem>, Long, Long) -> Unit)? = null

    fun configure(port: Int, secret: String) {
        this.port = port
        this.secret = secret
    }

    fun startStreaming() {
        stopStreaming()
        isStreaming.set(true)
        streamingJob = scope.launch {
            launch { runWsLoop("/traffic", ::handleTrafficMessage) }
            launch { runWsLoop("/connections", ::handleConnectionsMessage) }
        }
    }

    fun stopStreaming() {
        isStreaming.set(false)
        streamingJob?.cancel()
        streamingJob = null
    }

    suspend fun switchProxy(selectorGroup: String, nodeTag: String): Boolean = withContext(Dispatchers.IO) {
        runCatching {
            val encodedGroup = URLEncoder.encode(selectorGroup, "UTF-8")
            val body = JsonObject(mapOf("name" to JsonPrimitive(nodeTag))).toString()
            val req = requestBuilder("http://127.0.0.1:$port/proxies/$encodedGroup")
                .put(body.toRequestBody(jsonMedia))
                .build()
            httpClient.newCall(req).execute().use { it.isSuccessful }
        }.getOrDefault(false)
    }

    suspend fun setMode(mode: RoutingMode): Boolean = withContext(Dispatchers.IO) {
        runCatching {
            val body = JsonObject(mapOf("mode" to JsonPrimitive(mode.clashName))).toString()
            val req = requestBuilder("http://127.0.0.1:$port/configs")
                .patch(body.toRequestBody(jsonMedia))
                .build()
            httpClient.newCall(req).execute().use { it.isSuccessful }
        }.getOrDefault(false)
    }

    suspend fun testDelay(nodeTag: String, testUrl: String, timeoutMs: Int = 5000): Int = withContext(Dispatchers.IO) {
        runCatching {
            val encodedTag = URLEncoder.encode(nodeTag, "UTF-8")
            val encodedUrl = URLEncoder.encode(testUrl, "UTF-8")
            val url = "http://127.0.0.1:$port/proxies/$encodedTag/delay?timeout=$timeoutMs&url=$encodedUrl"
            val client = httpClient.newBuilder()
                .readTimeout((timeoutMs + 2500).toLong(), TimeUnit.MILLISECONDS)
                .build()
            client.newCall(requestBuilder(url).get().build()).execute().use { resp ->
                if (!resp.isSuccessful) return@runCatching -1
                val txt = resp.body?.string().orEmpty()
                val obj = jsonParser.parseToJsonElement(txt) as? JsonObject ?: return@runCatching -1
                val delay = (obj["delay"] as? JsonPrimitive)?.intOrNull ?: return@runCatching -1
                if (delay > 0) delay else 1
            }
        }.getOrDefault(-1)
    }

    suspend fun fetchConnectionsSnapshot(): Triple<List<ActiveConnectionItem>, Long, Long>? = withContext(Dispatchers.IO) {
        runCatching {
            val req = requestBuilder("http://127.0.0.1:$port/connections").get().build()
            httpClient.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) return@runCatching null
                val body = resp.body?.string().orEmpty()
                parseConnectionsPayload(body)
            }
        }.getOrNull()
    }

    suspend fun closeConnection(connectionId: String): Boolean = withContext(Dispatchers.IO) {
        runCatching {
            val encodedId = URLEncoder.encode(connectionId, "UTF-8")
            val req = requestBuilder("http://127.0.0.1:$port/connections/$encodedId").delete().build()
            httpClient.newCall(req).execute().use { it.isSuccessful }
        }.getOrDefault(false)
    }

    suspend fun closeAllConnections(): Boolean = withContext(Dispatchers.IO) {
        runCatching {
            val req = requestBuilder("http://127.0.0.1:$port/connections").delete().build()
            httpClient.newCall(req).execute().use { it.isSuccessful }
        }.getOrDefault(false)
    }

    private fun requestBuilder(url: String): Request.Builder {
        val builder = Request.Builder().url(url)
        if (secret.isNotBlank()) {
            builder.header("Authorization", "Bearer $secret")
        }
        return builder
    }

    private suspend fun runWsLoop(path: String, onMessage: (String) -> Unit) {
        val wsClient = OkHttpClient.Builder()
            .connectTimeout(5, TimeUnit.SECONDS)
            .readTimeout(0, TimeUnit.MILLISECONDS)
            .build()

        while (isStreaming.get() && scope.isActive) {
            var activeWs: WebSocket? = null
            val closedSignal = kotlinx.coroutines.CompletableDeferred<Unit>()
            try {
                val sep = if (path.contains('?')) "&" else "?"
                val tokenEsc = URLEncoder.encode(secret, "UTF-8")
                val url = "http://127.0.0.1:$port$path${sep}token=$tokenEsc"
                val req = requestBuilder(url).build()
                activeWs = wsClient.newWebSocket(
                    req,
                    object : WebSocketListener() {
                        override fun onMessage(webSocket: WebSocket, text: String) {
                            runCatching { onMessage(text) }
                        }

                        override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                            closedSignal.complete(Unit)
                        }

                        override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                            closedSignal.complete(Unit)
                        }
                    }
                )
                closedSignal.await()
            } catch (_: Exception) {
                activeWs?.cancel()
            }
            if (!isStreaming.get()) {
                activeWs?.cancel()
                break
            }
            delay(1500)
        }
    }

    private fun handleTrafficMessage(msg: String) {
        val obj = jsonParser.parseToJsonElement(msg) as? JsonObject ?: return
        val up = (obj["up"] as? JsonPrimitive)?.longOrNull ?: 0L
        val down = (obj["down"] as? JsonPrimitive)?.longOrNull ?: 0L
        onTrafficReceived?.invoke(TrafficSample(uploadBytesPerSec = up, downloadBytesPerSec = down))
    }

    private fun handleConnectionsMessage(msg: String) {
        val (list, totalUp, totalDown) = parseConnectionsPayload(msg) ?: return
        onConnectionsUpdated?.invoke(list, totalUp, totalDown)
    }

    private fun parseConnectionsPayload(msg: String): Triple<List<ActiveConnectionItem>, Long, Long>? {
        val root = jsonParser.parseToJsonElement(msg) as? JsonObject ?: return null
        val totalUp = (root["uploadTotal"] as? JsonPrimitive)?.longOrNull ?: 0L
        val totalDown = (root["downloadTotal"] as? JsonPrimitive)?.longOrNull ?: 0L
        val conns = root["connections"] as? JsonArray ?: JsonArray(emptyList())
        val items = conns.mapNotNull { el ->
            val c = el as? JsonObject ?: return@mapNotNull null
            val md = c["metadata"] as? JsonObject
            val chains = (c["chains"] as? JsonArray)?.mapNotNull { (it as? JsonPrimitive)?.content }.orEmpty()
            val procPath = (md?.get("processPath") as? JsonPrimitive)?.content.orEmpty()
            val procName = procPath.substringAfterLast('/').substringAfterLast('\\')
                .ifBlank { (md?.get("sourceIP") as? JsonPrimitive)?.content.orEmpty() }
            ActiveConnectionItem(
                id = (c["id"] as? JsonPrimitive)?.content.orEmpty(),
                host = (md?.get("host") as? JsonPrimitive)?.content.orEmpty(),
                destinationIp = (md?.get("destinationIP") as? JsonPrimitive)?.content.orEmpty(),
                destinationPort = (md?.get("destinationPort") as? JsonPrimitive)?.content.orEmpty(),
                network = (md?.get("network") as? JsonPrimitive)?.content.orEmpty(),
                type = (md?.get("type") as? JsonPrimitive)?.content.orEmpty(),
                outbound = chains.joinToString(" → "),
                rule = (c["rule"] as? JsonPrimitive)?.content.orEmpty(),
                processName = procName,
                uploadBytes = (c["upload"] as? JsonPrimitive)?.longOrNull ?: 0L,
                downloadBytes = (c["download"] as? JsonPrimitive)?.longOrNull ?: 0L,
                startTime = (c["start"] as? JsonPrimitive)?.content.orEmpty()
            )
        }
        return Triple(items, totalUp, totalDown)
    }
}
