package com.remotedesk.agent;

import android.app.Activity;
import android.content.Context;
import android.content.res.Configuration;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Color;
import android.graphics.Typeface;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Process;
import android.os.SystemClock;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.Surface;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.io.IOException;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.security.GeneralSecurityException;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;

public final class RemoteDeskViewerActivity extends Activity {
    static final String EXTRA_HOST = "com.remotedesk.agent.extra.HOST";
    static final String EXTRA_PORT = "com.remotedesk.agent.extra.PORT";
    static final String EXTRA_AUTO_PORT = "com.remotedesk.agent.extra.AUTO_PORT";
    static final String EXTRA_RELAY_DEVICE_ID = "com.remotedesk.agent.extra.RELAY_DEVICE_ID";
    static final String EXTRA_HISTORY_ID = "com.remotedesk.agent.extra.HISTORY_ID";
    static final String EXTRA_HISTORY_REDIRECT = "com.remotedesk.agent.extra.HISTORY_REDIRECT";
    private AndroidRelay.Options relayOptions;
    private String localDeviceId;
    private java.util.function.BiConsumer<String, String> recordHistory;
    private boolean historyRecorded;

    private static final int CONNECT_TIMEOUT_MILLIS = 8000;
    private static final int AUTHENTICATION_TIMEOUT_MILLIS = 10_000;

    private final ExecutorService connectionExecutor = Executors.newSingleThreadExecutor();
    private final ExecutorService ownerTeardownExecutor =
        Executors.newSingleThreadExecutor();
    // BitmapFactory cannot be interrupted reliably. A single worker plus one
    // queued drain bounds stale work across reconnect generations without ever
    // joining a decoder from the UI thread.
    private final ExecutorService jpegDecodeExecutor = new ThreadPoolExecutor(
        1,
        1,
        0L,
        TimeUnit.MILLISECONDS,
        new ArrayBlockingQueue<>(1));
    private final AtomicBoolean running = new AtomicBoolean();
    private final AtomicLong nextConnectionGeneration = new AtomicLong();
    private final AndroidRealtimeLogSink realtimeLogSink =
        new AndroidRealtimeLogSink(AndroidSessionLog::info);
    private final LatestValueMailbox<DecodedViewerFrame> frameMailbox =
        new LatestValueMailbox<>(DecodedViewerFrame::recycle);
    private final AndroidNetworkGeneration networkGeneration =
        new AndroidNetworkGeneration();
    private final Object reconnectSignal = new Object();
    private final android.os.Handler privacyHandler = new android.os.Handler(android.os.Looper.getMainLooper());
    private final Runnable privacyPoll = new Runnable() {
        @Override public void run() {
            if (!clipboardForeground || isFinishing() || isDestroyed()) return;
            updatePrivacyControls();
            ViewerConnectionOwner owner = connectionOwner;
            if (privacySupported(owner)) showPrivacyScreen(owner, 0);
            privacyHandler.postDelayed(this, 3000);
        }
    };

    private final AndroidBackHandler backHandler = new AndroidBackHandler(this, this::handleViewerBack);
    private boolean sessionEnded;

    private TextView statusView;
    private TextView healthView;
    private ImageView imageView;
    private SurfaceView surfaceView;
    private volatile AndroidExperimentalUpscaler experimentalUpscaler;
    private volatile boolean experimentalUpscaling;
    private RemoteTouchFrameLayout viewerFrame;
    private FrameLayout rootLayout, videoLayer;
    private LinearLayout toolbar;
    private View connectionIndicator;
    private Button exitFullscreenButton;
    private AndroidViewerChrome chrome;
    private CursorOverlay cursorOverlay;
    private final AndroidViewerViewport viewport = new AndroidViewerViewport();
    private AndroidViewerGestures gestures;
    private ViewerConnectionOwner gestureOwner;
    private RemoteDeskTransport.CaptureTarget[] captureTargets = new RemoteDeskTransport.CaptureTarget[0];
    private String selectedTargetId = "";
    private final Runnable longPressGesture = () -> {
        if (gestures != null && inputReady(gestureOwner) && gestures.longPress()) {
            viewerFrame.performHapticFeedback(android.view.HapticFeedbackConstants.LONG_PRESS);
            refreshInteraction();
        }
    };
    private volatile ViewerConnectionOwner connectionOwner;
    private static final int PICK_TRANSFER_FILE = 701;
    private static final int PICK_ACCOUNT_PACKAGE = 702;
    private ViewerConnectionOwner filePickerOwner;
    private volatile boolean localInputPaused;
    private volatile Socket pendingConnectionSocket;
    private volatile AndroidH264SurfaceDecoder h264Decoder;
    private int frameWidth;
    private int frameHeight;
    private int surfaceBufferWidth;
    private int surfaceBufferHeight;
    private volatile boolean h264SurfaceActive;
    private WifiManager.WifiLock viewerWifiLock;
    private DecodedViewerFrame displayedFrame;
    private int viewerTopInset;
    private boolean viewerFullscreen;
    private volatile boolean preferJpegClarity;
    private ConnectivityManager connectivityManager;
    private ConnectivityManager.NetworkCallback networkCallback;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        AndroidFleetUpdate.viewers.incrementAndGet();
        localInputPaused = savedInstanceState != null && savedInstanceState.getBoolean("localInputPaused", false);
        AndroidDisplay.configureEdgeToEdge(this, false);
        AndroidSessionLog.configure(this);
        try { localDeviceId = AndroidRelaySettings.localDeviceId(this); }
        catch (IOException failure) {
            buildViewerUi("", RemoteDeskProtocol.HOST_PORT);
            updateTerminalStatus("无法读取本机设备标识，请返回首页重试。", false);
            return;
        }

        String requestedHost = trimExtra(EXTRA_HOST);
        int requestedPort = getIntent().getIntExtra(EXTRA_PORT, RemoteDeskProtocol.HOST_PORT);
        String requestedPassword = AndroidPasswordStore.loadViewer(this).trim();
        String historyId = trimExtra(EXTRA_HISTORY_ID);
        if (!historyId.isEmpty()) {
            try {
                AndroidConnectionHistory.Node node = AndroidConnectionHistoryStore.load(this).find(historyId);
                if (node == null) throw new IOException("History removed");
                if (AndroidSelfConnectionGuard.knownSelf(node,
                        getIntent().getBooleanExtra(EXTRA_HISTORY_REDIRECT, false), localDeviceId))
                    throw new AndroidSelfConnectionGuard.Rejected();
                requestedHost = node.host; requestedPort = node.port; requestedPassword = node.password;
                if (!node.relay() && getIntent().getBooleanExtra(EXTRA_HISTORY_REDIRECT, false)) {
                    requestedHost = AndroidConnectionHistory.normalizeHost(trimExtra(EXTRA_HOST));
                    requestedPort = getIntent().getIntExtra(EXTRA_PORT, 0);
                    if (requestedPort < 1 || requestedPort > 65535) throw new IOException("Invalid discovered endpoint");
                }
                if (node.relay()) {
                    relayOptions = AndroidRelayUiPolicy.historyTarget(node, AndroidRelaySettings.load(this));
                    if (!AndroidConnectionHistory.normalizeHost(relayOptions.serverAddress).equals(node.host) || relayOptions.port != node.port ||
                            !relayOptions.deviceId.equals(node.relayDeviceId)) throw new IOException("Invalid relay history");
                    if (relayOptions.deviceId.equals(AndroidRelaySettings.localDeviceId(this)))
                        throw new IOException("Cannot connect to local device");
                }
            } catch (AndroidSelfConnectionGuard.Rejected ex) {
                buildViewerUi("", RemoteDeskProtocol.HOST_PORT);
                updateTerminalStatus(ex.getMessage(), false);
                return;
            } catch (AndroidRelayUiPolicy.LoginRequired ex) {
                buildViewerUi("", RemoteDeskProtocol.HOST_PORT);
                updateTerminalStatus(ex.getMessage(), false);
                return;
            } catch (Exception ex) {
                buildViewerUi("", RemoteDeskProtocol.HOST_PORT);
                updateTerminalStatus("这条历史连接已删除或无法读取，请返回首页重新连接。", false);
                return;
            }
        }
        final String host = requestedHost, password = requestedPassword;
        final int port = requestedPort;

        buildViewerUi(host, port);

        String relayTarget = trimExtra(EXTRA_RELAY_DEVICE_ID);
        if (historyId.isEmpty() && !relayTarget.isEmpty()) {
            try {
                AndroidRelay.Options saved = AndroidRelaySettings.load(this);
                if (saved == null) throw new IllegalStateException();
                relayOptions = saved.target(relayTarget);
                if (saved.deviceId.equals(relayOptions.deviceId)) {
                    updateTerminalStatus("不能通过中转连接本机。", false);
                    return;
                }
            } catch (Exception ex) {
                updateTerminalStatus("中转配置无效，请返回首页重新保存。", false);
                return;
            }
        }

        if (host.isEmpty() || password.isEmpty() || port <= 0 || port > 65535) {
            updateTerminalStatus("远端地址或口令无效", false);
            return;
        }

