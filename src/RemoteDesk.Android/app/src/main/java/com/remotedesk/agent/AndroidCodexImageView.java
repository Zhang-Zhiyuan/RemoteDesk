package com.remotedesk.agent;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Matrix;
import android.view.GestureDetector;
import android.view.MotionEvent;
import android.view.ScaleGestureDetector;
import android.widget.ImageView;

/** Pan and magnify the already decoded preview, without another remote read. */
@android.annotation.SuppressLint("ViewConstructor") // Created only with a decoded bitmap, never inflated.
final class AndroidCodexImageView extends ImageView {
    private final AndroidViewerViewport viewport = new AndroidViewerViewport();
    private final Matrix transform = new Matrix();
    private final GestureDetector gestures;
    private final ScaleGestureDetector pinch;
    private float tapX = Float.NaN, tapY;

    AndroidCodexImageView(Context context, Bitmap bitmap) {
        super(context);
        setScaleType(ScaleType.MATRIX);
        bitmap.setDensity(Bitmap.DENSITY_NONE);
        setImageBitmap(bitmap);
        setClickable(true);
        gestures = new GestureDetector(context, new GestureDetector.SimpleOnGestureListener() {
            @Override public boolean onDown(MotionEvent down) { return true; }

            @Override public boolean onScroll(MotionEvent down, MotionEvent move, float dx, float dy) {
                viewport.pan(-dx, -dy);
                return true;
            }

            @Override public boolean onDoubleTap(MotionEvent down) {
                tapX = down.getX();
                tapY = down.getY();
                return true;
            }
        });
        gestures.setIsLongpressEnabled(false);
        pinch = new ScaleGestureDetector(context, new ScaleGestureDetector.SimpleOnScaleGestureListener() {
            @Override public boolean onScale(ScaleGestureDetector detector) {
                viewport.zoomAt(detector.getScaleFactor(), detector.getFocusX(), detector.getFocusY());
                return true;
            }
        });
        pinch.setQuickScaleEnabled(false);
    }

    @Override protected void onSizeChanged(int w, int h, int oldWidth, int oldHeight) {
        super.onSizeChanged(w, h, oldWidth, oldHeight);
        viewport.geometry(w, h, getDrawable().getIntrinsicWidth(), getDrawable().getIntrinsicHeight());
        render();
    }

    @Override public boolean onTouchEvent(MotionEvent event) {
        // GestureDetector tracks the finger centroid, including pointer changes.
        gestures.onTouchEvent(event);
        pinch.onTouchEvent(event);
        if (!Float.isNaN(tapX)) {
            performClick();
            tapX = Float.NaN;
        } else render();
        return true;
    }

    @Override public boolean performClick() {
        super.performClick();
        if (Float.isNaN(tapX)) toggleZoom(viewport, getWidth() / 2f, getHeight() / 2f);
        else toggleZoom(viewport, tapX, tapY);
        render();
        return true;
    }

    static void toggleZoom(AndroidViewerViewport view, float x, float y) {
        if (Math.abs(view.zoom - 1f) > .0001f) view.reset();
        else if (view.canZoomIn()) view.zoomAt(Math.max(2f, 1f / view.scale()), x, y);
        else view.originalSize();
    }

    void fit() { viewport.reset(); render(); }
    void originalSize() { viewport.originalSize(); render(); }

    private void render() {
        float scale = viewport.scale();
        if (scale <= 0) return;
        transform.setScale(scale, scale);
        transform.postTranslate(Math.round(viewport.left()), Math.round(viewport.top()));
        setImageMatrix(transform);
    }
}
