package com.remotedesk.agent;

/** UI-thread gesture state, independently testable without Android MotionEvents. */
final class AndroidViewerGestures {
    interface Sink { void send(int kind, int button, int x, int y, int data); }
    static boolean maySend(int kind, boolean currentOwnerCanControl, boolean geometryReady) {
        // A screen transition blocks new clicks, but must not swallow the
        // release for a button held on the previous screen of this same owner.
        return currentOwnerCanControl && (geometryReady || kind == RemoteDeskProtocol.INPUT_MOUSE_UP);
    }
    final AndroidViewerViewport viewport;
    private final Sink sink;
    private final float slop, wheelStep, scrollSlop;
    boolean trackpad = true, dragging, lockedDrag;
    float cursorX, cursorY;
    private float downX, downY, lastX, lastY, firstSpan, lastSpan, wheel, scrollY;
    private long downTime;
    private boolean active, moved, multi, multiEnded, singleAllowed, multiTap;
    private int multiMode; // 0 undecided, 1 scrolling, 2 local pinch/pan

    AndroidViewerGestures(AndroidViewerViewport viewport, Sink sink, float density) {
        this.viewport = viewport; this.sink = sink;
        slop = Math.max(4, 8 * density);
        // Keep whole wheel notches: older Linux/Android hosts round every tiny
        // delta up to a full scroll. Pixel-sized packets make them jump wildly.
        wheelStep = Math.max(16, 32 * density);
        scrollSlop = Math.max(1, 2 * density);
    }

    void centerCursor() { cursorX = viewport.frameWidth / 2f; cursorY = viewport.frameHeight / 2f; }
    void mode(boolean useTrackpad) { cancel(); trackpad = useTrackpad; }

    void down(float x, float y, long time) {
        cancelTouch();
        active = viewport.scale() > 0;
        downX = lastX = x; downY = lastY = y; downTime = time;
        moved = multi = multiEnded = false; multiMode = 0; wheel = 0;
        singleAllowed = true; multiTap = false;
        if (!trackpad && active) {
            int[] point = viewport.point(x, y, true);
            // Keep the touch sequence alive for a LOCAL pinch from a black
            // margin, without making that margin a remote click/scroll target.
            singleAllowed = point != null;
            if (singleAllowed) { cursorX = point[0]; cursorY = point[1]; movePointer(); }
        }
    }

    void move(float x, float y) {
        if (!active || multi || !singleAllowed || (x == lastX && y == lastY)) return;
        boolean crossed = Math.hypot(x - downX, y - downY) > slop;
        boolean started = crossed && !moved && !dragging && !lockedDrag;
        if (started && !trackpad) beginDrag();
        moved |= crossed;
        if (moved || dragging || lockedDrag) {
            if (trackpad) {
                // Slop distinguishes taps from swipes. Once a swipe is known,
                // include its initial samples regardless of the touch report rate.
                cursorX += (x - (started ? downX : lastX)) / viewport.scale();
                cursorY += (y - (started ? downY : lastY)) / viewport.scale();
            } else {
                int[] point = viewport.point(x, y, false);
                if (point != null) { cursorX = point[0]; cursorY = point[1]; }
            }
            cursorX = AndroidViewerViewport.clamp(cursorX, 0, viewport.frameWidth - 1);
            cursorY = AndroidViewerViewport.clamp(cursorY, 0, viewport.frameHeight - 1);
            // Only relative motion needs to chase the cursor. Moving the
            // viewport under a direct touch changes its target on every sample.
            if (trackpad) viewport.reveal(cursorX, cursorY);
            movePointer();
        }
        lastX = x; lastY = y;
    }

    boolean longPress() {
        if (!active || !singleAllowed || moved || multi || lockedDrag) return false;
        beginDrag(); return true;
    }

    void secondDown(float centerX, float centerY, float span) {
        if (!active) return;
        // Once a two-finger sequence has started, replacing a lifted finger is
        // not a fresh tap. Keep its scroll/pinch decision until all fingers lift.
        if (multi) {
            multiTap = false;
            if (!multiEnded) return;
            // Re-anchor a replacement finger, preserving the chosen intent.
            // Its new position/span must not become a jump or a fresh click.
            multiEnded = false; wheel = 0;
            downX = lastX = centerX; downY = lastY = scrollY = centerY;
            firstSpan = lastSpan = Math.max(1, span);
            return;
        }
        multiTap = singleAllowed && !moved && !dragging && !lockedDrag;
        releaseDrag();
        if (lockedDrag) toggleDrag();
        multi = true; multiMode = 0;
        downX = lastX = centerX; downY = lastY = scrollY = centerY;
        firstSpan = lastSpan = Math.max(1, span);
    }

