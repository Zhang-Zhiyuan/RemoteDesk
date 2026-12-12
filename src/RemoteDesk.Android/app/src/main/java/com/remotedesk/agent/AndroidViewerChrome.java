package com.remotedesk.agent;

import android.app.Activity;
import android.graphics.Color;
import android.text.InputFilter;
import android.text.InputType;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.inputmethod.EditorInfo;
import android.widget.Button;
import android.widget.EditText;
import android.widget.HorizontalScrollView;
import android.widget.LinearLayout;
import android.widget.TextView;

/** Compact, app-local controls. No floating-window/accessibility permission. */
final class AndroidViewerChrome {
    interface Actions {
        void keyboard(boolean open);
        void mode();
        void mouse(int button);
        void drag();
        void more();
        void screens();
        default void privacy() { }
        void zoom();
        void diagnostics();
        void shortcut(int... keys);
        void phoneNavigation(int key);
        boolean text(String text);
    }

    final LinearLayout header, dock, mainRow, mainBar, keyboardPanel, mousePanel;
    final TextView status, health, hint;
    final View indicator;
    final EditText composer;
    final Button mode, keyboard, mouse, drag, screens, send, more, watchOnly, privacy;
    boolean keyboardOpen, mouseOpen;
    private boolean compact;
    private boolean compactKeys;
    private final HorizontalScrollView shortcutStrip;
    private final HorizontalScrollView phoneNavigationStrip;
    final Button phoneBack, phoneHome, phoneRecents;
    private boolean androidRemote;
    private final LinearLayout entryRow;
    private final Button compactSwitch, compactClose;
    private boolean modeInitialized, previousTrackpad, previousLocked;
    private boolean inputPaused, remoteReadOnly, inputModeInitialized;
    private final Activity activity;
    private final Actions actions;

