package com.remotedesk.agent;

import android.app.Activity;
import android.app.AlertDialog;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.BitmapRegionDecoder;
import android.graphics.drawable.ColorDrawable;
import android.view.Gravity;
import android.view.View;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;
import java.io.IOException;
import java.util.function.BooleanSupplier;

/** One explicit preview on the current SSH connection. Pixels stay outside the WebView. */
final class AndroidCodexImagePreview {
    private final Activity activity;
    private AlertDialog dialog;
    private Thread reader;
    private AndroidCodexImageView displayed;

    AndroidCodexImagePreview(Activity activity) { this.activity = activity; }

    void linkLost() {
        // Only completed previews are independent of the SSH connection.
        if (displayed == null) close();
    }

    private void release() {
        if (reader != null) reader.interrupt();
        reader = null;
        if (displayed != null) displayed.release();
        displayed = null;
        dialog = null;
    }

    void close() {
        AlertDialog active = dialog;
        release();
        if (active != null) active.dismiss();
    }

    void confirm(String host, String requested, AndroidSshConnection owner, BooleanSupplier current) {
        if (dialog != null) return;
        String path = AndroidCodexImageFile.normalize(requested);
        if (path == null) {
            Toast.makeText(activity, "无法预览此路径。仅支持远端普通图片文件。", Toast.LENGTH_LONG).show();
            return;
        }
        AlertDialog prompt = new AlertDialog.Builder(activity).setTitle("查看远端图片")
            .setMessage(activity.getString(R.string.ssh_codex_image_confirm, host, path))
            .setNegativeButton("取消", null).setPositiveButton("读取并预览", null).create();
        dialog = prompt;
        prompt.setOnDismissListener(d -> {
            if (dialog == prompt) release();
        });
        prompt.getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        prompt.show();
        Button accept = prompt.getButton(AlertDialog.BUTTON_POSITIVE);
        accept.setFilterTouchesWhenObscured(true);
        accept.setOnClickListener(v -> {
            if (dialog != prompt || reader != null || !current.getAsBoolean()) return;
            accept.setOnClickListener(null);
            accept.setVisibility(View.GONE);
            prompt.setTitle("正在读取图片…");
            prompt.setMessage(path);
            reader = new Thread(() -> {
                try {
                    byte[] data = owner.readCodexImage(path);
                    if (Thread.currentThread().isInterrupted()) return;
                    Preview preview = decode(data);
                    activity.runOnUiThread(() -> {
                        if (dialog == prompt && prompt.isShowing() && current.getAsBoolean() &&
                                !activity.isFinishing() && !activity.isDestroyed())
                            display(prompt, preview, path.substring(path.lastIndexOf('/') + 1));
                        else {
                            preview.bitmap.recycle();
                            if (preview.decoder != null) preview.decoder.recycle();
                        }
                    });
                } catch (IOException | RuntimeException | OutOfMemoryError error) {
                    activity.runOnUiThread(() -> {
                        if (dialog != prompt || !current.getAsBoolean()) return;
                        prompt.setTitle("无法预览图片");
                        prompt.setMessage(error instanceof IOException ? error.getMessage() : "图片过大或无法解码。");
                        prompt.getButton(AlertDialog.BUTTON_NEGATIVE).setText(R.string.ssh_codex_image_close);
                    });
                }
            }, "RemoteDesk-image-preview");
            reader.start();
        });
    }

    private record Preview(Bitmap bitmap, int width, int height, int sample, BitmapRegionDecoder decoder) { }

    static int sampleSize(int w, int h) throws IOException {
        if (w <= 0 || h <= 0 || w > 16384 || h > 16384 || (long)w * h > 64L * 1024 * 1024)
            throw new IOException("图片尺寸过大或文件损坏。");
        int sample = 1;
        while ((long)w * h > 8L * 1024 * 1024 || Math.max(w, h) > 4096) {
            // Some decoders round odd dimensions up.
            w = (w + 1) / 2;
            h = (h + 1) / 2;
            sample *= 2;
        }
        return sample;
    }

