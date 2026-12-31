package com.remotedesk.agent;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.webkit.ValueCallback;
import android.webkit.JavascriptInterface;
import android.webkit.JsResult;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.security.SecureRandom;
import java.util.Base64;
import java.util.Iterator;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;
import org.json.JSONTokener;

final class AndroidCodexView {
    static final int IMAGE_REQUEST = 7102;
    private ValueCallback<Uri[]> imageSelection;
    private AlertDialog confirmation;
    private final AndroidCodexImagePreview preview;
    private volatile JsResult confirmationResult;
    private static final String ORIGIN = "https://codex.remotedesk.invalid/";
    final WebView web;
    private final Activity activity;
    private final Callbacks callbacks;
    private final JSONObject methods;
    private final SecureRandom random = new SecureRandom();
    private boolean pageReady, initialized;
    private String label;
    private volatile boolean closed;
    private volatile String activeAccept;
    private boolean receivedTransport;
    private volatile boolean stdio;

    interface Callbacks {
        boolean send(byte[] bytes);
        AndroidSshConnection imageConnection();
        void initialized();
        void transportLost();
        void ack(int sequence);
        void close(String message);
    }

    private static String asset(Context context, String name) throws IOException {
        try (InputStream input = context.getAssets().open("codex/" + name);
             ByteArrayOutputStream data = new ByteArrayOutputStream()) {
            byte[] block = new byte[4096];
            int n;
            while ((n = input.read(block)) != -1) data.write(block, 0, n);
            return data.toString("UTF-8").replace("\r\n", "\n");
        }
    }

    static String command(Context context, String banner) throws IOException {
        if (banner != null && banner.toLowerCase(java.util.Locale.ROOT).contains("windows")) {
            StringBuilder script = new StringBuilder();
            for (String line : asset(context, "launch-windows.ps1").split("\n")) {
                line = line.trim();
                if (!line.isEmpty() && !line.startsWith("#")) script.append(line).append('\n');
            }
            String encoded = Base64.getEncoder().encodeToString(script.toString().getBytes(StandardCharsets.UTF_16LE));
            return "powershell.exe -NoProfile -NonInteractive -EncodedCommand " + encoded;
        }
        return "sh -c '" + asset(context, "launch-linux.sh").replace("'", "'\\''") + "'";
    }

