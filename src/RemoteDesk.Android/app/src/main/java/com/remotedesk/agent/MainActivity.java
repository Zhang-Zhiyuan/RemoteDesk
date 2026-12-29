package com.remotedesk.agent;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.ActivityNotFoundException;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.ContentUris;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.database.Cursor;
import android.graphics.Color;
import android.graphics.Typeface;
import android.media.projection.MediaProjectionManager;
import android.media.projection.MediaProjectionConfig;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.CancellationSignal;
import android.os.Environment;
import android.os.OperationCanceledException;
import android.os.SystemClock;
import android.provider.MediaStore;
import android.provider.Settings;
import android.text.InputType;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import org.json.JSONObject;

import java.io.File;
import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.List;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    private static final int REQUEST_MEDIA_PROJECTION = 1001;
    private static final int REQUEST_HOST_NOTIFICATIONS = 1002;
    private static final int REQUEST_DISCOVERY_NOTIFICATIONS = 1003;
    private static final int REQUEST_RELAY_VIEWER = 1004;
    private static final String PREF_RELAY_PAGE = "devices.show_relay";
    private static final Object DISCOVERY_PREVIEW_LOCK = new Object();
    private static final String STATE_VIEWER_ADDRESS = "main.viewer_address";
    private static final String STATE_SCROLL_X = "main.scroll_x";
    private static final String STATE_SCROLL_Y = "main.scroll_y";
    private static final String STATE_PAGE = "main.page";
    private static final String STATE_PAGE_POSITIONS = "main.page_positions";
    static final String EXTRA_SSH_RELAY_ROUTE = "com.remotedesk.agent.extra.SSH_RELAY_ROUTE";
    private static final int CONTENT_MARGIN_DP = 16;
    private static final int CONTROL_SPACING_DP = 8;

    private final ExecutorService discoveryExecutor = Executors.newSingleThreadExecutor();
    private final ExecutorService receivedFilesExecutor = Executors.newSingleThreadExecutor();
    private final AndroidReceivedFilesLoadState receivedFilesLoad = new AndroidReceivedFilesLoadState();
    private AlertDialog receivedFilesLoadingDialog;
    private MediaProjectionManager projectionManager;
    private TextView statusView;
    private TextView readinessView;
    private EditText passwordEdit;
    private EditText viewerAddressEdit;
    private EditText viewerPasswordEdit;
    private Button startHostButton;
    private Button returnToDesktopButton;
    private TextView returnToDesktopHint;
    private Button stopButton;
    private Button presenceButton;
    private TextView presenceHint;
    private final AndroidHostLaunchPolicy hostLaunchPolicy = new AndroidHostLaunchPolicy();
    private final Runnable hostStartupCheck = this::checkHostStartup;
    private final AndroidHostStatusTracker hostStatusTracker = new AndroidHostStatusTracker();
    private final Runnable hostStatusCheck = this::checkHostStatus;
    private boolean activityResumed;
    private ScrollView scrollView;
    private LinearLayout mainContentLayout;
    private LinearLayout columnsLayout;
    private LinearLayout connectionColumn;
    private LinearLayout hostColumn;
    private final Button[] navigationButtons = new Button[3];
    private final int[] pagePositions = new int[4]; // Direct, relay, this device, settings.
    private final AndroidBackHandler backHandler = new AndroidBackHandler(this, this::backWithinMain);
    private LinearLayout activeSessions;
    private long sessionRevision = -1;
    private int selectedPage;
    private AndroidRelayPanel relayPanel;
    private AndroidConnectionHistoryPanel historyPanel;
    private AndroidLanDiscoveryPanel lanPanel;
    private LinearLayout deviceColumns, routeColumn, directForm, recentColumn;
    private Button directTab, relayTab;
    private boolean relaySelected;
    private AndroidConnectionHistory.Node filledDirectNode;
    private boolean autoFilledPort;
    private int viewerLaunchEpoch;
    private boolean historyRestored;
    private LinearLayout statusColumn;
    private int appliedContentWidth = -1;
    private static DatagramSocket discoverySocket;
    private static volatile boolean discoveryPreviewRunning;
    private static CountDownLatch discoveryPreviewStopped = new CountDownLatch(0);

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        AndroidDisplay.configureEdgeToEdge(this, true);
        projectionManager = (MediaProjectionManager) getSystemService(Context.MEDIA_PROJECTION_SERVICE);
        AndroidSessionLog.configure(this);
        AndroidSessionLog.info("MainActivity created; sdk=" + Build.VERSION.SDK_INT);
        AndroidSessionLog.info(AndroidVideoCodecDiagnostics.formatH264LogLine(
            AndroidVideoCodecDiagnostics.cachedH264Report()));

        statusView = new TextView(this);
        AndroidUiTheme.applyStatusBanner(
            this,
            statusView,
            getString(R.string.main_ready));

        readinessView = new TextView(this);
        AndroidUiTheme.styleReadiness(readinessView);

        passwordEdit = new EditText(this);
        passwordEdit.setHint("本机设备密钥");
        passwordEdit.setSingleLine(true);
        passwordEdit.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        passwordEdit.setSaveEnabled(false);
        passwordEdit.setText(AndroidPasswordStore.load(this));
        AndroidUiTheme.styleInput(this, passwordEdit);

        viewerAddressEdit = new EditText(this);
        viewerAddressEdit.setHint("IP / 主机名（端口可省略）");
        viewerAddressEdit.setSingleLine(true);
        viewerAddressEdit.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        AndroidUiTheme.styleInput(this, viewerAddressEdit);

        viewerPasswordEdit = new EditText(this);
        viewerPasswordEdit.setHint("远端设备密钥");
        viewerPasswordEdit.setSingleLine(true);
        viewerPasswordEdit.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        viewerPasswordEdit.setSaveEnabled(false);
        // A last-used key is not necessarily the key for the address selected now.
        // Restoring a device history entry fills both address and its own key.
        viewerPasswordEdit.setText("");
        AndroidUiTheme.styleInput(this, viewerPasswordEdit);
        viewerAddressEdit.addTextChangedListener(new android.text.TextWatcher() {
            public void beforeTextChanged(CharSequence s, int start, int count, int after) { }
            public void afterTextChanged(android.text.Editable s) { }
            public void onTextChanged(CharSequence address, int start, int before, int count) {
                autoFilledPort = false;
                if (filledDirectNode != null && !filledDirectNode.address().contentEquals(address)) {
                    if (filledDirectNode.password.contentEquals(viewerPasswordEdit.getText())) viewerPasswordEdit.setText("");
                    filledDirectNode = null;
                }
            }
        });
        viewerAddressEdit.setImeOptions(android.view.inputmethod.EditorInfo.IME_ACTION_NEXT);
        viewerPasswordEdit.setImeOptions(android.view.inputmethod.EditorInfo.IME_ACTION_GO);
        viewerPasswordEdit.setOnEditorActionListener((field, action, event) -> {
            if (action != android.view.inputmethod.EditorInfo.IME_ACTION_GO) return false;
            openViewer(); return true;
        });

        Button viewerButton = new Button(this);
        viewerButton.setText("控制远端");
        viewerButton.setOnClickListener(view -> openViewer());
        AndroidUiTheme.styleButton(
            this,
            viewerButton,
            AndroidUiTheme.ButtonRole.PRIMARY);

        startHostButton = new Button(this);
        startHostButton.setText("启动被控端");
        startHostButton.setOnClickListener(view -> requestProjection());
        AndroidUiTheme.styleButton(
            this,
            startHostButton,
            AndroidUiTheme.ButtonRole.PRIMARY);

        returnToDesktopButton = new Button(this);
        returnToDesktopButton.setText("返回桌面，保持被控");
        returnToDesktopButton.setOnClickListener(view -> returnToDesktop());
        AndroidUiTheme.styleButton(this, returnToDesktopButton, AndroidUiTheme.ButtonRole.PRIMARY);

        presenceButton = new Button(this);
        presenceButton.setText("后台保持设备发现");
        presenceButton.setOnClickListener(view -> startPresenceService());
        AndroidUiTheme.styleButton(
            this,
            presenceButton,
            AndroidUiTheme.ButtonRole.SECONDARY);

        stopButton = new Button(this);
        stopButton.setText("停止被控与后台发现");
        AndroidUiTheme.styleButton(
            this,
            stopButton,
            AndroidUiTheme.ButtonRole.DANGER);
        stopButton.setOnClickListener(view -> requestStopService());

        Button receivedFilesButton = new Button(this);
        receivedFilesButton.setText("查看接收文件");
        receivedFilesButton.setOnClickListener(view -> showReceivedFiles());
        AndroidUiTheme.styleButton(
            this,
            receivedFilesButton,
            AndroidUiTheme.ButtonRole.SECONDARY);

        Button accessibilityButton = new Button(this);
        accessibilityButton.setText("打开无障碍设置");
        accessibilityButton.setOnClickListener(view -> openAccessibilitySettings());
        AndroidUiTheme.styleButton(
            this,
            accessibilityButton,
            AndroidUiTheme.ButtonRole.SECONDARY);

        Button notificationButton = new Button(this);
        notificationButton.setText("打开通知设置");
        notificationButton.setOnClickListener(view -> openNotificationSettings());
        AndroidUiTheme.styleButton(
            this,
            notificationButton,
            AndroidUiTheme.ButtonRole.SECONDARY);

        Button batteryOptimizationButton = new Button(this);
        batteryOptimizationButton.setText("打开电池优化设置");
        batteryOptimizationButton.setOnClickListener(view -> openBatteryOptimizationSettings());
        AndroidUiTheme.styleButton(
            this,
            batteryOptimizationButton,
            AndroidUiTheme.ButtonRole.SECONDARY);

        Button diagnosticLogButton = new Button(this);
        diagnosticLogButton.setText("导出诊断日志");
        diagnosticLogButton.setOnClickListener(view -> exportDiagnosticLog());
        AndroidUiTheme.styleButton(
            this,
            diagnosticLogButton,
            AndroidUiTheme.ButtonRole.SECONDARY);

        Button clearDiagnosticLogButton = new Button(this);
        clearDiagnosticLogButton.setText("清空诊断日志");
        clearDiagnosticLogButton.setOnClickListener(view -> clearDiagnosticLog());
        AndroidUiTheme.styleButton(
            this,
            clearDiagnosticLogButton,
            AndroidUiTheme.ButtonRole.DANGER);

        Button copyConnectionInfoButton = new Button(this);
        copyConnectionInfoButton.setText("复制连接信息");
        copyConnectionInfoButton.setOnClickListener(view -> copyConnectionInfo());
        AndroidUiTheme.styleButton(
            this,
            copyConnectionInfoButton,
            AndroidUiTheme.ButtonRole.SECONDARY);

        Button refreshButton = new Button(this);
        refreshButton.setText("刷新状态");
        refreshButton.setOnClickListener(view -> updateStatusPanel(currentHeadline()));
        AndroidUiTheme.styleButton(
            this,
            refreshButton,
            AndroidUiTheme.ButtonRole.SECONDARY);

        connectionColumn = createVerticalColumn();
        activeSessions = new LinearLayout(this);
        activeSessions.setOrientation(LinearLayout.VERTICAL);
        activeSessions.setVisibility(View.GONE);
        addColumnView(connectionColumn, activeSessions);
        directTab = new Button(this);
        directTab.setText(R.string.connection_tab_direct);
        relayTab = new Button(this);
        relayTab.setText(R.string.connection_tab_relay);
        AndroidUiTheme.styleNavigationTab(this, directTab);
        AndroidUiTheme.styleNavigationTab(this, relayTab);
        directTab.setOnClickListener(v -> selectRoute(false, true));
        relayTab.setOnClickListener(v -> selectRoute(true, true));
        LinearLayout routes = new LinearLayout(this);
        routes.setBackground(AndroidUiTheme.shape(this, AndroidUiTheme.SURFACE_MUTED, 12, AndroidUiTheme.BORDER, 1));
        routes.setPadding(dp(3), dp(3), dp(3), dp(3));
        routes.addView(directTab, new LinearLayout.LayoutParams(0, -2, 1));
        routes.addView(relayTab, new LinearLayout.LayoutParams(0, -2, 1));
        addColumnView(connectionColumn, routes);
        deviceColumns = new LinearLayout(this);
        deviceColumns.setOrientation(LinearLayout.VERTICAL);
        addColumnView(connectionColumn, deviceColumns);
        routeColumn = new LinearLayout(this);
        routeColumn.setOrientation(LinearLayout.VERTICAL);
        recentColumn = new LinearLayout(this);
        recentColumn.setOrientation(LinearLayout.VERTICAL);
        deviceColumns.addView(routeColumn, new LinearLayout.LayoutParams(-1, -2));
        deviceColumns.addView(recentColumn, new LinearLayout.LayoutParams(-1, -2));
        deviceColumns.addOnLayoutChangeListener((v, l, t, r, b, ol, ot, or, ob) -> updateDeviceColumns(r - l));
        directForm = new LinearLayout(this);
        directForm.setOrientation(LinearLayout.VERTICAL);
        routeColumn.addView(directForm);
        addLabeledField(directForm, "远端地址", viewerAddressEdit);
        addLabeledField(directForm, "设备密钥", viewerPasswordEdit);
        Button directSsh = new Button(this);
        directSsh.setText(R.string.direct_ssh_action);
        AndroidUiTheme.styleButton(this, directSsh, AndroidUiTheme.ButtonRole.SECONDARY);
        directSsh.setOnClickListener(view -> {
            String address = viewerAddressEdit.getText().toString();
            RemoteEndpoint device = parseRemoteEndpoint(address, RemoteDeskProtocol.HOST_PORT);
            if (device == null && !address.trim().isEmpty()) {
                viewerAddressEdit.setError("请检查远端地址和端口");
                return;
            }
            AndroidDirectSshDialog.show(this, device, AndroidLanDevice.explicitPort(address),
                viewerPasswordEdit.getText().toString().trim(), filledDirectNode == null ? "" : filledDirectNode.deviceId);
        });
        addColumnView(directForm, AndroidUiTheme.actionRow(this, viewerButton, directSsh));
        historyPanel = new AndroidConnectionHistoryPanel(this, this::openHistoryViewer,
            this::fillHistoryNode, this::updateStatusPanel);
        addColumnView(recentColumn, historyPanel);
        lanPanel = new AndroidLanDiscoveryPanel(this, () -> viewerAddressEdit.getText().toString(), this::openDiscoveredViewer);
        addColumnView(recentColumn, lanPanel);
        relayPanel = new AndroidRelayPanel(this, this::openRelayViewer, address -> {
            selectRoute(false, true);
            viewerAddressEdit.setText(address);
            viewerPasswordEdit.setText(""); // A new address must not inherit the previous direct target's key.
            viewerAddressEdit.requestFocus();
            viewerAddressEdit.post(() -> viewerAddressEdit.requestRectangleOnScreen(
                new android.graphics.Rect(0, 0, viewerAddressEdit.getWidth(), viewerAddressEdit.getHeight()), true));
            Toast.makeText(this, "已填入最新地址和端口，确认设备密钥后点击连接；跨网可使用中转。", Toast.LENGTH_LONG).show();
        });
        routeColumn.addView(relayPanel);
        relayPanel.onBackStateChanged(this::updateBackHandler);
        selectRoute(getPreferences(MODE_PRIVATE).getBoolean(PREF_RELAY_PAGE, relayPanel.configured()), false);

        hostColumn = createVerticalColumn();
        addColumnView(
            hostColumn,
            AndroidUiTheme.createSectionTitle(this, "共享这台 Android"));
        addColumnView(
            hostColumn,
            AndroidUiTheme.createSectionSubtitle(
                this,
                "允许其他设备查看和操作此手机。启动后自动返回桌面。"));
        addLabeledField(hostColumn, "本机设备密钥", passwordEdit);
        CheckBox compatibleHost = new CheckBox(this);
        compatibleHost.setText("免重复录屏授权（无障碍兼容模式）");
        compatibleHost.setChecked(AndroidHostResume.compatibleSelected(this));
        compatibleHost.setEnabled(Build.VERSION.SDK_INT >= 30);
        compatibleHost.setOnCheckedChangeListener((button, checked) -> {
            if (RemoteDeskForegroundService.isHostRunning() && checked != AndroidHostResume.compatibleSelected(this)) {
                compatibleHost.setChecked(!checked);
                Toast.makeText(this, "请先停止被控，再切换模式。", Toast.LENGTH_SHORT).show();
                return;
            }
            getSharedPreferences(RemoteDeskForegroundService.PREFS_NAME, MODE_PRIVATE)
                .edit().putBoolean(AndroidHostResume.PREF_COMPATIBLE, checked).apply();
            if (!checked) AndroidHostResume.setArmed(this, false);
            updateStatusPanel(currentHeadline());
            if (RemoteDeskForegroundService.isServiceRunning()) {
                try {
                    startService(new Intent(this, RemoteDeskForegroundService.class)
                        .putExtra(RemoteDeskForegroundService.EXTRA_REFRESH_STATUS, true));
                } catch (RuntimeException ex) {
                    AndroidSessionLog.error("Could not refresh the host mode notification.", ex);
                }
            }
        });
        // Keep the main actions near the device key, before optional capture
        // and power settings. A small phone must not scroll past every option
        // just to start sharing or return to the desktop.
        addColumnView(hostColumn, startHostButton);
        addColumnView(hostColumn, returnToDesktopButton);
        returnToDesktopHint = AndroidUiTheme.createSectionSubtitle(this,
            "如果远端看到黑屏，请返回手机桌面。共享会继续运行。");
        addColumnView(hostColumn, returnToDesktopHint);
        addColumnView(hostColumn, stopButton);
        addColumnDivider(hostColumn);
        addColumnView(hostColumn, AndroidUiTheme.createSectionTitle(this, "被控选项"));
        addColumnView(hostColumn, AndroidUiTheme.createSectionSubtitle(this,
            "默认使用 H.264 流畅模式，录屏授权时请选择“整个屏幕”。远程触控与文本输入需要无障碍权限。"));
        addColumnView(hostColumn, compatibleHost);
        addColumnView(hostColumn, AndroidUiTheme.createSectionSubtitle(this,
            "Android 11 及以上可用。开启无障碍后不再弹录屏授权，锁屏后仍可连接，约 3 FPS；系统保护的内容除外。关闭此项使用 H.264 流畅模式。"));
        Button unlockPinButton = new Button(this);
        unlockPinButton.setText(R.string.manage_unlock_pin);
        AndroidUiTheme.styleButton(this, unlockPinButton, AndroidUiTheme.ButtonRole.SECONDARY);
        unlockPinButton.setOnClickListener(view -> configureUnlockPin());
        addColumnView(hostColumn, unlockPinButton);
        CheckBox keepScreenAwake = new CheckBox(this);
        keepScreenAwake.setText("远控连接期间保持屏幕亮起");
        keepScreenAwake.setChecked(RemoteDeskForegroundService.shouldKeepScreenAwake(this));
        keepScreenAwake.setOnCheckedChangeListener((button, checked) -> {
            getSharedPreferences(RemoteDeskForegroundService.PREFS_NAME, MODE_PRIVATE)
                .edit().putBoolean(RemoteDeskForegroundService.PREF_KEEP_SCREEN_AWAKE, checked).apply();
            if (RemoteDeskForegroundService.isServiceRunning()) {
                startService(new Intent(this, RemoteDeskForegroundService.class)
                    .putExtra(RemoteDeskForegroundService.EXTRA_REFRESH_POWER, true));
            }
        });
        addColumnView(hostColumn, keepScreenAwake);
        addColumnView(hostColumn, AndroidUiTheme.createSectionSubtitle(this,
            "无人连接时释放亮屏和性能锁，降低耗电及系统清理风险。兼容模式不依赖录屏授权；H.264 在锁屏后可能需要重新授权。"));
        addColumnView(hostColumn, presenceButton);
        presenceHint = AndroidUiTheme.createSectionSubtitle(this,
            "离开应用后，局域网设备仍可找到这台手机。");
        addColumnView(hostColumn, presenceHint);

        statusColumn = createVerticalColumn();
        Button accountPackage = new Button(this);
        accountPackage.setText(R.string.account_package_title);
        AndroidUiTheme.styleButton(this, accountPackage, AndroidUiTheme.ButtonRole.SECONDARY);
        accountPackage.setOnClickListener(view -> new AlertDialog.Builder(this)
            .setTitle(R.string.account_package_title).setMessage(R.string.account_package_guide)
            .setPositiveButton("知道了", null).show());
        addColumnView(statusColumn, AndroidUiTheme.createSectionTitle(this, "文件与连接"));
        addColumnView(statusColumn, receivedFilesButton);
        addColumnView(statusColumn, copyConnectionInfoButton);
        addColumnView(statusColumn, accountPackage);
        addColumnDivider(statusColumn);
        addColumnView(statusColumn, AndroidUiTheme.createSectionTitle(this, "系统权限"));
        addColumnView(statusColumn, accessibilityButton);
        addColumnView(statusColumn, notificationButton);
        addColumnView(statusColumn, batteryOptimizationButton);
        addColumnDivider(statusColumn);
        addColumnView(statusColumn, AndroidUiTheme.createSectionTitle(this, "本机状态与诊断"));
        addColumnView(statusColumn, readinessView);
        addColumnView(statusColumn, refreshButton);
        addColumnView(statusColumn, AndroidUiTheme.actionRow(this, diagnosticLogButton, clearDiagnosticLogButton));

        columnsLayout = new LinearLayout(this);
        columnsLayout.setOrientation(LinearLayout.VERTICAL);
        columnsLayout.addView(connectionColumn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT));
        columnsLayout.addView(hostColumn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT));
        columnsLayout.addView(statusColumn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT));

        mainContentLayout = new LinearLayout(this);
        mainContentLayout.setOrientation(LinearLayout.VERTICAL);
        mainContentLayout.setGravity(Gravity.CENTER_HORIZONTAL);
        int windowHeightDp = getResources().getConfiguration().screenHeightDp;
        if (windowHeightDp == 0 || windowHeightDp >= 420) {
            LinearLayout.LayoutParams headerParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            headerParams.bottomMargin = dp(12);
            mainContentLayout.addView(createAppHeader(), headerParams);
        }
        LinearLayout.LayoutParams statusParams = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT);
        statusParams.bottomMargin = dp(12);
        mainContentLayout.addView(statusView, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT));
        statusView.setLayoutParams(statusParams);
        mainContentLayout.addView(columnsLayout, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT));

        FrameLayout contentFrame = new FrameLayout(this);
        contentFrame.addView(mainContentLayout, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT,
            Gravity.TOP | Gravity.CENTER_HORIZONTAL));

        scrollView = new ScrollView(this);
        scrollView.setBackgroundColor(AndroidUiTheme.BACKGROUND);
        scrollView.setFillViewport(true);
        scrollView.setClipToPadding(false);
        scrollView.addView(contentFrame, new ScrollView.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT));
        scrollView.addOnLayoutChangeListener((view, left, top, right, bottom,
                                               oldLeft, oldTop, oldRight, oldBottom) ->
            updateMainAdaptiveLayout());
        LinearLayout screen = new LinearLayout(this);
        screen.setOrientation(LinearLayout.VERTICAL);
        screen.setBackgroundColor(AndroidUiTheme.BACKGROUND);
        screen.addView(scrollView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1));
        LinearLayout navigation = new LinearLayout(this);
        navigation.setPadding(dp(8), dp(4), dp(8), dp(4));
        navigation.setBackgroundColor(AndroidUiTheme.SURFACE);
        String[] pages = { "设备", "被控", "设置" };
        for (int i = 0; i < pages.length; i++) {
            final int page = i;
            Button button = new Button(this); button.setText(pages[i]);
            AndroidUiTheme.styleNavigationTab(this, button);
            button.setContentDescription(i == 1 ? "本机被控" : pages[i]);
            button.setOnClickListener(view -> selectPage(page, true));
            navigationButtons[i] = button;
            navigation.addView(button, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1));
        }
        screen.addView(navigation, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        screen.setOnApplyWindowInsetsListener(this::applyMainWindowInsets);
        setContentView(screen);
        screen.requestApplyInsets();
        selectPage(savedInstanceState == null ? 0 : savedInstanceState.getInt(STATE_PAGE, 0), false);

        restoreMainUiState(savedInstanceState);
        returnFromSsh(getIntent());

        startDiscoveryPreview();
        updateStatusPanel(currentHeadline());
    }

    private int dp(float value) {
        return AndroidDisplay.dp(this, value);
    }

    private LinearLayout createVerticalColumn() {
        return AndroidUiTheme.createCard(this);
    }

    private void addColumnView(LinearLayout column, View child) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT);
        params.bottomMargin = dp(CONTROL_SPACING_DP);
        column.addView(child, params);
    }

    private void addLabeledField(LinearLayout column, String label, EditText field) {
        LinearLayout fieldGroup = new LinearLayout(this);
        fieldGroup.setOrientation(LinearLayout.VERTICAL);

        TextView labelView = AndroidUiTheme.createFieldLabel(this, label);
        if (field.getId() == View.NO_ID) field.setId(View.generateViewId());
        labelView.setLabelFor(field.getId());
        LinearLayout.LayoutParams labelParams = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT);
        labelParams.bottomMargin = dp(6);
        fieldGroup.addView(labelView, labelParams);
        fieldGroup.addView(field, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT));
        addColumnView(column, fieldGroup);
    }

    private void addColumnDivider(LinearLayout column) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            dp(1));
        params.topMargin = dp(10);
        params.bottomMargin = dp(18);
        column.addView(AndroidUiTheme.createDivider(this), params);
    }

    private View createAppHeader() {
        AndroidMainHeaderLayout header = new AndroidMainHeaderLayout(this);
        header.setOrientation(LinearLayout.HORIZONTAL);
        header.setGravity(Gravity.CENTER_VERTICAL);
        header.setPadding(dp(12), dp(8), dp(12), dp(8));
        header.setBackground(AndroidUiTheme.shape(
            this,
            AndroidUiTheme.HEADER,
            16,
            AndroidUiTheme.HEADER,
            0));
        header.setElevation(dp(2));

        android.widget.ImageView mark = new android.widget.ImageView(this);
        mark.setImageResource(R.drawable.ic_launcher_foreground);
        mark.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        LinearLayout.LayoutParams markParams = new LinearLayout.LayoutParams(dp(40), dp(40));
        markParams.setMarginEnd(dp(8));
        header.addView(mark, markParams);

        LinearLayout copy = new LinearLayout(this);
        copy.setOrientation(LinearLayout.VERTICAL);

        TextView title = new TextView(this);
        title.setText(R.string.app_name);
        title.setTextColor(Color.WHITE);
        title.setTextSize(23.0f);
        title.setSingleLine(true);
        title.setEllipsize(TextUtils.TruncateAt.END);
        title.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        copy.addView(title, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT));

        TextView subtitle = new TextView(this);
        subtitle.setText(R.string.header_subtitle);
        subtitle.setTextColor(AndroidUiTheme.HEADER_MUTED);
        subtitle.setTextSize(12.5f);
        subtitle.setMaxLines(2);
        subtitle.setEllipsize(TextUtils.TruncateAt.END);
        LinearLayout.LayoutParams subtitleParams = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT);
        subtitleParams.topMargin = dp(1);
        copy.addView(subtitle, subtitleParams);

        header.addView(copy, new LinearLayout.LayoutParams(
            0,
            ViewGroup.LayoutParams.WRAP_CONTENT,
            1.0f));
        header.setCompactContent(mark, title, subtitle);
        return header;
    }

    private WindowInsets applyMainWindowInsets(View view, WindowInsets windowInsets) {
        AndroidDisplay.SafeInsets insets = AndroidDisplay.safeInsets(windowInsets, true);
        view.setPadding(insets.left, insets.top, insets.right, insets.bottom);
        view.post(this::updateMainAdaptiveLayout);
        return windowInsets;
    }

    private void selectPage(int page, boolean resetScroll) {
        if (resetScroll && page != selectedPage) {
            pagePositions[positionIndex()] = scrollView.getScrollY();
            viewerLaunchEpoch++;
            dismissFieldKeyboard();
        }
        boolean reselected = page == selectedPage;
        selectedPage = Math.max(0, Math.min(2, page));
        connectionColumn.setVisibility(selectedPage == 0 ? View.VISIBLE : View.GONE);
        hostColumn.setVisibility(selectedPage == 1 ? View.VISIBLE : View.GONE);
        statusColumn.setVisibility(selectedPage == 2 ? View.VISIBLE : View.GONE);
        for (int i = 0; i < navigationButtons.length; i++) {
            navigationButtons[i].setSelected(i == selectedPage);
        }
        if (resetScroll) scrollToPosition(reselected ? 0 : pagePositions[positionIndex()]);
        updateBackHandler();
        updateRouteActivity();
        if (resetScroll) updateStatusPanel(currentHeadline());
    }

    private void selectRoute(boolean relay, boolean remember) {
        if (remember && relaySelected == relay) return;
        if (remember) {
            getPreferences(MODE_PRIVATE).edit().putBoolean(PREF_RELAY_PAGE, relay).apply();
            viewerLaunchEpoch++;
            pagePositions[positionIndex()] = scrollView.getScrollY();
            dismissFieldKeyboard();
        }
        relaySelected = relay;
        directTab.setSelected(!relay);
        relayTab.setSelected(relay);
        directForm.setVisibility(relay ? View.GONE : View.VISIBLE);
        lanPanel.setVisibility(relay ? View.GONE : View.VISIBLE);
        relayPanel.setVisibility(relay ? View.VISIBLE : View.GONE);
        historyPanel.setRoute(relay);
        updateDeviceColumns(deviceColumns.getWidth());
        updateRouteActivity();
        updateBackHandler();
        if (remember) scrollToPosition(pagePositions[positionIndex()]);
        if (remember) updateStatusPanel(currentHeadline());
    }

    private void dismissFieldKeyboard() {
        View focus = getCurrentFocus();
        if (focus instanceof EditText) {
            getSystemService(android.view.inputmethod.InputMethodManager.class).hideSoftInputFromWindow(focus.getWindowToken(), 0);
            focus.clearFocus();
        }
    }

    private int positionIndex() { return selectedPage == 0 ? (relaySelected ? 1 : 0) : selectedPage + 1; }

    private void scrollToPosition(int position) {
        int index = positionIndex();
        scrollView.post(() -> { if (index == positionIndex()) scrollView.scrollTo(0, position); });
    }

    private boolean hasInnerPage() {
        return selectedPage != 0 || (relaySelected && relayPanel.hasSettingsToClose());
    }

    private void updateBackHandler() { backHandler.setEnabled(hasInnerPage()); }

    private void backWithinMain() {
        if (selectedPage != 0) selectPage(0, true);
        else if (relaySelected && relayPanel.hasSettingsToClose()) relayPanel.backFromSettings();
    }

    @Override @SuppressWarnings("deprecation")
    public void onBackPressed() {
        if (hasInnerPage()) backWithinMain();
        else super.onBackPressed();
    }

    @Override protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        returnFromSsh(intent);
    }

    private void returnFromSsh(Intent intent) {
        if (!intent.hasExtra(EXTRA_SSH_RELAY_ROUTE)) return;
        if (selectedPage != 0) selectPage(0, true);
        selectRoute(intent.getBooleanExtra(EXTRA_SSH_RELAY_ROUTE, false), true);
        intent.removeExtra(EXTRA_SSH_RELAY_ROUTE);
        scrollToPosition(0);
    }

    private void updateRouteActivity() {
        boolean devicesVisible = activityResumed && selectedPage == 0;
        lanPanel.active(devicesVisible && !relaySelected);
        relayPanel.active(devicesVisible && relaySelected);
    }

    private void updateDeviceColumns(int widthPx) {
        int widthDp = (int)(widthPx / getResources().getDisplayMetrics().density);
        boolean wide = !relaySelected && AndroidAdaptiveLayout.useMainTwoColumns(widthDp, getResources().getConfiguration().fontScale);
        int orientation = wide ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL;
        if (deviceColumns.getOrientation() == orientation) return;
        deviceColumns.setOrientation(orientation);
        routeColumn.setLayoutParams(new LinearLayout.LayoutParams(wide ? 0 : -1, -2, wide ? 1 : 0));
        LinearLayout.LayoutParams recent = new LinearLayout.LayoutParams(wide ? 0 : -1, -2, wide ? 1 : 0);
        if (wide) recent.setMarginStart(dp(24));
        recentColumn.setLayoutParams(recent);
    }

    private void updateMainAdaptiveLayout() {
        if (scrollView == null || mainContentLayout == null || scrollView.getWidth() <= 0) {
            return;
        }

        int availableWidth = Math.max(
            0,
            scrollView.getWidth() - scrollView.getPaddingLeft() - scrollView.getPaddingRight());
        if (availableWidth == 0) {
            return;
        }

        float density = getResources().getDisplayMetrics().density;
        int availableWidthDp = Math.max(0, (int) Math.floor(availableWidth / density));
        int contentWidthDp = AndroidAdaptiveLayout.mainContentWidthDp(
            availableWidthDp,
            CONTENT_MARGIN_DP);
        int contentWidth = Math.max(1, dp(contentWidthDp));
        if (contentWidth != appliedContentWidth) {
            FrameLayout.LayoutParams contentParams =
                (FrameLayout.LayoutParams) mainContentLayout.getLayoutParams();
            contentParams.width = contentWidth;
            contentParams.height = ViewGroup.LayoutParams.WRAP_CONTENT;
            contentParams.gravity = Gravity.TOP | Gravity.CENTER_HORIZONTAL;
            contentParams.topMargin = dp(CONTENT_MARGIN_DP);
            contentParams.bottomMargin = dp(CONTENT_MARGIN_DP);
            mainContentLayout.setLayoutParams(contentParams);
            appliedContentWidth = contentWidth;
        }

        // Each task has its own page, including on tablets. Width still adapts
        // to density/font scaling without mixing permissions into connection UI.
        columnsLayout.setOrientation(LinearLayout.VERTICAL);
    }

    private void restoreMainUiState(Bundle savedInstanceState) {
        if (savedInstanceState == null) {
            return;
        }

        viewerAddressEdit.setText(savedInstanceState.getString(
            STATE_VIEWER_ADDRESS,
            viewerAddressEdit.getText().toString()));
        int scrollX = savedInstanceState.getInt(STATE_SCROLL_X, 0);
        int scrollY = savedInstanceState.getInt(STATE_SCROLL_Y, 0);
        int[] positions = savedInstanceState.getIntArray(STATE_PAGE_POSITIONS);
        if (positions != null && positions.length == pagePositions.length)
            System.arraycopy(positions, 0, pagePositions, 0, positions.length);
        scrollView.post(() -> scrollView.scrollTo(scrollX, scrollY));
    }

    @Override
    protected void onSaveInstanceState(Bundle outState) {
        outState.putString(STATE_VIEWER_ADDRESS, viewerAddressEdit.getText().toString());
        outState.putInt(STATE_SCROLL_X, scrollView.getScrollX());
        outState.putInt(STATE_SCROLL_Y, scrollView.getScrollY());
        outState.putInt(STATE_PAGE, selectedPage);
        outState.putIntArray(STATE_PAGE_POSITIONS, pagePositions.clone());
        super.onSaveInstanceState(outState);
    }

    @Override
    protected void onResume() {
        super.onResume();
        activityResumed = true;
        refreshActiveSessions();
        // SystemUI can resume this Activity before the projection-stop callback
        // reaches the service. Watch cheap state flags while visible, not just
        // onResume, so a revoked grant cannot leave the restart button disabled.
        rememberHostStatus();
        statusView.removeCallbacks(hostStatusCheck);
        statusView.postDelayed(hostStatusCheck, 750);
        if (historyPanel != null) historyPanel.refresh(nodes -> {
            if (historyRestored) return;
            historyRestored = true;
            String address = viewerAddressEdit.getText().toString();
            if (viewerPasswordEdit.length() != 0) return;
            for (AndroidConnectionHistory.Node node : nodes) {
                if (!node.relay() && (address.isEmpty() || address.equals(node.address()))) { fillHistoryNode(node); break; }
            }
        });
        updateRouteActivity();
        AndroidHostResume.tryResume(this);
        if (RemoteDeskForegroundService.isServiceRunning()) {
            stopDiscoveryPreviewAndWait();
            updateStatusPanel(currentHeadline());
        } else {
            startDiscoveryPreview();
            updateStatusPanel(currentHeadline());
        }
        if (hostLaunchPolicy.isPending()) {
            statusView.removeCallbacks(hostStartupCheck);
            statusView.post(hostStartupCheck);
        }
    }

    @Override
    protected void onDestroy() {
        backHandler.setEnabled(false);
        if (statusView != null) statusView.removeCallbacks(hostStatusCheck);
        receivedFilesLoad.close();
        receivedFilesExecutor.shutdownNow();
        cancelHostStartupNavigation();
        if (relayPanel != null) relayPanel.close();
        if (historyPanel != null) historyPanel.close();
        if (lanPanel != null) lanPanel.close();
        stopDiscoveryPreviewAndWait();
        discoveryExecutor.shutdownNow();
        super.onDestroy();
    }

    @Override
    protected void onPause() {
        activityResumed = false;
        statusView.removeCallbacks(hostStatusCheck);
        receivedFilesLoad.cancel();
        if (receivedFilesLoadingDialog != null) {
            receivedFilesLoadingDialog.dismiss();
            receivedFilesLoadingDialog = null;
        }
        viewerLaunchEpoch++;
        if (lanPanel != null) lanPanel.active(false);
        cancelHostStartupNavigation();
        if (relayPanel != null) relayPanel.active(false);
        super.onPause();
    }

    private boolean rememberHostStatus() {
        return hostStatusTracker.update(
            RemoteDeskForegroundService.isServiceRunning(),
            RemoteDeskForegroundService.isHostRunning(),
            RemoteDeskForegroundService.isCapturePaused(),
            RemoteDeskAccessibilityService.isEnabled(),
            RemoteDeskForegroundService.getLastStartFailure());
    }

    private void checkHostStatus() {
        if (!activityResumed || isFinishing() || isDestroyed()) return;
        if (rememberHostStatus()) updateStatusPanel(currentHeadline());
        if (selectedPage == 0) refreshActiveSessions();
        statusView.postDelayed(hostStatusCheck, 750);
    }

    private void refreshActiveSessions() {
        long revision = AndroidSshKeepAliveService.revision();
        if (sessionRevision == revision) return;
        sessionRevision = revision;
        activeSessions.removeAllViews();
        for (AndroidSshKeepAliveService.Entry entry : AndroidSshKeepAliveService.connectedSessions()) {
            String sessionId = entry.id;
            Button open = new Button(this);
            open.setText(getString(R.string.resume_session_named, entry.name));
            AndroidUiTheme.styleButton(this, open, AndroidUiTheme.ButtonRole.SECONDARY);
            open.setMaxLines(2);
            open.setEllipsize(android.text.TextUtils.TruncateAt.END);
            open.setOnClickListener(v -> {
                if (!AndroidSshKeepAliveService.reopen(this, sessionId)) {
                    refreshActiveSessions();
                    Toast.makeText(this, "这个会话已断开", Toast.LENGTH_SHORT).show();
                }
            });
            activeSessions.addView(open);
        }
        activeSessions.setVisibility(activeSessions.getChildCount() == 0 ? View.GONE : View.VISIBLE);
    }

    private void openRelayViewer(AndroidRelay.Options target, String name, boolean editKey) {
        AndroidConnectionHistory.Node saved = null;
        try { saved = AndroidConnectionHistoryStore.load(this).findRelay(target); }
        catch (Exception ignored) { /* Ask explicitly if a saved credential cannot be read. */ }
        // Keep the shortcut ID so a late desktop login cannot undo a newer SSH key or a deletion.
        if (!editKey && saved != null) { openHistoryViewer(saved); return; }
        EditText key = new EditText(this);
        key.setSingleLine(true); key.setSaveEnabled(false);
        key.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        key.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        key.setHint("远端设备密钥");
        if (saved != null) key.setText(saved.password);
        AndroidUiTheme.styleInput(this, key);
        LinearLayout content = new LinearLayout(this);
        content.setOrientation(LinearLayout.VERTICAL); content.setPadding(dp(20), dp(8), dp(20), dp(8));
        content.addView(AndroidUiTheme.createSectionSubtitle(this, name + " · 连接成功后记住设备密钥。"));
        content.addView(key);
        // Let large text and landscape windows scroll the form instead of shrinking the key to zero height.
        ScrollView form = new ScrollView(this);
        form.addView(content);
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle("连接设备").setView(form)
            .setNegativeButton("取消", null).setPositiveButton("连接", null).create();
        dialog.setOnShowListener(ignored -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            String value = key.getText().toString().trim();
            if (value.isEmpty() || value.length() > 4096) { key.setError("请输入这台设备的有效密钥"); return; }
            dialog.dismiss(); launchRelayViewer(target, value);
        }));
        dialog.setOnDismissListener(ignored -> key.setText(""));
        dialog.show();
    }

    private void launchRelayViewer(AndroidRelay.Options target, String password) {
        try {
            AndroidPasswordStore.saveViewer(this, password);
            startActivityForResult(new Intent(this, RemoteDeskViewerActivity.class)
                .putExtra(RemoteDeskViewerActivity.EXTRA_HOST, target.serverAddress)
                .putExtra(RemoteDeskViewerActivity.EXTRA_PORT, target.port)
                .putExtra(RemoteDeskViewerActivity.EXTRA_RELAY_DEVICE_ID, target.deviceId), REQUEST_RELAY_VIEWER);
        } catch (Exception ex) { updateStatusPanel("中转连接未启动，请检查设备密钥保存状态。"); }
    }

    private void fillHistoryNode(AndroidConnectionHistory.Node node) {
        viewerAddressEdit.setText(node.address());
        autoFilledPort = node.autoPort;
        viewerPasswordEdit.setText(node.password);
        filledDirectNode = node;
    }

    private void openHistoryViewer(AndroidConnectionHistory.Node node) {
        if (rejectSelfDevice(node.relay() ? node.relayDeviceId : node.deviceId)) return;
        if (node.relay()) {
            try { AndroidRelayUiPolicy.historyTarget(node, AndroidRelaySettings.load(this)); }
            catch (Exception unavailable) {
                new AlertDialog.Builder(this).setTitle("请先登录这条记录的中继")
                    .setMessage(node.host)
                    .setPositiveButton("服务器设置", (dialog, which) -> {
                        selectRoute(true, true);
                        relayPanel.openSettings();
                    }).setNegativeButton("取消", null).show();
                return;
            }
        }
        int generation = ++viewerLaunchEpoch;
        if (node.relay() || !node.autoPort) { launchHistoryViewer(node, null); return; }
        updateStatusPanel("正在查找 " + node.title() + " 的地址和端口…");
        lanPanel.locate(node, options -> {
            if (!activityResumed || viewerLaunchEpoch != generation) return;
            if (options.isEmpty()) { launchHistoryViewer(node, null); return; }
            lanPanel.showChoices(options, device -> {
                if (viewerLaunchEpoch != generation || rejectChangedDevice(node.deviceId, device.deviceId)) return;
                if (node.host.equals(device.host) && node.port == device.port) launchHistoryViewer(node, null);
                else confirmHistoryAddress(node, device);
            });
        });
    }

    private void launchHistoryViewer(AndroidConnectionHistory.Node node, AndroidLanDevice replacement) {
        if (!node.relay() && rejectChangedDevice(node.deviceId, replacement == null
                ? lanPanel.advertisedId(node.host, node.port) : replacement.deviceId)) return;
        if (rejectSelfDevice(replacement != null ? replacement.deviceId :
                node.relay() ? node.relayDeviceId : node.deviceId)) return;
        // Pass only an opaque local ID, not a credential or relay access token.
        Intent intent = new Intent(this, RemoteDeskViewerActivity.class)
            .putExtra(RemoteDeskViewerActivity.EXTRA_HISTORY_ID, node.id);
        if (replacement != null) intent.putExtra(RemoteDeskViewerActivity.EXTRA_HISTORY_REDIRECT, true)
            .putExtra(RemoteDeskViewerActivity.EXTRA_HOST, replacement.host)
            .putExtra(RemoteDeskViewerActivity.EXTRA_PORT, replacement.port);
        if (node.relay()) startActivityForResult(intent, REQUEST_RELAY_VIEWER);
        else startActivity(intent);
    }

    private void confirmHistoryAddress(AndroidConnectionHistory.Node node, AndroidLanDevice device) {
        new AlertDialog.Builder(this).setTitle("使用新地址连接？")
            .setMessage("历史设备：" + node.title() + "\n原地址：" + node.address() +
                "\n发现设备：" + device.name + "\n新地址：" + device.address() +
                "\n\n设备发现不能验证身份；请确认这是你的设备。连接成功后更新原记录，保留备注。")
            .setNegativeButton("取消", null)
            .setPositiveButton("更新地址并连接", (dialog, which) -> launchHistoryViewer(node, device)).show();
    }

    private void openDiscoveredViewer(AndroidLanDevice device) {
        viewerLaunchEpoch++;
        if (rejectSelfDevice(device.deviceId)) return;
        if (!device.listening) {
            new AlertDialog.Builder(this).setTitle(device.name)
                .setMessage("已发现 " + device.address() + "，但被控端尚未启动。请先在对方设备上启动被控端。")
                .setPositiveButton("知道了", null).show();
            return;
        }
        List<AndroidConnectionHistory.Node> recentConnections = historyPanel.entries();
        AndroidConnectionHistory.Node exact = AndroidLanDevice.exact(recentConnections, device);
        if (exact != null) { launchHistoryViewer(exact, null); return; }
        for (AndroidConnectionHistory.Node node : recentConnections)
            if (!node.relay() && !node.deviceId.isEmpty() && node.deviceId.equals(device.deviceId)) {
                confirmHistoryAddress(node, device); return;
            }
        List<AndroidConnectionHistory.Node> matches = new ArrayList<>();
        for (AndroidConnectionHistory.Node node : recentConnections)
            if (device.nameMatches(node)) matches.add(node);
        if (matches.size() == 1) { confirmHistoryAddress(matches.get(0), device); return; }
        EditText password = new EditText(this);
        password.setSingleLine(true); password.setSaveEnabled(false);
        password.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        password.setHint("对方设备的设备密钥");
        AndroidUiTheme.styleInput(this, password);
        LinearLayout content = new LinearLayout(this); content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(dp(24), dp(8), dp(24), 0);
        content.addView(AndroidUiTheme.createSectionSubtitle(this, device.name + "\n" + device.address() + "\n首次连接需要对方的设备密钥，成功后自动记住。"));
        content.addView(password, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        ScrollView form = new ScrollView(this);
        form.addView(content);
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle("连接设备").setView(form)
            .setNegativeButton("取消", null).setPositiveButton("连接", null).create();
        dialog.setOnShowListener(ignored -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            String value = password.getText().toString().trim();
            if (value.isEmpty()) { password.setError("请输入设备密钥"); return; }
            filledDirectNode = null;
            viewerAddressEdit.setText(device.address()); viewerPasswordEdit.setText(value);
            autoFilledPort = true;
            dialog.dismiss(); launchDirectViewer(device.host, device.port, value);
        }));
        dialog.setOnDismissListener(ignored -> password.setText(""));
        dialog.show();
    }

    private void requestProjection() {
        if (RemoteDeskForegroundService.isHostRunning()) {
            returnToDesktop();
            return;
        }
        if (hostLaunchPolicy.isPending()) return;
        String password = passwordEdit.getText().toString().trim();
        if (password.isEmpty()) {
            passwordEdit.requestFocus();
            passwordEdit.setError("请先设置本机的设备密钥");
            return;
        }

        try {
            AndroidPasswordStore.save(this, password);
        } catch (Exception ex) {
            AndroidSessionLog.error("Failed to save connection password.", ex);
            updateStatusPanel("保存设备密钥失败：" + ex.getMessage());
            return;
        }

        if (requestStatusNotifications(REQUEST_HOST_NOTIFICATIONS)) return;
        if (AndroidHostResume.compatibleSelected(this)) {
            if (!RemoteDeskAccessibilityService.canCaptureScreen()) {
                updateStatusPanel("请启用 RemoteDesk 无障碍权限；更新后如仍不可用，请在系统设置中关闭再开启一次。");
                openAccessibilitySettings();
                return;
            }
            if (startRemoteDeskService(new Intent(this, RemoteDeskForegroundService.class)
                    .putExtra(RemoteDeskForegroundService.EXTRA_COMPATIBLE, true), "正在启动兼容被控...")) {
                hostLaunchPolicy.begin(SystemClock.elapsedRealtime());
                startHostButton.setEnabled(false);
                statusView.post(hostStartupCheck);
            }
            return;
        }

        updateStatusPanel("正在请求屏幕录制授权...");
        try {
            Intent captureIntent = Build.VERSION.SDK_INT >= 34
                ? projectionManager.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay())
                : projectionManager.createScreenCaptureIntent();
            startActivityForResult(
                captureIntent,
                REQUEST_MEDIA_PROJECTION);
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to request screen capture permission.", ex);
            updateStatusPanel("请求屏幕录制授权失败：" + formatExceptionMessage(ex));
        }
    }

    private void configureUnlockPin() {
        if (AndroidRemoteUnlock.isLocked(this)) {
            updateStatusPanel("请先在手机上解锁，再设置或清除 PIN。");
            return;
        }
        LinearLayout content = new LinearLayout(this);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(dp(24), dp(8), dp(24), dp(8));
        content.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO_EXCLUDE_DESCENDANTS);
        TextView notice = new TextView(this);
        notice.setText(getString(R.string.unlock_pin_notice, getString(AndroidPasswordStore.hasUnlockPin(this)
            ? R.string.unlock_pin_saved : R.string.unlock_pin_missing)));
        content.addView(notice);
        EditText pin = new EditText(this);
        EditText confirm = new EditText(this);
        for (EditText field : new EditText[] {pin, confirm}) {
            field.setSaveEnabled(false);
            field.setSingleLine(true);
            field.setInputType(InputType.TYPE_CLASS_NUMBER | InputType.TYPE_NUMBER_VARIATION_PASSWORD);
            field.setTransformationMethod(android.text.method.PasswordTransformationMethod.getInstance());
            field.setFilters(new android.text.InputFilter[] {new android.text.InputFilter.LengthFilter(16)});
            content.addView(field);
        }
        pin.setHint("手机锁屏 PIN");
        confirm.setHint("再次输入 PIN");
        AlertDialog dialog = new AlertDialog.Builder(this)
            .setTitle("自动解锁（可选）").setView(content)
            .setNegativeButton("取消", null)
            .setNeutralButton("清除已保存 PIN", (ignored, which) -> {
                try {
                    RemoteDeskAccessibilityService.cancelRemoteUnlock();
                    AndroidPasswordStore.saveUnlockPin(this, "");
                    AndroidRemoteUnlock.setAttemptBlocked(this, false);
                    updateStatusPanel("已清除自动解锁 PIN");
                } catch (Exception ex) { updateStatusPanel("PIN 清除失败，请重试。"); }
            })
            .setPositiveButton("加密保存", null).create();
        dialog.setOnShowListener(ignored -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            if (AndroidRemoteUnlock.isLocked(this)) { dialog.dismiss(); return; }
            String value = pin.getText().toString();
            if (value.isEmpty() && confirm.getText().length() == 0) { dialog.dismiss(); return; }
            if (!AndroidPinUnlockPolicy.validPin(value) || !value.equals(confirm.getText().toString())) {
                pin.setError("请两次输入相同的 4 至 16 位数字 PIN");
                return;
            }
            try {
                RemoteDeskAccessibilityService.cancelRemoteUnlock();
                AndroidPasswordStore.saveUnlockPin(this, value);
                AndroidRemoteUnlock.setAttemptBlocked(this, false);
                dialog.dismiss();
                updateStatusPanel("PIN 已加密保存在本机；仅认证成功的连接可尝试解锁。");
            } catch (Exception ex) { pin.setError("加密保存失败，请重试"); }
        }));
        dialog.setOnDismissListener(ignored -> { pin.setText(""); confirm.setText(""); });
        if (dialog.getWindow() != null) dialog.getWindow().addFlags(android.view.WindowManager.LayoutParams.FLAG_SECURE);
        dialog.show();
    }

    private void startPresenceService() {
        if (requestStatusNotifications(REQUEST_DISCOVERY_NOTIFICATIONS)) return;
        Intent serviceIntent = new Intent(this, RemoteDeskForegroundService.class);
        serviceIntent.putExtra(RemoteDeskForegroundService.EXTRA_PRESENCE_ONLY, true);
        startRemoteDeskService(serviceIntent, "发现常驻已启动，可被局域网扫描");
    }

    private boolean requestStatusNotifications(int requestCode) {
        if (Build.VERSION.SDK_INT < 33 || checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED)
            return false;
        android.content.SharedPreferences prefs = getSharedPreferences(RemoteDeskForegroundService.PREFS_NAME, MODE_PRIVATE);
        if (prefs.getBoolean("notification.requested", false)) return false;
        prefs.edit().putBoolean("notification.requested", true).apply();
        requestPermissions(new String[] { Manifest.permission.POST_NOTIFICATIONS }, requestCode);
        return true;
    }

    void openWindowsPairing(AndroidDirectSshTarget endpoint, boolean autoPort, String deviceId, String key) {
        if (rejectSelfDevice(deviceId)) return;
        int generation = ++viewerLaunchEpoch;
        if (!autoPort) {
            if (rejectChangedDevice(deviceId, lanPanel.advertisedId(endpoint.host, endpoint.port))) return;
            AndroidSshTerminalActivity.launchDirectWindows(this, endpoint, deviceId, key);
            return;
        }
        String address = viewerAddressEdit.getText().toString();
        String enteredKey = viewerPasswordEdit.getText().toString();
        lanPanel.resolve(endpoint.host, devices -> {
            if (!activityResumed || viewerLaunchEpoch != generation ||
                    !address.contentEquals(viewerAddressEdit.getText()) ||
                    !enteredKey.contentEquals(viewerPasswordEdit.getText())) return;
            if (devices.isEmpty()) {
                AndroidSshTerminalActivity.launchDirectWindows(this, endpoint, deviceId, key);
                return;
            }
            lanPanel.showChoices(devices, device -> {
                if (!activityResumed || viewerLaunchEpoch != generation || rejectSelfDevice(device.deviceId)
                        || rejectChangedDevice(deviceId, device.deviceId)) return;
                // Discovery is a port hint, not permission to change the selected device.
                String expected = deviceId.isEmpty() ? device.deviceId : deviceId;
                AndroidSshTerminalActivity.launchDirectWindows(this,
                    new AndroidDirectSshTarget(endpoint.host, device.port), expected, key);
            });
        });
    }

    private void openViewer() {
        int generation = ++viewerLaunchEpoch;
        String enteredAddress = viewerAddressEdit.getText().toString();
        String enteredPassword = viewerPasswordEdit.getText().toString();
        RemoteEndpoint endpoint = parseRemoteEndpoint(
            enteredAddress,
            RemoteDeskProtocol.HOST_PORT);
        String password = viewerPasswordEdit.getText().toString().trim();

        if (endpoint == null) {
            viewerAddressEdit.requestFocus();
            viewerAddressEdit.setError(enteredAddress.trim().isEmpty() ? "请输入远端地址" : "请检查地址和端口");
            return;
        }
        if (password.isEmpty()) {
            viewerPasswordEdit.requestFocus();
            viewerPasswordEdit.setError("请输入这台远端设备的密钥");
            return;
        }

        final String connectionPassword = password;
        if (!AndroidLanDevice.explicitPort(enteredAddress)) {
            updateStatusPanel("正在自动探测端口…");
            lanPanel.resolve(endpoint.host, options -> {
                if (!activityResumed || viewerLaunchEpoch != generation ||
                        !enteredAddress.equals(viewerAddressEdit.getText().toString()) ||
                        !enteredPassword.equals(viewerPasswordEdit.getText().toString())) return;
                if (options.isEmpty()) {
                    // Unreachable discovery must not break the existing manual
                    // path (e.g. a firewall allows TCP but blocks UDP).
                    launchDirectViewer(endpoint.host, endpoint.port, connectionPassword);
                } else lanPanel.showChoices(options, device -> {
                    if (viewerLaunchEpoch != generation || (filledDirectNode != null &&
                            rejectChangedDevice(filledDirectNode.deviceId, device.deviceId))) return;
                    viewerAddressEdit.setText(AndroidLanDevice.formatAddress(endpoint.host, device.port));
                    autoFilledPort = true;
                    launchDirectViewer(endpoint.host, device.port, connectionPassword);
                });
            });
            return;
        }
        launchDirectViewer(endpoint.host, endpoint.port, connectionPassword);
    }

    private void launchDirectViewer(String host, int port, String password) {
        if (filledDirectNode != null && filledDirectNode.password.equals(password)
                && rejectChangedDevice(filledDirectNode.deviceId, lanPanel.advertisedId(host, port))) return;
        try {
            AndroidPasswordStore.saveViewer(this, password);
        } catch (Exception ex) {
            AndroidSessionLog.error("Failed to save viewer password.", ex);
            updateStatusPanel("保存远端设备密钥失败：" + ex.getMessage());
            return;
        }

        Intent intent = new Intent(this, RemoteDeskViewerActivity.class)
            .putExtra(RemoteDeskViewerActivity.EXTRA_HOST, host)
            .putExtra(RemoteDeskViewerActivity.EXTRA_PORT, port)
            .putExtra(RemoteDeskViewerActivity.EXTRA_AUTO_PORT, autoFilledPort ||
                !AndroidLanDevice.explicitPort(viewerAddressEdit.getText().toString()));
        startActivity(intent);
    }

    private boolean rejectChangedDevice(String expected, String advertised) {
        if (!AndroidConnectionHistory.identityConflicts(expected, advertised)) return false;
        String message = "此地址的设备已变化，未使用原设备密钥。请从附近设备重新选择。";
        updateStatusPanel(message);
        Toast.makeText(this, message, Toast.LENGTH_LONG).show();
        return true;
    }

    private boolean rejectSelfDevice(String deviceId) {
        if (AndroidConnectionHistory.deviceIdentity(deviceId).isEmpty()) return false;
        try {
            if (!AndroidSelfConnectionGuard.sameDevice(deviceId, AndroidRelaySettings.localDeviceId(this))) return false;
            updateStatusPanel(AndroidSelfConnectionGuard.SELF_MESSAGE);
        } catch (IOException failure) {
            updateStatusPanel("无法读取本机设备标识，请重试。");
        }
        return true;
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode == REQUEST_RELAY_VIEWER && resultCode == RESULT_OK && data != null) {
            relayPanel.viewerClosed(data.getStringExtra(RemoteDeskViewerActivity.EXTRA_RELAY_DEVICE_ID));
            return;
        }
        if (requestCode != REQUEST_MEDIA_PROJECTION) {
            return;
        }

        if (resultCode != RESULT_OK || data == null) {
            updateStatusPanel("屏幕录制授权未完成");
            return;
        }

        Intent serviceIntent = new Intent(this, RemoteDeskForegroundService.class);
        serviceIntent.putExtra(RemoteDeskForegroundService.EXTRA_RESULT_CODE, resultCode);
        serviceIntent.putExtra(RemoteDeskForegroundService.EXTRA_RESULT_DATA, data);
        if (startRemoteDeskService(serviceIntent, "正在启动被控，成功后自动返回桌面...")) {
            hostLaunchPolicy.begin(SystemClock.elapsedRealtime());
            startHostButton.setEnabled(false);
            statusView.post(hostStartupCheck);
        }
    }

    private void checkHostStartup() {
        if (isFinishing() || isDestroyed()) {
            cancelHostStartupNavigation();
            return;
        }
        AndroidHostLaunchPolicy.Action action = hostLaunchPolicy.check(
            SystemClock.elapsedRealtime(),
            RemoteDeskForegroundService.isHostRunning(),
            activityResumed && hasWindowFocus());
        switch (action) {
            case WAIT:
                statusView.postDelayed(hostStartupCheck, 150);
                break;
            case RETURN_TO_DESKTOP:
                updateStatusPanel(currentHeadline());
                returnToDesktop();
                break;
            case TIMED_OUT:
                updateStatusPanel("被控启动未完成，请检查录屏授权和服务状态后重试。");
                break;
            default:
                break;
        }
    }

    private void cancelHostStartupNavigation() {
        hostLaunchPolicy.cancel();
        if (statusView != null) statusView.removeCallbacks(hostStartupCheck);
    }

    private void returnToDesktop() {
        if (!RemoteDeskForegroundService.isHostRunning()) {
            updateStatusPanel(currentHeadline());
            return;
        }
        cancelHostStartupNavigation();
        try {
            // Leave the sensitive settings Activity; never disable Android's screen-share protections.
            startActivity(new Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_HOME)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK));
            Toast.makeText(this, AndroidHostStatusText.returnToSettingsHint(), Toast.LENGTH_LONG).show();
            AndroidSessionLog.info("Host is ready; settings task moved behind the desktop to avoid sensitive-page screen masking.");
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Could not return to desktop after host startup.", ex);
            updateStatusPanel("被控已启动，请按手机 Home 键返回桌面；设备密钥页可能被系统录屏保护遮黑。");
        }
    }

    private void requestStopService() {
        if (RemoteDeskForegroundService.isHostRunning()) {
            new AlertDialog.Builder(this)
                .setTitle("停止被控与后台发现？")
                .setMessage("这会断开控制端、停止后台发现并关闭自动恢复。App 留在前台时仍可被发现。再次启动兼容模式无需重复录屏授权；H.264 模式需要重新授权。")
                .setNegativeButton("取消", null)
                .setPositiveButton("停止", (dialog, which) -> stopRemoteDeskService())
                .show();
        } else {
            stopRemoteDeskService();
        }
    }

    private void stopRemoteDeskService() {
        cancelHostStartupNavigation();
        AndroidHostResume.setArmed(this, false);
        stopService(new Intent(this, RemoteDeskForegroundService.class));
        startDiscoveryPreview();
        updateStatusPanel("已请求停止被控与后台发现；App 留在前台时仍可被发现。");
        statusView.postDelayed(() -> {
            startDiscoveryPreview();
            updateStatusPanel(currentHeadline());
        }, 600);
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (selectedPage != 1 || isFinishing() || grantResults.length == 0) return;
        if (requestCode == REQUEST_HOST_NOTIFICATIONS) requestProjection();
        else if (requestCode == REQUEST_DISCOVERY_NOTIFICATIONS) startPresenceService();
    }

    private synchronized void startDiscoveryPreview() {
        synchronized (DISCOVERY_PREVIEW_LOCK) {
            if (discoveryPreviewRunning || RemoteDeskForegroundService.isServiceRunning()) {
                return;
            }

            discoveryPreviewRunning = true;
            discoveryPreviewStopped = new CountDownLatch(1);
        }

        discoveryExecutor.execute(() -> {
            try {
                DatagramSocket socket = AndroidDiscoverySockets.openBoundDiscoverySocket();
                synchronized (DISCOVERY_PREVIEW_LOCK) {
                    if (!discoveryPreviewRunning) {
                        socket.close();
                        return;
                    }

                    discoverySocket = socket;
                }

                byte[] buffer = new byte[512];
                while (discoveryPreviewRunning) {
                    DatagramPacket request = new DatagramPacket(buffer, buffer.length);
                    socket.receive(request);
                    String text = new String(request.getData(), request.getOffset(), request.getLength(), StandardCharsets.UTF_8);
                    if (!RemoteDeskProtocol.DISCOVERY_REQUEST.equals(text)) {
                        continue;
                    }

                    byte[] response = createDiscoveryPreviewResponse().getBytes(StandardCharsets.UTF_8);
                    DatagramPacket packet = new DatagramPacket(
                        response,
                        response.length,
                        request.getAddress(),
                        request.getPort());
                    socket.send(packet);
                }
            } catch (Exception ignored) {
            } finally {
                synchronized (DISCOVERY_PREVIEW_LOCK) {
                    discoveryPreviewRunning = false;
                    if (discoverySocket != null) {
                        discoverySocket.close();
                        discoverySocket = null;
                    }

                    discoveryPreviewStopped.countDown();
                }
            }
        });
    }

    private boolean startRemoteDeskService(Intent serviceIntent, String successStatus) {
        stopDiscoveryPreviewAndWait();
        try {
            startForegroundService(serviceIntent);

            updateStatusPanel(successStatus);
            return true;
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to start RemoteDesk service.", ex);
            startDiscoveryPreview();
            updateStatusPanel("启动 RemoteDesk 服务失败：" + formatExceptionMessage(ex));
            return false;
        }
    }

    static String formatExceptionMessage(Throwable throwable) {
        String message = throwable.getMessage();
        if (message == null || message.trim().isEmpty()) {
            return throwable.getClass().getSimpleName();
        }

        return message.trim();
    }

    static RemoteEndpoint parseRemoteEndpoint(String value, int defaultPort) {
        if (value == null) {
            return null;
        }

        String text = value.trim();
        if (text.isEmpty()) {
            return null;
        }

        String host = text;
        int port = defaultPort;
        if (text.startsWith("[")) {
            int end = text.indexOf(']');
            if (end <= 1) {
                return null;
            }

            host = text.substring(1, end);
            if (text.length() > end + 1) {
                if (text.charAt(end + 1) != ':') {
                    return null;
                }

                port = parsePort(text.substring(end + 2), defaultPort);
            }
        } else {
            int firstColon = text.indexOf(':');
            int lastColon = text.lastIndexOf(':');
            if (firstColon == lastColon && firstColon > 0) {
                host = text.substring(0, firstColon);
                port = parsePort(text.substring(firstColon + 1), defaultPort);
            }
        }

        host = host.trim();
        if (host.isEmpty() || port <= 0 || port > 65535) {
            return null;
        }

        return new RemoteEndpoint(host, port);
    }

    private static int parsePort(String value, int fallback) {
        if (value == null || value.trim().isEmpty()) {
            return fallback;
        }

        try {
            return Integer.parseInt(value.trim());
        } catch (NumberFormatException ignored) {
            return -1;
        }
    }

    static void stopDiscoveryPreviewAndWait() {
        CountDownLatch stopped;
        synchronized (DISCOVERY_PREVIEW_LOCK) {
            discoveryPreviewRunning = false;
            stopped = discoveryPreviewStopped;
            if (discoverySocket != null) {
                discoverySocket.close();
                discoverySocket = null;
            }
        }

        try {
            stopped.await(250, TimeUnit.MILLISECONDS);
        } catch (InterruptedException ex) {
            Thread.currentThread().interrupt();
        }
    }

    private String createDiscoveryPreviewResponse() throws Exception {
        JSONObject response = new JSONObject();
        response.put("Type", RemoteDeskProtocol.DISCOVERY_RESPONSE_TYPE);
        response.put("MachineName", AndroidDeviceNames.displayName());
        response.put("DeviceId", AndroidRelaySettings.localDeviceId(this));
        response.put("Port", RemoteDeskProtocol.HOST_PORT);
        response.put("CaptureTarget", "Android App 已打开，请启动被控端");
        response.put("IsHostRunning", false);
        response.put("CanRemoteStart", false);
        response.put("Platform", RemoteDeskProtocol.PLATFORM_ANDROID);
        response.put("Capabilities", 0);
        return response.toString();
    }

    private void showReceivedFiles() {
        CancellationSignal cancellation = new CancellationSignal();
        long request = receivedFilesLoad.begin(cancellation::cancel);
        if (request == 0) {
            Toast.makeText(this, "仍在读取接收文件，请稍候。", Toast.LENGTH_SHORT).show();
            return;
        }
        AlertDialog progress = new AlertDialog.Builder(this).setTitle("接收文件")
            .setMessage("正在读取已保存的文件…")
            .setNegativeButton("取消", (dialog, which) -> receivedFilesLoad.cancel(request))
            .setOnCancelListener(dialog -> receivedFilesLoad.cancel(request)).create();
        receivedFilesLoadingDialog = progress;
        progress.show();
        try {
            receivedFilesExecutor.execute(() -> {
                ReceivedFileListing listing = null;
                try { listing = listReceivedFiles(cancellation); }
                catch (OperationCanceledException ignored) { }
                finally {
                    boolean deliver = receivedFilesLoad.finish(request);
                    ReceivedFileListing result = listing;
                    runOnUiThread(() -> {
                        progress.dismiss();
                        if (receivedFilesLoadingDialog == progress) receivedFilesLoadingDialog = null;
                        if (!deliver || result == null || !receivedFilesLoad.isCurrent(request) || !activityResumed || isFinishing() || isDestroyed()) return;
                        showReceivedFileListing(result);
                    });
                }
            });
        } catch (RuntimeException failure) {
            receivedFilesLoad.finish(request);
            progress.dismiss();
            receivedFilesLoadingDialog = null;
            showReceivedFileDetails("无法读取接收文件", formatExceptionMessage(failure));
        }
    }

    private void showReceivedFileListing(ReceivedFileListing listing) {
        List<ReceivedFileItem> files = listing.files;
        if (files.isEmpty()) {
            showReceivedFileDetails("接收文件", listing.warning.isEmpty()
                ? "暂无已保存的接收文件。传输中的文件会在校验并保存完成后出现。" : listing.warning);
            return;
        }
        String[] labels = new String[files.size()];
        for (int index = 0; index < files.size(); index++) {
            labels[index] = files.get(index).label();
        }

        AlertDialog listingDialog = new AlertDialog.Builder(this)
            .setTitle(listing.warning.isEmpty() ? "接收文件" : "接收文件（部分目录未读取）")
            .setItems(labels, (dialog, which) -> showReceivedFileActions(files.get(which)))
            .setPositiveButton("关闭", null)
            .setNeutralButton(listing.warning.isEmpty() ? null : "查看原因", (ignored, which) ->
                showReceivedFileDetails("读取提示", listing.warning)).create();
        listingDialog.show();
    }

    private ReceivedFileListing listReceivedFiles(CancellationSignal cancellation) {
        cancellation.throwIfCanceled();
        List<ReceivedFileItem> files = new ArrayList<>();
        List<String> warnings = new ArrayList<>();
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            try { addPublicReceivedFiles(files, cancellation); }
            catch (OperationCanceledException cancelled) { throw cancelled; }
            catch (Exception failure) { warnings.add("公共下载目录读取失败：" + formatExceptionMessage(failure)); }
        }

        cancellation.throwIfCanceled();
        try { addAppSpecificReceivedFiles(files, cancellation); }
        catch (OperationCanceledException cancelled) { throw cancelled; }
        catch (Exception failure) { warnings.add("应用接收目录读取失败：" + formatExceptionMessage(failure)); }
        cancellation.throwIfCanceled();
        files.sort(Comparator.comparingLong((ReceivedFileItem item) -> item.modifiedAt).reversed());
        cancellation.throwIfCanceled();
        return new ReceivedFileListing(files, String.join("\n", warnings));
    }

    @androidx.annotation.RequiresApi(Build.VERSION_CODES.Q)
    private void addPublicReceivedFiles(List<ReceivedFileItem> files, CancellationSignal cancellation) {
        String relativePath = Environment.DIRECTORY_DOWNLOADS + File.separator +
            AndroidFileTransferReceiver.RECEIVE_FOLDER_NAME + File.separator;
        String[] projection = {
            MediaStore.MediaColumns._ID,
            MediaStore.MediaColumns.DISPLAY_NAME,
            MediaStore.MediaColumns.SIZE,
            MediaStore.MediaColumns.DATE_MODIFIED
        };

        try (Cursor cursor = getContentResolver().query(
            MediaStore.Downloads.EXTERNAL_CONTENT_URI,
            projection,
            MediaStore.MediaColumns.RELATIVE_PATH + "=? AND " + MediaStore.MediaColumns.IS_PENDING + "=0",
            new String[] { relativePath },
            MediaStore.MediaColumns.DATE_MODIFIED + " DESC",
            cancellation)) {
            cancellation.throwIfCanceled();
            if (cursor == null) {
                throw new IllegalStateException("系统未返回文件列表，请稍后重试。");
            }

            int idColumn = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns._ID);
            int nameColumn = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.DISPLAY_NAME);
            int sizeColumn = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.SIZE);
            int modifiedColumn = cursor.getColumnIndexOrThrow(MediaStore.MediaColumns.DATE_MODIFIED);
            while (true) {
                cancellation.throwIfCanceled();
                if (!cursor.moveToNext()) break;
                long id = cursor.getLong(idColumn);
                String name = cursor.getString(nameColumn);
                long size = cursor.getLong(sizeColumn);
                long modifiedAt = cursor.getLong(modifiedColumn) * 1000L;
                Uri uri = ContentUris.withAppendedId(MediaStore.Downloads.EXTERNAL_CONTENT_URI, id);
                String location = AndroidFileTransferReceiver.formatPublishedLocation(
                    Environment.getExternalStorageDirectory().getAbsolutePath(), relativePath, name, uri.toString());
                files.add(new ReceivedFileItem(name, size, modifiedAt, uri, location));
            }
        }
    }

    private void addAppSpecificReceivedFiles(List<ReceivedFileItem> files, CancellationSignal cancellation) {
        cancellation.throwIfCanceled();
        File directory = AndroidFileTransferReceiver.getAppSpecificReceiveDirectory(this);
        File[] localFiles = directory.listFiles(file -> {
            cancellation.throwIfCanceled();
            return file.isFile() && !AndroidFileTransferReceiver.isOwnedTemporaryFileName(file.getName());
        });
        cancellation.throwIfCanceled();
        if (localFiles == null) {
            if (directory.exists()) throw new IllegalStateException("接收目录无法读取，请检查存储是否可用。");
            return;
        }

        for (File file : localFiles) {
            cancellation.throwIfCanceled();
            files.add(new ReceivedFileItem(
                file.getName(),
                file.length(),
                file.lastModified(),
                RemoteDeskFileProvider.uriForReceivedFile(this, file),
                file.getAbsolutePath()));
        }
    }

    private void showReceivedFileActions(ReceivedFileItem file) {
        String[] actions = { "打开", "分享", "显示位置" };
        new AlertDialog.Builder(this)
            .setTitle(file.name)
            .setItems(actions, (dialog, which) -> {
                if (which == 0) {
                    openReceivedFile(file);
                } else if (which == 1) {
                    shareReceivedFile(file);
                } else {
                    showReceivedFileDetails("文件位置", "文件：" + file.name + "\n大小：" + formatBytes(file.size) +
                        "\n保存位置：\n" + file.location);
                }
            })
            .setPositiveButton("关闭", null)
            .show();
    }

    private void showReceivedFileDetails(String title, String message) {
        TextView details = new TextView(this);
        details.setText(message);
        details.setTextSize(16);
        details.setTextColor(AndroidUiTheme.TEXT);
        details.setTextIsSelectable(true);
        int padding = AndroidDisplay.dp(this, 24);
        details.setPadding(padding, padding / 2, padding, padding / 2);
        ScrollView container = new ScrollView(this);
        container.addView(details);
        new AlertDialog.Builder(this).setTitle(title).setView(container).setPositiveButton("关闭", null).show();
    }

    private void openReceivedFile(ReceivedFileItem file) {
        if (file.uri == null) {
            updateStatusPanel("文件路径：" + file.location);
            return;
        }

        try {
            String type = normalizeReceivedFileMimeType(getContentResolver().getType(file.uri), "*/*");
            Intent intent = new Intent(Intent.ACTION_VIEW)
                .setDataAndType(file.uri, type);
            intent.setClipData(ClipData.newUri(getContentResolver(), file.name, file.uri));
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            startActivity(Intent.createChooser(intent, "打开接收文件"));
        } catch (ActivityNotFoundException ex) {
            AndroidSessionLog.error("No app can open received file.", ex);
            updateStatusPanel("没有可打开该文件的应用");
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to open received file.", ex);
            updateStatusPanel(formatReceivedFileActionFailure("打开", ex));
        }
    }

    private void shareReceivedFile(ReceivedFileItem file) {
        if (file.uri == null) {
            updateStatusPanel("该文件只能在本机路径查看：" + file.location);
            return;
        }

        try {
            String type = normalizeReceivedFileMimeType(getContentResolver().getType(file.uri), "application/octet-stream");
            Intent intent = new Intent(Intent.ACTION_SEND)
                .setType(type)
                .putExtra(Intent.EXTRA_STREAM, file.uri);
            intent.setClipData(ClipData.newUri(getContentResolver(), file.name, file.uri));
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            startActivity(Intent.createChooser(intent, "分享接收文件"));
        } catch (ActivityNotFoundException ex) {
            AndroidSessionLog.error("No app can share received file.", ex);
            updateStatusPanel("没有可分享该文件的应用");
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to share received file.", ex);
            updateStatusPanel(formatReceivedFileActionFailure("分享", ex));
        }
    }

    static String formatReceivedFileActionFailure(String action, Throwable throwable) {
        return action + "接收文件失败：" + formatExceptionMessage(throwable);
    }

    static String normalizeReceivedFileMimeType(String type, String fallback) {
        String normalizedFallback = fallback == null || fallback.trim().isEmpty()
            ? "application/octet-stream"
            : fallback.trim();
        if (type == null || type.trim().isEmpty()) {
            return normalizedFallback;
        }

        return type.trim();
    }

    private void updateStatusPanel(String headline) {
        AndroidSessionLog.info("UI: " + headline);
        AndroidUiTheme.applyStatusBanner(this, statusView, headline);
        statusView.setVisibility(TextUtils.isEmpty(headline) || selectedPage == 0 && getString(R.string.controller_ready).equals(headline)
            ? View.GONE : View.VISIBLE);
        if (selectedPage == 2) readinessView.setText(localStatusText());
        boolean hostRunning = RemoteDeskForegroundService.isHostRunning();
        if (startHostButton != null) {
            startHostButton.setVisibility(hostRunning ? View.GONE : View.VISIBLE);
            startHostButton.setEnabled(!hostRunning && !hostLaunchPolicy.isPending());
            boolean compatible = hostRunning
                ? AndroidScreenCaptureSession.getInstance().isAccessibilityCapture()
                : AndroidHostResume.compatibleSelected(this);
            startHostButton.setText(AndroidHostStatusText.startAction(compatible,
                RemoteDeskAccessibilityService.canCaptureScreen(), RemoteDeskForegroundService.isCapturePaused()));
        }
        if (presenceHint == null) return; // The device panels can report status during layout construction.
        boolean serviceRunning = RemoteDeskForegroundService.isServiceRunning();
        returnToDesktopButton.setVisibility(hostRunning ? View.VISIBLE : View.GONE);
        returnToDesktopHint.setVisibility(hostRunning ? View.VISIBLE : View.GONE);
        stopButton.setVisibility(hostRunning || serviceRunning ? View.VISIBLE : View.GONE);
        stopButton.setText(hostRunning ? "停止被控与后台发现" : "停止后台发现");
        presenceButton.setVisibility(hostRunning || serviceRunning ? View.GONE : View.VISIBLE);
        presenceHint.setVisibility(presenceButton.getVisibility());
    }

    private String currentHeadline() {
        // This page controls another device. A missing local capture service
        // must not imply that connecting out requires screen-sharing permission.
        if (selectedPage == 0) return getString(R.string.controller_ready);
        if (selectedPage == 2) return "";
        return hostHeadline();
    }

    private String hostHeadline() {
        if (RemoteDeskForegroundService.isHostRunning()) {
            if (AndroidScreenCaptureSession.getInstance().isAccessibilityCapture()) {
                return "免重复授权被控正在运行\n" + AndroidScreenCaptureSession.getInstance().captureStatus();
            }
            return "被控端正在运行\n若远端看到黑屏，请返回手机桌面；设备密钥页可能被系统录屏保护遮蔽。";
        }

        String startFailure = RemoteDeskForegroundService.getLastStartFailure();
        String nextStep = AndroidHostStatusText.idleHeadline(RemoteDeskForegroundService.isServiceRunning(),
            AndroidHostResume.compatibleSelected(this), RemoteDeskAccessibilityService.canCaptureScreen(),
            RemoteDeskForegroundService.isCapturePaused());
        return AndroidHostStatusText.withStartFailure(startFailure, nextStep);
    }

    private String localStatusText() {
        boolean hasPassword = passwordEdit != null &&
            !passwordEdit.getText().toString().trim().isEmpty();
        boolean inputEnabled = AndroidInputInjector.isEnabled();
        boolean serviceRunning = RemoteDeskForegroundService.isServiceRunning();
        boolean hostRunning = RemoteDeskForegroundService.isHostRunning();
        boolean projectionGranted = AndroidScreenCaptureSession.getInstance().hasProjectionGrant();
        boolean compatible = AndroidHostResume.compatibleSelected(this);
        boolean activeCompatible = AndroidScreenCaptureSession.getInstance().isAccessibilityCapture();
        String discoveryStatus = hostRunning
            ? "正在广播完整被控能力"
            : serviceRunning
            ? "正在常驻广播 App 已打开，需在手机上启动被控端"
            : "仅广播 App 已打开，启动被控端后才能连接屏幕";
        String projectionStatus = AndroidHostStatusText.projectionStatus(hostRunning, activeCompatible,
            projectionGranted, compatible, RemoteDeskForegroundService.isCapturePaused());
        String capabilitiesStatus = hostRunning
            ? "屏幕观看、" + (activeCompatible ? "JPEG 兼容截图" : "H.264/JPEG") + "、剪贴板文本、文件接收" + (inputEnabled ? "、输入控制、聚焦文本输入" : "")
            : "待启动被控端后提供屏幕观看、剪贴板和文件接收";
        String notificationStatus = notificationPermissionStatus();
        String batteryOptimizationStatus = AndroidBatteryOptimization.formatStatus(
            AndroidBatteryOptimization.supportsBatteryOptimizationBypass(Build.VERSION.SDK_INT),
            AndroidBatteryOptimization.isIgnoringBatteryOptimizations(this));
        String h264Status = AndroidVideoCodecDiagnostics.formatH264Status(
            AndroidVideoCodecDiagnostics.cachedH264Report());

        return "设备密钥：" + (hasPassword ? "已设置" : "未设置") + "\n" +
            "屏幕录制：" + projectionStatus + "\n" +
            "通知权限：" + notificationStatus + "\n" +
            "电池优化：" + batteryOptimizationStatus + "\n" +
            "H.264编码：" + h264Status + "\n" +
            "无障碍输入：" + (inputEnabled ? "已启用，可远程点击/拖动/滚动/缩放/右键返回/中键主页/系统键/文本输入" : "未启用，仅可观看屏幕") + "\n" +
            "扫描状态：" + discoveryStatus + "\n" +
            "被控能力：" + capabilitiesStatus + "\n" +
            "连接端口：56565，发现端口：56566\n" +
            "本机地址：\n" + String.join("\n", localIpAddresses());
    }

    private void copyConnectionInfo() {
        boolean hasPassword = passwordEdit != null &&
            !passwordEdit.getText().toString().trim().isEmpty();
        boolean inputEnabled = AndroidInputInjector.isEnabled();
        boolean hostRunning = RemoteDeskForegroundService.isHostRunning();
        boolean projectionGranted = AndroidScreenCaptureSession.getInstance().hasProjectionGrant();
        String projectionStatus = AndroidHostStatusText.projectionStatus(hostRunning,
            AndroidScreenCaptureSession.getInstance().isAccessibilityCapture(), projectionGranted,
            AndroidHostResume.compatibleSelected(this), RemoteDeskForegroundService.isCapturePaused());
        String h264Status = AndroidVideoCodecDiagnostics.formatH264Status(
            AndroidVideoCodecDiagnostics.cachedH264Report());
        String text = AndroidConnectionInfoFormatter.format(
            localIpAddresses(),
            hostHeadline(),
            hasPassword,
            inputEnabled,
            projectionStatus,
            h264Status);

        ClipboardManager clipboard = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
        if (clipboard == null) {
            updateStatusPanel("复制连接信息失败：系统剪贴板不可用");
            return;
        }

        try {
            clipboard.setPrimaryClip(ClipData.newPlainText("RemoteDesk Android 连接信息", text));
            AndroidSessionLog.info("Copied Android connection info to clipboard.");
            updateStatusPanel("连接信息已复制，可在 Windows 端手填 IP 或用于排障");
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to copy Android connection info.", ex);
            updateStatusPanel(formatSystemActionFailure("复制连接信息", ex));
        }
    }

    private String notificationPermissionStatus() {
        if (Build.VERSION.SDK_INT < 33) {
            return "系统无需单独授权";
        }

        return checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
            ? "已允许"
            : "未允许，建议允许以确认被控端常驻状态";
    }

    private void openNotificationSettings() {
        Intent intent = new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
            .putExtra(Settings.EXTRA_APP_PACKAGE, getPackageName());

        try {
            startActivity(intent);
        } catch (ActivityNotFoundException ex) {
            AndroidSessionLog.error("Android notification settings activity was not found.", ex);
            openApplicationDetailsSettings();
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to open Android notification settings.", ex);
            openApplicationDetailsSettings();
        }
    }

    private void openAccessibilitySettings() {
        try {
            startActivity(new Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS));
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to open Android accessibility settings.", ex);
            updateStatusPanel(formatSystemActionFailure("打开无障碍设置", ex));
        }
    }

    private void openBatteryOptimizationSettings() {
        try {
            startActivity(AndroidBatteryOptimization.createSettingsIntent(this));
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to open Android battery optimization settings.", ex);
            try {
                startActivity(new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS));
            } catch (RuntimeException fallbackEx) {
                AndroidSessionLog.error("Failed to open Android fallback battery optimization settings.", fallbackEx);
                openApplicationDetailsSettings();
            }
        }
    }

    private void openApplicationDetailsSettings() {
        try {
            startActivity(new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS)
                .setData(Uri.parse("package:" + getPackageName())));
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to open Android application settings.", ex);
            updateStatusPanel(formatManualSettingsInstruction(ex));
        }
    }

    private void exportDiagnosticLog() {
        File file;
        try {
            file = AndroidSessionLog.exportToFile(this);
        } catch (Exception ex) {
            AndroidSessionLog.error("Failed to export diagnostic log.", ex);
            updateStatusPanel("导出诊断日志失败：" + formatExceptionMessage(ex));
            return;
        }

        try {
            Uri uri = RemoteDeskFileProvider.uriForDiagnosticFile(this, file);
            Intent intent = new Intent(Intent.ACTION_SEND)
                .setType("text/plain")
                .putExtra(Intent.EXTRA_SUBJECT, "RemoteDesk Android 诊断日志")
                .putExtra(Intent.EXTRA_STREAM, uri);
            intent.setClipData(ClipData.newUri(getContentResolver(), file.getName(), uri));
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            startActivity(Intent.createChooser(intent, "导出诊断日志"));
            updateStatusPanel("诊断日志已生成：" + file.getName());
        } catch (ActivityNotFoundException ex) {
            AndroidSessionLog.error("No app can share diagnostic log.", ex);
            updateStatusPanel("诊断日志已生成，但没有可分享的应用：" + file.getAbsolutePath());
        } catch (RuntimeException ex) {
            AndroidSessionLog.error("Failed to share diagnostic log.", ex);
            updateStatusPanel("诊断日志已生成，但分享失败：" + formatExceptionMessage(ex) + "：" + file.getAbsolutePath());
        }
    }

    static String formatSystemActionFailure(String action, Throwable throwable) {
        return action + "失败：" + formatExceptionMessage(throwable);
    }

    static String formatManualSettingsInstruction(Throwable throwable) {
        return "无法打开系统设置，请手动在系统设置中允许 RemoteDesk 相关权限：" +
            formatExceptionMessage(throwable);
    }

    private void clearDiagnosticLog() {
        try {
            AndroidSessionLog.clearPersistent(this);
            AndroidSessionLog.info("Diagnostic log cleared from Android UI.");
            updateStatusPanel("诊断日志已清空");
        } catch (Exception ex) {
            AndroidSessionLog.error("Failed to clear diagnostic log.", ex);
            updateStatusPanel("清空诊断日志失败：" + formatExceptionMessage(ex));
        }
    }

    private static List<String> localIpAddresses() {
        List<String> addresses = AndroidRelayAddresses.local();
        return addresses.isEmpty() ? Collections.singletonList("未获取到可用 IPv4 / IPv6") : addresses;
    }

    private static String formatBytes(long bytes) {
        String[] units = { "B", "KB", "MB", "GB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.length - 1) {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? bytes + " " + units[unit] : String.format(java.util.Locale.ROOT, "%.1f %s", value, units[unit]);
    }

    private static final class ReceivedFileListing {
        final List<ReceivedFileItem> files;
        final String warning;
        ReceivedFileListing(List<ReceivedFileItem> files, String warning) { this.files = files; this.warning = warning; }
    }

    private static final class ReceivedFileItem {
        final String name;
        final long size;
        final long modifiedAt;
        final Uri uri;
        final String location;

        ReceivedFileItem(String name, long size, long modifiedAt, Uri uri, String location) {
            this.name = name == null || name.trim().isEmpty() ? "remote-file" : name;
            this.size = Math.max(0, size);
            this.modifiedAt = modifiedAt;
            this.uri = uri;
            this.location = location;
        }

        String label() {
            return name + " · " + formatBytes(size) + " · " + location;
        }
    }

    static final class RemoteEndpoint {
        final String host;
        final int port;

        RemoteEndpoint(String host, int port) {
            this.host = host;
            this.port = port;
        }
    }
}
