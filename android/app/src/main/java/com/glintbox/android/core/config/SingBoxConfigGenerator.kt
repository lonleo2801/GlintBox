package com.glintbox.android.core.config

import com.glintbox.android.core.parser.ShareLinkParser
import com.glintbox.android.core.parser.SingBoxJsonImporter
import com.glintbox.android.model.AppState
import com.glintbox.android.model.ClaudePresetConfig
import com.glintbox.android.model.ConfigProfileMode
import com.glintbox.android.model.CustomRule
import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.NodeProtocol
import com.glintbox.android.model.RawProfileConfig
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.RuleActionType
import com.glintbox.android.model.RuleMatchType
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonObject
import java.io.File
import java.net.URI

data class ConfigGenerationOptions(
    val ruleSetsDirectory: String = "",
    val cacheDbPath: String = "cache.db",
    val logLevel: String = "info",
    val includeInterfaceNameInTun: Boolean = false,
    val tunStack: String = "gvisor",
    val useLocalDnsBootstrap: Boolean = true
)

object SingBoxConfigGenerator {
    private val prettyJson = Json { prettyPrint = true }
    private val parseJson = Json {
        ignoreUnknownKeys = true
        isLenient = true
        allowTrailingComma = true
    }
    private val googleProxyOverrideDomains = listOf(
        "gstatic.com",
        "googleapis.com",
        "google.com",
        "googleusercontent.com",
        "ggpht.com",
        "gvt1.com",
        "gvt2.com",
        "recaptcha.net",
        "ampproject.org"
    )

    fun generate(state: AppState, options: ConfigGenerationOptions): String {
        if (state.profileMode == ConfigProfileMode.RAW_JSON && !state.activeRawProfileId.isNullOrBlank()) {
            val raw = state.rawProfiles.firstOrNull { it.id == state.activeRawProfileId }
            if (raw != null) {
                return generateRawOverlay(state, raw, options)
            }
        }
        return generateManaged(state, options)
    }

    fun generateManaged(state: AppState, options: ConfigGenerationOptions): String {
        val root = linkedMapOf<String, JsonElement>(
            "log" to jsonObj(
                "level" to JsonPrimitive(options.logLevel),
                "timestamp" to JsonPrimitive(true)
            ),
            "experimental" to buildExperimental(state, options),
            "dns" to buildDns(state, options),
            "inbounds" to buildInbounds(state, options)
        )

        val (outbounds, endpoints, activeProxyTags) = buildOutboundsAndEndpoints(state)
        if (endpoints.isNotEmpty()) {
            root["endpoints"] = JsonArray(endpoints)
        }
        root["outbounds"] = JsonArray(outbounds)
        root["route"] = buildRoute(state, options, activeProxyTags)

        return prettyJson.encodeToString(JsonObject.serializer(), JsonObject(root))
    }

    fun generateSingleNodeTestConfig(node: NodeProfile, mixedPort: Int, logLevel: String = "warn"): String {
        val tempState = AppState(
            activeNodeId = node.id,
            enableSystemProxy = false,
            enableTun = false,
            mixedPort = mixedPort,
            clashApiPort = 0,
            routingMode = RoutingMode.GLOBAL,
            nodes = listOf(node),
            claudePreset = ClaudePresetConfig(enabled = false)
        )

        val root = linkedMapOf<String, JsonElement>(
            "log" to jsonObj(
                "level" to JsonPrimitive(logLevel),
                "timestamp" to JsonPrimitive(false)
            ),
            "dns" to jsonObj(
                "servers" to JsonArray(
                    listOf(
                        buildTypedDnsServer("dns-cn", tempState.dnsOverride.domesticDns, tempState.dnsOverride.domesticDnsType, null, null),
                        buildTypedDnsServer("dns-remote", tempState.dnsOverride.remoteDns, "https", "proxy", "dns-cn")
                    )
                ),
                "final" to JsonPrimitive("dns-remote"),
                "strategy" to JsonPrimitive("prefer_ipv4")
            ),
            "inbounds" to JsonArray(
                listOf(
                    jsonObj(
                        "type" to JsonPrimitive("mixed"),
                        "tag" to JsonPrimitive("mixed-in"),
                        "listen" to JsonPrimitive("127.0.0.1"),
                        "listen_port" to JsonPrimitive(mixedPort)
                    )
                )
            )
        )

        val (outbounds, endpoints, _) = buildOutboundsAndEndpoints(tempState)
        if (endpoints.isNotEmpty()) {
            root["endpoints"] = JsonArray(endpoints)
        }
        root["outbounds"] = JsonArray(outbounds)
        root["route"] = jsonObj(
            "default_domain_resolver" to JsonPrimitive("dns-cn"),
            "rules" to JsonArray(
                listOf(
                    jsonObj("action" to JsonPrimitive("sniff")),
                    jsonObj("protocol" to JsonPrimitive("dns"), "action" to JsonPrimitive("hijack-dns"))
                )
            ),
            "final" to JsonPrimitive("proxy")
        )

        return prettyJson.encodeToString(JsonObject.serializer(), JsonObject(root))
    }