    private static Preview decode(byte[] data) throws IOException {
        BitmapFactory.Options options = new BitmapFactory.Options();
        options.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(data, 0, data.length, options);
        int w = options.outWidth, h = options.outHeight;
        options.inJustDecodeBounds = false;
        options.inSampleSize = sampleSize(w, h);
        Bitmap result = BitmapFactory.decodeByteArray(data, 0, data.length, options);
        if (result == null) throw new IOException("无法解码此图片。");
        BitmapRegionDecoder decoder = null;
        if (options.inSampleSize > 1 && !"image/gif".equals(options.outMimeType)) {
            // The decoder retains the compressed source in memory for this dialog only.
            try {
                decoder = regionDecoder(data);
                if (decoder != null && (decoder.getWidth() != w || decoder.getHeight() != h)) {
                    decoder.recycle();
                    decoder = null;
                }
            } catch (IOException | RuntimeException | OutOfMemoryError unavailable) {
                // Unsupported formats and low-memory devices keep the sampled preview.
                decoder = null;
            }
        }
        return new Preview(result, w, h, options.inSampleSize, decoder);
    }

    @SuppressWarnings("deprecation")
    private static BitmapRegionDecoder regionDecoder(byte[] data) throws IOException {
        if (android.os.Build.VERSION.SDK_INT >= 31) return BitmapRegionDecoder.newInstance(data, 0, data.length);
        return BitmapRegionDecoder.newInstance(data, 0, data.length, false);
    }

    private void display(AlertDialog prompt, Preview preview, String fileName) {
        reader = null;
        LinearLayout layout = new LinearLayout(activity);
        layout.setOrientation(LinearLayout.VERTICAL);
        layout.setOnApplyWindowInsetsListener((v, insets) -> {
            AndroidDisplay.SafeInsets safe = AndroidDisplay.safeInsets(insets, true);
            v.setPadding(safe.left, safe.top, safe.right, safe.bottom);
            return insets;
        });
        Bitmap bitmap = preview.bitmap;
        int w = bitmap.getWidth(), h = bitmap.getHeight();
        String dimensions = w == preview.width && h == preview.height
            ? activity.getString(R.string.ssh_codex_image_dimensions, w, h)
            : activity.getString(R.string.ssh_codex_image_sampled, w, h, preview.width, preview.height);
        TextView size = AndroidUiTheme.createSectionSubtitle(activity, dimensions);
        size.setGravity(Gravity.CENTER);
        size.setMaxLines(2);
        String detail = activity.getString(R.string.ssh_codex_image_detail, preview.width, preview.height);
        AndroidCodexImageView image = new AndroidCodexImageView(activity, bitmap, preview.decoder,
            preview.sample, original -> size.setText(original ? detail : dimensions));
        displayed = image;
        image.setContentDescription(fileName);
        layout.addView(image, new LinearLayout.LayoutParams(-1, 0, 1));
        layout.addView(size);
        LinearLayout bar = new LinearLayout(activity);
        addButton(bar, R.string.ssh_codex_image_pixels, v -> image.originalSize());
        addButton(bar, R.string.ssh_codex_image_fit, v -> image.fit());
        addButton(bar, R.string.ssh_codex_image_close, v -> prompt.dismiss());
        layout.addView(bar);
        prompt.getWindow().setBackgroundDrawable(new ColorDrawable(AndroidUiTheme.SURFACE));
        prompt.setContentView(layout);
        prompt.getWindow().setLayout(-1, -1);
    }

    private void addButton(LinearLayout bar, int label, View.OnClickListener action) {
        Button button = new Button(activity);
        AndroidUiTheme.styleButton(activity, button, AndroidUiTheme.ButtonRole.SECONDARY);
        button.setText(label);
        button.setOnClickListener(action);
        bar.addView(button, new LinearLayout.LayoutParams(0, -2, 1));
    }
}
