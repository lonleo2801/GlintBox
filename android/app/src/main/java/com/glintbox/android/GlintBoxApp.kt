package com.glintbox.android

import android.app.Application
import com.glintbox.android.core.runtime.RuleSetManager
import com.glintbox.android.core.storage.ConfigStore

class GlintBoxApp : Application() {
    lateinit var configStore: ConfigStore
        private set
    lateinit var ruleSetManager: RuleSetManager
        private set

    override fun onCreate() {
        super.onCreate()
        instance = this
        configStore = ConfigStore(filesDir)
        ruleSetManager = RuleSetManager(configStore)

        val current = configStore.loadState()
        val withRuleSets = ruleSetManager.ensureBundledRuleSetsCopied(assets, current)
        if (withRuleSets != current) {
            configStore.saveState(withRuleSets)
        }
    }

    companion object {
        lateinit var instance: GlintBoxApp
            private set
    }
}
