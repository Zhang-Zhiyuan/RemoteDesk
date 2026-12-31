package com.remotedesk.agent;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;

import org.junit.Test;

public final class AndroidCaptureGeometryPolicyTest {
    @Test
    public void unsupportedPortraitFallsBackWithoutOscillatingOrReducingTheNextCodec() {
        AndroidCaptureGeometryPolicy policy = new AndroidCaptureGeometryPolicy();
        int[] size = policy.findCompatibleSize(1080, 2340, 1600, (w, h) -> w <= 1088 && h <= 1088);
        assertArrayEquals(new int[] {502, 1088}, size);
        assertArrayEquals(size, policy.fitWithinMaxEdge(1080, 2340, 1600));
        policy.configureEncoderAlignment(2, 2);
        assertArrayEquals(new int[] {738, 1600}, policy.fitWithinMaxEdge(1080, 2340, 1600));
    }

    @Test
    public void incompatibleEncoderCannotLeaveAChangedCaptureGeometry() {
        AndroidCaptureGeometryPolicy policy = new AndroidCaptureGeometryPolicy();
        policy.configureEncoderAlignment(16, 32);
        org.junit.Assert.assertNull(policy.findCompatibleSize(1920, 1080, 1600, (w, h) -> false));
        assertArrayEquals(new int[] {1600, 896}, policy.fitWithinMaxEdge(1920, 1080, 1600));
        assertArrayEquals(new int[] {1280, 704}, policy.findCompatibleSize(
            1920, 1080, 1600, (w, h) -> w <= 1280 && h <= 720));
        policy.reset();
        assertArrayEquals(new int[] {1600, 900}, policy.fitWithinMaxEdge(1920, 1080, 1600));
    }

    @Test
    public void vendorAlignmentSurvivesRepeatedDisplayRefreshGeometry() {
        AndroidCaptureGeometryPolicy policy =
            new AndroidCaptureGeometryPolicy();
        policy.configureEncoderAlignment(16, 32);

        assertArrayEquals(
            new int[] { 896, 1600 },
            policy.fitWithinMaxEdge(900, 1600, 1600));
        assertArrayEquals(
            new int[] { 896, 1600 },
            policy.fitWithinMaxEdge(900, 1600, 1600));
        assertArrayEquals(
            new int[] { 896, 1600 },
            policy.fitWithinMaxEdge(1800, 3200, 1600));
        assertEquals(16, policy.getWidthAlignment());
        assertEquals(32, policy.getHeightAlignment());
    }

    @Test
    public void newProjectionResetsCompatibilityAlignment() {
        AndroidCaptureGeometryPolicy policy =
            new AndroidCaptureGeometryPolicy();
        policy.configureEncoderAlignment(16, 32);
        policy.reset();

        assertArrayEquals(
            new int[] { 900, 1600 },
            policy.fitWithinMaxEdge(900, 1600, 1600));
        assertEquals(2, policy.getWidthAlignment());
        assertEquals(2, policy.getHeightAlignment());
    }
}