    private fun generateRawOverlay(state: AppState, raw: RawProfileConfig, options: ConfigGenerationOptions): String {
        val cleaned = SingBoxJsonImporter.stripJsonComments(raw.rawJson)
        val parsed = parseJson.parseToJsonElement(cleaned) as? JsonObject
            ?: throw IllegalStateException("原始配置 JSON 根节点不是对象")
        val root = parsed.toMutableMap()

        if (raw.injectClashApi) {
            val exp = (root["experimental"] as? JsonObject)?.toMutableMap() ?: linkedMapOf()
            exp["clash_api"] = jsonObj(
                "external_controller" to JsonPrimitive("127.0.0.1:${state.clashApiPort}"),
                "secret" to JsonPrimitive(state.clashApiSecret),
                "default_mode" to JsonPrimitive(state.routingMode.clashName)
            )
            root["experimental"] = JsonObject(exp)
        }

        val existingOutbounds = root["outbounds"] as? JsonArray ?: JsonArray(emptyList())
        val firstOutboundTag = existingOutbounds
            .mapNotNull { (it as? JsonObject)?.get("tag")?.let { t -> (t as? JsonPrimitive)?.content } }
            .firstOrNull { it.isNotEmpty() && it !in setOf("direct", "block", "dns") }

        if (raw.overlayInbounds) {
            root["inbounds"] = buildInbounds(state, options)
        }

        if (raw.overlayDns) {
            root["dns"] = buildDns(
                state,
                options,
                overrideRemoteDetour = firstOutboundTag,
                overrideClaudeDetour = firstOutboundTag
            )

            val route = (root["route"] as? JsonObject)?.toMutableMap() ?: linkedMapOf()
            if (!route.containsKey("default_domain_resolver")) {
                route["default_domain_resolver"] = JsonPrimitive("dns-bootstrap")
            }

            val rsArr = (route["rule_set"] as? JsonArray)?.toMutableList() ?: mutableListOf()
            fun addLocalRuleSetIfMissing(tag: String, fileName: String) {
                if (!fileExistsIn(options.ruleSetsDirectory, fileName)) return
                if (rsArr.any { ((it as? JsonObject)?.get("tag") as? JsonPrimitive)?.content == tag }) return
                rsArr.add(
                    jsonObj(
                        "type" to JsonPrimitive("local"),
                        "tag" to JsonPrimitive(tag),
                        "format" to JsonPrimitive("binary"),
                        "path" to JsonPrimitive(File(options.ruleSetsDirectory, fileName).path)
                    )
                )
            }
            addLocalRuleSetIfMissing("geosite-private", "geosite-private.srs")
            addLocalRuleSetIfMissing("geosite-cn", "geosite-cn.srs")
            if (rsArr.isNotEmpty()) route["rule_set"] = JsonArray(rsArr)

            val rules = (route["rules"] as? JsonArray)?.toMutableList() ?: mutableListOf()
            val hasHijackDns = rules.any { ((it as? JsonObject)?.get("action") as? JsonPrimitive)?.content == "hijack-dns" }
            if (!hasHijackDns) {
                val firstAction = ((rules.firstOrNull() as? JsonObject)?.get("action") as? JsonPrimitive)?.content
                val insertIdx = if (firstAction == "sniff") 1 else 0
                rules.add(insertIdx, jsonObj("protocol" to JsonPrimitive("dns"), "action" to JsonPrimitive("hijack-dns")))
                route["rules"] = JsonArray(rules)
            }
            root["route"] = JsonObject(route)
        }

        if (raw.overlayClaudePreset && state.claudePreset.enabled) {
            val route = (root["route"] as? JsonObject)?.toMutableMap() ?: linkedMapOf()
            val rules = (route["rules"] as? JsonArray)?.toMutableList() ?: mutableListOf()
            val targetTag = firstOutboundTag ?: "proxy"
            val hasAnthropic = fileExistsIn(options.ruleSetsDirectory, "geosite-anthropic.srs")
            val claudeRules = buildClaudeRouteRules(state, targetTag, hasAnthropic)

            var insertIdx = 0
            for (i in rules.indices) {
                val action = ((rules[i] as? JsonObject)?.get("action") as? JsonPrimitive)?.content
                if (action == "sniff" || action == "hijack-dns") {
                    insertIdx = i + 1
                }
            }
            rules.addAll(insertIdx, claudeRules)
            route["rules"] = JsonArray(rules)

            if (hasAnthropic) {
                val rsArr = (route["rule_set"] as? JsonArray)?.toMutableList() ?: mutableListOf()
                if (rsArr.none { ((it as? JsonObject)?.get("tag") as? JsonPrimitive)?.content == "geosite-anthropic" }) {
                    rsArr.add(
                        jsonObj(
                            "type" to JsonPrimitive("local"),
                            "tag" to JsonPrimitive("geosite-anthropic"),
                            "format" to JsonPrimitive("binary"),
                            "path" to JsonPrimitive(File(options.ruleSetsDirectory, "geosite-anthropic.srs").path)
                        )
                    )
                }
                route["rule_set"] = JsonArray(rsArr)
            }
            root["route"] = JsonObject(route)
        }

        return prettyJson.encodeToString(JsonObject.serializer(), JsonObject(root))
    }

    private fun buildExperimental(state: AppState, options: ConfigGenerationOptions): JsonObject {
        val cacheMap = linkedMapOf<String, JsonElement>(
            "enabled" to JsonPrimitive(true),
            "path" to JsonPrimitive(options.cacheDbPath),
            "store_dns" to JsonPrimitive(true)
        )
        if (state.enableTun && state.dnsOverride.enabled && state.dnsOverride.enableFakeIpInTun) {
            cacheMap["store_fakeip"] = JsonPrimitive(true)
        }

        return jsonObj(
            "cache_file" to JsonObject(cacheMap),
            "clash_api" to jsonObj(
                "external_controller" to JsonPrimitive("127.0.0.1:${state.clashApiPort}"),
                "secret" to JsonPrimitive(state.clashApiSecret),
                "default_mode" to JsonPrimitive(state.routingMode.clashName)
            )
        )
    }

