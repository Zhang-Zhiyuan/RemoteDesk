package com.remotedesk.agent;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import android.view.View;

import org.junit.Test;

public final class AndroidTouchInputPolicyTest {
    @Test
    public void moveThrottleUsesEightMillisecondMonotonicCadence() {
        assertFalse(AndroidTouchInputPolicy.shouldSendMove(100L, 107L));
        assertTrue(AndroidTouchInputPolicy.shouldSendMove(100L, 108L));
        assertTrue(AndroidTouchInputPolicy.shouldSendMove(100L, 99L));
    }

    @Test public void fastFinalSampleIsFlushedOnceWithoutWaitingForAnotherSwipe() {
        AndroidTouchInputPolicy.MoveThrottle throttle = new AndroidTouchInputPolicy.MoveThrottle();
        assertTrue(throttle.accept(RemoteDeskProtocol.INPUT_MOUSE_MOVE, 1, 100));
        assertFalse(throttle.accept(RemoteDeskProtocol.INPUT_MOUSE_MOVE, 1, 104));
        assertFalse(throttle.accept(RemoteDeskProtocol.INPUT_MOUSE_MOVE, 1, 106));
        assertTrue(throttle.finish(1, 106));
        assertFalse(throttle.finish(1, 107));
    }

    @Test public void deferredSampleCannotOutliveButtonReleaseCancellationOrPermissionChange() {
        AndroidTouchInputPolicy.MoveThrottle throttle = new AndroidTouchInputPolicy.MoveThrottle();
        assertTrue(throttle.accept(RemoteDeskProtocol.INPUT_MOUSE_DOWN, 1, 100));
        assertFalse(throttle.accept(RemoteDeskProtocol.INPUT_MOUSE_MOVE, 1, 101));
        assertTrue(throttle.accept(RemoteDeskProtocol.INPUT_MOUSE_UP, 1, 102));
        assertFalse(throttle.finish(1, 102));
        assertFalse(throttle.accept(RemoteDeskProtocol.INPUT_MOUSE_MOVE, 1, 104));
        throttle.cancel();
        assertFalse(throttle.finish(1, 105));
        assertFalse(throttle.accept(RemoteDeskProtocol.INPUT_MOUSE_MOVE, 1, 106));
        assertFalse(throttle.finish(2, 107));
        assertTrue(throttle.accept(RemoteDeskProtocol.INPUT_MOUSE_MOVE, 2, 110));
        assertFalse(throttle.finish(2, 111));
    }

    @Test public void oldWriteCannotReopenUdpWhileClickAfterResumeIsPending() {
        AndroidTouchInputPolicy.ReliablePointerGate gate = new AndroidTouchInputPolicy.ReliablePointerGate();
        gate.queued();
        gate.reset();
        gate.queued();
        gate.sent(1, 3, 100);
        assertFalse(gate.allowUdp(500));
        gate.sent(3, 3, 510);
        assertFalse(gate.allowUdp(534));
        assertTrue(gate.allowUdp(535));
    }

    @Test public void udpWaitsUntilTheLastReliablePointerWriteAndItsCooldown() {
        AndroidTouchInputPolicy.ReliablePointerGate gate = new AndroidTouchInputPolicy.ReliablePointerGate();
        assertTrue(gate.allowUdp(100));
        gate.queued();
        gate.queued();
        gate.sent(1, 1, 100);
        assertFalse(gate.allowUdp(200));
        gate.sent(1, 1, 210);
        assertFalse(gate.allowUdp(234));
        assertTrue(gate.allowUdp(235));
    }

    @Test
    public void hiddenVideoSurfaceRemainsInLayoutForSurfaceCreation() {
        assertEquals(View.VISIBLE, AndroidTouchInputPolicy.hiddenVideoSurfaceVisibility());
        assertEquals(0.0f, AndroidTouchInputPolicy.hiddenVideoSurfaceAlpha(), 0.0f);
    }

    @Test
    public void jpegPresentationRemovesTheVendorSurfaceOverlay() {
        assertEquals(View.INVISIBLE, AndroidTouchInputPolicy.jpegVideoSurfaceVisibility());
    }
}
