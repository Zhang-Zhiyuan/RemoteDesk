package com.remotedesk.agent;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.Intent;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.view.View;
import android.view.WindowManager;
import android.webkit.JavascriptInterface;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.Button;
import android.widget.EditText;
import android.widget.HorizontalScrollView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.Base64;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import org.json.JSONObject;

/** Dedicated SSH shell, not a RemoteDeskViewerActivity. Credentials never enter an Intent or saved state. */
public final class AndroidSshTerminalActivity extends Activity {
    private static final String ORIGIN = "https://ssh.remotedesk.invalid/";
    private final Handler ui = new Handler(Looper.getMainLooper());
    private AndroidRelay.Options target;
    private AndroidDirectSshTarget direct;
    private AndroidDirectSshTarget desk;
    private String pairingId = "", pairingScope, sessionScope;
    private String alternateScope, alternatePin, sessionPhoneKey;
    private boolean authorizationFailed;
    private boolean requireDeviceKey;
    private AndroidConnectionHistory.Node savedNode;
    private android.widget.CheckBox updateSavedKey;
    private AndroidSshPairing.Profile paired;
    private android.widget.CheckBox useDevice, registerPhone;
    private TextView pairingHint;
    private Button repairPairing;
    private boolean renewPairing;
    private volatile AndroidRelayNetworkSelector.Dial pairing;
    private enum PairStep { NONE, REGISTER, VERIFY }
    private AlertDialog pairingDialog;
    private Runnable pairTimeout;
    // Single-use handoff to an internal document activity. Do not put a key
    // in the document URI, Intent extras, recents, or instance state.
    private static String pendingUri, pendingKey;
    private AndroidSshLogin login;
    private String deviceName;
    private LinearLayout root, terminalPanel;
    private HorizontalScrollView terminalActions;
    private LinearLayout transcriptActions;
    private LinearLayout loginPanel, advanced;
    private TextView status, keyHelp;
    private EditText username, password, deviceKey;
    private Button connect, ctrl, moreSettings, devicesButton, chooseKey, usePassword;
    private WebView terminal;
    private AndroidCodexView codexView;
    private android.widget.CheckBox reconnectCodex;
    private AndroidCodexRecovery recovery;
    private Runnable pendingRetry;
    private boolean codexOpened;
    private volatile AndroidSshConnection connection;
    private volatile boolean destroyed;
    private boolean pageReady;
    private boolean openingTerminal;
    private AlertDialog trustDialog;
    private volatile CountDownLatch trustWait, outputWait;
    private volatile int outputSequence;
    private volatile int inputGeneration;
    private byte[] selectedPrivateKey;
    private int selectionGeneration;
    private boolean readingKey;
    private boolean identityBusy;
    private volatile boolean foreground;
    private boolean sshConnected;
    private String keepAliveId;
    private String pendingOutput;
    private int pendingSequence;
    private final AndroidBackHandler backHandler = new AndroidBackHandler(this, this::leaveTerminal);
    private boolean handlingWebBack;

    static void launch(Context context, AndroidRelay.Options options, String name) {
        context.startActivity(recallIntent(context, options, name));
    }

    static void launch(Context context, AndroidRelay.Options options, String name, String parent, String platform) {
        Intent intent = recallIntent(context, options, name).putExtra("sshPlatform", platform);
        if (parent != null) intent.putExtra("parentDeviceId", parent);
        context.startActivity(intent);
    }

    static Intent directIntent(Context context, AndroidDirectSshTarget endpoint, boolean wsl) {
        return new Intent(context, AndroidSshTerminalActivity.class)
            .setData(new android.net.Uri.Builder().scheme("remotedesk-ssh").authority(wsl ? "direct-wsl" : "direct").appendPath(endpoint.alias()).build())
            .addFlags(Intent.FLAG_ACTIVITY_NEW_DOCUMENT)
            .putExtra("directWsl", wsl)
            .putExtra("directHost", endpoint.host).putExtra("directPort", endpoint.port);
    }

    private static Intent windowsIntent(Context context, AndroidDirectSshTarget desk, String id) {
        return directIntent(context, desk, false)
            .setData(new android.net.Uri.Builder().scheme("remotedesk-ssh").authority("windows")
                .appendPath(desk.address()).appendPath(id).build())
            .putExtra("deskDeviceId", id);
    }

    static void launchDirectWindows(Activity activity, AndroidDirectSshTarget desk, String id, String key) {
        Intent intent = windowsIntent(activity, desk, id);
        String uri = intent.getDataString();
        pendingUri = uri; pendingKey = key;
        new Handler(Looper.getMainLooper()).postDelayed(() -> {
            if (pendingUri == uri) pendingUri = pendingKey = null;
        }, 15000);
        activity.startActivity(intent);
    }

    private static String takeDeviceKey(Intent intent) {
        if (pendingUri == null || !pendingUri.equals(intent.getDataString())) return "";
        String key = pendingKey;
        pendingUri = pendingKey = null;
        return key;
    }

    private String hostAlias() { return direct == null ? AndroidSshProtocol.alias(target) : direct.alias(); }
    private String targetIdentity() { return direct == null ? "设备 ID：" + target.deviceId : "SSH 地址：" + direct.address(); }

    private void refreshSavedDevice() {
        AndroidConnectionHistory.Node previous = savedNode;
        try {
            savedNode = AndroidConnectionHistoryStore.load(this)
                .findSshDevice(target, getIntent().getStringExtra("parentDeviceId"));
        } catch (Exception unavailable) {
            // History is optional. Never block a manual login or replace unreadable history.
            savedNode = null;
        }
        if (previous != null && !previous.sameCredential(savedNode)) {
            requireDeviceKey = false;
            if (updateSavedKey != null) updateSavedKey.setChecked(false);
        }
        refreshKeyField();
    }

    private void refreshKeyField() {
        if (updateSavedKey == null) return;
        deviceKey.setHint(requireDeviceKey ? R.string.ssh_device_key_retry :
            savedNode == null ? R.string.ssh_device_key : R.string.ssh_device_key_saved);
        deviceKey.setContentDescription(deviceKey.getHint());
        updateSavedKey.setText(savedNode != null && !savedNode.relayDeviceId.equals(target.deviceId) ?
            R.string.ssh_update_parent_key : R.string.ssh_update_key);
        showUpdateOption();
    }

    private void showUpdateOption() {
        boolean editing = savedNode != null && (requireDeviceKey || deviceKey.length() > 0);
        if (!editing) updateSavedKey.setChecked(false);
        updateSavedKey.setVisibility(editing ? View.VISIBLE : View.GONE);
    }

    private void rejectDeviceKey() {
        requireDeviceKey = true;
        if (updateSavedKey != null) updateSavedKey.setChecked(false);
        deviceKey.setText("");
        deviceKey.setHint(R.string.ssh_device_key_retry);
        deviceKey.setContentDescription(deviceKey.getHint());
        refreshKeyField();
        if (loginPanel.getVisibility() == View.VISIBLE) deviceKey.requestFocus();
    }