    @android.annotation.SuppressLint("SetJavaScriptEnabled") // Packaged assets from one intercepted origin.
    AndroidCodexView(Activity activity, Callbacks callbacks) throws IOException, JSONException {
        this.activity = activity;
        this.callbacks = callbacks;
        preview = new AndroidCodexImagePreview(activity);
        methods = new JSONObject(asset(activity, "protocol.json"));
        web = new WebView(activity);
        web.setSaveEnabled(false);
        WebSettings settings = web.getSettings();
        // The panel and its renderer must always come from the same APK.
        settings.setCacheMode(WebSettings.LOAD_NO_CACHE);
        settings.setJavaScriptEnabled(true);
        settings.setAllowContentAccess(false);
        settings.setAllowFileAccess(false);
        settings.setBlockNetworkLoads(true);
        settings.setDomStorageEnabled(false);
        settings.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
        web.addJavascriptInterface(new Bridge(), "RemoteCodex");
        web.setWebViewClient(new WebViewClient() {
            @Override public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) { return true; }
            @Override public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest req) {
                String url = req.getUrl().toString();
                if (url.startsWith(ORIGIN)) {
                    String file = url.substring(ORIGIN.length());
                    String mime = switch (file) { case "index.html" -> "text/html"; case "style.css" -> "text/css";
                        case "app.js", "wire.js", "images.js", "quota.js", "questions.js", "markdown-it.min.js", "markdown.js",
                                "prism.min.js", "syntax-worker.js" -> "application/javascript";
                        default -> null; };
                    if (mime != null) try { return new WebResourceResponse(mime, "utf-8", activity.getAssets().open("codex/" + file)); }
                    catch (IOException ignored) { }
                }
                return new WebResourceResponse("text/plain", "utf-8", new ByteArrayInputStream(new byte[0]));
            }
            @Override public boolean onRenderProcessGone(WebView view, android.webkit.RenderProcessGoneDetail detail) {
                if (!closed) callbacks.close("Codex 面板已关闭，请重新连接。");
                return true;
            }
        });
        web.setWebChromeClient(new WebChromeClient() {
            @Override public boolean onShowFileChooser(WebView view, ValueCallback<Uri[]> callback, FileChooserParams params) {
                if (closed || !isTrustedPage(view) || imageSelection != null) {
                    callback.onReceiveValue(null);
                    return true;
                }
                imageSelection = callback;
                Intent picker = new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
                        .setType("image/*").putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
                        .putExtra(Intent.EXTRA_MIME_TYPES, new String[]{"image/png", "image/jpeg", "image/webp"});
                try { activity.startActivityForResult(picker, IMAGE_REQUEST); }
                catch (android.content.ActivityNotFoundException | SecurityException error) {
                    finishImageSelection(null);
                    android.widget.Toast.makeText(activity, "无法打开系统图片选择器。", android.widget.Toast.LENGTH_SHORT).show();
                }
                return true;
            }
            @Override public boolean onJsConfirm(WebView view, String url, String message, JsResult result) {
                if (closed || confirmation != null || activity.isFinishing() || activity.isDestroyed() ||
                        !(ORIGIN + "index.html").equals(url)) { result.cancel(); return true; }
                confirmationResult = result;
                confirmation = new AlertDialog.Builder(activity).setTitle("远端 Codex").setMessage(message)
                    .setPositiveButton("确认", (d,w) -> finishConfirmation(d, true))
                    .setNegativeButton("取消", null)
                    .setOnDismissListener(d -> finishConfirmation(d, false)).create();
                confirmation.show();
                return true;
            }
        });
        web.loadUrl(ORIGIN + "index.html");
        web.postDelayed(() -> { if (!closed && !pageReady) callbacks.close("Codex 面板加载失败，请检查 Android System WebView。"); }, 15000);
    }

    private static boolean isTrustedPage(WebView view) {
        return (ORIGIN + "index.html").equals(view.getUrl());
    }

    // A JavaScript confirm suspends the renderer, including codexOutput and its ACK.
    boolean waitingForConfirmation() { return confirmationResult != null; }

    private void finishConfirmation(android.content.DialogInterface dialog, boolean accepted) {
        if (dialog != confirmation || confirmationResult == null) return;
        JsResult result = confirmationResult;
        confirmation = null;
        confirmationResult = null;
        if (accepted) result.confirm(); else result.cancel();
    }

    private void cancelConfirmation() {
        AlertDialog dialog = confirmation;
        if (dialog == null) return;
        finishConfirmation(dialog, false);
        dialog.dismiss();
    }

    void finishImageSelection(Intent data) {
        ValueCallback<Uri[]> pending = imageSelection;
        if (pending == null) return;
        imageSelection = null;
        Uri[] uris = null;
        if (!closed && isTrustedPage(web) && data != null) {
            android.content.ClipData clip = data.getClipData();
            int count = clip == null ? 1 : clip.getItemCount();
            if (count > 4) android.widget.Toast.makeText(activity, "每条消息最多附 4 张图片。", android.widget.Toast.LENGTH_SHORT).show();
            else if (count > 0) {
                uris = new Uri[count];
                for (int i = 0; i < count; ++i) {
                    Uri uri = clip == null ? data.getData() : clip.getItemAt(i).getUri();
                    // Only the user-selected content grants from the system picker.
                    if (uri == null || !"content".equals(uri.getScheme()) ||
                            activity.checkUriPermission(uri, android.os.Process.myPid(), android.os.Process.myUid(),
                                    Intent.FLAG_GRANT_READ_URI_PERMISSION) != android.content.pm.PackageManager.PERMISSION_GRANTED) {
                        uris = null;
                        android.widget.Toast.makeText(activity, "无法读取图片，请重新选择。", android.widget.Toast.LENGTH_SHORT).show();
                        break;
                    }
                    uris[i] = uri;
                }
            }
        }
        pending.onReceiveValue(uris);
    }

    void connected(String label) { this.label = label; initialize(); }
    private synchronized void resetLink() {
        activeAccept = null;
        preview.linkLost();
        label = null;
        initialized = receivedTransport = stdio = false;
    }

    void reconnecting(int attempt, int limit) {
        resetLink();
        cancelConfirmation();
        if (!closed && pageReady)
            web.evaluateJavascript("codexReconnecting(" + attempt + "," + limit + ")", null);
    }

    void offline(String reason) {
        resetLink();
        cancelConfirmation();
        if (!closed && pageReady)
            web.evaluateJavascript("codexClosed(" + JSONObject.quote(reason) + ")", null);
    }

    private boolean current(String accept) { return !closed && accept != null && accept.equals(activeAccept); }
    private synchronized boolean sendCurrent(String accept, byte[] data) {
        // An upload may finish serialization on the JS bridge after SSH was replaced.
        return current(accept) && callbacks.send(data);
    }

    private void initialize() {
        if (!closed && pageReady && label != null && !initialized) {
            initialized = true;
            byte[] nonce = new byte[16];
            random.nextBytes(nonce);
            String key = Base64.getEncoder().encodeToString(nonce);
            String accept;
            try {
                byte[] challenge = (key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").getBytes(StandardCharsets.US_ASCII);
                accept = Base64.getEncoder().encodeToString(MessageDigest.getInstance("SHA-1").digest(challenge));
            } catch (NoSuchAlgorithmException unavailable) { throw new IllegalStateException(unavailable); }
            String handshake = "GET / HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + "Sec-WebSocket-Key: " + key + "\r\nSec-WebSocket-Version: 13\r\n\r\n";
            activeAccept = accept;
            web.evaluateJavascript("codexConnected(" + JSONObject.quote(label) + "," + JSONObject.quote(accept) + ")", ignored -> {
                if (current(accept) && !sendCurrent(accept, handshake.getBytes(StandardCharsets.US_ASCII)))
                    callbacks.transportLost();
            });
        }
    }

    private boolean sendFrame(int opcode, byte[] data, String accept) {
        int size = data.length;
        int extra = size < 126 ? 0 : size <= 65535 ? 2 : 8;
        ByteBuffer frame = ByteBuffer.allocate(6 + extra + size);
        frame.put((byte)(0x80 | opcode));
        frame.put((byte)(0x80 | (extra == 0 ? size : extra == 2 ? 126 : 127)));
        if (extra == 2) frame.putShort((short)size);
        if (extra == 8) frame.putLong(size);
        byte[] mask = new byte[4];
        random.nextBytes(mask);
        frame.put(mask);
        for (int i = 0; i < size; i++) frame.put((byte)(data[i] ^ mask[i % 4]));
        return sendCurrent(accept, frame.array());
    }

    void output(String encoded, int sequence) {
        if (closed || !initialized) return;
        if (!receivedTransport && !encoded.isEmpty()) {
            stdio = Base64.getDecoder().decode(encoded.substring(0, Math.min(4, encoded.length())))[0] == 'R';
            receivedTransport = true;
        }
        web.evaluateJavascript("codexOutput('" + encoded + "'," + sequence + "," + JSONObject.quote(activeAccept) + ")", null);
    }

    // Android's JSONObject collapses repeated names. Compare the number of
    // fields on the wire with the decoded envelope and its flat params.
    private static boolean uniqueQuotaFields(JSONTokener json, JSONObject object, boolean envelope) throws JSONException {
        if (json.nextClean() != '{') return false;
        if (object.length() == 0) return json.nextClean() == '}';
        for (int i = 0; i < object.length(); i++) {
            if (i != 0 && json.nextClean() != ',') return false;
            Object key = json.nextValue();
            if (json.nextClean() != ':') return false;
            if (envelope && "params".equals(key)) {
                if (!uniqueQuotaFields(json, object.getJSONObject("params"), false)) return false;
            } else json.nextValue();
        }
        return json.nextClean() == '}';
    }

    static boolean validQuotaRequest(String raw, JSONObject msg, JSONObject params) throws JSONException {
        Object id = msg.opt("id");
        if (msg.length() != 3 || !(id instanceof Integer || id instanceof Long) ||
            ((Number)id).longValue() <= 0 || ((Number)id).longValue() > 9007199254740991L) return false;
        JSONTokener json = new JSONTokener(raw);
        if (!uniqueQuotaFields(json, msg, true) || json.nextClean() != 0) return false;
        if ("account/rateLimits/read".equals(msg.opt("method"))) return params.length() == 0;
        if (!(params.opt("idempotencyKey") instanceof String key) ||
            !key.matches("(?i)[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}")) return false;
        if (!params.has("creditId")) return true;
        if (!(params.opt("creditId") instanceof String credit) || credit.length() > 512) return false;
        boolean visible = false;
        for (int i = 0; i < credit.length();) {
            int c = credit.codePointAt(i);
            // UTF-8 encoding would silently replace an unpaired surrogate.
            if (Character.isISOControl(c) || (c >= 0xd800 && c <= 0xdfff)) return false;
            if (!Character.isWhitespace(c) && !Character.isSpaceChar(c)) visible = true;
            i += Character.charCount(c);
        }
        return visible;
    }

    private final class Bridge {
        @JavascriptInterface public void dismissImagePreview(String accept) {
            activity.runOnUiThread(() -> {
                if (current(accept) && isTrustedPage(web)) preview.close();
            });
        }
        @JavascriptInterface public void previewImageFile(String path, String accept) {
            if (!current(accept) || path == null || path.length() > 4096) return;
            activity.runOnUiThread(() -> {
                if (!current(accept) || !isTrustedPage(web) || confirmation != null || imageSelection != null ||
                        activity.isFinishing() || activity.isDestroyed() || !web.hasWindowFocus()) return;
                AndroidSshConnection owner = callbacks.imageConnection();
                if (owner == null || !owner.isCodexSession()) return;
                preview.confirm(label, path, owner, () -> current(accept) && callbacks.imageConnection() == owner &&
                    isTrustedPage(web));
            });
        }
        @JavascriptInterface public void ready() { activity.runOnUiThread(() -> { if (!closed) { pageReady = true; initialize(); } }); }
        @JavascriptInterface public void ack(int sequence, String accept) { activity.runOnUiThread(() -> { if (current(accept)) callbacks.ack(sequence); }); }
        @JavascriptInterface public void close() { activity.runOnUiThread(() -> { if (!closed) callbacks.close("Codex 会话已断开。"); }); }
        @JavascriptInterface public boolean pong(String value, String accept) {
            if (!current(accept) || stdio || value == null || value.length() > 168) return false;
            try {
                byte[] data = Base64.getDecoder().decode(value);
                return data.length <= 125 && sendFrame(10, data, accept);
            } catch (IllegalArgumentException invalid) { return false; }
        }
        @JavascriptInterface public boolean send(String value, String accept) {
            if (!current(accept) || value == null || value.length() > AndroidCodexUpload.MAX_TURN) return false;
            try {
                JSONObject msg = new JSONObject(value);
                if (msg.has("method")) {
                    JSONArray allowed = methods.optJSONArray(msg.getString("method"));
                    JSONObject params = msg.optJSONObject("params");
                    if (allowed == null || params == null) return false;
                    for (Iterator<String> keys = params.keys(); keys.hasNext();) {
                        String key = keys.next(); boolean found = false;
                        for (int i=0; i<allowed.length(); i++) if (key.equals(allowed.optString(i))) { found = true; break; }
                        if (!found) return false;
                    }
                    if (msg.getString("method").startsWith("account/") && !validQuotaRequest(value, msg, params)) return false;
                } else if (!msg.has("id") || msg.has("result") == msg.has("error")) return false;
                byte[] bytes = msg.toString().getBytes(StandardCharsets.UTF_8);
                if (!AndroidCodexUpload.valid(msg, bytes.length)) return false;
                boolean sent = stdio ? sendCurrent(accept, ByteBuffer.allocate(bytes.length + 1).put(bytes).put((byte)'\n').array())
                    : sendFrame(1, bytes, accept);
                if (sent && "initialized".equals(msg.optString("method")))
                    activity.runOnUiThread(() -> { if (current(accept)) callbacks.initialized(); });
                return sent;
            } catch (JSONException invalid) { return false; }
        }
    }

    void destroy() {
        closed = true;
        preview.close();
        resetLink();
        cancelConfirmation();
        finishImageSelection(null);
        web.removeJavascriptInterface("RemoteCodex");
        if (web.getParent() instanceof android.view.ViewGroup parent) parent.removeView(web);
        web.destroy();
    }
}
