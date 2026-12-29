package com.remotedesk.agent;

import android.app.AlertDialog;
import android.content.Context;
import android.content.Intent;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.view.View;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import java.util.List;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Consumer;

/** Online devices first; administrator configuration is hidden after enrollment. */
@android.annotation.SuppressLint("ViewConstructor") // Programmatic panel requiring an explicit connection callback; never inflated from XML.
final class AndroidRelayPanel extends LinearLayout {
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService worker = Executors.newSingleThreadExecutor(r -> AndroidRelay.thread("RelayDirectory", r));
    interface Connector { void connect(AndroidRelay.Options target, String name, boolean editKey); }
    private final Connector connectTarget;
    private final Consumer<String> useDirectAddress;
    private final LinearLayout content, devices, configuration, advanced;
    private final Button advancedButton;
    private Runnable backStateChanged = () -> {};
    private final LinearLayout directoryActions, localOptions;
    private final LinearLayout updateRow;
    private final TextView status, hostStatus, serverSummary, updateStatus;
    private final AndroidRelayPanelStatus panelStatus = new AndroidRelayPanelStatus();
    private final EditText server, sshPort, adminUser, adminPassword;
    private final CheckBox publish;
    private final Button installUpdate;
    private final Button saveButton, cancelSetupButton, manageButton, clearButton;
    private boolean restoringPublish;
    private boolean setupBusy;
    private AndroidRelay.Options saved;
    private String deviceId;
    private volatile boolean closed, active;
    private AndroidRelayPendingSocket pendingOperation; // Selected only on the UI thread.
    private AndroidRelayPendingSocket directoryRequest;
    private android.widget.PopupMenu deviceMenu;
    private boolean busy;
    private boolean nameDialogOpen;
    private AlertDialog nameDialog;
    private AlertDialog fleetDialog;
    private TextView fleetDevices, fleetNote;
    private AndroidRelayNetworkSelector.Dial fleetNotification;
    private static final String FLEET_HINT = "每 5 秒刷新。设备空闲后按本机设置安装，安卓可能需要确认。";
    private boolean fleetReadFailed;
    private volatile int epoch;
    private final AndroidRelayRefreshSchedule refreshSchedule = new AndroidRelayRefreshSchedule();
    private List<AndroidRelay.Device> displayedDevices = java.util.Collections.emptyList();
    private AndroidRelay.Options displayedOptions;
    private final Runnable ticker = new Runnable() {
        @Override public void run() {
            if (!active || closed) return;
            String hostText = getContext().getString(R.string.relay_host_status,
                RemoteDeskForegroundService.getRelayStatus());
            if (!hostText.contentEquals(hostStatus.getText())) hostStatus.setText(hostText);
            refreshUpdateUi();
            AndroidFleetUpdate.showForegroundAction(getContext(), saved);
            if (content.getVisibility() == VISIBLE &&
                    refreshSchedule.due(android.os.SystemClock.elapsedRealtime(), fleetDialog != null)) refresh();
            ui.postDelayed(this, 1000);
        }
    };

    AndroidRelayPanel(Context context, Consumer<AndroidRelay.Options> connectTarget) {
        this(context, connectTarget, null);
    }

    AndroidRelayPanel(Context context, Consumer<AndroidRelay.Options> connectTarget, Consumer<String> useDirectAddress) {
        this(context, (target, name, editKey) -> connectTarget.accept(target), useDirectAddress);
    }

