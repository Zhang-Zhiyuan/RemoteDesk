package com.remotedesk.agent;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.util.Collections;
import java.util.List;
import org.junit.Test;

public final class AndroidRelayRefreshScheduleTest {
    private final AndroidRelayRefreshSchedule timer = new AndroidRelayRefreshSchedule();

    private static List<AndroidRelay.Device> row(String id, boolean busy) {
        return Collections.singletonList(new AndroidRelay.Device(id, "Test", "Linux", busy));
    }

    @Test public void busyExitRechecksOnceEvenWhenSomeoneElseRemainsConnected() {
        timer.viewerClosed("peer");
        assertTrue(timer.due(0, false));
        timer.started(0);
        timer.received(500, row("peer", true));
        assertFalse(timer.due(1499, false));
        assertTrue(timer.due(1500, false));
        timer.started(1500);
        timer.received(1700, row("peer", true));
        assertFalse(timer.due(3000, false));
        assertTrue(timer.due(16500, false));
    }

    @Test public void idleMissingAndUnrelatedBusyRowsDoNotRequireAnotherRequest() {
        timer.viewerClosed("peer");
        timer.started(0);
        timer.received(100, row("other", true));
        assertFalse(timer.due(2000, false));
        timer.viewerClosed("peer");
        timer.started(2100);
        timer.received(2200, row("peer", false));
        assertFalse(timer.due(6000, true));
        assertTrue(timer.due(7100, true));
        assertFalse(timer.due(7100, false));
    }

    @Test public void failedFirstReadRetriesButLeavingPageClearsPendingWork() {
        timer.viewerClosed("peer");
        timer.started(10);
        timer.received(500, null);
        assertTrue(timer.due(1500, false));
        timer.reset();
        assertTrue(timer.due(1600, false));
        timer.started(1600);
        timer.received(1650, row("peer", true));
        assertFalse(timer.due(3000, false));
    }
}