    AndroidViewerChrome(Activity activity, Actions actions) {
        this.activity = activity; this.actions = actions;
        header = column(); header.setBackgroundColor(0xff111d30);
        header.setPadding(dp(14), dp(8), dp(14), dp(8));
        header.setMinimumHeight(dp(48));
        header.setOnClickListener(v -> actions.diagnostics());
        header.setContentDescription("连接状态与诊断，点击查看详情");
        LinearLayout headline = row();
        indicator = new View(activity);
        LinearLayout.LayoutParams dot = new LinearLayout.LayoutParams(dp(7), dp(7));
        dot.setMarginEnd(dp(9)); headline.addView(indicator, dot);
        status = text(13, Color.WHITE); status.setMaxLines(1);
        headline.addView(status, new LinearLayout.LayoutParams(0, -2, 1));
        watchOnly = button("仅观看：关", null);
        headline.addView(watchOnly);
        header.addView(headline);
        health = text(10, 0xff99aac3); health.setMaxLines(1);
        header.addView(health);

        dock = column(); dock.setBackgroundColor(0xff111d30); dock.setElevation(dp(8));
        dock.setPadding(dp(8), dp(5), dp(8), dp(5));
        hint = text(10, 0xffa6b7cf); hint.setGravity(Gravity.CENTER); hint.setMaxLines(2);
        hint.setPadding(0, dp(3), 0, dp(5));
        hint.setText("轻触点击 · 长按拖动 · 双指滚动 / 缩放");
        dock.addView(hint);

        LinearLayout phoneRow = row();
        phoneBack = button("远端返回", v -> actions.phoneNavigation(AndroidViewerNavigation.BACK));
        phoneHome = button("远端主页", v -> actions.phoneNavigation(AndroidViewerNavigation.HOME));
        phoneRecents = button("远端任务", v -> actions.phoneNavigation(AndroidViewerNavigation.RECENTS));
        phoneRecents.setContentDescription("查看远端手机的最近任务");
        for (Button navigation : new Button[] {phoneBack, phoneHome, phoneRecents}) {
            navigation.setEnabled(false); weighted(phoneRow, navigation);
        }
        phoneNavigationStrip = scroll(phoneRow);
        phoneNavigationStrip.setContentDescription("远端手机导航栏：返回、主页、最近任务");
        phoneNavigationStrip.setHorizontalScrollBarEnabled(true);
        phoneNavigationStrip.setVisibility(View.GONE);
        dock.addView(phoneNavigationStrip);

        keyboardPanel = column(); keyboardPanel.setVisibility(View.GONE);
        LinearLayout shortcuts = row();
        shortcut(shortcuts, "Esc", 0x1B); shortcut(shortcuts, "Tab", 0x09);
        shortcut(shortcuts, "Ctrl+A", 0x11, 0x41); shortcut(shortcuts, "Ctrl+C", 0x11, 0x43);
        shortcut(shortcuts, "Ctrl+V", 0x11, 0x56); shortcut(shortcuts, "Alt+Tab", 0x12, 0x09);
        shortcut(shortcuts, "←", 0x25); shortcut(shortcuts, "↑", 0x26);
        shortcut(shortcuts, "↓", 0x28); shortcut(shortcuts, "→", 0x27);
        shortcut(shortcuts, "退格", 0x08); shortcut(shortcuts, "Enter", 0x0D);
        shortcutStrip = scroll(shortcuts); keyboardPanel.addView(shortcutStrip);
        LinearLayout entry = row(); entryRow = entry;
        composer = new EditText(activity);
        composer.setTextSize(14); composer.setTextColor(Color.WHITE); composer.setHintTextColor(0xff99aac3);
        // A long placeholder can stretch the empty field to several lines at
        // large font scales in compact keyboard mode, needlessly hiding the desktop.
        composer.setHint("输入文字");
        composer.setContentDescription("输入文字后发送到远端");
        composer.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_MULTI_LINE);
        composer.setMaxLines(2);
        composer.setFilters(new InputFilter[] { new InputFilter.LengthFilter(AndroidViewerKeyboard.MAX_TEXT_LENGTH) });
        composer.setSaveEnabled(false);
        composer.setImeOptions(EditorInfo.IME_ACTION_SEND | EditorInfo.IME_FLAG_NO_EXTRACT_UI |
            EditorInfo.IME_FLAG_NO_FULLSCREEN | EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING);
        composer.setPadding(dp(10), dp(6), dp(10), dp(6));
        composer.setBackground(AndroidUiTheme.shape(activity, 0xff21334d, 10, 0xff354d6e, 1));
        composer.setOnEditorActionListener((v, id, event) -> {
            if (id != EditorInfo.IME_ACTION_SEND) return false;
            sendText(); return true;
        });
        composer.setMinimumHeight(dp(48));
        entry.addView(composer, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1));
        send = button("发送", v -> sendText()); send.setEnabled(false); entry.addView(send);
        composer.addTextChangedListener(new android.text.TextWatcher() {
            public void beforeTextChanged(CharSequence s, int start, int count, int after) { }
            public void onTextChanged(CharSequence s, int start, int before, int count) { }
            public void afterTextChanged(android.text.Editable text) { updateSendState(); }
        });
        entry.addView(button("收起", v -> actions.keyboard(false)));
        keyboardPanel.addView(entry);
        compactSwitch = button("按键", v -> {
            compactKeys = !compactKeys; adapt(compact);
            if (!compactKeys) actions.keyboard(true);
        });
        compactClose = button("收起", v -> actions.keyboard(false));
        compactSwitch.setVisibility(View.GONE); compactClose.setVisibility(View.GONE);
        keyboardPanel.addView(compactSwitch, new LinearLayout.LayoutParams(-2, -2));
        keyboardPanel.addView(compactClose, new LinearLayout.LayoutParams(-2, -2));
        dock.addView(keyboardPanel);

        mousePanel = row(); mousePanel.setVisibility(View.GONE);
        weighted(mousePanel, button("左键", v -> actions.mouse(RemoteDeskProtocol.MOUSE_LEFT)));
        weighted(mousePanel, button("右键", v -> actions.mouse(RemoteDeskProtocol.MOUSE_RIGHT)));
        drag = button("拖动锁定", v -> actions.drag()); weighted(mousePanel, drag);
        dock.addView(scroll(mousePanel));

        mainRow = row();
        keyboard = button("键盘", v -> actions.keyboard(!keyboardOpen));
        mode = button("触控板", v -> actions.mode());
        mouse = button("鼠标", v -> { setMouseOpen(!mouseOpen); });
        screens = button("屏幕", v -> actions.screens());
        weighted(mainRow, button("画面", v -> actions.zoom()));
        weighted(mainRow, keyboard); weighted(mainRow, mode); weighted(mainRow, mouse);
        screenSelection(false);
        weighted(mainRow, screens);
        privacy = button("隐私屏…", v -> actions.privacy());
        privacy.setVisibility(View.GONE);
        weighted(mainRow, privacy);
        more = button("更多", v -> actions.more());
        // Keep usable hit targets on split-screen/small displays and with large
        // system fonts. A weighted, fixed-width row used to squash five buttons
        // to a few pixels; an overflow strip preserves their natural widths.
        HorizontalScrollView mainStrip = scroll(mainRow);
        mainStrip.setHorizontalScrollBarEnabled(true);
        mainStrip.setScrollbarFadingEnabled(false);
        mainStrip.setContentDescription("远程操作栏，左右滑动可查看所有按钮");
        // Keep the menu reachable even when the other commands overflow or a
        // system navigation gesture intercepts a swipe near the bottom edge.
        mainBar = row();
        mainBar.addView(mainStrip, new LinearLayout.LayoutParams(0, -2, 1));
        LinearLayout.LayoutParams menuParams = new LinearLayout.LayoutParams(-2, -2);
        menuParams.setMargins(dp(4), dp(2), dp(2), dp(2));
        mainBar.addView(more, menuParams);
        dock.addView(mainBar);
    }

    void privacy(boolean supported, AndroidPrivacyScreen.Controls state) {
        privacy.setVisibility(supported ? View.VISIBLE : View.GONE);
        privacy.setText(state == null ? "隐私屏…" : state.label());
        privacy.setContentDescription(privacy.getText() + "，长按可恢复本地显示或刷新状态");
        privacy.setEnabled(supported && (state == null || state.command != 2));
        privacy.setSelected(state != null && state.status != null && state.status.enabled);
    }

    void keyboard(boolean open) {
        keyboardOpen = open;
        if (!open) compactKeys = false;
        if (open) { mouseOpen = false; mousePanel.setVisibility(View.GONE); }
        keyboardPanel.setVisibility(open ? View.VISIBLE : View.GONE);
        keyboard.setSelected(open); mouse.setSelected(mouseOpen); adapt(compact);
    }

    void setMouseOpen(boolean open) {
        if (open && keyboardOpen) actions.keyboard(false);
        mouseOpen = open; mousePanel.setVisibility(open ? View.VISIBLE : View.GONE); mouse.setSelected(open);
    }

    void controls(boolean enabled) {
        keyboard.setEnabled(enabled); mouse.setEnabled(enabled);
        drag.setEnabled(enabled);
        for (Button navigation : new Button[] {phoneBack, phoneHome, phoneRecents})
            navigation.setEnabled(enabled && androidRemote);
        composer.setEnabled(enabled);
        updateSendState();
        keyboardPanel.setAlpha(enabled ? 1 : 0.45f);
        if (!enabled && keyboardOpen) actions.keyboard(false);
        if (!enabled && mouseOpen) setMouseOpen(false);
    }

    void inputMode(boolean paused, boolean readOnly) {
        if (inputModeInitialized && inputPaused == paused && remoteReadOnly == readOnly) return;
        inputModeInitialized = true;
        inputPaused = paused;
        remoteReadOnly = readOnly;
        watchOnly.setEnabled(!readOnly);
        watchOnly.setText(readOnly ? "远端仅观看" : paused ? "仅观看：开" : "仅观看：关");
        watchOnly.setContentDescription(readOnly ? "远端未开放输入，可以缩放浏览" :
            paused ? "已暂停输入，点击恢复控制" : "点击暂停对远端的输入");
        watchOnly.setSelected(paused || readOnly);
        modeInitialized = false;
        mode(previousTrackpad, previousLocked);
    }

    void screenSelection(boolean available) {
        screens.setVisibility(available ? View.VISIBLE : View.GONE);
        screens.setEnabled(available);
    }

    void adapt(boolean smallHeight) {
        compact = smallHeight;
        phoneNavigationStrip.setVisibility(androidRemote && !(smallHeight && keyboardOpen) ? View.VISIBLE : View.GONE);
        composer.setMaxLines(smallHeight ? 1 : 2);
        health.setVisibility(smallHeight ? View.GONE : View.VISIBLE);
        hint.setVisibility(smallHeight || keyboardOpen ? View.GONE : View.VISIBLE);
        mainBar.setVisibility(smallHeight && keyboardOpen ? View.GONE : View.VISIBLE);
        // Landscape IMEs can use most of the screen. Keep this dock to one
        // 48dp row, swapping text/shortcuts instead of covering the desktop.
        keyboardPanel.setOrientation(smallHeight ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        keyboardPanel.setGravity(Gravity.CENTER_VERTICAL);
        shortcutStrip.setVisibility(!smallHeight || compactKeys ? View.VISIBLE : View.GONE);
        entryRow.setVisibility(!smallHeight || !compactKeys ? View.VISIBLE : View.GONE);
        compactSwitch.setVisibility(smallHeight ? View.VISIBLE : View.GONE);
        compactClose.setVisibility(smallHeight && compactKeys ? View.VISIBLE : View.GONE);
        String toggleLabel = compactKeys ? "文字" : "按键";
        if (!toggleLabel.contentEquals(compactSwitch.getText())) {
            compactSwitch.setText(toggleLabel);
            compactSwitch.setContentDescription(toggleLabel);
        }
        layoutKeyboardRow(shortcutStrip, smallHeight);
        layoutKeyboardRow(entryRow, smallHeight);
    }

    private void layoutKeyboardRow(View view, boolean horizontal) {
        LinearLayout.LayoutParams params = (LinearLayout.LayoutParams) view.getLayoutParams();
        int width = horizontal ? 0 : ViewGroup.LayoutParams.MATCH_PARENT;
        float weight = horizontal ? 1 : 0;
        if (params.width != width || params.height != ViewGroup.LayoutParams.WRAP_CONTENT || params.weight != weight) {
            view.setLayoutParams(new LinearLayout.LayoutParams(width, ViewGroup.LayoutParams.WRAP_CONTENT, weight));
        }
    }

    void phoneNavigation(String platform) {
        boolean isPhone = AndroidViewerNavigation.isAndroid(platform);
        if (androidRemote != isPhone) {
            androidRemote = isPhone;
            // DeviceInfo and input permissions may arrive in either order.
            modeInitialized = false;
            mode(previousTrackpad, previousLocked);
        }
        for (Button navigation : new Button[] {phoneBack, phoneHome, phoneRecents})
            navigation.setEnabled(androidRemote && composer.isEnabled());
        adapt(compact);
    }

    void mode(boolean trackpad, boolean locked) {
        if (modeInitialized && trackpad == previousTrackpad && locked == previousLocked) return;
        modeInitialized = true; previousTrackpad = trackpad; previousLocked = locked;
        mode.setText(trackpad ? "触控板" : "直接触摸");
        mode.setContentDescription(trackpad ? "当前触控板模式，点击切换直接触摸" : "当前直接触摸模式，点击切换触控板");
        drag.setText(locked ? "结束拖动" : "拖动锁定");
        drag.setContentDescription(drag.getText());
        drag.setSelected(locked);
        hint.setText(remoteReadOnly ? (androidRemote ? "仅可观看 · 如需控制，请检查被控手机的无障碍权限" : "远端未开放输入 · 可双指缩放浏览") :
            inputPaused ? "已暂停输入 · 可缩放浏览，已确认文件继续发送" : locked ? "拖动已锁定 · 移动手指定位 · 点结束拖动释放" :
            trackpad ? "滑动移鼠标 · 轻触点击 · 双指滚动" : "轻触定位并点击 · 单指拖动 · 双指滚动");
    }

    private void updateSendState() { send.setEnabled(composer.isEnabled() && composer.length() > 0); }
    private void sendText() {
        if (composer.isEnabled() && composer.length() > 0 && actions.text(composer.getText().toString())) composer.getText().clear();
    }
    private void shortcut(LinearLayout parent, String label, int... keys) {
        Button button = button(label, v -> actions.shortcut(keys));
        button.setContentDescription("远端按键 " + label); parent.addView(button);
    }
    private LinearLayout column() { LinearLayout v = new LinearLayout(activity); v.setOrientation(LinearLayout.VERTICAL); return v; }
    private LinearLayout row() { LinearLayout v = new LinearLayout(activity); v.setGravity(Gravity.CENTER_VERTICAL); return v; }
    private TextView text(float size, int color) {
        TextView v = new TextView(activity); v.setTextSize(size); v.setTextColor(color);
        v.setEllipsize(TextUtils.TruncateAt.END); return v;
    }
    private Button button(String title, View.OnClickListener listener) {
        Button v = new Button(activity); AndroidUiTheme.styleViewerToolbarButton(activity, v);
        v.setText(title); v.setTextSize(12); v.setMinWidth(dp(48)); v.setMinimumWidth(dp(48));
        v.setMinHeight(dp(48)); v.setMinimumHeight(dp(48)); v.setPadding(dp(6), 0, dp(6), 0);
        v.setSingleLine(true); v.setEllipsize(TextUtils.TruncateAt.END);
        v.setContentDescription(title); v.setOnClickListener(listener);
        v.setBackground(AndroidUiTheme.shape(activity, 0xff18283e, 10, 0xff18283e, 0));
        return v;
    }
    private void weighted(LinearLayout row, View button) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT, 1);
        params.setMargins(dp(2), dp(2), dp(2), dp(2)); row.addView(button, params);
    }
    private HorizontalScrollView scroll(View content) {
        HorizontalScrollView view = new HorizontalScrollView(activity);
        view.setFillViewport(true);
        view.setHorizontalScrollBarEnabled(false); view.addView(content);
        return view;
    }
    private int dp(float value) { return AndroidDisplay.dp(activity, value); }
}