    AndroidRelayPanel(Context context, Connector connectTarget, Consumer<String> useDirectAddress) {
        super(context);
        this.connectTarget = connectTarget;
        this.useDirectAddress = useDirectAddress;
        setOrientation(VERTICAL);
        content = new LinearLayout(context);
        content.setOrientation(VERTICAL);
        addView(content, layout());
        serverSummary = AndroidUiTheme.createSectionSubtitle(context, "尚未登录服务器");
        manageButton = button("服务器设置", false);
        AndroidUiTheme.styleInlineAction(context, manageButton, true);
        LinearLayout serverHeader = new LinearLayout(context);
        serverHeader.setGravity(android.view.Gravity.CENTER_VERTICAL);
        serverHeader.addView(serverSummary, new LayoutParams(0, LayoutParams.WRAP_CONTENT, 1));
        serverHeader.addView(manageButton);
        content.addView(serverHeader, layout());
        configuration = new LinearLayout(context);
        configuration.setOrientation(VERTICAL);
        content.addView(configuration, layout());
        manageButton.setOnClickListener(view -> {
            if (configuration.getVisibility() == VISIBLE) closeSettings();
            else openSettings();
        });
        server = field("服务器地址 / IP", false);
        adminPassword = field("服务器管理员密码", true);
        adminPassword.setHint("服务器管理员密码");
        configuration.addView(AndroidUiTheme.createSectionSubtitle(context,
            "默认账号为 root，可在高级设置中更改。管理员密码仅用于本次登录。"), layout());
        adminPassword.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        advanced = new LinearLayout(context);
        advanced.setOrientation(VERTICAL);
        advanced.setVisibility(GONE);
        advancedButton = button("展开高级设置", false);
        advancedButton.setOnClickListener(view -> setAdvanced(advanced.getVisibility() != VISIBLE));
        configuration.addView(advancedButton, layout());
        sshPort = field(advanced, "SSH 端口（默认 22）", false);
        sshPort.setInputType(InputType.TYPE_CLASS_NUMBER);
        adminUser = field(advanced, "服务器管理员账号", false);
        advanced.addView(AndroidUiTheme.createSectionSubtitle(context,
            "默认 root。中继端口和内部连接配置自动获取，无需填写密钥或证书。"), layout());
        configuration.addView(advanced, layout());
        publish = new CheckBox(context);
        publish.setTextColor(AndroidUiTheme.TEXT);
        publish.setChecked(true);
        configuration.addView(publish, layout());
        status = new TextView(context);
        status.setTextColor(AndroidUiTheme.MUTED);
        hostStatus = new TextView(context);
        hostStatus.setTextColor(AndroidUiTheme.MUTED);
        localOptions = new LinearLayout(context);
        localOptions.setOrientation(VERTICAL);
        localOptions.addView(hostStatus, layout());
        CheckBox autoUpdate = new CheckBox(context);
        autoUpdate.setText("本机空闲时自动安装中继上的新版");
        autoUpdate.setChecked(AndroidFleetUpdate.enabled(context));
        autoUpdate.setOnCheckedChangeListener((box, enabled) -> AndroidFleetUpdate.setEnabled(context, enabled));
        if (!BuildConfig.DEBUG) localOptions.addView(autoUpdate, layout());
        installUpdate = button("检查并更新", false);
        updateStatus = AndroidUiTheme.createSectionSubtitle(context, "");
        installUpdate.setOnClickListener(view -> {
            AndroidFleetUpdate.checkNow(context, saved);
            refreshUpdateUi();
            AndroidFleetUpdate.showForegroundAction(context, saved);
        });
        saveButton = button("登录服务器", true);
        saveButton.setOnClickListener(view -> save());
        configuration.addView(saveButton, layout());
        cancelSetupButton = button("取消登录", false);
        cancelSetupButton.setVisibility(GONE);
        cancelSetupButton.setOnClickListener(view -> cancelSetup());
        configuration.addView(cancelSetupButton, layout());
        Button refresh = button("刷新在线设备", false);
        refresh.setOnClickListener(view -> refresh());
        directoryActions = AndroidUiTheme.actionRow(context, refresh, installUpdate);
        content.addView(directoryActions, layout());
        updateRow = new LinearLayout(context);
        updateRow.setGravity(android.view.Gravity.CENTER_VERTICAL);
        updateRow.addView(updateStatus, new LayoutParams(0, LayoutParams.WRAP_CONTENT, 1));
        Button fleet = button("更新中心", false);
        AndroidUiTheme.styleInlineAction(context, fleet, false);
        fleet.setOnClickListener(view -> showFleetCenter());
        updateRow.addView(fleet, new LayoutParams(LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT));
        content.addView(updateRow, layout());
        content.addView(status, layout());
        Button report = button("立即上报本机 IP", false);
        report.setOnClickListener(view -> {
            if (!RemoteDeskForegroundService.isServiceRunning()) {
                setStatus("请先启动本机被控端并启用中转上线。");
                return;
            }
            getContext().startService(new Intent(getContext(), RemoteDeskForegroundService.class)
                .putExtra(RemoteDeskForegroundService.EXTRA_REPORT_ADDRESS, true));
            setStatus("已请求上报；稍后刷新在线设备可核对地址。");
        });
        localOptions.addView(report, layout());
        devices = new LinearLayout(context);
        devices.setOrientation(VERTICAL);
        content.addView(devices, layout());
        configuration.addView(localOptions, layout());
        clearButton = button("退出服务器", false);
        clearButton.setOnClickListener(view -> new AlertDialog.Builder(context)
            .setTitle("退出服务器？").setMessage("本机将从此服务器下线，设备记录和设备密钥保留。再次接入需要服务器管理员密码。\n\n如果服务器重装或身份变化，请先核实，再退出并重新登录。")
            .setNegativeButton("取消", null).setPositiveButton("退出服务器", (dialog, which) -> clear()).show());
        configuration.addView(clearButton, layout());
        try {
            deviceId = AndroidRelaySettings.localDeviceId(context);
            saved = AndroidRelaySettings.load(context);
            if (saved != null) {
                deviceId = saved.deviceId;
                server.setText(saved.serverAddress); sshPort.setText(String.format(java.util.Locale.ROOT, "%d", saved.sshPort));
                adminUser.setText(saved.adminUsername);
                publish.setChecked(saved.publish);
                setStatus(R.string.relay_saved_private);
            } else {
                sshPort.setText(R.string.relay_default_ssh_port); adminUser.setText(R.string.relay_default_admin);
                setStatus("");
            }
        } catch (Exception ex) { setStatus("中转配置无法读取，请重新登录服务器。"); }
        updateServerUi();
        publish.setOnCheckedChangeListener((button, checked) -> updatePublish(checked));
    }