    void multiMove(float x, float y, float span) {
        if (!active || !multi || multiEnded) return;
        float distance = (float) Math.hypot(x - downX, y - downY);
        if (multiMode == 0) {
            float spanChange = Math.abs(span - firstSpan);
            float vertical = Math.abs(y - downY), horizontal = Math.abs(x - downX);
            if (distance > slop || spanChange > slop) multiTap = false;
            // Two fingers rarely travel at exactly the same speed. Require a
            // deliberate spread/squeeze, not normal scroll span wobble, to zoom.
            if (spanChange > Math.max(Math.max(slop * 3, firstSpan * .12f), distance * 1.6f)) multiMode = 2;
            else if (vertical > slop && vertical >= horizontal && spanChange < Math.max(slop * 3, vertical * 1.6f)) {
                multiMode = 1;
                if (!trackpad && singleAllowed) {
                    int[] point = viewport.point(downX, downY, true);
                    singleAllowed = point != null;
                    if (point != null) { cursorX = point[0]; cursorY = point[1]; }
                }
            }
            // Until intent is known, retain the original span/centroid. Updating
            // lastSpan on every tiny movement loses the beginning of a pinch.
            if (multiMode == 0) return;
        }
        if (multiMode == 2) {
            viewport.zoomAt(span / Math.max(1, lastSpan), lastX, lastY);
            viewport.pan(x - lastX, y - lastY);
        } else if (multiMode == 1 && singleAllowed) {
            // A small positional dead band ignores finger jitter without a
            // time-based filter or extra latency. Reversal discards old residue.
            float delta = y - scrollY;
            if (Math.abs(delta) > scrollSlop) {
                delta -= Math.copySign(scrollSlop, delta);
                scrollY += delta;
                if (wheel * delta < 0) wheel = 0;
                wheel += delta;
            }
            int steps = (int) (wheel / wheelStep);
            if (steps != 0) {
                steps = Math.max(-6, Math.min(6, steps));
                emit(RemoteDeskProtocol.INPUT_MOUSE_WHEEL, RemoteDeskProtocol.MOUSE_NONE,
                     steps * 120);
                wheel -= steps * wheelStep;
            }
        }
        lastX = x; lastY = y; lastSpan = Math.max(1, span);
    }

    void pointerUp() { if (multi) multiEnded = true; }

    void pointerUp(float x, float y, float span) {
        // The lift event can contain the entire displacement of a quick
        // scroll. Consume it before deciding whether this was a right click.
        if (x != lastX || y != lastY || span != lastSpan) multiMove(x, y, span);
        pointerUp();
    }

    void up(float x, float y, long time) {
        if (!active) return;
        if (!multi && (x != lastX || y != lastY)) move(x, y);
        if (multi) {
            if (multiTap && multiMode == 0 && time - downTime < 350) click(RemoteDeskProtocol.MOUSE_RIGHT);
        } else if (dragging) {
            releaseDrag();
        } else if (singleAllowed && !moved && !lockedDrag && time - downTime < 500) {
            click(RemoteDeskProtocol.MOUSE_LEFT);
        }
        active = false;
    }

    void click(int button) {
        if (lockedDrag) toggleDrag();
        emit(RemoteDeskProtocol.INPUT_MOUSE_DOWN, button, 0);
        emit(RemoteDeskProtocol.INPUT_MOUSE_UP, button, 0);
    }

    void toggleDrag() {
        releaseDrag(); lockedDrag = !lockedDrag;
        emit(lockedDrag ? RemoteDeskProtocol.INPUT_MOUSE_DOWN : RemoteDeskProtocol.INPUT_MOUSE_UP,
             RemoteDeskProtocol.MOUSE_LEFT, 0);
    }

    void cancel() { cancelTouch(); if (lockedDrag) toggleDrag(); }
    private void cancelTouch() { releaseDrag(); active = false; }
    private void beginDrag() { if (!dragging) { dragging = true; emit(RemoteDeskProtocol.INPUT_MOUSE_DOWN, RemoteDeskProtocol.MOUSE_LEFT, 0); } }
    private void releaseDrag() { if (dragging) { dragging = false; emit(RemoteDeskProtocol.INPUT_MOUSE_UP, RemoteDeskProtocol.MOUSE_LEFT, 0); } }
    private void movePointer() { emit(RemoteDeskProtocol.INPUT_MOUSE_MOVE, RemoteDeskProtocol.MOUSE_NONE, 0); }
    private void emit(int kind, int button, int data) { sink.send(kind, button, Math.round(cursorX), Math.round(cursorY), data); }
}
