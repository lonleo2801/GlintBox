package com.glintbox.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Check
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.glintbox.android.model.AndroidSettings
import com.glintbox.android.model.PerAppProxyMode
import com.glintbox.android.ui.InstalledAppInfo
import com.glintbox.android.ui.components.AppMultiSelectList

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun PerAppProxyScreen(
    settings: AndroidSettings,
    installedApps: List<InstalledAppInfo>,
    onLoadApps: () -> Unit,
    onSave: (PerAppProxyMode, List<String>, Boolean) -> Unit,
    onBack: () -> Unit
) {
    LaunchedEffect(Unit) { onLoadApps() }

    var mode by remember(settings.perAppProxyMode) { mutableStateOf(settings.perAppProxyMode) }
    var selectedPackages by remember(settings.perAppPackages) { mutableStateOf(settings.perAppPackages.toSet()) }
    var includeSystem by remember(settings.includeSystemApps) { mutableStateOf(settings.includeSystemApps) }
    var search by remember { mutableStateOf("") }

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text("分应用代理") },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回")
                    }
                },
                actions = {
                    TextButton(onClick = {
                        onSave(mode, selectedPackages.toList(), includeSystem)
                        onBack()
                    }) {
                        Icon(Icons.Default.Check, contentDescription = null)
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
                .padding(horizontal = 16.dp, vertical = 8.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            val modes = PerAppProxyMode.entries
            SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                modes.forEachIndexed { idx, m ->
                    SegmentedButton(
                        selected = mode == m,
                        onClick = { mode = m },
                        shape = SegmentedButtonDefaults.itemShape(index = idx, count = modes.size)
                    ) {
                        Text(
                            when (m) {
                                PerAppProxyMode.ALL -> "全部代理"
                                PerAppProxyMode.INCLUDE -> "白名单"
                                PerAppProxyMode.EXCLUDE -> "黑名单"
                            }
                        )
                    }
                }
            }

            Text(
                text = when (mode) {
                    PerAppProxyMode.ALL -> "全部应用均经过 GlintBox VPN 隧道（自身包自动排除防回环）。"
                    PerAppProxyMode.INCLUDE -> "仅以下已勾选的应用走代理，其余应用全部直连。已选 ${selectedPackages.size} 个。"
                    PerAppProxyMode.EXCLUDE -> "以下已勾选的应用绕过 VPN 直连，其余应用走代理。已选 ${selectedPackages.size} 个。"
                },
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )

            AppMultiSelectList(
                apps = installedApps,
                selectedPackages = selectedPackages,
                onSelectionChange = { selectedPackages = it },
                search = search,
                onSearchChange = { search = it },
                includeSystem = includeSystem,
                onIncludeSystemChange = { includeSystem = it },
                modifier = Modifier.fillMaxSize()
            )
        }
    }
}