    private void updateServerUi() {
        boolean configured = saved != null;
        publish.setText(configured ? R.string.relay_publish_addresses : R.string.relay_publish_after_login);
        serverSummary.setText(configured ? "服务器：" + saved.serverAddress + " · 已保存登录" : "登录你的中继服务器");
        configuration.setVisibility(configured ? GONE : VISIBLE);
        manageButton.setVisibility(configured ? VISIBLE : GONE);
        manageButton.setText("服务器设置");
        adminPassword.setHint(configured ? "沿用当前登录可留空" : "服务器管理员密码");
        saveButton.setText(configured ? "验证并保存" : "登录服务器");
        clearButton.setVisibility(configured ? VISIBLE : GONE);
        directoryActions.setVisibility(configured ? VISIBLE : GONE);
        updateRow.setVisibility(configured ? VISIBLE : GONE);
        localOptions.setVisibility(configured ? VISIBLE : GONE);
        publish.setEnabled(!setupBusy);
        setAdvanced(false);
        refreshUpdateUi();
    }

    boolean configured() { return saved != null; }

    void onBackStateChanged(Runnable listener) { backStateChanged = listener; }

    boolean hasSettingsToClose() {
        return configuration.getVisibility() == VISIBLE && (advanced.getVisibility() == VISIBLE || configured());
    }

    void backFromSettings() {
        if (advanced.getVisibility() == VISIBLE) setAdvanced(false);
        else closeSettings();
    }

    private void setAdvanced(boolean expanded) {
        advanced.setVisibility(expanded ? VISIBLE : GONE);
        advancedButton.setText(expanded ? "收起高级设置" : "展开高级设置");
        backStateChanged.run();
    }

    private void closeSettings() {
        configuration.setVisibility(GONE);
        manageButton.setText("服务器设置");
        setAdvanced(false);
    }

    void openSettings() {
        configuration.setVisibility(VISIBLE);
        if (configured()) manageButton.setText("收起服务器设置");
        backStateChanged.run();
        server.post(() -> server.requestRectangleOnScreen(new android.graphics.Rect(0, 0, server.getWidth(), server.getHeight()), true));
    }

    private void refreshUpdateUi() {
        String message = AndroidFleetUpdate.message(saved);
        if (!message.contentEquals(updateStatus.getText())) updateStatus.setText(message);
        String label = AndroidFleetUpdate.hasConfirmation() ? "继续安装新版" : "检查并更新";
        if (!label.contentEquals(installUpdate.getText())) installUpdate.setText(label);
        installUpdate.setEnabled(saved != null && !AndroidFleetUpdate.manualRunning());
    }

    private void showFleetCenter() {
        if (saved == null || closed || !active || fleetDialog != null) return;
        Context context = getContext();
        ScrollView scroll = new ScrollView(context);
        LinearLayout panel = new LinearLayout(context);
        panel.setOrientation(VERTICAL);
        int pad = AndroidDisplay.dp(context, 20);
        panel.setPadding(pad, pad / 2, pad, 0);
        scroll.addView(panel);
        Button refreshList = button("刷新状态", false);
        Button notify = button("通知检查更新", true);
        panel.addView(AndroidUiTheme.actionRow(context, refreshList, notify), layout());
        fleetReadFailed = false;
        fleetNote = AndroidUiTheme.createSectionSubtitle(context, FLEET_HINT);
        panel.addView(fleetNote, layout());
        fleetDevices = AndroidUiTheme.createSectionSubtitle(context, "正在读取在线设备…");
        fleetDevices.setTextIsSelectable(true);
        panel.addView(fleetDevices, layout());
        AlertDialog dialog = new AlertDialog.Builder(context).setTitle("更新中心").setView(scroll)
            .setNegativeButton("关闭", null).create();
        fleetDialog = dialog;
        dialog.setOnDismissListener(ignored -> {
            if (fleetDialog != dialog) return;
            AndroidRelay.closeAsync(fleetNotification, work -> AndroidRelay.thread("FleetClose", work).start());
            fleetNotification = null;
            fleetDialog = null;
            fleetNote = fleetDevices = null;
        });
        refreshList.setOnClickListener(view -> refresh());
        notify.setOnClickListener(view -> {
            if (closed || saved == null || fleetNotification != null) return;
            fleetReadFailed = false;
            AndroidRelay.Options options = saved;
            AndroidRelayNetworkSelector.Dial dial = new AndroidRelayNetworkSelector.Dial();
            fleetNotification = dial;
            notify.setEnabled(false);
            fleetNote.setText("正在通知在线设备…");
            worker.execute(() -> {
                int count = -1;
                try (dial) { count = AndroidFleetUpdate.notifyUpdates(context, options, dial); }
                catch (Exception ignored) { }
                final int notified = count;
                ui.post(() -> {
                    if (closed || !active || fleetDialog != dialog || saved != options) return;
                    fleetNotification = null;
                    fleetReadFailed = false;
                    notify.setEnabled(true);
                    fleetNote.setText(notified < 0 ? "通知失败，请检查中继连接和版本。" :
                        "已通知 " + notified + " 台可升级设备。忙碌设备将在空闲后检查。");
                    refresh();
                });
            });
        });
        dialog.show();
        refresh();
    }