        running.set(true);
        final Boolean autoPort = historyId.isEmpty() && relayOptions == null && getIntent().hasExtra(EXTRA_AUTO_PORT)
            ? getIntent().getBooleanExtra(EXTRA_AUTO_PORT, true) : null;
        recordHistory = (name, deviceId) -> {
            try {
                String displayName = name == null ? "" : name.replace('\n', ' ').replace('\r', ' ');
                if (displayName.length() > 128) displayName = displayName.substring(0, 128);
                AndroidConnectionHistoryStore.remember(getApplicationContext(), historyId, host, port,
                    password, relayOptions, displayName, deviceId, autoPort);
            } catch (Exception ex) {
                // Saving a shortcut is optional; never tear down a healthy session.
                runOnUiThread(() -> android.widget.Toast.makeText(this,
                    "已连接，但历史记录保存失败，请稍后重试。", android.widget.Toast.LENGTH_LONG).show());
            }
        };
        registerDefaultNetworkCallback();
        connectionExecutor.execute(() -> runViewer(host, port, password));
    }

    @Override
    protected void onStart() {
        super.onStart();
        if (!sessionEnded) acquireViewerWifiLock();
    }

    private void buildViewerUi(String host, int port) {
        gestures = new AndroidViewerGestures(viewport, (kind, button, x, y, data) -> {
            ViewerConnectionOwner owner = gestureOwner;
            if (owner == null || !AndroidViewerGestures.maySend(kind,
                isCurrentConnectionOwner(owner) && canSendRemoteInput(owner), owner.displayGeometryReady)) return;
            if (!owner.moveThrottle.accept(kind, owner.inputCapabilityGeneration.get(), SystemClock.elapsedRealtime())) return;
            sendInput(owner, kind, button, x, y, data);
        }, getResources().getDisplayMetrics().density);
        boolean trackpad = getPreferences(MODE_PRIVATE).getBoolean("viewer.trackpad", true);
        gestures.mode(trackpad);
        chrome = new AndroidViewerChrome(this, new AndroidViewerChrome.Actions() {
            public void keyboard(boolean open) { setKeyboardOpen(open); }
            public void mode() {
                releaseViewerGesture();
                gestures.mode(!gestures.trackpad);
                getPreferences(MODE_PRIVATE).edit().putBoolean("viewer.trackpad", gestures.trackpad).apply();
                refreshInteraction();
                toast(gestures.trackpad ? "触控板：滑动推动鼠标，轻触点击" : "直接触摸：点哪里，鼠标就到哪里并点击");
            }
            public void mouse(int button) {
                if (inputReady(connectionOwner)) { gestureOwner = connectionOwner; gestures.click(button); refreshInteraction(); }
            }
            public void drag() {
                if (inputReady(connectionOwner)) { gestureOwner = connectionOwner; gestures.toggleDrag(); refreshInteraction(); }
            }
            public void more() { showViewerMenu(); }
            public void screens() { showScreenSelector(); }
            public void privacy() { togglePrivacyScreen(); }
            public void zoom() { showZoomOptions(); }
            public void diagnostics() { showDiagnostics(); }
            public void shortcut(int... keys) { sendKeyboard(null, keys); }
            public void phoneNavigation(int key) { sendPhoneNavigation(key); }
            public boolean text(String text) { return sendKeyboard(text); }
        });
        statusView = chrome.status; healthView = chrome.health;
        chrome.watchOnly.setOnClickListener(v -> setLocalInputPaused(!localInputPaused));
        chrome.privacy.setOnLongClickListener(v -> { showPrivacyOptions(); return true; });
        connectionIndicator = chrome.indicator; toolbar = chrome.header;
        statusView.setText(getString(R.string.connecting_to, host, port));
        healthView.setText("加密连接 · 等待远端画面");
        AndroidUiTheme.styleViewerStatusIndicator(this, connectionIndicator, statusView.getText().toString());

        viewerFrame = new RemoteTouchFrameLayout();
        viewerFrame.setBackgroundColor(AndroidUiTheme.VIEWER_BACKGROUND);
        viewerFrame.setKeepScreenOn(true);
        viewerFrame.setOnTouchListener(this::handleRemoteTouch);
        viewerFrame.setContentDescription("远程桌面，支持触控板、双指滚动与缩放");
        viewerFrame.setClipChildren(true);
        videoLayer = new FrameLayout(this);
        imageView = new ImageView(this);
        imageView.setScaleType(ImageView.ScaleType.FIT_XY);
        surfaceView = new SurfaceView(this);
        surfaceView.setVisibility(AndroidTouchInputPolicy.hiddenVideoSurfaceVisibility());
        surfaceView.setAlpha(AndroidTouchInputPolicy.hiddenVideoSurfaceAlpha());
        surfaceView.getHolder().addCallback(new SurfaceHolder.Callback() {
            public void surfaceCreated(SurfaceHolder holder) { attachDecoderSurface(holder.getSurface()); }
            public void surfaceChanged(SurfaceHolder holder, int format, int width, int height) { attachDecoderSurface(holder.getSurface()); }
            public void surfaceDestroyed(SurfaceHolder holder) { attachDecoderSurface(null); }
        });
        videoLayer.addView(imageView, new FrameLayout.LayoutParams(-1, -1));
        videoLayer.addView(surfaceView, new FrameLayout.LayoutParams(-1, -1));
        viewerFrame.addView(videoLayer, new FrameLayout.LayoutParams(1, 1, Gravity.CENTER));
        cursorOverlay = new CursorOverlay();
        cursorOverlay.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        viewerFrame.addView(cursorOverlay, new FrameLayout.LayoutParams(-1, -1));
        rootLayout = new FrameLayout(this);
        rootLayout.setBackgroundColor(AndroidUiTheme.VIEWER_BACKGROUND);
        rootLayout.addView(viewerFrame, new FrameLayout.LayoutParams(-1, -1));
        rootLayout.addView(toolbar, new FrameLayout.LayoutParams(-1, -2, Gravity.TOP));
        rootLayout.addView(chrome.dock, new FrameLayout.LayoutParams(-1, -2, Gravity.BOTTOM));
        exitFullscreenButton = new Button(this);
        exitFullscreenButton.setContentDescription("显示远控工具栏，退出全屏");
        AndroidUiTheme.styleViewerToolbarButton(this, exitFullscreenButton);
        exitFullscreenButton.setMinimumHeight(dp(48));
        exitFullscreenButton.setVisibility(View.GONE);
        exitFullscreenButton.setOnClickListener(v -> setViewerFullscreen(false));
        FrameLayout.LayoutParams floating = new FrameLayout.LayoutParams(-2, dp(48), Gravity.TOP | Gravity.END);
        floating.setMargins(dp(8), dp(8), dp(8), 0);
        rootLayout.addView(exitFullscreenButton, floating);
        rootLayout.setOnApplyWindowInsetsListener(this::applyViewerWindowInsets);
        // Changing child visibility during layout can leave a cached portrait
        // measurement on OEM builds. Adapt chrome only in the posted inset /
        // configuration updates; layout callbacks just update content margins.
        View.OnLayoutChangeListener layoutChanged = (v, l, t, r, b, ol, ot, or, ob) -> updateViewerContentLayout();
        toolbar.addOnLayoutChangeListener(layoutChanged); chrome.dock.addOnLayoutChangeListener(layoutChanged);
        rootLayout.addOnLayoutChangeListener(layoutChanged);
        rootLayout.addOnLayoutChangeListener((v, l, t, r, b, ol, ot, or, ob) -> {
            if (b - t != ob - ot) rootLayout.post(this::updateViewerToolbarLayout);
        });
        viewerFrame.addOnLayoutChangeListener((v, l, t, r, b, ol, ot, or, ob) -> updateH264SurfaceLayout());
        setContentView(rootLayout);
        updateInputControls(null); chrome.screenSelection(false);
        refreshInteraction(); backHandler.setEnabled(true);
        rootLayout.requestApplyInsets();
    }

    private boolean inputReady(ViewerConnectionOwner owner) {
        return owner != null && isCurrentConnectionOwner(owner) && owner.displayGeometryReady && canSendRemoteInput(owner);
    }

    private void updateInputControls(ViewerConnectionOwner owner) {
        boolean known = owner != null && isCurrentConnectionOwner(owner) && owner.deviceInfoReceived.get();
        boolean allowed = known && AndroidViewerInputCapabilityPolicy.canSendInput(true, owner.remoteCapabilities.get());
        boolean readOnly = known && !allowed;
        chrome.inputMode(localInputPaused, readOnly);
        String fullscreenLabel = localInputPaused || readOnly ? "仅观看 · 工具栏" : "工具栏";
        if (!fullscreenLabel.contentEquals(exitFullscreenButton.getText())) exitFullscreenButton.setText(fullscreenLabel);
        chrome.controls(allowed && !localInputPaused);
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        state.putBoolean("localInputPaused", localInputPaused);
        super.onSaveInstanceState(state);
    }

    private void setLocalInputPaused(boolean paused) {
        if (localInputPaused == paused) return;
        ViewerConnectionOwner owner = connectionOwner;
        if (owner != null) synchronized (owner.inputRoutingLock) {
            localInputPaused = paused;
            // This UI action already resets the gesture below. An unchanged
            // DeviceInfo refresh after resuming must not cancel a new drag.
            owner.uiInputCapabilityGeneration = owner.inputCapabilityGeneration.incrementAndGet();
            owner.mouseRouteGeneration.incrementAndGet();
            if (paused) owner.inputQueue.releaseAll(Math.round(gestures.cursorX), Math.round(gestures.cursorY));
            else owner.inputQueue.discardAll();
            owner.pointerGate.reset();
            owner.udpMouseRouteObserved = false;
            discardPendingUdpMouseMove(owner);
        }
        else localInputPaused = paused;
        releaseViewerGesture();
        updateInputControls(owner);
        toast(paused ? "仅观看：已暂停输入；已确认的文件继续发送，不会自动粘贴" : "已关闭仅观看；是否可控制仍取决于远端权限");
    }

    private void refreshInteraction() {
        if (videoLayer == null || gestures == null) return;
        videoLayer.setScaleX(viewport.zoom); videoLayer.setScaleY(viewport.zoom);
        videoLayer.setTranslationX(viewport.panX); videoLayer.setTranslationY(viewport.panY);
        AndroidExperimentalUpscaler upscaler = experimentalUpscaler;
        if (upscaler != null) upscaler.geometry(viewport.left(), viewport.top(),
            viewport.frameWidth * viewport.scale(), viewport.frameHeight * viewport.scale());
        cursorOverlay.invalidate();
        chrome.mode(gestures.trackpad, gestures.lockedDrag);
    }

    private void releaseViewerGesture() {
        if (viewerFrame != null) viewerFrame.removeCallbacks(longPressGesture);
        if (gestureOwner != null) gestureOwner.moveThrottle.cancel();
        if (gestures != null) gestures.cancel();
        refreshInteraction();
    }

    private void setKeyboardOpen(boolean open) {
        if (chrome == null) return;
        if (open && !inputReady(connectionOwner)) { toast("等待可控制的远端画面"); return; }
        releaseViewerGesture();
        viewport.keyboard(open);
        chrome.keyboard(open);
        refreshInteraction();
        android.view.inputmethod.InputMethodManager ime =
            (android.view.inputmethod.InputMethodManager) getSystemService(INPUT_METHOD_SERVICE);
        if (open) {
            chrome.composer.requestFocus();
            chrome.composer.post(() -> { if (chrome.keyboardOpen && ime != null) ime.showSoftInput(chrome.composer, android.view.inputmethod.InputMethodManager.SHOW_IMPLICIT); });
        } else {
            if (ime != null) ime.hideSoftInputFromWindow(chrome.composer.getWindowToken(), 0);
            chrome.composer.clearFocus();
        }
        rootLayout.requestApplyInsets();
        rootLayout.post(this::updateViewerToolbarLayout);
    }

    private final AtomicLong localClipboardRevision = new AtomicLong();
    private volatile boolean clipboardForeground;
    private android.content.ClipboardManager localClipboard;
    private final android.content.ClipboardManager.OnPrimaryClipChangedListener clipboardChanged =
        () -> localClipboardRevision.incrementAndGet();

    private boolean sendKeyboard(String text, int... keys) {
        ViewerConnectionOwner owner = connectionOwner;
        long generation = owner == null ? 0 : owner.inputCapabilityGeneration.get();
        if (text == null && keys.length == 2 && keys[0] == 0x11) {
            if (keys[1] == 0x56) return requestClipboard(owner, false, true, false, null);
            if (keys[1] == 0x43 || keys[1] == 0x58) {
                if (!sendKeyboardForOwner(owner, generation, null, keys)) return false;
                requestClipboard(owner, true, false, true, null);
                return true;
            }
        }
        return sendKeyboardForOwner(owner, generation, text, keys);
    }

    private void sendPhoneNavigation(int key) {
        ViewerConnectionOwner owner = connectionOwner;
        if (owner == null || !AndroidViewerNavigation.allowed(owner.remotePlatform, key)) {
            toast("仅安卓远端支持手机导航"); return;
        }
        releaseViewerGesture();
        boolean queued;
        synchronized (owner.inputRoutingLock) {
            queued = isCurrentConnectionOwner(owner) && canSendRemoteInput(owner) &&
                AndroidViewerNavigation.allowed(owner.remotePlatform, key) &&
                owner.inputQueue.offerKeyboardBatch(AndroidViewerKeyboard.shortcut(
                    owner.mouseRouteGeneration.get(), owner.inputCapabilityGeneration.get(), key));
        }
        if (!queued) toast("手机导航未发送：连接已变化、仅观看或输入队列繁忙");
    }

    private boolean sendKeyboardForOwner(ViewerConnectionOwner owner, long expectedGeneration, String text, int... keys) {
        if (!inputReady(owner)) { toast("当前仅观看或连接尚未就绪"); return false; }
        boolean queued;
        synchronized (owner.inputRoutingLock) {
            long route = owner.mouseRouteGeneration.get(), generation = owner.inputCapabilityGeneration.get();
            if (generation != expectedGeneration || !inputReady(owner)) return false;
            List<AndroidViewerInputQueue.Command> batch = text == null
                ? AndroidViewerKeyboard.shortcut(route, generation, keys)
                : AndroidViewerKeyboard.text(text, route, generation, owner.remotePlatform);
            queued = canSendRemoteInput(owner) && owner.inputQueue.offerKeyboardBatch(batch);
        }
        if (!queued) toast("输入队列忙或没有可发送的文字，内容已保留，请稍后重试");
        return queued;
    }

    private void showViewerMenu() {
        releaseViewerGesture();
        ViewerConnectionOwner owner = connectionOwner;
        // Keep labels and actions paired as the transfer entry changes state.
        List<String> choices = new java.util.ArrayList<>();
        List<Runnable> actions = new java.util.ArrayList<>();
        java.util.function.BiConsumer<String, Runnable> add = (label, action) -> {
            choices.add(label);
            actions.add(action);
        };
        add.accept("全屏显示", () -> setViewerFullscreen(true));
        add.accept("屏幕方向", this::showOrientationOptions);
        if (owner != null && owner.fileProgress != null)
            add.accept("查看传输进度", () -> showLastTransfer(owner));
        else
            add.accept("发送文件…", () -> pickTransferFile(false));
        if (owner != null && owner.fileResult != null)
            add.accept("上次传输结果", () -> showLastTransfer(owner));
        add.accept("文字剪贴板", this::showClipboardMenu);
        add.accept("手势帮助", this::showGestureHelp);
        add.accept("连接诊断", this::showDiagnostics);
        add.accept(getString(R.string.account_package_title), this::showDeveloperLogin);
        add.accept("断开连接…", this::confirmDisconnect);
        new android.app.AlertDialog.Builder(this).setTitle("远控工具")
            .setItems(choices.toArray(new String[0]), (dialog, which) -> {
                if (sessionEnded || isFinishing() || isDestroyed()) return;
                actions.get(which).run();
            }).show();
    }

    private void showLastTransfer(ViewerConnectionOwner owner) {
        if (!isCurrentConnectionOwner(owner)) { toast("连接已切换，原传输记录已关闭"); return; }
        // The transfer can finish while the menu is open.
        if (owner.fileProgress != null) {
            owner.fileProgress.setMessage(owner.fileBatch.progressText());
            showFileDialog(owner, owner.fileProgress);
        } else if (owner.fileResult != null) {
            showFileMessage(owner, owner.fileBatch.resultTitle(), owner.fileResult);
        }
    }

    private void showGestureHelp() {
        new android.app.AlertDialog.Builder(this).setTitle("手机远控手势")
                    .setMessage("触控板：单指滑动推动鼠标，不会跳到手指位置；轻触左键，连续轻触双击，长按后滑动拖拽。\n\n直接触摸：点哪里，鼠标就到哪里并点击；单指滑动拖拽。底部模式按钮可切换并记住选择。\n\n两种模式均支持双指平行上下滑动，让远端网页或列表滚动。触控板模式先把鼠标移到要滚动的区域。\n\n双指轻触：右键；双指开合：只缩放本地画面，缩放中可平移。\n\n鼠标面板可锁定拖动，再点一次释放。失焦、切换模式和退出时会释放拖动。\n\n键盘：先点选远端输入框，使用手机输入法编辑后点发送；快捷键直接作用于远端。")
            .setPositiveButton("知道了", null).show();
    }

    private boolean privacySupported(ViewerConnectionOwner owner) {
        return owner != null && isCurrentConnectionOwner(owner) &&
            (owner.remoteCapabilities.get() & RemoteDeskProtocol.CAPABILITY_PRIVACY_SCREEN) != 0;
    }

    private void updatePrivacyControls() {
        ViewerConnectionOwner owner = connectionOwner;
        if (chrome != null) chrome.privacy(privacySupported(owner), owner == null ? null : owner.privacyControls);
    }

    private void togglePrivacyScreen() {
        ViewerConnectionOwner owner = connectionOwner;
        if (!privacySupported(owner)) { toast("请连接支持隐私屏的 Windows 被控端"); return; }
        AndroidPrivacyScreen.Controls controls = owner.privacyControls;
        if (controls.command == 1) showPrivacyScreen(owner, 2);
        else if (controls.command == 2) return;
        else if (controls.status != null && (controls.status.enabled || controls.status.allowed))
            showPrivacyScreen(owner, controls.status.enabled ? 2 : 1);
        else showPrivacyOptions();
    }

    private void showPrivacyOptions() {
        ViewerConnectionOwner owner = connectionOwner;
        if (!privacySupported(owner)) { toast("请连接支持隐私屏的 Windows 被控端"); return; }
        AndroidPrivacyScreen.Status status = owner.privacyControls.status;
        new android.app.AlertDialog.Builder(this).setTitle("隐私屏")
            .setMessage((status == null ? "状态尚未确认。" : status.note) +
                "\n仅遮挡本地屏幕，不锁定键鼠；不覆盖锁屏或 UAC。\n本地 Ctrl+Alt+Shift+P 或断开连接可恢复。")
            .setPositiveButton("恢复本地显示", (d, w) -> showPrivacyScreen(owner, 2))
            .setNegativeButton("刷新状态", (d, w) -> showPrivacyScreen(owner, 0))
            .setNeutralButton("开启隐私屏", (d, w) -> showPrivacyScreen(owner, 1)).show();
    }

    private void showPrivacyScreen(ViewerConnectionOwner owner, int action) {
        if (owner == null || !isCurrentConnectionOwner(owner)) { toast("请先连接设备"); return; }
        long revision = owner.privacyControls.begin(action);
        if (revision < 0) return;
        if (action != 0) releaseViewerGesture();
        updatePrivacyControls();
        try {
            owner.privacyExecutor.execute(() -> {
                try {
                    AndroidPrivacyScreen.Status result = owner.privacyScreen.request(owner.remoteCapabilities.get(), action,
                        payload -> {
                            synchronized (owner.privacyWriteLock) {
                                if (action == 1 && revision != owner.privacyControls.revision) throw new IOException("开启请求已取消");
                                if (!sendControlMessageIfCurrent(owner, payload)) throw new IOException("连接已结束");
                            }
                        },
                        () -> isCurrentConnectionOwner(owner), 12_000);
                    runOnUiThread(() -> {
                        if (!isCurrentConnectionOwner(owner) || isFinishing() || isDestroyed()) return;
                        if (!owner.privacyControls.complete(action, revision, result)) return;
                        updatePrivacyControls();
                        if (action != 0) toast(result.note);
                    });
                } catch (Exception ex) {
                    runOnUiThread(() -> {
                        if (!isCurrentConnectionOwner(owner) || isFinishing() || isDestroyed()) return;
                        if (!owner.privacyControls.complete(action, revision, null)) return;
                        updatePrivacyControls();
                        if (action != 0) toast(MainActivity.formatExceptionMessage(ex));
                    });
                }
            });
        } catch (RuntimeException ex) {
            owner.privacyControls.complete(action, revision, null);
            updatePrivacyControls();
            if (action != 0) toast("连接已结束，隐私屏状态未确认");
        }
    }

    private void pickTransferFile(boolean accountPackage) {
        ViewerConnectionOwner owner = connectionOwner;
        if (owner == null || !isCurrentConnectionOwner(owner) ||
            (owner.remoteCapabilities.get() & RemoteDeskProtocol.CAPABILITY_FILE_RECEIVE) == 0) {
            toast("当前未连接，或远端不支持接收文件"); return;
        }
        if (filePickerOwner != null || !owner.fileBusy.compareAndSet(false, true)) { toast("已有文件正在选择或传输"); return; }
        filePickerOwner = owner;
        ViewerFilePickerService.acquire(this, ready -> {
            if (filePickerOwner != owner) return;
            if (!ready || !isCurrentConnectionOwner(owner) || !clipboardForeground || isFinishing() || isDestroyed()) {
                releaseFilePicker();
                owner.fileBusy.set(false);
                if (!ready) showFileError(owner, "文件选择服务未能启动，请关闭提示后重试。");
                return;
            }
            openTransferPicker(owner, accountPackage);
        });
    }

    private void releaseFilePicker() {
        if (filePickerOwner == null) return;
        filePickerOwner = null;
        ViewerFilePickerService.release();
    }

    private void openTransferPicker(ViewerConnectionOwner owner, boolean accountPackage) {
        try {
            android.content.Intent intent = new android.content.Intent(android.content.Intent.ACTION_OPEN_DOCUMENT);
            intent.addCategory(android.content.Intent.CATEGORY_OPENABLE);
            intent.setType("*/*");
            intent.putExtra(android.content.Intent.EXTRA_ALLOW_MULTIPLE, !accountPackage);
            intent.addFlags(android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION);
            if (accountPackage) intent = android.content.Intent.createChooser(intent, "选择 API 切换器导出的加密 .asxaccount 登录包");
            startActivityForResult(intent, accountPackage ? PICK_ACCOUNT_PACKAGE : PICK_TRANSFER_FILE);
            updateStatus(owner, "正在选择要发送的文件");
        } catch (RuntimeException ex) {
            releaseFilePicker();
            owner.fileBusy.set(false);
            showFileError(owner, "无法打开系统文件选择器：" + MainActivity.formatExceptionMessage(ex));
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, android.content.Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        boolean accountPackage = requestCode == PICK_ACCOUNT_PACKAGE;
        if (!accountPackage && requestCode != PICK_TRANSFER_FILE) return;
        ViewerConnectionOwner owner = filePickerOwner;
        releaseFilePicker();
        if (owner == null) return;
        if (resultCode != RESULT_OK || data == null || !isCurrentConnectionOwner(owner)) {
            owner.fileBusy.set(false);
            if (isCurrentConnectionOwner(owner)) updateStatus(owner, "已取消选择文件");
            return;
        }
        try {
            List<android.net.Uri> selected = new java.util.ArrayList<>();
            android.content.ClipData clip = data.getClipData();
            if (clip != null) for (int i = 0; i < clip.getItemCount(); i++) selected.add(clip.getItemAt(i).getUri());
            List<android.net.Uri> sources = AndroidFileUploadQueue.selection(selected, data.getData());
            if (accountPackage && sources.size() != 1) throw new IOException("请选择一个账号登录包。");
            owner.fileExecutor.execute(() -> {
                try {
                    List<AndroidFileUploadQueue.Entry<android.net.Uri>> entries = new java.util.ArrayList<>();
                    byte[] snapshot = null;
                    for (android.net.Uri uri : sources) {
                        if (!isCurrentConnectionOwner(owner)) throw new IOException("连接已结束");
                        String name = null;
                        long size = -1;
                        try (android.database.Cursor cursor = getContentResolver().query(uri,
                            new String[] { android.provider.OpenableColumns.DISPLAY_NAME, android.provider.OpenableColumns.SIZE }, null, null, null)) {
                            if (cursor != null && cursor.moveToFirst()) {
                                int nameColumn = cursor.getColumnIndex(android.provider.OpenableColumns.DISPLAY_NAME);
                                int sizeColumn = cursor.getColumnIndex(android.provider.OpenableColumns.SIZE);
                                if (nameColumn >= 0 && !cursor.isNull(nameColumn)) name = cursor.getString(nameColumn);
                                if (sizeColumn >= 0 && !cursor.isNull(sizeColumn)) size = cursor.getLong(sizeColumn);
                            }
                        }
                        String fileName = AndroidFileUploadQueue.fileName(name);
                        if (accountPackage) {
                            try (java.io.InputStream input = getContentResolver().openInputStream(uri)) {
                                snapshot = AccountLoginPackage.read(fileName, input);
                            }
                            size = snapshot.length;
                        } else if (size < 0) {
                            try (android.content.res.AssetFileDescriptor descriptor = getContentResolver().openAssetFileDescriptor(uri, "r")) {
                                if (descriptor != null) size = descriptor.getLength();
                            }
                        }
                        AndroidFileUploadQueue.validateSize(fileName, size);
                        entries.add(new AndroidFileUploadQueue.Entry<>(uri, fileName, size));
                    }
                    AndroidFileReceiveLocation.Location location = owner.fileLocation.request(owner.remoteCapabilities.get(), payload -> {
                        if (!sendControlMessageIfCurrent(owner, payload)) throw new IOException("连接已结束");
                    }, () -> isCurrentConnectionOwner(owner));
                    AndroidFileUploadQueue<android.net.Uri> batch = new AndroidFileUploadQueue<>(entries);
                    final byte[] approvedBytes = snapshot;
                    runOnUiThread(() -> confirmFileUpload(owner, batch, location, approvedBytes));
                } catch (Exception ex) {
                    owner.fileBusy.set(false);
                    showFileError(owner, MainActivity.formatExceptionMessage(ex));
                }
            });
        } catch (Exception failure) {
            owner.fileBusy.set(false);
            showFileError(owner, MainActivity.formatExceptionMessage(failure));
        }
    }

    private void confirmFileUpload(ViewerConnectionOwner owner, AndroidFileUploadQueue<android.net.Uri> batch, AndroidFileReceiveLocation.Location location, byte[] accountPackage) {
        if (!isCurrentConnectionOwner(owner) || isFinishing() || isDestroyed()) { owner.fileBusy.set(false); return; }
        long total = 0;
        StringBuilder files = new StringBuilder();
        for (AndroidFileUploadQueue.Entry<android.net.Uri> entry : batch.entries) {
            total += entry.bytes;
            files.append("\n").append(entry.name).append(" · ").append(android.text.format.Formatter.formatFileSize(this, entry.bytes));
        }
        String destination;
        String note = "";
        if (location.directory.isEmpty()) {
            destination = location.note.isEmpty() ? "远端未提供接收目录。" : location.note;
        } else {
            destination = batch.entries.size() == 1 ? "预计保存到\n" + location.file(batch.entries.get(0).name) : "接收目录\n" + location.directory;
            note = "\n\n" + (location.note.isEmpty() ? "重名文件将自动改名。" : location.note);
        }
        if ((owner.remoteCapabilities.get() & RemoteDeskProtocol.CAPABILITY_FILE_TRANSFER_RECEIPT) == 0)
            note += "\n\n对方无法返回保存回执，请在发送后核对。";
        android.content.DialogInterface.OnCancelListener cancel = ignored -> {
            owner.fileBusy.set(false);
            updateStatus(owner, "已取消发送文件");
        };
        android.app.AlertDialog confirm = new android.app.AlertDialog.Builder(this).setTitle(accountPackage == null ? "确认发送 " + batch.entries.size() + " 个文件" : "确认发送账号登录包")
            .setMessage(owner.remoteMachineName + " · " + (relayOptions == null ? "IP 直连" : "公网中继") + "\n" +
                destination + "\n\n共 " + android.text.format.Formatter.formatFileSize(this, total) + files + note +
                (accountPackage == null ? "" : "\n\n" + AccountLoginPackage.IMPORT_HINT))
            .setNegativeButton("取消", (dialog, which) -> cancel.onCancel(dialog))
            .setOnCancelListener(cancel)
            .setPositiveButton("发送", (dialog, which) -> startFileUpload(owner, batch, accountPackage)).create();
        updateStatus(owner, "等待确认发送文件");
        showFileDialog(owner, confirm);
    }

    private void startFileUpload(ViewerConnectionOwner owner, AndroidFileUploadQueue<android.net.Uri> batch, byte[] accountPackage) {
        if (!isCurrentConnectionOwner(owner)) { owner.fileBusy.set(false); toast("连接已切换，请重新选择文件"); return; }
        owner.fileBatch = batch;
        owner.fileResult = null;
        updateStatus(owner, "正在发送文件");
        android.app.AlertDialog progress = new android.app.AlertDialog.Builder(this).setTitle("正在发送文件")
            .setMessage(batch.progressText())
            .setPositiveButton("收起", (d, which) -> onFileProgressHidden(owner))
            .setOnCancelListener(d -> onFileProgressHidden(owner))
            .setNegativeButton("取消剩余", null).create();
        progress.setCanceledOnTouchOutside(false);
        owner.fileProgress = progress;
        showFileDialog(owner, progress);
        progress.getButton(android.app.AlertDialog.BUTTON_NEGATIVE).setOnClickListener(v -> {
            batch.cancel();
            progress.getButton(android.app.AlertDialog.BUTTON_NEGATIVE).setEnabled(false);
            progress.setTitle("正在处理取消请求");
            progress.setMessage(batch.progressText());
        });
        try {
            owner.fileExecutor.execute(() -> {
                try {
                    for (AndroidFileUploadQueue.Entry<android.net.Uri> entry : batch.entries) {
                        if (!isCurrentConnectionOwner(owner)) batch.cancel();
                        int transferCapabilities = owner.remoteCapabilities.get();
                        AndroidFileSender sender = batch.start(entry,
                            (transferCapabilities & RemoteDeskProtocol.CAPABILITY_FILE_TRANSFER_CANCEL) != 0);
                        if (sender == null) break;
                        owner.fileSender = sender;
                        runOnUiThread(() -> { if (progress.isShowing()) progress.setMessage(batch.progressText()); });
                        boolean success = false;
                        String result;
                        AndroidFileTransferLiveness.Lease uploadLease = null;
                        try {
                            if ((transferCapabilities & RemoteDeskProtocol.CAPABILITY_FILE_RECEIVE) == 0)
                                throw new IOException("远端已停止接收文件");
                            // Lease only the actual sender/receipt wait, not the picker or confirmation.
                            try (java.io.InputStream input = accountPackage == null ? getContentResolver().openInputStream(entry.source)
                                    : new java.io.ByteArrayInputStream(accountPackage)) {
                                if (input == null) throw new IOException("无法读取已选文件");
                                uploadLease = owner.fileLiveness.begin();
                                result = sender.send(input, entry.name, entry.bytes, transferCapabilities, sender.withCancellationFence(owner.writeLock, payload -> {
                                    if (!sendControlMessageIfCurrent(owner, payload)) throw new IOException("连接已结束");
                                }), () -> isCurrentConnectionOwner(owner), message -> {
                                    batch.progress(entry, message);
                                    runOnUiThread(() -> { if (progress.isShowing()) progress.setMessage(batch.progressText()); });
                                });
                            }
                            if ((transferCapabilities & RemoteDeskProtocol.CAPABILITY_FILE_TRANSFER_RECEIPT) == 0)
                                uploadLease.completedWithoutReceipt(System.nanoTime());
                            success = true;
                        } catch (Exception ex) { result = MainActivity.formatExceptionMessage(ex); }
                        finally { if (uploadLease != null) uploadLease.close(); }
                        batch.finish(entry, success, (transferCapabilities & RemoteDeskProtocol.CAPABILITY_FILE_TRANSFER_RECEIPT) != 0, result);
                        owner.fileSender = null;
                    }
                } finally {
                    owner.fileSender = null;
                }
                boolean savedPackage = accountPackage != null && batch.entries.get(0).state == AndroidFileUploadQueue.State.SAVED;
                String message = savedPackage ? batch.summary() + "\n\n" + AccountLoginPackage.IMPORT_HINT : batch.summary();
                runOnUiThread(() -> {
                    boolean visible = progress.isShowing();
                    progress.dismiss();
                    owner.fileProgress = null;
                    owner.fileBusy.set(false);
                    if (!isFinishing() && !isDestroyed() && isCurrentConnectionOwner(owner)) {
                        owner.fileResult = message;
                        updateStatus(owner, batch.statusLine());
                        if (visible) showFileMessage(owner, batch.resultTitle(), message);
                        else if (clipboardForeground) toast(batch.resultTitle() + "，请在“更多”中查看");
                    }
                });
            });
        } catch (RuntimeException closed) {
            batch.cancel(); progress.dismiss(); owner.fileProgress = null;
            owner.fileBusy.set(false); owner.fileSender = null;
            showFileError(owner, "连接已结束，未开始传输。");
        }
    }

    private void onFileProgressHidden(ViewerConnectionOwner owner) {
        if (owner.fileProgress != null && isCurrentConnectionOwner(owner))
            updateStatus(owner, owner.fileBatch.cancelled() ? "正在处理取消请求" : "传输中 · 在“更多”查看进度");
    }

    private void showFileError(ViewerConnectionOwner owner, String message) {
        runOnUiThread(() -> {
            if (isFinishing() || isDestroyed() || !isCurrentConnectionOwner(owner)) return;
            updateStatus(owner, message);
            showFileMessage(owner, "文件未完成传输", message);
        });
    }

    private void showFileMessage(ViewerConnectionOwner owner, String title, String message) {
        showFileDialog(owner, new android.app.AlertDialog.Builder(this).setTitle(title)
            .setMessage(message).setPositiveButton("知道了", null).create());
    }

    private void showFileDialog(ViewerConnectionOwner owner, android.app.AlertDialog dialog) {
        if (viewerToast != null) viewerToast.cancel();
        if (owner.fileDialog != null) owner.fileDialog.dismiss();
        owner.fileDialog = dialog;
        dialog.setOnDismissListener(ignored -> { if (owner.fileDialog == dialog) owner.fileDialog = null; });
        dialog.show();
    }

    private void showClipboardMenu() {
        ViewerConnectionOwner owner = connectionOwner;
        if (!isCurrentConnectionOwner(owner)) { toast("请先连接远端电脑"); return; }
        new android.app.AlertDialog.Builder(this).setTitle("文字剪贴板")
            .setItems(new String[] { "发送手机剪贴板到远端", "取回远端文字到手机", "粘贴手机文字到远端输入框" },
                (dialog, which) -> {
                    if (!isCurrentConnectionOwner(owner)) { toast("远端连接已更换，请重新选择"); return; }
                    requestClipboard(owner, which == 1, which == 2, false, null);
                }).show();
    }

    private void showDeveloperLogin() {
        ViewerConnectionOwner owner = connectionOwner;
        if (owner == null || !isCurrentConnectionOwner(owner)) { toast("请先连接远端电脑"); return; }
        boolean desktop = "Windows".equalsIgnoreCase(owner.remotePlatform) || "Linux".equalsIgnoreCase(owner.remotePlatform);
        int capabilities = owner.remoteCapabilities.get();
        boolean canWrite = desktop && !localInputPaused && (capabilities & RemoteDeskProtocol.CAPABILITY_CLIPBOARD_TEXT) != 0;
        DeveloperLogin.choose(this, "登录到远端 · " + owner.remoteMachineName,
            canWrite ? "写入远端剪贴板后，请在远端终端粘贴、回车，按提示完成官方授权。" : "远端登录需要可写剪贴板的 Windows 或 Linux 桌面。",
            canWrite ? command -> {
                if (!isCurrentConnectionOwner(owner)) { toast("远端连接已更换，请重新选择"); return; }
                requestClipboard(owner, false, false, false, command);
            } : null,
            (capabilities & RemoteDeskProtocol.CAPABILITY_FILE_RECEIVE) != 0 ? () -> {
                if (isCurrentConnectionOwner(owner)) pickTransferFile(true);
            } : null);
    }

    private boolean requestClipboard(ViewerConnectionOwner owner, boolean read, boolean paste, boolean afterCopy, String explicitText) {
        if (owner == null || !isCurrentConnectionOwner(owner) ||
            (owner.remoteCapabilities.get() & RemoteDeskProtocol.CAPABILITY_CLIPBOARD_TEXT) == 0) {
            toast("连接尚未就绪，或远端未提供文本剪贴板功能"); return false;
        }
        if ((!read && localInputPaused) || (paste && !inputReady(owner))) { toast("当前仅观看，不能写入远端剪贴板或粘贴"); return false; }
        byte[] payload;
        try {
            if (read) payload = new byte[] { RemoteDeskProtocol.CONTROL_CLIPBOARD_GET_TEXT };
            else {
                String text = explicitText != null ? explicitText : AndroidClipboardText.getText(this);
                if (text.isEmpty()) { toast("手机剪贴板没有文字，未修改远端"); return false; }
                payload = RemoteDeskTransport.encodeClipboardSetText(text);
            }
        } catch (Exception failure) { toast("无法读取手机剪贴板：" + failure.getMessage()); return false; }
        AndroidViewerClipboard.Request request = owner.clipboard.begin(read, localClipboardRevision.get(),
            SystemClock.elapsedRealtime(), relayOptions != null && !paste);
        if (request == null) { toast("上一项剪贴板操作仍在等待远端，请稍后重试；长时间无响应请重连"); return false; }
        long inputGeneration = owner.inputCapabilityGeneration.get();
        try {
            owner.clipboardExecutor.execute(() -> exchangeClipboard(owner, request, payload, paste, afterCopy, inputGeneration));
            return true;
        } catch (RuntimeException closed) { owner.clipboard.finish(request, false); return false; }
    }

    private void exchangeClipboard(ViewerConnectionOwner owner, AndroidViewerClipboard.Request request,
            byte[] payload, boolean paste, boolean afterCopy, long inputGeneration) {
        boolean sent = false;
        try {
            if (!owner.inputQueue.awaitIdle(1500)) {
                updateStatus(owner, "输入队列仍忙，未执行剪贴板操作，请重试。"); return;
            }
            if (afterCopy) Thread.sleep(550);
            if (!isCurrentConnectionOwner(owner)) return;
            synchronized (owner.writeLock) {
                // Recheck after waiting behind file/network writes. A queued
                // clipboard SET or delayed paste may have been revoked meanwhile.
                if (!isCurrentConnectionOwner(owner)) return;
                if ((owner.remoteCapabilities.get() & RemoteDeskProtocol.CAPABILITY_CLIPBOARD_TEXT) == 0 ||
                    ((!request.read || afterCopy) && (localInputPaused || owner.inputCapabilityGeneration.get() != inputGeneration))) {
                    updateStatus(owner, "远端剪贴板或输入状态已变化，未发送。请重试。"); return;
                }
                if (!owner.clipboard.maySend(request, localClipboardRevision.get(), SystemClock.elapsedRealtime(), clipboardForeground)) {
                    updateStatus(owner, "剪贴板或前台状态已变化，或请求已超时，未发送。请重试。"); return;
                }
                sent = true;
                if (!sendControlMessageIfCurrent(owner, payload)) return;
            }
            updateStatus(owner, "正在等待远端剪贴板确认…");
            long remaining = Math.max(0, request.deadlineMillis - SystemClock.elapsedRealtime());
            request.completed.await(remaining, TimeUnit.MILLISECONDS);
            if (!isCurrentConnectionOwner(owner)) return;
            String error = request.resultError(SystemClock.elapsedRealtime());
            if (error != null) { updateStatus(owner, error); return; }
            if (request.read) {
                runOnUiThread(() -> {
                    if (!isCurrentConnectionOwner(owner)) return;
                    if (request.text.isEmpty()) { updateStatus(owner, "远端没有可读取的文字，手机剪贴板保持不变。"); return; }
                    try {
                        AndroidClipboardText.setText(this, request.text, () -> clipboardForeground &&
                            isCurrentConnectionOwner(owner) && owner.clipboard.canApply(request, localClipboardRevision.get(), SystemClock.elapsedRealtime()));
                        updateStatus(owner, "已将远端文字复制到手机剪贴板。");
                    } catch (Exception failure) {
                        updateStatus(owner, "未覆盖手机剪贴板：请求已过期、手机已复制新内容，或应用已切到后台。请返回后重试。");
                    }
                });
            } else if (paste) {
                runOnUiThread(() -> {
                    if (!isCurrentConnectionOwner(owner)) return;
                    if (owner.inputCapabilityGeneration.get() != inputGeneration) {
                        updateStatus(owner, "文字已写入远端剪贴板，输入状态已变化，未触发粘贴。"); return;
                    }
                    if (!clipboardForeground || !owner.clipboard.canApply(request, localClipboardRevision.get(), SystemClock.elapsedRealtime())) {
                        updateStatus(owner, "文字已发送，但剪贴板或当前应用已变化，或请求已超时，未触发粘贴。"); return;
                    }
                    if ("Android".equalsIgnoreCase(owner.remotePlatform) &&
                        (owner.remoteCapabilities.get() & RemoteDeskProtocol.CAPABILITY_CLIPBOARD_PASTE_SHORTCUT) == 0) {
                        updateStatus(owner, "文字已写入远端剪贴板；此旧版 Android 请长按输入框粘贴，或更新远端后使用快捷粘贴。"); return;
                    }
                    if (sendKeyboardForOwner(owner, inputGeneration, null, 0x11, 0x56))
                        updateStatus(owner, "已写入远端剪贴板，并请求在当前输入框粘贴。");
                    else updateStatus(owner, "文字已写入远端剪贴板，输入状态已变化或队列忙，未触发粘贴。");
                });
            } else updateStatus(owner, "已写入远端文本剪贴板。");
        } catch (InterruptedException stopped) {
            Thread.currentThread().interrupt();
        } catch (Exception failure) {
            updateStatus(owner, "剪贴板传输失败，未触发粘贴；请检查连接后重试。");
        } finally { owner.clipboard.finish(request, sent); }
    }

    private void showOrientationOptions() {
        new android.app.AlertDialog.Builder(this).setTitle("手机屏幕方向")
            .setItems(new String[] { "跟随系统", "横屏", "竖屏" }, (dialog, which) -> {
                releaseViewerGesture();
                setRequestedOrientation(which == 1 ? android.content.pm.ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE :
                    which == 2 ? android.content.pm.ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT :
                    android.content.pm.ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED);
            }).show();
    }

    private void showZoomOptions() {
        releaseViewerGesture();
        LinearLayout title = new LinearLayout(this);
        title.setGravity(Gravity.CENTER_VERTICAL);
        title.setPadding(dp(16), dp(4), dp(8), 0);
        TextView scale = new TextView(this);
        scale.setTextAppearance(android.R.style.TextAppearance_DeviceDefault_Medium);
        title.addView(scale, new LinearLayout.LayoutParams(0, -2, 1));
        Button[] steps = { new Button(this, null, android.R.attr.borderlessButtonStyle),
            new Button(this, null, android.R.attr.borderlessButtonStyle) };
        Runnable updateScale = () -> {
            scale.setText(viewport.scale() > 0 ? "画面 · " + Math.round(viewport.scale() * 100) + "%" : "画面");
            steps[0].setEnabled(viewport.canZoomOut());
            steps[1].setEnabled(viewport.canZoomIn());
        };
        for (Button step : steps) {
            boolean larger = step == steps[1];
            step.setText(larger ? "＋" : "−");
            step.setContentDescription(larger ? "放大一级" : "缩小一级");
            step.setPadding(0, 0, 0, 0);
            step.setOnClickListener(v -> {
                viewport.zoomAt(larger ? 1.5f : 1 / 1.5f, viewport.viewWidth / 2f, viewport.viewHeight / 2f);
                refreshInteraction();
                updateScale.run();
            });
            title.addView(step, new LinearLayout.LayoutParams(dp(48), dp(48)));
        }
        updateScale.run();
        new android.app.AlertDialog.Builder(this).setCustomTitle(title)
            .setItems(new String[] { "适应窗口（自动放大）", "原始像素 1:1",
                experimentalUpscaling ? "关闭 GPU 放大增强" : "启用 GPU 放大增强",
                "传输画质：" + (preferJpegClarity ? "JPEG" : "自动 H.264") }, (dialog, which) -> {
                if (which == 2) { toggleExperimentalUpscaling(); return; }
                if (which == 3) { showVideoQualityOptions(); return; }
                if (which == 0) viewport.reset();
                else viewport.originalSize();
                refreshInteraction();
            }).show();
    }

    private void showVideoQualityOptions() {
        new android.app.AlertDialog.Builder(this).setTitle("传输画质")
            .setSingleChoiceItems(new String[] { "流畅 · H.264 硬件优先", "文字清晰 · JPEG（带宽更高）" },
                preferJpegClarity ? 1 : 0, (dialog, which) -> {
                    if (preferJpegClarity != (which == 1)) toggleVideoQualityMode();
                    dialog.dismiss();
                }).show();
    }

    private void toggleExperimentalUpscaling() {
        releaseViewerGesture();
        experimentalUpscaling = !experimentalUpscaling;
        ViewerConnectionOwner owner = connectionOwner;
        if (owner != null) owner.h264FirstFramePresented.set(false);
        AndroidH264SurfaceDecoder decoder = h264Decoder;
        if (decoder != null) decoder.resetCandidateFailuresForRendererChange();
        if (experimentalUpscaling) replaceExperimentalUpscaler();
        else {
            removeExperimentalUpscaler();
            if (h264SurfaceActive) { surfaceView.setVisibility(View.VISIBLE); surfaceView.setAlpha(1f); }
            attachCurrentDecoderSurface();
        }
        if (owner != null) requestVideoKeyFrame(owner.generation, "viewer spatial scaler changed");
        toast(experimentalUpscaling ? "已开启 GPU 放大增强，放大 H.264 画面时生效。" :
            "已切换为系统缩放。");
    }

    private void removeExperimentalUpscaler() {
        AndroidExperimentalUpscaler old = experimentalUpscaler;
        experimentalUpscaler = null;
        if (old != null) {
            AndroidH264SurfaceDecoder decoder = h264Decoder;
            if (decoder != null) decoder.setOutputSurface(null);
            old.close(); viewerFrame.removeView(old);
        }
    }

    private void replaceExperimentalUpscaler() {
        removeExperimentalUpscaler();
        ViewerConnectionOwner owner = connectionOwner;
        if (!experimentalUpscaling || owner == null || frameWidth <= 0 || frameHeight <= 0 ||
            owner.presentation.encoding() != RemoteDeskProtocol.FRAME_ENCODING_H264_ANNEX_B) return;
        long presentation = owner.presentation.version();
        ViewerH264DecoderListener renderedListener = new ViewerH264DecoderListener(owner.generation);
        AndroidExperimentalUpscaler renderer = new AndroidExperimentalUpscaler(this, frameWidth, frameHeight,
            new AndroidExperimentalUpscaler.Listener() {
                private boolean current(AndroidExperimentalUpscaler source) {
                    return experimentalUpscaling && experimentalUpscaler == source && isCurrentConnectionOwner(owner) &&
                        owner.presentation.current(presentation, RemoteDeskProtocol.FRAME_ENCODING_H264_ANNEX_B);
                }
                public void surfaceChanged(AndroidExperimentalUpscaler source, Surface surface) {
                    if (!current(source)) return;
                    owner.h264FirstFramePresented.set(false);
                    if (owner.decoder != null) owner.decoder.setOutputSurface(surface);
                    if (surface != null) requestVideoKeyFrame(owner.generation, "experimental GPU surface ready");
                }
                public void frameDrawn(AndroidExperimentalUpscaler source) {
                    if (!current(source)) return;
                    // MediaCodec's callback only confirms delivery to our input
                    // texture; count presentation after the GPU swap instead.
                    renderedListener.confirmFirstFrame(true);
                }
                public void failed(AndroidExperimentalUpscaler source, String reason) {
                    if (!current(source)) return;
                    fallbackExperimentalUpscaling(owner, source, reason);
                }
            });
        experimentalUpscaler = renderer;
        // Full viewport, not the already-scaled videoLayer: a parent zoom must
        // not stretch a small GPU result a second time. Input mapping is untouched.
        viewerFrame.addView(renderer, 1, new FrameLayout.LayoutParams(-1, -1));
        refreshInteraction();
    }

    private void fallbackExperimentalUpscaling(ViewerConnectionOwner owner, AndroidExperimentalUpscaler source, String reason) {
        runOnUiThread(() -> {
            if (source != experimentalUpscaler || !experimentalUpscaling || !isCurrentConnectionOwner(owner)) return;
            AndroidSessionLog.info("Experimental upscaling fell back: " + reason);
            experimentalUpscaling = false;
            removeExperimentalUpscaler();
            owner.h264FirstFramePresented.set(false);
            if (owner.decoder != null) owner.decoder.resetCandidateFailuresForRendererChange();
            surfaceView.setVisibility(View.VISIBLE);
            surfaceView.setAlpha(h264SurfaceActive ? 1f : 0f);
            attachCurrentDecoderSurface();
            requestVideoKeyFrame(owner.generation, "experimental upscale fallback");
            toast("当前设备不支持 GPU 放大增强，已切换为系统缩放。");
        });
    }

    private void showScreenSelector() {
        ViewerConnectionOwner owner = connectionOwner;
        if (owner == null || !isCurrentConnectionOwner(owner) || captureTargets.length == 0 ||
            (owner.remoteCapabilities.get() & RemoteDeskProtocol.CAPABILITY_CAPTURE_TARGET_SELECTION) == 0) {
            toast("此设备没有提供可切换屏幕"); return;
        }
        RemoteDeskTransport.CaptureTarget[] targets = captureTargets.clone();
        String[] names = new String[targets.length]; int selected = -1;
        for (int i = 0; i < targets.length; i++) { names[i] = targets[i].displayName; if (targets[i].id.equals(selectedTargetId)) selected = i; }
        new android.app.AlertDialog.Builder(this).setTitle("切换远端屏幕")
            .setSingleChoiceItems(names, selected, (dialog, which) -> {
                releaseViewerGesture();
                if (!isCurrentConnectionOwner(owner)) { dialog.dismiss(); return; }
                try {
                    owner.controlExecutor.execute(() -> {
                        try { sendControlMessageIfCurrent(owner, RemoteDeskTransport.encodeSelectCaptureTarget(targets[which].id)); }
                        catch (IOException | GeneralSecurityException failure) { closeConnectionOwner(owner); }
                    });
                } catch (RuntimeException ignored) { toast("连接已结束，请重新连接后切换"); }
                dialog.dismiss();
            }).show();
    }

    private void showDiagnostics() {
        new android.app.AlertDialog.Builder(this).setTitle("连接诊断")
            .setMessage(statusView.getText() + "\n\n" + healthView.getText() + "\n\n手势缩放 " +
                Math.round(viewport.scale() * 100) + "% · " + (gestures.trackpad ? "触控板" : "直接触摸"))
            .setPositiveButton("关闭", null).show();
    }

    private void confirmDisconnect() {
        releaseViewerGesture();
        new android.app.AlertDialog.Builder(this).setTitle("断开并返回设备列表？")
            .setNegativeButton("留在远控", null).setPositiveButton("断开", (dialog, which) -> leaveViewer()).show();
    }

    private void leaveViewer() {
        if (isFinishing() || isDestroyed()) return;
        // MainActivity can resume and fetch the relay directory before onDestroy.
        // Start cancellation now, but keep the TLS shutdown off the UI thread.
        running.set(false);
        closeSocketFromUi();
        if (relayOptions != null) {
            setResult(RESULT_OK, new android.content.Intent().putExtra(EXTRA_RELAY_DEVICE_ID, relayOptions.deviceId));
        }
        finish();
    }

    private android.widget.Toast viewerToast;
    private void toast(String message) {
        if (viewerToast != null) viewerToast.cancel();
        viewerToast = android.widget.Toast.makeText(this, message, android.widget.Toast.LENGTH_SHORT);
        viewerToast.show();
    }

    private final class CursorOverlay extends View {
        private final android.graphics.Paint paint = new android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG);
        private final android.graphics.Path arrow = new android.graphics.Path();
        CursorOverlay() { super(RemoteDeskViewerActivity.this); setWillNotDraw(false); }
        @Override protected void onDraw(android.graphics.Canvas canvas) {
            if (viewport.scale() <= 0 || !inputReady(connectionOwner)) return;
            float x = viewport.left() + gestures.cursorX * viewport.scale(), y = viewport.top() + gestures.cursorY * viewport.scale();
            canvas.save(); canvas.translate(x, y);
            arrow.reset(); arrow.moveTo(0, 0); arrow.lineTo(dp(3), dp(21)); arrow.lineTo(dp(8), dp(15));
            arrow.lineTo(dp(17), dp(15)); arrow.close();
            paint.setStyle(android.graphics.Paint.Style.STROKE); paint.setStrokeWidth(dp(2)); paint.setColor(0xff0b1220); canvas.drawPath(arrow, paint);
            paint.setStyle(android.graphics.Paint.Style.FILL); paint.setColor(gestures.lockedDrag || gestures.dragging ? 0xff60a5fa : Color.WHITE); canvas.drawPath(arrow, paint);
            canvas.restore();
        }
    }

    @Override
    protected void onStop() {
        releaseViewerWifiLock();
        super.onStop();
    }

    private int dp(float value) {
        return AndroidDisplay.dp(this, value);
    }

    private void setViewerFullscreen(boolean enabled) {
        releaseViewerGesture();
        if (chrome.keyboardOpen) setKeyboardOpen(false);
        if (chrome.mouseOpen) chrome.setMouseOpen(false);
        viewerFullscreen = enabled;
        toolbar.setVisibility(enabled ? View.GONE : View.VISIBLE);
        chrome.dock.setVisibility(enabled ? View.GONE : View.VISIBLE);
        exitFullscreenButton.setVisibility(enabled ? View.VISIBLE : View.GONE);
        AndroidDisplay.setImmersiveMode(this, enabled);
        rootLayout.requestApplyInsets();
        rootLayout.post(this::updateViewerContentLayout);
    }

    private void toggleVideoQualityMode() {
        preferJpegClarity = !preferJpegClarity;
        boolean claritySelected = preferJpegClarity;

        ViewerConnectionOwner owner = connectionOwner;
        if (owner == null || !isCurrentConnectionOwner(owner)) {
            return;
        }

        int selectedCodecs = AndroidH264DecoderPolicy.videoCodecsForClarityMode(
            owner.automaticVideoCodecs,
            claritySelected);
        try {
            owner.controlExecutor.execute(() -> {
                try {
                    if (!sendControlMessageIfCurrent(
                            owner,
                            RemoteDeskTransport.encodeViewerInfo(selectedCodecs))) {
                        return;
                    }
                    updateStatus(
                        owner,
                        claritySelected
                            ? "清晰优先：JPEG 文字模式"
                            : "流畅优先：H.264 自动模式");
                } catch (IOException | GeneralSecurityException ex) {
                    AndroidSessionLog.error(
                        "Android viewer video quality switch failed.",
                        ex);
                    closeConnectionOwner(owner);
                }
            });
        } catch (RuntimeException ex) {
            AndroidSessionLog.error(
                "Android viewer video quality switch could not be scheduled.",
                ex);
            closeConnectionOwner(owner);
        }
    }

    private WindowInsets applyViewerWindowInsets(View view, WindowInsets windowInsets) {
        AndroidDisplay.SafeInsets insets = AndroidDisplay.safeInsets(windowInsets, true);
        viewerTopInset = insets.top;
        rootLayout.setPadding(insets.left, 0, insets.right, insets.bottom);
        toolbar.setPadding(dp(14), insets.top + dp(8), dp(14), dp(8));
        FrameLayout.LayoutParams floating = (FrameLayout.LayoutParams) exitFullscreenButton.getLayoutParams();
        floating.topMargin = insets.top + dp(8);
        exitFullscreenButton.setLayoutParams(floating);
        rootLayout.post(this::updateViewerToolbarLayout);
        return windowInsets;
    }

    private void updateViewerContentLayout() {
        if (viewerFrame == null || chrome == null) return;
        FrameLayout.LayoutParams params = (FrameLayout.LayoutParams) viewerFrame.getLayoutParams();
        int top = viewerFullscreen ? 0 : toolbar.getVisibility() == View.VISIBLE ? toolbar.getHeight() : viewerTopInset;
        int bottom = viewerFullscreen ? 0 : chrome.dock.getHeight();
        if (params.topMargin != top || params.bottomMargin != bottom) {
            params.topMargin = top; params.bottomMargin = bottom; viewerFrame.setLayoutParams(params);
        }
    }

    private void updateViewerToolbarLayout() {
        if (chrome == null || sessionEnded) return;
        boolean compact = AndroidAdaptiveLayout.compactViewerChrome(
            rootLayout.getHeight(), rootLayout.getPaddingTop() + rootLayout.getPaddingBottom(),
            getResources().getDisplayMetrics().density, getResources().getConfiguration().screenHeightDp);
        chrome.adapt(compact);
        toolbar.setVisibility(viewerFullscreen || compact && chrome.keyboardOpen ? View.GONE : View.VISIBLE);
        updateViewerContentLayout();
    }

    @Override
    public void onConfigurationChanged(Configuration newConfig) {
        super.onConfigurationChanged(newConfig);
        releaseViewerGesture();
        AndroidDisplay.configureEdgeToEdge(this, sessionEnded);
        if (viewerFullscreen) {
            AndroidDisplay.setImmersiveMode(this, true);
        }
        rootLayout.requestApplyInsets();
        rootLayout.post(() -> {
            updateViewerToolbarLayout();
            updateViewerContentLayout();
        });
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (!hasFocus) releaseViewerGesture();
        if (hasFocus && viewerFullscreen) {
            AndroidDisplay.setImmersiveMode(this, true);
        }
    }

    @Override
    @SuppressWarnings("deprecation")
    public void onBackPressed() { handleViewerBack(); }

    private void handleViewerBack() {
        if (sessionEnded) leaveViewer();
        else if (chrome.keyboardOpen) setKeyboardOpen(false);
        else if (chrome.mouseOpen) chrome.setMouseOpen(false);
        else if (viewerFullscreen) setViewerFullscreen(false);
        else confirmDisconnect();
    }

    @Override
    protected void onResume() {
        super.onResume();
        if (sessionEnded) return;
        localClipboardRevision.incrementAndGet();
        clipboardForeground = true;
        privacyHandler.removeCallbacks(privacyPoll);
        privacyHandler.post(privacyPoll);
        if (localClipboard == null) {
            localClipboard = (android.content.ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
            if (localClipboard != null) localClipboard.addPrimaryClipChangedListener(clipboardChanged);
        }
    }

    @Override
    protected void onPause() {
        clipboardForeground = false;
        privacyHandler.removeCallbacks(privacyPoll);
        localClipboardRevision.incrementAndGet();
        releaseViewerGesture();
        super.onPause();
    }

    @Override
    protected void onDestroy() {
        releaseFilePicker();
        if (viewerToast != null) viewerToast.cancel();
        privacyHandler.removeCallbacks(privacyPoll);
        if (localClipboard != null) localClipboard.removePrimaryClipChangedListener(clipboardChanged);
        backHandler.setEnabled(false);
        running.set(false);
        unregisterDefaultNetworkCallback();
        frameMailbox.close();
        closeSocketFromUi();
        removeExperimentalUpscaler();
        clearDisplayedFrame();
        releaseViewerWifiLock();
        jpegDecodeExecutor.shutdownNow();
        connectionExecutor.shutdownNow();
        ownerTeardownExecutor.shutdown();
        realtimeLogSink.close();
        super.onDestroy();
        AndroidFleetUpdate.viewers.decrementAndGet();
    }

    private void runViewer(String host, int port, String password) {
        preferDisplayThreadPriority();
        int failedAttemptCount = 0;
        boolean firstAttempt = true;
        boolean intentQualifiedOnce = false;
        long attemptNetworkGeneration = networkGeneration.getGeneration();
        while (running.get()) {
            if (!firstAttempt) {
                long delayMillis =
                    AndroidViewerReconnectPolicy.retryDelayMillis(
                        Math.max(0, failedAttemptCount - 1));
                updateStatus("连接中断，" + formatRetryDelay(delayMillis) + "后重连");
                if (!sleepWhileRunning(
                        delayMillis,
                        attemptNetworkGeneration)) {
                    return;
                }
            }
            firstAttempt = false;

            attemptNetworkGeneration = networkGeneration.getGeneration();
            ViewerAttemptResult attempt = runViewerAttempt(host, port, password);
            ViewerConnectionOwner owner = attempt.owner;
            Throwable failure = attempt.failure;
            if (owner != null) {
                closeConnectionOwner(owner);
            }

            if (!running.get()) {
                return;
            }

            boolean qualified = owner != null && owner.deviceInfoReceived.get();
            boolean networkChangedDuringAttempt =
                networkGeneration.getGeneration() != attemptNetworkGeneration;
            boolean shouldReconnect = AndroidViewerReconnectPolicy.shouldReconnect(
                intentQualifiedOnce,
                qualified,
                networkChangedDuringAttempt);
            intentQualifiedOnce |= qualified;
            long connectedDurationNanos = attempt.connectedDurationNanos;
            failedAttemptCount = AndroidViewerReconnectPolicy.recordAttemptResult(
                failedAttemptCount,
                AndroidViewerReconnectPolicy.isStableQualifiedSession(
                    qualified,
                    connectedDurationNanos));
            if (failure != null) {
                AndroidSessionLog.error("Android viewer connection ended.", failure);
                if (failure instanceof AndroidSessionRejectedException) {
                    updateTerminalStatus(
                        "连接已结束：" +
                            AndroidViewerStatusText.connectionFailure(failure), intentQualifiedOnce || owner != null);
                    return;
                }
                if (!AndroidViewerReconnectPolicy.isRetryable(failure) || !shouldReconnect) {
                    updateTerminalStatus("连接失败：" + AndroidViewerStatusText.connectionFailure(failure),
                        intentQualifiedOnce || owner != null);
                    return;
                }
            } else if (!shouldReconnect) {
                updateTerminalStatus("连接在远端信息确认前结束", owner != null);
                return;
            }
        }
    }

    private ViewerAttemptResult runViewerAttempt(String host, int port, String password) {
        ViewerConnectionOwner owner = null;
        Socket connectedSocket = null;
        try {
            if (relayOptions == null) {
                try (AndroidRelayNetworkSelector.Dial dial = new AndroidRelayNetworkSelector.Dial()) {
                    pendingConnectionSocket = dial;
                    if (!running.get()) throw new IOException("连接已取消。");
                    connectedSocket = AndroidTcpConnector.connect(host, port, CONNECT_TIMEOUT_MILLIS, dial,
                        RemoteDeskViewerActivity::configureViewerSocket);
                }
            }
            else {
                try (AndroidRelayNetworkSelector.Dial dial = new AndroidRelayNetworkSelector.Dial()) {
                    pendingConnectionSocket = dial;
                    if (!running.get()) throw new IOException("连接已取消。");
                    connectedSocket = AndroidRelayNetworkSelector.connect(getApplicationContext(), relayOptions,
                        dial, RemoteDeskViewerActivity::configureViewerSocket);
                }
            }
            pendingConnectionSocket = connectedSocket;
            if (!running.get()) throw new IOException("连接已取消。");
            configureViewerSocket(connectedSocket);
            connectedSocket.setSoTimeout(AUTHENTICATION_TIMEOUT_MILLIS);
            if (relayOptions == null) {
                AndroidSelfConnectionGuard.requireResolvedRemote(connectedSocket.getInetAddress(), BuildConfig.ALLOW_LOOPBACK_FIXTURES);
                // Check the actual DNS-selected peer before writing authentication bytes.
                AndroidSelfConnectionGuard.requireRemote(connectedSocket, BuildConfig.ALLOW_LOOPBACK_FIXTURES);
            }
            else AndroidRelay.pairViewer(connectedSocket, relayOptions);
            if (!running.get()) throw new IOException("连接已取消。");
            RemoteDeskTransport.SecureSession connectedSession =
                RemoteDeskTransport.authenticateClient(
                connectedSocket.getInputStream(),
                connectedSocket.getOutputStream(),
                password);
            connectedSocket.setSoTimeout(0);

            List<AndroidH264DecoderDiagnostics.DecoderCandidate> decoderCandidates =
                inspectH264DecoderCandidates();
            int automaticVideoCodecs =
                AndroidH264DecoderPolicy.advertisedVideoCodecs(decoderCandidates);
            long connectionGeneration = nextConnectionGeneration();
            AndroidH264SurfaceDecoder decoder = null;
            if (!decoderCandidates.isEmpty()) {
                decoder = new AndroidH264SurfaceDecoder(
                    decoderCandidates,
                    new ViewerH264DecoderListener(connectionGeneration));
            }
            owner = new ViewerConnectionOwner(
                connectionGeneration,
                connectedSocket,
                connectedSession,
                decoder,
                automaticVideoCodecs,
                System.nanoTime());
            publishConnectionOwner(owner);
            attachCurrentDecoderSurface();
            ViewerConnectionOwner activeOwner = owner;
            owner.inputExecutor.execute(() -> runInputSender(activeOwner));
            startHeartbeat(owner);

            int advertisedVideoCodecs =
                AndroidH264DecoderPolicy.videoCodecsForClarityMode(
                    automaticVideoCodecs,
                    preferJpegClarity);
            int advertisedCapabilities =
                advertisedViewerCapabilities(decoderCandidates);
            if (relayOptions != null) advertisedCapabilities = relayViewerCapabilities(advertisedCapabilities);
            owner.lastAdvertisedViewerCapabilities.set(advertisedCapabilities);
            RemoteDeskTransport.writeMessage(
                connectedSocket.getOutputStream(),
                RemoteDeskProtocol.MESSAGE_CONTROL,
                RemoteDeskTransport.encodeViewerInfo(advertisedVideoCodecs),
                connectedSession,
                owner.writeLock);
            RemoteDeskTransport.writeMessage(
                connectedSocket.getOutputStream(),
                RemoteDeskProtocol.MESSAGE_CONTROL,
                RemoteDeskTransport.encodeViewerCapabilities(
                    advertisedCapabilities),
                connectedSession,
                owner.writeLock);
            updateStatus(owner, relayOptions == null ? "已连接，等待远端画面" : "公网中转已连接，等待远端画面");

            while (running.get() && isCurrentConnectionOwner(owner)) {
                RemoteDeskTransport.ProtocolMessage message = RemoteDeskTransport.readMessage(
                    connectedSocket.getInputStream(),
                    connectedSession,
                    owner.receiveProgress);
                owner.lastInboundNanos.set(System.nanoTime());
                handleMessage(owner, message);
            }
            return new ViewerAttemptResult(
                owner,
                null,
                Math.max(0L, System.nanoTime() - owner.connectedAtNanos));
        } catch (Exception ex) {
            long connectedDurationNanos = owner == null
                ? 0L
                : Math.max(0L, System.nanoTime() - owner.connectedAtNanos);
            if (owner != null) {
                closeConnectionOwner(owner);
            } else {
                AndroidRelay.close(connectedSocket);
            }
            if (pendingConnectionSocket == connectedSocket) {
                pendingConnectionSocket = null;
            }
            return new ViewerAttemptResult(owner, ex, connectedDurationNanos);
        }
    }

    private void registerDefaultNetworkCallback() {
        ConnectivityManager manager =
            (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
        if (manager == null) {
            return;
        }

        ConnectivityManager.NetworkCallback callback =
            new ConnectivityManager.NetworkCallback() {
                @Override
                public void onAvailable(Network network) {
                    long previousGeneration = networkGeneration.getGeneration();
                    boolean liveRouteReplaced =
                        networkGeneration.onAvailable(network);
                    boolean networkChanged =
                        networkGeneration.getGeneration() != previousGeneration;
                    signalReconnectWait();
                    if (networkChanged) {
                        onDefaultNetworkInvalidated(
                            liveRouteReplaced
                                ? "默认网络已切换"
                                : "默认网络已恢复");
                    }
                }

                @Override
                public void onLost(Network network) {
                    boolean liveRouteLost = networkGeneration.onLost(network);
                    signalReconnectWait();
                    if (liveRouteLost) {
                        onDefaultNetworkInvalidated("默认网络已断开");
                    }
                }
            };
        try {
            networkGeneration.setInitialNetwork(manager.getActiveNetwork());
            manager.registerDefaultNetworkCallback(callback);
            connectivityManager = manager;
            networkCallback = callback;
        } catch (RuntimeException ex) {
            AndroidSessionLog.error(
                "Could not monitor Android default-network changes.",
                ex);
        }
    }

    private void unregisterDefaultNetworkCallback() {
        ConnectivityManager manager = connectivityManager;
        ConnectivityManager.NetworkCallback callback = networkCallback;
        connectivityManager = null;
        networkCallback = null;
        if (manager == null || callback == null) {
            return;
        }

        try {
            manager.unregisterNetworkCallback(callback);
        } catch (RuntimeException ignored) {
        }
    }

    private void onDefaultNetworkInvalidated(String reason) {
        if (!running.get()) {
            return;
        }

        AndroidSessionLog.info(
            reason + "；关闭旧 TCP/UDP owner 并立即进入现有重连策略。");
        updateStatus(reason + "，正在重连");
        ViewerConnectionOwner owner = connectionOwner;
        if (owner != null) {
            // Closing the owner socket wakes blocked authenticated reads and
            // writes. The connection loop remains the sole teardown owner.
            AndroidRelay.close(owner.socket);
        }
        AndroidRelay.close(pendingConnectionSocket);
    }

    private void signalReconnectWait() {
        synchronized (reconnectSignal) {
            reconnectSignal.notifyAll();
        }
    }

    private void handleMessage(
        ViewerConnectionOwner owner,
        RemoteDeskTransport.ProtocolMessage message)
        throws IOException, GeneralSecurityException {
        if (!isCurrentConnectionOwner(owner)) {
            return;
        }
        if (message.messageType == RemoteDeskProtocol.MESSAGE_PING) {
            RemoteDeskTransport.writeMessage(
                owner.output,
                RemoteDeskProtocol.MESSAGE_PONG,
                new byte[0],
                owner.session,
                owner.writeLock);
            return;
        }

        if (message.messageType == RemoteDeskProtocol.MESSAGE_PONG) {
            return;
        }

        if (message.messageType == RemoteDeskProtocol.MESSAGE_CONTROL) {
            if (message.payload.length > 0 && (message.payload[0] & 0xff) == RemoteDeskProtocol.CONTROL_PRIVACY_SCREEN_STATUS) {
                owner.privacyScreen.receive(RemoteDeskTransport.decodePrivacyScreenStatus(message.payload));
                return;
            }
            RemoteDeskTransport.ControlMessage control = RemoteDeskTransport.decodeControl(message.payload);
            if (control.kind == RemoteDeskProtocol.CONTROL_DEVICE_INFO) {
                owner.remoteMachineName = control.machineName;
                owner.remotePlatform = control.platform;
                boolean identitySupported = (control.capabilities & RemoteDeskProtocol.CAPABILITY_DEVICE_IDENTITY) != 0;
                if (identitySupported && !owner.identityRequested) {
                    owner.identityRequested = true;
                    RemoteDeskTransport.writeMessage(owner.output, RemoteDeskProtocol.MESSAGE_CONTROL,
                        new byte[]{RemoteDeskProtocol.CONTROL_DEVICE_IDENTITY_REQUEST}, owner.session, owner.writeLock);
                }
                // Only authenticated peers that actually report DeviceInfo enter
                // history. Repeated metadata/reconnects must not recreate deletions.
                if (!identitySupported && !historyRecorded && recordHistory != null) {
                    historyRecorded = true;
                    recordHistory.accept(control.machineName, "");
                }
                boolean inputControlAvailable =
                    applyRemoteCapabilities(owner, control.capabilities);
                updateStatus(
                    owner,
                    "已连接 " + control.machineName + " (" + control.platform + ")" +
                        (inputControlAvailable ? "" : " · 仅观看"));
                updateHealthViewingMode(owner, inputControlAvailable);
                runOnUiThread(() -> {
                    if (!isCurrentConnectionOwner(owner)) return;
                    long inputGeneration = owner.inputCapabilityGeneration.get();
                    if (AndroidViewerInputCapabilityPolicy.shouldResetGesture(owner.uiInputCapabilityGeneration, inputGeneration)) {
                        releaseViewerGesture();
                        owner.uiInputCapabilityGeneration = inputGeneration;
                    }
                    // DeviceInfo can refresh names/capabilities repeatedly. It
                    // must not release a held button unless input authority changed.
                    // Read the current authority here, not a stale queued snapshot.
                    chrome.phoneNavigation(owner.remotePlatform);
                    updateInputControls(owner);
                    chrome.screenSelection(captureTargets.length > 1 &&
                        (owner.remoteCapabilities.get() & RemoteDeskProtocol.CAPABILITY_CAPTURE_TARGET_SELECTION) != 0);
                });
            } else if (control.kind == RemoteDeskProtocol.CONTROL_CLIPBOARD_TEXT) {
                owner.clipboard.receive(true, true, control.text, SystemClock.elapsedRealtime());
            } else if (control.kind == RemoteDeskProtocol.CONTROL_DEVICE_IDENTITY && owner.identityRequested) {
                // Also catches an external/NAT address that leads back to this device.
                AndroidSelfConnectionGuard.requireOtherDevice(control.text, localDeviceId);
                if (!historyRecorded && recordHistory != null) {
                    historyRecorded = true;
                    recordHistory.accept(owner.remoteMachineName, control.text);
                }
            } else if (control.kind == RemoteDeskProtocol.CONTROL_CAPTURE_TARGET_LIST) {
                runOnUiThread(() -> {
                    if (!isCurrentConnectionOwner(owner)) return;
                    captureTargets = control.captureTargets.clone();
                    chrome.screenSelection(captureTargets.length > 1 &&
                        (owner.remoteCapabilities.get() & RemoteDeskProtocol.CAPABILITY_CAPTURE_TARGET_SELECTION) != 0);
                });
            } else if (control.kind == RemoteDeskProtocol.CONTROL_CAPTURE_TARGET_CHANGED &&
                control.captureTargets.length > 0) {
                localClipboardRevision.incrementAndGet();
                owner.presentation.invalidate();
                owner.displayGeometryReady = false;
                updateStatus(owner, "正在切换到 " + control.captureTargets[0].displayName + "，等待画面…");
                runOnUiThread(() -> {
                    if (!isCurrentConnectionOwner(owner)) return;
                    releaseViewerGesture();
                    clearDisplayedFrame();
                    selectedTargetId = control.captureTargets[0].id;
                    viewport.reset();
                    gestures.centerCursor();
                    refreshInteraction();
                });
            } else if (control.kind == RemoteDeskProtocol.CONTROL_LOW_LATENCY_VIDEO_OFFER &&
                control.lowLatencyVideoOffer != null &&
                owner.deviceInfoReceived.get() &&
                (owner.remoteCapabilities.get() &
                    RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_VIDEO) != 0) {
                startLowLatencyVideo(owner, control.lowLatencyVideoOffer);
            } else if (control.kind == RemoteDeskProtocol.CONTROL_LOW_LATENCY_VIDEO_STOPPED) {
                AndroidLowLatencyVideoTransport.Viewer udp = owner.lowLatencyVideo;
                if (udp != null) {
                    udp.acknowledgeStopped(
                        control.lowLatencyVideoChannelId,
                        control.lowLatencyVideoEpoch,
                        control.lowLatencyVideoStopReason);
                    if (!udp.isUdpMouseActive()) {
                        udp.close();
                        owner.lowLatencyVideo = null;
                    }
                }
            } else if (control.kind ==
                RemoteDeskProtocol.CONTROL_SESSION_REJECTED) {
                throw new AndroidSessionRejectedException(
                    control.statusMessage == null ||
                        control.statusMessage.trim().isEmpty()
                            ? "被控端当前无法接受新的查看连接。"
                            : control.statusMessage.trim());
            } else if (control.kind == RemoteDeskProtocol.CONTROL_FILE_TRANSFER_RECEIPT) {
                AndroidFileSender sender = owner.fileSender;
                if (sender != null) sender.receive(control);
            } else if (control.kind == RemoteDeskProtocol.CONTROL_FILE_RECEIVE_LOCATION) {
                owner.fileLocation.receive(control);
            } else if (control.statusMessage != null) {
                boolean clipboardReply = false;
                if (control.kind == RemoteDeskProtocol.CONTROL_CLIPBOARD_STATUS &&
                    !control.statusMessage.contains(AndroidViewerStatusText.CAPTURE_TARGET_TRAILER_PREFIX))
                    clipboardReply = owner.clipboard.receive(false, control.success, control.statusMessage, SystemClock.elapsedRealtime());
                // The worker posts both success and failure after the waiting indicator.
                if (!clipboardReply)
                    updateStatus(owner, AndroidViewerStatusText.forDisplay(control.statusMessage));
            }
            return;
        }

        if (message.messageType == RemoteDeskProtocol.MESSAGE_FRAME) {
            AndroidLowLatencyVideoTransport.Viewer activeUdp = owner.lowLatencyVideo;
            if (activeUdp != null && activeUdp.isVideoActive()) {
                return;
            }
            RemoteDeskTransport.FrameMessage frame = RemoteDeskTransport.decodeFrame(message.payload);
            long presentation = recordReceivedViewerFrame(owner, frame);
            offerJpegFrame(owner, frame, presentation);
            return;
        }

        boolean tracked = message.messageType == RemoteDeskProtocol.MESSAGE_TRACKED_VIDEO_FRAME;
        if (tracked || message.messageType == RemoteDeskProtocol.MESSAGE_VIDEO_FRAME) {
            RemoteDeskTransport.FrameMessage frame;
            if (tracked) {
                if (!reliableVideoNegotiated(owner.lastAdvertisedViewerCapabilities.get(), owner.remoteCapabilities.get())) {
                    throw new IOException("Unnegotiated reliable video frame.");
                }
                frame = owner.videoFeedback.decode(message.payload);
                // ACK receipt, not rendering. During UDP handover even a frame
                // we no longer display must release the peer's TCP send window.
                if (!owner.receipts.offer(new VideoReceipt(owner.videoFeedback.receipt()))) {
                    throw new IOException("Viewer feedback worker stopped.");
                }
            } else {
                frame = null;
            }
            AndroidLowLatencyVideoTransport.Viewer activeUdp = owner.lowLatencyVideo;
            if (activeUdp != null && activeUdp.isVideoActive()) {
                return;
            }
            if (!tracked) frame = RemoteDeskTransport.decodeVideoFrame(message.payload);
            long presentation = recordReceivedViewerFrame(owner, frame);
            if (frame.encoding == RemoteDeskProtocol.FRAME_ENCODING_JPEG) {
                offerJpegFrame(owner, frame, presentation);
                return;
            }

            AndroidH264SurfaceDecoder decoder = owner.decoder;
            if (decoder == null) {
                requestJpegFallback(owner.generation, "Android H.264 decoder is unavailable.");
                return;
            }

            // Publish dimensions before handing the access unit to the
            // decoder worker; its output callback may run before offer()
            // returns on a fast hardware path.
            owner.pendingH264Dimensions.set(frame.width, frame.height);
            prepareH264Surface(owner, frame, presentation);
            decoder.offer(frame);
        }
    }

    static boolean reliableVideoNegotiated(int local, int remote) {
        return (local & remote & RemoteDeskProtocol.CAPABILITY_RELIABLE_VIDEO_FEEDBACK) != 0;
    }

    private static final class VideoReceipt {
        final byte[] payload;
        final long receivedAt = System.nanoTime();
        VideoReceipt(byte[] payload) { this.payload = payload; }
    }

    private void sendVideoReceipt(ViewerConnectionOwner owner, VideoReceipt receipt) {
        if (!isCurrentConnectionOwner(owner)) return;
        try {
            synchronized (owner.writeLock) {
                if (owner.closed.get()) return;
                int delay = (int) Math.min(500, TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - receipt.receivedAt));
                receipt.payload[24] = (byte)delay;
                receipt.payload[25] = (byte)(delay >>> 8);
                RemoteDeskTransport.writeMessage(owner.output, RemoteDeskProtocol.MESSAGE_RELIABLE_VIDEO_FEEDBACK,
                    receipt.payload, owner.session, owner.writeLock);
            }
        } catch (IOException | GeneralSecurityException error) {
            failVideoReceipt(owner, error);
        }
    }

    private void failVideoReceipt(ViewerConnectionOwner owner, Throwable error) {
        if (!isCurrentConnectionOwner(owner)) return;
        AndroidSessionLog.error("Viewer video receipt failed.", error);
        // Unblock the current read and let normal connection cleanup/retry run.
        AndroidRelay.close(owner.socket);
    }

    private void offerJpegFrame(
        ViewerConnectionOwner owner,
        RemoteDeskTransport.FrameMessage frame,
        long presentation) {
        if (!isCurrentConnectionOwner(owner)) {
            return;
        }
        owner.jpegDecodeMailbox.offer(new JpegDecodeRequest(frame, presentation));
    }

    private static long recordReceivedViewerFrame(
        ViewerConnectionOwner owner,
        RemoteDeskTransport.FrameMessage frame) {
        long previous = owner.presentation.version();
        long presentation = owner.presentation.accept(frame.encoding);
        if (previous != presentation) {
            owner.h264FirstFramePresented.set(false);
            owner.jpegFirstFramePresented.set(false);
        }
        owner.healthTracker.recordReceivedFrame(
            frame.encodedBytes.length,
            frame.captureMillis,
            frame.encodeMillis);
        if (frame.encoding == RemoteDeskProtocol.FRAME_ENCODING_JPEG) {
            owner.healthTracker.setVideoFormat(
                AndroidViewerHealthTracker.Codec.JPEG,
                frame.width,
                frame.height);
        } else {
            owner.healthTracker.setResolution(frame.width, frame.height);
        }
        return presentation;
    }

    private void prepareH264Surface(ViewerConnectionOwner owner, RemoteDeskTransport.FrameMessage frame, long presentation) {
        if (owner.h264PreparedVersion.getAndSet(presentation) == presentation) return;
        runOnUiThread(() -> {
            if (!isCurrentConnectionOwner(owner) || !owner.presentation.current(presentation, RemoteDeskProtocol.FRAME_ENCODING_H264_ANNEX_B)) return;
            // A JPEG warm-up/fallback destroys the unused Surface on affected
            // vendors. Recreate it BEFORE waiting for a hardware output callback.
            frameWidth = frame.width; frameHeight = frame.height;
            updateH264SurfaceLayout();
            if (experimentalUpscaling) replaceExperimentalUpscaler();
            // A new screen can retain the same dimensions and Surface. Reset
            // the decoder's surface generation as well so callback-less codecs
            // repeat their one-shot PixelCopy confirmation for this presentation.
            AndroidH264SurfaceDecoder decoder = owner.decoder;
            if (decoder != null) decoder.setOutputSurface(null);
            surfaceView.setAlpha(0f);
            surfaceView.setVisibility(View.VISIBLE);
            attachCurrentDecoderSurface();
        });
    }

    private void decodeJpegFrame(
        ViewerConnectionOwner owner,
        JpegDecodeRequest request) {
        preferDisplayThreadPriority();
        if (!isCurrentConnectionOwner(owner) || !owner.presentation.current(request.presentation, RemoteDeskProtocol.FRAME_ENCODING_JPEG)) {
            return;
        }
        RemoteDeskTransport.FrameMessage frame = request.frame;

        BitmapFactory.Options bounds = new BitmapFactory.Options();
        bounds.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(
            frame.encodedBytes,
            0,
            frame.encodedBytes.length,
            bounds);
        if (!RemoteDeskTransport.areFrameDimensionsAllowed(
                bounds.outWidth,
                bounds.outHeight) ||
            bounds.outWidth != frame.width ||
            bounds.outHeight != frame.height) {
            return;
        }

        Bitmap bitmap = BitmapFactory.decodeByteArray(
            frame.encodedBytes,
            0,
            frame.encodedBytes.length);
        if (bitmap == null ||
            bitmap.getWidth() != bounds.outWidth ||
            bitmap.getHeight() != bounds.outHeight) {
            if (bitmap != null) {
                bitmap.recycle();
            }
            return;
        }

        if (!isCurrentConnectionOwner(owner) || !owner.presentation.current(request.presentation, RemoteDeskProtocol.FRAME_ENCODING_JPEG)) {
            bitmap.recycle();
            return;
        }

        DecodedViewerFrame decodedFrame =
            new DecodedViewerFrame(owner.generation, frame.width, frame.height, bitmap);
        decodedFrame.presentation = request.presentation;
        if (frameMailbox.offer(decodedFrame)) {
            runOnUiThread(this::displayLatestFrame);
        }
    }

    private boolean applyRemoteCapabilities(
        ViewerConnectionOwner owner,
        int capabilities) {
        synchronized (owner.inputRoutingLock) {
            boolean previousInputControl = canSendRemoteInput(owner);
            owner.remoteCapabilities.set(capabilities);
            owner.deviceInfoReceived.set(true);
            boolean currentInputControl = canSendRemoteInput(owner);
            if (previousInputControl != currentInputControl) {
                owner.inputCapabilityGeneration.set(
                    AndroidViewerInputCapabilityPolicy.nextGeneration(
                        owner.inputCapabilityGeneration.get(),
                        previousInputControl,
                        currentInputControl));
                owner.mouseRouteGeneration.incrementAndGet();
                owner.inputQueue.discardAll();
                owner.pointerGate.reset();
                owner.udpMouseRouteObserved = false;
                discardPendingUdpMouseMove(owner);
            }
            return currentInputControl;
        }
    }

    private boolean canSendRemoteInput(ViewerConnectionOwner owner) {
        return AndroidViewerInputCapabilityPolicy.canSendInput(
            owner.deviceInfoReceived.get(),
            owner.remoteCapabilities.get(), localInputPaused);
    }

    private boolean handleRemoteTouch(View view, MotionEvent event) {
        if (viewport.scale() <= 0) return true;
        ViewerConnectionOwner owner = connectionOwner;
        if (owner != gestureOwner) {
            releaseViewerGesture();
            gestureOwner = owner;
        }
        int action = event.getActionMasked();
        if (action == MotionEvent.ACTION_DOWN) {
            if (owner != null) owner.moveThrottle.cancel();
            gestures.down(event.getX(), event.getY(), event.getEventTime());
            viewerFrame.postDelayed(longPressGesture, android.view.ViewConfiguration.getLongPressTimeout());
        } else if (action == MotionEvent.ACTION_POINTER_DOWN) {
            viewerFrame.removeCallbacks(longPressGesture);
            if (owner != null) owner.moveThrottle.cancel();
            if (event.getPointerCount() == 2) gestures.secondDown(centerX(event), centerY(event), span(event));
            else gestures.cancel();
        } else if (action == MotionEvent.ACTION_MOVE) {
            if (event.getPointerCount() == 2) {
                // Android batches touch samples. Preserve intermediate motion,
                // especially direction changes, instead of using just the tail.
                for (int i = 0; i < event.getHistorySize(); i++) {
                    float x0 = event.getHistoricalX(0, i), x1 = event.getHistoricalX(1, i);
                    float y0 = event.getHistoricalY(0, i), y1 = event.getHistoricalY(1, i);
                    gestures.multiMove((x0 + x1) / 2, (y0 + y1) / 2,
                        (float) Math.hypot(x0 - x1, y0 - y1));
                }
                gestures.multiMove(centerX(event), centerY(event), span(event));
            }
            else if (event.getPointerCount() == 1) gestures.move(event.getX(), event.getY());
        } else if (action == MotionEvent.ACTION_POINTER_UP) {
            if (event.getPointerCount() == 2) gestures.pointerUp(centerX(event), centerY(event), span(event));
            else gestures.pointerUp();
        } else if (action == MotionEvent.ACTION_UP) {
            viewerFrame.removeCallbacks(longPressGesture);
            gestures.up(event.getX(), event.getY(), event.getEventTime());
            if (inputReady(owner) && owner.moveThrottle.finish(owner.inputCapabilityGeneration.get(), SystemClock.elapsedRealtime()))
                sendInput(owner, RemoteDeskProtocol.INPUT_MOUSE_MOVE, RemoteDeskProtocol.MOUSE_NONE,
                    Math.round(gestures.cursorX), Math.round(gestures.cursorY), 0);
            view.performClick();
        } else if (action == MotionEvent.ACTION_CANCEL) {
            releaseViewerGesture();
        }
        refreshInteraction();
        return true;
    }

    private static float centerX(MotionEvent e) { return (e.getX(0) + e.getX(1)) / 2f; }
    private static float centerY(MotionEvent e) { return (e.getY(0) + e.getY(1)) / 2f; }
    private static float span(MotionEvent e) { return (float) Math.hypot(e.getX(0) - e.getX(1), e.getY(0) - e.getY(1)); }

    private void sendInput(
        ViewerConnectionOwner owner,
        int kind,
        int button,
        int x,
        int y,
        int data) {
        if (!running.get() ||
            !isCurrentConnectionOwner(owner) ||
            !canSendRemoteInput(owner)) {
            return;
        }

        synchronized (owner.inputRoutingLock) {
            if (!canSendRemoteInput(owner)) {
                return;
            }
            long routeGeneration = owner.mouseRouteGeneration.get();
            long capabilityGeneration = owner.inputCapabilityGeneration.get();
            AndroidViewerInputQueue.Command command = new AndroidViewerInputQueue.Command(
                kind,
                button,
                x,
                y,
                data,
                routeGeneration,
                capabilityGeneration);
            if (kind == RemoteDeskProtocol.INPUT_MOUSE_MOVE &&
                owner.pointerGate.allowUdp(SystemClock.elapsedRealtime()) &&
                offerUdpMouseMove(owner, command)) {
                if (!owner.udpMouseRouteObserved) {
                    owner.udpMouseRouteObserved = true;
                    owner.mouseRouteGeneration.incrementAndGet();
                }
                owner.inputQueue.discardPendingMouseMoves();
                return;
            }

            if (owner.udpMouseRouteObserved) {
                owner.udpMouseRouteObserved = false;
                routeGeneration = owner.mouseRouteGeneration.incrementAndGet();
                command = new AndroidViewerInputQueue.Command(
                    kind,
                    button,
                    x,
                    y,
                    data,
                    routeGeneration,
                    capabilityGeneration);
            }

            if (!isReliablePointerInput(kind)) {
                owner.inputQueue.offer(command);
                return;
            }

            owner.mouseRouteGeneration.incrementAndGet();
            discardPendingUdpMouseMove(owner);
            if (owner.inputQueue.offer(command)) owner.pointerGate.queued();
            else if (kind == RemoteDeskProtocol.INPUT_MOUSE_UP) closeConnectionOwner(owner);
        }
    }

    private void runInputSender(ViewerConnectionOwner owner) {
        preferDisplayThreadPriority();
        while (running.get() && isCurrentConnectionOwner(owner)) {
            AndroidViewerInputQueue.Command command;
            try {
                command = owner.inputQueue.take();
            } catch (InterruptedException ex) {
                Thread.currentThread().interrupt();
                break;
            }

            if (command == null) {
                break;
            }

            try {
                synchronized (owner.writeLock) {
                    if (!isCurrentConnectionOwner(owner)) continue;
                    if (command.releaseAll) {
                        for (AndroidViewerInputQueue.Command release : owner.pressedInput.releases(command.x, command.y)) {
                            RemoteDeskTransport.writeMessage(owner.output, RemoteDeskProtocol.MESSAGE_INPUT,
                                RemoteDeskTransport.encodeInput(release.kind, release.button, release.x, release.y, release.data),
                                owner.session, owner.writeLock);
                            owner.pressedInput.sent(release);
                        }
                        continue;
                    }
                    if (!AndroidViewerInputCapabilityPolicy.isCurrentCommand(
                            canSendRemoteInput(owner),
                            command.inputCapabilityGeneration,
                            owner.inputCapabilityGeneration.get())) {
                        continue;
                    }
                    if (command.kind == RemoteDeskProtocol.INPUT_MOUSE_MOVE &&
                        command.mouseRouteGeneration != owner.mouseRouteGeneration.get()) {
                        continue;
                    }

                    RemoteDeskTransport.writeMessage(
                        owner.output,
                        RemoteDeskProtocol.MESSAGE_INPUT,
                        RemoteDeskTransport.encodeInput(
                            command.kind,
                            command.button,
                            command.x,
                            command.y,
                            command.data),
                        owner.session,
                        owner.writeLock);
                    owner.pressedInput.sent(command);
                }
                if (isReliablePointerInput(command.kind)) {
                    synchronized (owner.inputRoutingLock) {
                        owner.pointerGate.sent(command.inputCapabilityGeneration,
                            owner.inputCapabilityGeneration.get(), SystemClock.elapsedRealtime());
                    }
                }
            } catch (Exception ex) {
                if (isCurrentConnectionOwner(owner)) {
                    AndroidSessionLog.error("Android viewer input send failed.", ex);
                    closeConnectionOwner(owner);
                }
                return;
            } finally { owner.inputQueue.completeSend(); }
        }
    }

    private void displayLatestFrame() {
        DecodedViewerFrame nextFrame = frameMailbox.pollLatestForDispatch();
        if (nextFrame == null) {
            return;
        }
        ViewerConnectionOwner owner = connectionOwner;
        if (owner == null || !isCurrentConnectionOwner(owner) || nextFrame.generation != owner.generation ||
            !owner.presentation.current(nextFrame.presentation, RemoteDeskProtocol.FRAME_ENCODING_JPEG)) {
            nextFrame.recycle();
            return;
        }

        surfaceView.setVisibility(AndroidTouchInputPolicy.jpegVideoSurfaceVisibility());
        removeExperimentalUpscaler();
        h264SurfaceActive = false;
        imageView.setVisibility(View.VISIBLE);
        imageView.setImageBitmap(nextFrame.bitmap);
        DecodedViewerFrame previousFrame = displayedFrame;
        displayedFrame = nextFrame;
        frameWidth = nextFrame.width;
        frameHeight = nextFrame.height;
        owner.displayGeometryReady = true;
        updateH264SurfaceLayout();
        owner.healthTracker.recordPresentedFrame();
        if (owner.jpegFirstFramePresented.compareAndSet(false, true)) {
            updateStatus(owner, "JPEG 兼容画面已启用");
        }
        if (previousFrame != null) {
            previousFrame.recycle();
        }
    }

    private void clearDisplayedFrame() {
        if (imageView != null) {
            imageView.setImageDrawable(null);
        }
        // A target announcement invalidates input immediately. Do not leave a
        // still-visible old hardware frame labelled as the newly selected screen.
        if (surfaceView != null) surfaceView.setAlpha(0f);
        removeExperimentalUpscaler();
        h264SurfaceActive = false;
        if (cursorOverlay != null) cursorOverlay.invalidate();

        DecodedViewerFrame previousFrame = displayedFrame;
        displayedFrame = null;
        frameWidth = 0;
        frameHeight = 0;
        viewport.geometry(0, 0, 0, 0);
        if (previousFrame != null) {
            previousFrame.recycle();
        }
    }

    private void showH264Surface(
        ViewerConnectionOwner owner,
        int width,
        int height) {
        if (!running.get() ||
            surfaceView == null ||
            !isCurrentConnectionOwner(owner) || owner.presentation.encoding() != RemoteDeskProtocol.FRAME_ENCODING_H264_ANNEX_B) {
            return;
        }

        AndroidExperimentalUpscaler upscaler = experimentalUpscaler;
        if (upscaler != null && !upscaler.matchesSourceSize(width, height)) {
            frameWidth = width; frameHeight = height;
            owner.displayGeometryReady = false;
            owner.h264FirstFramePresented.set(false);
            updateH264SurfaceLayout();
            replaceExperimentalUpscaler();
            return;
        }
        imageView.setImageDrawable(null);
        imageView.setVisibility(View.GONE);
        DecodedViewerFrame previousFrame = displayedFrame;
        displayedFrame = null;
        if (previousFrame != null) {
            previousFrame.recycle();
        }
        frameWidth = width;
        frameHeight = height;
        owner.displayGeometryReady = true;
        updateH264SurfaceLayout();
        surfaceView.setVisibility(View.VISIBLE);
        surfaceView.setAlpha(experimentalUpscaler == null ? 1.0f : 0f);
        if (experimentalUpscaler != null) experimentalUpscaler.setAlpha(1f);
        h264SurfaceActive = true;
    }

    private void queueH264SurfaceUpdate(
        ViewerConnectionOwner owner,
        int width,
        int height) {
        if (width <= 0 || height <= 0 || !isCurrentConnectionOwner(owner)) {
            return;
        }

        owner.pendingH264Dimensions.set(width, height);
        owner.h264UiVersion.incrementAndGet();
        if (owner.h264UiUpdateQueued.compareAndSet(false, true)) {
            runOnUiThread(() -> displayPendingH264Surface(owner));
        }
    }

    private void displayPendingH264Surface(ViewerConnectionOwner owner) {
        if (!isCurrentConnectionOwner(owner)) {
            owner.h264UiUpdateQueued.set(false);
            return;
        }
        long displayedVersion = owner.h264UiVersion.get();
        AndroidViewerH264Dimensions.Snapshot dimensions =
            owner.pendingH264Dimensions.snapshot();
        if (dimensions.isValid()) {
            showH264Surface(owner, dimensions.width, dimensions.height);
        }
        owner.h264UiUpdateQueued.set(false);
        if (displayedVersion != owner.h264UiVersion.get() &&
            owner.h264UiUpdateQueued.compareAndSet(false, true)) {
            runOnUiThread(() -> displayPendingH264Surface(owner));
        }
    }

    private void updateH264SurfaceLayout() {
        if (videoLayer == null || viewerFrame == null || frameWidth <= 0 || frameHeight <= 0) return;
        ViewerConnectionOwner owner = connectionOwner;
        if (surfaceView != null && owner != null &&
            owner.presentation.encoding() == RemoteDeskProtocol.FRAME_ENCODING_H264_ANNEX_B &&
            AndroidViewerScalePolicy.shouldResizeSurfaceBuffer(
                surfaceBufferWidth, surfaceBufferHeight, frameWidth, frameHeight)) {
            // Keep decoder output independent of the fitted View dimensions.
            // Only a new source resolution changes the buffer; zoom, keyboard
            // and window resizing are compositor transforms, not new buffers.
            // All callers run on the SurfaceView's UI thread.
            surfaceView.getHolder().setFixedSize(frameWidth, frameHeight);
            surfaceBufferWidth = frameWidth;
            surfaceBufferHeight = frameHeight;
        }
        boolean newFrameSize = viewport.frameWidth != frameWidth || viewport.frameHeight != frameHeight;
        if (newFrameSize) releaseViewerGesture();
        viewport.geometry(viewerFrame.getWidth(), viewerFrame.getHeight(), frameWidth, frameHeight);
        if (newFrameSize) gestures.centerCursor();
        if (chrome.keyboardOpen) viewport.reveal(gestures.cursorX, gestures.cursorY);
        int width = AndroidViewerScalePolicy.scaledWidth(frameWidth, viewport.baseScale());
        int height = AndroidViewerScalePolicy.scaledHeight(frameHeight, viewport.baseScale());
        FrameLayout.LayoutParams params = (FrameLayout.LayoutParams) videoLayer.getLayoutParams();
        if (params.width != width || params.height != height) {
            params.width = width; params.height = height; videoLayer.setLayoutParams(params);
        }
        refreshInteraction();
    }

    private void attachDecoderSurface(Surface surface) {
        AndroidH264SurfaceDecoder decoder = h264Decoder;
        if (decoder != null) {
            AndroidExperimentalUpscaler upscaler = experimentalUpscaler;
            decoder.setOutputSurface(upscaler == null ? surface : upscaler.decoderSurface());
        }
    }

    private void attachCurrentDecoderSurface() {
        if (surfaceView == null) {
            return;
        }

        Surface surface = surfaceView.getHolder().getSurface();
        attachDecoderSurface(surface != null && surface.isValid() ? surface : null);
    }

    private List<AndroidH264DecoderDiagnostics.DecoderCandidate>
        inspectH264DecoderCandidates() {
        try {
            List<AndroidH264DecoderDiagnostics.DecoderCandidate> candidates =
                AndroidH264DecoderDiagnostics.h264DecoderCandidates();
            AndroidSessionLog.info(
                "Android viewer H.264 decoder candidates: " + candidates.size() + ".");
            return candidates;
        } catch (RuntimeException ex) {
            AndroidSessionLog.error(
                "Android viewer H.264 decoder enumeration failed; advertising JPEG only.",
                ex);
            return Collections.emptyList();
        }
    }

    private void requestVideoKeyFrame(long generation, String reason) {
        ViewerConnectionOwner owner = connectionOwner;
        if (owner == null || owner.generation != generation ||
            !running.get() || !owner.keyFrameRequestQueued.compareAndSet(false, true)) {
            return;
        }

        AndroidSessionLog.info("Android viewer requests an H.264 recovery frame: " + reason + ".");
        try {
            owner.controlExecutor.execute(() -> {
                try {
                    sendControlMessage(owner, RemoteDeskTransport.encodeVideoKeyFrameRequest());
                } catch (IOException | GeneralSecurityException ex) {
                    if (running.get()) {
                        AndroidSessionLog.error(
                            "Android viewer key-frame request failed.",
                            ex);
                    }
                } finally {
                    owner.keyFrameRequestQueued.set(false);
                }
            });
        } catch (RuntimeException ex) {
            owner.keyFrameRequestQueued.set(false);
            if (running.get()) {
                AndroidSessionLog.error(
                    "Android viewer key-frame request could not be scheduled.",
                    ex);
            }
        }
    }

    private void requestJpegFallback(long generation, String reason) {
        ViewerConnectionOwner owner = connectionOwner;
        if (owner == null || owner.generation != generation ||
            !running.get() || !owner.jpegFallbackQueued.compareAndSet(false, true)) {
            return;
        }

        AndroidSessionLog.info(
            "Android viewer requests JPEG compatibility fallback: " + reason);
        try {
            owner.controlExecutor.execute(() -> {
                try {
                    if (!sendControlMessageIfCurrent(
                            owner,
                            RemoteDeskTransport.encodeViewerInfo(
                                RemoteDeskProtocol.VIDEO_CODEC_JPEG))) {
                        return;
                    }
                    updateStatus(owner, "H.264 解码不可用，已回退 JPEG");
                } catch (IOException | GeneralSecurityException ex) {
                    if (running.get()) {
                        AndroidSessionLog.error(
                            "Android viewer JPEG fallback request failed.",
                            ex);
                    }
                    closeOwnerAfterJpegFallbackFailure(owner, generation);
                }
            });
        } catch (RuntimeException ex) {
            if (running.get()) {
                AndroidSessionLog.error(
                    "Android viewer JPEG fallback could not be scheduled.",
                    ex);
            }
            closeOwnerAfterJpegFallbackFailure(owner, generation);
        }
    }

    private void closeOwnerAfterJpegFallbackFailure(
        ViewerConnectionOwner owner,
        long requestedGeneration) {
        if (shouldCloseOwnerAfterJpegFallbackFailure(
                requestedGeneration,
                owner == null ? 0L : owner.generation,
                owner != null && isCurrentConnectionOwner(owner))) {
            // This is a one-shot compatibility transition. If its reliable
            // control write fails, close only the same live generation and let
            // the existing bounded reconnect policy establish a clean session.
            closeConnectionOwner(owner);
        }
    }

    static boolean shouldCloseOwnerAfterJpegFallbackFailure(
        long requestedGeneration,
        long ownerGeneration,
        boolean ownerIsCurrent) {
        return requestedGeneration != 0L &&
            requestedGeneration == ownerGeneration &&
            ownerIsCurrent;
    }

    private void sendControlMessage(ViewerConnectionOwner owner, byte[] payload)
        throws IOException, GeneralSecurityException {
        sendControlMessageIfCurrent(owner, payload);
    }

    private boolean sendControlMessageIfCurrent(
        ViewerConnectionOwner owner,
        byte[] payload) throws IOException, GeneralSecurityException {
        if (!running.get() || !isCurrentConnectionOwner(owner)) {
            return false;
        }

        RemoteDeskTransport.writeMessage(
            owner.output,
            RemoteDeskProtocol.MESSAGE_CONTROL,
            payload,
            owner.session,
            owner.writeLock);
        return true;
    }

    private void closeH264Decoder() {
        AndroidH264SurfaceDecoder decoder;
        synchronized (this) {
            decoder = h264Decoder;
            h264Decoder = null;
        }
        if (decoder != null) {
            decoder.close();
        }
    }

    static int[] mapViewPointToFrame(
        int viewWidth,
        int viewHeight,
        int frameWidth,
        int frameHeight,
        float viewX,
        float viewY) {
        return mapViewPointToFrame(
            viewWidth,
            viewHeight,
            frameWidth,
            frameHeight,
            viewX,
            viewY,
            true);
    }

    static int[] mapViewPointToFrame(
        int viewWidth,
        int viewHeight,
        int frameWidth,
        int frameHeight,
        float viewX,
        float viewY,
        boolean allowUpscaling) {
        if (viewWidth <= 0 || viewHeight <= 0 || frameWidth <= 0 || frameHeight <= 0) {
            return new int[] { 0, 0 };
        }

        float scale = AndroidViewerScalePolicy.fitScale(
            viewWidth,
            viewHeight,
            frameWidth,
            frameHeight,
            allowUpscaling);
        float displayedWidth = frameWidth * scale;
        float displayedHeight = frameHeight * scale;
        float offsetX = (viewWidth - displayedWidth) / 2.0f;
        float offsetY = (viewHeight - displayedHeight) / 2.0f;
        int x = Math.round((viewX - offsetX) / scale);
        int y = Math.round((viewY - offsetY) / scale);
        return new int[] {
            clamp(x, 0, frameWidth - 1),
            clamp(y, 0, frameHeight - 1)
        };
    }

    static int[] mapViewPointToFrameIfInside(
        int viewWidth,
        int viewHeight,
        int frameWidth,
        int frameHeight,
        float viewX,
        float viewY) {
        return mapViewPointToFrameIfInside(
            viewWidth,
            viewHeight,
            frameWidth,
            frameHeight,
            viewX,
            viewY,
            true);
    }

    static int[] mapViewPointToFrameIfInside(
        int viewWidth,
        int viewHeight,
        int frameWidth,
        int frameHeight,
        float viewX,
        float viewY,
        boolean allowUpscaling) {
        if (viewWidth <= 0 || viewHeight <= 0 || frameWidth <= 0 || frameHeight <= 0 ||
            Float.isNaN(viewX) || Float.isNaN(viewY)) {
            return null;
        }

        float scale = AndroidViewerScalePolicy.fitScale(
            viewWidth,
            viewHeight,
            frameWidth,
            frameHeight,
            allowUpscaling);
        float displayedWidth = frameWidth * scale;
        float displayedHeight = frameHeight * scale;
        float offsetX = (viewWidth - displayedWidth) / 2.0f;
        float offsetY = (viewHeight - displayedHeight) / 2.0f;
        if (viewX < offsetX || viewX > offsetX + displayedWidth ||
            viewY < offsetY || viewY > offsetY + displayedHeight) {
            return null;
        }
        return mapViewPointToFrame(
            viewWidth,
            viewHeight,
            frameWidth,
            frameHeight,
            viewX,
            viewY,
            allowUpscaling);
    }

    private static int clamp(int value, int min, int max) {
        return Math.max(min, Math.min(max, value));
    }

    static void configureViewerSocket(Socket viewerSocket) {
        try {
            viewerSocket.setTcpNoDelay(true);
        } catch (IOException | RuntimeException ignored) {
        }

        try {
            viewerSocket.setKeepAlive(true);
        } catch (IOException | RuntimeException ignored) {
        }

        try {
            viewerSocket.setReceiveBufferSize(AndroidVideoStreamSettings.VIEWER_RECEIVE_BUFFER_BYTES);
        } catch (IOException | RuntimeException ignored) {
        }
    }

    private void acquireViewerWifiLock() {
        if (viewerWifiLock != null && viewerWifiLock.isHeld()) {
            return;
        }

        try {
            WifiManager wifiManager =
                (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
            if (wifiManager == null) {
                return;
            }

            viewerWifiLock = wifiManager.createWifiLock(
                RemoteDeskForegroundService.getStreamingWifiLockMode(),
                "RemoteDeskViewer");
            viewerWifiLock.setReferenceCounted(false);
            viewerWifiLock.acquire();
        } catch (RuntimeException ignored) {
            viewerWifiLock = null;
        }
    }

    private void releaseViewerWifiLock() {
        WifiManager.WifiLock activeLock = viewerWifiLock;
        viewerWifiLock = null;
        if (activeLock == null) {
            return;
        }

        try {
            if (activeLock.isHeld()) {
                activeLock.release();
            }
        } catch (RuntimeException ignored) {
        }
    }

    private static void preferDisplayThreadPriority() {
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_DISPLAY);
        } catch (RuntimeException ignored) {
        }
    }

    private void startHeartbeat(ViewerConnectionOwner owner) {
        owner.pingFuture = owner.heartbeatExecutor.scheduleWithFixedDelay(
            () -> sendHeartbeatPing(owner),
            1,
            1,
            TimeUnit.SECONDS);
        owner.watchdogFuture = owner.heartbeatExecutor.scheduleWithFixedDelay(
            () -> runHeartbeatWatchdog(owner),
            1,
            1,
            TimeUnit.SECONDS);
    }

    private void sendHeartbeatPing(ViewerConnectionOwner owner) {
        if (!running.get() || !isCurrentConnectionOwner(owner)) {
            return;
        }

        long now = System.nanoTime();
        long lastPing = owner.lastPingNanos.get();
        if (!AndroidViewerHeartbeat.shouldSendPing(now, lastPing) ||
            !owner.lastPingNanos.compareAndSet(lastPing, now)) {
            return;
        }

        try {
            RemoteDeskTransport.writeMessage(
                owner.output,
                RemoteDeskProtocol.MESSAGE_PING,
                new byte[0],
                owner.session,
                owner.writeLock);
        } catch (Exception ex) {
            if (isCurrentConnectionOwner(owner)) {
                AndroidSessionLog.error("Android viewer heartbeat send failed.", ex);
                closeConnectionOwner(owner);
            }
        }
    }

    private void runHeartbeatWatchdog(ViewerConnectionOwner owner) {
        if (!running.get() || !isCurrentConnectionOwner(owner)) {
            return;
        }

        long now = System.nanoTime();
        AndroidH264SurfaceDecoder decoder = owner.decoder;
        if (decoder != null && decoder.rejectUnpresentedCandidateIfTimedOut(now)) {
            updateStatus(owner, "H.264 首帧超时，正在切换兼容解码器…");
        }
        if (AndroidViewerHeartbeat.hasDeviceInfoTimedOut(
                now,
                owner.connectedAtNanos,
                owner.deviceInfoReceived.get())) {
            AndroidSessionLog.info(
                "Android viewer did not receive DeviceInfo within 5 seconds; reconnecting.");
            closeConnectionOwner(owner);
            return;
        }

        if (owner.fileLiveness.hasInboundTimedOut(now, owner.lastInboundNanos.get())) {
            // Large secure-desktop JPEGs may take longer than a heartbeat on
            // a slow relay. Partial ciphertext grants only bounded grace; it
            // does not reset lastInboundNanos or bypass message authentication.
            if (!owner.receiveProgress.isMakingProgress(now, AndroidViewerHeartbeat.INBOUND_TIMEOUT_NANOS)) {
                AndroidSessionLog.info(
                    "Android viewer authenticated TCP inbound deadline expired; reconnecting.");
                closeConnectionOwner(owner);
                return;
            }
            if (!owner.slowReceiveReported) {
                AndroidSessionLog.info("Android viewer is receiving a large message; bounded receive grace active.");
                updateStatus(owner, "画面或数据包仍在接收，等待传输完成…");
                owner.slowReceiveReported = true;
            }
        } else {
            owner.slowReceiveReported = false;
        }

        updateViewerHealth(owner, now);
    }

    private void updateViewerHealth(ViewerConnectionOwner owner, long nowNanos) {
        if (!isCurrentConnectionOwner(owner)) {
            return;
        }
        AndroidLowLatencyVideoTransport.Viewer udp = owner.lowLatencyVideo;
        AndroidViewerHealthTracker.Snapshot snapshot = owner.healthTracker.snapshot(
            nowNanos,
            udp != null && udp.isVideoActive(),
            udp != null && udp.isUdpMouseActive(),
            canSendRemoteInput(owner));
        String text = AndroidViewerHealthFormatter.format(snapshot);
        if (relayOptions != null) text = text.replace("路由 TCP", "路由 公网中转 TLS/TCP");
        final String healthText = text;
        runOnUiThread(() -> {
            if (!isCurrentConnectionOwner(owner) ||
                healthText.contentEquals(healthView.getText())) {
                return;
            }
            healthView.setText(healthText);
            toolbar.post(this::updateViewerToolbarLayout);
        });
    }

    private void updateHealthViewingMode(
        ViewerConnectionOwner owner,
        boolean inputControlAvailable) {
        String text = inputControlAvailable
            ? "可控制 · 正在统计画面健康状态"
            : "仅观看 · 正在统计画面健康状态";
        runOnUiThread(() -> {
            if (!isCurrentConnectionOwner(owner)) {
                return;
            }
            healthView.setText(text);
            toolbar.post(this::updateViewerToolbarLayout);
        });
    }

    private void updateStatus(String text) {
        runOnUiThread(() -> {
            if (sessionEnded || isFinishing() || isDestroyed()) return;
            if (connectionOwner == null && (viewerFullscreen || chrome.keyboardOpen))
                setViewerFullscreen(false);
            statusView.setText(text);
            AndroidUiTheme.styleViewerStatusIndicator(this, connectionIndicator, text);
            toolbar.post(this::updateViewerToolbarLayout);
        });
    }

    private void updateTerminalStatus(String text, boolean connectedBefore) {
        // Only terminal return paths use this. Normal reconnection and active
        // owner telemetry retain their existing status/health update paths.
        runOnUiThread(() -> {
            if (sessionEnded || isFinishing() || isDestroyed() || connectionOwner != null) return;
            sessionEnded = true;
            running.set(false);
            clipboardForeground = false;
            privacyHandler.removeCallbacks(privacyPoll);
            if (localClipboard != null) {
                localClipboard.removePrimaryClipChangedListener(clipboardChanged);
                localClipboard = null;
            }
            unregisterDefaultNetworkCallback();
            releaseViewerWifiLock();
            setViewerFullscreen(false);
            rootLayout.setBackgroundColor(AndroidUiTheme.BACKGROUND);
            AndroidDisplay.configureEdgeToEdge(this, true);
            statusView.setText(text);
            healthView.setText(AndroidViewerStatusText.terminalConnectionDetail(connectedBefore));
            viewerFrame.setKeepScreenOn(false);
            viewerFrame.setVisibility(View.GONE);
            toolbar.setVisibility(View.GONE);
            chrome.dock.setVisibility(View.GONE);
            android.widget.ScrollView endPage = new android.widget.ScrollView(this);
            endPage.setFillViewport(true);
            endPage.setBackgroundColor(AndroidUiTheme.BACKGROUND);
            LinearLayout body = new LinearLayout(this);
            body.setOrientation(LinearLayout.VERTICAL);
            body.setGravity(Gravity.CENTER);
            body.setPadding(dp(20), dp(16), dp(20), dp(16));
            TextView reason = AndroidUiTheme.createSectionTitle(this, text);
            reason.setGravity(Gravity.CENTER);
            body.addView(reason);
            Button back = new Button(this);
            back.setText("返回设备列表");
            AndroidUiTheme.styleButton(this, back, AndroidUiTheme.ButtonRole.PRIMARY);
            back.setOnClickListener(v -> leaveViewer());
            LinearLayout.LayoutParams action = new LinearLayout.LayoutParams(-2, -2);
            action.topMargin = dp(16);
            body.addView(back, action);
            endPage.addView(body);
            endPage.setOnApplyWindowInsetsListener((v, insets) -> {
                v.setPadding(0, AndroidDisplay.safeInsets(insets, true).top, 0, 0);
                return insets;
            });
            rootLayout.addView(endPage, new FrameLayout.LayoutParams(-1, -1));
            endPage.requestApplyInsets();
        });
    }

    private void updateStatus(ViewerConnectionOwner owner, String text) {
        runOnUiThread(() -> {
            if (!isCurrentConnectionOwner(owner)) {
                return;
            }
            statusView.setText(text);
            AndroidUiTheme.styleViewerStatusIndicator(this, connectionIndicator, text);
            toolbar.post(this::updateViewerToolbarLayout);
        });
    }

    private synchronized void publishConnectionOwner(ViewerConnectionOwner owner) throws IOException {
        if (!running.get()) throw new IOException("连接已取消。");
        connectionOwner = owner;
        pendingConnectionSocket = null;
        h264Decoder = owner.decoder;
        resetViewerPresentation(owner);
    }

    private synchronized boolean isCurrentConnectionOwner(ViewerConnectionOwner owner) {
        return owner != null && connectionOwner == owner && !owner.closed.get();
    }

    private void closeConnectionOwner(ViewerConnectionOwner owner) {
        boolean onUi = getMainLooper().getThread() == Thread.currentThread();
        boolean started = AndroidViewerClosePolicy.close(owner, onUi ? this::scheduleTeardown : Runnable::run);
        if (!started && !onUi) awaitOwnerTeardown(owner);
    }

    private boolean signalConnectionOwnerClose(ViewerConnectionOwner owner) {
        if (!owner.closed.compareAndSet(false, true)) {
            return false;
        }
        runOnUiThread(() -> {
            if (owner.fileDialog != null) owner.fileDialog.dismiss();
            if (filePickerOwner == owner && !isFinishing() && !isDestroyed()) {
                finishActivity(PICK_TRANSFER_FILE);
                finishActivity(PICK_ACCOUNT_PACKAGE);
            }
        });
        return true;
    }

    private void teardownConnectionOwner(ViewerConnectionOwner owner) {
        owner.teardownThread = Thread.currentThread();

        try {
            // Closing the owner mailbox is immediate. An already-running
            // BitmapFactory call may finish later, so all published results
            // remain fenced by the exact owner identity and generation.
            owner.receipts.close();
            owner.jpegDecodeMailbox.close();
            owner.inputQueue.close();
            cancelFuture(owner.pingFuture);
            cancelFuture(owner.watchdogFuture);

            synchronized (this) {
                if (connectionOwner == owner) {
                    connectionOwner = null;
                    if (h264Decoder == owner.decoder) {
                        h264Decoder = null;
                    }
                }
            }
            resetViewerPresentation(owner);

            owner.inputExecutor.shutdownNow();
            owner.controlExecutor.shutdownNow();
            owner.clipboardExecutor.shutdownNow();
            owner.privacyExecutor.shutdownNow();
            AndroidFileUploadQueue<android.net.Uri> batch = owner.fileBatch;
            AndroidFileSender sender = owner.fileSender;
            if (batch != null) batch.cancel();
            if (sender != null) sender.cancel();
            owner.fileExecutor.shutdownNow();
            owner.heartbeatExecutor.shutdownNow();
            if (owner.decoder != null) {
                owner.decoder.close();
            }

            AndroidLowLatencyVideoTransport.Viewer udp = owner.lowLatencyVideo;
            owner.lowLatencyVideo = null;
            if (udp != null) {
                udp.close();
            }
        } finally {
            owner.teardownThread = null;
            owner.teardownComplete.countDown();
        }
    }

    private static void awaitOwnerTeardown(ViewerConnectionOwner owner) {
        if (owner.teardownThread == Thread.currentThread()) {
            return;
        }
        try {
            owner.teardownComplete.await(5, TimeUnit.SECONDS);
        } catch (InterruptedException ex) {
            Thread.currentThread().interrupt();
        }
    }

    private void resetViewerPresentation(ViewerConnectionOwner owner) {
        runOnUiThread(() -> {
            if (isFinishing() || isDestroyed()) return;
            ViewerConnectionOwner current = connectionOwner;
            if (current == null || current == owner) {
                releaseViewerGesture();
                gestureOwner = null;
                captureTargets = new RemoteDeskTransport.CaptureTarget[0];
                selectedTargetId = "";
                chrome.phoneNavigation("");
                updateInputControls(null);
                chrome.screenSelection(false);
                owner.displayGeometryReady = false;
                clearDisplayedFrame();
                if (healthView != null) {
                    healthView.setText(AndroidViewerHealthFormatter.format(null));
                }
                if (surfaceView != null) {
                    surfaceView.setVisibility(
                        AndroidTouchInputPolicy.hiddenVideoSurfaceVisibility());
                    surfaceView.setAlpha(AndroidTouchInputPolicy.hiddenVideoSurfaceAlpha());
                }
                h264SurfaceActive = false;
            }
        });
    }

    private static void cancelFuture(ScheduledFuture<?> future) {
        if (future != null) {
            future.cancel(true);
        }
    }

    private long nextConnectionGeneration() {
        return nextConnectionGeneration.updateAndGet(
            current -> current == Long.MAX_VALUE ? 1L : current + 1L);
    }

    private boolean sleepWhileRunning(
        long delayMillis,
        long attemptNetworkGeneration) {
        long deadline = SystemClock.elapsedRealtime() + delayMillis;
        while (running.get()) {
            if (networkGeneration.getGeneration() != attemptNetworkGeneration) {
                return true;
            }
            long remaining = deadline - SystemClock.elapsedRealtime();
            if (remaining <= 0) {
                return true;
            }
            try {
                synchronized (reconnectSignal) {
                    if (networkGeneration.getGeneration() ==
                            attemptNetworkGeneration &&
                        running.get()) {
                        reconnectSignal.wait(Math.min(remaining, 100L));
                    }
                }
            } catch (InterruptedException ex) {
                Thread.currentThread().interrupt();
                return false;
            }
        }
        return false;
    }

    private static String formatRetryDelay(long delayMillis) {
        return delayMillis < 1_000L
            ? delayMillis + " 毫秒"
            : String.format(java.util.Locale.ROOT, "%.1f 秒", delayMillis / 1_000d);
    }

    private static boolean isReliablePointerInput(int kind) {
        return kind == RemoteDeskProtocol.INPUT_MOUSE_DOWN ||
            kind == RemoteDeskProtocol.INPUT_MOUSE_UP ||
            kind == RemoteDeskProtocol.INPUT_MOUSE_WHEEL;
    }

    private boolean offerUdpMouseMove(
        ViewerConnectionOwner owner,
        AndroidViewerInputQueue.Command command) {
        if (!AndroidViewerInputCapabilityPolicy.isCurrentCommand(
                canSendRemoteInput(owner),
                command.inputCapabilityGeneration,
                owner.inputCapabilityGeneration.get())) {
            return false;
        }
        AndroidLowLatencyVideoTransport.Viewer udp = owner.lowLatencyVideo;
        if (udp == null || !udp.isUdpMouseActive()) {
            return false;
        }
        try {
            return udp.offerMouseMove(RemoteDeskTransport.encodeInput(
                command.kind,
                command.button,
                command.x,
                command.y,
                command.data), () -> isCurrentConnectionOwner(owner) && AndroidViewerInputCapabilityPolicy.isCurrentCommand(
                    canSendRemoteInput(owner), command.inputCapabilityGeneration, owner.inputCapabilityGeneration.get()));
        } catch (IOException ex) {
            return false;
        }
    }

    private void discardPendingUdpMouseMove(ViewerConnectionOwner owner) {
        AndroidLowLatencyVideoTransport.Viewer udp = owner.lowLatencyVideo;
        if (udp != null) {
            udp.discardPendingMouseMove();
        }
    }

    private void startLowLatencyVideo(
        ViewerConnectionOwner owner,
        LowLatencyVideoProtocol.Offer offer) {
        if (!isCurrentConnectionOwner(owner) || owner.lowLatencyVideo != null) {
            return;
        }
        try {
            int localCapabilities = owner.lastAdvertisedViewerCapabilities.get();
            int negotiatedCapabilities = localCapabilities & owner.remoteCapabilities.get();
            int features = LowLatencyVideoProtocol.negotiatedFeatures(
                localCapabilities,
                owner.remoteCapabilities.get());
            if ((negotiatedCapabilities &
                    RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_VIDEO) == 0 ||
                (negotiatedCapabilities &
                    RemoteDeskProtocol.CAPABILITY_UDP_VIDEO_CONGESTION_FEEDBACK) == 0) {
                return;
            }
            InetAddress peerAddress =
                ((InetSocketAddress) owner.socket.getRemoteSocketAddress()).getAddress();
            AndroidLowLatencyVideoTransport.Viewer transport =
                new AndroidLowLatencyVideoTransport.Viewer(
                    peerAddress,
                    offer,
                    features,
                    payload -> {
                        sendControlMessage(owner, payload);
                        return isCurrentConnectionOwner(owner);
                    },
                    reason -> {
                        AndroidSessionLog.error(reason, new IOException(reason));
                        closeConnectionOwner(owner);
                    },
                    (frameKind, payload) -> handleUdpVideoFrame(
                        owner,
                        frameKind,
                        payload),
                    (sequence, elapsedNanos) -> recordMouseAckLatency(
                        owner,
                        sequence,
                        elapsedNanos));
            synchronized (this) {
                if (!isCurrentConnectionOwner(owner) || owner.lowLatencyVideo != null) {
                    transport.close();
                    return;
                }
                owner.lowLatencyVideo = transport;
            }
        } catch (Exception ex) {
            AndroidSessionLog.error(
                "Low-latency UDP viewer setup failed; continuing on TCP.",
                ex);
        }
    }

    private void handleUdpVideoFrame(
        ViewerConnectionOwner owner,
        int frameKind,
        byte[] payload) {
        if (!isCurrentConnectionOwner(owner)) {
            return;
        }
        try {
            RemoteDeskTransport.FrameMessage frame =
                frameKind == RemoteDeskProtocol.MESSAGE_FRAME
                    ? RemoteDeskTransport.decodeFrame(payload)
                    : RemoteDeskTransport.decodeVideoFrame(payload);
            long presentation = recordReceivedViewerFrame(owner, frame);
            if (frame.encoding == RemoteDeskProtocol.FRAME_ENCODING_JPEG) {
                offerJpegFrame(owner, frame, presentation);
                return;
            }
            AndroidH264SurfaceDecoder decoder = owner.decoder;
            if (decoder == null) {
                requestUdpVideoFallback(owner);
                return;
            }
            owner.pendingH264Dimensions.set(frame.width, frame.height);
            prepareH264Surface(owner, frame, presentation);
            decoder.offer(frame);
        } catch (Exception ex) {
            AndroidSessionLog.error("UDP video frame decode failed.", ex);
            requestUdpVideoFallback(owner);
        }
    }

    static int relayViewerCapabilities(int capabilities) {
        return capabilities & ~(RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_VIDEO |
            RemoteDeskProtocol.CAPABILITY_UDP_VIDEO_CONGESTION_FEEDBACK |
            RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_VIDEO_XOR_FEC |
            RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_MOUSE_INPUT |
            RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_MOUSE_INPUT_APPLIED_ACK |
            RemoteDeskProtocol.CAPABILITY_AUTHENTICATED_UDP_HEARTBEAT);
    }

    static int advertisedViewerCapabilities(
        List<AndroidH264DecoderDiagnostics.DecoderCandidate> decoderCandidates) {
        return AndroidH264DecoderPolicy.advertisedViewerCapabilities(decoderCandidates) |
            RemoteDeskProtocol.CAPABILITY_RELIABLE_VIDEO_FEEDBACK |
            RemoteDeskProtocol.CAPABILITY_FILE_CHECKSUM |
            RemoteDeskProtocol.CAPABILITY_FILE_TRANSFER_CANCEL |
            RemoteDeskProtocol.CAPABILITY_FILE_TRANSFER_RECEIPT |
            RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_VIDEO |
            RemoteDeskProtocol.CAPABILITY_UDP_VIDEO_CONGESTION_FEEDBACK |
            RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_VIDEO_XOR_FEC |
            RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_MOUSE_INPUT |
            RemoteDeskProtocol.CAPABILITY_LOW_LATENCY_UDP_MOUSE_INPUT_APPLIED_ACK |
            RemoteDeskProtocol.CAPABILITY_AUTHENTICATED_UDP_HEARTBEAT |
            RemoteDeskProtocol.CAPABILITY_HIGH_QUALITY_JPEG;
    }

    private void requestUdpVideoFallback(ViewerConnectionOwner owner) {
        AndroidLowLatencyVideoTransport.Viewer udp = owner.lowLatencyVideo;
        if (udp != null && udp.isVideoActive()) {
            udp.requestVideoFallback(
                RemoteDeskProtocol.LOW_LATENCY_FALLBACK_PRESERVE_UDP_INPUT);
        }
    }

    private void recordMouseAckLatency(
        ViewerConnectionOwner owner,
        long sequence,
        long elapsedNanos) {
        if (!isCurrentConnectionOwner(owner)) {
            return;
        }
        AndroidMouseAckLatencyTracker.Snapshot snapshot =
            owner.mouseAckLatencyTracker.record(sequence, elapsedNanos);
        owner.healthTracker.recordMouseAck(
            snapshot.smoothedLatencyMicros,
            snapshot.sampleCount);
        if (snapshot.shouldLog) {
            realtimeLogSink.offer(
                "UDP mouse applied-ACK latency: latest=" +
                    snapshot.latestLatencyMicros + " us, smoothed=" +
                    snapshot.smoothedLatencyMicros + " us, samples=" +
                    snapshot.sampleCount + ".");
        }
    }

    private String trimExtra(String name) {
        String value = getIntent().getStringExtra(name);
        return value == null ? "" : value.trim();
    }

    private void closeSocketFromUi() {
        // Capture the dial or the published owner atomically. The connection
        // worker can be blocked in a handshake, so never queue closure there.
        Socket pending;
        ViewerConnectionOwner owner;
        synchronized (this) {
            pending = pendingConnectionSocket;
            pendingConnectionSocket = null;
            owner = connectionOwner;
        }
        AndroidRelay.closeAsync(pending, this::scheduleTeardown);
        if (owner != null) closeConnectionOwner(owner);
    }

    private void scheduleTeardown(Runnable work) {
        try {
            ownerTeardownExecutor.execute(work);
        } catch (java.util.concurrent.RejectedExecutionException ex) {
            AndroidRelay.thread("ViewerTeardown", work).start();
        }
    }

    private final class ViewerConnectionOwner implements AndroidViewerClosePolicy.Owner {
        @Override public boolean signalClose() { return signalConnectionOwnerClose(this); }
        @Override public Socket socket() { return socket; }
        @Override public void teardown() { teardownConnectionOwner(this); }

        boolean identityRequested;
        String remoteMachineName = "";
        String remotePlatform = "";
        final AndroidViewerClipboard clipboard = new AndroidViewerClipboard();
        final ExecutorService clipboardExecutor = Executors.newSingleThreadExecutor();
        final ExecutorService fileExecutor = Executors.newSingleThreadExecutor();
        android.app.AlertDialog fileDialog; // Only accessed on the UI thread for this connection.
        android.app.AlertDialog fileProgress;
        String fileResult;
        final AtomicBoolean fileBusy = new AtomicBoolean();
        volatile AndroidFileSender fileSender;
        volatile AndroidFileUploadQueue<android.net.Uri> fileBatch;
        final AndroidFileTransferLiveness fileLiveness = new AndroidFileTransferLiveness();
        final AndroidFileReceiveLocation fileLocation = new AndroidFileReceiveLocation();
        final AndroidPrivacyScreen privacyScreen = new AndroidPrivacyScreen();
        final ExecutorService privacyExecutor = new ThreadPoolExecutor(3, 3, 0L, TimeUnit.MILLISECONDS, new ArrayBlockingQueue<>(3));
        final AndroidPrivacyScreen.Controls privacyControls = new AndroidPrivacyScreen.Controls();
        final Object privacyWriteLock = new Object();
        final long generation;
        final Socket socket;
        final java.io.OutputStream output;
        final RemoteDeskTransport.SecureSession session;
        final AndroidH264SurfaceDecoder decoder;
        final int automaticVideoCodecs;
        final long connectedAtNanos;
        final AndroidViewerInputQueue inputQueue =
            new AndroidViewerInputQueue(AndroidVideoStreamSettings.VIEWER_INPUT_QUEUE_LIMIT);
        final Object writeLock = new Object();
        final AndroidViewerPressedInput pressedInput = new AndroidViewerPressedInput();
        final Object inputRoutingLock = new Object();
        final ExecutorService inputExecutor = Executors.newSingleThreadExecutor();
        final ExecutorService controlExecutor = Executors.newSingleThreadExecutor();
        final AndroidReliableVideoFeedback videoFeedback = new AndroidReliableVideoFeedback();
        // Cumulative receipts supersede unsent ones. Reuse this session's
        // control worker, with no per-frame thread or unbounded queue.
        final LatestWorkerMailbox<VideoReceipt> receipts = new LatestWorkerMailbox<>(controlExecutor,
            value -> sendVideoReceipt(this, value), ignored -> { }, error -> failVideoReceipt(this, error));
        final ScheduledExecutorService heartbeatExecutor =
            Executors.newScheduledThreadPool(2);
        final AtomicBoolean closed = new AtomicBoolean();
        final AtomicBoolean deviceInfoReceived = new AtomicBoolean();
        final AtomicBoolean keyFrameRequestQueued = new AtomicBoolean();
        final AtomicBoolean jpegFallbackQueued = new AtomicBoolean();
        final AtomicBoolean h264UiUpdateQueued = new AtomicBoolean();
        final AtomicLong h264UiVersion = new AtomicLong();
        final AndroidViewerH264Dimensions pendingH264Dimensions =
            new AndroidViewerH264Dimensions();
        final AtomicLong lastInboundNanos;
        final AndroidMessageReceiveProgress receiveProgress = new AndroidMessageReceiveProgress();
        boolean slowReceiveReported; // Owned by the watchdog; never shared with a new connection.
        final AtomicLong lastPingNanos;
        final AtomicLong mouseRouteGeneration = new AtomicLong();
        final AtomicLong inputCapabilityGeneration = new AtomicLong();
        final AndroidTouchInputPolicy.ReliablePointerGate pointerGate = new AndroidTouchInputPolicy.ReliablePointerGate();
        final AndroidTouchInputPolicy.MoveThrottle moveThrottle = new AndroidTouchInputPolicy.MoveThrottle();
        final AtomicInteger lastAdvertisedViewerCapabilities = new AtomicInteger();
        final AtomicInteger remoteCapabilities = new AtomicInteger();
        final AtomicBoolean h264FirstFramePresented = new AtomicBoolean();
        final AtomicBoolean jpegFirstFramePresented = new AtomicBoolean();
        final AndroidMouseAckLatencyTracker mouseAckLatencyTracker =
            new AndroidMouseAckLatencyTracker();
        final AndroidViewerHealthTracker healthTracker =
            new AndroidViewerHealthTracker();
        final AndroidViewerPresentationEpoch presentation = new AndroidViewerPresentationEpoch();
        final AtomicLong h264PreparedVersion = new AtomicLong(-1);
        final LatestWorkerMailbox<JpegDecodeRequest>
            jpegDecodeMailbox = new LatestWorkerMailbox<>(
                jpegDecodeExecutor,
                frame -> decodeJpegFrame(this, frame),
                ignored -> {
                },
                failure -> AndroidSessionLog.error(
                    "Android JPEG decode worker failed; dropping the frame.",
                    failure));
        final CountDownLatch teardownComplete = new CountDownLatch(1);
        volatile ScheduledFuture<?> pingFuture;
        volatile ScheduledFuture<?> watchdogFuture;
        volatile AndroidLowLatencyVideoTransport.Viewer lowLatencyVideo;
        volatile AndroidH264DecoderDiagnostics.DecoderCandidate activeH264Candidate;
        volatile Thread teardownThread;
        boolean udpMouseRouteObserved;
        volatile boolean displayGeometryReady;
        long uiInputCapabilityGeneration = -1L; // UI thread only, per connection

        ViewerConnectionOwner(
            long generation,
            Socket socket,
            RemoteDeskTransport.SecureSession session,
            AndroidH264SurfaceDecoder decoder,
            int automaticVideoCodecs,
            long connectedAtNanos) throws IOException {
            this.generation = generation;
            this.socket = socket;
            output = AndroidSocketOutput.open(socket);
            this.session = session;
            this.decoder = decoder;
            this.automaticVideoCodecs = automaticVideoCodecs;
            this.connectedAtNanos = connectedAtNanos;
            healthTracker.start(connectedAtNanos);
            lastInboundNanos = new AtomicLong(connectedAtNanos);
            lastPingNanos = new AtomicLong(connectedAtNanos);
        }
    }

    private static final class ViewerAttemptResult {
        final ViewerConnectionOwner owner;
        final Throwable failure;
        final long connectedDurationNanos;

        ViewerAttemptResult(
            ViewerConnectionOwner owner,
            Throwable failure,
            long connectedDurationNanos) {
            this.owner = owner;
            this.failure = failure;
            this.connectedDurationNanos = connectedDurationNanos;
        }
    }

    private static final class JpegDecodeRequest {
        final RemoteDeskTransport.FrameMessage frame;
        final long presentation;
        JpegDecodeRequest(RemoteDeskTransport.FrameMessage frame, long presentation) {
            this.frame = frame; this.presentation = presentation;
        }
    }

    private static final class DecodedViewerFrame {
        long presentation;
        final long generation;
        final int width;
        final int height;
        final Bitmap bitmap;

        DecodedViewerFrame(long generation, int width, int height, Bitmap bitmap) {
            this.generation = generation;
            this.width = width;
            this.height = height;
            this.bitmap = bitmap;
        }

        void recycle() {
            if (!bitmap.isRecycled()) {
                bitmap.recycle();
            }
        }
    }

    private final class ViewerH264DecoderListener
        implements AndroidH264SurfaceDecoder.Listener {
        private final long generation;

        ViewerH264DecoderListener(long generation) {
            this.generation = generation;
        }

        @Override
        public void onRecoveryFrameNeeded(String reason) {
            requestVideoKeyFrame(generation, reason);
        }

        @Override
        public void onDecoderStarted(
            AndroidH264DecoderDiagnostics.DecoderCandidate candidate) {
            ViewerConnectionOwner owner = connectionOwner;
            if (owner == null || owner.generation != generation ||
                !isCurrentConnectionOwner(owner) || owner.presentation.encoding() != RemoteDeskProtocol.FRAME_ENCODING_H264_ANNEX_B) {
                return;
            }
            AndroidViewerH264Dimensions.Snapshot dimensions =
                owner.pendingH264Dimensions.snapshot();
            owner.activeH264Candidate = candidate;
            owner.h264FirstFramePresented.set(false);
            owner.healthTracker.markPresentationTelemetryUnavailable();
            owner.healthTracker.setVideoFormat(
                candidate.hardwareAccelerated && !candidate.softwareOnly
                    ? AndroidViewerHealthTracker.Codec.H264_HARDWARE
                    : AndroidViewerHealthTracker.Codec.H264_COMPATIBILITY,
                dimensions.width,
                dimensions.height);
            if (!candidate.hardwareAccelerated || candidate.softwareOnly) {
                int previous = owner.lastAdvertisedViewerCapabilities.get();
                int downgraded = previous &
                    ~RemoteDeskProtocol.CAPABILITY_HIGH_FRAME_RATE_H264;
                if (downgraded != previous &&
                    owner.lastAdvertisedViewerCapabilities.compareAndSet(
                        previous,
                        downgraded)) {
                    try {
                        owner.controlExecutor.execute(() -> {
                            try {
                                sendControlMessage(
                                    owner,
                                    RemoteDeskTransport.encodeViewerCapabilities(downgraded));
                                AndroidSessionLog.info(
                                    "Android viewer selected a compatibility H.264 decoder; " +
                                    "withdrawing the 60 FPS capability.");
                            } catch (IOException | GeneralSecurityException ex) {
                                if (isCurrentConnectionOwner(owner)) {
                                    AndroidSessionLog.error(
                                        "Android viewer capability downgrade failed.",
                                        ex);
                                    closeConnectionOwner(owner);
                                }
                            }
                        });
                    } catch (RuntimeException ignored) {
                        // Owner teardown raced the decoder callback.
                    }
                }
            }
            updateStatus(
                owner,
                candidate.hardwareAccelerated && !candidate.softwareOnly
                    ? "H.264 硬件解码器已启动，正在验证首帧…"
                    : "H.264 兼容解码器已启动，正在验证首帧…");
        }

        @Override
        public void onFrameRendered() {
            if (experimentalUpscaler != null) return;
            confirmFirstFrame(true);
        }

        @Override
        public void onSurfaceBufferAvailable() {
            if (experimentalUpscaler != null) return;
            confirmFirstFrame(false);
        }

        private void confirmFirstFrame(boolean measuredPresentation) {
            ViewerConnectionOwner owner = connectionOwner;
            if (owner == null || owner.generation != generation ||
                !isCurrentConnectionOwner(owner) || owner.presentation.encoding() != RemoteDeskProtocol.FRAME_ENCODING_H264_ANNEX_B) {
                return;
            }
            if (measuredPresentation) {
                owner.healthTracker.recordPresentedFrame();
            }
            AndroidViewerH264Dimensions.Snapshot dimensions =
                owner.pendingH264Dimensions.snapshot();
            if (!dimensions.isValid() ||
                !owner.h264FirstFramePresented.compareAndSet(false, true)) {
                return;
            }

            queueH264SurfaceUpdate(owner, dimensions.width, dimensions.height);
            AndroidH264DecoderDiagnostics.DecoderCandidate candidate =
                owner.activeH264Candidate;
            updateStatus(
                owner,
                candidate != null &&
                    candidate.hardwareAccelerated &&
                    !candidate.softwareOnly
                    ? "H.264 Surface 硬件解码已启用"
                    : "H.264 Surface 兼容解码已启用");
        }

        @Override
        public void onDecoderUnavailable(String reason) {
            ViewerConnectionOwner owner = connectionOwner;
            AndroidExperimentalUpscaler upscaler = experimentalUpscaler;
            if (upscaler != null && owner != null && owner.generation == generation) {
                fallbackExperimentalUpscaling(owner, upscaler, reason);
                return;
            }
            requestJpegFallback(generation, reason);
        }
    }

    private final class RemoteTouchFrameLayout extends FrameLayout {
        RemoteTouchFrameLayout() {
            super(RemoteDeskViewerActivity.this);
        }

        @Override
        public boolean performClick() {
            super.performClick();
            return true;
        }
    }
}
