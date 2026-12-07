package com.glintbox.android.service;

import com.glintbox.android.service.IGlintCallback;

interface IGlintService {
    String getStatus();
    String getStatusDetail();
    String getActiveNodeId();
    void reloadConfig();
    void stopVpn();
    boolean switchNode(String nodeId);
    boolean switchMode(String modeName);
    String getRecentLogsJson();
    void registerCallback(IGlintCallback callback);
    void unregisterCallback(IGlintCallback callback);
}