    private void showUpdateRows(List<AndroidRelay.Device> online) {
        if (fleetDevices == null) return;
        if (online == null) {
            fleetReadFailed = true;
            fleetNote.setText("读取失败，列表可能已过期。请检查中继连接。");
            return;
        }
        if (fleetReadFailed) {
            fleetReadFailed = false;
            fleetNote.setText(FLEET_HINT);
        }
        fleetDialog.setTitle("更新中心 · 在线 " + online.size() + " 台");
        android.text.SpannableStringBuilder text = new android.text.SpannableStringBuilder();
        if (online.isEmpty()) text.append("暂无在线设备。");
        for (AndroidRelay.Device device : online) {
            if (text.length() > 0) text.append("\n\n");
            int start = text.length();
            text.append(device.name).append(" · ").append(device.platform);
            if (device.deviceId.equals(saved.deviceId)) text.append("（本机）");
            text.setSpan(new android.text.style.StyleSpan(android.graphics.Typeface.BOLD), start, text.length(),
                android.text.Spanned.SPAN_EXCLUSIVE_EXCLUSIVE);
            text.append("\n").append(device.updateText);
        }
        if (!text.toString().contentEquals(fleetDevices.getText())) fleetDevices.setText(text);
    }

    private void updatePublish(boolean enabled) {
        if (restoringPublish || saved == null || closed || setupBusy) return;
        AndroidRelay.Options previous = saved;
        try {
            AndroidRelay.Options next = AndroidRelayUiPolicy.publish(previous, enabled,
                options -> AndroidRelaySettings.save(getContext(), options));
            saved = next;
            epoch++; closePendingOperation();
            if (displayedOptions == previous) showDevices(next, displayedDevices);
            refreshSchedule.reset();
            panelStatus.beginSetup();
            applyHostSettings();
            setStatus(enabled ? "已允许本机上线；被控端开启后自动发布。" : "已停止本机中继发布，仍可连接其他设备。");
        } catch (Exception failure) {
            // If persistence failed, the effective configuration is unchanged.
            // If the service could not be notified, keep the saved state visible.
            restoringPublish = true;
            publish.setChecked(saved.publish);
            restoringPublish = false;
            showSetupFailure(saved == previous ? "修改未保存，开关已恢复，请重试。" : "设置已保存，但服务更新失败；请重启本机被控端。",
                saved != previous);
        }
    }

