package com.remotedesk.agent;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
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
import java.nio.charset.StandardCharsets;
import java.util.Base64;
import java.util.Iterator;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

final class AndroidCodexView {
    private static final String ORIGIN = "https://codex.remotedesk.invalid/";
    final WebView web;
    private final Activity activity;
    private final Callbacks callbacks;
    private final JSONObject methods;
    private boolean pageReady, initialized;
    private String label;
    private volatile boolean closed;

    interface Callbacks {
        boolean send(byte[] bytes);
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
            String encoded = Base64.getEncoder().encodeToString(asset(context, "launch-windows.ps1").getBytes(StandardCharsets.UTF_16LE));
            return "powershell.exe -NoProfile -NonInteractive -EncodedCommand " + encoded;
        }
        return "sh -c '" + asset(context, "launch-linux.sh").replace("'", "'\\''") + "'";
    }

    @android.annotation.SuppressLint("SetJavaScriptEnabled") // Packaged assets from one intercepted origin.
    AndroidCodexView(Activity activity, Callbacks callbacks) throws IOException, JSONException {
        this.activity = activity;
        this.callbacks = callbacks;
        methods = new JSONObject(asset(activity, "protocol.json"));
        web = new WebView(activity);
        web.setSaveEnabled(false);
        WebSettings settings = web.getSettings();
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
                        case "app.js" -> "application/javascript"; default -> null; };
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
            @Override public boolean onJsConfirm(WebView view, String url, String message, JsResult result) {
                if (closed || !url.equals(ORIGIN + "index.html")) { result.cancel(); return true; }
                new AlertDialog.Builder(activity).setTitle("远端 Codex").setMessage(message)
                    .setPositiveButton("确认", (d,w) -> result.confirm()).setNegativeButton("取消", (d,w) -> result.cancel())
                    .setOnCancelListener(d -> result.cancel()).show();
                return true;
            }
        });
        web.loadUrl(ORIGIN + "index.html");
        web.postDelayed(() -> { if (!closed && !pageReady) callbacks.close("Codex 面板加载失败，请检查 Android System WebView。"); }, 15000);
    }

    void connected(String label) { this.label = label; initialize(); }
    private void initialize() {
        if (!closed && pageReady && label != null && !initialized) {
            initialized = true;
            web.evaluateJavascript("codexConnected(" + JSONObject.quote(label) + ")", null);
        }
    }

    void output(String encoded, int sequence) {
        if (!closed && initialized) web.evaluateJavascript("codexOutput('" + encoded + "'," + sequence + ")", null);
    }

    private final class Bridge {
        @JavascriptInterface public void ready() { activity.runOnUiThread(() -> { if (!closed) { pageReady = true; initialize(); } }); }
        @JavascriptInterface public void ack(int sequence) { activity.runOnUiThread(() -> { if (!closed) callbacks.ack(sequence); }); }
        @JavascriptInterface public void close() { activity.runOnUiThread(() -> { if (!closed) callbacks.close("Codex 会话已断开。"); }); }
        @JavascriptInterface public boolean send(String value) {
            if (closed || value == null || value.length() > 262144) return false;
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
                } else if (!msg.has("id") || msg.has("result") == msg.has("error")) return false;
                byte[] bytes = (msg.toString() + "\n").getBytes(StandardCharsets.UTF_8);
                return bytes.length <= 262145 && callbacks.send(bytes);
            } catch (JSONException invalid) { return false; }
        }
    }

    void destroy() {
        closed = true;
        web.removeJavascriptInterface("RemoteCodex");
        if (web.getParent() instanceof android.view.ViewGroup parent) parent.removeView(web);
        web.destroy();
    }
}
