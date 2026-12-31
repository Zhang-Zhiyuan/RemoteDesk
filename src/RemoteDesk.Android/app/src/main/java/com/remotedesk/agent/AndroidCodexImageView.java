package com.remotedesk.agent;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.BitmapRegionDecoder;
import android.graphics.Canvas;
import android.graphics.Matrix;
import android.graphics.Paint;
import android.graphics.Rect;
import android.graphics.RectF;
import android.os.Handler;
import android.os.Looper;
import android.view.GestureDetector;
import android.view.MotionEvent;
import android.view.ScaleGestureDetector;
import android.widget.ImageView;
import java.util.function.Consumer;

/** Pan and magnify the already decoded preview, without another remote read. */
@android.annotation.SuppressLint("ViewConstructor") // Created only with a decoded bitmap, never inflated.
final class AndroidCodexImageView extends ImageView {
    private final AndroidViewerViewport viewport = AndroidViewerViewport.forImage();
    private final Matrix transform = new Matrix();
    private final GestureDetector gestures;
    private final ScaleGestureDetector pinch;
    private float tapX = Float.NaN, tapY;
    private final int width, height, previewSample;
    private final Paint detailPaint = new Paint(Paint.FILTER_BITMAP_FLAG);
    private final RectF target = new RectF();
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final Runnable refresh = this::decodeVisible;
    private final Consumer<Boolean> onDetail;
    private BitmapRegionDecoder decoder;
    private AndroidCodexImageRegion loaded, visible;
    private Bitmap detail;
    private boolean decoding, showingOriginal;

    AndroidCodexImageView(Context context, Bitmap bitmap, BitmapRegionDecoder decoder,
                          int previewSample, Consumer<Boolean> onDetail) {
        super(context);
        this.decoder = decoder;
        this.previewSample = previewSample;
        this.onDetail = onDetail;
        width = decoder != null ? decoder.getWidth() : bitmap.getWidth();
        height = decoder != null ? decoder.getHeight() : bitmap.getHeight();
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
        viewport.geometry(w, h, width, height);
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
        // A decoder can round a sampled odd dimension in either direction.
        transform.setScale(scale * width / getDrawable().getIntrinsicWidth(),
            scale * height / getDrawable().getIntrinsicHeight());
        transform.postTranslate(Math.round(viewport.left()), Math.round(viewport.top()));
        setImageMatrix(transform);
        if (decoder == null) return;
        visible = AndroidCodexImageRegion.visible(viewport, previewSample);
        ui.removeCallbacks(refresh);
        if (visible == null) {
            loaded = null;
            detail = null;
        } else if (!decoding && !hasDetail()) {
            // Keep the preview responsive while a pinch or drag is in progress.
            ui.postDelayed(refresh, 90);
        }
        updateLabel();
    }

    private boolean hasDetail() { return loaded != null && loaded.covers(visible); }

    private void updateLabel() {
        boolean original = hasDetail() && loaded.sample() == 1;
        if (original != showingOriginal) {
            showingOriginal = original;
            onDetail.accept(original);
        }
    }

    private void decodeVisible() {
        BitmapRegionDecoder source = decoder;
        AndroidCodexImageRegion region = visible;
        if (source == null || region == null || decoding || hasDetail()) return;
        decoding = true;
        AndroidRelay.thread("ImageDetail", () -> {
            Bitmap result;
            try {
                BitmapFactory.Options options = new BitmapFactory.Options();
                options.inSampleSize = region.sample();
                result = source.decodeRegion(new Rect(region.left(), region.top(), region.right(), region.bottom()), options);
            } catch (RuntimeException | OutOfMemoryError failed) {
                result = null;
            }
            Bitmap crop = result;
            ui.post(() -> {
                decoding = false;
                if (decoder != source || crop == null) {
                    if (crop != null) crop.recycle();
                    if (decoder == source) {
                        release();
                        updateLabel();
                        invalidate();
                    } else source.recycle();
                    return;
                }
                if (region.covers(visible)) {
                    detail = crop;
                    loaded = region;
                    updateLabel();
                    invalidate();
                } else {
                    crop.recycle();
                    // Keep at most one decode in flight. Only the last viewport matters.
                    if (visible != null && !hasDetail()) ui.postDelayed(refresh, 90);
                }
            });
        }).start();
    }

    @Override protected void onDraw(Canvas canvas) {
        if (!hasDetail()) {
            super.onDraw(canvas);
            return;
        }
        float x = Math.round(viewport.left()), y = Math.round(viewport.top()), scale = viewport.scale();
        target.set(x + loaded.left() * scale, y + loaded.top() * scale,
                   x + loaded.right() * scale, y + loaded.bottom() * scale);
        // Draw only one layer, including when the original has transparent pixels.
        canvas.drawBitmap(detail, null, target, detailPaint);
    }

    void release() {
        ui.removeCallbacks(refresh);
        if (decoder != null && !decoding) decoder.recycle();
        decoder = null;
        visible = loaded = null;
        detail = null;
    }
}