    private LayoutParams layout() {
        LayoutParams value = new LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT);
        value.bottomMargin = Math.round(8 * getResources().getDisplayMetrics().density);
        return value;
    }

    private EditText field(String label, boolean secret) {
        return field(configuration, label, secret);
    }

    private EditText field(LinearLayout parent, String label, boolean secret) {
        TextView caption = AndroidUiTheme.createFieldLabel(getContext(), label);
        parent.addView(caption, layout());
        EditText input = new EditText(getContext());
        input.setId(View.generateViewId());
        caption.setLabelFor(input.getId());
        input.setHint(label); input.setSingleLine(true); input.setSaveEnabled(false);
        input.setInputType(InputType.TYPE_CLASS_TEXT | (secret ? InputType.TYPE_TEXT_VARIATION_PASSWORD : InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD));
        AndroidUiTheme.styleInput(getContext(), input);
        parent.addView(input, layout());
        return input;
    }

    private Button button(String text, boolean primary) {
        Button button = new Button(getContext()); button.setText(text);
        AndroidUiTheme.styleButton(getContext(), button, primary ? AndroidUiTheme.ButtonRole.PRIMARY : AndroidUiTheme.ButtonRole.SECONDARY);
        return button;
    }

    private void applyHostSettings() {
        if (RemoteDeskForegroundService.isServiceRunning()) {
            getContext().startService(new Intent(getContext(), RemoteDeskForegroundService.class)
                .putExtra(RemoteDeskForegroundService.EXTRA_REFRESH_RELAY, true));
        }
    }

    private void save() {
        if (closed || !active || setupBusy) return;
        panelStatus.beginSetup();
        try {
            if (deviceId == null) deviceId = AndroidRelaySettings.localDeviceId(getContext());
            if (server.getText().toString().trim().isEmpty()) {
                server.requestFocus();
                server.setError("请输入中继服务器地址");
                return;
            }
            String portText = sshPort.getText().toString().trim();
            int loginPort = portText.isEmpty() ? 22 : Integer.parseInt(portText);
            String host = AndroidRelay.checkedServer(server.getText().toString(), loginPort);
            String username = AndroidRelayAdminLogin.username(adminUser.getText().toString());
            boolean reuse = adminPassword.length() == 0 && saved != null &&
                saved.serverAddress.equalsIgnoreCase(host) && saved.sshPort == loginPort && saved.adminUsername.equals(username);
            if (adminPassword.length() == 0 && !reuse) {
                adminPassword.requestFocus();
                adminPassword.setError("请输入服务器管理员密码");
                return;
            }
            final int generation = ++epoch;
            closePendingOperation();
            setSetupBusy(true);
            if (reuse) {
                verifyAndSave(new AndroidRelay.Options(saved.serverAddress, saved.port, saved.accessToken,
                    saved.tlsCertificateSha256, deviceId, publish.isChecked(), saved.sshPort,
                    saved.adminUsername, saved.sshHostKeySha256), generation);
                return;
            }
            String expected = AndroidRelayAdminLogin.knownIdentity(saved, host, loginPort);
            boolean publishDevice = publish.isChecked();
            byte[] secret = adminPassword.getText().toString().getBytes(java.nio.charset.StandardCharsets.UTF_8);
            adminPassword.setText("");
            AndroidRelayAdminLogin.Operation operation = new AndroidRelayAdminLogin.Operation();
            beginPendingOperation().accept(operation);
            setStatus("正在登录服务器 SSH 并自动获取中继配置……");
            try {
                worker.execute(() -> {
                    try {
                        if (closed || !active || epoch != generation) return;
                        AndroidRelay.Options options = operation.login(getContext().getApplicationContext(), host,
                            loginPort, username, secret, expected, deviceId, publishDevice);
                        ui.post(() -> { if (setupCurrent(generation)) verifyAndSave(options, generation); });
                    } catch (AndroidRelayAdminLogin.LoginFailure ex) { setupFailed(generation, ex.getMessage()); }
                    finally { java.util.Arrays.fill(secret, (byte) 0); operation.close(); }
                });
            } catch (RuntimeException failure) {
                java.util.Arrays.fill(secret, (byte) 0); operation.close(); throw failure;
            }
        } catch (NumberFormatException ex) {
            showSetupFailure(getContext().getString(R.string.relay_invalid_port));
        } catch (IllegalArgumentException ex) {
            showSetupFailure(ex.getMessage());
        } catch (AndroidRelayAdminLogin.LoginFailure ex) {
            showSetupFailure(ex.getMessage());
        } catch (Exception ex) {
            setSetupBusy(false);
            showSetupFailure("无法开始配置，请检查本机存储状态后重试。");
        }
    }

    private void setSetupBusy(boolean value) {
        setupBusy = value;
        for (EditText field : new EditText[] {server, sshPort, adminUser, adminPassword}) field.setEnabled(!value);
        publish.setEnabled(!value);
        saveButton.setEnabled(!value);
        manageButton.setEnabled(!value);
        cancelSetupButton.setVisibility(value ? VISIBLE : GONE);
    }

    private boolean setupCurrent(int generation) { return !closed && active && setupBusy && epoch == generation; }

    private AndroidRelayPendingSocket beginPendingOperation() {
        closePendingOperation();
        pendingOperation = new AndroidRelayPendingSocket();
        return pendingOperation;
    }

    private void closePendingOperation() {
        busy = false;
        directoryRequest = null;
        if (pendingOperation != null) {
            // The directory worker may itself be blocked on this TLS socket.
            pendingOperation.close(work -> AndroidRelay.thread("DirectoryClose", work).start());
            pendingOperation = null;
        }
    }

    private void setupFailed(int generation, String message) {
        ui.post(() -> {
            if (!setupCurrent(generation)) return;
            setSetupBusy(false);
            showSetupFailure(message);
        });
    }

    private void cancelSetup() {
        panelStatus.beginSetup();
        epoch++;
        closePendingOperation();
        setSetupBusy(false);
        setStatus("已取消，原配置未更改。");
    }

    private void verifyAndSave(AndroidRelay.Options options, int generation) {
        if (!setupCurrent(generation)) return;
        setStatus("服务器配置已就绪，正在验证公网中继连接……");
        final AndroidRelayPendingSocket pending = beginPendingOperation();
        worker.execute(() -> {
            try {
                // Reconnect with the exact accepted identity. The observation
                // socket is never reused to send credentials or directory data.
                AndroidRelay.listDevices(getContext(), options, pending);
                ui.post(() -> {
                    if (!setupCurrent(generation)) return;
                    try {
                        AndroidRelaySettings.save(getContext(), options);
                        saved = options;
                        epoch++;
                        server.setText(options.serverAddress);
                        sshPort.setText(String.format(java.util.Locale.ROOT, "%d", options.sshPort));
                        adminUser.setText(options.adminUsername);
                        clearDevices();
                        setSetupBusy(false);
                        updateServerUi();
                        try { applyHostSettings(); }
                        catch (Exception serviceFailure) {
                            showSetupFailure("登录已保存，但服务更新失败；请重启本机被控端。", true);
                            refresh();
                            return;
                        }
                        setStatus("服务器登录成功，下次自动连接；root 密码未保存。");
                        refresh();
                    } catch (Exception ex) {
                        setSetupBusy(false);
                        showSetupFailure("连接成功，但本机无法保存配置，请检查存储后重试。");
                    }
                });
            } catch (AndroidRelay.IdentityFailure ex) { setupFailed(generation, ex.getMessage()); }
            catch (Exception ex) { setupFailed(generation, "中继连接未完成，请检查服务器中继端口是否开放；可重新用 root 密码登录。原配置未更改。"); }
        });
    }

    private void clear() {
        try {
            cancelSetup();
            AndroidRelaySettings.save(getContext(), null);
            saved = null; epoch++; clearDevices();
            adminPassword.setText(""); server.setText("");
            sshPort.setText(R.string.relay_default_ssh_port); adminUser.setText(R.string.relay_default_admin);
            closePendingOperation();
            updateServerUi();
            try { applyHostSettings(); }
            catch (Exception serviceFailure) {
                showSetupFailure("已退出并清除登录，但服务更新失败；请重启本机被控端以停止旧连接。", true);
                return;
            }
            setStatus("已退出服务器，设备记录和设备密钥保留。");
        } catch (Exception ex) { showSetupFailure("配置清除失败，请重试。"); }
    }

    private void showSetupFailure(String message) {
        showSetupFailure(message, false);
    }

    private void showSetupFailure(String message, boolean persistenceCompleted) {
        setSetupBusy(false);
        panelStatus.failed(message, persistenceCompleted);
        setStatus("");
    }

    private void setStatus(int resourceId) { setStatus(getContext().getString(resourceId)); }
    private void setStatus(String message) {
        String feedback = panelStatus.display(message);
        status.setText(feedback);
        status.setVisibility(feedback.isEmpty() ? GONE : VISIBLE);
    }

    private void refresh() {
        if (!active || closed || busy || setupBusy || nameDialogOpen || deviceMenu != null || saved == null) return;
        refreshSchedule.started(android.os.SystemClock.elapsedRealtime());
        final int generation = epoch;
        final AndroidRelay.Options options = saved;
        final AndroidRelayPendingSocket pending = beginPendingOperation();
        directoryRequest = pending;
        busy = true;
        // Keep the current rows while the request is in flight. Clearing them
        // here shrinks the enclosing ScrollView, clamps its offset and moves the
        // device under the user's finger every time the timer refreshes.
        if (devices.getChildCount() == 0) setStatus("正在读取在线设备……");
        worker.execute(() -> {
            List<AndroidRelay.Device> result = null;
            String identityError = null;
            try {
                result = AndroidRelay.listDevices(getContext(), options, pending);
            } catch (AndroidRelay.IdentityFailure ex) { identityError = ex.getMessage(); }
            catch (Exception ignored) { }
            final List<AndroidRelay.Device> online = result;
            final String safeIdentityError = identityError;
            ui.post(() -> {
                if (pendingOperation != pending) return;
                busy = false;
                directoryRequest = null;
                if (closed || !active || nameDialogOpen || deviceMenu != null) return;
                if (epoch != generation) { refresh(); return; }
                refreshSchedule.received(android.os.SystemClock.elapsedRealtime(), online);
                showUpdateRows(online);
                if (online == null) {
                    if (safeIdentityError != null) setStatus(safeIdentityError);
                    else setStatus(devices.getChildCount() == 0 ? getContext().getString(R.string.relay_directory_failed)
                        : "刷新失败，以下为上次读取的设备。");
                    return;
                }
                setStatus(online.isEmpty() ? "暂无在线设备。请在另一台设备上登录同一中继并开启上线。"
                    : getContext().getString(R.string.relay_online_count, online.size()));
                showDevices(options, online);
            });
        });
    }

    void viewerClosed(String deviceId) { refreshSchedule.viewerClosed(deviceId); }

    private void clearDevices() {
        refreshSchedule.reset();
        devices.removeAllViews();
        displayedDevices = java.util.Collections.emptyList();
        displayedOptions = null;
    }

    private void showDevices(AndroidRelay.Options options, List<AndroidRelay.Device> online) {
        if (displayedOptions == options && AndroidRelayDeviceList.same(displayedDevices, online)) return;
        devices.removeAllViews();
        displayedDevices = new java.util.ArrayList<>(online);
        displayedOptions = options;
        for (AndroidRelay.Device device : online) addDeviceRow(options, device);
    }

    private void addDeviceRow(AndroidRelay.Options options, AndroidRelay.Device device) {
        boolean local = device.deviceId.equals(deviceId);
        String action = local ? "本机" : device.desktopAvailable ? (device.busy ? "桌面使用中 · 可接管" : "连接桌面")
            : device.sshAvailable ? "打开 SSH / Codex" : "远程桌面与 SSH 均未开启";
        LinearLayout row = new LinearLayout(getContext());
        row.setGravity(android.view.Gravity.CENTER_VERTICAL);
        row.setBackground(AndroidUiTheme.shape(getContext(), AndroidUiTheme.SURFACE_MUTED, 12, AndroidUiTheme.BORDER, 1));
        Button item = button(device.name + "\n" + device.platform + " · " + action, false);
        AndroidUiTheme.styleInlineAction(getContext(), item, false);
        AndroidUiTheme.styleDeviceButton(getContext(), item);
        item.setEnabled(!local && (device.desktopAvailable || device.sshAvailable));
        // Rows survive pause/resume during a refresh. Bind them to the actual
        // server and attached row; only asynchronous work owns a request epoch.
        java.util.function.BooleanSupplier current = () -> active && !closed && !setupBusy
            && saved == options && row.isAttachedToWindow();
        item.setOnClickListener(v -> {
            if (!current.getAsBoolean()) return;
            if (device.desktopAvailable) connectTarget.connect(options.target(device.deviceId), device.name, false);
            else openSshSystem(options, device, epoch);
        });
        if (!local && device.desktopAvailable) item.setOnLongClickListener(v -> {
            if (current.getAsBoolean()) connectTarget.connect(options.target(device.deviceId), device.name, true);
            return true;
        });
        row.addView(item, new LayoutParams(0, LayoutParams.WRAP_CONTENT, 1));
        if (!local && device.sshAvailable && device.desktopAvailable) {
            Button ssh = button("SSH", false);
            AndroidUiTheme.styleInlineAction(getContext(), ssh, true);
            ssh.setContentDescription("SSH 终端或 Codex 会话 · " + device.name);
            ssh.setMinimumWidth(AndroidDisplay.dp(getContext(), 48));
            ssh.setMinWidth(AndroidDisplay.dp(getContext(), 48));
            ssh.setOnClickListener(v -> { if (current.getAsBoolean()) openSshSystem(options, device, epoch); });
            row.addView(ssh);
        }
        Button more = AndroidUiTheme.deviceMenuButton(getContext(), "更多操作 · " + device.name);
        more.setOnClickListener(v -> {
            if (!current.getAsBoolean()) return;
            android.widget.PopupMenu menu = new android.widget.PopupMenu(getContext(), more);
            deviceMenu = menu;
            menu.setOnDismissListener(closedMenu -> { if (deviceMenu == closedMenu) deviceMenu = null; });
            if (!local && device.sshAvailable) menu.getMenu().add("SSH / Codex 会话…").setOnMenuItemClickListener(m -> {
                if (current.getAsBoolean()) openSshSystem(options, device, epoch);
                return true;
            });
            if (!local && device.desktopAvailable) menu.getMenu().add("更换设备密钥并连接").setOnMenuItemClickListener(m -> {
                if (current.getAsBoolean()) connectTarget.connect(options.target(device.deviceId), device.name, true);
                return true;
            });
            menu.getMenu().add("共享名称").setOnMenuItemClickListener(m -> {
                if (current.getAsBoolean()) showNameDialog(options, device);
                return true;
            });
            if (!local && useDirectAddress != null && !device.directAddresses.isEmpty() && device.directPort > 0)
                menu.getMenu().add("查看 / 使用 IP").setOnMenuItemClickListener(m -> {
                    if (current.getAsBoolean()) showAddresses(options, device.deviceId);
                    return true;
                });
            menu.show();
        });
        row.addView(more, new LayoutParams(AndroidDisplay.dp(getContext(), 48), LayoutParams.WRAP_CONTENT));
        devices.addView(row, layout());
    }

    private void showAddresses(AndroidRelay.Options options, String id) {
        if (closed || !active || setupBusy || saved != options || !deviceRequestAvailable()) return;
        final int generation = epoch;
        final AndroidRelayPendingSocket pending = beginPendingOperation();
        busy = true;
        setStatus("正在核对设备最新地址……");
        worker.execute(() -> {
            AndroidRelay.Device result = null;
            try {
                for (AndroidRelay.Device device : AndroidRelay.listDevices(getContext(), options, pending))
                    if (device.deviceId.equals(id)) result = device;
            } catch (Exception ignored) { }
            final AndroidRelay.Device target = result;
            ui.post(() -> {
                if (pendingOperation != pending) return;
                busy = false;
                if (closed || !active || epoch != generation || saved != options) return;
                if (target == null || target.directAddresses.isEmpty() || target.directPort == 0) {
                    setStatus("无法取得最新地址；请刷新列表，或使用中转连接。"); return;
                }
                setStatus("已取得 IPv4 / IPv6 地址；可达且防火墙允许时可直连，不可达时仍可中转。");
                String[] addresses = new String[target.directAddresses.size()];
                for (int i = 0; i < addresses.length; i++) addresses[i] = AndroidRelayAddresses.endpoint(target.directAddresses.get(i), target.directPort);
                new AlertDialog.Builder(getContext()).setTitle(target.name + " · 选择地址填入直连")
                    .setItems(addresses, (dialog, index) -> {
                        if (!closed && active && epoch == generation && saved == options) useDirectAddress.accept(addresses[index]);
                    }).setNegativeButton("取消", null).show();
            });
        });
    }

    private void openSshSystem(AndroidRelay.Options options, AndroidRelay.Device device, int generation) {
        if (device.sshTargets.isEmpty()) {
            AndroidSshTerminalActivity.launch(getContext(), options.target(device.deviceId), device.name,
                null, device.platform);
            return;
        }
        java.util.List<String> ids = new java.util.ArrayList<>(), labels = new java.util.ArrayList<>();
        ids.add(device.deviceId); labels.add("Windows");
        for (java.util.Map.Entry<String,String> e : device.sshTargets.entrySet()) {
            ids.add(e.getKey()); labels.add("WSL · " + e.getValue());
        }
        new AlertDialog.Builder(getContext()).setTitle("SSH 目标系统 · " + device.name)
            .setItems(labels.toArray(new String[0]), (dialog, index) -> {
                if (closed || !active || setupBusy || epoch != generation || saved != options) return;
                AndroidSshTerminalActivity.launch(getContext(), options.target(ids.get(index)),
                    device.name + " · " + labels.get(index), device.deviceId, device.platform);
            }).setNegativeButton("取消", null).show();
    }

    private boolean deviceRequestAvailable() {
        if (!busy || pendingOperation == directoryRequest) return true;
        android.widget.Toast.makeText(getContext(), "正在处理上一项操作，请稍后重试。", android.widget.Toast.LENGTH_SHORT).show();
        return false;
    }

    private void showNameDialog(AndroidRelay.Options options, AndroidRelay.Device device) {
        if (closed || !active || setupBusy || nameDialogOpen || saved != options || !deviceRequestAvailable()) return;
        if (!device.canRename) {
            new AlertDialog.Builder(getContext()).setTitle("共享名称").setMessage(device.namingUnavailableReason)
                .setPositiveButton("知道了", null).show();
            return;
        }
        final int generation = epoch;
        // field(...) also attaches to the server configuration. This input
        // belongs only to the dialog and must not acquire a second parent.
        EditText input = new EditText(getContext());
        input.setHint("输入共享名称（可留空）");
        input.setSaveEnabled(false);
        AndroidUiTheme.styleInput(getContext(), input);
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_CAP_SENTENCES);
        input.setSingleLine(true);
        input.setFilters(new android.text.InputFilter[] {new android.text.InputFilter.LengthFilter(80)});
        input.setText(device.sharedName);
        input.selectAll();
        LinearLayout body = new LinearLayout(getContext());
        body.setOrientation(VERTICAL);
        int padding = Math.round(20 * getResources().getDisplayMetrics().density);
        body.setPadding(padding, 0, padding, 0);
        body.addView(AndroidUiTheme.createSectionSubtitle(getContext(),
            "设备：" + device.name + "\n保存在中继服务器，使用同一服务器的所有设备可见。\n不更改系统名称或设备密钥；清空可恢复系统原名。\n系统原名：" + device.originalName), layout());
        body.addView(input, layout());
        ScrollView form = new ScrollView(getContext());
        form.addView(body);
        AlertDialog dialog = new AlertDialog.Builder(getContext()).setTitle("共享名称")
            .setView(form).setNegativeButton("取消", null).setPositiveButton("保存并同步", null).create();
        nameDialogOpen = true;
        nameDialog = dialog;
        dialog.setOnDismissListener(ignored -> { nameDialogOpen = false; if (nameDialog == dialog) nameDialog = null; });
        dialog.setOnShowListener(ignored -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            if (closed || !active || setupBusy || saved != options || epoch != generation) { dialog.dismiss(); return; }
            String name;
            try { name = AndroidRelayDeviceName.normalize(input.getText().toString()); }
            catch (IllegalArgumentException error) { input.setError(error.getMessage()); return; }
            dialog.dismiss();
            final AndroidRelayPendingSocket pending = beginPendingOperation();
            busy = true;
            setStatus("正在保存共享名称……");
            worker.execute(() -> {
                String error = null;
                try {
                    AndroidRelay.renameDevice(getContext(), options.target(device.deviceId), name, pending);
                } catch (Exception failure) {
                    error = failure instanceof java.net.SocketException || failure instanceof java.net.SocketTimeoutException
                        ? "保存名称的连接中断或超时，请刷新在线列表核对后重试。" : failure.getMessage();
                    if (error == null || error.isEmpty()) error = "共享名称保存失败，请刷新在线列表核对后重试。";
                }
                final String failure = error;
                ui.post(() -> {
                    if (pendingOperation != pending) return;
                    busy = false;
                    if (closed || !active || epoch != generation || saved != options) return;
                    if (failure != null) {
                        setStatus("共享名称未确认保存，请刷新列表核对。");
                        new AlertDialog.Builder(getContext()).setTitle("共享名称保存失败").setMessage(failure)
                            .setPositiveButton("知道了", null).show();
                    } else refresh();
                });
            });
        }));
        dialog.show();
    }

    void active(boolean enabled) {
        if (active == enabled && !closed) return;
        active = enabled; epoch++;
        ui.removeCallbacks(ticker);
        if (enabled) {
            AndroidFleetUpdate.resumePermission(getContext(), saved);
            ui.post(ticker);
        }
        else {
            refreshSchedule.reset();
            if (deviceMenu != null) deviceMenu.dismiss();
            if (nameDialog != null) nameDialog.dismiss();
            if (fleetDialog != null) fleetDialog.dismiss();
            closePendingOperation();
            if (setupBusy) { setSetupBusy(false); setStatus("配置已暂停，原配置未更改；可重新保存连接。"); }
        }
    }

    void close() {
        closed = true; active(false); worker.shutdownNow();
    }
}
