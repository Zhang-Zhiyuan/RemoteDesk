package com.remotedesk.agent;

/** One output chunk gets a full display deadline whenever JavaScript can resume. */
final class AndroidSshOutputTimeout {
    static final int POLL_MS = 100;
    enum Action { WAIT, FLUSH_FINAL, TIMEOUT }
    private int visibleWaitMs;

    Action poll(boolean foreground, boolean waitingForConfirmation, boolean ended) {
        // Only bypass the ACK for the finite tail following transport EOF.
        // Live shells, including a silent one, always retain backpressure.
        if (!foreground && ended) return Action.FLUSH_FINAL;
        visibleWaitMs = foreground && !waitingForConfirmation ? visibleWaitMs + POLL_MS : 0;
        return visibleWaitMs >= 10_000 ? Action.TIMEOUT : Action.WAIT;
    }
}
