package com.glintbox.android.core.parser

import com.glintbox.android.model.AppState
import com.glintbox.android.model.NodeProfile

data class SubscriptionMergeResult(
    val updatedState: AppState,
    val hasSubstantiveChanges: Boolean,
    val addedCount: Int,
    val removedCount: Int,
    val updatedCount: Int,
    val activeNodeReplaced: Boolean,
    val mergedSubscriptionNodes: List<NodeProfile>
)

object SubscriptionNodeMerger {
    fun mergeSubscriptionNodes(
        state: AppState,
        subscriptionId: String,
        fetchedNodes: List<NodeProfile>
    ): SubscriptionMergeResult {
        val oldSubNodes = state.nodes.filter { it.subscriptionId == subscriptionId }
        val firstOldIndex = state.nodes.indexOfFirst { it.subscriptionId == subscriptionId }
        val oldActiveNode = state.nodes.firstOrNull { it.id == state.activeNodeId }

        val matchedOld = arrayOfNulls<NodeProfile>(fetchedNodes.size)
        val claimedOldIds = hashSetOf<String>()

        // Pass 1: exact match on Protocol + Server (ignoreCase) + Port + Name (exact)
        for (i in fetchedNodes.indices) {
            val incoming = fetchedNodes[i]
            val exact = oldSubNodes.firstOrNull { old ->
                old.id !in claimedOldIds &&
                    old.protocol == incoming.protocol &&
                    old.port == incoming.port &&
                    old.server.trim().equals(incoming.server.trim(), ignoreCase = true) &&
                    old.name.trim() == incoming.name.trim()
            }
            if (exact != null) {
                matchedOld[i] = exact
                claimedOldIds.add(exact.id)
            }
        }

        // Pass 2: unique Name match
        val remainingIncomingByName = fetchedNodes.indices
            .filter { matchedOld[it] == null }
            .map { it to fetchedNodes[it].name.trim() }
            .filter { it.second.isNotEmpty() }
            .groupBy { it.second }
            .filterValues { it.size == 1 }
            .mapValues { it.value.first().first }

        val remainingOldByName = oldSubNodes
            .filter { it.id !in claimedOldIds }
            .map { it to it.name.trim() }
            .filter { it.second.isNotEmpty() }
            .groupBy { it.second }
            .filterValues { it.size == 1 }
            .mapValues { it.value.first().first }

        for ((nameKey, idx) in remainingIncomingByName) {
            val oldByName = remainingOldByName[nameKey]
            if (oldByName != null && claimedOldIds.add(oldByName.id)) {
                matchedOld[idx] = oldByName
            }
        }

        // Pass 3: unique Protocol + Server + Port match
        data class EpKey(val protocol: Any, val server: String, val port: Int)

        val remainingIncomingByEp = fetchedNodes.indices
            .filter { matchedOld[it] == null }
            .map { it to EpKey(fetchedNodes[it].protocol, fetchedNodes[it].server.trim().uppercase(), fetchedNodes[it].port) }
            .filter { it.second.server.isNotEmpty() }
            .groupBy { it.second }
            .filterValues { it.size == 1 }
            .mapValues { it.value.first().first }

        val remainingOldByEp = oldSubNodes
            .filter { it.id !in claimedOldIds }
            .map { it to EpKey(it.protocol, it.server.trim().uppercase(), it.port) }
            .filter { it.second.server.isNotEmpty() }
            .groupBy { it.second }
            .filterValues { it.size == 1 }
            .mapValues { it.value.first().first }

        for ((epKey, idx) in remainingIncomingByEp) {
            val oldByEp = remainingOldByEp[epKey]
            if (oldByEp != null && claimedOldIds.add(oldByEp.id)) {
                matchedOld[idx] = oldByEp
            }
        }

        var addedCount = 0
        var updatedCount = 0
        var matchedCount = 0
        val mergedList = ArrayList<NodeProfile>(fetchedNodes.size)

        for (i in fetchedNodes.indices) {
            var incoming = fetchedNodes[i].copy(subscriptionId = subscriptionId)
            val oldNode = matchedOld[i]
            if (oldNode != null) {
                matchedCount++
                val oldHasValidRegion = !oldNode.regionCode.isNullOrBlank() &&
                    !oldNode.regionCode.equals("UNKNOWN", ignoreCase = true)
                val sameEndpoint = oldNode.port == incoming.port &&
                    oldNode.server.trim().equals(incoming.server.trim(), ignoreCase = true)
                val incomingMissingRegion = incoming.regionCode.isNullOrBlank() ||
                    incoming.regionCode.equals("UNKNOWN", ignoreCase = true)

                incoming = incoming.copy(
                    id = oldNode.id,
                    isStarred = oldNode.isStarred,
                    createdAt = oldNode.createdAt,
                    lastLatencyMs = oldNode.lastLatencyMs,
                    lastSpeedMbps = oldNode.lastSpeedMbps,
                    lastTestedAt = oldNode.lastTestedAt,
                    lastVerifiedExitIp = oldNode.lastVerifiedExitIp,
                    lastIpPurityLabel = oldNode.lastIpPurityLabel,
                    regionCode = if (oldHasValidRegion && (sameEndpoint || incomingMissingRegion)) oldNode.regionCode else incoming.regionCode,
                    regionDisplay = if (oldHasValidRegion && (sameEndpoint || incomingMissingRegion)) oldNode.regionDisplay else incoming.regionDisplay
                )
                if (!areConnectionParametersEqual(oldNode, incoming)) {
                    updatedCount++
                }
            } else {
                addedCount++
            }
            mergedList.add(incoming)
        }

        val removedCount = oldSubNodes.size - matchedCount
        val hasSubstantiveChanges = addedCount > 0 || removedCount > 0 || updatedCount > 0

        val nextNodes = state.nodes.filter { it.subscriptionId != subscriptionId }.toMutableList()
        val insertAt = if (firstOldIndex >= 0) firstOldIndex.coerceAtMost(nextNodes.size) else nextNodes.size
        nextNodes.addAll(insertAt, mergedList)

        val activeStillExists = !state.activeNodeId.isNullOrBlank() &&
            nextNodes.any { it.id == state.activeNodeId }
        var nextActiveId = state.activeNodeId
        var activeNodeReplaced = false

        if (!activeStillExists) {
            if (nextNodes.isNotEmpty()) {
                nextActiveId = selectFallbackActiveNode(nextNodes, oldActiveNode?.regionCode).id
                activeNodeReplaced = oldActiveNode != null
            } else {
                nextActiveId = null
                activeNodeReplaced = oldActiveNode != null
            }
        }

        val nextState = state.copy(nodes = nextNodes, activeNodeId = nextActiveId)
        return SubscriptionMergeResult(
            updatedState = nextState,
            hasSubstantiveChanges = hasSubstantiveChanges,
            addedCount = addedCount,
            removedCount = removedCount,
            updatedCount = updatedCount,
            activeNodeReplaced = activeNodeReplaced,
            mergedSubscriptionNodes = mergedList
        )
    }