    private static Intent recallIntent(Context context, AndroidRelay.Options options, String name) {
        return new Intent(context, AndroidSshTerminalActivity.class)
            .setData(new android.net.Uri.Builder().scheme("remotedesk-ssh").authority("terminal")
                .appendPath(AndroidSshProtocol.alias(options)).build())
            .addFlags(Intent.FLAG_ACTIVITY_NEW_DOCUMENT | (context instanceof Activity ? 0 : Intent.FLAG_ACTIVITY_NEW_TASK))
            .putExtra("deviceId", options.deviceId).putExtra("relayPin", options.tlsCertificateSha256)
            .putExtra("deviceName", name); // No relay token, device key, SSH account or password.
    }

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        AndroidDisplay.configureEdgeToEdge(this, true);
        try {
            if (getIntent().hasExtra("directHost")) {
                direct = new AndroidDirectSshTarget(getIntent().getStringExtra("directHost"), getIntent().getIntExtra("directPort", 0));
                if (getIntent().hasExtra("deskDeviceId")) {
                    desk = direct;
                    pairingId = getIntent().getStringExtra("deskDeviceId");
                    login = AndroidSshLogin.WINDOWS;
                    deviceName = "Windows · " + desk.host;
                } else {
                    login = AndroidSshLogin.target(null, getIntent().getBooleanExtra("directWsl", false));
                    deviceName = (login == AndroidSshLogin.WSL ? "WSL · " : "") + direct.address();
                }
            } else {
                AndroidRelay.Options options = AndroidRelaySettings.load(this);
                if (options == null || !options.tlsCertificateSha256.equals(getIntent().getStringExtra("relayPin")))
                    throw new IOException("服务器登录已变化，请从在线列表重新打开 SSH。");
                target = options.target(getIntent().getStringExtra("deviceId"));
                String parent = getIntent().getStringExtra("parentDeviceId");
                login = AndroidSshLogin.target(getIntent().getStringExtra("sshPlatform"),
                    parent != null && !parent.equalsIgnoreCase(target.deviceId));
                deviceName = getIntent().getStringExtra("deviceName");
                if (deviceName == null) deviceName = target.deviceId;
                if (deviceName.length() > 120) deviceName = deviceName.substring(0, 120);
                refreshSavedDevice();
            }
            if (login == AndroidSshLogin.WINDOWS) {
                pairingScope = AndroidSshPairing.scope(target, desk, pairingId);
                paired = AndroidSshPairing.saved(this, pairingScope);
                if (desk != null && paired == null) {
                    String candidate = AndroidSshPairing.directCandidate(this, desk, pairingId);
                    var previous = candidate == null ? null : AndroidSshPairing.saved(this, candidate);
                    if (previous != null && previous.port > 0) {
                        String alias = new AndroidDirectSshTarget(desk.host, previous.port).alias();
                        String pin = new AndroidSshHostKeys(this).get(alias);
                        if (!pin.isEmpty()) {
                            alternateScope = candidate;
                            alternatePin = pin;
                            paired = previous;
                        }
                    }
                }
                if (desk != null && paired != null) {
                    if (paired.port > 0) direct = new AndroidDirectSshTarget(desk.host, paired.port);
                    else paired = null;
                }
            } else if (direct != null || login == AndroidSshLogin.LINUX || login == AndroidSshLogin.WSL) {
                pairingScope = AndroidSshPairing.unixScope(login, hostAlias());
                paired = AndroidSshPairing.saved(this, pairingScope);
            }
        } catch (Exception ex) {
            new AlertDialog.Builder(this).setTitle("无法打开 SSH").setMessage("服务器登录或设备身份已变化，请返回在线列表重试。")
                .setPositiveButton("返回", (d, w) -> finish()).setOnCancelListener(d -> finish()).show();
            return;
        }
        try {
            buildUi();
            backHandler.setEnabled(true);
        }
        catch (RuntimeException ex) { new AlertDialog.Builder(this).setTitle("终端组件不可用")
            .setMessage("无法启动 Android System WebView。请启用或更新系统 WebView 后重试；尚未连接 SSH。")
            .setPositiveButton("返回", (d, w) -> finish()).setOnCancelListener(d -> finish()).show(); }
    }

    private void buildUi() {
        root = new LinearLayout(this); root.setOrientation(LinearLayout.VERTICAL);
        root.setBackgroundColor(AndroidUiTheme.BACKGROUND);
        root.setOnApplyWindowInsetsListener((view, insets) -> {
            AndroidDisplay.SafeInsets safe = AndroidDisplay.safeInsets(insets, true);
            view.setPadding(safe.left, safe.top, safe.right, safe.bottom);
            return insets;
        });
        status = label("SSH · " + deviceName);
        // A long device name/error must not consume the whole login form at large font scales.
        // Keep the full text available through a native, scrollable detail dialog.
        status.setMaxLines(2); status.setEllipsize(android.text.TextUtils.TruncateAt.END);
        status.setMinHeight(AndroidDisplay.dp(this, 48));
        status.setPaddingRelative(AndroidDisplay.dp(this, 6), 0, AndroidDisplay.dp(this, 8), 0);
        status.setGravity(android.view.Gravity.CENTER_VERTICAL);
        status.setOnClickListener(v -> {
            var dialog = new AlertDialog.Builder(this).setTitle("SSH 状态")
                .setMessage(status.getText()).setPositiveButton("关闭", null);
            if (codexView != null && connection == null && pendingRetry == null)
                dialog.setNeutralButton("返回登录", (d,w) -> disconnect("可重新登录后，从历史对话继续。"));
            dialog.show();
        });
        LinearLayout header = new LinearLayout(this);
        header.setGravity(android.view.Gravity.CENTER_VERTICAL);
        header.setBackgroundColor(AndroidUiTheme.SURFACE);
        devicesButton = button("返回设备", v -> returnToDevices());
        AndroidUiTheme.styleInlineAction(this, devicesButton, true);
        header.addView(devicesButton);
        header.addView(status, new LinearLayout.LayoutParams(0, -2, 1));
        root.addView(header);
        loginPanel = new LinearLayout(this); loginPanel.setOrientation(LinearLayout.VERTICAL);
        ScrollView loginScroll = new ScrollView(this);
        LinearLayout form = new LinearLayout(this); form.setOrientation(LinearLayout.VERTICAL);
        int pad = AndroidDisplay.dp(this, 12); form.setPadding(pad, pad, pad, pad);
        advanced = new LinearLayout(this); advanced.setOrientation(LinearLayout.VERTICAL);
        advanced.setVisibility(View.GONE);
        if (pairingScope != null) {
            useDevice = new android.widget.CheckBox(this);
            useDevice.setText(login == AndroidSshLogin.WINDOWS ? R.string.ssh_pair_windows : R.string.ssh_pair_use);
            useDevice.setTextColor(AndroidUiTheme.TEXT);
            useDevice.setChecked(login == AndroidSshLogin.WINDOWS || paired != null);
            if (desk == null) form.addView(useDevice);
            pairingHint = AndroidUiTheme.createSectionSubtitle(this, "");
            form.addView(pairingHint);
            repairPairing = button(getString(login == AndroidSshLogin.WINDOWS ?
                R.string.ssh_repair_windows : R.string.ssh_repair_unix), v -> repairLogin());
            AndroidUiTheme.styleInlineAction(this, repairPairing, true);
            form.addView(repairPairing);
        }
        LinearLayout manual = new LinearLayout(this);
        manual.setOrientation(LinearLayout.VERTICAL);
        form.addView(manual);
        manual.addView(AndroidUiTheme.createSectionSubtitle(this, getString(login.guidance)));
        username = field(getString(login.usernameHint), false); addLoginField(manual, username);
        username.setText(getSharedPreferences("ssh_target_accounts", MODE_PRIVATE).getString(hostAlias(), ""));
        password = field(getString(R.string.ssh_password_hint), true); addLoginField(manual, password);
        chooseKey = button(getString(R.string.ssh_key_button), v -> {
            Intent picker = new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("*/*").addCategory(Intent.CATEGORY_OPENABLE)
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            try { startActivityForResult(picker, 7101); }
            catch (android.content.ActivityNotFoundException ex) { status.setText("系统没有可用的文件选择器，请使用密码登录或启用文件应用。"); }
        });
        manual.addView(chooseKey);
        usePassword = button("改用密码登录", v -> {
            clearPrivateKey();
            status.setText(R.string.ssh_password_mode);
        });
        AndroidUiTheme.styleInlineAction(this, usePassword, true);
        usePassword.setVisibility(View.GONE);
        manual.addView(usePassword);
        keyHelp = AndroidUiTheme.createSectionSubtitle(this, getString(R.string.ssh_login_key_help));
        manual.addView(keyHelp);
        // The system picker can stop our Activity and clears transient credentials.
        // Ask for an unsaved relay device key after choosing the SSH authentication method.
        deviceKey = field(getString(R.string.ssh_device_key), true);
        if (desk != null) deviceKey.setText(takeDeviceKey(getIntent()));
        if (direct == null || desk != null) addLoginField(form, deviceKey);
        if (direct == null) {
            updateSavedKey = new android.widget.CheckBox(this);
            updateSavedKey.setTextColor(AndroidUiTheme.TEXT);
            updateSavedKey.setMinHeight(AndroidDisplay.dp(this, 48));
            form.addView(updateSavedKey);
            deviceKey.addTextChangedListener(new android.text.TextWatcher() {
                public void beforeTextChanged(CharSequence s, int start, int count, int after) { }
                public void onTextChanged(CharSequence s, int start, int before, int count) { }
                public void afterTextChanged(android.text.Editable s) { showUpdateOption(); }
            });
            refreshKeyField();
        }
        if (pairingScope != null) {
            if (login != AndroidSshLogin.WINDOWS) {
                registerPhone = new android.widget.CheckBox(this);
                registerPhone.setText(R.string.ssh_pair_unix);
                registerPhone.setTextColor(AndroidUiTheme.TEXT);
                manual.addView(registerPhone);
            }
            manual.setVisibility(useDevice.isChecked() ? View.GONE : View.VISIBLE);
            useDevice.setOnCheckedChangeListener((button, checked) -> {
                clearPrivateKey();
                password.setText("");
                manual.setVisibility(checked ? View.GONE : View.VISIBLE);
                refreshPairing();
            });
            refreshPairing();
        }
        reconnectCodex = new android.widget.CheckBox(this);
        reconnectCodex.setText(R.string.ssh_codex_auto_reconnect);
        reconnectCodex.setTextColor(AndroidUiTheme.TEXT);
        reconnectCodex.setChecked(true);
        reconnectCodex.setMinHeight(AndroidDisplay.dp(this, 48));
        form.addView(reconnectCodex);
        form.addView(AndroidUiTheme.createSectionSubtitle(this, "开启时，登录凭据仅在本次 Codex 会话内暂存于内存。不会重发消息。"));
        moreSettings = button("更多设置 ▸", v -> setAdvanced(advanced.getVisibility() != View.VISIBLE));
        AndroidUiTheme.styleInlineAction(this, moreSettings, true);
        setAdvanced(false);
        form.addView(moreSettings); form.addView(advanced);
        advanced.addView(button("查看 / 管理主机身份", v -> showHostIdentity()));
        loginScroll.addView(form); loginPanel.addView(loginScroll, new LinearLayout.LayoutParams(-1, 0, 1));
        LinearLayout loginActions = new LinearLayout(this);
        loginActions.setPadding(pad / 2, pad / 2, pad / 2, pad / 2);
        loginActions.setBackgroundColor(AndroidUiTheme.SURFACE);
        connect = button("连接终端", v -> startConnection(false));
        AndroidUiTheme.styleButton(this, connect, AndroidUiTheme.ButtonRole.PRIMARY);
        Button codex = button("Codex 会话", v -> startConnection(true));
        for (Button action : new Button[]{ connect, codex }) {
            action.setPadding(pad / 3, action.getPaddingTop(), pad / 3, action.getPaddingBottom());
            loginActions.addView(action, new LinearLayout.LayoutParams(0, -1, 1));
        }
        loginPanel.addView(loginActions); root.addView(loginPanel, new LinearLayout.LayoutParams(-1, 0, 1));
        terminalPanel = new LinearLayout(this); terminalPanel.setOrientation(LinearLayout.VERTICAL);
        terminalPanel.setVisibility(View.GONE);
        terminalActions = new HorizontalScrollView(this);
        LinearLayout keys = new LinearLayout(this); keys.setOrientation(LinearLayout.HORIZONTAL);
        String[] names = {"键盘", "Ctrl", "Tab", "Esc", "←", "↑", "↓", "→"};
        String[] codes = {"keyboard", "ctrl", "tab", "esc", "left", "up", "down", "right"};
        for (int i = 0; i < names.length; i++) {
            final String code = codes[i];
            Button key = button(names[i], v -> {
                terminal.requestFocus(); terminal.evaluateJavascript("sshKey(" + JSONObject.quote(code) + ")", null);
                if (code.equals("keyboard")) {
                    android.view.inputmethod.InputMethodManager ime = (android.view.inputmethod.InputMethodManager)
                        getSystemService(Context.INPUT_METHOD_SERVICE);
                    if (ime != null) ime.showSoftInput(terminal, android.view.inputmethod.InputMethodManager.SHOW_IMPLICIT);
                }
            });
            key.setContentDescription("SSH " + names[i]); keys.addView(key);
            if (code.equals("ctrl")) ctrl = key;
        }
        keys.addView(button("断开", v -> disconnect("SSH 已断开；未发送的输入已丢弃。")));
        Button copy = button("复制", v -> terminal.evaluateJavascript("sshCopy()", null));
        copy.setContentDescription("复制终端所选文字；Ctrl+C 是远端中断，不是复制"); keys.addView(copy);
        keys.addView(button("粘贴", v -> pasteClipboard()));
        keys.addView(button("账号登录", v -> {
            AndroidSshConnection current = connection;
            if (current == null) return;
            new AlertDialog.Builder(this).setTitle("在当前 SSH 终端使用开发工具")
                .setItems(new String[]{"打开 Codex（使用此机账号）", "打开 Claude Code（使用此机账号）", "在此机登录 Codex", "在此机登录 Claude Code"}, (dialog, index) -> {
                    if (destroyed || connection != current) return;
                    String command = new String[]{"codex", "claude", DeveloperLogin.CODEX, DeveloperLogin.CLAUDE}[index];
                    String encoded = android.util.Base64.encodeToString(command.getBytes(java.nio.charset.StandardCharsets.UTF_8), android.util.Base64.NO_WRAP);
                    terminal.evaluateJavascript("sshPaste(" + JSONObject.quote(encoded) + ")", null);
                    status.setText(R.string.ssh_command_ready);
                }).setNegativeButton("关闭", null).show();
        }));
        terminalActions.addView(keys); terminalPanel.addView(terminalActions);
        transcriptActions = new LinearLayout(this);
        transcriptActions.addView(button("返回登录", v -> disconnect("SSH 已结束。可重新登录。")));
        transcriptActions.addView(button("复制", v -> terminal.evaluateJavascript("sshCopy()", null)));
        transcriptActions.setVisibility(View.GONE);
        terminalPanel.addView(transcriptActions);
        root.addView(terminalPanel, new LinearLayout.LayoutParams(-1, 0, 1));
        setContentView(root); root.requestApplyInsets();
    }

    // The native login form and Codex do not need xterm. Cold WebView startup
    // can stall the window transition if it runs synchronously in onCreate.
    void prepareTerminal() {
        if (destroyed || terminal != null || terminalPanel == null) return;
        try {
            terminal = new WebView(this);
            configureTerminal();
            terminalPanel.addView(terminal, 0, new LinearLayout.LayoutParams(-1, 0, 1));
            terminal.loadUrl(ORIGIN + "terminal.html");
            ui.postDelayed(() -> { if (!destroyed && !pageReady) terminalUnavailable(); }, 10000);
        } catch (RuntimeException unavailable) {
            terminalUnavailable();
        }
    }

    private void cancelTerminalOpen() {
        if (!openingTerminal) return;
        openingTerminal = false;
        loginPanel.setVisibility(View.VISIBLE);
        status.setText("SSH · " + deviceName);
    }

    @android.annotation.SuppressLint("SetJavaScriptEnabled") // Fixed packaged terminal only; no remote HTML/navigation/URL.
    private void configureTerminal() {
        WebSettings settings = terminal.getSettings();
        settings.setJavaScriptEnabled(true); settings.setAllowFileAccess(false); settings.setAllowContentAccess(false);
        settings.setBlockNetworkLoads(true); settings.setDomStorageEnabled(false);
        settings.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
        settings.setJavaScriptCanOpenWindowsAutomatically(false);
        terminal.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO_EXCLUDE_DESCENDANTS);
        terminal.setSaveEnabled(false);
        terminal.addJavascriptInterface(new Bridge(), "RemoteSsh");
        terminal.setWebViewClient(new WebViewClient() {
            @Override public void onPageFinished(WebView view, String url) {
                if (!ORIGIN.concat("terminal.html").equals(url)) { terminalUnavailable(); return; }
                view.evaluateJavascript("typeof window.sshOutput === 'function' && typeof ResizeObserver === 'function'",
                    value -> { if (!destroyed && !"true".equals(value)) terminalUnavailable(); });
            }
            @Override public void onReceivedError(WebView view, WebResourceRequest request, android.webkit.WebResourceError error) {
                if (request.isForMainFrame()) terminalUnavailable();
            }
            @Override public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) { return true; }
            @Override public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
                String url = request.getUrl().toString();
                String file = url.startsWith(ORIGIN) ? url.substring(ORIGIN.length()) : "";
                if (file.matches("terminal\\.(html|js|css)|xterm\\.(js|css)|addon-fit\\.js|compat\\.js")) {
                    try { return new WebResourceResponse(file.endsWith("html") ? "text/html" :
                        file.endsWith("css") ? "text/css" : "application/javascript", "UTF-8", getAssets().open("ssh/" + file)); }
                    catch (IOException ignored) { }
                }
                return new WebResourceResponse("text/plain", "UTF-8", new ByteArrayInputStream(new byte[0]));
            }
            @Override public boolean onRenderProcessGone(WebView view, android.webkit.RenderProcessGoneDetail detail) {
                terminalUnavailable("终端显示进程已退出，请重新打开 SSH 终端。");
                if (view.getParent() instanceof android.view.ViewGroup parent) parent.removeView(view);
                view.destroy();
                if (terminal == view) terminal = null;
                return true;
            }
        });
    }

    private void terminalUnavailable() {
        terminalUnavailable("终端组件加载失败，请更新或启用 Android System WebView 后重新打开。");
    }

    private void terminalUnavailable(String note) {
        pageReady = false;
        if (connect != null) connect.setEnabled(false);
        if (!destroyed && codexView == null) disconnect(note);
    }

    private void repairLogin() {
        if (connection != null || pairing != null || identityBusy || paired == null) return;
        setAdvanced(false);
        if (login == AndroidSshLogin.WINDOWS) {
            renewPairing = true;
            useDevice.setChecked(true);
            refreshPairing();
            deviceKey.requestFocus();
        } else {
            useDevice.setChecked(false);
            username.setText(paired.user);
            registerPhone.setChecked(true);
            password.requestFocus();
        }
    }

    private void refreshPairing() {
        if (useDevice == null) return;
        repairPairing.setVisibility(paired != null && useDevice.isChecked() && !renewPairing
            ? View.VISIBLE : View.GONE);
        if (login != AndroidSshLogin.WINDOWS) {
            useDevice.setVisibility(paired == null ? View.GONE : View.VISIBLE);
            pairingHint.setVisibility(paired != null && useDevice.isChecked() ? View.VISIBLE : View.GONE);
            if (paired != null) pairingHint.setText(getString(authorizationFailed ?
                R.string.ssh_pair_invalid : R.string.ssh_pair_unix_ready, paired.user));
            return;
        }
        boolean pending = paired == null || renewPairing;
        deviceKey.setVisibility(desk == null || pending ? View.VISIBLE : View.GONE);
        pairingHint.setVisibility(useDevice.isChecked() ? View.VISIBLE : View.GONE);
        pairingHint.setText(pending ? getString(R.string.ssh_pair_first) :
            getString(authorizationFailed ? R.string.ssh_pair_invalid : R.string.ssh_pair_ready, paired.user));
    }

    private void cancelPairing() {
        AndroidRelayNetworkSelector.Dial old = pairing;
        pairing = null;
        if (old != null) AndroidRelay.thread("PairClose", old::close).start();
        if (pairTimeout != null) { ui.removeCallbacks(pairTimeout); pairTimeout = null; }
        if (pairingDialog != null) { pairingDialog.dismiss(); pairingDialog = null; }
    }

    private void requestPairing(boolean asCodex, String key) {
        AndroidRelayNetworkSelector.Dial attempt = new AndroidRelayNetworkSelector.Dial();
        pairing = attempt;
        AndroidRelay.Options relay = target;
        pairingDialog = new AlertDialog.Builder(this).setTitle("配对 Windows · " + deviceName)
            .setMessage("正在验证设备密钥…").setNegativeButton("取消", (d,w) -> cancelPairing())
            .setOnCancelListener(d -> cancelPairing()).show();
        pairingDialog.setCanceledOnTouchOutside(false);
        pairTimeout = () -> {
            if (pairing == attempt) {
                cancelPairing();
                status.setText(R.string.ssh_pair_expired);
            }
        };
        ui.postDelayed(pairTimeout, 95000);
        AndroidRelay.thread("SshPair", () -> {
            try {
                var profile = AndroidSshPairing.request(getApplicationContext(), attempt, relay, desk, pairingId, key,
                    code -> ui.post(() -> {
                        if (pairing == attempt) pairingDialog.setMessage(getString(R.string.ssh_pair_code, code));
                    }), () -> {
                        if (destroyed || !foreground || pairing != attempt) throw new IOException("配对已取消。");
                    });
                ui.post(() -> {
                    if (pairing != attempt || destroyed || !foreground) return;
                    cancelPairing();
                    paired = profile;
                    alternateScope = alternatePin = null;
                    authorizationFailed = false;
                    renewPairing = false;
                    if (desk != null) direct = new AndroidDirectSshTarget(desk.host, paired.port);
                    refreshPairing();
                    startConnection(asCodex);
                });
            } catch (Exception ex) {
                String reason = ex instanceof AndroidSelfConnectionGuard.Rejected ? AndroidSelfConnectionGuard.SELF_MESSAGE :
                    ex instanceof java.net.SocketTimeoutException ? getString(R.string.ssh_pair_expired) :
                    ex instanceof IOException && ex.getMessage() != null && ex.getMessage().matches(".*[\\p{IsHan}].*")
                        ? ex.getMessage() : "无法配对，请核对设备密钥、RemoteDesk 端口和 Windows SSH 设置。";
                ui.post(() -> {
                    if (pairing != attempt || destroyed) return;
                    cancelPairing();
                    if (ex instanceof AndroidSshProtocol.DeviceKeyRejected) rejectDeviceKey();
                    status.setText(reason);
                });
            }
        }).start();
    }

    private void startConnection(boolean asCodex) {
        startConnection(asCodex, null);
    }

    private void startConnection(boolean asCodex, String approvedUser) {
        if (connection != null || codexView != null || openingTerminal || identityBusy || pairing != null) return;
        if (readingKey) { status.setText(R.string.ssh_key_reading); return; }
        if (direct == null) try {
            AndroidRelay.Options saved = AndroidRelaySettings.load(this);
            if (saved == null || !saved.tlsCertificateSha256.equals(target.tlsCertificateSha256))
                throw new IOException("服务器登录已变化");
            // An existing document task may outlive logout/re-login. Never
            // reconnect using credentials cached in that old activity.
            target = saved.target(target.deviceId);
            refreshSavedDevice();
        } catch (Exception ex) {
            disconnect("服务器登录已变化，请从在线列表重新打开 SSH。"); return;
        }
        boolean managed = useDevice != null && useDevice.isChecked();
        String key = deviceKey.length() == 0 && !requireDeviceKey && savedNode != null
            ? savedNode.password : deviceKey.getText().toString();
        if (managed && login == AndroidSshLogin.WINDOWS && (paired == null || renewPairing)) {
            if (key.trim().isEmpty() || key.length() > 4096) {
                loginError(deviceKey, R.string.ssh_device_key_required);
                return;
            }
            requestPairing(asCodex, key);
            return;
        }
        if (managed && paired == null) return;
        String user = managed ? paired.user : username.getText().toString().trim();
        switch (AndroidSshLogin.validate(user, password.length(), managed || selectedPrivateKey != null, direct == null,
                key.trim().isEmpty() ? 0 : key.length())) {
            case USERNAME: loginError(username, R.string.ssh_user_required); return;
            case PASSWORD: loginError(password, R.string.ssh_password_required); return;
            case CREDENTIAL_LENGTH: loginError(password, R.string.ssh_secret_too_long); return;
            case DEVICE_KEY:
                loginError(deviceKey, R.string.ssh_device_key_required);
                return;
            case NONE: break;
        }
        if (!asCodex && !pageReady) {
            openingTerminal = true;
            status.setText("正在加载终端，尚未连接…");
            loginPanel.setVisibility(View.INVISIBLE);
            // Let the loading status render first. No credentials leave the
            // form until the page is ready and validation runs again.
            root.postOnAnimation(() -> ui.post(() -> {
                if (openingTerminal && foreground && !destroyed) prepareTerminal();
            }));
            return;
        }
        boolean register = !managed && registerPhone != null && registerPhone.isChecked();
        if (register && !user.equals(approvedUser)) {
            try { new AndroidSshPairing.Profile(user, 0); }
            catch (IOException ex) { loginError(username, R.string.ssh_user_required); return; }
            new AlertDialog.Builder(this).setTitle("为这台手机开通 SSH 登录？")
                .setMessage(getString(R.string.ssh_pair_unix_confirm, user, deviceName))
                .setNegativeButton("取消", null).setPositiveButton("登记并连接", (d,w) -> {
                    if (foreground && !destroyed) startConnection(asCodex, user);
                }).show();
            return;
        }
        byte[] secret = managed ? new byte[0] : password.getText().toString().getBytes(StandardCharsets.UTF_8);
        String sessionId = java.util.UUID.randomUUID().toString();
        Intent recall = direct == null ? recallIntent(this, target, deviceName)
            .putExtra("sshPlatform", getIntent().getStringExtra("sshPlatform")) :
            desk != null ? windowsIntent(this, desk, pairingId) : directIntent(this, direct, login == AndroidSshLogin.WSL);
        if (direct == null && getIntent().hasExtra("parentDeviceId")) recall.putExtra("parentDeviceId", getIntent().getStringExtra("parentDeviceId"));
        String sessionName = (asCodex ? "Codex" : "SSH") + " · " + deviceName;
        if (!AndroidSshKeepAliveService.keep(this, sessionId, sessionName, recall,
                () -> ui.post(() -> { if (sessionId.equals(keepAliveId)) disconnect("SSH 已断开（通知、系统服务或服务器登录状态已变化）。"); }))) {
            Arrays.fill(secret, (byte) 0);
            status.setText(R.string.ssh_keepalive_unavailable);
            return;
        }
        keepAliveId = sessionId;
        sessionScope = managed ? AndroidSshPairing.signer(alternateScope == null ? pairingScope : alternateScope, user) : null;
        sessionPhoneKey = managed ? paired.fingerprint : null;
        var update = updateSavedKey != null && updateSavedKey.isChecked() && savedNode != null &&
            !key.equals(savedNode.password) ? savedNode : null;
        if (updateSavedKey != null) updateSavedKey.setChecked(false);
        if (register) registerPhone.setChecked(false);
        ++selectionGeneration; // A pending provider read must not replace the chosen authentication mode.
        password.setText(""); deviceKey.setText("");
        if (asCodex) {
            try {
                codexView = new AndroidCodexView(this, new AndroidCodexView.Callbacks() {
                    public AndroidSshConnection imageConnection() { return connection; }
                    public boolean send(byte[] bytes) {
                        AndroidSshConnection current = connection;
                        return current != null && current.isCodexSession() && current.send(bytes);
                    }
                    public void initialized() {
                        codexOpened = true;
                        if (recovery != null) recovery.initialized(android.os.SystemClock.elapsedRealtime());
                    }
                    public void transportLost() {
                        AndroidSshConnection current = connection;
                        if (current != null) current.handshakeLost();
                    }
                    public void ack(int seq) { if (seq == outputSequence && outputWait != null) outputWait.countDown(); }
                    public void close(String note) { disconnect(note); }
                });
                root.addView(codexView.web, new LinearLayout.LayoutParams(-1, 0, 1));
            } catch (IOException | org.json.JSONException | RuntimeException ex) {
                Arrays.fill(secret, (byte)0); disconnect("Codex 会话组件无法加载。请检查应用安装和 Android System WebView。"); return;
            }
        }
        terminalActions.setVisibility(View.VISIBLE);
        transcriptActions.setVisibility(View.GONE);
        loginPanel.setVisibility(View.GONE); terminalPanel.setVisibility(asCodex ? View.GONE : View.VISIBLE);
        byte[] privateKey = selectedPrivateKey; selectedPrivateKey = null;
        updateKeyMode();
        if (asCodex && reconnectCodex.isChecked()) recovery = register ?
            new AndroidCodexRecovery(new byte[0], null) : new AndroidCodexRecovery(secret, privateKey);
        connectAttempt(asCodex, sessionId, key, user, secret, privateKey, managed ? alternatePin : null,
            register ? PairStep.REGISTER : PairStep.NONE, update);
    }

    private void connectAttempt(boolean asCodex, String sessionId, String key, String user,
                                byte[] secret, byte[] privateKey, String expectedFingerprint, PairStep step,
                                AndroidConnectionHistory.Node update) {
        final int sessionGeneration = ++inputGeneration;
        final AndroidCodexView panel = asCodex ? codexView : null;
        final AndroidRelay.Options relay = target;
        final String parent = getIntent().getStringExtra("parentDeviceId");
        final AndroidSshConnection[] owner = new AndroidSshConnection[1];
        AndroidSshConnection next = new AndroidSshConnection(this, new AndroidSshConnection.Listener() {
            private boolean current() { return !destroyed && connection == owner[0]; }
            @Override public void verifyRegistration(String fingerprint, String phoneFingerprint) {
                ui.post(() -> {
                    if (!current() || step != PairStep.REGISTER || fingerprint == null) return;
                    sessionScope = AndroidSshPairing.signer(pairingScope, user);
                    sessionPhoneKey = phoneFingerprint;
                    status.setText(R.string.ssh_pair_verifying);
                    connectAttempt(asCodex, sessionId, key, user, new byte[0], null, fingerprint, PairStep.VERIFY, update);
                });
            }
            @Override public void verified(AndroidSshPairing.Profile profile) {
                ui.post(() -> {
                    if (!current() || step != PairStep.VERIFY) return;
                    paired = profile;
                    authorizationFailed = false;
                    useDevice.setChecked(true);
                    refreshPairing();
                });
            }
            @Override public void pairingRejected(String text) {
                ui.post(() -> {
                    if (!current()) return;
                    if (paired != null && step == PairStep.NONE) {
                        authorizationFailed = true;
                        refreshPairing();
                    }
                    connectionEnded(text, false, sessionId, key, user);
                });
            }
            @Override public void deviceKeyRejected(String text) {
                ui.post(() -> {
                    if (!current()) return;
                    // The SSH identity and the device gate are independent. Do not
                    // erase a pairing or silently retry a rejected history entry.
                    connectionEnded(text, false, sessionId, key, user);
                    rejectDeviceKey();
                });
            }
            @Override public boolean confirmHostKey(String fingerprint) throws Exception {
                CountDownLatch wait = new CountDownLatch(1);
                java.util.concurrent.atomic.AtomicBoolean accepted = new java.util.concurrent.atomic.AtomicBoolean();
                ui.post(() -> {
                    if (!current()) { wait.countDown(); return; }
                    trustWait = wait;
                    trustDialog = new AlertDialog.Builder(AndroidSshTerminalActivity.this).setTitle("首次连接 SSH 主机")
                        .setMessage("目标：" + deviceName + "\n" + targetIdentity() + "\n\n主机指纹：\n" + fingerprint +
                            "\n\n请核对目标 sshd 指纹。确认后会保存，指纹变化时将拒绝连接。")
                        .setNegativeButton("取消", (d, w) -> wait.countDown())
                        .setPositiveButton("指纹一致，信任", (d, w) -> { if (current()) accepted.set(true); wait.countDown(); })
                        .setOnCancelListener(d -> wait.countDown()).show();
                });
                boolean completed = wait.await(60, TimeUnit.SECONDS);
                ui.post(() -> { if (trustWait == wait && trustDialog != null) { trustDialog.dismiss(); trustDialog = null; } });
                return completed && accepted.get() && current();
            }
            @Override public void status(String text) {
                ui.post(() -> {
                    if (!current()) return;
                    status.setText(text);
                    if (!asCodex) terminal.evaluateJavascript("sshEnabled(false," + sessionGeneration + ")", null);
                });
            }
            @Override public void connected() {
                if (!current()) return;
                // On the SSH worker, after host verification and channel open. Never
                // save during pairing, registration, an automatic retry or a failed login.
                int notice = 0;
                if (update != null) try {
                    notice = AndroidConnectionHistoryStore.updateSshDeviceKey(getApplicationContext(),
                        relay, parent, update, key) ? R.string.ssh_key_update_done : R.string.ssh_key_update_skipped;
                } catch (Exception unavailable) { notice = R.string.ssh_key_update_failed; }
                final int result = notice;
                ui.post(() -> {
                    if (!current()) return;
                    status.setText(R.string.ssh_channel_connected);
                    if (!asCodex) terminal.evaluateJavascript("sshEnabled(true," + sessionGeneration + ")", null);
                    if (result != 0) android.widget.Toast.makeText(getApplicationContext(), result, android.widget.Toast.LENGTH_LONG).show();
                    if (result == R.string.ssh_key_update_done || (savedNode != null && savedNode.password.equals(key))) {
                        requireDeviceKey = false;
                        refreshKeyField();
                    }
                    if (sessionScope != null && authorizationFailed) { authorizationFailed = false; refreshPairing(); }
                    sshConnected = true;
                    AndroidSshKeepAliveService.markConnected(sessionId);
                    devicesButton.setContentDescription("返回设备列表，保持" + (asCodex ? " Codex 会话" : " SSH 连接"));
                    if (codexView != null) codexView.connected(user + "@" + deviceName);
                    android.content.SharedPreferences accounts = getSharedPreferences("ssh_target_accounts", MODE_PRIVATE);
                    String alias = hostAlias();
                    if (accounts.contains(alias) || accounts.getAll().size() < 256) accounts.edit().putString(alias, user).apply();
                });
            }
            @Override public void output(byte[] bytes) throws Exception {
                CountDownLatch wait = new CountDownLatch(1);
                String encoded = Base64.getEncoder().encodeToString(bytes);
                Arrays.fill(bytes, (byte) 0);
                ui.post(() -> {
                    if (!current()) wait.countDown();
                    else {
                        // Publish only on the UI thread after checking this exact
                        // connection. A late old reader must never replace the
                        // current session's ACK latch or sequence after reconnect.
                        outputWait = wait;
                        pendingOutput = encoded;
                        pendingSequence = ++outputSequence;
                        displayPendingOutput();
                    }
                });
                AndroidSshOutputTimeout timeout = new AndroidSshOutputTimeout();
                while (!wait.await(AndroidSshOutputTimeout.POLL_MS, TimeUnit.MILLISECONDS) && current()) {
                    // Keep this one chunk until JavaScript can parse it. The UI may
                    // be in the background or waiting for a native confirm dialog.
                    var action = timeout.poll(foreground, panel != null && panel.waitingForConfirmation(),
                        owner[0].outputEnded());
                    if (action == AndroidSshOutputTimeout.Action.FLUSH_FINAL) {
                        // Post before the next read and the close notification. Both JS
                        // bridges deduplicate by sequence if onStart raced this flush.
                        ui.post(() -> {
                            if (current() && outputWait == wait) submitPendingOutput();
                        });
                        break;
                    }
                    if (action == AndroidSshOutputTimeout.Action.TIMEOUT)
                        throw new IOException("终端显示未响应，SSH 已断开。");
                }
                ui.post(() -> { if (current() && outputWait == wait) pendingOutput = null; });
            }
            @Override public void ended(String text, boolean transientFailure) {
                ui.post(() -> { if (current()) connectionEnded(text, transientFailure, sessionId, key, user); });
            }
        }, asCodex, expectedFingerprint, sessionScope, sessionPhoneKey);
        if (step != PairStep.NONE) next.unixRegistration(pairingScope, step == PairStep.VERIFY);
        // Listener callbacks must be fenced to the exact session, never a later retry.
        owner[0] = next;
        connection = next;
        if (direct == null) next.start(target, key, user, secret, privateKey);
        else next.startDirect(direct, user, secret, privateKey);
    }

    private void connectionEnded(String reason, boolean transientFailure, String sessionId, String key, String user) {
        AndroidSshConnection old = connection;
        if (destroyed || old == null || !sessionId.equals(keepAliveId)) return;
        if (!old.isCodexSession() && sshConnected && pageReady && terminal != null) {
            finishConnection(reason, true);
            terminalActions.setVisibility(View.GONE);
            transcriptActions.setVisibility(View.VISIBLE);
            return;
        }
        if (!codexOpened || codexView == null) { disconnect(reason); return; }
        String pin = old.hostFingerprint();
        AndroidCodexRecovery state = recovery;
        int delay = transientFailure && state != null && pin != null ?
            state.nextDelay(android.os.SystemClock.elapsedRealtime()) : -1;
        if (delay < 0) {
            finishConnection(reason + " 点上方状态可返回登录。", true);
            return;
        }
        // Release the old queues and latches before opening another transport.
        connection = null;
        sshConnected = false;
        pendingOutput = null;
        if (outputWait != null) { outputWait.countDown(); outputWait = null; }
        old.close();
        status.setText(getString(R.string.ssh_codex_reconnecting, state.attempts(), state.limit()));
        codexView.reconnecting(state.attempts(), state.limit());
        pendingRetry = () -> {
            pendingRetry = null;
            if (destroyed || recovery != state || codexView == null || !sessionId.equals(keepAliveId)) return;
            if (direct == null) try {
                if (!AndroidRelaySettings.sameSshLogin(target, AndroidRelaySettings.load(this))) {
                    disconnect("服务器登录已变化，请从在线列表重新打开 SSH。"); return;
                }
            } catch (Exception failure) {
                disconnect("无法确认服务器登录，已停止重连。"); return;
            }
            connectAttempt(true, sessionId, key, user, state.password(), state.privateKey(), pin, PairStep.NONE, null);
        };
        ui.postDelayed(pendingRetry, delay);
    }

    private void displayPendingOutput() {
        if (foreground) submitPendingOutput();
    }

    private void submitPendingOutput() {
        if (destroyed || pendingOutput == null || outputWait == null || outputWait.getCount() == 0) return;
        if (codexView != null) codexView.output(pendingOutput, pendingSequence);
        else if (pageReady) terminal.evaluateJavascript("sshOutput('" + pendingOutput + "'," + pendingSequence + ")", null);
    }

    @Override protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        if (desk != null && getIntent().getData().equals(intent.getData())) {
            String key = takeDeviceKey(intent);
            if (connection == null && pairing == null && !key.isEmpty()) deviceKey.setText(key);
        }
        if (target != null && target.deviceId.equals(intent.getStringExtra("deviceId")) &&
                target.tlsCertificateSha256.equals(intent.getStringExtra("relayPin"))) setIntent(intent);
    }

    @Override protected void onStart() {
        super.onStart(); foreground = true;
        if ((connection != null || pendingRetry != null) && direct == null) {
            try {
                AndroidRelay.Options saved = AndroidRelaySettings.load(this);
                if (!AndroidRelaySettings.sameSshLogin(target, saved)) disconnect("服务器登录已变化，SSH 已断开。");
            } catch (Exception ex) { disconnect("无法确认服务器登录，SSH 已断开。"); }
        }
        if (codexView == null && terminal != null && pageReady) terminal.evaluateJavascript("sshEnabled(" + sshConnected + "," + inputGeneration + ")", null);
        displayPendingOutput();
    }

    private void setAdvanced(boolean expanded) {
        advanced.setVisibility(expanded ? View.VISIBLE : View.GONE);
        moreSettings.setText(expanded ? "收起更多设置 ▾" : "更多设置 ▸");
        moreSettings.setContentDescription((expanded ? "收起" : "展开") + "主机身份设置");
    }

    private void returnToDevices() {
        Intent home = Intent.makeMainActivity(new android.content.ComponentName(this, MainActivity.class));
        home.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_REORDER_TO_FRONT | Intent.FLAG_ACTIVITY_SINGLE_TOP)
            .putExtra(MainActivity.EXTRA_SSH_RELAY_ROUTE, direct == null);
        startActivity(home);
        if (!sshConnected && !(codexOpened && recovery != null)) finish();
    }

    private void leaveTerminal() {
        if (openingTerminal) { cancelTerminalOpen(); return; }
        AndroidCodexView panel = codexView;
        if (panel != null && (sshConnected || codexOpened)) {
            if (handlingWebBack) return;
            handlingWebBack = true;
            panel.web.evaluateJavascript("typeof codexBack === 'function' && codexBack()", consumed -> {
                handlingWebBack = false;
                if (foreground && codexView == panel && !"true".equals(consumed)) returnToDevices();
            });
        } else if (connection == null && advanced != null && advanced.getVisibility() == View.VISIBLE) {
            setAdvanced(false);
        } else returnToDevices();
    }
    @SuppressWarnings("deprecation") // API 26–32 fallback; newer Android uses the registered dispatcher.
    @Override public void onBackPressed() { leaveTerminal(); }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request == AndroidCodexView.IMAGE_REQUEST) {
            if (codexView != null) codexView.finishImageSelection(result == RESULT_OK ? data : null);
            return;
        }
        if (request != 7101 || result != RESULT_OK || data == null || data.getData() == null) return;
        clearPrivateKey();
        final int generation = selectionGeneration;
        final android.net.Uri uri = data.getData();
        readingKey = true;
        password.setText("");
        updateKeyMode();
        status.setText(R.string.ssh_key_reading);
        AndroidRelay.thread("SshSelectedKey", () -> {
            byte[] bytes = null;
            try (java.io.InputStream stream = getContentResolver().openInputStream(uri)) {
                if (stream == null) throw new IOException("不可读取");
                bytes = AndroidSshProtocol.readPrivateKey(stream);
            } catch (Exception ignored) { }
            boolean publicKey = bytes != null && AndroidSshProtocol.isPublicKeyDocument(bytes);
            if (publicKey) Arrays.fill(bytes, (byte) 0);
            final byte[] selected = publicKey ? null : bytes;
            ui.post(() -> {
                if (destroyed || generation != selectionGeneration || connection != null) {
                    if (selected != null) Arrays.fill(selected, (byte) 0); return;
                }
                readingKey = false;
                selectedPrivateKey = selected;
                updateKeyMode();
                status.setText(publicKey ? R.string.ssh_public_key_selected :
                    selected == null ? R.string.ssh_key_read_failed : R.string.ssh_key_selected);
            });
        }).start();
    }

    private void clearPrivateKey() {
        ++selectionGeneration; // Includes an explicit switch back to password while a provider is still reading.
        readingKey = false;
        if (selectedPrivateKey != null) {
            Arrays.fill(selectedPrivateKey, (byte) 0);
            selectedPrivateKey = null;
            // Never reuse a local key passphrase as an SSH password.
            password.setText("");
        }
        updateKeyMode();
    }

    private void updateKeyMode() {
        if (keyHelp == null) return;
        boolean usingKey = selectedPrivateKey != null;
        chooseKey.setEnabled(!readingKey);
        chooseKey.setText(usingKey ? R.string.ssh_change_key : R.string.ssh_key_button);
        usePassword.setVisibility(usingKey || readingKey ? View.VISIBLE : View.GONE);
        keyHelp.setText(usingKey ? R.string.ssh_key_passphrase_help : R.string.ssh_login_key_help);
        password.setEnabled(!readingKey);
        password.setError(null);
        password.setHint(usingKey ? R.string.ssh_key_hint : R.string.ssh_password_hint);
        password.setContentDescription(password.getHint());
    }

    private void loginError(EditText field, int message) {
        status.setText(message);
        field.setError(getString(message));
        field.requestFocus();
    }

    private void showHostIdentity() {
        if (connection != null || identityBusy) return;
        if (desk != null && paired == null) { status.setText(R.string.ssh_pair_first); return; }
        AndroidSshHostKeys keys = new AndroidSshHostKeys(this);
        String alias = hostAlias();
        String fingerprint = keys.get(alias);
        String phone = paired != null && !paired.fingerprint.isEmpty()
            ? "\n\n手机配对公钥指纹（撤销授权时核对）\n" + paired.fingerprint : "";
        AlertDialog.Builder dialog = new AlertDialog.Builder(this).setTitle("SSH 主机身份")
            .setMessage("目标：" + deviceName + "\n" + targetIdentity() + "\n\n" +
                (fingerprint.isEmpty() ? "尚未保存 SSH 主机身份。首次连接必须核对并确认指纹。" : "SSH 主机指纹\n" + fingerprint +
                    (direct == null ? "\n\n此身份用于此中继与设备的 SSH 服务。" : "\n\n此身份用于此地址和端口的 SSH 服务。")) + phone)
            .setNegativeButton("关闭",null);
        if (!fingerprint.isEmpty()) dialog.setNeutralButton("忘记此身份",(d,w) -> {
            if (connection != null) return;
            new AlertDialog.Builder(this).setTitle("忘记此 SSH 主机身份？")
                .setMessage("仅在已通过独立可信渠道核实目标重装或主机密钥变更后继续。忘记后，下次连接仍须确认新指纹。不会修改其他设备或中继管理员的信任。")
                .setNegativeButton("取消",null).setPositiveButton("已核实，忘记",(confirm,which) -> {
                    if (connection != null || identityBusy) return;
                    identityBusy = true; connect.setEnabled(false);
                    AndroidRelay.thread("SshForgetIdentity",() -> {
                        boolean removed;
                        try { keys.forget(alias); removed = true; } catch (IOException ex) { removed = false; }
                        final boolean success = removed;
                        ui.post(() -> { if (!destroyed) { identityBusy = false; connect.setEnabled(pageReady || terminal == null);
                            if (success && alternateScope != null) {
                                alternateScope = alternatePin = null;
                                paired = null;
                                direct = desk;
                                refreshPairing();
                            }
                            status.setText(success ? "仅此设备的 SSH 主机身份已忘记；下次连接必须重新核实指纹。" : "无法忘记 SSH 主机身份，原身份保留。"); } });
                    }).start();
                }).show();
        });
        dialog.show();
    }

    private final class Bridge {
        @JavascriptInterface public void unavailable() { ui.post(() -> { if (!destroyed) terminalUnavailable(); }); }
        @JavascriptInterface public void ready() { ui.post(() -> {
            if (destroyed || terminal == null) return;
            pageReady = true;
            connect.setEnabled(!identityBusy);
            if (openingTerminal) {
                cancelTerminalOpen();
                if (foreground) startConnection(false);
            }
        }); }
        @JavascriptInterface public void input(String text, int generation) {
            AndroidSshConnection current = connection;
            if (!foreground || current == null || current.isCodexSession() || generation != inputGeneration || text == null || text.isEmpty()) return;
            if (text.length() > 8192) { ui.post(() -> { if (connection == current) disconnect("SSH 输入过长，未发送；会话已断开。"); }); return; }
            byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
            boolean sent = bytes.length <= 8192 && current.send(bytes);
            Arrays.fill(bytes, (byte) 0);
            if (!sent) ui.post(() -> { if (connection == current) disconnect("SSH 输入未发送（未就绪或队列已满）；为避免缺字误执行，会话已断开。"); });
        }
        @JavascriptInterface public void resize(int cols, int rows) { AndroidSshConnection current = connection; if (current != null && !current.isCodexSession()) current.resize(cols, rows); }
        @JavascriptInterface public void ack(int sequence) { ui.post(() -> {
            // Sequence and latch are a pair; compare them on the same thread
            // that publishes the next chunk, including after reconnect.
            if (codexView == null && sequence == outputSequence && outputWait != null) outputWait.countDown();
        }); }
        @JavascriptInterface public void ctrl(boolean enabled) { ui.post(() -> { if (!destroyed) ctrl.setText(enabled ? "Ctrl ✓" : "Ctrl"); }); }
        @JavascriptInterface public void copy(String text) { ui.post(() -> {
            if (destroyed || text == null || text.length() > 65536) return;
            if (text.isEmpty()) { android.widget.Toast.makeText(AndroidSshTerminalActivity.this,"请先长按选择终端文字",android.widget.Toast.LENGTH_SHORT).show(); return; }
            android.content.ClipboardManager clipboard = (android.content.ClipboardManager)getSystemService(CLIPBOARD_SERVICE);
            if (clipboard != null) clipboard.setPrimaryClip(android.content.ClipData.newPlainText("SSH 选择文字", text));
        }); }
        @JavascriptInterface public void chooseCopy(String text) { ui.post(() -> {
            if (destroyed || text == null || text.length() > 65536) return;
            TextView selectable = label(text); selectable.setTextIsSelectable(true);
            int padding = AndroidDisplay.dp(AndroidSshTerminalActivity.this,16);
            selectable.setPadding(padding,padding,padding,padding);
            ScrollView scroll = new ScrollView(AndroidSshTerminalActivity.this); scroll.addView(selectable);
            new AlertDialog.Builder(AndroidSshTerminalActivity.this).setTitle("长按选择终端文字")
                .setView(scroll).setNegativeButton("关闭",null).setPositiveButton("复制全部可见文字",(d,w)->copy(text)).show();
        }); }
    }

    private void pasteClipboard() {
        AndroidSshConnection current = connection;
        if (current == null) return;
        android.content.ClipboardManager clipboard = (android.content.ClipboardManager)getSystemService(CLIPBOARD_SERVICE);
        android.content.ClipData data = clipboard == null ? null : clipboard.getPrimaryClip();
        CharSequence content = data == null || data.getItemCount() == 0 ? null : data.getItemAt(0).getText();
        if (content == null || content.length() == 0) { status.setText("剪贴板没有可粘贴的文字。"); return; }
        String text = content.toString();
        byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
        if (bytes.length > 8192) { Arrays.fill(bytes,(byte)0); status.setText(R.string.ssh_paste_too_long); return; }
        String encoded = Base64.getEncoder().encodeToString(bytes); Arrays.fill(bytes,(byte)0);
        new AlertDialog.Builder(this).setTitle("发送剪贴板文字？")
            .setMessage("内容将发往当前 SSH 终端；换行或控制字符可能立即执行命令。\n\n" + text.substring(0,Math.min(400,text.length())) + (text.length()>400?"\n……":""))
            .setNegativeButton("取消",null).setPositiveButton("确认粘贴",(d,w)-> {
                if (!destroyed && connection == current) terminal.evaluateJavascript("sshPaste('"+encoded+"')",null);
            }).show();
    }

    private void disconnect(String message) {
        finishConnection(message, false);
    }

    private void finishConnection(String message, boolean keepTranscript) {
        cancelTerminalOpen();
        cancelPairing();
        sessionScope = null;
        AndroidSshConnection current = connection; connection = null;
        if (pendingRetry != null) { ui.removeCallbacks(pendingRetry); pendingRetry = null; }
        if (recovery != null) { recovery.close(); recovery = null; }
        handlingWebBack = false;
        if (devicesButton != null) devicesButton.setContentDescription("返回设备");
        if (keepTranscript && codexView != null) codexView.offline(message);
        else {
            codexOpened = false;
            if (codexView != null) { codexView.destroy(); codexView = null; }
        }
        sshConnected = false; pendingOutput = null;
        String previous = keepAliveId; keepAliveId = null;
        if (previous != null) AndroidSshKeepAliveService.release(this, previous);
        ++inputGeneration;
        if (trustWait != null) { trustWait.countDown(); trustWait = null; }
        if (outputWait != null) { outputWait.countDown(); outputWait = null; }
        if (trustDialog != null) { trustDialog.dismiss(); trustDialog = null; }
        if (current != null) current.close();
        if (terminal != null && !destroyed && pageReady) terminal.evaluateJavascript("sshEnabled(false," + inputGeneration + ")", null);
        if (status != null) status.setText(message);
        if (!keepTranscript && loginPanel != null) { loginPanel.setVisibility(View.VISIBLE); terminalPanel.setVisibility(View.GONE); }
    }
    @Override protected void onStop() {
        foreground = false;
        cancelTerminalOpen();
        cancelPairing();
        super.onStop();
        if (password != null) password.setText("");
        if (updateSavedKey != null) updateSavedKey.setChecked(false);
        if (deviceKey != null) deviceKey.setText("");
        if (selectedPrivateKey != null || readingKey) status.setText(R.string.ssh_key_cleared);
        clearPrivateKey();
        // Established SSH is owned by the visible foreground service, not by
        // page visibility. Explicit disconnect, task removal or destruction ends it.
    }
    @Override public void onWindowFocusChanged(boolean focused) {
        super.onWindowFocusChanged(focused);
        if (focused) AndroidDisplay.configureEdgeToEdge(this, true);
    }
    @Override protected void onDestroy() {
        backHandler.setEnabled(false);
        destroyed = true; disconnect("SSH 已关闭。"); savedNode = null;
        clearPrivateKey();
        if (terminal != null) { terminal.removeJavascriptInterface("RemoteSsh"); terminal.destroy(); }
        ui.removeCallbacksAndMessages(null); super.onDestroy();
    }
    private TextView label(String text) { TextView v = new TextView(this); v.setText(text); v.setTextColor(AndroidUiTheme.TEXT); v.setTextSize(15); return v; }
    private void addLoginField(LinearLayout section, EditText field) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(-1, -2);
        params.topMargin = AndroidDisplay.dp(this, 8);
        section.addView(field, params);
    }
    private EditText field(String hint, boolean secret) {
        EditText field = new EditText(this); field.setHint(hint); field.setContentDescription(hint);
        field.setSingleLine(true); field.setInputType(InputType.TYPE_CLASS_TEXT |
            (secret ? InputType.TYPE_TEXT_VARIATION_PASSWORD : InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS));
        field.setSaveEnabled(false); field.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        AndroidUiTheme.styleInput(this, field); return field;
    }
    private Button button(String text, View.OnClickListener click) {
        Button button = new Button(this); button.setText(text); AndroidUiTheme.styleButton(this, button, AndroidUiTheme.ButtonRole.SECONDARY);
        button.setOnClickListener(click); return button;
    }
}
