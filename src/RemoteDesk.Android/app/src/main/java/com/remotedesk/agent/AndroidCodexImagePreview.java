package com.remotedesk.agent;

import android.app.Activity;
import android.app.AlertDialog;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.view.Gravity;
import android.view.ViewGroup;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.HorizontalScrollView;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;
import java.io.IOException;
import java.util.function.BooleanSupplier;

/** One explicit preview on the current SSH connection. Pixels stay outside the WebView. */
final class AndroidCodexImagePreview {
    private final Activity activity;
    private AlertDialog dialog;
    private Thread reader;

    AndroidCodexImagePreview(Activity activity) { this.activity = activity; }

    void close() {
        if (reader != null) reader.interrupt();
        reader = null;
        if (dialog != null) dialog.dismiss();
        dialog = null;
    }

    void confirm(String host, String requested, AndroidSshConnection owner, BooleanSupplier current) {
        if (dialog != null) return;
        String path = AndroidCodexImageFile.normalize(requested);
        if (path == null) {
            Toast.makeText(activity, "无法预览此路径。仅支持远端普通图片文件。", Toast.LENGTH_LONG).show();
            return;
        }
        AlertDialog prompt = new AlertDialog.Builder(activity).setTitle("查看远端图片")
            .setMessage(host + "\n\n" + path + "\n\n将通过当前 SSH 连接读取这一个文件（最多 8 MB）。请核对路径。")
            .setNegativeButton("取消", null).setPositiveButton("读取并预览", null).create();
        dialog = prompt;
        prompt.setOnDismissListener(d -> {
            if (dialog != prompt) return;
            dialog = null;
            if (reader != null) reader.interrupt();
            reader = null;
        });
        prompt.getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        prompt.show();
        Button accept = prompt.getButton(AlertDialog.BUTTON_POSITIVE);
        accept.setFilterTouchesWhenObscured(true);
        accept.setOnClickListener(v -> {
            if (dialog != prompt || reader != null || !current.getAsBoolean()) return;
            accept.setVisibility(android.view.View.GONE);
            prompt.setTitle("正在读取图片…");
            prompt.setMessage(path);
            reader = new Thread(() -> {
                try {
                    byte[] data = owner.readCodexImage(path);
                    if (Thread.currentThread().isInterrupted()) return;
                    Bitmap bitmap = decode(data);
                    activity.runOnUiThread(() -> {
                        if (dialog == prompt && current.getAsBoolean() && !activity.isFinishing() && !activity.isDestroyed())
                            display(prompt, bitmap, path.substring(path.lastIndexOf('/') + 1));
                        else bitmap.recycle();
                    });
                } catch (IOException | RuntimeException | OutOfMemoryError error) {
                    activity.runOnUiThread(() -> {
                        if (dialog != prompt || !current.getAsBoolean()) return;
                        prompt.setTitle("无法预览图片");
                        prompt.setMessage(error instanceof IOException ? error.getMessage() : "图片过大或无法解码。");
                        prompt.getButton(AlertDialog.BUTTON_NEGATIVE).setText("关闭");
                    });
                }
            }, "RemoteDesk-image-preview");
            reader.start();
        });
    }

    private static Bitmap decode(byte[] data) throws IOException {
        BitmapFactory.Options options = new BitmapFactory.Options();
        options.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(data, 0, data.length, options);
        int w = options.outWidth, h = options.outHeight;
        if (w <= 0 || h <= 0 || w > 16384 || h > 16384 || (long)w * h > 64L * 1024 * 1024)
            throw new IOException("图片尺寸过大或文件损坏。");
        options.inJustDecodeBounds = false;
        options.inSampleSize = 1;
        while ((long) w * h / options.inSampleSize / options.inSampleSize > 8L * 1024 * 1024 ||
                Math.max(w, h) / options.inSampleSize > 4096) options.inSampleSize *= 2;
        Bitmap result = BitmapFactory.decodeByteArray(data, 0, data.length, options);
        if (result == null) throw new IOException("无法解码此图片。");
        return result;
    }

    private void display(AlertDialog prompt, Bitmap bitmap, String fileName) {
        LinearLayout layout = new LinearLayout(activity);
        layout.setOrientation(LinearLayout.VERTICAL);
        FrameLayout canvas = new FrameLayout(activity);
        ImageView image = new ImageView(activity);
        image.setContentDescription(fileName);
        image.setImageBitmap(bitmap);
        image.setScaleType(ImageView.ScaleType.FIT_CENTER);
        canvas.addView(image);
        layout.addView(canvas, new LinearLayout.LayoutParams(-1, 0, 1));
        LinearLayout bar = new LinearLayout(activity);
        bar.setGravity(Gravity.CENTER_VERTICAL);
        TextView size = new TextView(activity);
        size.setGravity(Gravity.CENTER);
        size.setText(bitmap.getWidth() + " × " + bitmap.getHeight());
        bar.addView(size, new LinearLayout.LayoutParams(0, -2, 1));
        Button zoom = new Button(activity);
        zoom.setText("1:1 查看");
        zoom.setOnClickListener(v -> {
            boolean fit = image.getParent() == canvas;
            ((ViewGroup)image.getParent()).removeView(image);
            canvas.removeAllViews();
            if (fit) {
                ScrollView vertical = new ScrollView(activity);
                HorizontalScrollView horizontal = new HorizontalScrollView(activity);
                horizontal.addView(image, new FrameLayout.LayoutParams(bitmap.getWidth(), bitmap.getHeight()));
                vertical.addView(horizontal);
                canvas.addView(vertical);
            } else canvas.addView(image, new FrameLayout.LayoutParams(-1, -1));
            zoom.setText(fit ? "适应窗口" : "1:1 查看");
        });
        bar.addView(zoom);
        Button done = new Button(activity);
        done.setText("关闭");
        done.setOnClickListener(v -> prompt.dismiss());
        bar.addView(done);
        layout.addView(bar);
        prompt.setContentView(layout);
        prompt.getWindow().setLayout(-1, -1);
    }
}
