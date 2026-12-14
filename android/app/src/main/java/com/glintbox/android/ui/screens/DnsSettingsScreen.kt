package com.glintbox.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Check
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExposedDropdownMenuBox
import androidx.compose.material3.ExposedDropdownMenuDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MenuAnchorType
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.glintbox.android.model.DnsOverrideConfig

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun DnsSettingsScreen(
    config: DnsOverrideConfig,
    tunStack: String = "gvisor",
    onSave: (DnsOverrideConfig, String) -> Unit,
    onBack: () -> Unit
) {
    var enabled by remember(config) { mutableStateOf(config.enabled) }
    var bootstrapDns by remember(config) { mutableStateOf(config.bootstrapDns) }
    var domesticDns by remember(config) { mutableStateOf(config.domesticDns) }
    var domesticType by remember(config) { mutableStateOf(config.domesticDnsType) }
    var remoteDns by remember(config) { mutableStateOf(config.remoteDns) }
    var enableFakeIp by remember(config) { mutableStateOf(config.enableFakeIpInTun) }
    var strictRoute by remember(config) { mutableStateOf(config.tunStrictRoute) }
    var enableSniff by remember(config) { mutableStateOf(config.enableSniff) }
    var blockProxyQuic by remember(config) { mutableStateOf(config.blockProxyQuic) }
    var ipv6Strategy by remember(config) { mutableStateOf(config.ipv6Strategy) }
    var selectedTunStack by remember(tunStack) { mutableStateOf(tunStack.ifBlank { "gvisor" }) }
    var forceDomesticText by remember(config) { mutableStateOf(config.forceDomesticDnsDomains.joinToString("\n")) }
    var forceRemoteText by remember(config) { mutableStateOf(config.forceRemoteDnsDomains.joinToString("\n")) }
    var ipv6Expanded by remember { mutableStateOf(false) }
    var stackExpanded by remember { mutableStateOf(false) }

    val strategies = listOf(
        "prefer_ipv4" to "优先 IPv4",
        "ipv4_only" to "仅 IPv4",
        "prefer_ipv6" to "优先 IPv6",
        "ipv6_only" to "仅 IPv6",
        "as_is" to "保持默认"
    )
    val tunStacks = listOf(
        "gvisor" to "gVisor（推荐，免Root国产手机兼容最佳）",
        "mixed" to "Mixed（混合栈）",
        "system" to "System（系统栈）"
    )

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text("DNS 覆写与 TUN 参数") },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回")
                    }
                },
                actions = {
                    TextButton(onClick = {
                        onSave(
                            config.copy(
                                enabled = enabled,
                                bootstrapDns = bootstrapDns.trim().ifBlank { "223.5.5.5" },
                                domesticDns = domesticDns.trim().ifBlank { "223.5.5.5" },
                                domesticDnsType = domesticType.trim().ifBlank { "udp" },
                                remoteDns = remoteDns.trim().ifBlank { "https://1.1.1.1/dns-query" },
                                enableFakeIpInTun = enableFakeIp,
                                tunStrictRoute = strictRoute,
                                enableSniff = enableSniff,
                                blockProxyQuic = blockProxyQuic,
                                ipv6Strategy = ipv6Strategy,
                                forceDomesticDnsDomains = forceDomesticText.lines().map { it.trim() }.filter { it.isNotEmpty() },
                                forceRemoteDnsDomains = forceRemoteText.lines().map { it.trim() }.filter { it.isNotEmpty() }
                            ),
                            selectedTunStack
                        )
                        onBack()
                    }) {
                        Icon(Icons.Default.Check, null)
                        Spacer(Modifier.width(4.dp))
                        Text("保存")
                    }
                }
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .padding(16.dp)
                .verticalScroll(rememberScrollState()),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text("启用独立远端 DNS 覆写")
                Switch(checked = enabled, onCheckedChange = { enabled = it })
            }

            OutlinedTextField(
                value = bootstrapDns,
                onValueChange = { bootstrapDns = it },
                label = { Text("Bootstrap DNS (纯 IP 防循环)") },
                singleLine = true,
                modifier = Modifier.fillMaxWidth()
            )
            OutlinedTextField(
                value = domesticDns,
                onValueChange = { domesticDns = it },
                label = { Text("国内 DNS (UDP/DoH/DoT)") },
                singleLine = true,
                modifier = Modifier.fillMaxWidth()
            )
            OutlinedTextField(
                value = domesticType,
                onValueChange = { domesticType = it },
                label = { Text("国内 DNS 类型 (udp/tcp/https/tls)") },
                singleLine = true,
                modifier = Modifier.fillMaxWidth()
            )
            OutlinedTextField(
                value = remoteDns,
                onValueChange = { remoteDns = it },
                label = { Text("远端代理 DNS (DoH/DoT)") },
                singleLine = true,
                modifier = Modifier.fillMaxWidth()
            )

            ExposedDropdownMenuBox(expanded = ipv6Expanded, onExpandedChange = { ipv6Expanded = it }) {
                OutlinedTextField(
                    value = strategies.firstOrNull { it.first == ipv6Strategy }?.second ?: ipv6Strategy,
                    onValueChange = {},
                    readOnly = true,
                    label = { Text("IPv6 解析策略") },
                    trailingIcon = { ExposedDropdownMenuDefaults.TrailingIcon(expanded = ipv6Expanded) },
                    modifier = Modifier.menuAnchor(MenuAnchorType.PrimaryNotEditable).fillMaxWidth()
                )
                ExposedDropdownMenu(expanded = ipv6Expanded, onDismissRequest = { ipv6Expanded = false }) {
                    strategies.forEach { (key, label) ->
                        DropdownMenuItem(
                            text = { Text("$label ($key)") },
                            onClick = { ipv6Strategy = key; ipv6Expanded = false }
                        )
                    }
                }
            }

            ExposedDropdownMenuBox(expanded = stackExpanded, onExpandedChange = { stackExpanded = it }) {
                OutlinedTextField(
                    value = tunStacks.firstOrNull { it.first == selectedTunStack }?.second ?: selectedTunStack,
                    onValueChange = {},
                    readOnly = true,
                    label = { Text("TUN 网络栈") },
                    trailingIcon = { ExposedDropdownMenuDefaults.TrailingIcon(expanded = stackExpanded) },
                    modifier = Modifier.menuAnchor(MenuAnchorType.PrimaryNotEditable).fillMaxWidth()
                )
                ExposedDropdownMenu(expanded = stackExpanded, onDismissRequest = { stackExpanded = false }) {
                    tunStacks.forEach { (key, label) ->
                        DropdownMenuItem(
                            text = { Text(label) },
                            onClick = { selectedTunStack = key; stackExpanded = false }
                        )
                    }
                }
            }

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text("TUN 启用 FakeIP")
                Switch(checked = enableFakeIp, onCheckedChange = { enableFakeIp = it })
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text("严格路由防泄漏 (strict_route)")
                Switch(checked = strictRoute, onCheckedChange = { strictRoute = it })
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text("开启协议与域名嗅探 (Sniff)")
                Switch(checked = enableSniff, onCheckedChange = { enableSniff = it })
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text("禁用代理 QUIC (UDP 443，加速网页)")
                Switch(checked = blockProxyQuic, onCheckedChange = { blockProxyQuic = it })
            }

            OutlinedTextField(
                value = forceDomesticText,
                onValueChange = { forceDomesticText = it },
                label = { Text("强制国内 DNS 域名后缀 (每行一条)") },
                minLines = 2,
                modifier = Modifier.fillMaxWidth()
            )
            OutlinedTextField(
                value = forceRemoteText,
                onValueChange = { forceRemoteText = it },
                label = { Text("强制远端 DNS 域名后缀 (每行一条)") },
                minLines = 2,
                modifier = Modifier.fillMaxWidth()
            )
        }
    }
}
