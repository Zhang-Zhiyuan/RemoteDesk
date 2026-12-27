package com.remotedesk.agent;

import java.util.Arrays;

/** One panel, one account. Never stored in an Intent, Bundle or persistent settings. */
final class AndroidCodexRecovery implements AutoCloseable {
    private static final int[] DELAYS_MS = {1000, 3000, 8000, 15000};
    private static final long STABLE_MS = 60000;
    private final byte[] password, privateKey;
    private long connectedAt = -1;
    private boolean closed;
    private int attempts;

    AndroidCodexRecovery(byte[] password, byte[] privateKey) {
        this.password = password.clone();
        this.privateKey = privateKey == null ? null : privateKey.clone();
    }

    // Called on the UI thread after the remote Codex initialize request succeeds.
    void initialized(long now) { if (!closed) connectedAt = now; }
    int attempts() { return attempts; }
    int limit() { return DELAYS_MS.length; }

    int nextDelay(long now) {
        // A failed first login must never trigger another authentication attempt.
        if (closed || (connectedAt < 0 && attempts == 0)) return -1;
        if (connectedAt >= 0 && now - connectedAt >= STABLE_MS) attempts = 0;
        connectedAt = -1;
        return attempts < DELAYS_MS.length ? DELAYS_MS[attempts++] : -1;
    }

    byte[] password() {
        if (closed) throw new IllegalStateException("Session closed");
        return password.clone();
    }

    byte[] privateKey() {
        if (closed) throw new IllegalStateException("Session closed");
        return privateKey == null ? null : privateKey.clone();
    }

    @Override public void close() {
        closed = true;
        Arrays.fill(password, (byte)0);
        if (privateKey != null) Arrays.fill(privateKey, (byte)0);
    }
}
