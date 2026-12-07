package com.glintbox.android.core.runtime

import com.glintbox.android.model.AppState
import com.glintbox.android.model.LogEntryItem
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

object LogRedactor {
    private val uuidRegex = Regex("""\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b""")
    private val secretFieldRegex = Regex(
        """("(?:password|uuid|private_key|public_key|pre_shared_key|secret|token|Authorization)"\s*:\s*")([^"]+)(")""",
        RegexOption.IGNORE_CASE
    )
    private val bearerRegex = Regex("""(Bearer\s+)([A-Za-z0-9\-._~+/]+=*)""", RegexOption.IGNORE_CASE)

    fun redact(input: String, state: AppState? = null): String {
        if (input.isEmpty()) return input

        var result = uuidRegex.replace(input, "[REDACTED_UUID]")
        result = secretFieldRegex.replace(result, "$1[REDACTED]$3")
        result = bearerRegex.replace(result, "$1[REDACTED_TOKEN]")

        if (state != null) {
            if (state.clashApiSecret.isNotBlank()) {
                result = result.replace(state.clashApiSecret, "[REDACTED_SECRET]")
            }
            for (node in state.nodes) {
                if (node.server.length > 3) {
                    result = result.replace(node.server, "[REDACTED_SERVER]", ignoreCase = true)
                }
                if (!node.password.isNullOrBlank() && node.password.length > 3) {
                    result = result.replace(node.password, "[REDACTED_PASSWORD]")
                }
                if (!node.uuid.isNullOrBlank() && node.uuid.length > 6) {
                    result = result.replace(node.uuid, "[REDACTED_UUID]", ignoreCase = true)
                }
                if (!node.tls.realityPublicKey.isNullOrBlank()) {
                    result = result.replace(node.tls.realityPublicKey, "[REDACTED_KEY]")
                }
                if (!node.wireGuard?.privateKey.isNullOrBlank()) {
                    result = result.replace(node.wireGuard.privateKey, "[REDACTED_KEY]")
                }
            }
            for (sub in state.subscriptions) {
                if (sub.url.isNotBlank()) {
                    result = result.replace(sub.url, "[REDACTED_SUB_URL]", ignoreCase = true)
                }
            }
        }
        return result
    }

    fun formatRedactedLogBundle(logs: List<LogEntryItem>, state: AppState? = null): String {
        val fmt = SimpleDateFormat("yyyy-MM-dd HH:mm:ss.SSS", Locale.US)
        return logs.joinToString("\n") { entry ->
            val ts = fmt.format(Date(entry.timestamp))
            "[$ts] [${entry.level.label.padEnd(5)}] [${entry.source}] ${redact(entry.message, state)}"
        }
    }
}
