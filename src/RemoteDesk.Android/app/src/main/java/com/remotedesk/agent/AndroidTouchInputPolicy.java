package com.remotedesk.agent;

final class AndroidTouchInputPolicy {
    static final long POINTER_MOVE_INTERVAL_MILLIS = 8L;

    private AndroidTouchInputPolicy() {
    }

    static boolean shouldSendMove(long lastMoveSentAtMillis, long eventTimeMillis) {
        return eventTimeMillis < lastMoveSentAtMillis ||
            eventTimeMillis - lastMoveSentAtMillis >= POINTER_MOVE_INTERVAL_MILLIS;
    }

    /** UI thread, one per viewer connection. The final move must reach the
     * remote cursor even when ACTION_UP arrives inside the throttle interval. */
    static final class MoveThrottle {
        private long lastSentAt;
        private long deferredGeneration = -1;

        boolean accept(int kind, long generation, long now) {
            if (kind == RemoteDeskProtocol.INPUT_MOUSE_MOVE && !shouldSendMove(lastSentAt, now)) {
                deferredGeneration = generation;
                return false;
            }
            // A button or wheel event also carries the latest position.
            cancel();
            lastSentAt = now;
            return true;
        }

        boolean finish(long generation, long now) {
            boolean flush = deferredGeneration == generation;
            cancel();
            if (flush) lastSentAt = now;
            return flush;
        }

        void cancel() { deferredGeneration = -1; }
    }

    /** Guarded by the viewer's inputRoutingLock, including sender completion. */
    static final class ReliablePointerGate {
        private static final long UDP_RESUME_DELAY_MILLIS = 25;
        private int pending;
        private long resumeAt;

        boolean allowUdp(long now) { return pending == 0 && now >= resumeAt; }
        void queued() { pending++; }
        void reset() { pending = 0; resumeAt = 0; }

        void sent(long generation, long currentGeneration, long now) {
            // A write from before pause/regrant cannot acknowledge a new click.
            if (generation != currentGeneration || pending == 0) return;
            if (--pending == 0) resumeAt = now + UDP_RESUME_DELAY_MILLIS;
        }
    }

    static int hiddenVideoSurfaceVisibility() {
        // SurfaceView's requestedVisible also requires View.VISIBLE on several
        // Android releases. Alpha hides it without destroying the Surface.
        return android.view.View.VISIBLE;
    }

    static float hiddenVideoSurfaceAlpha() {
        return 0.0f;
    }

    static int jpegVideoSurfaceVisibility() {
        // Some emulator/vendor compositors ignore SurfaceView alpha and leave
        // an opaque black hole above the JPEG ImageView. Once JPEG is actually
        // presenting, destroy that unused Surface instead of relying on alpha.
        return android.view.View.INVISIBLE;
    }
}
