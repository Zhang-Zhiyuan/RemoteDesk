package com.remotedesk.agent;

import static org.junit.Assert.*;
import static com.remotedesk.agent.AndroidSshOutputTimeout.Action.*;
import org.junit.Test;

public final class AndroidSshOutputTimeoutTest {
    private static void advance(AndroidSshOutputTimeout timeout, int millis, boolean visible, boolean confirming) {
        for (int elapsed = 0; elapsed < millis; elapsed += AndroidSshOutputTimeout.POLL_MS)
            assertEquals(WAIT, timeout.poll(visible, confirming, false));
    }

    @Test public void backgroundOnlyFlushesAfterObservedTransportEnd() {
        var timeout = new AndroidSshOutputTimeout();
        advance(timeout, 60_000, false, false);
        assertEquals(FLUSH_FINAL, timeout.poll(false, false, true));
        assertEquals(FLUSH_FINAL, timeout.poll(false, true, true));
        assertEquals(WAIT, timeout.poll(true, false, true));
        assertEquals(WAIT, timeout.poll(true, true, true));
    }

    @Test public void foregroundStallStillTimesOutAtTenSeconds() {
        var timeout = new AndroidSshOutputTimeout();
        advance(timeout, 10_000 - AndroidSshOutputTimeout.POLL_MS, true, false);
        assertEquals(TIMEOUT, timeout.poll(true, false, false));
    }

    @Test public void longConfirmationAndBackgroundDoNotExpireThePendingChunk() {
        var timeout = new AndroidSshOutputTimeout();
        advance(timeout, 9_900, true, false);
        advance(timeout, 30_000, true, true);
        advance(timeout, 60_000, false, true);
        advance(timeout, 30_000, true, true);
        advance(timeout, 9_900, true, false);
        assertEquals(TIMEOUT, timeout.poll(true, false, false));
    }

    @Test public void backgroundResetsDeadlineEvenWithoutACodexPanel() {
        var timeout = new AndroidSshOutputTimeout();
        advance(timeout, 9_900, true, false);
        advance(timeout, 60_000, false, false);
        advance(timeout, 9_900, true, false);
        assertEquals(TIMEOUT, timeout.poll(true, false, false));
    }
}
