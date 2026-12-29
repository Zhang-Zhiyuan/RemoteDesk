package com.remotedesk.agent;

/** One output chunk gets a full display deadline whenever JavaScript can resume. */
final class AndroidSshOutputTimeout {
    static final int POLL_MS = 100;
    private int visibleWaitMs;

    boolean timedOut(boolean foreground, boolean waitingForConfirmation) {
        visibleWaitMs = foreground && !waitingForConfirmation ? visibleWaitMs + POLL_MS : 0;
        return visibleWaitMs >= 10_000;
    }
}
