package com.glintbox.android.model

enum class GlintLogLevel(val label: String) {
    DEBUG("DEBUG"),
    INFO("INFO"),
    WARN("WARN"),
    ERROR("ERROR")
}

data class LogEntryItem(
    val timestamp: Long = System.currentTimeMillis(),
    val level: GlintLogLevel = GlintLogLevel.INFO,
    val source: String = "Core",
    val message: String = ""
)

data class TrafficSample(
    val uploadBytesPerSec: Long = 0L,
    val downloadBytesPerSec: Long = 0L,
    val totalUploadBytes: Long = 0L,
    val totalDownloadBytes: Long = 0L,
    val timestamp: Long = System.currentTimeMillis()
)

data class ActiveConnectionItem(
    val id: String = "",
    val host: String = "",
    val destinationIp: String = "",
    val destinationPort: String = "",
    val network: String = "",
    val type: String = "",
    val outbound: String = "",
    val rule: String = "",
    val processName: String = "",
    val uploadBytes: Long = 0L,
    val downloadBytes: Long = 0L,
    val startTime: String = ""
)

enum class VpnStatus(val label: String) {
    DISCONNECTED("未连接"),
    STARTING("正在启动..."),
    CONNECTED("已连接"),
    RECONNECTING("自动重连中..."),
    TEMPORARY_FAILOVER("临时备选节点"),
    FAULTED("连接异常"),
    STOPPING("正在断开...")
}