    private fun buildDns(
        state: AppState,
        options: ConfigGenerationOptions,
        overrideRemoteDetour: String? = null,
        overrideClaudeDetour: String? = null
    ): JsonObject {
        val dnsCfg = state.dnsOverride
        val servers = mutableListOf<JsonElement>()
        val rules = mutableListOf<JsonElement>()
        val remoteDetour = overrideRemoteDetour ?: if (state.nodes.isNotEmpty()) "proxy" else null
        val claudeDetour = overrideClaudeDetour ?: if (state.nodes.isNotEmpty()) "claude" else null
        val proxyAvailable = !remoteDetour.isNullOrEmpty()

        val bootstrapTag = "dns-bootstrap"
        val rawBootstrap = dnsCfg.bootstrapDns.trim()
        val useAndroidLocalBootstrap = rawBootstrap.equals("local", ignoreCase = true) ||
            (options.useLocalDnsBootstrap && (rawBootstrap.isEmpty() || rawBootstrap == "223.5.5.5"))

        if (useAndroidLocalBootstrap) {
            servers.add(
                jsonObj(
                    "tag" to JsonPrimitive(bootstrapTag),
                    "type" to JsonPrimitive("local")
                )
            )
        } else {
            val normalizedBootstrap = normalizeBootstrapDns(rawBootstrap)
            if (normalizedBootstrap.startsWith("https://", ignoreCase = true) ||
                normalizedBootstrap.startsWith("tls://", ignoreCase = true)
            ) {
                servers.add(
                    buildTypedDnsServer(
                        bootstrapTag,
                        normalizedBootstrap,
                        inferDnsType(normalizedBootstrap),
                        detour = null,
                        domainResolver = null
                    )
                )
            } else {
                servers.add(
                    jsonObj(
                        "tag" to JsonPrimitive(bootstrapTag),
                        "type" to JsonPrimitive("udp"),
                        "server" to JsonPrimitive(normalizedBootstrap),
                        "server_port" to JsonPrimitive(53)
                    )
                )
            }
        }

        val hasLocalDnsServer = !state.enableTun || options.useLocalDnsBootstrap
        if (hasLocalDnsServer) {
            servers.add(jsonObj("type" to JsonPrimitive("local"), "tag" to JsonPrimitive("dns-local")))
        }

        val domesticTag = "dns-cn"
        servers.add(buildTypedDnsServer(domesticTag, dnsCfg.domesticDns, dnsCfg.domesticDnsType, null, bootstrapTag))

        var remoteTag = "dns-remote"
        if (dnsCfg.enabled) {
            servers.add(
                buildTypedDnsServer(
                    remoteTag,
                    dnsCfg.remoteDns,
                    inferDnsType(dnsCfg.remoteDns),
                    detour = remoteDetour,
                    domainResolver = bootstrapTag
                )
            )
        } else {
            remoteTag = domesticTag
        }

        var claudeDnsTag = remoteTag
        if (state.claudePreset.enabled && state.claudePreset.forceRemoteDns && dnsCfg.enabled && !claudeDetour.isNullOrEmpty()) {
            claudeDnsTag = "dns-claude"
            servers.add(
                buildTypedDnsServer(
                    claudeDnsTag,
                    dnsCfg.remoteDns,
                    inferDnsType(dnsCfg.remoteDns),
                    detour = claudeDetour,
                    domainResolver = bootstrapTag
                )
            )
        }

        if (dnsCfg.enabled && dnsCfg.staticHosts.isNotEmpty()) {
            val predefined = linkedMapOf<String, JsonElement>()
            for ((k, v) in dnsCfg.staticHosts) {
                if (k.isNotBlank() && v.isNotBlank()) {
                    predefined[k.trim()] = JsonPrimitive(v.trim())
                }
            }
            if (predefined.isNotEmpty()) {
                servers.add(
                    jsonObj(
                        "type" to JsonPrimitive("hosts"),
                        "tag" to JsonPrimitive("dns-hosts"),
                        "predefined" to JsonObject(predefined)
                    )
                )
                rules.add(
                    jsonObj(
                        "domain" to JsonArray(predefined.keys.map { JsonPrimitive(it) }),
                        "server" to JsonPrimitive("dns-hosts")
                    )
                )
            }
        }

        val useFakeIp = state.enableTun && dnsCfg.enabled && dnsCfg.enableFakeIpInTun && state.routingMode != RoutingMode.DIRECT
        if (useFakeIp) {
            servers.add(
                jsonObj(
                    "type" to JsonPrimitive("fakeip"),
                    "tag" to JsonPrimitive("dns-fakeip"),
                    "inet4_range" to JsonPrimitive(dnsCfg.fakeIpInet4Range.ifBlank { "198.18.0.0/15" }.trim()),
                    "inet6_range" to JsonPrimitive(dnsCfg.fakeIpInet6Range.ifBlank { "fc00::/18" }.trim())
                )
            )
        }

        val hasPrivateRs = fileExistsIn(options.ruleSetsDirectory, "geosite-private.srs")
        val hasCnRs = fileExistsIn(options.ruleSetsDirectory, "geosite-cn.srs")
        val hasAnthropicRs = fileExistsIn(options.ruleSetsDirectory, "geosite-anthropic.srs")
        val domesticSubnet = dnsCfg.clientSubnet?.trim()?.takeIf { it.isNotEmpty() }
        val isIpv4Only = dnsCfg.ipv6Strategy.equals("ipv4_only", ignoreCase = true)
        val tunHasIpv6 = dnsCfg.ipv6Strategy in setOf("prefer_ipv6", "ipv6_only", "as_is")

        if (hasPrivateRs) {
            rules.add(
                jsonObj(
                    "rule_set" to JsonArray(listOf(JsonPrimitive("geosite-private"))),
                    "server" to JsonPrimitive(if (hasLocalDnsServer) "dns-local" else domesticTag)
                )
            )
        }

        val includeClaudeDns = state.claudePreset.enabled &&
            state.claudePreset.forceRemoteDns &&
            state.routingMode != RoutingMode.DIRECT &&
            proxyAvailable
        val effectiveClaudeDomains = if (includeClaudeDns) getEffectiveClaudeDomains(state) else emptyList()
        val exactClaudeDomains = if (includeClaudeDns) getExactClaudeRuleDomains(state) else emptyList()
        val forceDomestic = if (dnsCfg.enabled) normalizeDomainList(dnsCfg.forceDomesticDnsDomains) else emptyList()
        val forceRemote = if (dnsCfg.enabled) normalizeDomainList(dnsCfg.forceRemoteDnsDomains) else emptyList()

        if (useFakeIp) {
            val suppressFakeIpIpv6 = isIpv4Only || !tunHasIpv6
            val globalFakeIpTypes = if (suppressFakeIpIpv6) listOf("A") else listOf("A", "AAAA")
            val globalSuppressTypes = if (suppressFakeIpIpv6) listOf("AAAA", "HTTPS", "SVCB") else listOf("HTTPS", "SVCB")
            appendDomesticSuffixRule(rules, forceDomestic, domesticTag, domesticSubnet)
            appendDomesticSuffixRule(rules, normalizeDomainList(dnsCfg.fakeIpExcludeDomains), domesticTag, domesticSubnet)

            if (includeClaudeDns) {
                val claudeIpv4Only = state.claudePreset.forceIpv4 || suppressFakeIpIpv6
                val claudeFakeIpTypes = if (claudeIpv4Only) listOf("A") else listOf("A", "AAAA")
                val claudeSuppressTypes = if (claudeIpv4Only) listOf("AAAA", "HTTPS", "SVCB") else listOf("HTTPS", "SVCB")

                appendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains) { m ->
                    m["query_type"] = toJsonStringArray(claudeSuppressTypes)
                    m["action"] = JsonPrimitive("predefined")
                    m["rcode"] = JsonPrimitive("NOERROR")
                }
                appendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains) { m ->
                    m["query_type"] = toJsonStringArray(claudeFakeIpTypes)
                    m["server"] = JsonPrimitive("dns-fakeip")
                }
                appendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains) { m ->
                    m["server"] = JsonPrimitive(claudeDnsTag)
                }
            }

            if (forceRemote.isNotEmpty()) {
                rules.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(forceRemote),
                        "query_type" to toJsonStringArray(globalSuppressTypes),
                        "action" to JsonPrimitive("predefined"),
                        "rcode" to JsonPrimitive("NOERROR")
                    )
                )
                rules.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(forceRemote),
                        "query_type" to toJsonStringArray(globalFakeIpTypes),
                        "server" to JsonPrimitive("dns-fakeip")
                    )
                )
                rules.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(forceRemote),
                        "server" to JsonPrimitive(remoteTag)
                    )
                )
            }

            if (state.routingMode == RoutingMode.RULE && proxyAvailable) {
                rules.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(googleProxyOverrideDomains),
                        "query_type" to toJsonStringArray(globalSuppressTypes),
                        "action" to JsonPrimitive("predefined"),
                        "rcode" to JsonPrimitive("NOERROR")
                    )
                )
                rules.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(googleProxyOverrideDomains),
                        "query_type" to toJsonStringArray(globalFakeIpTypes),
                        "server" to JsonPrimitive("dns-fakeip")
                    )
                )
                rules.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(googleProxyOverrideDomains),
                        "server" to JsonPrimitive(remoteTag)
                    )
                )
            }

            if (state.routingMode == RoutingMode.RULE && hasCnRs) {
                val cnMap = linkedMapOf<String, JsonElement>(
                    "rule_set" to JsonArray(listOf(JsonPrimitive("geosite-cn"))),
                    "server" to JsonPrimitive(domesticTag)
                )
                if (domesticSubnet != null) cnMap["client_subnet"] = JsonPrimitive(domesticSubnet)
                rules.add(JsonObject(cnMap))
            }

            rules.add(
                jsonObj(
                    "query_type" to toJsonStringArray(globalSuppressTypes),
                    "action" to JsonPrimitive("predefined"),
                    "rcode" to JsonPrimitive("NOERROR")
                )
            )
            rules.add(
                jsonObj(
                    "query_type" to toJsonStringArray(globalFakeIpTypes),
                    "server" to JsonPrimitive("dns-fakeip")
                )
            )
        } else {
            if (includeClaudeDns) {
                if (state.claudePreset.forceIpv4) {
                    appendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains) { m ->
                        m["query_type"] = JsonArray(listOf(JsonPrimitive("AAAA")))
                        m["action"] = JsonPrimitive("predefined")
                        m["rcode"] = JsonPrimitive("NOERROR")
                    }
                }
                appendClaudeDnsMatcherRules(rules, hasAnthropicRs, exactClaudeDomains, effectiveClaudeDomains) { m ->
                    m["server"] = JsonPrimitive(claudeDnsTag)
                }
            }

            appendDomesticSuffixRule(rules, forceDomestic, domesticTag, domesticSubnet)

            if (forceRemote.isNotEmpty()) {
                rules.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(forceRemote),
                        "server" to JsonPrimitive(remoteTag)
                    )
                )
            }

            if (state.routingMode == RoutingMode.RULE && proxyAvailable) {
                rules.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(googleProxyOverrideDomains),
                        "server" to JsonPrimitive(remoteTag)
                    )
                )
            }

            if (state.routingMode == RoutingMode.RULE && hasCnRs) {
                val cnMap = linkedMapOf<String, JsonElement>(
                    "rule_set" to JsonArray(listOf(JsonPrimitive("geosite-cn"))),
                    "server" to JsonPrimitive(domesticTag)
                )
                if (domesticSubnet != null) cnMap["client_subnet"] = JsonPrimitive(domesticSubnet)
                rules.add(JsonObject(cnMap))
            }
        }

        val finalServer = if (state.routingMode == RoutingMode.DIRECT ||
            dnsCfg.finalDnsTarget.equals("domestic", ignoreCase = true)
        ) domesticTag else remoteTag

        val dnsMap = linkedMapOf<String, JsonElement>(
            "servers" to JsonArray(servers),
            "rules" to JsonArray(rules),
            "final" to JsonPrimitive(finalServer),
            "timeout" to JsonPrimitive("${dnsCfg.queryTimeoutSeconds.coerceIn(2, 30)}s")
        )

        if (dnsCfg.ipv6Strategy.isNotBlank() && dnsCfg.ipv6Strategy != "as_is") {
            dnsMap["strategy"] = JsonPrimitive(dnsCfg.ipv6Strategy)
        }
        if (dnsCfg.reverseMapping) {
            dnsMap["reverse_mapping"] = JsonPrimitive(true)
        }
        if (dnsCfg.disableCache) {
            dnsMap["disable_cache"] = JsonPrimitive(true)
        } else if (dnsCfg.disableExpire) {
            dnsMap["disable_expire"] = JsonPrimitive(true)
        } else if (dnsCfg.enableOptimisticCache) {
            dnsMap["optimistic"] = jsonObj(
                "enabled" to JsonPrimitive(true),
                "timeout" to JsonPrimitive("3d")
            )
        }

        return JsonObject(dnsMap)
    }

    private fun buildInbounds(state: AppState, options: ConfigGenerationOptions): JsonArray {
        val arr = mutableListOf<JsonElement>()
        val listenAddr = if (state.allowLan) "0.0.0.0" else "127.0.0.1"

        arr.add(
            jsonObj(
                "type" to JsonPrimitive("mixed"),
                "tag" to JsonPrimitive("mixed-in"),
                "listen" to JsonPrimitive(listenAddr),
                "listen_port" to JsonPrimitive(state.mixedPort)
            )
        )

        if (state.enableTun) {
            val tunAddrs = mutableListOf<JsonElement>(JsonPrimitive("172.19.0.1/30"))
            if (state.dnsOverride.ipv6Strategy in setOf("prefer_ipv6", "ipv6_only", "as_is")) {
                tunAddrs.add(JsonPrimitive("fdfe:dcba:9876::1/126"))
            }

            val tunMap = linkedMapOf<String, JsonElement>(
                "type" to JsonPrimitive("tun"),
                "tag" to JsonPrimitive("tun-in")
            )
            if (options.includeInterfaceNameInTun) {
                tunMap["interface_name"] = JsonPrimitive("GlintBoxTun")
            }
            tunMap["address"] = JsonArray(tunAddrs)
            tunMap["mtu"] = JsonPrimitive(1500)
            tunMap["auto_route"] = JsonPrimitive(true)
            tunMap["strict_route"] = JsonPrimitive(state.dnsOverride.tunStrictRoute)
            tunMap["stack"] = JsonPrimitive(options.tunStack.ifBlank { "gvisor" })
            arr.add(JsonObject(tunMap))
        }

        return JsonArray(arr)
    }

    private data class OutboundBundle(
        val outbounds: List<JsonElement>,
        val endpoints: List<JsonElement>,
        val activeProxyTags: List<String>
    )

    private fun buildOutboundsAndEndpoints(state: AppState): OutboundBundle {
        val outbounds = mutableListOf<JsonElement>()
        val endpoints = mutableListOf<JsonElement>()
        val proxyTags = mutableListOf<String>()

        for (node in state.nodes) {
            if (node.protocol == NodeProtocol.WIREGUARD) {
                endpoints.add(buildWireGuardEndpoint(node, node.tag, null))
                proxyTags.add(node.tag)
            } else {
                outbounds.add(buildProxyOutbound(node, node.tag, null))
                proxyTags.add(node.tag)
            }
        }

        val directOutbound = jsonObj("type" to JsonPrimitive("direct"), "tag" to JsonPrimitive("direct"))
        val selectorMembers = if (proxyTags.isEmpty()) listOf(JsonPrimitive("direct")) else proxyTags.map { JsonPrimitive(it) }
        val activeNode = state.nodes.firstOrNull { it.id == state.activeNodeId } ?: state.nodes.firstOrNull()
        val defaultProxyTag = activeNode?.tag ?: "direct"

        outbounds.add(
            0,
            jsonObj(
                "type" to JsonPrimitive("selector"),
                "tag" to JsonPrimitive("proxy"),
                "outbounds" to JsonArray(selectorMembers),
                "default" to JsonPrimitive(defaultProxyTag),
                "interrupt_exist_connections" to JsonPrimitive(true)
            )
        )

        if (state.claudePreset.enabled) {
            val claudeLanding = state.nodes.firstOrNull { it.id == state.claudePreset.dedicatedNodeId }
            val claudeTransit = state.nodes.firstOrNull { it.id == state.claudePreset.chainTransitNodeId }

            val claudeMembers = mutableListOf<JsonElement>()
            val claudeDefault: String
            if (claudeLanding != null && claudeTransit != null && claudeLanding.id != claudeTransit.id) {
                val chainTag = "claude-chain"
                if (claudeLanding.protocol == NodeProtocol.WIREGUARD) {
                    endpoints.add(buildWireGuardEndpoint(claudeLanding, chainTag, claudeTransit.tag))
                } else {
                    outbounds.add(buildProxyOutbound(claudeLanding, chainTag, claudeTransit.tag))
                }
                claudeMembers.add(JsonPrimitive(chainTag))
                claudeDefault = chainTag
            } else if (claudeLanding != null) {
                claudeMembers.add(JsonPrimitive(claudeLanding.tag))
                claudeDefault = claudeLanding.tag
            } else {
                proxyTags.forEach { claudeMembers.add(JsonPrimitive(it)) }
                if (claudeMembers.isEmpty()) claudeMembers.add(JsonPrimitive("direct"))
                claudeDefault = defaultProxyTag
            }

            outbounds.add(
                1,
                jsonObj(
                    "type" to JsonPrimitive("selector"),
                    "tag" to JsonPrimitive("claude"),
                    "outbounds" to JsonArray(claudeMembers),
                    "default" to JsonPrimitive(claudeDefault),
                    "interrupt_exist_connections" to JsonPrimitive(true)
                )
            )
        }

        outbounds.add(directOutbound)
        return OutboundBundle(outbounds, endpoints, proxyTags)
    }

    private fun buildRoute(state: AppState, options: ConfigGenerationOptions, activeProxyTags: List<String>): JsonObject {
        val rules = mutableListOf<JsonElement>()
        val ruleSets = mutableListOf<JsonElement>()
        val rsDir = options.ruleSetsDirectory
        val usedRuleSets = hashSetOf<String>()

        fun ensureRuleSet(tag: String, fileName: String) {
            if (!usedRuleSets.add(tag.lowercase())) return
            if (!fileExistsIn(rsDir, fileName)) {
                usedRuleSets.remove(tag.lowercase())
                return
            }
            ruleSets.add(
                jsonObj(
                    "type" to JsonPrimitive("local"),
                    "tag" to JsonPrimitive(tag),
                    "format" to JsonPrimitive("binary"),
                    "path" to JsonPrimitive(File(rsDir, fileName).path)
                )
            )
        }

        if (state.dnsOverride.enableSniff) {
            rules.add(
                jsonObj(
                    "action" to JsonPrimitive("sniff"),
                    "timeout" to JsonPrimitive("${state.dnsOverride.sniffTimeoutMs.coerceIn(100, 3000)}ms")
                )
            )
        }

        if (fileExistsIn(rsDir, "geosite-private.srs")) {
            ensureRuleSet("geosite-private", "geosite-private.srs")
        }
        if (state.claudePreset.enabled && state.routingMode != RoutingMode.DIRECT && fileExistsIn(rsDir, "geosite-anthropic.srs")) {
            ensureRuleSet("geosite-anthropic", "geosite-anthropic.srs")
        }
        if (state.routingMode == RoutingMode.RULE && fileExistsIn(rsDir, "geosite-cn.srs")) {
            ensureRuleSet("geosite-cn", "geosite-cn.srs")
        }

        rules.add(jsonObj("protocol" to JsonPrimitive("dns"), "action" to JsonPrimitive("hijack-dns")))
        rules.add(jsonObj("port" to JsonPrimitive(53), "action" to JsonPrimitive("hijack-dns")))
        rules.add(jsonObj("ip_is_private" to JsonPrimitive(true), "outbound" to JsonPrimitive("direct")))
        rules.add(jsonObj("clash_mode" to JsonPrimitive("direct"), "outbound" to JsonPrimitive("direct")))

        val hasAnthropic = state.claudePreset.enabled &&
            state.routingMode != RoutingMode.DIRECT &&
            fileExistsIn(rsDir, "geosite-anthropic.srs")
        if (hasAnthropic) ensureRuleSet("geosite-anthropic", "geosite-anthropic.srs")

        if (state.claudePreset.enabled && state.routingMode != RoutingMode.DIRECT) {
            rules.addAll(buildClaudeRejectRules(state, hasAnthropic))
        }

        if (state.dnsOverride.blockProxyQuic && state.routingMode != RoutingMode.DIRECT && activeProxyTags.isNotEmpty()) {
            rules.add(
                jsonObj(
                    "protocol" to JsonPrimitive("quic"),
                    "action" to JsonPrimitive("reject"),
                    "method" to JsonPrimitive("default")
                )
            )
        }

        for (cr in state.customRules.filter { it.enabled }.sortedBy { it.order }) {
            buildCustomRuleObject(cr, state, rsDir, ::ensureRuleSet)?.let { rules.add(it) }
        }

        if (state.claudePreset.enabled && state.routingMode != RoutingMode.DIRECT) {
            val claudeTarget = when {
                activeProxyTags.isNotEmpty() -> "claude"
                state.claudePreset.linkKillSwitch -> "__reject__"
                else -> "direct"
            }
            rules.addAll(buildClaudeOutboundRules(state, claudeTarget, hasAnthropic))
        }

        if (state.dnsOverride.blockProxyQuic && state.routingMode != RoutingMode.DIRECT && activeProxyTags.isNotEmpty()) {
            rules.add(
                jsonObj(
                    "clash_mode" to JsonPrimitive("global"),
                    "network" to JsonPrimitive("udp"),
                    "port" to JsonPrimitive(443),
                    "action" to JsonPrimitive("reject"),
                    "method" to JsonPrimitive("default")
                )
            )
        }

        rules.add(jsonObj("clash_mode" to JsonPrimitive("global"), "outbound" to JsonPrimitive("proxy")))

        if (state.routingMode == RoutingMode.RULE) {
            if (fileExistsIn(rsDir, "geosite-private.srs")) {
                ensureRuleSet("geosite-private", "geosite-private.srs")
                rules.add(jsonObj("rule_set" to JsonArray(listOf(JsonPrimitive("geosite-private"))), "outbound" to JsonPrimitive("direct")))
            }
            if (activeProxyTags.isNotEmpty()) {
                if (state.dnsOverride.blockProxyQuic) {
                    rules.add(
                        jsonObj(
                            "domain_suffix" to toJsonStringArray(googleProxyOverrideDomains),
                            "network" to JsonPrimitive("udp"),
                            "port" to JsonPrimitive(443),
                            "action" to JsonPrimitive("reject"),
                            "method" to JsonPrimitive("default")
                        )
                    )
                }
                rules.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(googleProxyOverrideDomains),
                        "outbound" to JsonPrimitive("proxy")
                    )
                )
            }
            if (fileExistsIn(rsDir, "geosite-cn.srs")) {
                ensureRuleSet("geosite-cn", "geosite-cn.srs")
                rules.add(jsonObj("rule_set" to JsonArray(listOf(JsonPrimitive("geosite-cn"))), "outbound" to JsonPrimitive("direct")))
            }
            if (fileExistsIn(rsDir, "geoip-cn.srs")) {
                ensureRuleSet("geoip-cn", "geoip-cn.srs")
                rules.add(jsonObj("rule_set" to JsonArray(listOf(JsonPrimitive("geoip-cn"))), "outbound" to JsonPrimitive("direct")))
            }
            if (state.dnsOverride.blockProxyQuic && activeProxyTags.isNotEmpty()) {
                rules.add(
                    jsonObj(
                        "network" to JsonPrimitive("udp"),
                        "port" to JsonPrimitive(443),
                        "action" to JsonPrimitive("reject"),
                        "method" to JsonPrimitive("default")
                    )
                )
            }
            if (fileExistsIn(rsDir, "geosite-geolocation-!cn.srs")) {
                ensureRuleSet("geosite-geolocation-!cn", "geosite-geolocation-!cn.srs")
                rules.add(jsonObj("rule_set" to JsonArray(listOf(JsonPrimitive("geosite-geolocation-!cn"))), "outbound" to JsonPrimitive("proxy")))
            }
        }

        val routeMap = linkedMapOf<String, JsonElement>(
            "default_domain_resolver" to JsonPrimitive("dns-bootstrap"),
            "auto_detect_interface" to JsonPrimitive(true),
            "rules" to JsonArray(rules),
            "final" to JsonPrimitive(if (state.routingMode == RoutingMode.DIRECT) "direct" else "proxy")
        )
        if (ruleSets.isNotEmpty()) {
            routeMap["rule_set"] = JsonArray(ruleSets)
        }
        return JsonObject(routeMap)
    }

    private fun buildClaudeRouteRules(state: AppState, targetOutbound: String, hasAnthropicRs: Boolean): List<JsonObject> =
        buildClaudeRejectRules(state, hasAnthropicRs) + buildClaudeOutboundRules(state, targetOutbound, hasAnthropicRs)

    private fun buildClaudeRejectRules(state: AppState, hasAnthropicRs: Boolean): List<JsonObject> {
        val list = mutableListOf<JsonObject>()
        val domains = getEffectiveClaudeDomains(state)
        val officialCidrs = ClaudePresetConfig.OfficialAnthropicIpCidrs

        if (state.claudePreset.blockQuic) {
            if (hasAnthropicRs) {
                list.add(
                    jsonObj(
                        "rule_set" to JsonArray(listOf(JsonPrimitive("geosite-anthropic"))),
                        "protocol" to JsonPrimitive("quic"),
                        "action" to JsonPrimitive("reject"),
                        "method" to JsonPrimitive("default")
                    )
                )
            }
            if (domains.isNotEmpty()) {
                list.add(
                    jsonObj(
                        "domain_suffix" to toJsonStringArray(domains),
                        "network" to JsonPrimitive("udp"),
                        "port" to JsonPrimitive(443),
                        "action" to JsonPrimitive("reject"),
                        "method" to JsonPrimitive("default")
                    )
                )
            }
            if (officialCidrs.isNotEmpty()) {
                list.add(
                    jsonObj(
                        "ip_cidr" to toJsonStringArray(officialCidrs),
                        "network" to JsonPrimitive("udp"),
                        "port" to JsonPrimitive(443),
                        "action" to JsonPrimitive("reject"),
                        "method" to JsonPrimitive("default")
                    )
                )
            }
        }

        if (state.claudePreset.blockWebRtcStun) {
            val procs = state.claudePreset.customProcessNames.map { it.trim() }.filter { it.isNotEmpty() }.distinct()
            if (procs.isNotEmpty()) {
                list.add(
                    jsonObj(
                        "process_name" to toJsonStringArray(procs),
                        "network" to JsonPrimitive("udp"),
                        "port" to JsonArray(listOf(JsonPrimitive(3478), JsonPrimitive(19302))),
                        "action" to JsonPrimitive("reject"),
                        "method" to JsonPrimitive("default")
                    )
                )
            }
        }
        return list
    }

    private fun buildClaudeOutboundRules(state: AppState, targetOutbound: String, hasAnthropicRs: Boolean): List<JsonObject> {
        val list = mutableListOf<JsonObject>()
        val domains = getEffectiveClaudeDomains(state)
        val officialCidrs = ClaudePresetConfig.OfficialAnthropicIpCidrs

        if (hasAnthropicRs) {
            list.add(withRouteAction(linkedMapOf("rule_set" to JsonArray(listOf(JsonPrimitive("geosite-anthropic")))), targetOutbound))
        }
        if (domains.isNotEmpty()) {
            list.add(withRouteAction(linkedMapOf("domain_suffix" to toJsonStringArray(domains)), targetOutbound))
        }
        if (officialCidrs.isNotEmpty()) {
            list.add(withRouteAction(linkedMapOf("ip_cidr" to toJsonStringArray(officialCidrs)), targetOutbound))
        }

        val procs = state.claudePreset.customProcessNames.map { it.trim() }.filter { it.isNotEmpty() }.distinct()
        if (procs.isNotEmpty()) {
            list.add(withRouteAction(linkedMapOf("process_name" to toJsonStringArray(procs)), targetOutbound))
        }
        return list
    }

    private fun withRouteAction(map: LinkedHashMap<String, JsonElement>, targetOutbound: String): JsonObject {
        if (targetOutbound == "__reject__") {
            map["action"] = JsonPrimitive("reject")
        } else {
            map["outbound"] = JsonPrimitive(targetOutbound)
        }
        return JsonObject(map)
    }

    private fun buildCustomRuleObject(
        cr: CustomRule,
        state: AppState,
        rsDir: String,
        ensureRuleSet: (String, String) -> Unit
    ): JsonObject? {
        val items = cr.pattern.split(',', ';', '\n').map { it.trim() }.filter { it.isNotEmpty() }
        if (items.isEmpty()) return null

        val map = linkedMapOf<String, JsonElement>()
        when (cr.matchType) {
            RuleMatchType.DOMAIN -> map["domain"] = toJsonStringArray(items)
            RuleMatchType.DOMAIN_SUFFIX -> map["domain_suffix"] = toJsonStringArray(items)
            RuleMatchType.DOMAIN_KEYWORD -> map["domain_keyword"] = toJsonStringArray(items)
            RuleMatchType.DOMAIN_REGEX -> map["domain_regex"] = toJsonStringArray(items)
            RuleMatchType.IP_CIDR -> map["ip_cidr"] = toJsonStringArray(items)
            RuleMatchType.PROCESS_NAME -> {
                val looksLikeAndroidPkgs = items.all { it.contains('.') && !it.endsWith(".exe", ignoreCase = true) && !it.contains('/') && !it.contains('\\') }
                if (looksLikeAndroidPkgs) {
                    map["package_name"] = toJsonStringArray(items)
                } else {
                    map["process_name"] = toJsonStringArray(items)
                }
            }
            RuleMatchType.PROCESS_PATH -> map["process_path"] = toJsonStringArray(items)
            RuleMatchType.GEO_IP -> {
                val rsTags = mutableListOf<JsonElement>()
                for (code in items) {
                    val tag = "geoip-${code.lowercase()}"
                    val file = "$tag.srs"
                    if (fileExistsIn(rsDir, file)) {
                        ensureRuleSet(tag, file)
                        rsTags.add(JsonPrimitive(tag))
                    }
                }
                if (rsTags.isEmpty()) return null
                map["rule_set"] = JsonArray(rsTags)
            }
            RuleMatchType.RULE_SET -> {
                val rsTags = mutableListOf<JsonElement>()
                for (tag in items) {
                    val def = state.ruleSets.firstOrNull { it.tag.equals(tag, ignoreCase = true) }
                    val file = def?.localFileName ?: "$tag.srs"
                    if (fileExistsIn(rsDir, file)) {
                        ensureRuleSet(tag, file)
                        rsTags.add(JsonPrimitive(tag))
                    }
                }
                if (rsTags.isEmpty()) return null
                map["rule_set"] = JsonArray(rsTags)
            }
        }

        when (cr.action) {
            RuleActionType.REJECT -> map["action"] = JsonPrimitive("reject")
            RuleActionType.DIRECT -> map["outbound"] = JsonPrimitive("direct")
            RuleActionType.CLAUDE -> map["outbound"] = JsonPrimitive(if (state.claudePreset.enabled) "claude" else "proxy")
            RuleActionType.SPECIFIC_NODE -> {
                val target = state.nodes.firstOrNull { it.id == cr.targetNodeId }
                map["outbound"] = JsonPrimitive(target?.tag ?: "proxy")
            }
            RuleActionType.PROXY -> map["outbound"] = JsonPrimitive("proxy")
        }

        return JsonObject(map)
    }

    fun normalizeBootstrapDns(raw: String?): String {
        val trimmed = raw?.trim() ?: ""
        if (trimmed.isEmpty()) return "223.5.5.5"
        if (ShareLinkParser.isIpAddressLiteral(trimmed)) {
            return trimmed.trimStart('[').trimEnd(']')
        }
        if (trimmed.startsWith("https://", ignoreCase = true) || trimmed.startsWith("tls://", ignoreCase = true)) {
            val host = runCatching { URI(trimmed).host }.getOrNull()
            if (!host.isNullOrBlank() && ShareLinkParser.isIpAddressLiteral(host)) {
                return trimmed
            }
        }
        return "223.5.5.5"
    }

    private fun buildTypedDnsServer(
        tag: String,
        rawAddr: String,
        preferredType: String,
        detour: String?,
        domainResolver: String?
    ): JsonObject {
        val map = linkedMapOf<String, JsonElement>("tag" to JsonPrimitive(tag))

        if (rawAddr.startsWith("https://", ignoreCase = true) ||
            (preferredType == "https" && !rawAddr.contains("://"))
        ) {
            val normalizedUrl = if (rawAddr.startsWith("https://", ignoreCase = true)) rawAddr else "https://${rawAddr.trimEnd('/')}/dns-query"
            val uri = URI(normalizedUrl)
            val host = uri.host ?: rawAddr
            val port = if (uri.port > 0) uri.port else 443
            map["type"] = JsonPrimitive("https")
            map["server"] = JsonPrimitive(host)
            map["server_port"] = JsonPrimitive(port)
            if (!uri.rawPath.isNullOrEmpty() && uri.rawPath != "/") {
                map["path"] = JsonPrimitive(uri.rawPath)
            }
            if (!ShareLinkParser.isIpAddressLiteral(host) && !domainResolver.isNullOrEmpty()) {
                map["domain_resolver"] = JsonPrimitive(domainResolver)
            }
        } else if (rawAddr.startsWith("tls://", ignoreCase = true) ||
            (preferredType == "tls" && !rawAddr.contains("://"))
        ) {
            val body = if (rawAddr.startsWith("tls://", ignoreCase = true)) rawAddr.substring(6) else rawAddr
            val hostPort = body.trimEnd('/')
            val parts = hostPort.split(':')
            val host = parts[0]
            val port = parts.getOrNull(1)?.toIntOrNull() ?: 853
            map["type"] = JsonPrimitive("tls")
            map["server"] = JsonPrimitive(host)
            map["server_port"] = JsonPrimitive(port)
            if (!ShareLinkParser.isIpAddressLiteral(host) && !domainResolver.isNullOrEmpty()) {
                map["domain_resolver"] = JsonPrimitive(domainResolver)
            }
        } else if (rawAddr.equals("local", ignoreCase = true)) {
            map["type"] = JsonPrimitive("local")
        } else {
            val clean = rawAddr.replace("udp://", "", ignoreCase = true).trim()
            var host = clean
            var port = 53
            val colon = clean.lastIndexOf(':')
            if (colon > 0 && !clean.contains(']')) {
                val parsedPort = clean.substring(colon + 1).toIntOrNull()
                if (parsedPort != null) {
                    host = clean.substring(0, colon)
                    port = parsedPort
                }
            }
            map["type"] = JsonPrimitive(if (preferredType == "tcp") "tcp" else "udp")
            map["server"] = JsonPrimitive(host)
            map["server_port"] = JsonPrimitive(port)
        }

        if (!detour.isNullOrEmpty()) {
            map["detour"] = JsonPrimitive(detour)
        }
        return JsonObject(map)
    }

    private fun inferDnsType(raw: String): String = when {
        raw.startsWith("https://", ignoreCase = true) -> "https"
        raw.startsWith("tls://", ignoreCase = true) -> "tls"
        raw.equals("local", ignoreCase = true) -> "local"
        else -> "udp"
    }

    private fun buildWireGuardEndpoint(node: NodeProfile, tag: String, detourTag: String?): JsonObject {
        val wg = node.wireGuard ?: com.glintbox.android.model.WireGuardOptions()
        val peerMap = linkedMapOf<String, JsonElement>(
            "address" to JsonPrimitive(node.server),
            "port" to JsonPrimitive(node.port),
            "public_key" to JsonPrimitive(wg.peerPublicKey.orEmpty()),
            "allowed_ips" to toJsonStringArray(listOf("0.0.0.0/0", "::/0"))
        )
        if (!wg.preSharedKey.isNullOrBlank()) {
            peerMap["pre_shared_key"] = JsonPrimitive(wg.preSharedKey)
        }
        if (!wg.reserved.isNullOrEmpty()) {
            peerMap["reserved"] = JsonArray(wg.reserved.map { JsonPrimitive(it) })
        }

        val epMap = linkedMapOf<String, JsonElement>(
            "type" to JsonPrimitive("wireguard"),
            "tag" to JsonPrimitive(tag),
            "system" to JsonPrimitive(false),
            "mtu" to JsonPrimitive(if (wg.mtu > 0) wg.mtu else 1408),
            "address" to toJsonStringArray(wg.localAddresses),
            "private_key" to JsonPrimitive(wg.privateKey.orEmpty()),
            "peers" to JsonArray(listOf(JsonObject(peerMap)))
        )
        if (!detourTag.isNullOrEmpty()) {
            epMap["detour"] = JsonPrimitive(detourTag)
        }
        return JsonObject(epMap)
    }

    private fun buildProxyOutbound(node: NodeProfile, tag: String, detourTag: String?): JsonObject {
        val ob = linkedMapOf<String, JsonElement>("tag" to JsonPrimitive(tag))
        when (node.protocol) {
            NodeProtocol.VLESS -> {
                ob["type"] = JsonPrimitive("vless")
                ob["server"] = JsonPrimitive(node.server)
                ob["server_port"] = JsonPrimitive(node.port)
                ob["uuid"] = JsonPrimitive(node.uuid.orEmpty())
                if (!node.flow.isNullOrBlank()) ob["flow"] = JsonPrimitive(node.flow)
                if (!node.packetEncoding.isNullOrBlank()) ob["packet_encoding"] = JsonPrimitive(node.packetEncoding)
                attachTls(ob, node)
                attachTransport(ob, node)
            }

            NodeProtocol.VMESS -> {
                ob["type"] = JsonPrimitive("vmess")
                ob["server"] = JsonPrimitive(node.server)
                ob["server_port"] = JsonPrimitive(node.port)
                ob["uuid"] = JsonPrimitive(node.uuid.orEmpty())
                ob["security"] = JsonPrimitive(node.method ?: "auto")
                ob["alter_id"] = JsonPrimitive(node.alterId)
                attachTls(ob, node)
                attachTransport(ob, node)
            }

            NodeProtocol.TROJAN -> {
                ob["type"] = JsonPrimitive("trojan")
                ob["server"] = JsonPrimitive(node.server)
                ob["server_port"] = JsonPrimitive(node.port)
                ob["password"] = JsonPrimitive(node.password.orEmpty())
                attachTls(ob, node)
                attachTransport(ob, node)
            }

            NodeProtocol.SHADOWSOCKS -> {
                ob["type"] = JsonPrimitive("shadowsocks")
                ob["server"] = JsonPrimitive(node.server)
                ob["server_port"] = JsonPrimitive(node.port)
                ob["method"] = JsonPrimitive(node.method ?: "aes-256-gcm")
                ob["password"] = JsonPrimitive(node.password.orEmpty())
            }

            NodeProtocol.HYSTERIA2 -> {
                ob["type"] = JsonPrimitive("hysteria2")
                ob["server"] = JsonPrimitive(node.server)
                ob["server_port"] = JsonPrimitive(node.port)
                ob["password"] = JsonPrimitive(node.password.orEmpty())
                node.upMbps?.takeIf { it > 0 }?.let { ob["up_mbps"] = JsonPrimitive(it) }
                node.downMbps?.takeIf { it > 0 }?.let { ob["down_mbps"] = JsonPrimitive(it) }
                if (!node.obfsType.isNullOrBlank()) {
                    ob["obfs"] = jsonObj(
                        "type" to JsonPrimitive(node.obfsType),
                        "password" to JsonPrimitive(node.obfsPassword.orEmpty())
                    )
                }
                attachTls(ob, node, forceTls = true)
            }

            NodeProtocol.TUIC -> {
                ob["type"] = JsonPrimitive("tuic")
                ob["server"] = JsonPrimitive(node.server)
                ob["server_port"] = JsonPrimitive(node.port)
                ob["uuid"] = JsonPrimitive(node.uuid.orEmpty())
                ob["password"] = JsonPrimitive(node.password.orEmpty())
                ob["congestion_control"] = JsonPrimitive(node.congestionControl ?: "bbr")
                ob["udp_relay_mode"] = JsonPrimitive(node.udpRelayMode ?: "native")
                attachTls(ob, node, forceTls = true)
            }

            NodeProtocol.ANYTLS -> {
                ob["type"] = JsonPrimitive("anytls")
                ob["server"] = JsonPrimitive(node.server)
                ob["server_port"] = JsonPrimitive(node.port)
                ob["password"] = JsonPrimitive(node.password.orEmpty())
                attachTls(ob, node, forceTls = true)
            }

            NodeProtocol.SOCKS5 -> {
                ob["type"] = JsonPrimitive("socks")
                ob["server"] = JsonPrimitive(node.server)
                ob["server_port"] = JsonPrimitive(node.port)
                ob["version"] = JsonPrimitive("5")
                if (!node.username.isNullOrBlank()) ob["username"] = JsonPrimitive(node.username)
                if (!node.password.isNullOrBlank()) ob["password"] = JsonPrimitive(node.password)
            }

            NodeProtocol.HTTP -> {
                ob["type"] = JsonPrimitive("http")
                ob["server"] = JsonPrimitive(node.server)
                ob["server_port"] = JsonPrimitive(node.port)
                if (!node.username.isNullOrBlank()) ob["username"] = JsonPrimitive(node.username)
                if (!node.password.isNullOrBlank()) ob["password"] = JsonPrimitive(node.password)
                attachTls(ob, node)
            }

            NodeProtocol.WIREGUARD -> Unit
        }

        if (!detourTag.isNullOrEmpty()) {
            ob["detour"] = JsonPrimitive(detourTag)
        }
        return JsonObject(ob)
    }

    private fun attachTls(ob: MutableMap<String, JsonElement>, node: NodeProfile, forceTls: Boolean = false) {
        if (!forceTls && !node.tls.enabled && !node.tls.realityEnabled) return

        val tls = linkedMapOf<String, JsonElement>("enabled" to JsonPrimitive(true))
        if (!node.tls.serverName.isNullOrBlank()) {
            tls["server_name"] = JsonPrimitive(node.tls.serverName)
        }
        if (node.tls.insecure) {
            tls["insecure"] = JsonPrimitive(true)
        }
        if (!node.tls.alpn.isNullOrEmpty()) {
            tls["alpn"] = toJsonStringArray(node.tls.alpn)
        }
        if (!node.tls.fingerprint.isNullOrBlank() &&
            node.protocol != NodeProtocol.HYSTERIA2 &&
            node.protocol != NodeProtocol.TUIC
        ) {
            tls["utls"] = jsonObj(
                "enabled" to JsonPrimitive(true),
                "fingerprint" to JsonPrimitive(node.tls.fingerprint)
            )
        }
        if (node.tls.realityEnabled) {
            val reality = linkedMapOf<String, JsonElement>(
                "enabled" to JsonPrimitive(true),
                "public_key" to JsonPrimitive(node.tls.realityPublicKey.orEmpty())
            )
            if (!node.tls.realityShortId.isNullOrBlank()) {
                reality["short_id"] = JsonPrimitive(node.tls.realityShortId)
            }
            tls["reality"] = JsonObject(reality)
        }
        ob["tls"] = JsonObject(tls)
    }

    private fun attachTransport(ob: MutableMap<String, JsonElement>, node: NodeProfile) {
        val net = node.transport.network.lowercase()
        if (net == "tcp" || net.isEmpty()) return

        val tr = linkedMapOf<String, JsonElement>("type" to JsonPrimitive(net))
        when (net) {
            "ws" -> {
                if (!node.transport.path.isNullOrBlank()) tr["path"] = JsonPrimitive(node.transport.path)
                if (!node.transport.host.isNullOrBlank()) {
                    tr["headers"] = jsonObj("Host" to JsonPrimitive(node.transport.host))
                } else if (!node.transport.headers.isNullOrEmpty()) {
                    tr["headers"] = JsonObject(node.transport.headers.mapValues { JsonPrimitive(it.value) })
                }
            }

            "grpc" -> {
                tr["service_name"] = JsonPrimitive(node.transport.serviceName.orEmpty())
            }

            "httpupgrade" -> {
                if (!node.transport.host.isNullOrBlank()) tr["host"] = JsonPrimitive(node.transport.host)
                if (!node.transport.path.isNullOrBlank()) tr["path"] = JsonPrimitive(node.transport.path)
            }

            "http" -> {
                if (!node.transport.host.isNullOrBlank()) tr["host"] = JsonArray(listOf(JsonPrimitive(node.transport.host)))
                if (!node.transport.path.isNullOrBlank()) tr["path"] = JsonPrimitive(node.transport.path)
            }
        }
        ob["transport"] = JsonObject(tr)
    }

    private fun appendDomesticSuffixRule(
        rules: MutableList<JsonElement>,
        domains: List<String>,
        domesticTag: String,
        domesticSubnet: String?
    ) {
        if (domains.isEmpty()) return
        val map = linkedMapOf<String, JsonElement>(
            "domain_suffix" to toJsonStringArray(domains),
            "server" to JsonPrimitive(domesticTag)
        )
        if (domesticSubnet != null) map["client_subnet"] = JsonPrimitive(domesticSubnet)
        rules.add(JsonObject(map))
    }

    private fun appendClaudeDnsMatcherRules(
        rules: MutableList<JsonElement>,
        hasAnthropicRs: Boolean,
        exactDomains: List<String>,
        effectiveDomains: List<String>,
        configure: (LinkedHashMap<String, JsonElement>) -> Unit
    ) {
        if (hasAnthropicRs) {
            val map = linkedMapOf<String, JsonElement>("rule_set" to JsonArray(listOf(JsonPrimitive("geosite-anthropic"))))
            configure(map)
            rules.add(JsonObject(map))
        }
        if (exactDomains.isNotEmpty()) {
            val map = linkedMapOf<String, JsonElement>("domain" to toJsonStringArray(exactDomains))
            configure(map)
            rules.add(JsonObject(map))
        }
        if (effectiveDomains.isNotEmpty()) {
            val map = linkedMapOf<String, JsonElement>("domain_suffix" to toJsonStringArray(effectiveDomains))
            configure(map)
            rules.add(JsonObject(map))
        }
    }

    private fun normalizeDomainList(domains: List<String>?): List<String> =
        domains.orEmpty().map { it.trim() }.filter { it.isNotEmpty() }.distinctBy { it.lowercase() }

    private fun getEffectiveClaudeDomains(state: AppState): List<String> {
        val cfg = state.claudePreset
        val base = if (cfg.includeAuxiliaryDomains) cfg.customDomains + ClaudePresetConfig.AuxiliaryAntiLeakDomains else cfg.customDomains
        val ruleSuffixes = state.customRules
            .filter { it.enabled && it.action == RuleActionType.CLAUDE && it.matchType == RuleMatchType.DOMAIN_SUFFIX }
            .flatMap { it.pattern.split(',', ';', '\n') }
        return (base + ruleSuffixes)
            .map { it.trim().trimStart('.') }
            .filter { it.isNotEmpty() }
            .distinctBy { it.lowercase() }
    }

    private fun getExactClaudeRuleDomains(state: AppState): List<String> =
        state.customRules
            .filter { it.enabled && it.action == RuleActionType.CLAUDE && it.matchType == RuleMatchType.DOMAIN }
            .flatMap { it.pattern.split(',', ';', '\n') }
            .map { it.trim() }
            .filter { it.isNotEmpty() }
            .distinctBy { it.lowercase() }

    private fun fileExistsIn(dir: String, fileName: String): Boolean =
        dir.isNotBlank() && File(dir, fileName).exists()

    private fun toJsonStringArray(values: List<String>): JsonArray =
        JsonArray(values.map { JsonPrimitive(it) })

    private fun jsonObj(vararg pairs: Pair<String, JsonElement>): JsonObject =
        JsonObject(linkedMapOf(*pairs))
}