    private fun selectFallbackActiveNode(nodes: List<NodeProfile>, preferredRegionCode: String?): NodeProfile {
        if (!preferredRegionCode.isNullOrBlank() && !preferredRegionCode.equals("UNKNOWN", ignoreCase = true)) {
            val sameRegion = nodes
                .filter { it.regionCode.equals(preferredRegionCode, ignoreCase = true) }
                .sortedWith(
                    compareBy<NodeProfile> { if ((it.lastLatencyMs ?: 0) > 0) 0 else 1 }
                        .thenBy { it.lastLatencyMs ?: Int.MAX_VALUE }
                )
                .firstOrNull()
            if (sameRegion != null) return sameRegion
        }
        return nodes.first()
    }

    fun areConnectionParametersEqual(a: NodeProfile?, b: NodeProfile?): Boolean {
        if (a === b) return true
        if (a == null || b == null) return false
        return a.name == b.name &&
            a.protocol == b.protocol &&
            a.server.equals(b.server, ignoreCase = true) &&
            a.port == b.port &&
            a.uuid == b.uuid &&
            a.password == b.password &&
            a.username == b.username &&
            a.method == b.method &&
            a.flow == b.flow &&
            a.alterId == b.alterId &&
            a.packetEncoding == b.packetEncoding &&
            a.upMbps == b.upMbps &&
            a.downMbps == b.downMbps &&
            a.obfsType == b.obfsType &&
            a.obfsPassword == b.obfsPassword &&
            a.congestionControl == b.congestionControl &&
            a.udpRelayMode == b.udpRelayMode &&
            a.transport.network.equals(b.transport.network, ignoreCase = true) &&
            (a.transport.host ?: "").equals(b.transport.host ?: "", ignoreCase = true) &&
            a.transport.path == b.transport.path &&
            a.transport.serviceName == b.transport.serviceName &&
            (a.transport.headers.orEmpty()) == (b.transport.headers.orEmpty()) &&
            a.tls.enabled == b.tls.enabled &&
            (a.tls.serverName ?: "").equals(b.tls.serverName ?: "", ignoreCase = true) &&
            a.tls.insecure == b.tls.insecure &&
            (a.tls.alpn.orEmpty()) == (b.tls.alpn.orEmpty()) &&
            a.tls.fingerprint == b.tls.fingerprint &&
            a.tls.realityEnabled == b.tls.realityEnabled &&
            a.tls.realityPublicKey == b.tls.realityPublicKey &&
            a.tls.realityShortId == b.tls.realityShortId &&
            a.wireGuard == b.wireGuard &&
            (a.extraFields.orEmpty()) == (b.extraFields.orEmpty())
    }
}
