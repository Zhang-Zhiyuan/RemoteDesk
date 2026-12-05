package com.remotedesk.agent;

import android.app.Activity;
import android.graphics.Rect;
import android.os.Bundle;
import android.os.SystemClock;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewGroup;
import android.widget.HorizontalScrollView;
import android.widget.LinearLayout;
import android.widget.TextView;
import java.io.File;
import java.io.FileOutputStream;
import java.nio.charset.StandardCharsets;
import org.json.JSONObject;

/** Local synthetic layout/input probe; no connection, capture or real text. */
public final class LayoutProbeActivity extends Activity {
    private AndroidViewerChrome chrome;
    private LinearLayout root;
    private TextView desktop;
    private int actions, hits;
    private boolean compact;
    private android.content.res.Resources probeResources;
    private final JSONObject result = new JSONObject();

    @Override public android.content.res.Resources getResources() {
        return probeResources == null ? super.getResources() : probeResources;
    }

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        float testFontScale = getIntent().getFloatExtra("fontScale", 0);
        if (testFontScale >= 1f && testFontScale <= 2f) {
            android.content.res.Configuration override = new android.content.res.Configuration(super.getResources().getConfiguration());
            override.fontScale = testFontScale;
            probeResources = createConfigurationContext(override).getResources(); // Probe only; no device settings change.
        }
        compact = getIntent().getIntExtra("height", 640) < 420;
        chrome = new AndroidViewerChrome(this, new AndroidViewerChrome.Actions() {
            public void keyboard(boolean open) { actions++; }
            public void mode() { actions++; }
            public void mouse(int button) { actions++; }
            public void drag() { actions++; }
            public void more() { actions++; }
            public void screens() { actions++; }
            public void zoom() { actions++; }
            public void diagnostics() { actions++; }
            public void shortcut(int... keys) { actions++; }
            public void phoneNavigation(int key) { actions++; }
            public boolean text(String text) { actions++; return true; }
        });
        root = new LinearLayout(this); root.setOrientation(LinearLayout.VERTICAL);
        root.addView(chrome.header);
        desktop = new TextView(this); desktop.setBackgroundColor(0xff426789);
        desktop.setText("Synthetic desktop / 本地测试画面");
        root.addView(desktop, new LinearLayout.LayoutParams(-1, 0, 1));
        root.addView(chrome.dock);
        addContentView(root, new ViewGroup.LayoutParams(
            dp(getIntent().getIntExtra("width", 320)), dp(getIntent().getIntExtra("height", 640))));
        chrome.composer.setShowSoftInputOnFocus(false);
        chrome.status.setText("已连接 · 合成测试电脑");
        chrome.watchOnly.setOnClickListener(v -> chrome.inputMode(!chrome.watchOnly.isSelected(), false));
        chrome.mode(false, false); chrome.adapt(compact);
        chrome.screenSelection(true);
        chrome.phoneNavigation(getIntent().getStringExtra("platform"));
        root.postDelayed(() -> runStage(0), 250);
    }

    private int dp(int value) { return AndroidDisplay.dp(this, value); }
    private void require(boolean valid, String message) {
        if (!valid) throw new AssertionError(message);
    }
    private void tap(View button) {
        if (button.getParent().getParent() instanceof HorizontalScrollView scroll)
            scroll.scrollTo(button.getLeft(), 0);
        Rect visible = new Rect();
        require(button.getGlobalVisibleRect(visible) && visible.width() >= dp(48) && visible.height() >= dp(48),
            "Clipped/small target: " + button.getContentDescription() + " " + visible);
        int[] origin = new int[2]; getWindow().getDecorView().getLocationOnScreen(origin);
        long at = SystemClock.uptimeMillis();
        for (int action : new int[] {MotionEvent.ACTION_DOWN, MotionEvent.ACTION_UP}) {
            MotionEvent event = MotionEvent.obtain(at, at + action, action,
                visible.centerX() - origin[0], visible.centerY() - origin[1], 0);
            getWindow().getDecorView().dispatchTouchEvent(event); event.recycle();
        }
        hits++;
    }
    private void runStage(int stage) {
        try {
            Rect rootVisible = new Rect();
            require(root.getLocalVisibleRect(rootVisible)
                    && rootVisible.width() == root.getWidth() && rootVisible.height() == root.getHeight(),
                "Test setup: requested viewport must fit the display: " + rootVisible);
            require(desktop.getHeight() > 0, "Toolbar covered desktop");
            require(chrome.dock.getBottom() <= root.getHeight(), "Dock outside window");
            if (stage == 0) {
                // The menu must be reachable without scrolling, including at
                // 240 dp / 200% font scale; do not use the helper's scrollTo.
                Rect menuVisible = new Rect();
                require(chrome.more.getGlobalVisibleRect(menuVisible)
                        && menuVisible.width() == chrome.more.getWidth(), "Pinned menu clipped");
                tap(chrome.more);
                for (int i = 0; i < chrome.mainRow.getChildCount(); i++) {
                    View button = chrome.mainRow.getChildAt(i);
                    if (button.isShown()) tap(button);
                }
                tap(chrome.watchOnly);
            } else if (stage == 1) {
                require(chrome.watchOnly.isSelected() && chrome.watchOnly.getLayout().getEllipsisCount(0) == 0,
                    "Only-watch toggle clipped or coordinate tap missed");
                require(actions == 5,
                    "Coordinate taps missed callbacks (including display settings): " + actions);
                chrome.inputMode(false, true);
                require(!chrome.watchOnly.isEnabled() && "远端仅观看".contentEquals(chrome.watchOnly.getText()),
                    "A host without input permission looked controllable");
                chrome.inputMode(true, false);
                require(chrome.watchOnly.isEnabled() && chrome.watchOnly.isSelected(), "Local pause lost on permission change");
                chrome.keyboard(true); chrome.adapt(compact);
            } else if (stage == 2) {
                Rect editor = new Rect();
                require(chrome.composer.getGlobalVisibleRect(editor) && editor.width() >= dp(64),
                    "Composer squeezed out: " + editor);
                chrome.composer.requestFocus(); chrome.composer.setText("布局输入 Layout 123");
                chrome.adapt(compact);
                require("布局输入 Layout 123".contentEquals(chrome.composer.getText()), "Resize lost text");
                tap(chrome.send);
            } else if (stage == 3) {
                require(chrome.composer.length() == 0 && actions == 6, "Send click failed");
                chrome.keyboard(false); chrome.setMouseOpen(true);
            } else if (stage == 4) {
                for (int i = 0; i < chrome.mousePanel.getChildCount(); i++) tap(chrome.mousePanel.getChildAt(i));
            } else {
                if (stage == 5) require(actions == 9, "Mouse action taps missed callbacks: " + actions);
                if (AndroidViewerNavigation.isAndroid(getIntent().getStringExtra("platform"))) {
                    if (stage == 5) {
                        for (View button : new View[] {chrome.phoneBack, chrome.phoneHome, chrome.phoneRecents}) tap(button);
                        // Native Button.performClick can be posted after ACTION_UP.
                        root.postDelayed(() -> runStage(6), 150); return;
                    }
                    require(actions == 12, "Phone navigation taps missed callbacks");
                    chrome.controls(false);
                    require(!chrome.phoneBack.isEnabled() && !chrome.phoneHome.isEnabled() && !chrome.phoneRecents.isEnabled(),
                        "Read-only navigation still enabled");
                    chrome.phoneNavigation("Windows");
                    require(!chrome.phoneBack.isShown() && !chrome.phoneHome.isShown() && !chrome.phoneRecents.isShown(),
                        "Phone navigation shown for Windows");
                    result.put("phoneNavigationTaps", 3);
                }
                result.put("passed", true); result.put("coordinateTaps", hits);
                result.put("widthDp", getIntent().getIntExtra("width", 320));
                result.put("heightDp", getIntent().getIntExtra("height", 640));
                result.put("fontScale", getResources().getConfiguration().fontScale);
                save(); return;
            }
            root.postDelayed(() -> runStage(stage + 1), 150);
        } catch (Throwable error) {
            try { result.put("passed", false); result.put("error", error.toString()); save(); }
            catch (Exception nested) { throw new RuntimeException(nested); }
        }
    }
    private void save() throws Exception {
        result.put("runId", getIntent().getStringExtra("runId"));
        try (FileOutputStream output = new FileOutputStream(new File(getFilesDir(), "layout-probe.json"))) {
            output.write(result.toString(2).getBytes(StandardCharsets.UTF_8));
        }
    }
}
