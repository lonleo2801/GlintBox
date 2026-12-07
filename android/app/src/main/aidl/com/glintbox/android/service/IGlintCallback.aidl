package com.glintbox.android.service;

interface IGlintCallback {
    void onStateChanged(String status, String detail, String activeNodeId);
    void onTrafficUpdated(long upBytesPerSec, long downBytesPerSec, long totalUpBytes, long totalDownBytes);
    void onLogAppended(long timestamp, String level, String source, String message);
}
