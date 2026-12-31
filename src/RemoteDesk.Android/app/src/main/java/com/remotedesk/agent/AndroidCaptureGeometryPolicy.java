package com.remotedesk.agent;

/** Keeps the active vendor encoder alignment stable across display polling. */
final class AndroidCaptureGeometryPolicy {
    private int widthAlignment = 2;
    private int heightAlignment = 2;
    private int encoderMaxEdge = Integer.MAX_VALUE;

    void reset() {
        widthAlignment = 2;
        heightAlignment = 2;
        encoderMaxEdge = Integer.MAX_VALUE;
    }

    void configureEncoderAlignment(
        int requestedWidthAlignment,
        int requestedHeightAlignment) {
        widthAlignment = normalizeAlignment(requestedWidthAlignment);
        heightAlignment = normalizeAlignment(requestedHeightAlignment);
        encoderMaxEdge = Integer.MAX_VALUE;
    }

    // Use the largest aligned geometry the codec accepts. Preserve this cap
    // during topology polling so the next poll does not restart the stream.
    int[] findCompatibleSize(int sourceWidth, int sourceHeight, int maximumEdge,
                             java.util.function.BiPredicate<Integer, Integer> supported) {
        int longest = Math.min(maximumEdge, Math.max(sourceWidth, sourceHeight));
        for (int edge = (longest - 1) / 32 * 32; edge >= 480; edge -= 32) {
            int[] size = AndroidScreenCaptureSession.fitWithinMaxEdgeAligned(
                sourceWidth, sourceHeight, edge, widthAlignment, heightAlignment);
            if (supported.test(size[0], size[1])) {
                encoderMaxEdge = edge;
                return size;
            }
        }
        return null;
    }

    int[] fitWithinMaxEdge(
        int sourceWidth,
        int sourceHeight,
        int maximumEdge) {
        return AndroidScreenCaptureSession.fitWithinMaxEdgeAligned(
            sourceWidth,
            sourceHeight,
            Math.min(maximumEdge, encoderMaxEdge),
            widthAlignment,
            heightAlignment);
    }

    int getWidthAlignment() {
        return widthAlignment;
    }

    int getHeightAlignment() {
        return heightAlignment;
    }

    private static int normalizeAlignment(int value) {
        return Math.min(256, Math.max(1, value));
    }
}
