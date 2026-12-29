package com.remotedesk.agent;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.net.Socket;
import java.util.ArrayDeque;
import java.util.concurrent.atomic.AtomicBoolean;
import org.junit.Test;

public final class AndroidViewerClosePolicyTest {
    @Test
    public void uiCloseDefersEvenSocketShutdownAndWakesReaderBeforeTeardown() {
        AtomicBoolean closed = new AtomicBoolean();
        AtomicBoolean teardownRan = new AtomicBoolean();
        Socket transport = new Socket();
        ArrayDeque<Runnable> scheduled = new ArrayDeque<>();
        AndroidViewerClosePolicy.Owner owner = new AndroidViewerClosePolicy.Owner() {
            @Override
            public boolean signalClose() {
                return closed.compareAndSet(false, true);
            }

            @Override public Socket socket() { return transport; }

            @Override
            public void teardown() {
                assertTrue(transport.isClosed());
                teardownRan.set(true);
            }
        };

        assertTrue(AndroidViewerClosePolicy.close(owner, scheduled::add));
        assertFalse(AndroidViewerClosePolicy.close(owner, scheduled::add));
        assertTrue(closed.get());
        assertFalse(transport.isClosed());
        assertFalse(teardownRan.get());
        assertEquals(1, scheduled.size());
        scheduled.remove().run();
        assertTrue(teardownRan.get());
    }

    @Test
    public void duplicateUiCloseNeitherWaitsNorSchedulesAgain() {
        AtomicBoolean closed = new AtomicBoolean(true);
        int[] scheduled = { 0 };
        AndroidViewerClosePolicy.Owner owner = new AndroidViewerClosePolicy.Owner() {
            @Override
            public boolean signalClose() {
                return closed.compareAndSet(false, true);
            }

            @Override public Socket socket() { throw new AssertionError("already closed"); }

            @Override
            public void teardown() {
            }
        };

        assertFalse(AndroidViewerClosePolicy.close(owner, work -> scheduled[0]++));
        assertEquals(0, scheduled[0]);
    }

    @Test public void failedTransportShutdownStillReleasesWorkers() {
        AtomicBoolean released = new AtomicBoolean();
        Socket broken = new Socket() {
            @Override public void close() { throw new IllegalStateException("transport gone"); }
        };
        AndroidViewerClosePolicy.Owner owner = new AndroidViewerClosePolicy.Owner() {
            @Override public boolean signalClose() { return true; }
            @Override public Socket socket() { return broken; }
            @Override public void teardown() { released.set(true); }
        };
        assertTrue(AndroidViewerClosePolicy.close(owner, Runnable::run));
        assertTrue(released.get());
    }
}
