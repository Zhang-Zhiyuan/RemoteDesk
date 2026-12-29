package com.remotedesk.agent;

import java.util.List;

/** Uses elapsed time. Only a fresh directory response can establish whether the desktop is free. */
final class AndroidRelayRefreshSchedule {
    private long lastStarted = -1;
    private long retryAt = Long.MAX_VALUE;
    private String closingDevice;

    void reset() {
        lastStarted = -1;
        retryAt = Long.MAX_VALUE;
        closingDevice = null;
    }

    void viewerClosed(String deviceId) {
        reset();
        closingDevice = deviceId;
    }

    boolean due(long now, boolean updateCenterOpen) {
        return lastStarted < 0 || now >= retryAt || now - lastStarted >= (updateCenterOpen ? 5000 : 15000);
    }

    void started(long now) {
        lastStarted = now;
        retryAt = Long.MAX_VALUE;
    }

    void received(long now, List<AndroidRelay.Device> online) {
        String id = closingDevice;
        closingDevice = null;
        if (id == null || id.isEmpty()) return;
        // The first read may race TLS shutdown. Recheck once, even if another
        // viewer has already taken over. Never override a busy result locally.
        if (online == null || online.stream().anyMatch(device -> device.busy && id.equals(device.deviceId))) {
            retryAt = now + 1000;
        }
    }
}
