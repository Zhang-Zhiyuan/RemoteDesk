using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RemoteDesk;

public sealed partial class MainForm : Form
{
    private static readonly TimeSpan ExitWatchdogTimeout = TimeSpan.FromSeconds(6);
    private const int MaxRecentRemoteDevices = 20;
    private const int MaxDiscoveryProbeTargets = MaxRecentRemoteDevices + 1;
    private const int MaxClipboardFilePasteCount = 32;
    private const int WmDisplayChange = 0x007E;
    private const int WmSettingChange = 0x001A;
    private const long SpiSetWorkArea = 0x002F;
    private const string DefaultAccessPassword = "";
    private static readonly Color AppBackColor = Color.FromArgb(243, 246, 251);
    private static readonly Color SurfaceBackColor = Color.White;
    private static readonly Color SurfaceMutedColor = Color.FromArgb(248, 250, 252);
    private static readonly Color PanelBorderColor = Color.FromArgb(219, 228, 239);
    private static readonly Color TextColor = Color.FromArgb(15, 23, 42);
    private static readonly Color MutedTextColor = Color.FromArgb(100, 116, 139);
    private static readonly Color PrimaryColor = Color.FromArgb(37, 99, 235);
    private static readonly Color PrimarySoftColor = Color.FromArgb(239, 246, 255);
    private static readonly Color DangerColor = Color.FromArgb(220, 38, 38);
    private static readonly Color SuccessBackColor = Color.FromArgb(220, 252, 231);
    private static readonly Color SuccessTextColor = Color.FromArgb(22, 101, 52);
    private static readonly Color NeutralBadgeBackColor = Color.FromArgb(226, 232, 240);
    private static readonly Color NeutralBadgeTextColor = Color.FromArgb(71, 85, 105);

    private readonly AppSettingsService _settingsService = new();
    private readonly RemoteDeskSettings _settings;
    private readonly RemoteHostServer _hostServer = new();
    private RemoteControlNoticeManager? _remoteControlNotices;
    private readonly RemoteViewerClient _viewerClient = new();
    private readonly RelayHostConnector _relayHostConnector;
    private readonly WindowsRelayNetworkOptimizer _relayNetworkOptimizer = new();
    private readonly RelayProvisioner _relayProvisioner = new();
    private readonly CancellationTokenSource _relayOperationCancellation = new();
    private long _relayConfigurationGeneration;
    private readonly System.Windows.Forms.Timer _relayRefreshTimer = new()
    {
        Interval = 10_000
    };
    private readonly NetworkDiscoveryResponder _presenceResponder = new();
    private readonly WindowsDiagnosticLog _diagnosticLog;
    private readonly bool _layoutPreview;
    private readonly object _presenceLock = new();
    private readonly object _viewerReconnectLock = new();
    private readonly object _viewerTelemetryLock = new();
    private readonly ViewerReconnectQualification
        _viewerReconnectQualification = new();
    private readonly ToolTip _toolTip = new()
    {
        AutoPopDelay = 12000,
        InitialDelay = 350,
        ReshowDelay = 100,
        ShowAlways = true
    };

    private TabControl _tabs = null!;
    private SettingsSaveNotice _settingsSaveNotice = null!;
    private string? _lastSettingsSaveError;
    private TextBox _localIpsBox = null!;
    private NumericUpDown _hostPortBox = null!;
    private TextBox _hostPasswordBox = null!;
    private CheckBox _startWithWindowsBox = null!;
    private CheckBox _autoStartHostBox = null!;
    private CheckBox _keepAwakeOnAcBox = null!;
    private readonly WindowsHostPower _hostPower = new(WindowsRemoteSessionPowerRequest.TryKeepHostAwake);
    private HostPowerState? _hostPowerState;
    private CheckBox _minimizeToTrayBox = null!;
    private CheckBox _allowRemoteStartBox = null!;
    private ComboBox _captureTargetBox = null!;
    private ComboBox _captureScaleBox = null!;
    private NumericUpDown _hostFpsBox = null!;
    private TrackBar _jpegQualityTrack = null!;
    private Label _jpegQualityLabel = null!;
    private CheckBox _adaptiveQualityBox = null!;
    private Button _hostToggleButton = null!;
    private Button _restartAsAdministratorButton = null!;
    private Button _persistentStartupButton = null!;
    private Button _secureDesktopButton = null!;
    private Label _hostStatusLabel = null!;
    private TextBox _hostLogBox = null!;

    private TextBox _viewerHostBox = null!;
    private NumericUpDown _viewerPortBox = null!;
    private TextBox _viewerPasswordBox = null!;
    private ComboBox _discoveredHostsBox = null!;
    private ComboBox _viewerCaptureTargetBox = null!;
    private Button _discoverHostsButton = null!;
    private Button _diagnoseConnectionButton = null!;
    private Button _sendClipboardButton = null!;
    private Button _readClipboardButton = null!;
    private Button _sendFileButton = null!;
    private Button _sendAccountPackageButton = null!;
    private Button _pasteFilesButton = null!;
    private Button _pullRemoteFilesButton = null!;
    private Button _openReceivedFilesButton = null!;
    private Button _remoteUpdateButton = null!;
    private Button _viewerToggleButton = null!;
    private Label _viewerStatusLabel = null!;
    private ProgressBar _remoteFilePullProgressBar = null!;
    private ListBox _discoveredHostsList = null!;
    private Button _editSavedDeviceRemarkButton = null!;
    private Button _deleteSavedDeviceButton = null!;
    private ContextMenuStrip _savedDeviceMenu = null!;
    private ToolStripMenuItem _editSavedDeviceRemarkMenuItem = null!;
    private ToolStripMenuItem _deleteSavedDeviceMenuItem = null!;
    private TabPage _relayPage = null!;
    private Label _relayServerSummaryLabel = null!;
    private Button _relaySettingsToggle = null!;
    private TableLayoutPanel _relaySettings = null!;
    private bool _relaySettingsExpanded;
    private bool? _relayWasConfigured;
    private CheckBox _relayRegisterHostBox = null!;
    private CheckBox _relayOptimizeNetworkBox = null!;
    private Label _relayRouteStatusLabel = null!;
    private TextBox _relayViewerPasswordBox = null!;
    private Button _relayConfigureButton = null!;
    private Button _relayLoginButton = null!;
    private Button _relayRefreshButton = null!;
    private Button _relayConnectButton = null!;
    private ListView _relayDevicesList = null!;
    private Label _relayStatusLabel = null!;
    private ContextMenuStrip _viewerStatusMenu = null!;
    private NotifyIcon _notifyIcon = null!;
    private ContextMenuStrip _trayMenu = null!;
    private ToolStripMenuItem _trayHostToggleItem = null!;
    private RemoteViewerWindow? _viewerWindow;
    private RemoteViewerWindow? _viewerTelemetryWindow;
    private ViewerRenderTelemetryReport? _lastViewerRenderTelemetry;
    private long _lastAcceptedViewerConnectionGeneration = long.MinValue;
    private long _lastViewerTelemetryIntentGeneration = long.MinValue;
    private long _lastViewerTelemetryConnectionGeneration = long.MinValue;
    private bool _viewerTelemetryFinalized;
    private RemoteDeviceDescriptor? _lastConnectedDeviceInfo;
    private RemoteDeviceCapabilities _connectedViewerCapabilities = DefaultViewerCapabilities;

    private bool _updatingViewerCaptureTargets;
    private bool _updatingDiscoveredHosts;
    private bool _pendingViewerCaptureTargetRestore;
    private IReadOnlyList<DiscoveredHost> _lastDiscoveredHosts = Array.Empty<DiscoveredHost>();
    private CancellationTokenSource? _discoveryScanCancellation;
    private int _presencePort = Protocol.DefaultPort;
    private string _presenceCaptureTarget = string.Empty;
    private string _presencePassword = string.Empty;
    private bool _presenceAllowRemoteStart;
    private bool _applyingSettings;
    private bool _allowExit;
    private readonly bool _startMinimizedToTray;
    private readonly bool _resumeHostAfterUpdate;
    private readonly long _applicationStartedAt;
    private bool _isClosing;
    private bool _pastingClipboardFilesFromMain;
    private bool _pullingRemoteFilesFromMain;
    private bool _viewerActionInProgress;
    private bool _viewerActionDisconnecting;
    private bool _relayOperationInProgress;
    private bool _relayRefreshInProgress;
    private ViewerReconnectIntent? _viewerReconnectIntent;
    private Task? _viewerReconnectTask;
    private bool _viewerReconnectRequested;
    private bool _viewerReconnectConnecting;
    private long _nextViewerReconnectGeneration;
    private PendingViewerConnection? _pendingViewerConnection;
    private long _remoteUpdateRestartExpectedUntil;
    private RemoteFilePullStatusStage _remoteFilePullStatusStage;
    private int _exitWatchdogStarted;
    private bool _responsiveLayoutReady;
    private int _appliedDpi;
    private int _responsiveRefreshPending;
    private string _responsiveScreenDeviceName = string.Empty;
    private Rectangle _responsiveScreenWorkingArea = Rectangle.Empty;

    private sealed class ViewerReconnectIntent : IDisposable
    {
        public ViewerReconnectIntent(
            long generation,
            ViewerConnectionSnapshot connection)
        {
            Generation = generation;
            Connection = connection;
            Cancellation = new CancellationTokenSource();
        }

        public long Generation { get; }

        public ViewerConnectionSnapshot Connection { get; }

        public CancellationTokenSource Cancellation { get; }

        public int FailedAttemptCount { get; set; }

        public long QualifiedConnectionGeneration { get; set; } =
            long.MinValue;

        public bool QualifiedConnectionCountsAsReconnectAttempt
        {
            get;
            set;
        }

        public bool QualifiedConnectionStable { get; set; }

        public long NextReconnectAttemptOrdinal { get; set; }

        public long ActiveReconnectAttemptOrdinal { get; set; }

        public long QualifiedReconnectAttemptOrdinal { get; set; }

        public long LastFailedReconnectAttemptOrdinal { get; set; }

        public void Dispose()
        {
            Cancellation.Dispose();
        }
    }

    private sealed class PendingViewerConnection
    {
        public PendingViewerConnection(
            ViewerConnectionSnapshot connection)
        {
            Connection = connection;
        }

        public ViewerConnectionSnapshot Connection { get; }
    }

    public MainForm(
        bool startMinimizedToTray = false,
        bool resumeHostAfterUpdate = false,
        long applicationStartedAt = 0)
        : this(startMinimizedToTray, resumeHostAfterUpdate, applicationStartedAt, null, null)
    {
    }

    // In-process diagnostics use the actual controls on a private desktop,
    // without loading/saving user settings or starting any app services.
    internal MainForm(RemoteDeskSettings previewSettings, string diagnosticDirectory)
        : this(false, false, 0, previewSettings, diagnosticDirectory)
    {
    }

    private MainForm(bool startMinimizedToTray, bool resumeHostAfterUpdate, long applicationStartedAt,
        RemoteDeskSettings? previewSettings, string? diagnosticDirectory)
    {
        _layoutPreview = previewSettings is not null;
        _diagnosticLog = _layoutPreview ? new WindowsDiagnosticLog(diagnosticDirectory!) : WindowsDiagnosticLog.CreateDefault();
        _applicationStartedAt =
            applicationStartedAt > 0
                ? applicationStartedAt
                : Stopwatch.GetTimestamp();
        long phaseStartedAt = Stopwatch.GetTimestamp();
        _startMinimizedToTray = startMinimizedToTray;
        _resumeHostAfterUpdate = resumeHostAfterUpdate;
        _settings = previewSettings ?? _settingsService.Load();
        _relayHostConnector = new RelayHostConnector(prepareConnection: (options, token) =>
            _relayNetworkOptimizer.OptimizeAsync(options, _settings.Relay.OptimizeNetworkRoute, token),
            sshOptionsProvider: () => Volatile.Read(ref _sshHostOptions));
        _relayHostConnector.UpdateOffered += (options, ticket, token) =>
            OnUi(() => _ = HandleFleetOfferAsync(options, ticket, token));
        _relayHostConnector.Registered += FleetUpdate.SignalRelayReady;
        _relayHostConnector.Registered += () => OnUi(() =>
        {
            if (_relayRegisterHostBox.Checked && Volatile.Read(ref _sshHostOptions).IsAvailable)
                _ = PrepareHostSshAsync();
        });
        _settings.Relay.DeviceId = RemoteDeviceIdentity.Normalize(_settings.Relay.DeviceId) ?? Guid.NewGuid().ToString("D");
        RemoteDeviceIdentity.LocalId = _settings.Relay.DeviceId;
        long settingsLoadedAt = Stopwatch.GetTimestamp();
        SuspendLayout();
        Text = "RemoteDesk";
        LoadWindowIcon();
        MinimumSize = Size.Empty;
        Size = new Size(1120, 720);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        BackColor = AppBackColor;
        Font = new Font("Microsoft YaHei UI", 9.25F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(ResponsiveWindowLayout.DesignDpi, ResponsiveWindowLayout.DesignDpi);
        DoubleBuffered = true;

        BuildInterface();
        ApplyDpiMetrics(GetInitialSystemDpi());
        long interfaceBuiltAt = Stopwatch.GetTimestamp();
        ConfigureToolTips();
        _hostServer.RemoteControlChanged += () =>
        {
            Interlocked.Increment(ref _sshAccessEpoch);
            OnUi(UpdateRemoteControlNotice);
        };
        if (_layoutPreview)
        {
            ResumeLayout(performLayout: true);
            return;
        }
        InitializeTray();
        _hostServer.ReviewSshPairing = ReviewWindowsPairingAsync;
        WireEvents();
        long chromeConfiguredAt = Stopwatch.GetTimestamp();
        RefreshLocalIps();
        long localIpsRefreshedAt = Stopwatch.GetTimestamp();
        RefreshCaptureTargets();
        long captureTargetsRefreshedAt = Stopwatch.GetTimestamp();
        ApplySettings();
        long settingsAppliedAt = Stopwatch.GetTimestamp();
        UpdateDiscoveryPresence();
        StartPresenceResponder();
        InitializeDeviceRefresh();
        FormClosing += MainForm_FormClosing;
        long servicesStartedAt = Stopwatch.GetTimestamp();
        ResumeLayout(performLayout: false);
        PerformLayout();
        long constructionCompletedAt = Stopwatch.GetTimestamp();
        _diagnosticLog.Append(
            "PERF",
            "主窗口构造耗时 " +
            $"{ElapsedMilliseconds(phaseStartedAt, constructionCompletedAt):F1}ms" +
            "（配置 " +
            $"{ElapsedMilliseconds(phaseStartedAt, settingsLoadedAt):F1}，" +
            "界面 " +
            $"{ElapsedMilliseconds(settingsLoadedAt, interfaceBuiltAt):F1}，" +
            "控件配置 " +
            $"{ElapsedMilliseconds(interfaceBuiltAt, chromeConfiguredAt):F1}，" +
            "本机 IP " +
            $"{ElapsedMilliseconds(chromeConfiguredAt, localIpsRefreshedAt):F1}，" +
            "屏幕枚举 " +
            $"{ElapsedMilliseconds(localIpsRefreshedAt, captureTargetsRefreshedAt):F1}，" +
            "应用配置 " +
            $"{ElapsedMilliseconds(captureTargetsRefreshedAt, settingsAppliedAt):F1}，" +
            "后台服务 " +
            $"{ElapsedMilliseconds(settingsAppliedAt, servicesStartedAt):F1}，" +
            "首次布局 " +
            $"{ElapsedMilliseconds(servicesStartedAt, constructionCompletedAt):F1}ms）。");
        Shown += async (_, _) =>
        {
            _diagnosticLog.Append(
                "PERF",
                "应用窗口已可交互，启动总耗时 " +
                $"{ElapsedMilliseconds(_applicationStartedAt, Stopwatch.GetTimestamp()):F1}ms。");
            if (_startMinimizedToTray && _settings.App.MinimizeToTray)
            {
                HideToTray(showTip: false);
            }

            await StartHostAutomaticallyAsync(
                _resumeHostAfterUpdate);
            await ApplyRelayHostRegistrationAsync();
            await RecoverLockScreenAfterUpdateAsync();
            await MigrateLegacyStartupAsync();
            if (_hostServer.IsRunning) _ = CleanRetiredPackagesAsync();
            await DiscoverHostsAsync(silent: true);
            await RefreshRelayDevicesAsync(silent: true);
            _relayRefreshTimer.Start();
        };
    }

    private static double ElapsedMilliseconds(
        long startedAt,
        long completedAt) =>
        Stopwatch.GetElapsedTime(
                startedAt,
                completedAt)
            .TotalMilliseconds;

    private static int GetInitialSystemDpi()
    {
        try
        {
            uint dpi = GetDpiForSystem();
            return dpi is >= 48 and <= 768
                ? checked((int)dpi)
                : ResponsiveWindowLayout.DesignDpi;
        }
        catch (Exception ex)
            when (ex is DllNotFoundException or
                EntryPointNotFoundException)
        {
            return ResponsiveWindowLayout.DesignDpi;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    private void LoadWindowIcon()
    {
        try
        {
            Icon? associatedIcon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (associatedIcon is not null)
            {
                Icon = associatedIcon;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or System.ComponentModel.Win32Exception)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hostPower.Dispose();
        if (disposing && _layoutPreview)
        {
            _isClosing = true;
            TryShutdown(() => _relayOperationCancellation.Cancel());
            CloseSshTerminals();
            CloseViewerWindowFromDisconnect();
            _remoteControlNotices?.Dispose();
            _presenceResponder.Dispose();
            _hostServer.Dispose();
            _viewerClient.Dispose();
            _relayHostConnector.Dispose();
            _relayNetworkOptimizer.Dispose();
            _relayOperationCancellation.Dispose();
            _relayRefreshTimer.Dispose();
            _toolTip.Dispose();
            _savedDeviceMenu?.Dispose();
            _viewerStatusMenu?.Dispose();
            _diagnosticLog.Dispose();
            base.Dispose(disposing);
            return;
        }
        if (disposing)
        {
            _isClosing = true;
            TryShutdown(CloseSshTerminals);
            TryShutdown(() => _remoteControlNotices?.Dispose());
            TryShutdown(() => CancelViewerReconnectIntent());
            TryShutdown(CancelDiscoveryScan);
            TryShutdown(() => _relayOperationCancellation.Cancel());
            TryShutdown(() => _relayRefreshTimer.Stop());
            TryShutdown(SaveSettingsFromUi);
            TryShutdown(() => _notifyIcon.Visible = false);
            TryShutdown(() => _presenceResponder.Dispose());
            TryShutdown(CloseViewerWindowFromDisconnect);
            TryShutdown(() => _relayHostConnector
                .StopAsync().GetAwaiter().GetResult());
            TryShutdown(() => _hostServer.Dispose());
            TryShutdown(() => _relayHostConnector.Dispose());
            TryShutdown(() => _viewerClient.Dispose());
            TryShutdown(() => _relayNetworkOptimizer.Dispose());
            TryShutdown(_diagnosticLog.Flush);
            TryShutdown(() => _savedDeviceMenu.Dispose());
            TryShutdown(() => _secureDesktopButton.ContextMenuStrip?.Dispose());
            TryShutdown(() => _viewerStatusMenu.Dispose());
            TryShutdown(() => _toolTip.Dispose());
            TryShutdown(() => _notifyIcon.Dispose());
            TryShutdown(() => _trayMenu.Dispose());
            TryShutdown(() => _relayRefreshTimer.Dispose());
            TryShutdown(() => _relayOperationCancellation.Dispose());
        }

        base.Dispose(disposing);
    }

    protected override void OnResize(EventArgs args)
    {
        base.OnResize(args);
        if (!_isClosing &&
            _notifyIcon is not null &&
            WindowState == FormWindowState.Minimized &&
            _minimizeToTrayBox is not null &&
            _minimizeToTrayBox.Checked)
        {
            BeginInvoke((Action)(() => HideToTray(showTip: false)));
        }
    }

    protected override void OnHandleCreated(EventArgs args)
    {
        long startedAt = Stopwatch.GetTimestamp();
        base.OnHandleCreated(args);
        WindowsAppInstance.AllowActivation(Handle);
        _diagnosticLog.Append(
            "PERF",
            "主窗口句柄创建耗时 " +
            $"{ElapsedMilliseconds(startedAt, Stopwatch.GetTimestamp()):F1}ms。");
    }

    protected override void OnLoad(EventArgs args)
    {
        long startedAt = Stopwatch.GetTimestamp();
        base.OnLoad(args);
        long baseLoadedAt = Stopwatch.GetTimestamp();
        long dpiAppliedAt;
        long boundsAppliedAt;
        SuspendLayout();
        _tabs.SuspendLayout();
        try
        {
            ApplyDpiMetrics(DeviceDpi);
            dpiAppliedAt = Stopwatch.GetTimestamp();
            ResponsiveWindowLayout.ApplyTo(
                this,
                logicalPreferredSize: new Size(1120, 720),
                logicalMinimumSize: new Size(640, 440),
                applyPreferredBounds: true);
            boundsAppliedAt = Stopwatch.GetTimestamp();
        }
        finally
        {
            _tabs.ResumeLayout(performLayout: false);
            ResumeLayout(performLayout: false);
        }

        _responsiveLayoutReady = true;
        RememberResponsiveScreen();
        _diagnosticLog.Append(
            "PERF",
            "主窗口首次加载耗时 " +
            $"{ElapsedMilliseconds(startedAt, Stopwatch.GetTimestamp()):F1}ms" +
            "（基类/自动缩放 " +
            $"{ElapsedMilliseconds(startedAt, baseLoadedAt):F1}，" +
            "DPI 控件 " +
            $"{ElapsedMilliseconds(baseLoadedAt, dpiAppliedAt):F1}，" +
            "窗口边界 " +
            $"{ElapsedMilliseconds(dpiAppliedAt, boundsAppliedAt):F1}ms）。");
    }

    protected override void OnDpiChanged(DpiChangedEventArgs args)
    {
        base.OnDpiChanged(args);
        ApplyDpiMetrics(args.DeviceDpiNew);
        ResponsiveWindowLayout.ApplyTo(
            this,
            logicalPreferredSize: new Size(1120, 720),
            logicalMinimumSize: new Size(640, 440),
            applyPreferredBounds: false,
            suggestedBounds: args.SuggestedRectangle);
        RememberResponsiveScreen();
    }

    protected override void OnLocationChanged(EventArgs args)
    {
        base.OnLocationChanged(args);
        if (_responsiveLayoutReady && !_isClosing && WindowState == FormWindowState.Normal)
        {
            RefreshResponsiveMinimumSizeIfScreenChanged();
        }
    }

    protected override void OnResizeEnd(EventArgs args)
    {
        base.OnResizeEnd(args);
        RefreshResponsiveWindowBounds();
    }

    protected override void WndProc(ref Message message)
    {
        const int WmNcDestroy = 0x0082;
        if (message.Msg == WmNcDestroy) WindowsAppInstance.RemoveActivation(message.HWnd);
        if (WindowsAppInstance.ActivateMessage != 0 && (uint)message.Msg == WindowsAppInstance.ActivateMessage && !_isClosing)
        {
            if (IsHandleCreated) BeginInvoke((Action)ShowFromTray);
            return;
        }
        base.WndProc(ref message);
        const int wmPowerBroadcast = 0x0218, powerChanged = 0x000A, resumeAutomatic = 0x0012;
        if (message.Msg == wmPowerBroadcast && !_isClosing && !_layoutPreview && _responsiveLayoutReady &&
            message.WParam.ToInt64() is powerChanged or resumeAutomatic)
        {
            bool resumed = message.WParam.ToInt64() == resumeAutomatic;
            RefreshHostPower(resumed);
            if (resumed) _relayHostConnector.NotifySystemResumed();
        }
        bool workAreaChanged = message.Msg == WmSettingChange &&
            message.WParam.ToInt64() == SpiSetWorkArea;
        if (!_responsiveLayoutReady || _isClosing ||
            (message.Msg != WmDisplayChange && !workAreaChanged))
        {
            return;
        }

        QueueResponsiveWindowRefresh();
    }

    private void QueueResponsiveWindowRefresh()
    {
        if (!IsHandleCreated || Interlocked.Exchange(ref _responsiveRefreshPending, 1) != 0)
        {
            return;
        }

        try
        {
            BeginInvoke((Action)(() =>
            {
                Interlocked.Exchange(ref _responsiveRefreshPending, 0);
                RefreshResponsiveWindowBounds();
                UpdateRemoteControlNotice();
            }));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            Interlocked.Exchange(ref _responsiveRefreshPending, 0);
        }
    }

    private void RefreshResponsiveMinimumSizeIfScreenChanged()
    {
        Screen screen = Screen.FromControl(this);
        if (string.Equals(_responsiveScreenDeviceName, screen.DeviceName, StringComparison.Ordinal) &&
            _responsiveScreenWorkingArea == screen.WorkingArea)
        {
            return;
        }

        ResponsiveWindowLayout.ApplyMinimumSizeTo(this, new Size(640, 440));
        RememberResponsiveScreen(screen);
    }

    private void RememberResponsiveScreen(Screen? screen = null)
    {
        Screen current = screen ?? Screen.FromControl(this);
        _responsiveScreenDeviceName = current.DeviceName;
        _responsiveScreenWorkingArea = current.WorkingArea;
    }

    private void RefreshResponsiveWindowBounds()
    {
        if (!_responsiveLayoutReady || _isClosing || IsDisposed)
        {
            return;
        }

        ResponsiveWindowLayout.ApplyTo(
            this,
            logicalPreferredSize: new Size(1120, 720),
            logicalMinimumSize: new Size(640, 440),
            applyPreferredBounds: false);
        RememberResponsiveScreen();
    }

    private void BuildInterface()
    {
        long phaseStartedAt = Stopwatch.GetTimestamp();
        _tabs = CreateTabs();
        long tabsCreatedAt = Stopwatch.GetTimestamp();
        TabPage hostPage = BuildHostPage();
        long hostPageBuiltAt = Stopwatch.GetTimestamp();
        TabPage viewerPage = BuildViewerPage();
        long viewerPageBuiltAt = Stopwatch.GetTimestamp();
        _relayPage = BuildRelayPage();
        _tabs.TabPages.Add(hostPage);
        _tabs.TabPages.Add(viewerPage);
        _tabs.TabPages.Add(_relayPage);

        var shell = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = AppBackColor,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _settingsSaveNotice = new SettingsSaveNotice();
        _settingsSaveNotice.RetryRequested += (_, _) =>
        {
            SaveSettingsFromUi();
            if (!_settingsSaveNotice.HasPendingChanges && !_isClosing && !IsDisposed)
            {
                SetViewerStatus("设置已成功保存。", SuccessTextColor);
                if (_tabs.SelectedTab == _relayPage)
                {
                    SetRelayStatus("本机中继配置已成功保存。", SuccessTextColor);
                }
            }
        };
        shell.Controls.Add(CreateAppHeader(), 0, 0);
        shell.Controls.Add(_settingsSaveNotice, 0, 1);
        shell.Controls.Add(_tabs, 0, 2);
        Controls.Add(shell);
        long shellBuiltAt = Stopwatch.GetTimestamp();
        _diagnosticLog.Append(
            "PERF",
            "界面创建分段：标签 " +
            $"{ElapsedMilliseconds(phaseStartedAt, tabsCreatedAt):F1}，" +
            "被控页 " +
            $"{ElapsedMilliseconds(tabsCreatedAt, hostPageBuiltAt):F1}，" +
            "连接页 " +
            $"{ElapsedMilliseconds(hostPageBuiltAt, viewerPageBuiltAt):F1}，" +
            "外壳 " +
            $"{ElapsedMilliseconds(viewerPageBuiltAt, shellBuiltAt):F1}ms。");
    }

    private Control CreateAppHeader()
    {
        var header = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 56),
            ColumnCount = 4,
            RowCount = 1,
            BackColor = SurfaceBackColor,
            Padding = new Padding(20, 8, 20, 8),
            Margin = new Padding(0)
        };
        header.Paint += (_, args) =>
        {
            using var pen = new Pen(PanelBorderColor);
            args.Graphics.DrawLine(
                pen,
                0,
                Math.Max(0, header.ClientSize.Height - 1),
                header.ClientSize.Width,
                Math.Max(0, header.ClientSize.Height - 1));
        };

        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var mark = new Label
        {
            Text = "RD",
            Anchor = AnchorStyles.Left,
            Size = new Size(36, 36),
            BackColor = PrimaryColor,
            ForeColor = Color.White,
            Font = new Font(Font.FontFamily, 11F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
            Margin = new Padding(0, 0, 8, 0)
        };
        var title = new Label
        {
            Text = "RemoteDesk",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            ForeColor = TextColor,
            Font = new Font(Font.FontFamily, 15F, FontStyle.Bold),
            Margin = new Padding(0)
        };

        _sendAccountPackageButton = CreateSecondaryButton(DeveloperLogin.Action);
        _sendAccountPackageButton.Anchor = AnchorStyles.Right;
        _sendAccountPackageButton.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _sendAccountPackageButton.Margin = new Padding(8, 0, 0, 0);
        _sendAccountPackageButton.Click += async (_, _) => await DeveloperLogin.ShowAsync(this,
            _viewerClient.IsConnected ? _viewerClient : null, ShowTransferTasks);

        var codexButton = CreateCodexSessionMenuButton();
        _sendAccountPackageButton.AccessibleName = DeveloperLogin.Title;
        void FitHeader()
        {
            if (header.ClientSize.Width == 0) return;
            var account = _sendAccountPackageButton;
            int current = account.GetPreferredSize(Size.Empty).Width;
            int full = current + TextRenderer.MeasureText(DeveloperLogin.Action, account.Font).Width
                - TextRenderer.MeasureText(account.Text, account.Font).Width;
            int available = header.ClientSize.Width - header.Padding.Horizontal
                - codexButton.GetPreferredSize(Size.Empty).Width - account.Margin.Horizontal;
            int badge = mark.Width + mark.Margin.Horizontal;
            string label = available < full + badge + title.PreferredWidth ? "账号登录…" : DeveloperLogin.Action;
            if (account.Text != label) account.Text = label;
            mark.Visible = available >= badge + account.GetPreferredSize(Size.Empty).Width;
        }
        header.Controls.Add(mark, 0, 0);
        header.Controls.Add(title, 1, 0);
        header.Controls.Add(codexButton, 2, 0);
        header.Controls.Add(_sendAccountPackageButton, 3, 0);
        header.ClientSizeChanged += (_, _) => FitHeader();
        header.DpiChangedAfterParent += (_, _) => FitHeader();
        header.FontChanged += (_, _) => FitHeader();
        return header;
    }

    private TabControl CreateTabs()
    {
        var tabs = new BufferedTabControl
        {
            Dock = DockStyle.Fill,
            DrawMode = TabDrawMode.OwnerDrawFixed,
            ItemSize = new Size(150, 40),
            Padding = new Point(16, 4),
            SizeMode = TabSizeMode.Fixed
        };

        tabs.DrawItem += (_, args) =>
        {
            TabPage page = tabs.TabPages[args.Index];
            bool selected = args.Index == tabs.SelectedIndex;
            Rectangle bounds = args.Bounds;
            Color backColor = selected ? SurfaceBackColor : AppBackColor;
            Color foreColor = selected ? PrimaryColor : MutedTextColor;

            using var background = new SolidBrush(backColor);
            args.Graphics.FillRectangle(background, bounds);
            TextRenderer.DrawText(
                args.Graphics,
                page.Text,
                Font,
                bounds,
                foreColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            if (selected)
            {
                int inset = ResponsiveWindowLayout.ScaleLogical(16, tabs.DeviceDpi);
                int thickness = Math.Max(1, ResponsiveWindowLayout.ScaleLogical(2, tabs.DeviceDpi));
                using var pen = new Pen(PrimaryColor, thickness);
                args.Graphics.DrawLine(
                    pen,
                    bounds.Left + inset,
                    bounds.Bottom - thickness,
                    bounds.Right - inset,
                    bounds.Bottom - thickness);
            }
        };

        return tabs;
    }

    private TabPage BuildHostPage()
    {
        var page = CreatePage("被控端");
        var root = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(20),
            BackColor = AppBackColor
        };

        // Build the nested tables before measuring them. At this point the
        // page has neither its final viewport width nor its inherited font.
        root.SuspendLayout();
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var settingsArea = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            Margin = new Padding(0, 0, 0, 16)
        };

        settingsArea.SuspendLayout();
        settingsArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        settingsArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));

        _localIpsBox = new TextBox
        {
            ReadOnly = true,
            Dock = DockStyle.Fill,
            Multiline = true,
            WordWrap = false,
            ScrollBars = ScrollBars.Both,
            MinimumSize = new Size(0, 64),
            Height = 64,
            AccessibleName = "本机 IPv4 / IPv6 地址，可选中复制"
        };
        void SizeAddressBox()
        {
            int height = Math.Max(64, _localIpsBox.Font.Height * 2 + SystemInformation.HorizontalScrollBarHeight + 10);
            _localIpsBox.MinimumSize = new Size(0, height);
            _localIpsBox.Height = height;
        }
        _localIpsBox.FontChanged += (_, _) => SizeAddressBox();
        _localIpsBox.DpiChangedAfterParent += (_, _) => SizeAddressBox();
        SizeAddressBox();
        _hostPortBox = CreatePortInput();
        _hostPasswordBox = CreatePasswordInput();
        _hostPasswordBox.PlaceholderText = "设备密钥";
        _startWithWindowsBox = new CheckBox
        {
            Text = "开机启动应用到托盘",
            AutoSize = true
        };
        _autoStartHostBox = new CheckBox
        {
            Text = "打开应用时自动启动被控端",
            AutoSize = true,
            Checked = true
        };
        _minimizeToTrayBox = new CheckBox
        {
            Text = "关闭/最小化时收入托盘",
            AutoSize = true,
            Checked = true
        };
        _keepAwakeOnAcBox = new CheckBox
        {
            Name = "keepAwakeOnAc", Text = "接电时保持在线（允许熄屏）",
            AutoSize = true, Checked = true
        };
        SetToolTip(_keepAwakeOnAcBox, "被控端运行且接通电源时，阻止空闲自动睡眠。仍可锁屏、熄屏或手动睡眠。\n" +
            "拔掉电源、停止被控或退出后释放此请求。合盖和系统策略仍然生效。");
        _allowRemoteStartBox = new CheckBox
        {
            Text = "允许相同设备密钥远程启动被控端",
            AutoSize = true,
            Checked = false
        };
        _captureTargetBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Dock = DockStyle.Fill,
            Width = 340
        };
        _captureScaleBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 115
        };
        _captureScaleBox.Items.AddRange(
            new object[]
            {
                "100%（原生）",
                "最高 1440p",
                "75%",
                "50%"
            });
        _captureScaleBox.SelectedIndex = 0;
        _hostFpsBox = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 60,
            Value = 30,
            Width = 90
        };
        _jpegQualityTrack = new TrackBar
        {
            Minimum = 30,
            Maximum = 90,
            TickFrequency = 10,
            Value = 85,
            Width = 180
        };
        _jpegQualityLabel = CreateMutedLabel("JPEG 85");
        _adaptiveQualityBox = new CheckBox
        {
            Text = "自适应清晰 / 流畅",
            AutoSize = true,
            Checked = true
        };

        var qualityPanel = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true
        };
        qualityPanel.Controls.Add(_jpegQualityTrack);
        qualityPanel.Controls.Add(_jpegQualityLabel);

        var networkSettings = CreateSection(
            "连接",
            "端口、设备密钥与后台行为");
        networkSettings.SuspendLayout();
        AddSettingRow(networkSettings, 0, "本机 IP", _localIpsBox);
        AddSettingRow(networkSettings, 1, "监听端口", _hostPortBox);
        AddSettingRow(networkSettings, 2, "设备密钥", _hostPasswordBox);
        AddSettingRow(networkSettings, 3, "开机自启", _startWithWindowsBox);
        AddSettingRow(networkSettings, 4, "被控自启", _autoStartHostBox);
        AddSettingRow(networkSettings, 5, "电源", _keepAwakeOnAcBox);
        AddSettingRow(networkSettings, 6, "托盘驻留", _minimizeToTrayBox);
        AddSettingRow(networkSettings, 7, "远程启动", _allowRemoteStartBox);
        networkSettings.ResumeLayout(false);

        var captureSettings = CreateSection(
            "画面",
            "屏幕、帧率与传输质量");
        captureSettings.SuspendLayout();
        AddSettingRow(captureSettings, 0, "捕获屏幕", _captureTargetBox);
        AddSettingRow(captureSettings, 1, "传输缩放", _captureScaleBox);
        AddSettingRow(captureSettings, 2, "帧率", _hostFpsBox);
        // JPEG quality is retained in settings for old peers only. It does not
        // control H.264, so showing this slider was misleading.
        qualityPanel.Visible = false;
        AddSettingRow(captureSettings, 3, "自适应", _adaptiveQualityBox);
        captureSettings.Controls.Add(qualityPanel, 0, 4); // Hidden, but owned/disposed with the form.
        captureSettings.ResumeLayout(false);

        settingsArea.Controls.Add(networkSettings.Parent!, 0, 0);
        settingsArea.Controls.Add(captureSettings.Parent!, 1, 0);
        ConfigureResponsiveHostSettings(settingsArea, networkSettings.Parent!, captureSettings.Parent!);
        settingsArea.ResumeLayout(false);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(0, 0, 0, 12),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8)
        };

        _hostToggleButton = CreatePrimaryButton("启动被控端");
        bool elevated =
            WindowsProcessElevation.IsCurrentProcessElevated();
        _restartAsAdministratorButton = CreateSecondaryButton(
            elevated
                ? "已管理员运行"
                : "管理员重启");
        _restartAsAdministratorButton.Enabled = !elevated;
        _persistentStartupButton = CreateSecondaryButton("设置登录后自动可控");
        SetToolTip(_persistentStartupButton,
            "一次管理员授权：安装到受保护目录，之后登录自动以管理员运行。" +
            "不保存 Windows 密码，不关闭 UAC；取消“开机自启”可停用。");
        _persistentStartupButton.Click += async (_, _) => await InstallPersistentStartupAsync();
        _secureDesktopButton = CreateSecondaryButton("设置锁屏控制…");
        var secureDesktopMenu = new ContextMenuStrip();
        secureDesktopMenu.Items.Add("安装 / 更新锁屏控制", null, async (_, _) => await ConfigureSecureDesktopAsync(true));
        secureDesktopMenu.Items.Add("停用锁屏控制", null, async (_, _) => await ConfigureSecureDesktopAsync(false));
        _secureDesktopButton.ContextMenuStrip = secureDesktopMenu;
        _secureDesktopButton.Click += (_, _) => secureDesktopMenu.Show(_secureDesktopButton, new Point(0, _secureDesktopButton.Height));
        SetToolTip(_secureDesktopButton,
            "一次管理员安装后，可远程操作当前用户的锁屏 / 登录界面。" +
            "无密码账户直接点击登录；有密码或 PIN 的账户按 Windows 提示输入。" +
            "不保存系统密码，不代替指纹、人脸等硬件验证。首次开机尚未登录不在支持范围内。");
        SetToolTip(
            _restartAsAdministratorButton,
            elevated
                ? "当前被控端可操作普通管理员窗口；" +
                    "锁屏 / UAC 安全桌面需另行启用“锁屏控制”。"
                : "操作任务管理器等管理员窗口需要让被控端以管理员权限运行；" +
                    "点击后确认 Windows UAC；锁屏控制需另行安装辅助服务。");
        var refreshIpButton = CreateSecondaryButton("刷新 IP/屏幕");
        refreshIpButton.Click += (_, _) =>
        {
            RefreshLocalIps();
            RefreshCaptureTargets();
            UpdateDiscoveryPresence();
        };
        var minimizeToTrayButton = CreateSecondaryButton("收入托盘");
        minimizeToTrayButton.Click += (_, _) => HideToTray(showTip: true);
        var exportLogButton = CreateSecondaryButton("导出日志");
        exportLogButton.Click += (_, _) => ExportDiagnosticLog();
        _hostStatusLabel = CreateStatusBadge("未启动", NeutralBadgeBackColor, NeutralBadgeTextColor);

        actions.Controls.Add(_hostToggleButton);
        Control permissions = BuildHostPermissionsPanel();
        permissions.Visible = false;
        var permissionsButton = CreateSecondaryButton("被控权限设置…");
        permissionsButton.Name = "hostPermissionsToggle";
        permissionsButton.Click += async (_, _) =>
        {
            permissions.Visible = !permissions.Visible;
            permissionsButton.Text = permissions.Visible ? "收起权限设置" : "被控权限设置…";
            if (!_layoutPreview && permissions.Visible && _refreshPermissionStatus is not null)
                await _refreshPermissionStatus();
        };
        actions.Controls.Add(permissionsButton);
        actions.Controls.Add(CreateWindowsSshLoginButton());
        actions.Controls.Add(refreshIpButton);
        actions.Controls.Add(minimizeToTrayButton);
        actions.Controls.Add(exportLogButton);
        actions.Controls.Add(_hostStatusLabel);

        _hostLogBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(17, 24, 39),
            ForeColor = Color.FromArgb(209, 250, 229),
            Font = new Font("Consolas", 9F, FontStyle.Regular, GraphicsUnit.Point),
            Margin = new Padding(0)
        };

        var logSection = CreateSection(
            "运行日志",
            "主机状态与关键事件");
        if (logSection.Parent is TableLayoutPanel logShell)
        {
            logShell.AutoSize = false;
            logShell.Dock = DockStyle.Fill;
            logShell.MinimumSize = new Size(0, 130);
        }

        logSection.AutoSize = false;
        logSection.Dock = DockStyle.Fill;
        logSection.Controls.Add(_hostLogBox, 0, 0);
        logSection.SetColumnSpan(_hostLogBox, 2);
        logSection.RowStyles.Clear();
        logSection.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        root.RowCount = 4;
        root.RowStyles.Clear();
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(settingsArea, 0, 0);
        root.Controls.Add(actions, 0, 1);
        root.Controls.Add(permissions, 0, 2);
        root.Controls.Add(logSection.Parent!, 0, 3);
        page.Controls.Add(root);
        ResponsiveWindowLayout.ConfigureScrollablePage(page, root);
        root.ResumeLayout(false);
        return page;
    }

    private TabPage BuildViewerPage()
    {
        long phaseStartedAt = Stopwatch.GetTimestamp();
        var page = CreatePage("IP 直连");
        var root = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(20),
            BackColor = AppBackColor
        };

        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        long rootCreatedAt = Stopwatch.GetTimestamp();

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 44,
            Padding = new Padding(0),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0)
        };

        _viewerHostBox = new TextBox
        {
            Width = 180,
            PlaceholderText = "192.168.1.100"
        };
        StyleInput(_viewerHostBox);
        _viewerPortBox = CreatePortInput();
        _viewerAutoPortBox = new CheckBox { Text = "自动端口", Checked = true, AutoSize = true, Margin = new Padding(6, 12, 6, 0) };
        _viewerPasswordBox = CreatePasswordInput();
        _viewerPasswordBox.PlaceholderText = "设备密钥";
        _discoveredHostsBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 230,
            DropDownWidth = 360
        };
        StyleInput(_discoveredHostsBox);
        _viewerCaptureTargetBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 260,
            DropDownWidth = 360,
            Enabled = false
        };
        StyleInput(_viewerCaptureTargetBox);
        _discoverHostsButton = CreateSecondaryButton("查找设备");
        _diagnoseConnectionButton = CreateSecondaryButton("诊断连接");
        _diagnoseConnectionButton.MinimumSize = Size.Empty;
        _diagnoseConnectionButton.Padding = new Padding(6, 1, 6, 1);
        _diagnoseConnectionButton.Margin = new Padding(8, 0, 0, 0);
        _diagnoseConnectionButton.Anchor = AnchorStyles.Right;
        _editSavedDeviceRemarkButton = CreateSecondaryButton("修改备注");
        _editSavedDeviceRemarkButton.Enabled = false;
        _deleteSavedDeviceButton = CreateSecondaryButton("删除记录");
        _deleteSavedDeviceButton.Enabled = false;
        ApplyButtonStyle(
            _deleteSavedDeviceButton,
            SurfaceBackColor,
            DangerColor,
            DangerColor);
        _sendClipboardButton = CreateSecondaryButton("发送剪贴板");
        _sendClipboardButton.Enabled = false;
        _readClipboardButton = CreateSecondaryButton("读取剪贴板");
        _readClipboardButton.Enabled = false;
        _sendFileButton = CreateSecondaryButton("发送文件");
        _sendFileButton.Enabled = false;
        _pasteFilesButton = CreateSecondaryButton("粘贴文件");
        _pasteFilesButton.Enabled = false;
        _pullRemoteFilesButton = CreateSecondaryButton(RemoteFilePullUi.DefaultButtonText);
        _pullRemoteFilesButton.Enabled = false;
        _openReceivedFilesButton = CreateSecondaryButton("接收目录");
        _transferTasksButton = CreateSecondaryButton("传输任务");
        _viewerInputPauseButton = CreateSecondaryButton("仅观看：关");
        _viewerInputPauseButton.Enabled = false;
        _remoteUpdateButton = CreateSecondaryButton("同步程序版本");
        _remoteUpdateButton.Enabled = false;
        _viewerToggleButton = CreatePrimaryButton("连接");
        _viewerStatusLabel = CreateStatusLine("未连接");
        long controlsCreatedAt = Stopwatch.GetTimestamp();

        toolbar.Controls.Add(
            CreateNonWrappingToolbarField(
                "设备",
                _discoveredHostsBox));
        toolbar.Controls.Add(_discoverHostsButton);
        _addDeviceButton = CreateSecondaryButton("新增设备");
        _addDeviceButton.Click += (_, _) => AddDevice();
        toolbar.Controls.Add(_addDeviceButton);
        toolbar.SetFlowBreak(_addDeviceButton, true);
        toolbar.Controls.Add(
            CreateNonWrappingToolbarField(
                "IP/主机名",
                _viewerHostBox));
        toolbar.Controls.Add(
            CreateNonWrappingToolbarField(
                "端口",
                _viewerPortBox));
        toolbar.Controls.Add(_viewerAutoPortBox);
        var deviceKey = CreateNonWrappingToolbarField("设备密钥", _viewerPasswordBox);
        toolbar.Controls.Add(deviceKey);
        toolbar.SetFlowBreak(deviceKey, true);
        toolbar.Controls.Add(_viewerToggleButton);
        _directSshButton = CreateSecondaryButton("SSH · 选择系统…");
        _directSshButton.Click += (_, _) => OpenDirectSsh();
        toolbar.Controls.Add(_directSshButton);
        const string toolsDescription = "远程屏幕、仅观看、剪贴板、文件传输和版本更新";
        var toolsToggle = CreateSecondaryButton("展开会话工具 ▾");
        toolsToggle.Name = "viewerToolsToggle";
        toolsToggle.AccessibleDescription = toolsDescription;
        SetToolTip(toolsToggle, toolsDescription);
        toolbar.Controls.Add(toolsToggle);
        toolbar.SetFlowBreak(toolsToggle, true);
        Control[] sessionTools =
        [
            CreateNonWrappingToolbarField("远程屏幕", _viewerCaptureTargetBox),
            _viewerInputPauseButton, _sendClipboardButton, _readClipboardButton,
            _sendFileButton, _pasteFilesButton, _pullRemoteFilesButton, _openReceivedFilesButton,
            _transferTasksButton, _remoteUpdateButton
        ];
        foreach (Control tool in sessionTools) tool.Visible = false;
        toolbar.Controls.AddRange(sessionTools);
        long toolbarPopulatedAt = Stopwatch.GetTimestamp();

        // This section lives in an AutoSize root row. It must shrink after
        // the wrapping toolbar learns its real width, otherwise the section
        // retains its initial one-control-per-line height and pushes the
        // percent-sized device/status workspace below the visible page.
        var toolbarSection = CreateSection(
            "连接设备",
            sizeToContent: true);
        toolbarSection.Controls.Add(toolbar, 0, 0);
        toolbarSection.SetColumnSpan(toolbar, 2);
        toolbarSection.RowStyles.Clear();
        toolbarSection.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Action resizeToolbar = ConfigureResponsiveViewerToolbar(toolbar, toolbarSection);
        bool toolsExpanded = false;
        toolsToggle.Click += (_, _) =>
        {
            toolsExpanded = !toolsExpanded;
            toolbar.SuspendLayout();
            try
            {
                toolsToggle.Text = toolsExpanded ? "收起会话工具 ▴" : "展开会话工具 ▾";
                foreach (Control tool in sessionTools) tool.Visible = toolsExpanded;
            }
            finally { toolbar.ResumeLayout(); }
            resizeToolbar();
        };
        long toolbarConfiguredAt = Stopwatch.GetTimestamp();

        var workspace = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(0, 220),
            ColumnCount = 2,
            RowCount = 1,
            BackColor = AppBackColor,
            Margin = new Padding(0, 16, 0, 0)
        };
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _discoveredHostsList = new ListBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            DrawMode = DrawMode.OwnerDrawFixed,
            IntegralHeight = false,
            ItemHeight = 52,
            BackColor = SurfaceBackColor,
            ForeColor = TextColor
        };
        ConfigureDiscoveredHostsList();
        var savedDeviceActions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = true,
            BackColor = SurfaceBackColor,
            Padding = new Padding(0, 8, 0, 0),
            Margin = new Padding(0)
        };
        _deleteSavedDeviceButton.Margin = new Padding(8, 0, 0, 0);
        _editSavedDeviceRemarkButton.Margin = new Padding(0);
        savedDeviceActions.Controls.Add(_deleteSavedDeviceButton);
        savedDeviceActions.Controls.Add(_editSavedDeviceRemarkButton);
        ConfigureWrappedActionRow(savedDeviceActions);
        long hostsCreatedAt = Stopwatch.GetTimestamp();

        var hostsSection = CreateSection("直连设备");
        if (hostsSection.Parent is TableLayoutPanel hostsShell)
        {
            hostsShell.AutoSize = false;
            hostsShell.Dock = DockStyle.Fill;
            hostsShell.Margin = new Padding(0, 0, 12, 0);
        }

        hostsSection.AutoSize = false;
        hostsSection.Dock = DockStyle.Fill;
        hostsSection.Controls.Add(_discoveredHostsList, 0, 0);
        hostsSection.SetColumnSpan(_discoveredHostsList, 2);
        hostsSection.Controls.Add(savedDeviceActions, 0, 1);
        hostsSection.SetColumnSpan(savedDeviceActions, 2);
        hostsSection.RowCount = 2;
        hostsSection.RowStyles.Clear();
        hostsSection.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        hostsSection.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var statusPanel = new BufferedPanel
        {
            Dock = DockStyle.Fill,
            BackColor = SurfaceBackColor,
            Margin = new Padding(0)
        };
        var statusTextPanel = new BufferedPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = SurfaceBackColor,
            Padding = new Padding(12),
            Margin = new Padding(0)
        };
        _viewerStatusLabel.Dock = DockStyle.Top;
        _viewerStatusLabel.ContextMenuStrip = CreateViewerStatusMenu();
        _remoteFilePullProgressBar = new ProgressBar
        {
            Dock = DockStyle.Bottom,
            Height = 4,
            Margin = new Padding(0),
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = 0,
            Visible = false
        };
        statusTextPanel.Controls.Add(_viewerStatusLabel);
        statusPanel.Controls.Add(statusTextPanel);
        statusPanel.Controls.Add(_remoteFilePullProgressBar);
        _remoteFilePullProgressBar.BringToFront();
        ConfigureScrollableStatusLabel(statusTextPanel, _viewerStatusLabel);
        long statusCreatedAt = Stopwatch.GetTimestamp();

        var statusSection = CreateSection("会话状态", headerAction: _diagnoseConnectionButton);
        if (statusSection.Parent is TableLayoutPanel statusShell)
        {
            statusShell.AutoSize = false;
            statusShell.Dock = DockStyle.Fill;
            statusShell.Margin = new Padding(0);
        }

        statusSection.AutoSize = false;
        statusSection.Dock = DockStyle.Fill;
        statusSection.Controls.Add(statusPanel, 0, 0);
        statusSection.SetColumnSpan(statusPanel, 2);
        statusSection.RowStyles.Clear();
        statusSection.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        workspace.Controls.Add(hostsSection.Parent!, 0, 0);
        workspace.Controls.Add(statusSection.Parent!, 1, 0);
        ConfigureResponsiveViewerWorkspace(workspace, hostsSection.Parent!, statusSection.Parent!);
        long workspaceConfiguredAt = Stopwatch.GetTimestamp();

        Control toolbarShell = toolbarSection.Parent!;
        toolbarShell.Margin = Padding.Empty;
        root.Controls.Add(toolbarShell, 0, 0);
        root.Controls.Add(workspace, 0, 1);
        page.Controls.Add(root);
        ResponsiveWindowLayout.ConfigureScrollablePage(page, root);
        long pageCompletedAt = Stopwatch.GetTimestamp();
        _diagnosticLog.Append(
            "PERF",
            "连接页创建分段：根容器 " +
            $"{ElapsedMilliseconds(phaseStartedAt, rootCreatedAt):F1}，" +
            "控件 " +
            $"{ElapsedMilliseconds(rootCreatedAt, controlsCreatedAt):F1}，" +
            "工具栏填充 " +
            $"{ElapsedMilliseconds(controlsCreatedAt, toolbarPopulatedAt):F1}，" +
            "工具栏布局 " +
            $"{ElapsedMilliseconds(toolbarPopulatedAt, toolbarConfiguredAt):F1}，" +
            "设备区 " +
            $"{ElapsedMilliseconds(toolbarConfiguredAt, hostsCreatedAt):F1}，" +
            "状态区 " +
            $"{ElapsedMilliseconds(hostsCreatedAt, statusCreatedAt):F1}，" +
            "工作区布局 " +
            $"{ElapsedMilliseconds(statusCreatedAt, workspaceConfiguredAt):F1}，" +
            "挂载 " +
            $"{ElapsedMilliseconds(workspaceConfiguredAt, pageCompletedAt):F1}ms。");
        return page;
    }

    private TabPage BuildRelayPage()
    {
        var page = CreatePage("公网中继");
        var root = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(20),
            BackColor = AppBackColor
        };
        root.SuspendLayout();
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _relayServerSummaryLabel = CreateStatusLine("尚未配置公网中继服务器");
        _relayServerSummaryLabel.Dock = DockStyle.Fill;
        _relayRegisterHostBox = new CheckBox
        {
            Text = "发布本机到在线列表，并自动更新 IP / 端口",
            AutoSize = true,
            Checked = true
        };
        _relayOptimizeNetworkBox = new CheckBox
        {
            Text = "自动优化双网卡中继线路（管理员权限）",
            AutoSize = true,
            Checked = true
        };
        _toolTip.SetToolTip(_relayOptimizeNetworkBox,
            "仅对已配置中继的公网 IPv4 地址使用 90 秒临时路由；运行中续期，退出自动撤销。" +
            "不更改默认网关或网卡优先级，已有连接时不切线路。关闭此项会让中继连接回退重连。");
        _relayRouteStatusLabel = CreateStatusLine(_relayNetworkOptimizer.Status);
        var networkOptions = new TableLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0)
        };
        networkOptions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        networkOptions.Controls.Add(_relayOptimizeNetworkBox, 0, 0);
        networkOptions.Controls.Add(_relayRouteStatusLabel, 0, 1);
        ResponsiveWindowLayout.ConfigureWrappedCheckBox(_relayOptimizeNetworkBox);
        _relayViewerPasswordBox = CreatePasswordInput();
        _relayViewerPasswordBox.PlaceholderText = "所选远端电脑的设备密钥";
        _relayLoginButton = CreatePrimaryButton("登录服务器");
        _relayLogoutButton = CreateSecondaryButton("退出服务器");
        _relayConfigureButton = CreateSecondaryButton("部署 / 更新服务器");
        _relayRefreshButton = CreateSecondaryButton("刷新在线设备");
        _fleetCheck = CreateSecondaryButton("更新中心");
        _fleetCheck.Click += (_, _) => ShowFleetCenter();
        _relayReportAddressButton = CreateSecondaryButton("立即上报本机 IP");
        _relayAddressButton = CreateSecondaryButton("查看直连地址");
        _relayConnectButton = CreatePrimaryButton("连接所选设备");
        var configurationActions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0)
        };
        configurationActions.Controls.Add(_relayLoginButton);
        configurationActions.Controls.Add(_relayConfigureButton);
        configurationActions.Controls.Add(_relayLogoutButton);
        _relaySettingsToggle = CreateSecondaryButton("中继设置 ▾");
        _relaySettingsToggle.Name = "relaySettingsToggle";
        _relaySettingsToggle.AccessibleDescription = "登录或部署服务器、发布本机、设置网络、SSH 和软件更新";
        _relaySettingsToggle.Click += (_, _) => ShowRelaySettings(!_relaySettingsExpanded);
        var configuration = CreateSection("中继连接", sizeToContent: true, headerAction: _relaySettingsToggle);
        configuration.SuspendLayout();
        configuration.Parent!.Margin = new Padding(0);
        AddSettingRow(configuration, 0, "服务器", _relayServerSummaryLabel);
        _relaySettings = new BufferedTableLayoutPanel
        {
            Name = "relaySettings",
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, Margin = new Padding(0, 4, 0, 8),
            Padding = new Padding(0, 6, 0, 6), BackColor = SurfaceMutedColor
        };
        _relaySettings.SuspendLayout();
        _relaySettings.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
        _relaySettings.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        configuration.Layout += (_, _) =>
        {
            float width = configuration.ColumnStyles[0].Width;
            if (_relaySettings.ColumnStyles[0].Width != width)
                _relaySettings.ColumnStyles[0].Width = width;
        };
        AddSettingRow(_relaySettings, 0, "服务器管理", configurationActions);
        AddSettingRow(_relaySettings, 1, "本机上线", _relayRegisterHostBox);
        AddSettingRow(_relaySettings, 2, "本机地址", _relayReportAddressButton);
        AddSettingRow(_relaySettings, 3, "网络", networkOptions);
        AddSettingRow(_relaySettings, 4, "本机 SSH", CreateSshHostSettings());
        AddSettingRow(_relaySettings, 5, "软件更新", _fleetAutoUpdate);
        ShowRelaySettings(false);
        _relaySettings.ResumeLayout(false);
        configuration.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        configuration.Controls.Add(_relaySettings, 0, 1);
        configuration.SetColumnSpan(_relaySettings, 2);
        AddSettingRow(configuration, 2, "目标设备密钥", _relayViewerPasswordBox);
        AddRelayDeploymentNotice(configuration);
        ConfigureWrappedActionRow(configurationActions);
        configuration.ResumeLayout(false);

        _relayDevicesList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            ShowItemToolTips = true,
            HideSelection = false,
            BorderStyle = BorderStyle.None,
            BackColor = SurfaceBackColor,
            ForeColor = TextColor
        };
        ConfigureRelayColumns(_relayDevicesList);
        _relayStatusLabel = CreateStatusLine(
            "配置服务器后会显示当前在线的 RemoteDesk 设备。");
        _relayStatusLabel.Dock = DockStyle.Fill;

        var deviceActions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0)
        };
        deviceActions.Controls.Add(_relayConnectButton);
        deviceActions.Controls.Add(_relayAddressButton);
        _relayRenameButton = CreateSecondaryButton("共享名称");
        _relayRenameButton.Click += async (_, _) => await RenameRelayDeviceAsync();
        deviceActions.Controls.Add(_relayRenameButton);
        deviceActions.Controls.Add(_fleetCheck);
        AddSshDeviceActions(deviceActions);

        var online = CreateSection(
            "在线设备",
            "桌面连接使用 H.264，优先硬件加速。连接后将替换原桌面会话。",
            headerAction: _relayRefreshButton);
        if (online.Parent is TableLayoutPanel onlineShell)
        {
            onlineShell.AutoSize = false;
            onlineShell.Dock = DockStyle.Fill;
            onlineShell.Margin = new Padding(0, 16, 0, 0);
            onlineShell.MinimumSize = new Size(0, 260);
        }

        online.SuspendLayout();
        online.AutoSize = false;
        online.Dock = DockStyle.Fill;
        online.RowCount = 3;
        online.RowStyles.Clear();
        online.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        online.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        online.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        online.Controls.Add(deviceActions, 0, 0);
        online.SetColumnSpan(deviceActions, 2);
        online.Controls.Add(_relayStatusLabel, 0, 1);
        online.SetColumnSpan(_relayStatusLabel, 2);
        online.Controls.Add(_relayDevicesList, 0, 2);
        online.SetColumnSpan(_relayDevicesList, 2);
        ConfigureWrappedActionRow(deviceActions);
        ConfigureRelayDeviceSectionMinimum(online, deviceActions, _relayStatusLabel);
        online.ResumeLayout(false);

        root.Controls.Add(configuration.Parent!, 0, 0);
        root.Controls.Add(online.Parent!, 0, 1);
        page.Controls.Add(root);
        ResponsiveWindowLayout.ConfigureScrollablePage(page, root);
        root.ResumeLayout(false);
        return page;
    }

    private void ShowRelaySettings(bool expanded)
    {
        _relaySettingsExpanded = expanded;
        _relaySettings.Visible = expanded;
        _relaySettingsToggle.Text = expanded ? "收起设置 ▴" : "中继设置 ▾";
    }

    private ContextMenuStrip CreateViewerStatusMenu()
    {
        _viewerStatusMenu = new ContextMenuStrip();
        _viewerStatusMenu.Items.Add("复制状态", null, async (_, _) => await CopyViewerStatusAsync());
        _viewerStatusMenu.Items.Add("打开本机接收目录", null, (_, _) => OpenReceivedFilesDirectory());
        return _viewerStatusMenu;
    }

    private async Task CopyViewerStatusAsync()
    {
        string feedback;
        try
        {
            await ClipboardTextService.SetTextAsync(_viewerStatusLabel.Text);
            feedback = "已复制状态";
        }
        catch (Exception ex) when (ex is TimeoutException or System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            feedback = $"复制失败：{ex.Message}";
        }
        if (!_isClosing && !IsDisposed && _viewerStatusLabel.Visible)
            _toolTip.Show(feedback, _viewerStatusLabel, 2400);
    }

    private void OpenReceivedFilesDirectory()
    {
        try
        {
            string receiveDirectory = FileTransferReceiver.GetReceiveDirectory();
            Directory.CreateDirectory(receiveDirectory);
            Process.Start(RemoteFilePullUi.CreateOpenReceiveDirectoryStartInfo(receiveDirectory));
            SetViewerStatus($"已打开本机接收目录：{receiveDirectory}", SuccessTextColor);
        }
        catch (Exception ex) when (ex is IOException or
            UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or
            InvalidOperationException or
            ArgumentException)
        {
            SetViewerStatus($"打开本机接收目录失败：{ex.Message}", DangerColor);
        }
    }

    private void OnViewerFileTransferStatusReceived(bool success, string message)
    {
        OnUi(() =>
        {
            bool pending = _viewerClient.IsRemoteClipboardFileRequestPending;
            RemoteFilePullStatusStage stage = RemoteFilePullUi.ClassifyStatus(
                success,
                message,
                pending || _pullingRemoteFilesFromMain);
            if (stage is RemoteFilePullStatusStage.Waiting or RemoteFilePullStatusStage.Receiving)
            {
                _remoteFilePullStatusStage = stage;
            }

            SetRemoteFilePullPending(pending);
            string displayMessage = RemoteFilePullUi.FormatCompletedStatus(
                success,
                message,
                FileTransferReceiver.GetReceiveDirectory());
            SetViewerStatus(displayMessage, success ? SuccessTextColor : DangerColor);
        });
    }

    private void SetRemoteFilePullPending(bool pending)
    {
        _pullingRemoteFilesFromMain = pending;
        if (pending && _remoteFilePullStatusStage == RemoteFilePullStatusStage.Other)
        {
            _remoteFilePullStatusStage = RemoteFilePullStatusStage.Waiting;
        }
        else if (!pending)
        {
            _remoteFilePullStatusStage = RemoteFilePullStatusStage.Other;
        }

        _pullRemoteFilesButton.Text = pending
            ? RemoteFilePullUi.GetButtonText(_remoteFilePullStatusStage)
            : RemoteFilePullUi.DefaultButtonText;
        _remoteFilePullProgressBar.MarqueeAnimationSpeed = pending ? 24 : 0;
        _remoteFilePullProgressBar.Visible = pending;
        ApplyViewerCapabilityState(_viewerClient.IsConnected);
    }

    private void ConfigureToolTips()
    {
        SetToolTip(_localIpsBox, "本机 IPv4 / IPv6 地址，每行一个，可选中复制。IPv6 跨网直连需要双方网络可达且防火墙允许。");
        SetToolTip(
            _hostPortBox,
            "被控端监听端口，默认 56565；若 Windows 保留该端口，" +
            "会自动迁移并保存到 40565/40567。");
        SetToolTip(_hostPasswordBox, "控制端连接时必须填写本机的设备密钥。");
        SetToolTip(_startWithWindowsBox, "当前 Windows 用户登录后自动启动 RemoteDesk。");
        SetToolTip(_minimizeToTrayBox, "关闭或最小化窗口时驻留到右下角托盘。");
        SetToolTip(_allowRemoteStartBox, "允许相同设备密钥控制端远程启动本机被控端。");
        SetToolTip(_captureTargetBox, "选择被控端要捕获的屏幕。");
        SetToolTip(_captureScaleBox, "“100%（原生）+ 60 FPS”为 4K60；“最高 1440p + 60 FPS”为精确 1440p60。1440p 模式使用 GPU 表面缩放，低于该分辨率的屏幕保持原生。");
        SetToolTip(_hostFpsBox, "30 FPS 更节省带宽。选择 60 FPS 并开启自适应后，支持硬件加速的 Windows 中继会话在 1080p 及以下可随链路质量从 30 逐步升至 60 FPS。");
        SetToolTip(_jpegQualityTrack, "JPEG 画质越高越清晰，占用带宽和 CPU 也越高。");
        SetToolTip(_adaptiveQualityBox, "中继等 TCP 视频连接先以最高 1080p 启动，避免首屏积压；链路稳定后尝试恢复所选分辨率。不会修改系统分辨率。关闭后固定所选传输尺寸。");
        SetToolTip(_hostToggleButton, "启动或停止本机被控端。");

        SetToolTip(_discoveredHostsBox, "选择扫描到的在线设备或最近连接设备。");
        SetToolTip(
            _discoveredHostsList,
            "局域网发现、中继上报的地址和最近连接都在这里。双击连接，已保存的设备可用 F2 修改备注或用 Delete 删除记录。");
        SetToolTip(_discoverHostsButton, "扫描局域网、手填地址和最近连接设备。");
        SetToolTip(_diagnoseConnectionButton, "检查目标地址、监听端口和 RemoteDesk 握手。快捷键 Ctrl+D。");
        SetToolTip(_editSavedDeviceRemarkButton, "修改所选已保存设备的备注；留空可清除备注。");
        SetToolTip(_deleteSavedDeviceButton, "删除所选设备的保存记录，不会卸载或关闭远端软件。");
        SetToolTip(_viewerHostBox, "填写被控端内网 IP 或主机名，例如 192.168.1.100。");
        SetToolTip(
            _viewerPortBox,
            "被控端 TCP 端口，默认 56565；扫描和历史探测会同时兼容 " +
            "Windows 自动迁移端口 40565/40567。");
        SetToolTip(_viewerPasswordBox, "填写与被控端相同的设备密钥。");
        SetToolTip(_viewerCaptureTargetBox, "连接后可切换远程屏幕。");
        SetToolTip(_relayConnectButton, ViewerVideoModeDescription);
        SetToolTip(_viewerStatusLabel, "右键可复制当前状态，或打开本机文件接收目录。");
        SetToolTip(_openReceivedFilesButton, "打开本机 RemoteDesk 文件接收目录，连接断开时也可使用。");
        SetToolTip(_transferTasksButton, "查看发送、取回文件的进度和保存回执；取消单个任务不会断开远程桌面。");
        SetToolTip(_viewerInputPauseButton, "暂停或恢复此连接的键鼠、粘贴和剪贴板写入。画面与已确认的文件传输继续，重连保留此选择。");
        SetToolTip(
            _relayConfigureButton,
            "通过 SSH 部署中继。兼容版本可保留现有连接，需重启时会先检查中继是否空闲。");
        SetToolTip(
            _relayRefreshButton,
            "读取私有中继上的在线设备目录。");
        SetToolTip(
            _relayRegisterHostBox,
            "被控端启动后主动连到公网中继，不需要给本机做端口映射。");
        SetToolTip(
            _relayDevicesList,
            "双击在线设备即可通过私有中继建立端到端加密远控连接。");
        SetToolTip(
            _relayViewerPasswordBox,
            "这是目标电脑 RemoteDesk 的设备密钥，不是 Linux 管理员密码。");
        UpdateViewerCapabilityToolTips(_viewerClient.IsConnected, NormalizeCapabilities(_connectedViewerCapabilities));
        UpdateViewerActionState();
    }

    private void SetToolTip(Control control, string text)
    {
        if (!control.IsDisposed)
        {
            _toolTip.SetToolTip(control, text);
        }
    }

    internal static void ConfigureResponsiveHostSettings(
        TableLayoutPanel settingsArea,
        Control networkSection,
        Control captureSection)
    {
        bool applying = false;
        (bool Compact, int Dpi)? appliedLayout = null;
        void Apply()
        {
            if (applying)
            {
                return;
            }

            int dpi = settingsArea.DeviceDpi;
            bool compact = ResponsiveWindowLayout.IsBelowLogicalWidth(
                settingsArea.ClientSize.Width,
                860,
                dpi);
            int sectionGap = ResponsiveWindowLayout.ScaleLogical(12, dpi);

            // A height change or another pixel of width does not change the
            // table's structure. Recreating its styles invalidates every
            // nested preferred-size cache and triggers another full layout.
            if (appliedLayout == (compact, dpi)) return;

            applying = true;
            appliedLayout = (compact, dpi);
            settingsArea.SuspendLayout();
            try
            {
                settingsArea.ColumnStyles.Clear();
                settingsArea.RowStyles.Clear();
                if (compact)
                {
                    settingsArea.ColumnCount = 1;
                    settingsArea.RowCount = 2;
                    settingsArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                    settingsArea.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    settingsArea.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    settingsArea.SetColumn(networkSection, 0);
                    settingsArea.SetRow(networkSection, 0);
                    settingsArea.SetColumn(captureSection, 0);
                    settingsArea.SetRow(captureSection, 1);
                    networkSection.Margin = new Padding(0, 0, 0, sectionGap);
                    captureSection.Margin = new Padding(0);
                }
                else
                {
                    settingsArea.ColumnCount = 2;
                    settingsArea.RowCount = 1;
                    settingsArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
                    settingsArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
                    settingsArea.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    settingsArea.SetColumn(networkSection, 0);
                    settingsArea.SetRow(networkSection, 0);
                    settingsArea.SetColumn(captureSection, 1);
                    settingsArea.SetRow(captureSection, 0);
                    networkSection.Margin = new Padding(0, 0, sectionGap, 0);
                    captureSection.Margin = new Padding(0);
                }
            }
            finally
            {
                settingsArea.ResumeLayout();
                applying = false;
            }
        }

        settingsArea.Resize += (_, _) => Apply();
        settingsArea.HandleCreated += (_, _) => Apply();
        settingsArea.DpiChangedAfterParent += (_, _) => Apply();
        Apply();
    }

    private Action ConfigureResponsiveViewerToolbar(
        FlowLayoutPanel toolbar,
        TableLayoutPanel toolbarSection)
    {
        bool applying = false;
        void Apply()
        {
            if (applying || !toolbar.Visible)
            {
                return;
            }

            int dpi = toolbar.DeviceDpi;
            int availableWidth = GetWrappedToolbarAvailableWidth(toolbar, toolbarSection);
            if (!toolbar.IsHandleCreated)
            {
                availableWidth = Math.Max(
                    availableWidth,
                    ResponsiveWindowLayout.ScaleLogical(
                        1040,
                        dpi));
            }

            if (availableWidth <= 0)
            {
                return;
            }

            applying = true;
            try
            {
                bool compact = ResponsiveWindowLayout.IsBelowLogicalWidth(availableWidth, 1100, dpi);
                bool narrow = ResponsiveWindowLayout.IsBelowLogicalWidth(availableWidth, 880, dpi);

                _discoveredHostsBox.Width = ResponsiveWindowLayout.ScaleLogical(
                    narrow ? 190 : compact ? 220 : 260,
                    dpi);
                _viewerHostBox.Width = ResponsiveWindowLayout.ScaleLogical(
                    narrow ? 128 : compact ? 150 : 180,
                    dpi);
                _viewerPasswordBox.Width = ResponsiveWindowLayout.ScaleLogical(
                    narrow ? 128 : compact ? 150 : 180,
                    dpi);
                _viewerCaptureTargetBox.Width = ResponsiveWindowLayout.ScaleLogical(
                    narrow ? 190 : compact ? 230 : 280,
                    dpi);
                _discoverHostsButton.MinimumSize = new Size(
                    ResponsiveWindowLayout.ScaleLogical(narrow ? 84 : 92, dpi),
                    ResponsiveWindowLayout.ScaleLogical(32, dpi));
                ConstrainWrappedToolbarSection(
                    toolbar,
                    toolbarSection,
                    availableWidth);
            }
            finally
            {
                applying = false;
            }
        }

        toolbar.VisibleChanged += (_, _) => Apply();
        toolbar.Resize += (_, _) => Apply();
        toolbar.ParentChanged += (_, _) => Apply();
        toolbar.HandleCreated += (_, _) => Apply();
        toolbar.DpiChangedAfterParent += (_, _) => Apply();
        foreach (Button action in toolbar.Controls.OfType<Button>())
        {
            action.TextChanged += (_, _) =>
            {
                if (action.Visible) Apply();
            };
        }
        toolbarSection.ClientSizeChanged += (_, _) => Apply();
        Apply();
        return Apply;
    }

    internal static int GetWrappedToolbarAvailableWidth(Control toolbar, Control section)
    {
        // Subtract the parent's padding, but do not use the toolbar's old
        // MaximumSize-capped width: that would prevent it from growing again.
        return Math.Max(0, section.ClientSize.Width - section.Padding.Horizontal - toolbar.Margin.Horizontal);
    }

    private static void ConfigureWrappedActionRow(FlowLayoutPanel actions)
    {
        // AutoSize measures a wrapping panel before the table has assigned its
        // width, retaining a one-button-per-row height even after reflow. Let
        // the table assign the width, then size only this row from that width.
        actions.AutoSize = false;
        actions.Dock = DockStyle.Top;
        bool applying = false;
        bool queued = false;
        void Apply()
        {
            queued = false;
            if (applying || actions.IsDisposed || !actions.Visible || actions.ClientSize.Width <= 0) return;
            int previousHeight = actions.Height;
            applying = true;
            try { ConstrainWrappedActionRow(actions, actions.ClientSize.Width); }
            finally { applying = false; }
            // A child's height can change during the parent's measurement.
            // Notify the table after that layout has completed, not within it.
            if (actions.Height != previousHeight) actions.Parent?.PerformLayout();
        }
        void QueueApply()
        {
            if (queued || applying || actions.IsDisposed) return;
            if (!actions.IsHandleCreated) { Apply(); return; }
            queued = true;
            actions.BeginInvoke((Action)Apply);
        }
        actions.ClientSizeChanged += (_, _) => QueueApply();
        actions.VisibleChanged += (_, _) => QueueApply();
        actions.DpiChangedAfterParent += (_, _) => QueueApply();
        actions.Layout += (_, _) => QueueApply();
        Apply();
    }

    internal static void ConstrainWrappedActionRow(FlowLayoutPanel actions, int availableWidth)
    {
        ArgumentNullException.ThrowIfNull(actions);
        foreach (Button button in actions.Controls.OfType<Button>().Where(button => button.AutoSize))
        {
            var limit = new Size(Math.Max(1, availableWidth - actions.Padding.Horizontal - button.Margin.Horizontal), 0);
            if (button.MaximumSize != limit) button.MaximumSize = limit;
        }
        int height = CalculateWrappedToolbarHeight(actions, availableWidth);
        actions.AutoSize = false;
        actions.Dock = DockStyle.Top;
        actions.Height = height;
    }

    private static void ConfigureRelayDeviceSectionMinimum(
        TableLayoutPanel content, FlowLayoutPanel actions, Label status)
    {
        bool queued = false;
        void Apply()
        {
            queued = false;
            if (content.IsDisposed || !content.Visible) return;
            UpdateRelayDeviceSectionMinimum(content, actions, status);
        }
        void QueueApply()
        {
            if (queued || content.IsDisposed || !content.IsHandleCreated) return;
            queued = true;
            content.BeginInvoke((Action)Apply);
        }
        actions.SizeChanged += (_, _) => QueueApply();
        content.ClientSizeChanged += (_, _) => QueueApply();
        content.VisibleChanged += (_, _) => QueueApply();
        content.DpiChangedAfterParent += (_, _) => QueueApply();
        status.TextChanged += (_, _) => QueueApply();
        status.FontChanged += (_, _) => QueueApply();
        if (content.Parent is TableLayoutPanel shell && shell.GetControlFromPosition(0, 0) is Control header)
            header.SizeChanged += (_, _) => QueueApply();
        QueueApply();
    }

    internal static void UpdateRelayDeviceSectionMinimum(
        TableLayoutPanel content, FlowLayoutPanel actions, Label status)
    {
        if (content.Parent is not TableLayoutPanel shell ||
            shell.GetControlFromPosition(0, 0) is not Control header) return;
        int width = content.ClientSize.Width - content.Padding.Horizontal;
        if (width <= 0) return;
        // The list is the flexible row, but its shell cannot shrink below the
        // wrapped actions and status. Recompute from the current width, so a
        // narrow/large-font layout can scroll and a wider layout shrinks back.
        int actionsHeight = CalculateWrappedToolbarHeight(actions, Math.Max(1, width - actions.Margin.Horizontal));
        int statusHeight = status.GetPreferredSize(new Size(Math.Max(1, width - status.Margin.Horizontal), 0)).Height;
        int headerHeight = header.GetPreferredSize(new Size(Math.Max(1,
            shell.ClientSize.Width - shell.Padding.Horizontal - header.Margin.Horizontal), 0)).Height;
        int height = shell.Padding.Vertical + headerHeight + header.Margin.Vertical + content.Margin.Vertical +
            content.Padding.Vertical + actionsHeight + actions.Margin.Vertical + statusHeight + status.Margin.Vertical +
            ResponsiveWindowLayout.ScaleLogical(96, content.DeviceDpi);
        var minimum = new Size(0, Math.Max(ResponsiveWindowLayout.ScaleLogical(260, content.DeviceDpi), height));
        if (shell.MinimumSize != minimum) shell.MinimumSize = minimum;
    }

    internal static int ConstrainWrappedToolbarSection(
        FlowLayoutPanel toolbar,
        TableLayoutPanel toolbarSection,
        int availableWidth)
    {
        ArgumentNullException.ThrowIfNull(toolbar);
        ArgumentNullException.ThrowIfNull(toolbarSection);
        if (availableWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(availableWidth));
        }

        // A wrapping AutoSize FlowLayoutPanel can be measured before its
        // parent has a real width. Without an explicit width constraint,
        // that first one-control-per-line preferred height is retained by
        // the surrounding AutoSize table even after the toolbar visibly
        // reflows into a few rows. Recompute against the actual width and
        // propagate the smaller preferred height to the root layout.
        var wrappingLimit = new Size(availableWidth, 0);
        if (toolbar.MaximumSize != wrappingLimit)
        {
            toolbar.MaximumSize = wrappingLimit;
        }

        // The flow engine uses the assigned size of GrowOnly controls and
        // honors explicit row breaks, including when hidden tools reappear.
        int toolbarHeight = toolbar.GetPreferredSize(new Size(availableWidth, 0)).Height;
        toolbar.Height = toolbarHeight;
        int contentHeight = checked(
            toolbarHeight +
            toolbarSection.Padding.Vertical +
            toolbar.Margin.Vertical);
        toolbarSection.MaximumSize = new Size(
            0,
            contentHeight);

        if (toolbarSection.Parent is not TableLayoutPanel shell)
        {
            return contentHeight;
        }

        Control? header = shell.GetControlFromPosition(0, 0);
        if (header is null)
        {
            return contentHeight;
        }

        int shellHeight = checked(
            contentHeight +
            header.PreferredSize.Height +
            header.Margin.Vertical +
            shell.Padding.Vertical);
        shell.MaximumSize = new Size(0, shellHeight);
        shell.Height = shellHeight;
        return shellHeight;
    }

    internal static int CalculateWrappedToolbarHeight(
        FlowLayoutPanel toolbar,
        int availableWidth)
    {
        return ResponsiveWindowLayout.MeasureFlowLayout(toolbar, availableWidth).Height;
    }

    internal const string ViewerVideoModeDescription =
        "使用 H.264，优先硬件加速；锁屏或硬件暂不可用时自动恢复 H.264，不切换 JPEG。";

    internal static void ConfigureResponsiveViewerWorkspace(
        TableLayoutPanel workspace,
        Control hostsSection,
        Control statusSection)
    {
        bool applying = false;
        (bool Compact, int Dpi)? appliedLayout = null;
        void Apply()
        {
            if (applying)
            {
                return;
            }

            int dpi = workspace.DeviceDpi;
            bool compact = ResponsiveWindowLayout.IsBelowLogicalWidth(
                workspace.ClientSize.Width,
                760,
                dpi);
            int sectionGap = ResponsiveWindowLayout.ScaleLogical(12, dpi);

            if (appliedLayout == (compact, dpi)) return;

            applying = true;
            appliedLayout = (compact, dpi);
            workspace.SuspendLayout();
            try
            {
                workspace.ColumnStyles.Clear();
                workspace.RowStyles.Clear();
                workspace.MinimumSize = new Size(0,
                    ResponsiveWindowLayout.ScaleLogical(compact ? 440 : 220, dpi));
                if (compact)
                {
                    workspace.ColumnCount = 1;
                    workspace.RowCount = 2;
                    workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                    workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
                    workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
                    workspace.SetColumn(hostsSection, 0);
                    workspace.SetRow(hostsSection, 0);
                    workspace.SetColumn(statusSection, 0);
                    workspace.SetRow(statusSection, 1);
                    hostsSection.Margin = new Padding(0, 0, 0, sectionGap);
                    statusSection.Margin = new Padding(0);
                }
                else
                {
                    workspace.ColumnCount = 2;
                    workspace.RowCount = 1;
                    workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
                    workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
                    workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                    workspace.SetColumn(hostsSection, 0);
                    workspace.SetRow(hostsSection, 0);
                    workspace.SetColumn(statusSection, 1);
                    workspace.SetRow(statusSection, 0);
                    hostsSection.Margin = new Padding(0, 0, sectionGap, 0);
                    statusSection.Margin = new Padding(0);
                }
            }
            finally
            {
                workspace.ResumeLayout();
                applying = false;
            }
        }

        workspace.Resize += (_, _) => Apply();
        workspace.HandleCreated += (_, _) => Apply();
        workspace.DpiChangedAfterParent += (_, _) => Apply();
        Apply();
    }

    private void ApplyDpiMetrics(int dpi)
    {
        if (_appliedDpi == dpi)
        {
            return;
        }

        long startedAt = Stopwatch.GetTimestamp();
        _appliedDpi = dpi;
        Size previousTabItemSize = Size.Empty;
        Size targetTabItemSize = Size.Empty;
        Point previousTabPadding = Point.Empty;
        Point targetTabPadding = Point.Empty;
        long tabItemAppliedAt = startedAt;
        long tabPaddingAppliedAt = startedAt;
        if (_tabs is not null)
        {
            Size itemSize = new(
                ResponsiveWindowLayout.ScaleLogical(150, dpi),
                ResponsiveWindowLayout.ScaleLogical(40, dpi));
            Point padding = new(
                ResponsiveWindowLayout.ScaleLogical(16, dpi),
                ResponsiveWindowLayout.ScaleLogical(4, dpi));
            previousTabItemSize = _tabs.ItemSize;
            targetTabItemSize = itemSize;
            previousTabPadding = _tabs.Padding;
            targetTabPadding = padding;
            bool changed = false;
            if (_tabs.ItemSize != itemSize)
            {
                _tabs.ItemSize = itemSize;
                changed = true;
            }
            tabItemAppliedAt = Stopwatch.GetTimestamp();

            if (_tabs.Padding != padding)
            {
                _tabs.Padding = padding;
                changed = true;
            }
            tabPaddingAppliedAt = Stopwatch.GetTimestamp();

            if (changed)
            {
                _tabs.Invalidate();
            }
        }
        long tabsAppliedAt = Stopwatch.GetTimestamp();

        UpdateDiscoveredHostItemHeight(dpi);
        long listAppliedAt = Stopwatch.GetTimestamp();

        if (_discoveredHostsBox is not null)
        {
            int width = ResponsiveWindowLayout.ScaleLogical(
                360,
                dpi);
            if (_discoveredHostsBox.DropDownWidth != width)
            {
                _discoveredHostsBox.DropDownWidth = width;
            }
        }

        if (_viewerCaptureTargetBox is not null)
        {
            int width = ResponsiveWindowLayout.ScaleLogical(
                360,
                dpi);
            if (_viewerCaptureTargetBox.DropDownWidth != width)
            {
                _viewerCaptureTargetBox.DropDownWidth = width;
            }
        }

        if (_remoteFilePullProgressBar is not null)
        {
            int height = ResponsiveWindowLayout.ScaleLogical(
                4,
                dpi);
            if (_remoteFilePullProgressBar.Height != height)
            {
                _remoteFilePullProgressBar.Height = height;
            }
        }

        _diagnosticLog.Append(
            "PERF",
            "DPI 控件更新分段：标签 " +
            $"{ElapsedMilliseconds(startedAt, tabsAppliedAt):F1}，" +
            $"其中尺寸 {ElapsedMilliseconds(startedAt, tabItemAppliedAt):F1}、" +
            $"内边距 {ElapsedMilliseconds(tabItemAppliedAt, tabPaddingAppliedAt):F1}，" +
            $"DPI {dpi}，尺寸 {previousTabItemSize}->{targetTabItemSize}，" +
            $"内边距 {previousTabPadding}->{targetTabPadding}；" +
            "设备列表 " +
            $"{ElapsedMilliseconds(tabsAppliedAt, listAppliedAt):F1}，" +
            "下拉框/进度条 " +
            $"{ElapsedMilliseconds(listAppliedAt, Stopwatch.GetTimestamp()):F1}ms。");
    }

    private void ConfigureDiscoveredHostsList()
    {
        _savedDeviceMenu = new ContextMenuStrip();
        _editSavedDeviceRemarkMenuItem = new ToolStripMenuItem(
            "修改备注…",
            null,
            (_, _) => EditSelectedSavedDeviceRemark());
        _deleteSavedDeviceMenuItem = new ToolStripMenuItem(
            "删除保存记录",
            null,
            (_, _) => DeleteSelectedSavedDevice());
        _savedDeviceMenu.Items.Add(_editSavedDeviceRemarkMenuItem);
        _savedDeviceMenu.Items.Add(new ToolStripSeparator());
        _savedDeviceMenu.Items.Add(_deleteSavedDeviceMenuItem);
        _savedDeviceMenu.Opening += (_, _) =>
            UpdateSavedDeviceActionState();
        _discoveredHostsList.ContextMenuStrip = _savedDeviceMenu;
        _discoveredHostsList.DrawItem += (_, args) => DrawDiscoveredHostItem(args);
        _discoveredHostsList.FontChanged += (_, _) => UpdateDiscoveredHostItemHeight(_discoveredHostsList.DeviceDpi);
        _discoveredHostsList.SelectedIndexChanged += (_, _) => DiscoveredHostListChanged();
        _discoveredHostsList.MouseDown += (_, args) =>
        {
            if (args.Button != MouseButtons.Right)
            {
                return;
            }

            int index = _discoveredHostsList.IndexFromPoint(args.Location);
            _discoveredHostsList.SelectedIndex = index;
        };
        _discoveredHostsList.DoubleClick += async (_, _) =>
        {
            if (!_viewerClient.IsConnected &&
                _discoveredHostsList.SelectedItem is RemoteDeviceListItem &&
                !ReportBlockedViewerAction())
            {
                await ToggleViewerAsync();
            }
        };
    }

    internal static void ConfigureScrollableStatusLabel(ScrollableControl panel, Label label)
    {
        bool applying = false;
        bool queued = false;
        void RefreshAfterLayout()
        {
            if (queued || !panel.IsHandleCreated || panel.IsDisposed) return;
            queued = true;
            panel.BeginInvoke((Action)(() =>
            {
                queued = false;
                if (panel.IsDisposed || label.IsDisposed) return;
                Update();
                // SizeChanged can run inside the scroll owner's layout. The
                // minimum then changes while its native scroll range retains
                // the previous shorter content height. Refresh after layout;
                // DisplayRectangle excludes padding, AutoScrollMinSize does not.
                if (panel.DisplayRectangle.Height + panel.Padding.Vertical !=
                    Math.Max(panel.ClientSize.Height, panel.AutoScrollMinSize.Height))
                    panel.PerformLayout();
            }));
        }
        void Update()
        {
            if (applying || panel.IsDisposed || label.IsDisposed) return;
            applying = true;
            bool changed = false;
            try
            {
                int width = Math.Max(1, panel.ClientSize.Width - panel.Padding.Horizontal);
                var limit = new Size(width, 0);
                if (label.MaximumSize != limit) { label.MaximumSize = limit; changed = true; }
                int height = label.GetPreferredSize(limit).Height + panel.Padding.Vertical;
                var extent = new Size(0, height);
                if (panel.AutoScrollMinSize != extent) { panel.AutoScrollMinSize = extent; changed = true; }
            }
            finally { applying = false; }
            if (changed) RefreshAfterLayout();
        }
        // Top docking plus an explicit vertical extent keeps long diagnostic
        // output scrollable. Fill-docked AutoSize labels are not counted by
        // WinForms AutoScroll and can extend invisibly below the viewport.
        panel.AutoScroll = true;
        label.Dock = DockStyle.Top;
        label.AutoSize = true;
        panel.ClientSizeChanged += (_, _) => Update();
        panel.HandleCreated += (_, _) => Update();
        label.SizeChanged += (_, _) => Update();
        label.TextChanged += (_, _) => Update();
        label.FontChanged += (_, _) => Update();
        Update();
    }

    internal static (int ItemHeight, int PrimaryHeight, int SecondaryOffset, int SecondaryHeight, int VerticalInset)
        CalculateDiscoveredHostRowMetrics(Font font, int dpi)
    {
        int primaryHeight = Math.Max(ResponsiveWindowLayout.ScaleLogical(20, dpi), font.Height);
        int secondaryHeight = Math.Max(ResponsiveWindowLayout.ScaleLogical(18, dpi), font.Height);
        int secondaryOffset = primaryHeight + ResponsiveWindowLayout.ScaleLogical(2, dpi);
        int verticalInset = ResponsiveWindowLayout.ScaleLogical(7, dpi);
        int itemHeight = Math.Max(ResponsiveWindowLayout.ScaleLogical(52, dpi),
            verticalInset * 2 + secondaryOffset + secondaryHeight);
        return (itemHeight, primaryHeight, secondaryOffset, secondaryHeight, verticalInset);
    }

    private void UpdateDiscoveredHostItemHeight(int dpi)
    {
        if (_discoveredHostsList is null) return;
        int height = CalculateDiscoveredHostRowMetrics(_discoveredHostsList.Font, dpi).ItemHeight;
        if (_discoveredHostsList.ItemHeight == height) return;
        _discoveredHostsList.ItemHeight = height;
        _discoveredHostsList.Invalidate();
    }

    private void DrawDiscoveredHostItem(DrawItemEventArgs args)
    {
        if (args.Index < 0 || args.Index >= _discoveredHostsList.Items.Count)
        {
            return;
        }

        bool selected = (args.State & DrawItemState.Selected) == DrawItemState.Selected;
        Color backColor = selected ? Color.FromArgb(219, 234, 254) : SurfaceBackColor;
        Color primaryTextColor = selected ? Color.FromArgb(30, 64, 175) : TextColor;
        Color secondaryTextColor = selected ? Color.FromArgb(37, 99, 235) : MutedTextColor;

        using var background = new SolidBrush(backColor);
        args.Graphics.FillRectangle(background, args.Bounds);

        if (_discoveredHostsList.Items[args.Index] is not RemoteDeviceListItem device)
        {
            return;
        }

        int dpi = _discoveredHostsList.DeviceDpi;
        int horizontalInset = ResponsiveWindowLayout.ScaleLogical(12, dpi);
        var rowMetrics = CalculateDiscoveredHostRowMetrics(_discoveredHostsList.Font, dpi);
        int verticalInset = rowMetrics.VerticalInset;
        int primaryLineHeight = rowMetrics.PrimaryHeight;
        int secondaryOffset = rowMetrics.SecondaryOffset;
        int secondaryLineHeight = rowMetrics.SecondaryHeight;
        Rectangle content = new(
            args.Bounds.Left + horizontalInset,
            args.Bounds.Top + verticalInset,
            Math.Max(0, args.Bounds.Width - (horizontalInset * 2)),
            Math.Max(0, args.Bounds.Height - (verticalInset * 2)));

        string status = device.GetShortStatus();
        TextRenderer.DrawText(
            args.Graphics,
            device.ListTitle,
            _discoveredHostsList.Font,
            new Rectangle(content.Left, content.Top, content.Width, primaryLineHeight),
            primaryTextColor,
            TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(
            args.Graphics,
            device.GetListSecondaryText(status),
            _discoveredHostsList.Font,
            new Rectangle(content.Left, content.Top + secondaryOffset, content.Width, secondaryLineHeight),
            secondaryTextColor,
            TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        if (selected)
        {
            int lineInset = ResponsiveWindowLayout.ScaleLogical(6, dpi);
            int thickness = Math.Max(1, ResponsiveWindowLayout.ScaleLogical(2, dpi));
            using var pen = new Pen(PrimaryColor, thickness);
            args.Graphics.DrawLine(
                pen,
                args.Bounds.Left,
                args.Bounds.Top + lineInset,
                args.Bounds.Left,
                args.Bounds.Bottom - lineInset);
        }
    }

    private void WireEvents()
    {
        _jpegQualityTrack.ValueChanged += (_, _) =>
        {
            _jpegQualityLabel.Text = $"JPEG {_jpegQualityTrack.Value}";
            UpdateDiscoveryPresence();
        };
        _hostPortBox.ValueChanged += (_, _) => UpdateDiscoveryPresence();
        _hostPasswordBox.TextChanged += (_, _) => UpdateDiscoveryPresence();
        _hostPasswordBox.Leave += (_, _) => SaveSettingsFromUi();
        _viewerHostBox.TextChanged += (_, _) => UpdateViewerActionState();
        _viewerHostBox.Leave += (_, _) => NormalizeViewerHostInput();
        _viewerPortBox.ValueChanged += (_, _) => UpdateViewerActionState();
        _viewerPasswordBox.Leave += (_, _) => SaveSettingsFromUi();
        _captureTargetBox.SelectedIndexChanged += (_, _) => UpdateDiscoveryPresence();
        _startWithWindowsBox.CheckedChanged += async (_, _) => await ApplyStartWithWindowsFromUiAsync();
        _autoStartHostBox.CheckedChanged += (_, _) =>
        {
            if (!_applyingSettings)
            {
                SaveSettingsFromUi();
            }
        };
        _minimizeToTrayBox.CheckedChanged += (_, _) =>
        {
            if (!_applyingSettings)
            {
                SaveSettingsFromUi();
            }
        };
        _keepAwakeOnAcBox.CheckedChanged += (_, _) =>
        {
            if (_applyingSettings || _isClosing || _layoutPreview) return;
            RefreshHostPower();
            _settings.Host.KeepAwakeOnAc = _keepAwakeOnAcBox.Checked;
            TrySaveSettings();
        };
        _allowRemoteStartBox.CheckedChanged += (_, _) =>
        {
            if (!_applyingSettings)
            {
                SaveSettingsFromUi();
            }

            UpdateDiscoveryPresence();
        };
        _relayViewerPasswordBox.Leave += (_, _) =>
            SaveSettingsFromUi();
        _relayRegisterHostBox.CheckedChanged += async (_, _) =>
        {
            if (_applyingSettings)
            {
                return;
            }

            if (!RelayDeviceKeys.SetPublication(_settings.Relay, _relayRegisterHostBox.Checked, TrySaveSettings))
            {
                _applyingSettings = true;
                try { _relayRegisterHostBox.Checked = _settings.Relay.RegisterThisDevice; }
                finally { _applyingSettings = false; }
                SetRelayStatus("修改未保存，开关已恢复，请重试。", DangerColor);
                return;
            }
            await ApplyRelayHostRegistrationAsync();
        };
        _fleetAutoUpdate.CheckedChanged += (_, _) =>
        {
            if (_applyingSettings) return;
            _settings.Relay.AutoUpdate = _fleetAutoUpdate.Checked;
            if (!TrySaveSettings())
            {
                _settings.Relay.AutoUpdate = !_fleetAutoUpdate.Checked;
                _applyingSettings = true;
                try { _fleetAutoUpdate.Checked = _settings.Relay.AutoUpdate; }
                finally { _applyingSettings = false; }
                SetRelayStatus("软件更新设置保存失败，已恢复原设置。", DangerColor);
            }
        };
        _relayOptimizeNetworkBox.CheckedChanged += async (_, _) =>
        {
            if (_applyingSettings || _isClosing) return;
            SaveSettingsFromUi();
            if (IsRelayConfigured())
                await OptimizeRelayNetworkAsync(CreateRelayOptions(_settings.Relay.DeviceId));
        };
        _relayNetworkOptimizer.StatusChanged += status => OnUi(() =>
        {
            _relayRouteStatusLabel.Text = status;
            AppendHostLog(status);
        });

        _hostToggleButton.Click += async (_, _) => await ToggleHostAsync();
        _restartAsAdministratorButton.Click +=
            (_, _) => RestartAsAdministrator();
        _viewerToggleButton.Click += async (_, _) => await ToggleViewerAsync();
        _discoverHostsButton.Click += async (_, _) => await RefreshDirectDevicesAsync(silent: false);
        _diagnoseConnectionButton.Click += async (_, _) => await DiagnoseConnectionAsync();
        _editSavedDeviceRemarkButton.Click += (_, _) => EditSelectedSavedDeviceRemark();
        _deleteSavedDeviceButton.Click += (_, _) => DeleteSelectedSavedDevice();
        _discoveredHostsBox.SelectedIndexChanged += (_, _) => DiscoveredHostChanged();
        _viewerCaptureTargetBox.SelectedIndexChanged += async (_, _) => await ViewerCaptureTargetChangedAsync();
        _sendClipboardButton.Click += async (_, _) => await SendClipboardAsync();
        _readClipboardButton.Click += async (_, _) => await ReadClipboardAsync();
        _sendFileButton.Click += async (_, _) => await SendFileAsync();
        _pasteFilesButton.Click += async (_, _) => await PasteClipboardFilesFromMainAsync();
        _pullRemoteFilesButton.Click += async (_, _) => await PullRemoteClipboardFilesAsync();
        _openReceivedFilesButton.Click += (_, _) => OpenReceivedFilesDirectory();
        _transferTasksButton.Click += (_, _) => ShowTransferTasks();
        _viewerInputPauseButton.Click += (_, _) => _viewerClient.SetLocalInputPaused(!_viewerClient.IsLocalInputPaused);
        _viewerClient.LocalInputPausedChanged += OnViewerLocalInputPausedChanged;
        _remoteUpdateButton.Click += async (_, _) => await SynchronizeRemoteUpdateAsync();
        _relayConfigureButton.Click += async (_, _) =>
            await ConfigureRelayServerAsync();
        _relayLoginButton.Click += async (_, _) =>
            await ConfigureRelayServerAsync(loginOnly: true);
        _relayLogoutButton.Click += async (_, _) => await LogoutRelayServerAsync();
        _relayRefreshButton.Click += async (_, _) =>
            await RefreshRelayDevicesAsync(silent: false);
        _relayReportAddressButton.Click += (_, _) => SetRelayStatus(
            _relayHostConnector.RequestAddressRefresh()
                ? "已请求上报本机 IP / 端口；稍后刷新在线设备即可查看。"
                : "请启用本机上线，并启动桌面被控端或允许 SSH。", MutedTextColor);
        _relayAddressButton.Click += async (_, _) => await ShowRelayAddressesAsync();
        _relayConnectButton.Click += async (_, _) =>
            await ToggleRelayViewerAsync();
        _relayDevicesList.SelectedIndexChanged += RelayDeviceSelectionChanged;
        _relayDevicesList.DoubleClick += async (_, _) =>
        {
            if (_relayConnectButton.Enabled &&
                !_viewerClient.IsConnected)
            {
                await ToggleRelayViewerAsync();
            }
        };
        _relayRefreshTimer.Tick += async (_, _) =>
        {
            // Fallback for missed power notifications or a rejected request.
            RefreshHostPower();
            if (ShouldPollRelayDirectory(
                    Visible,
                    WindowState == FormWindowState.Minimized,
                    _tabs.SelectedTab == _relayPage,
                    _relayOperationInProgress || _relayRefreshInProgress || _isClosing,
                    IsRelayConfigured))
            {
                await RefreshRelayDevicesAsync(silent: true);
            }
        };
        _tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (_tabs.SelectedTab == _relayPage && !_relayOperationInProgress)
            {
                await RefreshRelayDevicesAsync(silent: true);
            }
            else if (_tabs.SelectedIndex == 1)
                await RefreshDirectDevicesAsync(silent: true);
        };
        WireViewerKeyboardShortcuts();
        KeyDown += MainForm_KeyDown;

        _hostServer.Log += AppendHostLog;
        _hostServer.RunningChanged += running => OnUi(() =>
        {
            RefreshHostPower();
            if (!running)
            {
                _ = ApplyRelayHostRegistrationAsync();
            }

            _hostToggleButton.Text = running ? "停止被控端" : "启动被控端";
            ApplyButtonStyle(
                _hostToggleButton,
                running ? DangerColor : PrimaryColor,
                Color.White,
                running ? DangerColor : PrimaryColor);
            SetHostStatus(
                running &&
                    _hostServer.ListeningPort > 0
                    ? $"正在监听 0.0.0.0:" +
                        $"{_hostServer.ListeningPort}"
                    : running
                        ? "正在监听"
                        : "未启动");
            _hostPortBox.Enabled = !running;
            _hostPasswordBox.Enabled = !running;
            _captureTargetBox.Enabled = !running;
            _captureScaleBox.Enabled = !running;
            _hostFpsBox.Enabled = !running;
            _jpegQualityTrack.Enabled = !running;
            _adaptiveQualityBox.Enabled = !running;
            UpdateDiscoveryPresence();
            UpdateTrayMenu();
        });
        _hostServer.ClientStatusChanged += status => OnUi(() =>
        {
            SetHostStatus(status);
            UpdateTrayMenu();
        });
        _relayHostConnector.StatusChanged += status => OnUi(() =>
        {
            AppendHostLog(status);
            SetRelayStatus(
                status,
                status.Contains("已上线", StringComparison.Ordinal)
                    ? SuccessTextColor
                    : status.Contains("校验失败", StringComparison.Ordinal) ||
                      status.Contains("注册失败", StringComparison.Ordinal)
                        ? DangerColor
                        : MutedTextColor);
        });

        _viewerClient.Log += OnViewerClientLog;
        _viewerClient.ConnectedChanged += OnViewerConnectedChanged;
        _viewerClient.DeviceInfoUpdated += OnViewerDeviceInfoReceived;
        _viewerClient.CaptureTargetsUpdated += OnViewerCaptureTargetsReceived;
        _viewerClient.CaptureTargetSelectionChanged += OnViewerCaptureTargetChanged;
        _viewerClient.CaptureTargetAvailabilityChanged +=
            OnViewerCaptureTargetAvailabilityChanged;
        _viewerClient.ClipboardStatusReceived +=
            OnViewerClipboardStatusReceived;
        _viewerClient.FileTransferStatusReceived += OnViewerFileTransferStatusReceived;
        _viewerClient.RemoteClipboardFileResultReady += result => OnUi(() =>
        {
            if (_isClosing || IsDisposed) return;
            using var dialog = new FileTransferResultDialog("远端文件取回结果",
                result.Message + "\r\n\r\n本机实际保存位置：\r\n" + string.Join("\r\n", result.FilesForDisplay));
            dialog.ShowDialog(GetRemoteFileConfirmationOwner());
        });
        _viewerClient.RemoteClipboardFileRequestPendingChanged += pending => OnUi(() =>
            SetRemoteFilePullPending(pending));
        _viewerClient.ConfirmRemoteClipboardFileTransfer = ConfirmRemoteClipboardFileTransfer;
    }

    private void OnViewerClientLog(string message)
    {
        OnUi(() =>
        {
            if (IsViewerReconnecting() &&
                string.Equals(
                    message,
                    "连接已断开。",
                    StringComparison.Ordinal))
            {
                return;
            }

            SetViewerStatus(
                string.Equals(
                    message,
                    "连接已断开。",
                    StringComparison.Ordinal)
                        ? ResolveDisconnectedViewerStatus(message)
                        : message,
                MutedTextColor);
        });
    }

    private void OnViewerConnectedChanged(bool connected)
    {
        OnUi(() => ApplyViewerConnectedChanged(connected));
    }

    private void ApplyViewerConnectedChanged(bool connected)
    {
        // ConnectedChanged is serialized only until each subscriber returns.
        // OnUi can enqueue the actual work. Comparing with the live transport
        // state prevents a delayed false from an older connection from closing
        // a newer live session, without dropping a true event that was queued
        // before DeviceInfo established the reconnect intent.
        bool currentConnected = _viewerClient.IsConnected;
        bool relayConnection = IsCurrentViewerRelayConnection();
        if (!ViewerReconnectPolicy.ShouldApplyConnectionEvent(
                connected,
                currentConnected))
        {
            return;
        }

        RemoteSessionRejectedException? sessionRejection =
            connected
                ? null
                : _viewerClient.LastSessionRejection;
        if (sessionRejection is not null)
        {
            // A takeover is intentional and terminal. Keeping the qualified
            // reconnect intent would let the displaced viewer reconnect and
            // immediately steal the session back from its replacement.
            CancelViewerReconnectIntent(manualDisconnect: false);
        }

        ViewerReconnectIntent? currentIntent;
        bool reconnectActive;
        lock (_viewerReconnectLock)
        {
            currentIntent = _viewerReconnectIntent;
            if (!connected && currentIntent is not null)
            {
                RecordDisconnectedQualifiedViewerConnectionLocked(
                    currentIntent);
            }

            reconnectActive = _viewerReconnectRequested ||
                _viewerReconnectConnecting ||
                _viewerReconnectTask is { IsCompleted: false };
        }

        SetViewerConnectionInputsEnabled(
            !connected &&
            !_viewerActionInProgress &&
            !reconnectActive);
        ApplyViewerCapabilityState(connected);

        if (!connected)
        {
            CloseAdditionalScreens();
            SetRemoteFilePullPending(false);
            _pendingViewerCaptureTargetRestore = false;
            _lastConnectedDeviceInfo = null;
            _connectedViewerCapabilities = DefaultViewerCapabilities;
            ClearViewerCaptureTargets();
            bool expectedRemoteUpdateRestart =
                ConsumeExpectedRemoteUpdateRestart(
                    Environment.TickCount64);
            bool shouldReconnect =
                ViewerReconnectPolicy.ShouldStartReconnect(
                    connected,
                    currentConnected,
                    currentIntent is not null,
                    sessionRejection is not null);
            if (shouldReconnect &&
                currentIntent is not null &&
                !_isClosing &&
                !IsDisposed)
            {
                CaptureViewerTelemetrySnapshot(
                    _viewerWindow,
                    currentIntent);
                _viewerWindow?.PrepareForReconnect();
                RequestViewerReconnect(currentIntent);
                if (expectedRemoteUpdateRestart)
                {
                    SetViewerStatus(
                        "远程更新包已发送，等待被控端重启并自动重连。",
                        SuccessTextColor);
                }
            }
            else
            {
                CloseViewerWindowFromDisconnect();
                string previousStatus = sessionRejection is not null
                    ? $"连接已结束：{sessionRejection.Message}"
                    : expectedRemoteUpdateRestart
                        ? "远程更新包已发送，等待被控端校验并重启。"
                        : _viewerStatusLabel.Text;
                string disconnectedStatus = sessionRejection is not null
                    ? previousStatus
                    : ResolveDisconnectedViewerStatus(previousStatus);
                Color disconnectedColor =
                    sessionRejection is not null
                        ? DangerColor
                    : IsExpectedRemoteUpdateRestartStatus(previousStatus)
                        ? SuccessTextColor
                        : ShouldPreserveViewerDisconnectFailure(previousStatus)
                            ? DangerColor
                            : MutedTextColor;
                SetViewerStatus(
                    disconnectedStatus,
                    disconnectedColor);
            }
        }
        else
        {
            _pendingViewerCaptureTargetRestore =
                !string.IsNullOrWhiteSpace(
                    _settings.Viewer.CaptureTargetId);
        }

        if (relayConnection)
        {
            SetRelayStatus(
                connected
                    ? "私有中继会话已建立，远控数据为端到端加密。"
                    : sessionRejection is not null
                        ? $"中继会话已结束：{sessionRejection.Message}"
                        : reconnectActive
                            ? "中继连接中断，正在自动重连..."
                            : "中继连接已断开。",
                connected
                    ? SuccessTextColor
                    : sessionRejection is not null
                        ? DangerColor
                        : MutedTextColor);
        }

        UpdateViewerActionState();
        UpdateTrayMenu();
    }

    private void RequestViewerReconnect(
        ViewerReconnectIntent intent)
    {
        bool startLoop = false;
        lock (_viewerReconnectLock)
        {
            if (!ReferenceEquals(_viewerReconnectIntent, intent) ||
                intent.Cancellation.IsCancellationRequested)
            {
                return;
            }

            _viewerReconnectRequested = true;
            if (_viewerReconnectTask is null ||
                _viewerReconnectTask.IsCompleted)
            {
                startLoop = true;
                _viewerReconnectTask = RunViewerReconnectLoopAsync(
                    intent);
            }
        }

        if (startLoop)
        {
            SetViewerConnectionInputsEnabled(false);
            UpdateViewerActionState();
        }
    }

    private async Task RunViewerReconnectLoopAsync(
        ViewerReconnectIntent intent)
    {
        CancellationToken cancellationToken =
            intent.Cancellation.Token;
        try
        {
            while (IsCurrentViewerReconnectIntent(intent))
            {
                int failedAttemptCount;
                long reconnectAttemptOrdinal;
                lock (_viewerReconnectLock)
                {
                    if (!ReferenceEquals(
                            _viewerReconnectIntent,
                            intent))
                    {
                        return;
                    }

                    failedAttemptCount =
                        intent.FailedAttemptCount;
                }

                TimeSpan delay =
                    ViewerReconnectPolicy.GetRetryDelay(
                        failedAttemptCount);
                OnUi(() =>
                {
                    if (!IsCurrentViewerReconnectIntent(intent))
                    {
                        return;
                    }

                    SetViewerStatus(
                        $"连接中断，{FormatReconnectDelay(delay)} 后自动重连；可点击“取消重连”。",
                        MutedTextColor);
                    UpdateViewerActionState();
                });
                await Task.Delay(delay, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                lock (_viewerReconnectLock)
                {
                    if (!ReferenceEquals(
                            _viewerReconnectIntent,
                            intent))
                    {
                        return;
                    }

                    _viewerReconnectRequested = false;
                    _viewerReconnectConnecting = true;
                    reconnectAttemptOrdinal =
                        ++intent.NextReconnectAttemptOrdinal;
                    intent.ActiveReconnectAttemptOrdinal =
                        reconnectAttemptOrdinal;
                }

                OnUi(() =>
                {
                    if (!IsCurrentViewerReconnectIntent(intent))
                    {
                        return;
                    }

                    SetViewerStatus(
                        FormatViewerConnectingStatus(
                            intent.Connection.Host,
                            intent.Connection.Port)
                            .Replace(
                                "正在连接",
                                "正在自动重连",
                                StringComparison.Ordinal),
                        MutedTextColor);
                    UpdateViewerActionState();
                });

                long qualifiedConnectionGeneration = long.MinValue;
                try
                {
                    if (intent.Connection.RelayRoute is { } relayRoute)
                    {
                        await _viewerClient.ConnectViaRelayAsync(
                                relayRoute,
                                intent.Connection.Password,
                                intent.Connection.VideoMode,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _viewerClient.ConnectDirectAsync(intent.Connection, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    qualifiedConnectionGeneration =
                        _viewerClient.InputConnectionGeneration;
                    bool deviceInfoReceived =
                        await _viewerClient
                            .WaitForCurrentDeviceInfoAsync(
                                RemoteViewerClient
                                    .DeviceInfoHandshakeTimeout,
                                cancellationToken)
                            .ConfigureAwait(false);
                    if (!deviceInfoReceived)
                    {
                        throw new TimeoutException(
                            "重连握手后未收到当前会话的设备信息。");
                    }
                }
                catch (Exception) when (
                    !IsCurrentViewerReconnectIntent(intent))
                {
                    // The reconnect intent may be cancelled while the
                    // qualification wait is still pending. If this attempt
                    // already published a connection, tear down only its
                    // generation; a global disconnect could close a newer
                    // manual connection.
                    await _viewerClient
                        .DisconnectIfCurrentGenerationAsync(
                            qualifiedConnectionGeneration)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (
                    ViewerReconnectPolicy
                        .IsRetryableConnectionFailure(ex))
                {
                    await _viewerClient
                        .DisconnectIfCurrentGenerationAsync(
                            qualifiedConnectionGeneration)
                        .ConfigureAwait(false);
                    lock (_viewerReconnectLock)
                    {
                        if (ReferenceEquals(
                                _viewerReconnectIntent,
                                intent))
                        {
                            _viewerReconnectConnecting = false;
                            _viewerReconnectRequested = true;
                            intent.ActiveReconnectAttemptOrdinal = 0;
                            RecordViewerReconnectAttemptFailureLocked(
                                intent,
                                reconnectAttemptOrdinal);
                        }
                    }
                    OnUi(() =>
                    {
                        if (IsCurrentViewerReconnectIntent(intent))
                        {
                            SetViewerStatus(
                                $"自动重连失败：{ex.Message}",
                                MutedTextColor);
                            UpdateViewerActionState();
                        }
                    });
                    continue;
                }
                catch (Exception ex)
                {
                    await _viewerClient
                        .DisconnectIfCurrentGenerationAsync(
                            qualifiedConnectionGeneration)
                        .ConfigureAwait(false);
                    CancelViewerReconnectIntent(
                        manualDisconnect: false);
                    OnUi(() =>
                    {
                        if (!_isClosing && !IsDisposed)
                        {
                            CloseViewerWindowFromDisconnect();
                            SetViewerConnectionInputsEnabled(true);
                            SetViewerStatus(
                                $"自动重连已停止：{ex.Message}",
                                DangerColor);
                            UpdateViewerActionState();
                        }
                    });
                    return;
                }

                if (!IsCurrentViewerReconnectIntent(intent))
                {
                    await _viewerClient
                        .DisconnectIfCurrentGenerationAsync(
                            qualifiedConnectionGeneration)
                        .ConfigureAwait(false);
                    return;
                }

                bool scheduleStabilityCheck = false;
                bool disconnectedAgain;
                lock (_viewerReconnectLock)
                {
                    if (!ReferenceEquals(
                            _viewerReconnectIntent,
                            intent))
                    {
                        return;
                    }

                    _viewerReconnectConnecting = false;
                    disconnectedAgain =
                        _viewerReconnectRequested ||
                        !_viewerClient.IsConnected;
                    _viewerReconnectRequested =
                        disconnectedAgain;
                    scheduleStabilityCheck =
                        RegisterQualifiedViewerConnectionLocked(
                            intent,
                            qualifiedConnectionGeneration,
                            reconnectAttemptOrdinal);
                    intent.ActiveReconnectAttemptOrdinal = 0;
                    if (disconnectedAgain)
                    {
                        RecordDisconnectedQualifiedViewerConnectionLocked(
                            intent);
                    }
                }

                if (scheduleStabilityCheck)
                {
                    _ = RunViewerReconnectStabilityWindowAsync(
                        intent,
                        qualifiedConnectionGeneration);
                }

                if (disconnectedAgain)
                {
                    continue;
                }

                OnUi(() =>
                {
                    if (!IsCurrentViewerReconnectIntent(intent) ||
                        !_viewerClient.IsConnected)
                    {
                        return;
                    }

                    SetViewerStatus(
                        $"已自动重连 {intent.Connection.Host}:" +
                        $"{intent.Connection.Port}",
                        SuccessTextColor);
                    SetViewerConnectionInputsEnabled(false);
                    UpdateViewerActionState();
                    UpdateTrayMenu();
                });
                return;
            }
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            bool restartLoop = false;
            lock (_viewerReconnectLock)
            {
                if (ReferenceEquals(
                        _viewerReconnectIntent,
                        intent) &&
                    !intent.Cancellation.IsCancellationRequested)
                {
                    _viewerReconnectConnecting = false;
                    restartLoop =
                        !_isClosing &&
                        (_viewerReconnectRequested ||
                            !_viewerClient.IsConnected);
                    if (restartLoop)
                    {
                        _viewerReconnectRequested = true;
                        _viewerReconnectTask =
                            RunViewerReconnectLoopAsync(intent);
                    }
                    else
                    {
                        _viewerReconnectRequested = false;
                        _viewerReconnectTask = null;
                    }
                }
            }

            OnUi(UpdateViewerActionState);
        }
    }

    private bool RegisterQualifiedViewerConnectionLocked(
        ViewerReconnectIntent intent,
        long connectionGeneration,
        long reconnectAttemptOrdinal)
    {
        if (!ReferenceEquals(
                _viewerReconnectIntent,
                intent) ||
            intent.Cancellation.IsCancellationRequested)
        {
            return false;
        }

        if (intent.QualifiedConnectionGeneration ==
            connectionGeneration)
        {
            intent.QualifiedConnectionCountsAsReconnectAttempt |=
                reconnectAttemptOrdinal > 0;
            if (reconnectAttemptOrdinal > 0)
            {
                intent.QualifiedReconnectAttemptOrdinal =
                    reconnectAttemptOrdinal;
            }
            return false;
        }

        intent.QualifiedConnectionGeneration =
            connectionGeneration;
        intent.QualifiedConnectionCountsAsReconnectAttempt =
            reconnectAttemptOrdinal > 0;
        intent.QualifiedReconnectAttemptOrdinal =
            reconnectAttemptOrdinal;
        intent.QualifiedConnectionStable = false;
        return true;
    }

    private static void
        RecordDisconnectedQualifiedViewerConnectionLocked(
            ViewerReconnectIntent intent)
    {
        if (intent.QualifiedConnectionGeneration ==
            long.MinValue)
        {
            return;
        }

        if (intent
                .QualifiedConnectionCountsAsReconnectAttempt &&
            !intent.QualifiedConnectionStable)
        {
            RecordViewerReconnectAttemptFailureLocked(
                intent,
                intent.QualifiedReconnectAttemptOrdinal);
        }

        intent.QualifiedConnectionGeneration =
            long.MinValue;
        intent.QualifiedConnectionCountsAsReconnectAttempt =
            false;
        intent.QualifiedReconnectAttemptOrdinal = 0;
        intent.QualifiedConnectionStable = false;
    }

    private static void RecordViewerReconnectAttemptFailureLocked(
        ViewerReconnectIntent intent,
        long reconnectAttemptOrdinal)
    {
        if (reconnectAttemptOrdinal <= 0 ||
            reconnectAttemptOrdinal <=
                intent.LastFailedReconnectAttemptOrdinal)
        {
            return;
        }

        intent.LastFailedReconnectAttemptOrdinal =
            reconnectAttemptOrdinal;
        intent.FailedAttemptCount =
            ViewerReconnectPolicy.RecordAttemptResult(
                intent.FailedAttemptCount,
                stableConnectionWindowCompleted: false);
    }

    private async Task RunViewerReconnectStabilityWindowAsync(
        ViewerReconnectIntent intent,
        long connectionGeneration)
    {
        try
        {
            long stableStartedAt = Stopwatch.GetTimestamp();
            while (true)
            {
                TimeSpan remaining =
                    ViewerReconnectPolicy
                        .StableConnectionWindow -
                    Stopwatch.GetElapsedTime(stableStartedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                await Task.Delay(
                        remaining,
                        intent.Cancellation.Token)
                    .ConfigureAwait(false);
            }

            lock (_viewerReconnectLock)
            {
                if (!ReferenceEquals(
                        _viewerReconnectIntent,
                        intent) ||
                    intent.Cancellation
                        .IsCancellationRequested ||
                    intent.QualifiedConnectionGeneration !=
                        connectionGeneration ||
                    !ViewerReconnectPolicy
                        .ShouldCompleteStableConnectionWindow(
                            intent.Generation,
                            _viewerReconnectIntent.Generation,
                            connectionGeneration,
                            _viewerClient
                                .InputConnectionGeneration,
                            _viewerClient.IsConnected))
                {
                    return;
                }

                intent.QualifiedConnectionStable = true;
                intent.FailedAttemptCount =
                    ViewerReconnectPolicy.RecordAttemptResult(
                        intent.FailedAttemptCount,
                        stableConnectionWindowCompleted: true);
            }
        }
        catch (OperationCanceledException) when (
            intent.Cancellation.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
            // Manual disconnect/application shutdown owns the intent now.
        }
    }

    private static string FormatReconnectDelay(
        TimeSpan delay)
    {
        return delay.TotalSeconds < 1
            ? $"{delay.TotalMilliseconds:F0} 毫秒"
            : $"{delay.TotalSeconds:F0} 秒";
    }

    private void WireViewerKeyboardShortcuts()
    {
        _viewerHostBox.KeyDown += ViewerShortcutKeyDown;
        _viewerPasswordBox.KeyDown += ViewerShortcutKeyDown;
        _viewerPortBox.KeyDown += ViewerShortcutKeyDown;
        _discoveredHostsBox.KeyDown += ViewerShortcutKeyDown;
        _discoveredHostsList.KeyDown += ViewerShortcutKeyDown;
        _viewerCaptureTargetBox.KeyDown += ViewerShortcutKeyDown;
    }

    private async void ViewerShortcutKeyDown(object? sender, KeyEventArgs args)
    {
        if (_isClosing || IsDisposed)
        {
            return;
        }

        if (ReferenceEquals(sender, _discoveredHostsList) &&
            !args.Control &&
            !args.Alt &&
            !args.Shift)
        {
            if (args.KeyCode == Keys.F2)
            {
                args.SuppressKeyPress = true;
                EditSelectedSavedDeviceRemark();
                return;
            }

            if (args.KeyCode == Keys.Delete)
            {
                args.SuppressKeyPress = true;
                DeleteSelectedSavedDevice();
                return;
            }
        }

        if (IsPlainEnter(args) && CanSubmitViewerFromShortcutSender(sender))
        {
            args.SuppressKeyPress = true;
            if (_viewerToggleButton.Enabled)
            {
                NormalizeViewerHostInput();
                await ToggleViewerAsync();
            }

            return;
        }

        if (args.KeyCode == Keys.F5 && !args.Control && !args.Alt && !args.Shift)
        {
            args.SuppressKeyPress = true;
            if (_discoverHostsButton.Enabled)
            {
                await RefreshDirectDevicesAsync(silent: false);
            }

            return;
        }

        if (args.Control && args.KeyCode == Keys.D && !args.Alt && !args.Shift)
        {
            args.SuppressKeyPress = true;
            if (_diagnoseConnectionButton.Enabled)
            {
                NormalizeViewerHostInput();
                await DiagnoseConnectionAsync();
            }
        }
    }

    private async void MainForm_KeyDown(object? sender, KeyEventArgs args)
    {
        if (_isClosing || IsDisposed)
        {
            return;
        }

        if (RemoteFilePullUi.IsShortcut(args))
        {
            args.SuppressKeyPress = true;
            await PullRemoteClipboardFilesAsync();
            return;
        }

        if (!IsMainWindowFilePasteShortcut(args) ||
            IsTextEntryControl(GetFocusedControl(this)) ||
            !CanConnectedViewer(RemoteDeviceCapabilities.FileReceive))
        {
            return;
        }

        args.SuppressKeyPress = true;
        await PasteClipboardFilesFromMainAsync();
    }

    internal static bool IsPlainEnter(KeyEventArgs args)
    {
        return args.KeyCode == Keys.Enter && !args.Control && !args.Alt && !args.Shift;
    }

    internal static bool IsMainWindowFilePasteShortcut(KeyEventArgs args)
    {
        return (args.KeyCode == Keys.V && args.Control && !args.Alt && !args.Shift) ||
            (args.KeyCode == Keys.Insert && args.Shift && !args.Control && !args.Alt);
    }

    internal static bool IsTextEntryControl(Control? control)
    {
        for (Control? current = control; current is not null; current = current.Parent)
        {
            if (current is TextBoxBase or ComboBox or NumericUpDown)
            {
                return true;
            }
        }

        return false;
    }

    private static Control? GetFocusedControl(Control root)
    {
        if (root.Focused)
        {
            return root;
        }

        foreach (Control child in root.Controls)
        {
            if (child.ContainsFocus)
            {
                return GetFocusedControl(child) ?? child;
            }
        }

        return root is ContainerControl container ? container.ActiveControl : null;
    }

    private bool CanSubmitViewerFromShortcutSender(object? sender)
    {
        if (sender is ComboBox { DroppedDown: true })
        {
            return false;
        }

        return ReferenceEquals(sender, _viewerHostBox) ||
            ReferenceEquals(sender, _viewerPasswordBox) ||
            ReferenceEquals(sender, _viewerPortBox) ||
            ReferenceEquals(sender, _discoveredHostsBox) ||
            ReferenceEquals(sender, _discoveredHostsList);
    }

    private void NormalizeViewerHostInput()
    {
        string trimmed = _viewerHostBox.Text.Trim();
        if (!string.Equals(_viewerHostBox.Text, trimmed, StringComparison.Ordinal))
        {
            _viewerHostBox.Text = trimmed;
        }
    }

    private void InitializeTray()
    {
        _trayMenu = new ContextMenuStrip();
        var showItem = new ToolStripMenuItem("打开 RemoteDesk", null, (_, _) => ShowFromTray());
        _trayHostToggleItem = new ToolStripMenuItem("启动被控端", null, async (_, _) => await ToggleHostAsync());
        var exitItem = new ToolStripMenuItem("退出", null, (_, _) => ExitApplication());
        _trayMenu.Items.Add(showItem);
        _trayMenu.Items.Add(_trayHostToggleItem);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Text = "RemoteDesk",
            Icon = Icon ?? SystemIcons.Application,
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowFromTray();
        UpdateTrayMenu();
    }

    private void MainForm_FormClosing(object? sender, FormClosingEventArgs args)
    {
        if (!_allowExit &&
            args.CloseReason == CloseReason.UserClosing &&
            _minimizeToTrayBox.Checked)
        {
            args.Cancel = true;
            HideToTray(showTip: true);
            return;
        }

        _isClosing = true;
        _hostPower.Dispose();
        CaptureViewerTelemetrySnapshot(_viewerWindow);
        CancelViewerReconnectIntent();
        StartExitWatchdog();
        CancelDiscoveryScan();
        _notifyIcon.Visible = false;
    }

    private void HideToTray(bool showTip)
    {
        if (_isClosing || IsDisposed)
        {
            return;
        }

        _notifyIcon.Visible = true;
        ShowInTaskbar = false;
        Hide();
        if (showTip)
        {
            _notifyIcon.ShowBalloonTip(1500, "RemoteDesk", "已收入右下角托盘，双击图标可打开。", ToolTipIcon.Info);
        }
    }

    private void ShowFromTray()
    {
        if (_isClosing || IsDisposed)
        {
            return;
        }

        ShowInTaskbar = true;
        WindowState = FormWindowState.Normal;
        ResponsiveWindowLayout.ApplyTo(
            this,
            logicalPreferredSize: new Size(1120, 720),
            logicalMinimumSize: new Size(640, 440),
            applyPreferredBounds: false);
        Show();
        Activate();
    }

    private void ExitApplication()
    {
        _allowExit = true;
        _isClosing = true;
        StartExitWatchdog();
        _notifyIcon.Visible = false;
        Close();
    }

    private void StartExitWatchdog()
    {
        if (Interlocked.Exchange(ref _exitWatchdogStarted, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ExitWatchdogTimeout).ConfigureAwait(false);
                if (!Environment.HasShutdownStarted)
                {
                    Environment.Exit(0);
                }
            }
            catch
            {
            }
        });
    }

    private static void TryShutdown(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or IOException or SocketException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private void UpdateTrayMenu()
    {
        if (_trayHostToggleItem is null)
        {
            return;
        }

        _trayHostToggleItem.Text = _hostServer.IsRunning ? "停止被控端" : "启动被控端";
        string status = _hostServer.IsRunning &&
            _hostServer.ListeningPort > 0
            ? $"被控端正在监听 {_hostServer.ListeningPort}"
            : _hostServer.IsRunning
                ? "被控端正在监听"
                : "软件已运行";
        _notifyIcon.Text = status.Length > 63 ? status[..63] : status;
    }

    private void StartPresenceResponder()
    {
        try
        {
            _presenceResponder.Start(
                GetDiscoveryPresence,
                GetRemoteStartPassword,
                HandleRemoteStartAsync,
                AppendHostLog);
            int discoveryPort =
                _presenceResponder.ListeningPort;
            if (discoveryPort ==
                RemotePortPolicy.FallbackDiscoveryPort)
            {
                AppendHostLog(
                    "Windows 拒绝监听旧发现端口 " +
                    $"{RemotePortPolicy.DefaultDiscoveryPort}，" +
                    "已自动改用兼容发现端口 " +
                    $"{discoveryPort}；新版查看端会同时探测两个端口。");
            }
            else
            {
                AppendHostLog(
                    "局域网发现已启动：软件运行即可被扫描到，" +
                    $"UDP 端口 {discoveryPort}。");
            }
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
            AppendHostLog($"局域网发现启动失败：{ex.Message}");
        }
    }

    private DiscoveryPresence GetDiscoveryPresence()
    {
        var ssh = Volatile.Read(ref _sshHostOptions);
        lock (_presenceLock)
        {
            int listeningPort =
                _hostServer.ListeningPort;
            return new DiscoveryPresence(
                listeningPort > 0
                    ? listeningPort
                    : _presencePort,
                _presenceCaptureTarget,
                _hostServer.IsRunning,
                _presenceAllowRemoteStart && !string.IsNullOrWhiteSpace(_presencePassword),
                RemoteDevicePlatforms.Current,
                RemoteDeviceCapabilityInfo.LocalWindows(_presenceAllowRemoteStart && !string.IsNullOrWhiteSpace(_presencePassword)),
                RemoteDeskBuildInfo.BuildStamp, ssh.IsAvailable ? ssh.Port : null);
        }
    }

    private string? GetRemoteStartPassword()
    {
        lock (_presenceLock)
        {
            return _presencePassword;
        }
    }

    private async Task<RemoteStartResult> HandleRemoteStartAsync(int requestedPort, CancellationToken cancellationToken)
    {
        if (_isClosing || IsDisposed || !IsHandleCreated)
        {
            return new RemoteStartResult(false, "远程启动失败：本机正在退出。", Protocol.DefaultPort);
        }

        var completion = new TaskCompletionSource<RemoteStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BeginInvoke((Action)(async () =>
            {
                try
                {
                    if (_isClosing || IsDisposed)
                    {
                        completion.TrySetResult(new RemoteStartResult(false, "远程启动失败：本机正在退出。", Protocol.DefaultPort));
                        return;
                    }

                    RemoteStartResult result = await StartHostFromRemoteAsync(requestedPort);
                    completion.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    completion.TrySetResult(new RemoteStartResult(false, $"远程启动失败：{ex.Message}", (int)_hostPortBox.Value));
                }
            }));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return new RemoteStartResult(false, "远程启动失败：窗口不可用。", Protocol.DefaultPort);
        }

        return await completion.Task.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
    }

    private async Task<RemoteStartResult> StartHostFromRemoteAsync(int requestedPort)
    {
        if (_hostServer.IsRunning)
        {
            return new RemoteStartResult(true, "被控端已在运行。", (int)_hostPortBox.Value);
        }

        if (!_allowRemoteStartBox.Checked)
        {
            return new RemoteStartResult(false, "本机未启用远程启动。", (int)_hostPortBox.Value);
        }

        if (string.IsNullOrWhiteSpace(_hostPasswordBox.Text))
        {
            return new RemoteStartResult(false, "本机未设置设备密钥。", (int)_hostPortBox.Value);
        }

        ScreenCaptureTarget captureTarget =
            GetLowLatencyStartupCaptureTarget();
        SaveSettingsFromUi();
        HostPortStartResult portResult =
            await StartConfiguredHostAsync(
                captureTarget);

        AppendHostLog(
            "已通过局域网远程启动请求启动被控端，" +
            $"请求端口：{requestedPort}，实际监听：" +
            $"{portResult.ListeningPort}。");
        UpdateDiscoveryPresence();
        UpdateTrayMenu();
        return new RemoteStartResult(
            true,
            portResult.UsedAutomaticFallback
                ? "被控端已远程启动；旧端口被 Windows 保留，" +
                    $"已自动改用 {portResult.ListeningPort}。"
                : "被控端已远程启动。",
            portResult.ListeningPort);
    }

    private void UpdateDiscoveryPresence()
    {
        if (_hostPortBox is null || _hostPortBox.IsDisposed)
        {
            return;
        }

        lock (_presenceLock)
        {
            _presencePort = (int)_hostPortBox.Value;
            _presenceCaptureTarget = (_captureTargetBox.SelectedItem as ScreenCaptureTarget)?.DisplayName ?? string.Empty;
            _presencePassword = _hostPasswordBox.Text;
            _presenceAllowRemoteStart = _allowRemoteStartBox.Checked;
        }
    }

    private async Task ApplyStartWithWindowsFromUiAsync()
    {
        if (_applyingSettings)
        {
            return;
        }

        try
        {
            _startWithWindowsBox.Enabled = false;
            await StartupService.SetEnabledAsync(_startWithWindowsBox.Checked);
            if (_isClosing || IsDisposed) return;
            StartupRegistrationStatus status = StartupService.GetStatus();
            _settings.App.StartWithWindows = status.IsRegistered;
            UpdateStartupRegistrationToolTip(status);
            SaveSettingsFromUi();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.Security.SecurityException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
        {
            if (_isClosing || IsDisposed) return;
            _applyingSettings = true;
            try
            {
                ApplyStartupRegistrationStatus(StartupService.GetStatus());
            }
            finally
            {
                _applyingSettings = false;
            }

            MessageBox.Show(this, ex.Message, "开机自启", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (!_isClosing && !IsDisposed) _startWithWindowsBox.Enabled = true;
        }
    }

    private async Task InstallPersistentStartupAsync()
    {
        _persistentStartupButton.Enabled = false;
        try
        {
            SaveSettingsFromUi();
            await WindowsPersistentStartup.ChangeAsync(WindowsPersistentStartup.InstallArgument);
            if (_isClosing || IsDisposed) return;
            _applyingSettings = true;
            try { ApplyStartupRegistrationStatus(StartupService.GetStatus()); }
            finally { _applyingSettings = false; }
            SaveSettingsFromUi();
            AppendHostLog("常驻权限已安装：下次登录自动以管理员运行。当前连接未中断；如需操作锁屏 / UAC，请另行启用“锁屏控制”。");
        }
        catch (System.ComponentModel.Win32Exception ex) when (WindowsProcessElevation.IsUserCancellation(ex))
        {
            if (!_isClosing && !IsDisposed) AppendHostLog("已取消常驻权限安装，现有被控服务保持不变。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (!_isClosing && !IsDisposed) MessageBox.Show(this, ex.Message, "常驻权限", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (!_isClosing && !IsDisposed) _persistentStartupButton.Enabled = true;
            if (_refreshPermissionStatus is not null) await _refreshPermissionStatus();
        }
    }

    private async Task ConfigureSecureDesktopAsync(bool enable)
    {
        _secureDesktopButton.Enabled = false;
        try
        {
            SaveSettingsFromUi();
            await WindowsSecureDesktopInstallation.ChangeAsync(enable);
            if (_isClosing || IsDisposed) return;
            _applyingSettings = true;
            try { ApplyStartupRegistrationStatus(StartupService.GetStatus()); }
            finally { _applyingSettings = false; }
            SaveSettingsFromUi();
            _secureDesktopButton.Text = enable ? "锁屏控制：已启用" : "锁屏控制：已停用";
            AppendHostLog(enable
                ? "锁屏控制已安装。无密码账户可直接点击登录；有密码 / PIN 时按 Windows 提示输入，不保存系统密码。" +
                  (WindowsProcessElevation.IsCurrentProcessElevated() ? "当前连接可直接使用。" : "请在“被控权限设置”中点击“授权并重启应用”使当前被控端生效。")
                : "锁屏控制已停用，普通桌面远控不受影响。");
        }
        catch (System.ComponentModel.Win32Exception ex) when (WindowsProcessElevation.IsUserCancellation(ex))
        {
            if (!_isClosing && !IsDisposed) AppendHostLog("已取消锁屏控制配置，现有连接保持不变。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (!_isClosing && !IsDisposed) MessageBox.Show(this, ex.Message, "锁屏控制", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (!_isClosing && !IsDisposed)
            {
                _secureDesktopButton.Enabled = true;
                if (_refreshPermissionStatus is not null) await _refreshPermissionStatus();
            }
        }
    }

    private async Task ToggleHostAsync()
    {
        _hostToggleButton.Enabled = false;
        try
        {
            if (_hostServer.IsRunning)
            {
                // An explicit Stop also disarms automatic listening at the next login.
                // Closing the window or updating the app does not pass through this branch.
                _autoStartHostBox.Checked = false;
                SaveSettingsFromUi();
                await _hostServer.StopAsync();
            }
            else
            {
                await StartHostCoreAsync();
                _autoStartHostBox.Checked = true;
                SaveSettingsFromUi();
            }
        }
        catch (Exception ex)
        {
            if (!_isClosing && !IsDisposed)
            {
                MessageBox.Show(this, ex.Message, "被控端", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        finally
        {
            if (!_isClosing && !IsDisposed)
            {
                _hostToggleButton.Enabled = true;
            }
        }
    }

    private void RestartAsAdministrator()
    {
        if (WindowsProcessElevation
                .IsCurrentProcessElevated())
        {
            _restartAsAdministratorButton.Text =
                "已管理员运行";
            _restartAsAdministratorButton.Enabled = false;
            return;
        }

        _restartAsAdministratorButton.Enabled = false;
        try
        {
            SaveSettingsFromUi();
            using Process replacement =
                WindowsProcessElevation
                    .StartElevatedReplacement(
                        Application.ExecutablePath,
                        Environment.ProcessId);
            AppendHostLog(
                "管理员副本已启动；当前副本正在退出，" +
                "被控端会自动恢复到原监听端口。");
            ExitApplication();
        }
        catch (System.ComponentModel.Win32Exception ex)
            when (WindowsProcessElevation
                .IsUserCancellation(ex))
        {
            AppendHostLog(
                "已取消管理员重启；普通窗口仍可操作，" +
                "管理员窗口的点击和键盘会被 Windows 拦截。");
            SetHostStatus("管理员重启已取消");
            _restartAsAdministratorButton.Enabled = true;
        }
        catch (Exception ex) when (
            ex is System.ComponentModel.Win32Exception or
                IOException or
                InvalidOperationException or
                ArgumentException)
        {
            AppendHostLog(
                $"管理员重启失败：{ex.Message}");
            SetHostStatus("管理员重启失败");
            _restartAsAdministratorButton.Enabled = true;
            MessageBox.Show(
                this,
                ex.Message,
                "管理员重启",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private async Task StartHostAutomaticallyAsync(
        bool forceForUpdateRestart)
    {
        if ((!forceForUpdateRestart &&
                !_autoStartHostBox.Checked) ||
            string.IsNullOrWhiteSpace(_hostPasswordBox.Text) ||
            _hostServer.IsRunning ||
            _isClosing ||
            IsDisposed)
        {
            return;
        }

        _hostToggleButton.Enabled = false;
        try
        {
            await StartHostCoreAsync();
            AppendHostLog(
                forceForUpdateRestart
                    ? "被控端已在更新重启后恢复运行。\r\n"
                    : "被控端已自动启动。\r\n");
        }
        catch (Exception ex)
        {
            AppendHostLog($"自动启动被控端失败：{ex.Message}\r\n");
            SetHostStatus("自动启动失败");
        }
        finally
        {
            if (!_isClosing && !IsDisposed)
            {
                _hostToggleButton.Enabled = true;
            }
        }
    }

    private async Task CleanRetiredPackagesAsync()
    {
        try
        {
            int removed = await Task.Run(WindowsUpdateCleanup.CleanManagedInstallation);
            if (removed > 0 && !_isClosing && !IsDisposed)
                AppendHostLog($"已清理 {removed} 个旧版程序文件。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _diagnosticLog.Append("UPDATE", $"旧版文件清理将在下次启动时重试（{error.GetType().Name}）。");
        }
    }

    private async Task RecoverLockScreenAfterUpdateAsync()
    {
        // The host and relay are already listening. A short-lived child owns
        // the SCM stop/start transaction so closing this UI cannot abandon it.
        if (!_resumeHostAfterUpdate || _isClosing || IsDisposed) return;
        try
        {
            if (await Task.Run(WindowsPersistentStartup.RefreshExistingAfterUpdate))
                AppendHostLog("已有的登录启动副本已同步更新，下次登录将使用新版。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or
            System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            if (!_isClosing && !IsDisposed)
                AppendHostLog("登录启动副本未同步（" + error.GetType().Name + "）；继续检查现有锁屏服务。");
        }
        try
        {
            bool recovered = await WindowsSecureDesktopInstallation
                .RecoverSharedExecutableAfterUpdateAsync();
            if (recovered && !_isClosing && !IsDisposed)
                AppendHostLog("更新后的锁屏辅助进程已重新加载，身份校验通过；原有权限和启动设置保持不变。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or TimeoutException or
            System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            if (!_isClosing && !IsDisposed)
                AppendHostLog("更新后的锁屏辅助服务未恢复（" + error.GetType().Name +
                    "）；被控端仍保持运行，请检查“设置锁屏控制”。");
        }
    }

    private async Task StartHostCoreAsync()
    {
        ScreenCaptureTarget captureTarget =
            GetLowLatencyStartupCaptureTarget();
        SaveSettingsFromUi();
        await StartConfiguredHostAsync(
            captureTarget);
    }

    private async Task<HostPortStartResult>
        StartConfiguredHostAsync(
            ScreenCaptureTarget captureTarget)
    {
        int requestedPort =
            (int)_hostPortBox.Value;
        HostPortStartResult result =
            await RemotePortPolicy
                .StartHostWithAccessDeniedFallbackAsync(
                    requestedPort,
                    port => _hostServer.StartAsync(
                        port,
                        _hostPasswordBox.Text,
                        (int)_hostFpsBox.Value,
                        _jpegQualityTrack.Value,
                        GetSelectedScalePercent(),
                        captureTarget,
                        _adaptiveQualityBox.Checked));
        if (result.UsedAutomaticFallback)
        {
            _hostPortBox.Value =
                ClampToRange(
                    result.ListeningPort,
                    _hostPortBox);
            _settings.Host.Port =
                result.ListeningPort;
            SaveSettingsFromUi();
            AppendHostLog(
                $"Windows 拒绝监听已保存端口 {result.RequestedPort} " +
                "（通常由 Hyper-V/WinNAT 动态排除范围导致），" +
                $"已自动迁移到安全端口 {result.ListeningPort}；" +
                "配置、局域网发现和远程启动响应已同步更新。");
            SetHostStatus(
                $"正在监听 0.0.0.0:{result.ListeningPort}");
            UpdateDiscoveryPresence();
            UpdateTrayMenu();
        }

        await EnsureRelayHostConnectorAsync(
            result.ListeningPort);
        return result;
    }

    private async Task ConfigureRelayServerAsync(bool loginOnly = false)
    {
        if (_relayOperationInProgress || _relayDeploymentQueued ||
            _viewerActionInProgress || IsViewerReconnecting() || _viewerClient.IsConnected)
        {
            return;
        }

        using var dialog = new RelaySetupDialog(
            _settings.Relay, loginOnly);
        string? expectedFingerprint = null;
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        RelayProvisionRequest unpinnedRequest =
            dialog.CreateRequest(
                expectedSshHostKeySha256: null);
        bool queueWhenBusy = !loginOnly && dialog.WaitForIdle;
        dialog.ClearPassword();
        if (string.Equals(
                unpinnedRequest.ServerAddress,
                _settings.Relay.ServerAddress,
                StringComparison.OrdinalIgnoreCase) &&
            unpinnedRequest.SshPort == _settings.Relay.SshPort)
        {
            expectedFingerprint =
                _settings.Relay.SshHostKeySha256;
        }

        RelayProvisionRequest request =
            unpinnedRequest with
            {
                ExpectedSshHostKeySha256 = expectedFingerprint
            };
        _relayOperationInProgress = true;
        _relayDeploymentQueued = queueWhenBusy;
        _relayDeploymentNotice.Visible = false;
        UpdateRelayActionState();
        if (loginOnly)
            SetRelayStatus($"正在登录 {request.ServerAddress}:{request.SshPort}，自动获取中继配置...", MutedTextColor);
        else
            ShowDeploymentNotice(queueWhenBusy ? $"正在检查 {request.ServerAddress}，优先在线更新。需重启时会等待中继空闲。"
                : $"正在配置 {request.ServerAddress}。需重启时最多等 30 秒让中继空闲，首次安装可能需要几分钟。");
        try
        {
            RelayProvisionResult result = loginOnly
                ? await RelayAdminLogin.LoginAsync(request, _relayOperationCancellation.Token)
                : await _relayProvisioner.ProvisionAsync(request, _relayOperationCancellation.Token,
                    queueWhenBusy ? CreateDeploymentWait(request) : null);
            if (_isClosing || IsDisposed)
            {
                return;
            }
            bool sameRegistration = result.KeepsRegistration(_settings.Relay);
            if (!sameRegistration && _relayHostConnector.HasActiveBridges)
            {
                ShowDeploymentNotice("本机正在提供中继连接，未切换服务器。请在连接结束后重新登录。", dismiss: true);
                return;
            }
            string protectedAccessToken = AppSettingsService.ProtectSecret(result.AccessToken)
                ?? throw new InvalidOperationException("无法保存服务器登录凭据，原配置未更改。");
            // A live upgrade keeps the existing registration, including the
            // exact host spelling used by the connector's options equality.
            if (!sameRegistration) _settings.Relay.ServerAddress = result.ServerAddress;
            _settings.Relay.RelayPort = result.RelayPort;
            _settings.Relay.SshPort = request.SshPort;
            _settings.Relay.AdminUsername =
                request.AdminUsername;
            _settings.Relay.ProtectedAccessToken = protectedAccessToken;
            _settings.Relay.TlsCertificateSha256 =
                result.TlsCertificateSha256;
            _settings.Relay.SshHostKeySha256 =
                result.SshHostKeySha256;
            if (!sameRegistration)
            {
                _relayConfigurationGeneration++;
                ClearRelayDeviceDirectory();
            }
            _relayDeploymentNotice.Visible = false;
            bool settingsSaved = TrySaveSettings();
            UpdateDiscoveredHosts(_lastDiscoveredHosts, silent: true);
            UpdateRelayServerSummary();
            if (!sameRegistration || !_relayHostConnector.IsRunning)
                await ApplyRelayHostRegistrationAsync();
            if (!settingsSaved)
                SetRelayStatus("中继服务器已配置，但本机配置未保存，请点击顶部“重试保存”。", DangerColor);
            else if (loginOnly)
                SetRelayStatus("服务器已登录，下次自动连接。管理员密码未保存，设备密钥不变。", SuccessTextColor);
            else
                // A directory refresh replaces the status line immediately.
                ShowDeploymentNotice(result.DeploymentSummary, dismiss: true);
            await RefreshRelayDevicesAsync(silent: true);
            if (_settingsSaveNotice.HasPendingChanges && !_isClosing && !IsDisposed)
            {
                SetRelayStatus(
                    "中继服务器已配置，但本机配置未保存；请点击顶部“重试保存”。",
                    DangerColor);
            }
        }
        catch (OperationCanceledException)
            when (_relayOperationCancellation.IsCancellationRequested)
        {
        }
        catch (RelayProvisioner.RelayDeploymentBusyException ex)
        {
            ShowDeploymentNotice(ex.Message, dismiss: true);
        }
        catch (DeploymentWaitCanceledException)
        {
            ShowDeploymentNotice("已取消等待，原中继继续运行。", dismiss: true);
        }
        catch (Exception ex) when (
            ex is IOException or InvalidOperationException or TimeoutException or
                System.Security.Authentication.AuthenticationException or
                SocketException)
        {
            if (_isClosing || IsDisposed) return;
            _relayDeploymentNotice.Visible = false;
            SetRelayStatus(
                $"配置失败：{ex.Message}",
                DangerColor);
            if (!_isClosing && !IsDisposed)
            {
                MessageBox.Show(
                    this,
                    ex.Message,
                    "配置私有中继",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _relayOperationInProgress = false;
            _relayDeploymentQueued = false;
            if (!_isClosing && !IsDisposed)
            {
                UpdateRelayActionState();
            }
        }
    }

    // Directory polling serves the visible list only. Host registration and its
    // heartbeat have their own lifetime and must keep running in the tray.
    internal static bool ShouldPollRelayDirectory(
        bool windowVisible,
        bool windowMinimized,
        bool relayPageSelected,
        bool operationInProgress,
        Func<bool> isRelayConfigured) =>
        windowVisible && !windowMinimized && relayPageSelected &&
        !operationInProgress && isRelayConfigured();

    private async Task RefreshRelayDevicesAsync(
        bool silent, bool optimizeRoute = true, long? disconnectedGeneration = null)
    {
        if (_relayRefreshInProgress ||
            _isClosing ||
            IsDisposed)
        {
            return;
        }

        RelayConnectionOptions options;
        try
        {
            options = CreateRelayOptions(
                _settings.Relay.DeviceId);
        }
        catch (InvalidOperationException)
        {
            if (disconnectedGeneration.HasValue) return;
            ClearRelayDeviceDirectory();
            UpdateRelayServerSummary();
            SetRelayStatus(
                "尚未配置公网中继服务器。",
                MutedTextColor);
            UpdateRelayActionState();
            return;
        }

        _relayRefreshInProgress = true;
        long configurationGeneration = _relayConfigurationGeneration;
        UpdateRelayActionState();
        if (!silent)
        {
            SetRelayStatus("正在读取在线设备...", MutedTextColor);
        }

        try
        {
            if (optimizeRoute) await OptimizeRelayNetworkAsync(options);
            if (_isClosing || IsDisposed || configurationGeneration != _relayConfigurationGeneration) return;
            IReadOnlyList<RelayOnlineDevice> devices =
                await RelayTunnelClient.ListDevicesAsync(
                    options,
                    _relayOperationCancellation.Token,
                    disconnectedGeneration.HasValue ? TimeSpan.FromSeconds(3) : null);
            if (disconnectedGeneration is long generation)
            {
                // A close-triggered read only updates the directory. Never infer
                // availability locally or replace a newer operation's status.
                if (IsDisconnectedViewerCurrent(generation, configurationGeneration) &&
                    !_relayOperationInProgress && !_relayDeploymentQueued)
                    ApplyRelayDeviceList(devices, configurationGeneration);
                return;
            }
            if (!ApplyRelayDeviceList(devices, configurationGeneration)) return;

            SetRelayStatus(
                devices.Count == 0
                    ? "中继可用，当前没有在线设备。请在目标电脑勾选“将这台电脑发布到在线设备列表”。"
                    : $"中继可用，共 {devices.Count} 台设备在线。",
                devices.Count == 0
                    ? MutedTextColor
                    : SuccessTextColor);
        }
        catch (OperationCanceledException)
            when (_relayOperationCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (
            ex is IOException or SocketException or
                TimeoutException or
                System.Security.Authentication.AuthenticationException)
        {
            if (disconnectedGeneration.HasValue || _isClosing || IsDisposed || configurationGeneration != _relayConfigurationGeneration)
            {
                return;
            }
            ClearRelayDeviceDirectory(keepDirectHints: ex is TimeoutException or SocketException);
            SetRelayStatus(
                $"读取在线设备失败：{ex.Message}",
                DangerColor);
            if (!silent && !_isClosing && !IsDisposed)
            {
                MessageBox.Show(
                    this,
                    ex.Message,
                    "公网中继",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _relayRefreshInProgress = false;
            SelectRelayDeviceKey();
            UpdateRelayActionState();
        }
    }

    private async Task ApplyRelayHostRegistrationAsync()
    {
        if (_isClosing || IsDisposed || _layoutPreview) return;
        if (!_relayRegisterHostBox.Checked ||
            ((!_hostServer.IsRunning || _hostServer.ListeningPort <= 0) && !Volatile.Read(ref _sshHostOptions).IsAvailable))
        {
            await _relayHostConnector.StopAsync();
            if (!_relayRegisterHostBox.Checked)
            {
                SetRelayStatus(
                    "本机已从中继在线列表下线。",
                    MutedTextColor);
            }
            return;
        }

        await EnsureRelayHostConnectorAsync(
            _hostServer.IsRunning ? _hostServer.ListeningPort : 0);
    }

    private async Task EnsureRelayHostConnectorAsync(
        int localHostPort)
    {
        if (!_relayRegisterHostBox.Checked)
        {
            await _relayHostConnector.StopAsync();
            return;
        }
        if (!IsRelayConfigured())
        {
            await _relayHostConnector.StopAsync();
            return;
        }

        try
        {
            RelayConnectionOptions options =
                CreateRelayOptions(
                    _settings.Relay.DeviceId);
            long generation = _relayConfigurationGeneration;
            await OptimizeRelayNetworkAsync(options);
            if (!TryGetCurrentRelayHostRegistration(options, generation, out localHostPort)) return;
            await _relayHostConnector.StartAsync(
                options,
                localHostPort,
                _relayOperationCancellation.Token);
        }
        catch (OperationCanceledException)
            when (_relayOperationCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (
            ex is IOException or InvalidOperationException or
                SocketException or
                System.Security.Authentication.AuthenticationException)
        {
            AppendHostLog(
                $"公网中继注册未启动：{ex.Message}");
            SetRelayStatus(
                $"本机中继注册失败：{ex.Message}",
                DangerColor);
        }
    }

    private async Task ToggleRelayViewerAsync()
    {
        if (TryCancelViewerConnectionAction()) return;
        if (IsViewerReconnecting())
        {
            await CancelViewerReconnectAsync(
                disconnectClient: true,
                "已取消自动重连。");
            SetRelayStatus("已取消自动重连。", MutedTextColor);
            return;
        }

        if (_relayOperationInProgress)
        {
            return;
        }

        bool disconnecting = _viewerClient.IsConnected;
        RelayOnlineDevice? selected = GetSelectedRelayDevice();
        string? blockedReason = RelayDeviceSelectionPolicy.GetConnectionBlockReason(
            selected, _settings.Relay.DeviceId);
        if (selected is { SupportsDesktop: false }) blockedReason = "此设备只提供 SSH，未启用桌面控制。";
        if (!disconnecting && blockedReason is not null)
        {
            SetRelayStatus(blockedReason, DangerColor);
            return;
        }

        string? deviceKey = disconnecting ? null : RequestRelayDeviceKey(selected!);
        if (!disconnecting && deviceKey is null) return;

        CancellationTokenSource? attempt = BeginViewerConnectionAction(disconnecting);
        CancellationToken cancellationToken = attempt?.Token ?? CancellationToken.None;
        try
        {
            if (disconnecting)
            {
                CaptureViewerTelemetrySnapshot(_viewerWindow);
                await DisconnectViewerByUserAsync();
                return;
            }

            SaveSettingsFromUi();
            RelayConnectionOptions route =
                CreateRelayOptions(selected!.DeviceId);
            await OptimizeRelayNetworkAsync(route, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_isClosing || IsDisposed) return;
            var snapshot = new ViewerConnectionSnapshot(
                route.ServerAddress,
                route.Port,
                deviceKey!,
                ViewerVideoMode.Automatic,
                route);
            if (_viewerWindow is null ||
                _viewerWindow.IsDisposed)
            {
                BeginViewerTelemetrySession();
            }

            _pendingViewerConnection =
                new PendingViewerConnection(snapshot);
            _viewerReconnectQualification.BeginManualConnection(
                snapshot);
            SetRelayStatus(
                $"正在通过中继连接 {selected!.MachineName}（端到端加密握手）...",
                MutedTextColor);
            SetViewerStatus(
                $"正在通过中继连接 {selected.MachineName}...",
                MutedTextColor);
            await _viewerClient.ConnectViaRelayAsync(
                route,
                snapshot.Password,
                snapshot.VideoMode,
                cancellationToken);
            bool deviceInfoReceived =
                await _viewerClient.WaitForCurrentDeviceInfoAsync(
                    RemoteViewerClient.DeviceInfoHandshakeTimeout,
                    cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!deviceInfoReceived)
            {
                await _viewerClient.DisconnectAsync();
                throw new TimeoutException(
                    "连接握手后未收到被控端设备信息。");
            }

            string? protectedKey = AppSettingsService.ProtectSecret(snapshot.Password);
            bool keySaved = false;
            if (protectedKey is not null)
            {
                _settings.Relay.DeviceKeys = RelayDeviceKeys.Remember(_settings.Relay.DeviceKeys, route, protectedKey);
                keySaved = TrySaveSettings();
            }
            ShowViewerWindow();
            SetRelayStatus(
                $"已通过私有中继连接 {selected.MachineName}。" + (keySaved ? "" : "设备密钥未能保存，下次连接需要重新填写。"),
                keySaved ? SuccessTextColor : DangerColor);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            await CompleteCancelledViewerConnectionAsync();
        }
        catch (Exception ex)
        {
            if (!disconnecting)
            {
                _pendingViewerConnection = null;
            }

            if (!_isClosing && !IsDisposed)
            {
                SetRelayStatus(
                    $"连接失败：{ex.Message}",
                    DangerColor);
                SetViewerStatus(
                    $"中继连接失败：{ex.Message}",
                    DangerColor);
                MessageBox.Show(
                    this,
                    ex.Message,
                    "中继连接",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        finally
        {
            EndViewerConnectionAction(attempt);
        }
    }

    private async Task OptimizeRelayNetworkAsync(RelayConnectionOptions options, CancellationToken cancellationToken = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _relayOperationCancellation.Token, cancellationToken);
        try
        {
            await _relayNetworkOptimizer.OptimizeAsync(options,
                _relayOptimizeNetworkBox.Checked, cancellation.Token);
        }
        catch (OperationCanceledException) when (_relayOperationCancellation.IsCancellationRequested) { }
    }

    private RelayConnectionOptions CreateRelayOptions(
        string deviceId)
    {
        return new RelayConnectionOptions(
                _settings.Relay.ServerAddress ?? string.Empty,
                _settings.Relay.RelayPort,
                AppSettingsService.UnprotectSecret(
                    _settings.Relay.ProtectedAccessToken),
                _settings.Relay.TlsCertificateSha256 ?? string.Empty,
                deviceId)
            .Validate();
    }

    private RelayOnlineDevice? GetSelectedRelayDevice() =>
        _relayDevicesList.SelectedItems.Count == 1
            ? _relayDevicesList.SelectedItems[0].Tag
                as RelayOnlineDevice
            : null;

    private bool IsRelayConfigured()
    {
        try
        {
            _ = CreateRelayOptions(
                _settings.Relay.DeviceId);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private bool IsCurrentViewerRelayConnection()
    {
        lock (_viewerReconnectLock)
        {
            return _viewerReconnectIntent?.Connection.RelayRoute is not null ||
                _pendingViewerConnection?.Connection.RelayRoute is not null;
        }
    }

    private void UpdateRelayServerSummary()
    {
        if (_relayServerSummaryLabel is null ||
            _relayServerSummaryLabel.IsDisposed)
        {
            return;
        }

        // Open the login controls on first use and logout. Routine refreshes
        // must not collapse the settings while the user is editing them.
        bool configured = IsRelayConfigured();
        if (_relayWasConfigured != configured)
        {
            _relayWasConfigured = configured;
            ShowRelaySettings(!configured);
        }
        if (!configured)
        {
            _relayServerSummaryLabel.Text =
                "尚未登录。请在中继设置中登录已有服务器，或首次部署。";
            _relayServerSummaryLabel.ForeColor = MutedTextColor;
            UpdateRelayActionState();
            return;
        }

        _relayServerSummaryLabel.Text =
            $"{_settings.Relay.ServerAddress}:{_settings.Relay.RelayPort}  ·  已保存登录  ·  " +
            $"本机 ID {_settings.Relay.DeviceId[..8]}";
        _relayServerSummaryLabel.ForeColor = SuccessTextColor;
        UpdateRelayActionState();
    }

    private void SetRelayStatus(
        string status,
        Color foreColor)
    {
        _relayStatusRevision++;
        _diagnosticLog.Append("RELAY", status);
        if (_relayStatusLabel is null ||
            _relayStatusLabel.IsDisposed)
        {
            return;
        }

        _relayStatusLabel.Text = status;
        _relayStatusLabel.ForeColor = foreColor;
        SetToolTip(_relayStatusLabel, status);
    }

    private async Task ToggleViewerAsync()
    {
        if (TryCancelViewerConnectionAction()) return;
        if (IsViewerReconnecting())
        {
            await CancelViewerReconnectAsync(
                disconnectClient: true,
                "已取消自动重连。");
            return;
        }

        bool disconnecting =
            _viewerClient.IsConnected;
        CancellationTokenSource? attempt = BeginViewerConnectionAction(disconnecting);
        CancellationToken cancellationToken = attempt?.Token ?? CancellationToken.None;
        try
        {
            if (disconnecting)
            {
                CaptureViewerTelemetrySnapshot(_viewerWindow);
                SetViewerStatus(
                    "正在断开远程连接...",
                    MutedTextColor);
                await DisconnectViewerByUserAsync();
            }
            else
            {
                if (string.IsNullOrWhiteSpace(_viewerHostBox.Text))
                {
                    await DiscoverHostsAsync(silent: false, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                SaveSettingsFromUi();
                var selected = SelectedDirectEndpoint();
                string? expectedId = selected?.DirectoryDeviceId is string id && _relayDirectEndpoints.Any(e => e.DeviceId == id) &&
                    (selected.IsRelayReported || selected.Capabilities.HasFlag(RemoteDeviceCapabilities.DeviceIdentity)) ? id : null;
                if (!await ResolveViewerEndpointAsync(cancellationToken)) return;
                cancellationToken.ThrowIfCancellationRequested();
                bool remoteStartAttempted = await EnsureRemoteHostReadyAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                PrepareViewerCapabilitiesForConnection();
                if (_viewerWindow is null || _viewerWindow.IsDisposed)
                {
                    BeginViewerTelemetrySession();
                }

                ViewerConnectionSnapshot BeginDirectConnection()
                {
                    var current = new ViewerConnectionSnapshot(_viewerHostBox.Text.Trim(), (int)_viewerPortBox.Value,
                        _viewerPasswordBox.Text, ViewerVideoMode.Automatic) { ExpectedDeviceId = expectedId };
                    _pendingViewerConnection = new PendingViewerConnection(current);
                    _viewerReconnectQualification.BeginManualConnection(current);
                    return current;
                }
                var snapshot = BeginDirectConnection();
                SetViewerStatus(
                    FormatViewerConnectingStatus(
                        _viewerHostBox.Text,
                        (int)_viewerPortBox.Value),
                    MutedTextColor);
                try
                {
                    await ConnectViewerAsync(snapshot, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                    !remoteStartAttempted && IsConnectionFailureForRemoteStartRetry(ex))
                {
                    if (!await TryDirectRemoteStartAsync(cancellationToken))
                    {
                        throw;
                    }

                    snapshot = BeginDirectConnection();
                    SetViewerStatus(
                        FormatViewerConnectingStatus(
                            _viewerHostBox.Text,
                            (int)_viewerPortBox.Value),
                        MutedTextColor);
                    await ConnectViewerAsync(snapshot, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                ShowViewerWindow();
                RememberCurrentViewerDevice();
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            await CompleteCancelledViewerConnectionAsync();
        }
        catch (Exception ex)
        {
            if (!disconnecting)
            {
                _pendingViewerConnection = null;
            }

            if (!_isClosing && !IsDisposed)
            {
                string actionName =
                    disconnecting
                        ? "断开远程"
                        : "连接远程";
                SetViewerStatus(
                    $"{(disconnecting ? "断开" : "连接")}失败：{ex.Message}",
                    DangerColor);
                MessageBox.Show(
                    this,
                    ex.Message,
                    actionName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        finally
        {
            EndViewerConnectionAction(attempt);
        }
    }

    private async Task ConnectViewerAsync(ViewerConnectionSnapshot connection, CancellationToken cancellationToken)
    {
        await _viewerClient.ConnectDirectAsync(connection, cancellationToken);
        bool deviceInfoReceived =
            await _viewerClient.WaitForCurrentDeviceInfoAsync(
                RemoteViewerClient.DeviceInfoHandshakeTimeout,
                cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!deviceInfoReceived)
        {
            await _viewerClient.DisconnectAsync();
            throw new TimeoutException(
                "连接握手后未收到被控端设备信息。");
        }
    }

    private void BeginViewerTelemetrySession()
    {
        lock (_viewerTelemetryLock)
        {
            _viewerTelemetryWindow = null;
            _lastViewerRenderTelemetry = null;
            _lastViewerTelemetryIntentGeneration = long.MinValue;
            _lastViewerTelemetryConnectionGeneration = long.MinValue;
            _viewerTelemetryFinalized = false;
        }

        Interlocked.Exchange(
            ref _lastAcceptedViewerConnectionGeneration,
            long.MinValue);
    }

    private long GetCurrentViewerTelemetryIntentGeneration()
    {
        lock (_viewerReconnectLock)
        {
            return _viewerReconnectIntent?.Generation ?? long.MinValue;
        }
    }

    private void RegisterViewerTelemetryConnection(
        long connectionGeneration,
        long intentGeneration)
    {
        if (connectionGeneration == long.MinValue)
        {
            return;
        }

        // DeviceInfoUpdated is raised by the client's receive loop. Keep all
        // WinForms window access on the UI thread; a queued registration is
        // still fenced by the accepted transport generation below.
        if (InvokeRequired)
        {
            if (_isClosing || IsDisposed || !IsHandleCreated)
            {
                return;
            }

            try
            {
                BeginInvoke((Action)(() =>
                    RegisterViewerTelemetryConnection(
                        connectionGeneration,
                        intentGeneration)));
            }
            catch (Exception ex) when (
                ex is InvalidOperationException or
                    ObjectDisposedException)
            {
            }

            return;
        }

        if (_isClosing || IsDisposed ||
            Volatile.Read(
                ref _lastAcceptedViewerConnectionGeneration) !=
                connectionGeneration)
        {
            return;
        }

        RemoteViewerWindow? window = _viewerWindow;
        if (window is null || window.IsDisposed)
        {
            return;
        }

        long currentIntentGeneration =
            GetCurrentViewerTelemetryIntentGeneration();
        if (intentGeneration == long.MinValue)
        {
            intentGeneration = currentIntentGeneration;
        }
        else if (currentIntentGeneration != long.MinValue &&
            intentGeneration != currentIntentGeneration)
        {
            // A delayed DeviceInfo registration must not attach an old
            // reconnect intent to a newer UI lifecycle.
            return;
        }

        lock (_viewerTelemetryLock)
        {
            if (_viewerTelemetryWindow is not null &&
                !ReferenceEquals(_viewerTelemetryWindow, window))
            {
                _lastViewerRenderTelemetry = null;
                _lastViewerTelemetryIntentGeneration =
                    long.MinValue;
                _lastViewerTelemetryConnectionGeneration =
                    long.MinValue;
                _viewerTelemetryFinalized = false;
            }

            _viewerTelemetryWindow = window;
            if (intentGeneration == long.MinValue &&
                _lastViewerTelemetryIntentGeneration !=
                    long.MinValue)
            {
                intentGeneration =
                    _lastViewerTelemetryIntentGeneration;
            }

            if (_lastViewerTelemetryIntentGeneration !=
                    long.MinValue &&
                intentGeneration != long.MinValue &&
                intentGeneration <
                    _lastViewerTelemetryIntentGeneration)
            {
                return;
            }

            if (_lastViewerTelemetryConnectionGeneration !=
                    long.MinValue &&
                connectionGeneration <
                    _lastViewerTelemetryConnectionGeneration)
            {
                return;
            }

            if (_lastViewerTelemetryConnectionGeneration !=
                    connectionGeneration ||
                _lastViewerTelemetryIntentGeneration !=
                    intentGeneration)
            {
                _lastViewerTelemetryConnectionGeneration =
                    connectionGeneration;
                _lastViewerTelemetryIntentGeneration =
                    intentGeneration;
                // A new transport generation on the same window starts a
                // fresh lifecycle segment, while the cumulative snapshot is
                // retained until the next diagnostic capture.
                _viewerTelemetryFinalized = false;
            }
        }
    }

    private void CaptureViewerTelemetrySnapshot(
        RemoteViewerWindow? window,
        ViewerReconnectIntent? expectedIntent = null)
    {
        // Only the window currently owned by MainForm may publish telemetry.
        // A delayed FormClosed callback for an older window must not be tagged
        // with the newer connection's live generations.
        if (window is null ||
            !ReferenceEquals(_viewerWindow, window) ||
            window.IsDisposed)
        {
            return;
        }

        long liveIntentGeneration = expectedIntent?.Generation ??
            GetCurrentViewerTelemetryIntentGeneration();
        ViewerConnectionSnapshot? sourceConnection =
            GetViewerTelemetrySourceConnection(
                expectedIntent,
                liveIntentGeneration);
        if (sourceConnection is null)
        {
            return;
        }

        long liveConnectionGeneration = Volatile.Read(
            ref _lastAcceptedViewerConnectionGeneration);

        lock (_viewerTelemetryLock)
        {
            if (_viewerTelemetryWindow is not null &&
                !ReferenceEquals(_viewerTelemetryWindow, window))
            {
                // A new window is a new telemetry lifetime. Never merge a
                // disposed/previous window's counters into it.
                _lastViewerRenderTelemetry = null;
                _lastViewerTelemetryIntentGeneration =
                    long.MinValue;
                _lastViewerTelemetryConnectionGeneration =
                    long.MinValue;
                _viewerTelemetryFinalized = false;
            }

            _viewerTelemetryWindow = window;
            long intentGeneration = liveIntentGeneration;
            long connectionGeneration = liveConnectionGeneration;
            if (intentGeneration == long.MinValue)
            {
                intentGeneration =
                    _lastViewerTelemetryIntentGeneration;
            }

            if (connectionGeneration == long.MinValue)
            {
                connectionGeneration =
                    _lastViewerTelemetryConnectionGeneration;
            }

            // An explicitly supplied intent identifies the callback that is
            // allowed to finalize this segment. Do not let a delayed callback
            // from an older reconnect intent capture the newer window.
            if (expectedIntent is not null &&
                _lastViewerTelemetryIntentGeneration !=
                    long.MinValue &&
                _lastViewerTelemetryIntentGeneration !=
                    expectedIntent.Generation)
            {
                return;
            }

            // A window that has not yet passed the authenticated DeviceInfo
            // fence has no reliable session identity. Do not publish its
            // counters as if they belonged to a completed viewer session.
            if (connectionGeneration == long.MinValue ||
                intentGeneration == long.MinValue)
            {
                return;
            }

            bool sameIdentity =
                _lastViewerTelemetryIntentGeneration ==
                    intentGeneration &&
                _lastViewerTelemetryConnectionGeneration ==
                    connectionGeneration;
            if (_viewerTelemetryFinalized && sameIdentity)
            {
                return;
            }

            if (_lastViewerTelemetryIntentGeneration !=
                    long.MinValue &&
                intentGeneration != long.MinValue &&
                intentGeneration <
                    _lastViewerTelemetryIntentGeneration)
            {
                return;
            }

            if (_lastViewerTelemetryConnectionGeneration !=
                    long.MinValue &&
                connectionGeneration != long.MinValue &&
                connectionGeneration <
                    _lastViewerTelemetryConnectionGeneration)
            {
                return;
            }

            try
            {
                RemoteViewerRenderTelemetrySnapshot snapshot =
                    window.CollectRenderTelemetrySnapshot(
                        includeLatencyDistributions: true);
                _lastViewerRenderTelemetry = new(
                    sourceConnection.Host,
                    sourceConnection.Port,
                    sourceConnection.VideoMode,
                    intentGeneration,
                    connectionGeneration,
                    DateTimeOffset.UtcNow,
                    CloneViewerTelemetrySnapshot(snapshot),
                    IsWindowLifetimeCumulative: true);
                _lastViewerTelemetryIntentGeneration =
                    intentGeneration;
                _lastViewerTelemetryConnectionGeneration =
                    connectionGeneration;
                _viewerTelemetryFinalized = true;
            }
            catch (Exception ex) when (
                ex is InvalidOperationException or
                    ObjectDisposedException)
            {
                // The window may be tearing down on the UI thread. A later
                // FormClosed/Dispose callback can retry while it is alive.
            }
        }
    }

    private ViewerConnectionSnapshot?
        GetViewerTelemetrySourceConnection(
            ViewerReconnectIntent? expectedIntent,
            long intentGeneration)
    {
        if (expectedIntent is not null)
        {
            return expectedIntent.Generation == intentGeneration
                ? expectedIntent.Connection
                : null;
        }

        lock (_viewerReconnectLock)
        {
            return _viewerReconnectIntent is { } currentIntent &&
                currentIntent.Generation == intentGeneration
                    ? currentIntent.Connection
                    : null;
        }
    }

    private ViewerRenderTelemetryReport?
        GetViewerTelemetryForDiagnostics()
    {
        lock (_viewerTelemetryLock)
        {
            if (_lastViewerRenderTelemetry is not { } report)
            {
                return null;
            }

            return report with
            {
                Snapshot = CloneViewerTelemetrySnapshot(
                    report.Snapshot)
            };
        }
    }

    private static RemoteViewerRenderTelemetrySnapshot
        CloneViewerTelemetrySnapshot(
            RemoteViewerRenderTelemetrySnapshot value)
    {
        return new(
            value.DirectHardwarePresentedFrames,
            value.DirectHardwareOccludedFrames,
            value.DirectHardwareSkippedFrames,
            value.DirectHardwarePresentationFailures,
            value.DirectPresentationQualificationAttempts,
            value.DirectPresentationQualificationSuccesses,
            value.DirectPresentationQualificationFailures,
            value.JpegFallbackRequested,
            value.TotalDirectHardwareDecodeMilliseconds,
            value.TotalDirectHardwareDecodeToPresentMilliseconds,
            value.TotalDirectHardwareReceiveToPresentMilliseconds,
            value.MaximumDirectHardwareReceiveToPresentMilliseconds,
            CloneLatencyHistogram(value.DirectHardwareDecodeLatency),
            CloneLatencyHistogram(
                value.DirectHardwareDecodeToPresentLatency),
            CloneLatencyHistogram(
                value.DirectHardwareReceiveToPresentLatency),
            value.DirectHardwarePathDisabled,
            value.LastDirectHardwareFailureDetail,
            value.LastRenderedDecoderBackend);
    }

    private static FixedLatencyHistogramSnapshot CloneLatencyHistogram(
        FixedLatencyHistogramSnapshot value)
    {
        long[]? buckets = value.Buckets is { } source
            ? source.ToArray()
            : null;
        return new(
            buckets,
            value.BucketWidthMilliseconds,
            value.CumulativeMaximumMilliseconds);
    }

    private void CancelViewerReconnectIntent(
        bool manualDisconnect = true)
    {
        ViewerReconnectIntent? cancelled;
        lock (_viewerReconnectLock)
        {
            cancelled = _viewerReconnectIntent;
            _viewerReconnectIntent = null;
            _viewerReconnectTask = null;
            _viewerReconnectRequested = false;
            _viewerReconnectConnecting = false;
            ++_nextViewerReconnectGeneration;
        }

        if (manualDisconnect)
        {
            _viewerReconnectQualification
                .CancelForManualDisconnect();
        }
        else if (cancelled is not null)
        {
            _viewerReconnectQualification
                .ClearActiveIntent(
                    cancelled.Generation);
        }
        _pendingViewerConnection = null;

        TryCancelViewerReconnectIntent(cancelled);
    }

    private async Task CancelViewerReconnectAsync(
        bool disconnectClient,
        string? status)
    {
        CancelViewerReconnectIntent();
        if (disconnectClient)
        {
            try
            {
                await _viewerClient.DisconnectAsync();
            }
            catch (Exception ex) when (
                ex is IOException or
                    SocketException or
                    ObjectDisposedException or
                    InvalidOperationException)
            {
            }
        }

        if (_isClosing || IsDisposed)
        {
            return;
        }

        _viewerActionInProgress = false;
        _viewerActionDisconnecting = false;
        SetViewerConnectionInputsEnabled(true);
        ApplyViewerCapabilityState(connected: false);
        UpdateViewerActionState();
        if (!string.IsNullOrWhiteSpace(status))
        {
            SetViewerStatus(status, MutedTextColor);
        }
    }

    private bool IsViewerReconnecting()
    {
        lock (_viewerReconnectLock)
        {
            return _viewerReconnectIntent is not null &&
                (_viewerReconnectRequested ||
                    _viewerReconnectConnecting ||
                    _viewerReconnectTask is { IsCompleted: false });
        }
    }

    private bool IsCurrentViewerReconnectIntent(
        ViewerReconnectIntent intent)
    {
        lock (_viewerReconnectLock)
        {
            return ReferenceEquals(
                    _viewerReconnectIntent,
                    intent) &&
                !intent.Cancellation.IsCancellationRequested;
        }
    }

    private static void TryCancelViewerReconnectIntent(
        ViewerReconnectIntent? intent)
    {
        if (intent is null)
        {
            return;
        }

        try
        {
            intent.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void CancelAndDisposeViewerReconnectIntent(
        ViewerReconnectIntent? intent)
    {
        if (intent is null)
        {
            return;
        }

        TryCancelViewerReconnectIntent(intent);
        intent.Dispose();
    }

    private async Task<bool> EnsureRemoteHostReadyAsync(CancellationToken cancellationToken)
    {
        RemoteDeviceListItem? device = GetSelectedRemoteDevice();
        if (device is null ||
            device.IsSavedOnly || device.IsRelayReported ||
            device.IsHostRunning ||
            !string.Equals(device.Address, _viewerHostBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!device.CanRemoteStart)
        {
            if (string.Equals(device.Platform, RemoteDevicePlatforms.Android, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("已扫描到 Android App，但手机端尚未启动被控端。请在手机上设置设备密钥、点击“启动被控端”并授权屏幕录制后再连接。");
            }

            throw new InvalidOperationException("对方软件已运行，但未启用远程启动被控端。");
        }

        SetViewerStatus($"正在请求 {device.MachineName} 启动被控端...", MutedTextColor);
        RemoteStartResult result = await NetworkDiscoveryService.RequestRemoteStartAsync(
            device.Address,
            (int)_viewerPortBox.Value,
            _viewerPasswordBox.Text,
            TimeSpan.FromSeconds(4),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (!result.Success)
        {
            throw new InvalidOperationException(result.Message);
        }

        _viewerPortBox.Value = ClampToRange(result.Port, _viewerPortBox);
        SetViewerStatus(result.Message, SuccessTextColor);
        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        return true;
    }

    private async Task<bool> TryDirectRemoteStartAsync(CancellationToken cancellationToken)
    {
        string address = _viewerHostBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(address) ||
            string.IsNullOrWhiteSpace(_viewerPasswordBox.Text))
        {
            return false;
        }

        SetViewerStatus($"正在对 {address} 定向请求远程启动...", MutedTextColor);
        try
        {
            RemoteStartResult result = await NetworkDiscoveryService.RequestRemoteStartAsync(
                address,
                (int)_viewerPortBox.Value,
                _viewerPasswordBox.Text,
                TimeSpan.FromSeconds(3),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (!result.Success)
            {
                SetViewerStatus(result.Message, DangerColor);
                return false;
            }

            _viewerPortBox.Value = ClampToRange(result.Port, _viewerPortBox);
            SetViewerStatus(result.Message, SuccessTextColor);
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or SocketException or ObjectDisposedException)
        {
            SetViewerStatus($"定向远程启动失败：{ex.Message}", MutedTextColor);
            return false;
        }
    }

    internal static bool IsConnectionFailureForRemoteStartRetry(Exception ex)
    {
        return ex is not RemoteSessionRejectedException &&
            ex is TimeoutException or SocketException or IOException;
    }

    private async Task RefreshManualHostStatusAsync()
    {
        string address = _viewerHostBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        int port = (int)_viewerPortBox.Value;
        RemoteDeviceListItem? selectedDevice = GetSelectedRemoteDevice();
        if (selectedDevice is not null &&
            !selectedDevice.IsSavedOnly && !selectedDevice.IsRelayReported &&
            selectedDevice.Port == port &&
            string.Equals(selectedDevice.Address, address, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        SetViewerStatus($"正在探测 {NetworkUtils.FormatEndpoint(address, port)} 状态...", MutedTextColor);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            IReadOnlyList<DiscoveredHost> discoveredHosts = await NetworkDiscoveryService.DiscoverAsync(
                TimeSpan.FromMilliseconds(650),
                timeout.Token,
                [address],
                hostProbePort: port);
            IReadOnlyList<DiscoveredHost> hosts = RemoveLocalDiscoveredHosts(discoveredHosts, out _);
            if (hosts.Count == 0)
            {
                return;
            }

            UpdateDiscoveredHosts(MergeDiscoveredHosts(_lastDiscoveredHosts, hosts), silent: true);
            RemoteDeviceListItem? refreshedDevice = GetSelectedRemoteDevice();
            if (refreshedDevice is not null &&
                !refreshedDevice.CanOpenViewerNow &&
                refreshedDevice.Port == port &&
                string.Equals(refreshedDevice.Address, address, StringComparison.OrdinalIgnoreCase))
            {
                SetViewerStatus(refreshedDevice.GetBlockedActionHint(), DangerColor);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
        }
    }

    private async Task DiagnoseConnectionAsync()
    {
        if (_viewerClient.IsConnected || _isClosing || IsDisposed)
        {
            return;
        }

        string address = _viewerHostBox.Text.Trim();
        int port = (int)_viewerPortBox.Value;
        IReadOnlyList<DiscoveredHost> hosts = Array.Empty<DiscoveredHost>();
        IReadOnlyList<RemoteDeskTcpProbeResult> tcpProbeResults = Array.Empty<RemoteDeskTcpProbeResult>();

        _diagnoseConnectionButton.Enabled = false;
        _discoverHostsButton.Enabled = false;
        SetViewerStatus("正在诊断连接环境...", MutedTextColor);

        try
        {
            if (!string.IsNullOrWhiteSpace(address))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                IReadOnlyList<DiscoveredHost> discoveredHosts = await NetworkDiscoveryService.DiscoverAsync(
                    TimeSpan.FromMilliseconds(900),
                    timeout.Token,
                    [address],
                    hostProbePort: port);
                hosts = RemoveLocalDiscoveredHosts(discoveredHosts, out _);
                DiscoveredHost? compatibleTarget =
                    ConnectionDiagnostics.FindTargetHost(
                        address,
                        port,
                        hosts);
                if (compatibleTarget is not null &&
                    RemotePortPolicy
                        .AreCompatibleHostPorts(
                            port,
                            compatibleTarget.Port))
                {
                    port =
                        compatibleTarget.Port;
                }

                IReadOnlyList<IPAddress> probeAddresses = await NetworkDiscoveryService.ResolveDirectProbeAddressesAsync(
                    [address],
                    timeout.Token);
                tcpProbeResults = await NetworkDiscoveryService.ProbeRemoteDeskTcpAsync(
                    probeAddresses,
                    port,
                    TimeSpan.FromMilliseconds(900),
                    timeout.Token);
                if (hosts.Count > 0)
                {
                    UpdateDiscoveredHosts(MergeDiscoveredHosts(_lastDiscoveredHosts, hosts), silent: true);
                }
            }
            else
            {
                hosts = RemoveLocalDiscoveredHosts(_lastDiscoveredHosts, out _);
            }

            string report = ConnectionDiagnostics.BuildReport(
                address,
                port,
                ViewerVideoMode.Automatic,
                FfmpegH264Decoder.AvailablePath,
                NetworkUtils.GetLocalAddresses(),
                hosts,
                tcpProbeResults,
                hasNativeHardwareDecoder:
                    MediaFoundationD3D11H264Decoder
                        .IsPlatformPotentiallySupported,
                renderTelemetry:
                    GetViewerTelemetryForDiagnostics());
            SetViewerStatus(report, GetDiagnosticStatusColor(report));
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
            string report = ConnectionDiagnostics.BuildReport(
                address,
                port,
                ViewerVideoMode.Automatic,
                FfmpegH264Decoder.AvailablePath,
                NetworkUtils.GetLocalAddresses(),
                Array.Empty<DiscoveredHost>(),
                tcpProbeResults,
                hasNativeHardwareDecoder:
                    MediaFoundationD3D11H264Decoder
                        .IsPlatformPotentiallySupported,
                renderTelemetry:
                    GetViewerTelemetryForDiagnostics());
            SetViewerStatus($"{report}{Environment.NewLine}探测异常：{ex.Message}", DangerColor);
        }
        finally
        {
            if (!_isClosing &&
                !IsDisposed &&
                !_viewerClient.IsConnected &&
                !_viewerActionInProgress)
            {
                _diagnoseConnectionButton.Enabled = true;
                _discoverHostsButton.Enabled = true;
            }
        }
    }

    private static Color GetDiagnosticStatusColor(string report)
    {
        return report.Contains("未发现该地址", StringComparison.Ordinal) ||
            report.Contains(
                "更新显卡驱动、安装 ffmpeg",
                StringComparison.Ordinal) ||
            report.Contains("未读取到可用 IPv4", StringComparison.Ordinal) ||
            report.Contains("目标未解析到 IPv4", StringComparison.Ordinal) ||
            report.Contains("端口打开但不是 RemoteDesk", StringComparison.Ordinal) ||
            report.Contains("连接失败", StringComparison.Ordinal) ||
            report.Contains("超时", StringComparison.Ordinal)
            ? DangerColor
            : MutedTextColor;
    }

    private void ShowViewerWindow()
    {
        _ = _viewerClient.SetScreenStreamPausedAsync(false);
        string title = GetViewerWindowTitle();
        if (_viewerWindow is not null && !_viewerWindow.IsDisposed)
        {
            _viewerWindow.ConfigureScreenWindows(title, OpenAdditionalScreenAsync, TryActivateAdditionalScreen);
            _viewerWindow.ShowIndependentWindow();
            return;
        }

        string remotePlatform =
            GetCurrentRemotePlatform();
        var viewerWindow = new RemoteViewerWindow(
            _viewerClient,
            title,
            CanConnectedViewer(RemoteDeviceCapabilities.InputControl),
            CanConnectedViewer(RemoteDeviceCapabilities.ClipboardText),
            CanConnectedViewer(RemoteDeviceCapabilities.FileReceive),
            CanConnectedViewer(RemoteDeviceCapabilities.FileDropPaste),
            CanConnectedViewer(RemoteDeviceCapabilities.FileSend),
            string.Equals(
                remotePlatform,
                RemoteDevicePlatforms.Android,
                StringComparison.OrdinalIgnoreCase));
        viewerWindow.ConfigureScreenWindows(title, OpenAdditionalScreenAsync, TryActivateAdditionalScreen);
        viewerWindow.SetRemotePlatform(
            remotePlatform);
        viewerWindow.SetCaptureTargets(
            _viewerCaptureTargetBox.Items
                .OfType<CaptureTargetInfo>()
                .ToArray(),
            (_viewerCaptureTargetBox.SelectedItem as
                CaptureTargetInfo)?.Id);
        viewerWindow.SetCaptureTargetSelectionEnabled(
            CanConnectedViewer(
                RemoteDeviceCapabilities
                    .CaptureTargetSelection));
        _viewerWindow = viewerWindow;
        RegisterViewerTelemetryConnection(
            Volatile.Read(
                ref _lastAcceptedViewerConnectionGeneration),
            GetCurrentViewerTelemetryIntentGeneration());
        viewerWindow.FormClosed += async (_, _) => await ViewerWindowClosedAsync(viewerWindow);
        // A remote desktop is a workspace, not a dialog owned by the launcher.
        // MainForm.Dispose explicitly closes it when the application exits.
        viewerWindow.ShowIndependentWindow();
    }

    private string GetViewerWindowTitle()
    {
        ViewerConnectionSnapshot? connection;
        lock (_viewerReconnectLock)
        {
            connection = _pendingViewerConnection?.Connection ?? _viewerReconnectIntent?.Connection;
        }
        string? sharedName = connection?.RelayRoute is { } route
            ? _relayDevicesList.Items.Cast<ListViewItem>().Select(item => item.Tag).OfType<RelayOnlineDevice>()
                .FirstOrDefault(device => RemoteDeviceIdentity.Same(device.DeviceId, route.DeviceId))?.MachineName
            : null;
        if (sharedName is null && RemoteDeviceIdentity.Normalize(connection?.RelayRoute?.DeviceId ?? _lastConnectedDeviceInfo?.DeviceId) is string id)
            _settings.Relay.SharedDeviceNames.TryGetValue(id, out sharedName);
        return ViewerWindowTitle.Format(connection, _lastConnectedDeviceInfo, sharedName);
    }

    private async Task ViewerWindowClosedAsync(RemoteViewerWindow closedWindow)
    {
        // FormClosed can be delivered after MainForm has already replaced the
        // viewer window. Such a stale callback must not clear a newer
        // telemetry session, cancel its reconnect intent, or disconnect its
        // transport.
        if (!ReferenceEquals(_viewerWindow, closedWindow))
        {
            return;
        }

        CaptureViewerTelemetrySnapshot(closedWindow);
        _viewerWindow = null;

        // Keep the controller connection (and its ephemeral screen group) alive
        // until the last independent screen window closes.
        if (!closedWindow.ClosedFromDisconnect && !_isClosing && _additionalScreens.Count > 0)
        {
            await _viewerClient.SetScreenStreamPausedAsync(true);
            return;
        }

        if (!ShouldDisconnectViewerAfterWindowClosed(
            closedWindow.ClosedFromDisconnect,
            _isClosing,
            IsDisposed,
            _viewerClient.IsConnected))
        {
            if (!closedWindow.ClosedFromDisconnect && !_isClosing && !IsDisposed)
                CancelViewerReconnectIntent();
            return;
        }

        SetViewerStatus("远程窗口已关闭，正在断开连接...", MutedTextColor);
        UpdateViewerActionState();
        try
        {
            await DisconnectViewerByUserAsync();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            if (!_isClosing && !IsDisposed)
            {
                SetViewerStatus($"远程窗口关闭后断开失败：{ex.Message}", DangerColor);
            }
        }
    }

    internal static bool ShouldDisconnectViewerAfterWindowClosed(
        bool closedFromDisconnect,
        bool isClosing,
        bool isDisposed,
        bool viewerConnected)
    {
        return viewerConnected &&
            !closedFromDisconnect &&
            !isClosing &&
            !isDisposed;
    }

    private string GetCurrentRemotePlatform()
    {
        if (!string.IsNullOrWhiteSpace(
                _lastConnectedDeviceInfo?.Platform))
        {
            return RemoteDevicePlatforms.Normalize(
                _lastConnectedDeviceInfo.Platform,
                RemoteDevicePlatforms.Windows);
        }

        RemoteDeviceListItem? selectedDevice = GetSelectedRemoteDevice();
        return selectedDevice is not null &&
            string.Equals(selectedDevice.Address, _viewerHostBox.Text.Trim(), StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(selectedDevice.Platform)
                ? RemoteDevicePlatforms.Normalize(
                    selectedDevice.Platform,
                    RemoteDevicePlatforms.Windows)
                : RemoteDevicePlatforms.Windows;
    }

    private void CloseViewerWindowFromDisconnect()
    {
        CloseAdditionalScreens();
        RemoteViewerWindow? window = _viewerWindow;
        if (window is null || window.IsDisposed)
        {
            return;
        }

        CaptureViewerTelemetrySnapshot(window);
        _viewerWindow = null;
        try
        {
            window.CloseAfterDisconnect();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private async Task DiscoverHostsAsync(bool silent, CancellationToken cancellationToken = default)
    {
        if (_viewerClient.IsConnected || _isClosing || IsDisposed)
        {
            return;
        }

        var scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? previousScan = _discoveryScanCancellation;
        _discoveryScanCancellation = scanCancellation;
        try
        {
            previousScan?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _discoverHostsButton.Enabled = false;
        if (!silent)
        {
            SetViewerStatus("正在探测局域网、中继上报和已保存的设备地址…", MutedTextColor);
        }

        try
        {
            int hostProbePort = (int)_viewerPortBox.Value;
            IReadOnlyList<DiscoveryProbeTarget> probeTargets = GetDiscoveryProbeTargets();
            // Both adapter enumeration (before the first await) and filtering
            // local addresses synchronously query Windows network state. Keep
            // them off the UI thread, including during automatic refreshes.
            var (hosts, ignoredLocalHosts) = await Task.Run(async () =>
            {
                IReadOnlyList<DiscoveredHost> discoveredHosts = await NetworkDiscoveryService.DiscoverAsync(
                    TimeSpan.FromMilliseconds(900),
                    scanCancellation.Token,
                    hostProbePort: hostProbePort,
                    directTargets: probeTargets,
                    includeDirectedTcpProbes: false).ConfigureAwait(false);
                IReadOnlyList<DiscoveredHost> remoteHosts = RemoveLocalDiscoveredHosts(discoveredHosts, out int ignored);
                return (remoteHosts, ignored);
            }, scanCancellation.Token);

            if (scanCancellation.IsCancellationRequested || _isClosing || IsDisposed)
            {
                return;
            }

            UpdateDiscoveredHosts(hosts, silent);
            if (!silent)
            {
                int pending = _discoveredHostsBox.Items.OfType<RemoteDeviceListItem>().Count(d => d.IsRelayReported);
                SetViewerStatus(pending > 0 ? $"本机探测到 {hosts.Count} 条直连记录，另有 {pending} 台设备已通过中继上报地址。" :
                    GetDiscoveryStatus(hosts.Count, ignoredLocalHosts),
                    hosts.Count == 0 ? MutedTextColor : SuccessTextColor);
            }
        }
        catch (OperationCanceledException) when (scanCancellation.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (scanCancellation.IsCancellationRequested || _isClosing || IsDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                SetViewerStatus($"扫描失败：{ex.Message}", DangerColor);
            }
        }
        finally
        {
            bool isCurrentScan = ReferenceEquals(_discoveryScanCancellation, scanCancellation);
            if (isCurrentScan)
            {
                _discoveryScanCancellation = null;
            }

            scanCancellation.Dispose();
            if (isCurrentScan &&
                !_isClosing &&
                !IsDisposed &&
                !_viewerClient.IsConnected &&
                !_viewerActionInProgress)
            {
                _discoverHostsButton.Enabled = true;
            }
        }
    }

    private static IReadOnlyList<DiscoveredHost> RemoveLocalDiscoveredHosts(
        IReadOnlyList<DiscoveredHost> hosts,
        out int ignoredLocalHosts)
    {
        var localAddresses = NetworkUtils.GetLocalAddresses()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remoteHosts = new List<DiscoveredHost>(hosts.Count);
        ignoredLocalHosts = 0;

        foreach (DiscoveredHost host in hosts)
        {
            if (IsLocalDiscoveredHost(host, localAddresses))
            {
                ignoredLocalHosts++;
                continue;
            }

            remoteHosts.Add(host);
        }

        return remoteHosts;
    }

    private static bool IsLocalDiscoveredHost(DiscoveredHost host, HashSet<string> localAddresses)
    {
        return RemoteDeviceIdentity.Same(host.DeviceId, RemoteDeviceIdentity.LocalId) ||
            NetworkUtils.IsLikelyLocalEndpoint(host.Address, host.MachineName, localAddresses);
    }

    private static string GetDiscoveryStatus(int remoteHostCount, int ignoredLocalHostCount)
    {
        if (remoteHostCount > 0 && ignoredLocalHostCount > 0)
        {
            return $"发现 {remoteHostCount} 台远端 RemoteDesk，已忽略本机 {ignoredLocalHostCount} 条。";
        }

        if (remoteHostCount > 0)
        {
            return $"发现 {remoteHostCount} 台远端 RemoteDesk。";
        }

        if (ignoredLocalHostCount > 0)
        {
            return "只发现本机，已忽略；请确认对方软件已打开并允许防火墙访问。";
        }

        return "未发现其他 RemoteDesk，请确认对方软件已打开并允许防火墙访问。";
    }

    private IReadOnlyList<DiscoveryProbeTarget> GetDiscoveryProbeTargets()
    {
        var localAddresses = NetworkUtils.GetLocalAddresses()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return BuildDiscoveryProbeTargets(
            _viewerHostBox.Text,
            (int)_viewerPortBox.Value,
            GetRecentDevices(),
            localAddresses, _relayDirectEndpoints);
    }

    internal static IReadOnlyList<DiscoveryProbeTarget> BuildDiscoveryProbeTargets(
        string? manualAddress,
        int manualPort,
        IEnumerable<SavedRemoteDevice>? recentDevices,
        IReadOnlySet<string> localAddresses,
        IReadOnlyList<RelayDirectEndpoint>? relayEndpoints = null)
    {
        var targets = new List<DiscoveryProbeTarget>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddTarget(string? address, int port, string? machineName)
        {
            if (targets.Count >= MaxDiscoveryProbeTargets ||
                string.IsNullOrWhiteSpace(address) ||
                port <= 0 ||
                port > IPEndPoint.MaxPort)
            {
                return;
            }

            string trimmedAddress = address.Trim();
            if (NetworkUtils.IsLikelyLocalEndpoint(trimmedAddress, machineName ?? trimmedAddress, localAddresses))
            {
                return;
            }

            string key = MakeDeviceKey(trimmedAddress, port);
            if (!seenKeys.Add(key))
            {
                return;
            }

            targets.Add(new DiscoveryProbeTarget(trimmedAddress, port));
        }

        AddTarget(manualAddress, manualPort, null);
        var reported = (relayEndpoints ?? []).Where(e => !NetworkUtils.IsLikelyLocalEndpoint(e.Address, null, localAddresses))
            .GroupBy(e => e.DeviceId).ToArray();
        // Give each advertised device one slot before trying secondary adapters.
        foreach (var device in reported) AddTarget(device.First().Address, device.First().Port, null);
        foreach (SavedRemoteDevice device in (recentDevices ?? [])
            .Where(IsValidSavedRemoteDevice)
            .OrderByDescending(device => device.LastConnectedAt))
        {
            AddTarget(device.Address, device.Port, device.MachineName);
        }
        foreach (var device in reported)
            foreach (var endpoint in device.Skip(1)) AddTarget(endpoint.Address, endpoint.Port, null);

        return targets;
    }

    private void CancelDiscoveryScan()
    {
        try
        {
            _discoveryScanCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void UpdateDiscoveredHosts(IReadOnlyList<DiscoveredHost> hosts, bool silent)
    {
        _lastDiscoveredHosts = hosts;
        IReadOnlyList<RemoteDeviceListItem> devices = BuildRemoteDeviceList(hosts);
        string currentAddress = _viewerHostBox.Text.Trim();
        int currentPort =
            (int)_viewerPortBox.Value;
        RemoteDeviceListItem? previous = GetSelectedRemoteDevice();
        string? selectedIdentity = _viewerClient.IsConnected ? _lastConnectedDeviceInfo?.DeviceId :
            previous is not null && previous.Port == currentPort &&
            string.Equals(previous.Address, currentAddress, StringComparison.OrdinalIgnoreCase) ? previous.DeviceId : null;
        RemoteDeviceListItem? selected = devices.FirstOrDefault(device => RemoteDeviceIdentity.Same(device.DeviceId, selectedIdentity)) ??
            devices.FirstOrDefault(device => device.Port == currentPort &&
            string.Equals(device.Address, currentAddress, StringComparison.OrdinalIgnoreCase)) ?? devices.FirstOrDefault(device =>
            string.Equals(device.Address, currentAddress, StringComparison.OrdinalIgnoreCase)) ?? devices.FirstOrDefault();

        if (previous?.IsRelayReported == true && selectedIdentity is not null &&
            !RemoteDeviceIdentity.Same(selected?.DeviceId, selectedIdentity) && !_viewerClient.IsConnected && !_viewerActionInProgress)
        {
            _viewerPasswordBox.Clear();
            _viewerPasswordBox.PlaceholderText = "设备密钥";
            _directKeyDevice = null;
            _selectedHistoryDevice = null;
            selected = null;
        }

        _updatingDiscoveredHosts = true;
        try
        {
            UpdateDirectDeviceLists(_discoveredHostsBox, _discoveredHostsList, devices, selected);
        }
        finally
        {
            _updatingDiscoveredHosts = false;
        }

        bool followAddress = selected is not null && previous is not null && selectedIdentity is not null &&
            RemoteDeviceIdentity.Same(selected.DeviceId, selectedIdentity) && (selected.IsRelayReported || previous.IsRelayReported) &&
            (selected.Port != currentPort || !DirectSshTarget.SameHost(selected.Address, currentAddress)) &&
            !_viewerActionInProgress && !_viewerClient.IsConnected;
        if (selected is not null &&
            (string.IsNullOrWhiteSpace(currentAddress) || !silent || followAddress))
        {
            ApplyRemoteDevice(selected);
        }
        else if (selected is not null && selected.Port == currentPort && DirectSshTarget.SameHost(selected.Address, currentAddress))
        {
            _viewerPasswordBox.PlaceholderText = $"{selected.DisplayName} 的设备密钥";
            if (previous is not null && previous.SelectionStatus != selected.SelectionStatus && _viewerStatusLabel.Text == previous.SelectionStatus)
                SetViewerStatus(selected.SelectionStatus, MutedTextColor);
        }

        UpdateSavedDeviceActionState();
        if (previous?.CanOpenViewerNow != selected?.CanOpenViewerNow) UpdateViewerActionState();
        else UpdateDirectSshButton();
    }

    internal static bool
        ShouldAdoptCompatibleDiscoveredPort(
            string? currentAddress,
            int currentPort,
            string? discoveredAddress,
            int discoveredPort,
            bool isSavedOnly)
    {
        return !isSavedOnly &&
            !string.IsNullOrWhiteSpace(
                currentAddress) &&
            string.Equals(
                currentAddress.Trim(),
                discoveredAddress?.Trim(),
                StringComparison.OrdinalIgnoreCase) &&
            RemotePortPolicy.AreCompatibleHostPorts(
                currentPort,
                discoveredPort);
    }

    internal static bool
        MigrateCompatibleRecentDevicePorts(
            IList<SavedRemoteDevice> recentDevices,
            IReadOnlyList<DiscoveredHost> discoveredHosts)
    {
        ArgumentNullException.ThrowIfNull(recentDevices);
        ArgumentNullException.ThrowIfNull(discoveredHosts);

        bool changed = false;
        foreach (SavedRemoteDevice device in
            recentDevices.ToArray())
        {
            if (string.IsNullOrWhiteSpace(
                    device.Address) ||
                discoveredHosts.Any(host =>
                    string.Equals(
                        host.Address,
                        device.Address,
                        StringComparison.OrdinalIgnoreCase) &&
                    host.Port == device.Port))
            {
                continue;
            }

            DiscoveredHost? compatibleHost =
                discoveredHosts
                    .Where(host =>
                        !RemoteDeviceIdentity.Conflicts(device.DeviceId, host.DeviceId) &&
                        string.Equals(
                            host.Address,
                            device.Address,
                            StringComparison.OrdinalIgnoreCase) &&
                        RemotePortPolicy
                            .AreCompatibleHostPorts(
                                device.Port,
                                host.Port))
                    .OrderByDescending(host =>
                        host.IsHostRunning)
                    .FirstOrDefault();
            if (compatibleHost is null)
            {
                continue;
            }

            device.Port =
                compatibleHost.Port;
            changed = true;
        }

        if (!changed)
        {
            return false;
        }

        var retainedDevices = new List<SavedRemoteDevice>();
        for (int index = 0;
             index < recentDevices.Count;)
        {
            SavedRemoteDevice device =
                recentDevices[index];
            SavedRemoteDevice? retainedDevice = retainedDevices.FirstOrDefault(item => SameSavedMachine(item, device));
            if (retainedDevice is null)
            {
                retainedDevices.Add(device);
                index++;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(
                        retainedDevice.Remark) &&
                    !string.IsNullOrWhiteSpace(
                        device.Remark))
                {
                    retainedDevice.Remark =
                        AppSettingsService
                            .NormalizeSavedDeviceRemark(
                                device.Remark);
                }

                recentDevices.RemoveAt(
                    index);
            }
        }

        return true;
    }

    private void DiscoveredHostChanged()
    {
        if (_updatingDiscoveredHosts || _discoveredHostsBox.SelectedItem is not RemoteDeviceListItem device)
        {
            return;
        }

        ApplyRemoteDevice(device);
        SelectRemoteDeviceInList(device);
        SaveSettingsFromUi();
        UpdateSavedDeviceActionState();
    }

    private void DiscoveredHostListChanged()
    {
        if (_updatingDiscoveredHosts || _discoveredHostsList.SelectedItem is not RemoteDeviceListItem device)
        {
            return;
        }

        _updatingDiscoveredHosts = true;
        try
        {
            _discoveredHostsBox.SelectedItem = device;
        }
        finally
        {
            _updatingDiscoveredHosts = false;
        }

        ApplyRemoteDevice(device);
        SaveSettingsFromUi();
        UpdateSavedDeviceActionState();
    }

    private void ApplyRemoteDevice(RemoteDeviceListItem device)
    {
        _selectedHistoryDevice = device.IsRelayReported
            ? GetRecentDevices().FirstOrDefault(saved => RemoteDeviceIdentity.Same(saved.DeviceId, device.DeviceId))
            : FindSavedForDiscovery(device.Address, device.Port, device.DeviceId);
        SelectDirectDeviceKey(device, _selectedHistoryDevice);
        _viewerHostBox.Text = device.Address;
        _viewerPortBox.Value = ClampToRange(device.Port, _viewerPortBox);
        if (_selectedHistoryDevice is not null)
        {
            _viewerAutoPortBox.Checked = _selectedHistoryDevice.AutoDetectPort;
        }
        SetViewerStatus(device.SelectionStatus, MutedTextColor);
        UpdateViewerActionState();
    }

    private void SelectRemoteDeviceInList(RemoteDeviceListItem device)
    {
        _updatingDiscoveredHosts = true;
        try
        {
            _discoveredHostsList.SelectedItem = device;
        }
        finally
        {
            _updatingDiscoveredHosts = false;
        }

        UpdateSavedDeviceActionState();
    }

    private void UpdateSavedDeviceActionState()
    {
        ListBox? deviceList =
            _discoveredHostsList;
        RemoteDeviceListItem? selected =
            deviceList?.SelectedItem as
                RemoteDeviceListItem;
        bool enabled =
            selected?.IsSaved == true &&
            deviceList?.Enabled == true &&
            !_viewerClient.IsConnected &&
            !_viewerActionInProgress;

        if (_editSavedDeviceRemarkButton is not null)
        {
            _editSavedDeviceRemarkButton.Enabled = enabled;
        }

        if (_deleteSavedDeviceButton is not null)
        {
            _deleteSavedDeviceButton.Enabled = enabled;
        }

        if (_editSavedDeviceRemarkMenuItem is not null)
        {
            _editSavedDeviceRemarkMenuItem.Enabled = enabled;
        }

        if (_deleteSavedDeviceMenuItem is not null)
        {
            _deleteSavedDeviceMenuItem.Enabled = enabled;
        }
    }

    private void EditSelectedSavedDeviceRemark()
    {
        if (_viewerClient.IsConnected ||
            _viewerActionInProgress ||
            _discoveredHostsList.SelectedItem is not
                RemoteDeviceListItem { IsSaved: true } device ||
            !TryPromptForSavedDeviceRemark(
                device,
                out string? remark))
        {
            return;
        }

        if (!UpdateSavedDeviceRemark(
                GetRecentDevices(),
                device.Address,
                device.Port,
                remark,
                device.DeviceId))
        {
            SetViewerStatus(
                "未找到对应的保存记录，请重新扫描后再试。",
                DangerColor);
            UpdateDiscoveredHosts(
                _lastDiscoveredHosts,
                silent: true);
            return;
        }

        UpdateDiscoveredHosts(
            _lastDiscoveredHosts,
            silent: true);
        ReselectDisplayedRemoteDevice(
            device.Address,
            device.Port,
            device.DeviceId);
        if (!TrySaveSettings())
        {
            SetViewerStatus("备注更改尚未保存；当前仅本次运行有效，请点击顶部“重试保存”。", DangerColor);
            return;
        }
        string message = remark is null
            ? $"已清除 {device.MachineName} 的备注。"
            : $"已将 {device.MachineName} 的备注改为“{remark}”。";
        SetViewerStatus(message, SuccessTextColor);
    }

    private void DeleteSelectedSavedDevice()
    {
        if (_viewerClient.IsConnected ||
            _viewerActionInProgress ||
            _discoveredHostsList.SelectedItem is not
                RemoteDeviceListItem { IsSaved: true } device)
        {
            return;
        }

        DialogResult confirmation = MessageBox.Show(
            this,
            $"确定删除这个保存记录吗？\n\n" +
            $"{device.DisplayName}\n" +
            $"{device.Address}:{device.Port}\n\n" +
            "这不会断开或卸载远端软件；设备在线时仍可能被局域网扫描发现。",
            "删除保存的设备",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirmation != DialogResult.Yes)
        {
            return;
        }

        if (!RemoveSavedDevice(
                GetRecentDevices(),
                device.Address,
                device.Port,
                device.DeviceId))
        {
            SetViewerStatus(
                "未找到对应的保存记录，请重新扫描后再试。",
                DangerColor);
            UpdateDiscoveredHosts(
                _lastDiscoveredHosts,
                silent: true);
            return;
        }

        UpdateDiscoveredHosts(
            _lastDiscoveredHosts,
            silent: true);
        ReselectDisplayedRemoteDevice(
            device.Address,
            device.Port,
            device.DeviceId);
        if (!TrySaveSettings())
        {
            SetViewerStatus("删除记录尚未保存；当前仅本次运行有效，请点击顶部“重试保存”。", DangerColor);
            return;
        }
        SetViewerStatus(
            $"已删除 {device.DisplayName} 的保存记录。",
            SuccessTextColor);
    }

    private bool TryPromptForSavedDeviceRemark(
        RemoteDeviceListItem device,
        out string? remark)
    {
        using var dialog = new Form
        {
            Text = "修改设备备注",
            ClientSize = new Size(440, 184),
            MinimumSize = new Size(380, 210),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Dpi,
            BackColor = AppBackColor,
            Font = Font,
            Icon = Icon
        };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(18),
            BackColor = AppBackColor
        };
        layout.ColumnStyles.Add(
            new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(
            new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(
            new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(
            new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(
            new RowStyle(SizeType.AutoSize));

        var deviceLabel = new Label
        {
            AutoSize = true,
            Text = $"{device.MachineName}  ·  {device.Address}:{device.Port}",
            ForeColor = MutedTextColor,
            Margin = new Padding(0, 0, 0, 10),
            UseMnemonic = false
        };
        var input = new TextBox
        {
            Dock = DockStyle.Top,
            Text = device.Remark ?? string.Empty,
            MaxLength = AppSettingsService
                .MaxSavedDeviceRemarkLength,
            AccessibleName = "设备备注",
            PlaceholderText = "例如：办公室主机（留空可清除）",
            Margin = new Padding(0)
        };
        StyleInput(input);
        input.Margin = new Padding(0);
        var hint = new Label
        {
            AutoSize = true,
            Text = $"最多 {AppSettingsService.MaxSavedDeviceRemarkLength} 个字符。",
            ForeColor = MutedTextColor,
            Margin = new Padding(0, 7, 0, 0),
            UseMnemonic = false
        };
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Margin = new Padding(0, 14, 0, 0)
        };
        Button saveButton = CreatePrimaryButton("保存");
        Button cancelButton = CreateSecondaryButton("取消");
        saveButton.DialogResult = DialogResult.OK;
        cancelButton.DialogResult = DialogResult.Cancel;
        saveButton.Margin = new Padding(8, 0, 0, 0);
        cancelButton.Margin = new Padding(0);
        actions.Controls.Add(saveButton);
        actions.Controls.Add(cancelButton);

        layout.Controls.Add(deviceLabel, 0, 0);
        layout.Controls.Add(input, 0, 1);
        layout.Controls.Add(hint, 0, 2);
        layout.Controls.Add(actions, 0, 3);
        dialog.Controls.Add(layout);
        dialog.AcceptButton = saveButton;
        dialog.CancelButton = cancelButton;
        dialog.Shown += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };

        ResponsiveWindowLayout.ConfigureDialog(dialog, new Size(480, 270), new Size(360, 210));
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            remark = null;
            return false;
        }

        remark = AppSettingsService
            .NormalizeSavedDeviceRemark(input.Text);
        return true;
    }

    private void ReselectDisplayedRemoteDevice(
        string address,
        int port,
        string? deviceId = null)
    {
        RemoteDeviceListItem? match =
            _discoveredHostsList.Items
                .OfType<RemoteDeviceListItem>()
                .FirstOrDefault(device =>
                    RemoteDeviceIdentity.Normalize(deviceId) is not null ? RemoteDeviceIdentity.Same(device.DeviceId, deviceId) :
                    string.Equals(
                        device.Address,
                        address,
                        StringComparison.OrdinalIgnoreCase) &&
                    device.Port == port);
        _updatingDiscoveredHosts = true;
        try
        {
            _discoveredHostsBox.SelectedItem = match;
            _discoveredHostsList.SelectedItem = match;
        }
        finally
        {
            _updatingDiscoveredHosts = false;
        }

        UpdateSavedDeviceActionState();
    }

    private IReadOnlyList<RemoteDeviceListItem> BuildRemoteDeviceList(IReadOnlyList<DiscoveredHost> hosts)
    {
        return BuildRemoteDeviceList(hosts, GetRecentDevices(), NetworkUtils.GetLocalAddresses()
            .ToHashSet(StringComparer.OrdinalIgnoreCase), _settings.Relay.SharedDeviceNames, _relayDirectEndpoints);
    }

    internal static IReadOnlyList<RemoteDeviceListItem> BuildRemoteDeviceList(IReadOnlyList<DiscoveredHost> hosts,
        IReadOnlyList<SavedRemoteDevice> recentDevices, IReadOnlySet<string> localAddresses,
        IReadOnlyDictionary<string, string>? sharedNames = null, IReadOnlyList<RelayDirectEndpoint>? relayEndpoints = null)
    {
        var devices = new List<RemoteDeviceListItem>(hosts.Count + recentDevices.Count);
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SavedRemoteDevice[] savedDevices = recentDevices
            .Where(IsValidSavedRemoteDevice)
            .Where(device => !IsLocalSavedRemoteDevice(device, localAddresses))
            .ToArray();
        var reported = (relayEndpoints ?? []).Where(e => !NetworkUtils.IsLikelyLocalEndpoint(e.Address, null, localAddresses)).ToArray();
        var reportedSockets = reported.Select(e => (e.Address, e.Port)).ToHashSet();

        foreach (DiscoveredHost host in CollapseDiscoveryAliases(hosts))
        {
            if (RemoteDeviceIdentity.Same(host.DeviceId, RemoteDeviceIdentity.LocalId) ||
                NetworkUtils.IsLikelyLocalEndpoint(host.Address, host.MachineName, localAddresses)) continue;
            if (host.DeviceId is null && host.CaptureTarget == NetworkDiscoveryService.TcpProbeCaptureTarget &&
                reportedSockets.Contains((host.Address, host.Port))) continue;
            SavedRemoteDevice? savedDevice = FindSavedForDiscovery(savedDevices, host.Address, host.Port, host.DeviceId);
            devices.Add(RemoteDeviceListItem.FromDiscovered(host, savedDevice, SharedName(host.DeviceId)));
            seenKeys.Add(MakeDeviceListKey(host.Address, host.Port, host.DeviceId ?? savedDevice?.DeviceId));
            if (savedDevice is not null) seenKeys.Add(MakeDeviceListKey(savedDevice.Address!, savedDevice.Port, savedDevice.DeviceId));
        }

        var identified = hosts.Where(h => h.DeviceId is not null).ToLookup(h => (h.Address, h.Port));
        foreach (var group in reported.GroupBy(e => e.DeviceId)
            .OrderBy(g => SharedName(g.Key) ?? g.First().MachineName, StringComparer.CurrentCultureIgnoreCase))
        {
            if (seenKeys.Contains("id:" + group.Key)) continue;
            var saved = savedDevices.FirstOrDefault(d => RemoteDeviceIdentity.Same(d.DeviceId, group.Key));
            var endpoint = group.Where(e => !identified[(e.Address, e.Port)].Any(h => RemoteDeviceIdentity.Conflicts(h.DeviceId, e.DeviceId)))
                .OrderByDescending(e => saved?.Address == e.Address && saved.Port == e.Port).FirstOrDefault();
            if (endpoint is null) continue;
            devices.Add(RemoteDeviceListItem.FromRelay(endpoint, saved, SharedName(group.Key)));
            seenKeys.Add("id:" + group.Key);
        }
        foreach (SavedRemoteDevice savedDevice in savedDevices.OrderByDescending(device => device.LastConnectedAt))
        {
            string key = MakeDeviceListKey(savedDevice.Address!, savedDevice.Port, savedDevice.DeviceId);
            if (seenKeys.Contains(key))
            {
                continue;
            }

            bool replaced = devices.Any(live => !live.IsSavedOnly && !live.IsRelayReported && live.Port == savedDevice.Port &&
                string.Equals(live.Address, savedDevice.Address?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                RemoteDeviceIdentity.Conflicts(live.DeviceId, savedDevice.DeviceId));
            devices.Add(RemoteDeviceListItem.FromSaved(savedDevice, SharedName(savedDevice.DeviceId), replaced));
            seenKeys.Add(key);
        }

        return devices;

        string? SharedName(string? id) => RemoteDeviceIdentity.Normalize(id) is string key
            ? sharedNames?.GetValueOrDefault(key) : null;
    }

    internal static IReadOnlyList<DiscoveredHost> MergeDiscoveredHosts(
        IReadOnlyList<DiscoveredHost> existingHosts,
        IReadOnlyList<DiscoveredHost> updatedHosts)
    {
        var merged = new Dictionary<string, DiscoveredHost>(StringComparer.OrdinalIgnoreCase);
        foreach (DiscoveredHost host in existingHosts)
        {
            merged[MakeDeviceKey(host.Address, host.Port)] = host;
        }

        foreach (DiscoveredHost host in updatedHosts)
        {
            merged[MakeDeviceKey(host.Address, host.Port)] = host;
        }

        return merged.Values
            .OrderBy(host => host.MachineName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(host => host.Address, StringComparer.OrdinalIgnoreCase)
            .ThenBy(host => host.Port)
            .ToArray();
    }

    private void RememberCurrentViewerDevice()
    {
        if (IsCurrentViewerRelayConnection())
        {
            return;
        }

        string address = _viewerHostBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        int port = (int)_viewerPortBox.Value;
        RemoteDeviceListItem? selectedDevice = GetSelectedRemoteDevice();
        RemoteDeviceDescriptor? connectedDevice = _lastConnectedDeviceInfo;
        if (connectedDevice is null || _rememberedViewerGeneration == _viewerClient.InputConnectionGeneration) return;
        if (connectedDevice.Capabilities.HasFlag(RemoteDeviceCapabilities.DeviceIdentity) &&
            connectedDevice.DeviceId is null) return;
        string machineName = connectedDevice?.MachineName ?? (selectedDevice is not null &&
            string.Equals(selectedDevice.Address, address, StringComparison.OrdinalIgnoreCase)
            ? selectedDevice.MachineName
            : address);
        string? captureTarget = selectedDevice is not null &&
            string.Equals(selectedDevice.Address, address, StringComparison.OrdinalIgnoreCase)
            ? selectedDevice.CaptureTarget
            : null;
        string platform = connectedDevice?.Platform ?? (selectedDevice is not null &&
            string.Equals(selectedDevice.Address, address, StringComparison.OrdinalIgnoreCase)
            ? selectedDevice.Platform
            : RemoteDevicePlatforms.Unknown);
        string? buildStamp = RemoteDeskBuildInfo.NormalizeBuildStamp(connectedDevice?.BuildStamp) ??
            (selectedDevice is not null &&
            string.Equals(selectedDevice.Address, address, StringComparison.OrdinalIgnoreCase)
                ? selectedDevice.BuildStamp
                : null);
        RemoteDeviceCapabilities capabilities = connectedDevice is not null &&
            connectedDevice.Capabilities != RemoteDeviceCapabilities.None
            ? connectedDevice.Capabilities
            : selectedDevice is not null &&
            string.Equals(selectedDevice.Address, address, StringComparison.OrdinalIgnoreCase)
            ? selectedDevice.Capabilities
            : RemoteDeviceCapabilities.RemoteDesktop | RemoteDeviceCapabilities.InputControl;

        List<SavedRemoteDevice> recentDevices = GetRecentDevices();
        SavedRemoteDevice? confirmedSource = _confirmedHistorySource is null ? null : FindSavedForDiscovery(recentDevices,
            _confirmedHistorySource.Address!, _confirmedHistorySource.Port, _confirmedHistorySource.DeviceId);
        if (_confirmedHistorySource is not null && confirmedSource is null) return; // Deleted while connecting.
        if (confirmedSource is not null && RemoteDeviceIdentity.Normalize(confirmedSource.DeviceId) is not null &&
            !RemoteDeviceIdentity.Same(confirmedSource.DeviceId, connectedDevice?.DeviceId)) confirmedSource = null;
        var currentDevice = new SavedRemoteDevice
        {
            DeviceId = connectedDevice?.DeviceId,
            Remark = confirmedSource?.Remark,
            ProtectedPassword = AppSettingsService.ProtectSecret(_viewerPasswordBox.Text),
            AutoDetectPort = _viewerAutoPortBox.Checked,
            MachineName = machineName,
            Address = address,
            Port = port,
            CaptureTarget = captureTarget,
            Platform = platform,
            Capabilities = capabilities,
            BuildStamp = buildStamp,
            LastConnectedAt = DateTimeOffset.Now
        };
        if (confirmedSource is not null) recentDevices.Remove(confirmedSource);
        UpsertRecentDevice(recentDevices, currentDevice);
        _confirmedHistorySource = currentDevice;
        _rememberedViewerGeneration = _viewerClient.InputConnectionGeneration;

        _settings.Viewer.Host = address;
        _settings.Viewer.Port = port;
        TrySaveSettings();
        UpdateDiscoveredHosts(_lastDiscoveredHosts, silent: true);
    }

    private RemoteDeviceListItem? GetSelectedRemoteDevice()
    {
        if (_discoveredHostsBox.SelectedItem is RemoteDeviceListItem comboDevice)
        {
            return comboDevice;
        }

        return _discoveredHostsList.SelectedItem as RemoteDeviceListItem;
    }

    private List<SavedRemoteDevice> GetRecentDevices()
    {
        _settings.Viewer.RecentDevices ??= [];
        return _settings.Viewer.RecentDevices;
    }

    internal static void UpsertRecentDevice(
        IList<SavedRemoteDevice> recentDevices,
        SavedRemoteDevice currentDevice)
    {
        ArgumentNullException.ThrowIfNull(recentDevices);
        ArgumentNullException.ThrowIfNull(currentDevice);
        if (!IsValidSavedRemoteDevice(currentDevice))
        {
            throw new ArgumentException(
                "保存设备必须包含有效地址和端口。",
                nameof(currentDevice));
        }

        string address = currentDevice.Address!.Trim();
        SavedRemoteDevice? previousDevice = recentDevices.FirstOrDefault(device =>
            IsValidSavedRemoteDevice(device) && SameSavedMachine(device, currentDevice));
        currentDevice.Address = address;
        currentDevice.DeviceId = RemoteDeviceIdentity.Normalize(currentDevice.DeviceId) ?? previousDevice?.DeviceId;
        currentDevice.ProtectedPassword ??= previousDevice?.ProtectedPassword;
        currentDevice.Remark = AppSettingsService
            .NormalizeSavedDeviceRemark(
                currentDevice.Remark ??
                recentDevices.FirstOrDefault(device => SameSavedMachine(device, currentDevice) &&
                    !string.IsNullOrWhiteSpace(device.Remark))?.Remark);

        for (int index = recentDevices.Count - 1;
             index >= 0;
             index--)
        {
            SavedRemoteDevice device =
                recentDevices[index];
            if (IsValidSavedRemoteDevice(device) && SameSavedMachine(device, currentDevice))
            {
                recentDevices.RemoveAt(index);
            }
        }

        recentDevices.Insert(0, currentDevice);
        while (recentDevices.Count >
            MaxRecentRemoteDevices)
        {
            recentDevices.RemoveAt(
                recentDevices.Count - 1);
        }
    }

    internal static bool UpdateSavedDeviceRemark(
        IList<SavedRemoteDevice> recentDevices,
        string? address,
        int port,
        string? remark,
        string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(recentDevices);
        SavedRemoteDevice? device =
            FindSavedDevice(
                recentDevices,
                address,
                port,
                deviceId);
        if (device is null)
        {
            return false;
        }

        device.Remark = AppSettingsService
            .NormalizeSavedDeviceRemark(remark);
        return true;
    }

    internal static bool RemoveSavedDevice(
        IList<SavedRemoteDevice> recentDevices,
        string? address,
        int port,
        string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(recentDevices);
        bool removed = false;
        for (int index = recentDevices.Count - 1;
             index >= 0;
             index--)
        {
            if (!(RemoteDeviceIdentity.Normalize(deviceId) is not null ? RemoteDeviceIdentity.Same(recentDevices[index].DeviceId, deviceId) : SavedDeviceMatchesEndpoint(
                    recentDevices[index],
                    address,
                    port)))
            {
                continue;
            }

            recentDevices.RemoveAt(index);
            removed = true;
        }

        return removed;
    }

    private static SavedRemoteDevice? FindSavedDevice(
        IEnumerable<SavedRemoteDevice> recentDevices,
        string? address,
        int port,
        string? deviceId = null)
    {
        return recentDevices.FirstOrDefault(device =>
            RemoteDeviceIdentity.Normalize(deviceId) is not null ? RemoteDeviceIdentity.Same(device.DeviceId, deviceId) : SavedDeviceMatchesEndpoint(
                device,
                address,
                port));
    }

    private static bool SavedDeviceMatchesEndpoint(
        SavedRemoteDevice device,
        string? address,
        int port)
    {
        return IsValidSavedRemoteDevice(device) &&
            !string.IsNullOrWhiteSpace(address) &&
            device.Port == port &&
            string.Equals(
                device.Address!.Trim(),
                address.Trim(),
                StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidSavedRemoteDevice(SavedRemoteDevice device)
    {
        return !string.IsNullOrWhiteSpace(device.Address) &&
            device.Port > 0 &&
            device.Port <= IPEndPoint.MaxPort;
    }

    private static bool IsLocalSavedRemoteDevice(SavedRemoteDevice device, IReadOnlySet<string> localAddresses)
    {
        return RemoteDeviceIdentity.Same(device.DeviceId, RemoteDeviceIdentity.LocalId) ||
            NetworkUtils.IsLikelyLocalEndpoint(device.Address, device.MachineName, localAddresses);
    }

    private static string MakeDeviceKey(string address, int port)
    {
        return $"{address.Trim()}:{port}";
    }

    private static string MakeDeviceListKey(string address, int port, string? deviceId) =>
        RemoteDeviceIdentity.Normalize(deviceId) is string id ? "id:" + id : "ep:" + MakeDeviceKey(address, port);

    private void RefreshHostPower(bool resumed = false)
    {
        if (_isClosing || _layoutPreview || _keepAwakeOnAcBox is not { IsDisposed: false }) return;
        var state = _hostPower.Update(_keepAwakeOnAcBox.Checked, _hostServer.IsRunning,
            SystemInformation.PowerStatus.PowerLineStatus, resumed);
        if (state == _hostPowerState) return;
        _hostPowerState = state;
        _keepAwakeOnAcBox.Text = "接电时保持在线" + (state switch
        {
            HostPowerState.Battery => "（使用电池，已暂停）",
            HostPowerState.Unknown => "（电源未知，已暂停）",
            HostPowerState.Unavailable => "（系统未接受请求）",
            HostPowerState.Stopped => "（启动被控后生效）",
            HostPowerState.Active => "（已生效，允许熄屏）",
            _ => ""
        });
        if (state == HostPowerState.Unavailable)
            AppendHostLog("Windows 未接受防止自动睡眠的请求，将自动重试。");
    }

    private void RefreshLocalIps()
    {
        IReadOnlyList<string> addresses = RelayAddressReport.LocalAddresses();
        string display = addresses.Count == 0 ? "未发现活动 IPv4 / IPv6 地址" : string.Join(Environment.NewLine, addresses);
        if (_localIpsBox.Text != display) _localIpsBox.Text = display;
    }

    private void RefreshCaptureTargets()
    {
        string? selectedId = (_captureTargetBox.SelectedItem as ScreenCaptureTarget)?.Id;
        IReadOnlyList<ScreenCaptureTarget> targets = ScreenCaptureService.GetAvailableTargets();

        _captureTargetBox.BeginUpdate();
        try
        {
            _captureTargetBox.Items.Clear();
            foreach (ScreenCaptureTarget target in targets)
            {
                _captureTargetBox.Items.Add(target);
            }

            ScreenCaptureTarget? selectedTarget = targets.FirstOrDefault(target => target.Id == selectedId);
            if (selectedTarget is null && targets.Count > 0)
            {
                selectedTarget = ScreenCaptureService.ChooseDefaultTarget(targets);
            }

            if (selectedTarget is not null)
            {
                _captureTargetBox.SelectedItem = selectedTarget;
            }
        }
        finally
        {
            _captureTargetBox.EndUpdate();
        }
    }

    private void ApplySettings()
    {
        _applyingSettings = true;
        try
        {
            string hostPassword = AppSettingsService.UnprotectSecret(_settings.Host.ProtectedPassword);
            string viewerPassword = AppSettingsService.UnprotectSecret(_settings.Viewer.ProtectedPassword);
            string relayViewerPassword = AppSettingsService.UnprotectSecret(
                _settings.Relay.ProtectedViewerPassword);
            _hostPortBox.Value = ClampToRange(_settings.Host.Port, _hostPortBox);
            _hostPasswordBox.Text = string.IsNullOrWhiteSpace(hostPassword) ? DefaultAccessPassword : hostPassword;
            _hostFpsBox.Value = ClampToRange(_settings.Host.Fps, _hostFpsBox);
            _jpegQualityTrack.Value = Math.Clamp(_settings.Host.JpegQuality, _jpegQualityTrack.Minimum, _jpegQualityTrack.Maximum);
            _jpegQualityLabel.Text = $"JPEG {_jpegQualityTrack.Value}";
            _adaptiveQualityBox.Checked = _settings.Host.AdaptiveQuality;
            _autoStartHostBox.Checked = _settings.Host.AutoStart;
            _keepAwakeOnAcBox.Checked = _settings.Host.KeepAwakeOnAc;
            RefreshHostPower();
            _allowRemoteStartBox.Checked = _settings.Host.AllowRemoteStart;
            StartupRegistrationStatus startupStatus = StartupService.GetStatus();
            ApplyStartupRegistrationStatus(startupStatus);
            _minimizeToTrayBox.Checked = _settings.App.MinimizeToTray;
            SetSelectedScalePercent(_settings.Host.ScalePercent);
            SelectLocalCaptureTarget(_settings.Host.CaptureTargetId);

            _viewerHostBox.Text = _settings.Viewer.Host ?? string.Empty;
            _viewerPortBox.Value = ClampToRange(_settings.Viewer.Port, _viewerPortBox);
            _viewerAutoPortBox.Checked = _settings.Viewer.AutoDetectPort;
            _viewerPasswordBox.Text = string.IsNullOrWhiteSpace(viewerPassword) ? DefaultAccessPassword : viewerPassword;
            _relayRegisterHostBox.Checked =
                _settings.Relay.RegisterThisDevice;
            _relayOptimizeNetworkBox.Checked = _settings.Relay.OptimizeNetworkRoute;
            _fleetAutoUpdate.Checked = _settings.Relay.AutoUpdate;
            ApplySshSettingsToUi();
            _allowPrivacyScreenBox.Checked = _settings.Host.AllowPrivacyScreen;
            _ = _hostServer.SetPrivacyScreenAllowedAsync(_settings.Host.AllowPrivacyScreen);
            _relayViewerPasswordBox.Text = ""; // Filled only for the selected device, never a global fallback.
            UpdateRelayServerSummary();
            UpdateDiscoveredHosts(_lastDiscoveredHosts, silent: true);
        }
        finally
        {
            _applyingSettings = false;
        }
    }

    private void ApplyStartupRegistrationStatus(StartupRegistrationStatus status)
    {
        _startWithWindowsBox.Checked = status.IsRegistered;
        UpdateStartupRegistrationToolTip(status);
    }

    private void UpdateStartupRegistrationToolTip(StartupRegistrationStatus status)
    {
        if (status.IsPersistent)
        {
            SetToolTip(_startWithWindowsBox, status.IsRegistered
                ? "已安装常驻权限：当前用户登录后自动以管理员运行受保护的副本。取消勾选可停用。"
                : "常驻权限已停用；勾选可重新启用，不需要保存 Windows 密码。");
            return;
        }
        if (!status.IsRegistered)
        {
            SetToolTip(_startWithWindowsBox, "勾选后安装受保护的自启动副本，当前用户登录时以管理员权限启动到托盘；不保存 Windows 密码。");
            return;
        }

        if (status.TargetsCurrentExecutable)
        {
            SetToolTip(_startWithWindowsBox, "旧版启动项需要迁移为管理员自启动；若自动迁移失败，可取消勾选后重新勾选，或使用“设置登录后自动可控”。");
            return;
        }

        string target = string.IsNullOrWhiteSpace(status.TargetExecutablePath)
            ? "无法识别的命令"
            : status.TargetExecutablePath;
        SetToolTip(
            _startWithWindowsBox,
            $"检测到 RemoteDesk 开机启动项，但它指向其他副本（{target}）。" +
            "取消勾选可移除；再次勾选会改为当前副本。");
    }

    private void SaveSettingsFromUi()
    {
        if (_layoutPreview) return;
        try
        {
            if (_hostPortBox is null || _hostPortBox.IsDisposed)
            {
                return;
            }

            _settings.Host.Port = (int)_hostPortBox.Value;
            _settings.Host.Fps = (int)_hostFpsBox.Value;
            _settings.Host.JpegQuality = _jpegQualityTrack.Value;
            _settings.Host.ScalePercent = GetSelectedScalePercent();
            _settings.Host.AdaptiveQuality = _adaptiveQualityBox.Checked;
            _settings.Host.AutoStart = _autoStartHostBox.Checked;
            _settings.Host.AllowRemoteStart = _allowRemoteStartBox.Checked;
            _settings.Host.CaptureTargetId = (_captureTargetBox.SelectedItem as ScreenCaptureTarget)?.Id;
            _settings.Host.ProtectedPassword = AppSettingsService.ProtectSecret(_hostPasswordBox.Text);
            _settings.App.StartWithWindows = _startWithWindowsBox.Checked;
            _settings.App.MinimizeToTray = _minimizeToTrayBox.Checked;

            _settings.Viewer.Host = _viewerHostBox.Text.Trim();
            _settings.Viewer.Port = (int)_viewerPortBox.Value;
            _settings.Viewer.AutoDetectPort = _viewerAutoPortBox.Checked;
            _settings.Viewer.VideoMode = ViewerVideoMode.Automatic;
            _settings.Viewer.PreferH264 = true;
            _settings.Viewer.ProtectedPassword = AppSettingsService.ProtectSecret(_viewerPasswordBox.Text);
            if (_viewerCaptureTargetBox.SelectedItem is CaptureTargetInfo captureTarget)
            {
                _settings.Viewer.CaptureTargetId = captureTarget.Id;
            }

            _settings.Relay.RegisterThisDevice =
                _relayRegisterHostBox.Checked;
            _settings.Relay.OptimizeNetworkRoute = _relayOptimizeNetworkBox.Checked;
            _settings.Relay.VideoMode = ViewerVideoMode.Automatic;
            // Legacy global relay keys are retained for old settings compatibility,
            // but new keys are saved per authenticated device after connection.

            if (TrySaveSettings()) PublishSshHostOptions();
            UpdateDiscoveryPresence();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private static decimal ClampToRange(int value, NumericUpDown input)
    {
        return Math.Clamp(value, (int)input.Minimum, (int)input.Maximum);
    }

    private bool TrySaveSettings()
    {
        SettingsSaveResult result = _settingsService.Save(_settings);
        if (!result.Success)
        {
            if (_lastSettingsSaveError != result.ErrorMessage)
            {
                _diagnosticLog.Append("SETTINGS", $"配置未能保存：{result.ErrorMessage}");
            }
            _lastSettingsSaveError = result.ErrorMessage;
        }
        else if (_lastSettingsSaveError is not null)
        {
            _diagnosticLog.Append("SETTINGS", "配置已重新成功保存。");
            _lastSettingsSaveError = null;
        }
        if (!_isClosing && !IsDisposed && _settingsSaveNotice is { IsDisposed: false })
        {
            _settingsSaveNotice.ApplyResult(result);
        }
        return result.Success;
    }

    internal static ListViewItem CreateRelayDeviceListItem(RelayOnlineDevice device, string? localDeviceId)
    {
        var item = new ListViewItem();
        UpdateRelayDeviceListItem(item, device, localDeviceId);
        return item;
    }

    private void SelectLocalCaptureTarget(string? targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        ScreenCaptureTarget resolvedTarget = ScreenCaptureService.ResolveTargetOrDefault(
            _captureTargetBox.Items.OfType<ScreenCaptureTarget>().ToArray(),
            targetId);
        for (int index = 0; index < _captureTargetBox.Items.Count; index++)
        {
            if (_captureTargetBox.Items[index] is ScreenCaptureTarget target &&
                string.Equals(target.Id, resolvedTarget.Id, StringComparison.OrdinalIgnoreCase))
            {
                _captureTargetBox.SelectedIndex = index;
                return;
            }
        }
    }

    private void SetSelectedScalePercent(int scalePercent)
    {
        string target = scalePercent switch
        {
            ScreenCaptureService.QhdMaximumScaleMode =>
                "最高 1440p",
            75 => "75%",
            50 => "50%",
            _ => "100%（原生）"
        };

        _captureScaleBox.SelectedItem = target;
    }

    private ScreenCaptureTarget GetSelectedCaptureTarget()
    {
        return _captureTargetBox.SelectedItem as ScreenCaptureTarget ?? ScreenCaptureService.GetDefaultTarget();
    }

    private ScreenCaptureTarget
        GetLowLatencyStartupCaptureTarget()
    {
        ScreenCaptureTarget selected =
            GetSelectedCaptureTarget();
        ScreenCaptureTarget resolved =
            ScreenCaptureService
                .ChooseLowLatencyStartupTarget(
                    selected,
                    _captureTargetBox.Items
                        .OfType<ScreenCaptureTarget>()
                        .ToArray());
        if (string.Equals(
                selected.Id,
                resolved.Id,
                StringComparison.OrdinalIgnoreCase))
        {
            return selected;
        }

        _captureTargetBox.SelectedItem = resolved;
        _settings.Host.CaptureTargetId =
            resolved.Id;
        AppendHostLog(
            "低延迟保护：所有屏幕拼接区域 " +
            $"{selected.Bounds.Width}x" +
            $"{selected.Bounds.Height} 无法使用单屏 WGC/D3D11 GPU 捕获链，" +
            "为避免 GDI 高延迟路径，已切换到 " +
            $"{resolved.DisplayName}。可在被控端或连接后的屏幕列表中选择其他单屏；" +
            "多屏拼接桌面不再静默退化到低帧率 JPEG。");
        return resolved;
    }

    private int GetSelectedScalePercent()
    {
        string value =
            (_captureScaleBox.SelectedItem as string) ??
            "100%（原生）";
        return value switch
        {
            "最高 1440p" =>
                ScreenCaptureService.QhdMaximumScaleMode,
            "75%" => 75,
            "50%" => 50,
            _ => 100
        };
    }

    private void AppendHostLog(string message)
    {
        _diagnosticLog.Append("HOST", message);
        OnUi(() =>
        {
            if (_hostLogBox.TextLength > 100_000)
            {
                _hostLogBox.Clear();
            }

            _hostLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        });
    }

    private void SetHostStatus(string status)
    {
        bool active = status.Contains("监听", StringComparison.OrdinalIgnoreCase) ||
            status.Contains("连接", StringComparison.OrdinalIgnoreCase);

        SetStatusBadge(
            _hostStatusLabel,
            status,
            active ? SuccessBackColor : NeutralBadgeBackColor,
            active ? SuccessTextColor : NeutralBadgeTextColor);
    }

    private void UpdateRemoteControlNotice()
    {
        if (_isClosing || IsDisposed) return;
        // Read live state on the UI thread, not an old queued event payload.
        if (!_hostServer.HasActiveRemoteControl)
        {
            _remoteControlNotices?.SetActive(false);
            return;
        }
        if (_remoteControlNotices is null)
        {
            var notices = new RemoteControlNoticeManager();
            _remoteControlNotices = notices;
            notices.DisconnectRequested += async () =>
            {
                try { await _hostServer.DisconnectRemoteControlAsync(); }
                catch (Exception error) { AppendHostLog($"断开远程控制失败：{error.Message}"); }
                finally { notices.SetDisconnecting(false); UpdateRemoteControlNotice(); }
            };
        }
        _remoteControlNotices.SetActive(true);
    }

    private void SetViewerStatus(string status, Color foreColor)
    {
        _diagnosticLog.Append("VIEWER", status);
        _viewerStatusLabel.Text = status;
        _viewerStatusLabel.ForeColor = foreColor;
        SetToolTip(_viewerStatusLabel, status);
    }

    private void ExportDiagnosticLog()
    {
        using var dialog = new SaveFileDialog
        {
            Title = "导出 RemoteDesk 诊断日志",
            FileName = $"RemoteDesk-Windows-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.log",
            Filter = "日志文件 (*.log)|*.log|文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            AddExtension = true,
            DefaultExt = "log",
            OverwritePrompt = true
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            _diagnosticLog.Append("APP", "正在导出 Windows 诊断日志。");
            _diagnosticLog.ExportTo(dialog.FileName);
            AppendHostLog($"诊断日志已导出：{dialog.FileName}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            AppendHostLog($"导出诊断日志失败：{ex.Message}");
        }
    }

    private void UpdateViewerActionState()
    {
        UpdateDirectSshButton();
        UpdateRelayActionState();
        if (IsViewerReconnecting())
        {
            _viewerToggleButton.Text = "取消重连";
            _viewerToggleButton.Enabled = true;
            ApplyButtonStyle(
                _viewerToggleButton,
                DangerColor,
                Color.White,
                DangerColor);
            SetToolTip(
                _viewerToggleButton,
                "取消当前自动重连并保持断开。");
            return;
        }

        if (_viewerActionInProgress)
        {
            ApplyPendingViewerAction(_viewerToggleButton);
            return;
        }

        if (_viewerClient.IsConnected)
        {
            _viewerToggleButton.Text = "断开当前连接";
            _viewerToggleButton.Enabled = true;
            ApplyButtonStyle(_viewerToggleButton, DangerColor, Color.White, DangerColor);
            SetToolTip(_viewerToggleButton, "断开当前远程连接。");
            return;
        }

        if (TryGetBlockedSelectedDevice(out RemoteDeviceListItem? device))
        {
            _viewerToggleButton.Text = device.GetBlockedActionText();
            _viewerToggleButton.Enabled = false;
            ApplyButtonStyle(_viewerToggleButton, NeutralBadgeBackColor, NeutralBadgeTextColor, PanelBorderColor);
            SetToolTip(_viewerToggleButton, device.GetBlockedActionHint());
            return;
        }

        _viewerToggleButton.Text = "连接";
        _viewerToggleButton.Enabled = true;
        ApplyButtonStyle(_viewerToggleButton, PrimaryColor, Color.White, PrimaryColor);
        SetToolTip(_viewerToggleButton, "连接到当前 IP/主机名，必要时会尝试相同设备密钥远程启动。" + ViewerVideoModeDescription);
    }

    private void UpdateRelayActionState()
    {
        if (_relayConnectButton is null ||
            _relayConnectButton.IsDisposed)
        {
            return;
        }

        bool configured = IsRelayConfigured();
        _relayConfigureButton.Enabled =
            !_relayOperationInProgress && !_relayDeploymentQueued &&
            !_viewerActionInProgress &&
            !IsViewerReconnecting() &&
            !_viewerClient.IsConnected;
        _relayLoginButton.Enabled = _relayConfigureButton.Enabled;
        _relayLogoutButton.Enabled = _relayConfigureButton.Enabled &&
            (!string.IsNullOrEmpty(_settings.Relay.ServerAddress) || !string.IsNullOrEmpty(_settings.Relay.ProtectedAccessToken));
        _relayRefreshButton.Enabled =
            configured &&
            !_relayOperationInProgress &&
            !_relayRefreshInProgress;
        _relayReportAddressButton.Enabled = configured && !_relayOperationInProgress;
        _fleetCheck.Enabled = configured && !_relayOperationInProgress;
        _relayRenameButton.Enabled = !_relayDeploymentQueued && _relayRefreshButton.Enabled && GetSelectedRelayDevice() is not null;
        _relayAddressButton.Enabled = _relayRefreshButton.Enabled &&
            !_viewerActionInProgress && !_viewerClient.IsConnected && !IsViewerReconnecting() &&
            GetSelectedRelayDevice() is not null;
        _relayRegisterHostBox.Enabled =
            !_relayOperationInProgress;
        _relayViewerPasswordBox.Enabled =
            !_viewerClient.IsConnected &&
            !_viewerActionInProgress &&
            !_relayOperationInProgress;
        _relayDevicesList.Enabled =
            !_viewerActionInProgress;
        UpdateSshActionState();

        if (IsViewerReconnecting())
        {
            _relayConnectButton.Text = "取消重连";
            _relayConnectButton.Enabled = true;
            ApplyButtonStyle(
                _relayConnectButton,
                DangerColor,
                Color.White,
                DangerColor);
            return;
        }

        if (_viewerActionInProgress)
        {
            ApplyPendingViewerAction(_relayConnectButton);
            return;
        }

        if (_viewerClient.IsConnected)
        {
            _relayConnectButton.Text = "断开当前连接";
            _relayConnectButton.Enabled = true;
            ApplyButtonStyle(
                _relayConnectButton,
                DangerColor,
                Color.White,
                DangerColor);
            return;
        }

        _relayConnectButton.Text = "连接所选设备";
        _relayConnectButton.Enabled =
            configured &&
            !_relayOperationInProgress &&
            GetSelectedRelayDevice() is { SupportsDesktop: true } &&
            RelayDeviceSelectionPolicy.GetConnectionBlockReason(
                GetSelectedRelayDevice(), _settings.Relay.DeviceId) is null;
        ApplyButtonStyle(
            _relayConnectButton,
            _relayConnectButton.Enabled
                ? PrimaryColor
                : NeutralBadgeBackColor,
            _relayConnectButton.Enabled
                ? Color.White
                : NeutralBadgeTextColor,
            _relayConnectButton.Enabled
                ? PrimaryColor
                : PanelBorderColor);
    }

    private void SetViewerConnectionInputsEnabled(
        bool enabled)
    {
        _viewerHostBox.Enabled = enabled;
        _viewerPortBox.Enabled = enabled;
        _viewerAutoPortBox.Enabled = enabled;
        _addDeviceButton.Enabled = enabled;
        _viewerPasswordBox.Enabled = enabled;
        _discoveredHostsBox.Enabled = enabled;
        _discoveredHostsList.Enabled = enabled;
        _discoverHostsButton.Enabled = enabled;
        _diagnoseConnectionButton.Enabled = enabled;
        UpdateSavedDeviceActionState();
        UpdateRelayActionState();
    }

    internal static string FormatViewerConnectingStatus(
        string? host,
        int port)
    {
        string target =
            string.IsNullOrWhiteSpace(host)
                ? "远程设备"
                : NetworkUtils.FormatEndpoint(host.Trim(), port);
        return
            $"正在连接 {target}（加密握手）...";
    }

    internal static string
        ResolveDisconnectedViewerStatus(
            string? currentStatus)
    {
        string normalized =
            currentStatus?.Trim() ??
            string.Empty;
        if (IsExpectedRemoteUpdateRestartStatus(
                normalized))
        {
            if (normalized.Contains(
                    "验证版本",
                    StringComparison.Ordinal))
            {
                return normalized;
            }

            return
                $"{TrimViewerStatusTerminator(normalized)}；" +
                "远端正在重启，请稍后点击“连接”验证版本。";
        }

        if (ShouldPreserveViewerDisconnectFailure(
                normalized))
        {
            if (normalized.Contains(
                    "点击“连接”",
                    StringComparison.Ordinal))
            {
                return normalized;
            }

            return
                $"{TrimViewerStatusTerminator(normalized)}；" +
                "点击“连接”重试。";
        }

        return
            "连接已断开；点击“连接”可重新连接。";
    }

    internal static bool
        ShouldPreserveViewerDisconnectFailure(
            string? currentStatus)
    {
        if (string.IsNullOrWhiteSpace(
                currentStatus))
        {
            return false;
        }

        string normalized =
            currentStatus.Trim();
        return normalized.StartsWith(
                "连接中断",
                StringComparison.Ordinal) ||
            normalized.StartsWith(
                "连接超时",
                StringComparison.Ordinal) ||
            normalized.StartsWith(
                "连接失败",
                StringComparison.Ordinal) ||
            normalized.StartsWith(
                "断开失败",
                StringComparison.Ordinal) ||
            normalized.StartsWith(
                "输入发送中断",
                StringComparison.Ordinal);
    }

    internal static bool
        IsExpectedRemoteUpdateRestartStatus(
            string? currentStatus)
    {
        return
            !string.IsNullOrWhiteSpace(
                currentStatus) &&
            currentStatus.Contains(
                "远程更新包已发送",
                StringComparison.Ordinal) &&
            currentStatus.Contains(
                "重启",
                StringComparison.Ordinal);
    }

    private void MarkRemoteUpdateRestartExpected(
        long now)
    {
        Interlocked.Exchange(
            ref _remoteUpdateRestartExpectedUntil,
            checked(now + 45_000));
    }

    private bool ConsumeExpectedRemoteUpdateRestart(
        long now)
    {
        long deadline =
            Interlocked.Exchange(
                ref _remoteUpdateRestartExpectedUntil,
                0);
        return IsRemoteUpdateRestartExpected(
            now,
            deadline);
    }

    internal static bool
        IsRemoteUpdateRestartExpected(
            long now,
            long deadline)
    {
        return deadline > 0 &&
            now >= 0 &&
            now <= deadline;
    }

    private static string
        TrimViewerStatusTerminator(
            string status)
    {
        return status.TrimEnd(
            ' ',
            '。',
            '；');
    }

    private bool ReportBlockedViewerAction()
    {
        if (!TryGetBlockedSelectedDevice(out RemoteDeviceListItem? device))
        {
            return false;
        }

        SetViewerStatus(device.GetBlockedActionHint(), DangerColor);
        return true;
    }

    private bool TryGetBlockedSelectedDevice(out RemoteDeviceListItem device)
    {
        device = null!;
        RemoteDeviceListItem? selectedDevice = GetSelectedRemoteDevice();
        if (selectedDevice is null ||
            selectedDevice.CanOpenViewerNow ||
            !string.Equals(selectedDevice.Address, _viewerHostBox.Text.Trim(), StringComparison.OrdinalIgnoreCase) ||
            selectedDevice.Port != (int)_viewerPortBox.Value)
        {
            return false;
        }

        device = selectedDevice;
        return true;
    }

    private async Task ViewerCaptureTargetChangedAsync()
    {
        if (_updatingViewerCaptureTargets ||
            !_viewerClient.IsConnected ||
            _viewerCaptureTargetBox.SelectedItem is not CaptureTargetInfo target)
        {
            return;
        }

        if (TryActivateAdditionalScreen(target))
        {
            CaptureTargetInfo? current = _viewerWindow?.SelectedCaptureTarget ??
                _viewerCaptureTargetBox.Items.OfType<CaptureTargetInfo>().FirstOrDefault(item =>
                    string.Equals(item.Id, _settings.Viewer.CaptureTargetId, StringComparison.OrdinalIgnoreCase));
            if (current is not null) SelectViewerCaptureTarget(current);
            return;
        }

        _settings.Viewer.CaptureTargetId = target.Id;
        SaveSettingsFromUi();
        await _viewerClient.SelectCaptureTargetAsync(target.Id);
        if (!_isClosing && !IsDisposed)
        {
            _viewerWindow?.Activate();
        }
    }

    private async Task SendClipboardAsync()
    {
        if (_viewerClient.IsLocalInputPaused)
        {
            SetViewerStatus("仅观看已开启，未向远端写入剪贴板。恢复控制后可重试。", MutedTextColor);
            return;
        }
        if (!CanConnectedViewer(RemoteDeviceCapabilities.ClipboardText))
        {
            SetViewerStatus("远程设备未声明剪贴板能力。", MutedTextColor);
            return;
        }

        _sendClipboardButton.Enabled = false;
        try
        {
            await _viewerClient.SendLocalClipboardToRemoteAsync();
        }
        catch (Exception ex)
        {
            if (!_isClosing && !IsDisposed)
            {
                SetViewerStatus($"发送剪贴板失败：{ex.Message}", DangerColor);
            }
        }
        finally
        {
            if (!_isClosing && !IsDisposed)
            {
                ApplyViewerCapabilityState(_viewerClient.IsConnected);
            }
        }
    }

    private async Task ReadClipboardAsync()
    {
        if (!CanConnectedViewer(RemoteDeviceCapabilities.ClipboardText))
        {
            SetViewerStatus("远程设备未声明剪贴板能力。", MutedTextColor);
            return;
        }

        _readClipboardButton.Enabled = false;
        try
        {
            await _viewerClient.ReadRemoteClipboardAsync();
        }
        catch (Exception ex)
        {
            if (!_isClosing && !IsDisposed)
            {
                SetViewerStatus($"读取剪贴板失败：{ex.Message}", DangerColor);
            }
        }
        finally
        {
            if (!_isClosing && !IsDisposed)
            {
                ApplyViewerCapabilityState(_viewerClient.IsConnected);
            }
        }
    }

    private async Task SendFileAsync()
    {
        long fileGeneration = _viewerClient.InputConnectionGeneration;
        if (!CanConnectedViewer(RemoteDeviceCapabilities.FileReceive))
        {
            SetViewerStatus("远程设备未声明文件接收能力。", MutedTextColor);
            return;
        }

        using var dialog = new OpenFileDialog
        {
            Title = "选择要发送到被控端的文件",
            CheckFileExists = true,
            Multiselect = true
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            SetViewerStatus("正在读取文件信息...", MutedTextColor);
            FileTransferConfirmationPreview preview = await _viewerClient.PrepareFileTransferPreviewAsync(
                dialog.FileNames,
                maxFiles: MaxClipboardFilePasteCount,
                fileGeneration);
            if (!ConfirmOutgoingFileTransfer(
                fileGeneration,
                preview,
                "确认发送文件",
                "即将发送以下文件到被控端。"))
            {
                SetViewerStatus("已取消文件传输。", MutedTextColor);
                return;
            }

            _sendFileButton.Enabled = false;
            ShowTransferTasks();
            SetViewerStatus("正在准备发送文件...", MutedTextColor);
            RemoteFilePasteResult result = await _viewerClient.SendFilePastePlanToRemoteAsync(preview.Plan, "发送文件失败", fileGeneration);
            if (!_isClosing && !IsDisposed) FileTransferResultDialog.ShowResults(this, result, preview.Note);
        }
        catch (RemoteFileTransferCancelledException)
        {
            if (!_isClosing && !IsDisposed) SetViewerStatus("文件任务已取消，已完成的文件保留。", MutedTextColor);
        }
        catch (Exception ex)
        {
            if (!_isClosing && !IsDisposed)
            {
                ShowFileTransferFailure(ex.Message);
            }
        }
        finally
        {
            if (!_isClosing && !IsDisposed)
            {
                ApplyViewerCapabilityState(_viewerClient.IsConnected);
            }
        }
    }

    private async Task SynchronizeRemoteUpdateAsync()
    {
        if (!RemoteUpdater.CanApplyRemoteUpdate)
        {
            SetViewerStatus(
                "当前 RemoteDesk.exe 缺少有效构建号或签名状态异常，远程更新已禁用。",
                DangerColor);
            return;
        }

        if (!CanConnectedViewer(RemoteDeviceCapabilities.RemoteUpdate))
        {
            SetViewerStatus("远程设备未声明自更新能力。", MutedTextColor);
            return;
        }

        string localBuildStamp = RemoteDeskBuildInfo.BuildStamp;
        string? remoteBuildStamp = _lastConnectedDeviceInfo?.BuildStamp;
        int? comparison = RemoteDeskBuildInfo.CompareBuildStamps(localBuildStamp, remoteBuildStamp);
        if (comparison is < 0)
        {
            await PullRemoteUpdatePackageAsync(remoteBuildStamp);
            return;
        }

        if (comparison is 0)
        {
            SetViewerStatus(
                $"本机和远端版本一致：{RemoteDeskBuildInfo.FormatBuildStamp(localBuildStamp)}，无需更新。",
                SuccessTextColor);
            return;
        }

        await SendLocalRemoteUpdatePackageAsync(remoteBuildStamp, comparison is null);
    }

    private async Task SendLocalRemoteUpdatePackageAsync(string? remoteBuildStamp, bool remoteVersionUnknown)
    {
        string? packagePath = ResolveLocalRemoteUpdatePackagePath();
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            SetViewerStatus("未找到本机 RemoteDesk.exe 更新包。", DangerColor);
            return;
        }

        try
        {
            RemoteUpdater.ValidateRemoteUpdatePackageName(packagePath);
            var package = new FileInfo(packagePath);
            RemoteUpdater.ValidateRemoteUpdatePackageLength(package.Length);
            string message =
                $"本机版本较新，将把本机 RemoteDesk.exe 发送到被控端并自动重启远端。{Environment.NewLine}{Environment.NewLine}" +
                $"本机版本：{RemoteDeskBuildInfo.FormatBuildStamp(RemoteDeskBuildInfo.BuildStamp)}{Environment.NewLine}" +
                $"远端版本：{(remoteVersionUnknown ? "未知" : RemoteDeskBuildInfo.FormatBuildStamp(remoteBuildStamp))}{Environment.NewLine}" +
                $"文件：{package.FullName}{Environment.NewLine}" +
                $"大小：{RemoteFileTransfer.FormatBytes(package.Length)}{Environment.NewLine}" +
                $"修改时间：{package.LastWriteTime:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{Environment.NewLine}" +
                "更新过程中当前远程连接会断开。确认继续？";
            DialogResult confirmed = MessageBox.Show(
                this,
                message,
                "确认远程更新",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (confirmed != DialogResult.Yes)
            {
                SetViewerStatus("已取消远程更新。", MutedTextColor);
                return;
            }

            _remoteUpdateButton.Enabled = false;
            SetViewerStatus("正在发送远程更新包...", MutedTextColor);
            await _viewerClient.SendRemoteUpdateAsync(packagePath);
            const string remoteUpdateRestartStatus =
                "远程更新包已发送，等待被控端校验并重启。";
            MarkRemoteUpdateRestartExpected(
                Environment.TickCount64);
            string displayedStatus =
                remoteUpdateRestartStatus;
            if (!_viewerClient.IsConnected)
            {
                ConsumeExpectedRemoteUpdateRestart(
                    Environment.TickCount64);
                displayedStatus =
                    ResolveDisconnectedViewerStatus(
                        remoteUpdateRestartStatus);
            }

            SetViewerStatus(
                displayedStatus,
                SuccessTextColor);
        }
        catch (Exception ex) when (ex is IOException or
            UnauthorizedAccessException or
            InvalidOperationException or
            ObjectDisposedException or
            ArgumentException or
            NotSupportedException or
            System.Security.SecurityException or
            System.ComponentModel.Win32Exception)
        {
            if (!_isClosing && !IsDisposed)
            {
                Interlocked.Exchange(
                    ref _remoteUpdateRestartExpectedUntil,
                    0);
                SetViewerStatus($"远程更新失败：{ex.Message}", DangerColor);
            }
        }
        finally
        {
            if (!_isClosing && !IsDisposed)
            {
                ApplyViewerCapabilityState(_viewerClient.IsConnected);
            }
        }
    }

    private async Task PullRemoteUpdatePackageAsync(string? remoteBuildStamp)
    {
        try
        {
            string message =
                $"远端版本较新，将从被控端拉取 RemoteDesk.exe 并更新本机控制端。{Environment.NewLine}{Environment.NewLine}" +
                $"本机版本：{RemoteDeskBuildInfo.FormatBuildStamp(RemoteDeskBuildInfo.BuildStamp)}{Environment.NewLine}" +
                $"远端版本：{RemoteDeskBuildInfo.FormatBuildStamp(remoteBuildStamp)}{Environment.NewLine}{Environment.NewLine}" +
                "更新过程中当前远程连接会断开，本机 RemoteDesk 会自动重启。确认继续？";
            DialogResult confirmed = MessageBox.Show(
                this,
                message,
                "确认拉取远端更新",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (confirmed != DialogResult.Yes)
            {
                SetViewerStatus("已取消拉取远端更新。", MutedTextColor);
                return;
            }

            _remoteUpdateButton.Enabled = false;
            SetViewerStatus("正在请求远端回传更新包...", MutedTextColor);
            await _viewerClient.RequestRemoteUpdatePackageAsync();
        }
        catch (Exception ex) when (ex is IOException or
            UnauthorizedAccessException or
            InvalidOperationException or
            ObjectDisposedException or
            ArgumentException or
            NotSupportedException or
            System.Security.SecurityException or
            System.ComponentModel.Win32Exception)
        {
            if (!_isClosing && !IsDisposed)
            {
                SetViewerStatus($"拉取远端更新失败：{ex.Message}", DangerColor);
            }
        }
        finally
        {
            if (!_isClosing && !IsDisposed)
            {
                ApplyViewerCapabilityState(_viewerClient.IsConnected);
            }
        }
    }

    private static string? ResolveLocalRemoteUpdatePackagePath()
    {
        return RemoteUpdater.TryGetCurrentPackagePath() ?? FindDefaultRemoteUpdatePackagePath();
    }

    private static string? FindDefaultRemoteUpdatePackagePath()
    {
        var candidates = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) ||
                !File.Exists(path) ||
                !string.Equals(Path.GetFileName(path), "RemoteDesk.exe", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            candidates[Path.GetFullPath(path)] = File.GetLastWriteTimeUtc(path);
        }

        AddCandidate(Environment.ProcessPath);
        AddCandidate(Path.Combine(AppContext.BaseDirectory, "RemoteDesk.exe"));

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            AddCandidate(Path.Combine(directory.FullName, "artifacts", "RemoteDesk-win-x64", "RemoteDesk.exe"));
            AddCandidate(Path.Combine(directory.FullName, "artifacts", "RemoteDesk.exe"));
        }

        return candidates
            .OrderByDescending(item => item.Value)
            .Select(item => item.Key)
            .FirstOrDefault();
    }

    private async Task PasteClipboardFilesFromMainAsync()
    {
        long fileGeneration = _viewerClient.InputConnectionGeneration;
        if (_pastingClipboardFilesFromMain)
        {
            return;
        }

        if (!CanConnectedViewer(RemoteDeviceCapabilities.FileReceive))
        {
            SetViewerStatus("远程设备未声明文件接收能力。", MutedTextColor);
            return;
        }

        _pastingClipboardFilesFromMain = true;
        _pasteFilesButton.Enabled = false;
        try
        {
            IReadOnlyList<string> clipboardFiles = await ClipboardTextService.GetFileDropListAsync();
            if (clipboardFiles.Count == 0)
            {
                SetViewerStatus(
                    "本机剪贴板没有可发送的文件。请先在资源管理器复制文件或文件夹，再点击“粘贴文件”或在远程窗口按 Ctrl+V。",
                    MutedTextColor);
                return;
            }

            SetViewerStatus("正在读取剪贴板文件信息...", MutedTextColor);
            FileTransferConfirmationPreview preview = await _viewerClient.PrepareFileTransferPreviewAsync(
                clipboardFiles,
                MaxClipboardFilePasteCount,
                fileGeneration);
            if (!ConfirmOutgoingFileTransfer(
                fileGeneration,
                preview,
                "确认粘贴文件",
                "即将把本机剪贴板文件发送到被控端。"))
            {
                SetViewerStatus("已取消剪贴板文件传输。", MutedTextColor);
                return;
            }

            SetViewerStatus("正在发送剪贴板文件...", MutedTextColor);
            ShowTransferTasks();
            RemoteFilePasteResult result = await _viewerClient.SendFilePastePlanToRemoteAsync(preview.Plan, expectedGeneration: fileGeneration);
            string status = RemoteViewerWindow.FormatClipboardFilePasteStatus(result, MaxClipboardFilePasteCount);
            Color statusColor = result.FailedFiles > 0
                ? DangerColor
                : result.SentFiles > 0
                    ? SuccessTextColor
                    : MutedTextColor;
            SetViewerStatus(status, statusColor);
            if (!_isClosing && !IsDisposed) FileTransferResultDialog.ShowResults(this, result, preview.Note);
        }
        catch (RemoteFileTransferCancelledException)
        {
            if (!_isClosing && !IsDisposed) SetViewerStatus("文件任务已取消，已完成的文件保留。", MutedTextColor);
        }
        catch (Exception ex) when (ex is TimeoutException or
            System.Runtime.InteropServices.ExternalException or
            IOException or
            UnauthorizedAccessException or
            InvalidOperationException or
            ObjectDisposedException)
        {
            if (!_isClosing && !IsDisposed)
            {
                ShowFileTransferFailure(ex.Message);
            }
        }
        finally
        {
            _pastingClipboardFilesFromMain = false;
            if (!_isClosing && !IsDisposed)
            {
                ApplyViewerCapabilityState(_viewerClient.IsConnected);
            }
        }
    }

    private bool ConfirmOutgoingFileTransfer(
        long expectedGeneration,
        FileTransferConfirmationPreview preview,
        string title,
        string actionText)
    {
        EnsureFileTargetCurrent(expectedGeneration);
        if (preview.Plan.Files.Count == 0)
        {
            SetViewerStatus("没有可传输的文件。", MutedTextColor);
            return false;
        }

        bool confirmed = FileTransferConfirmation.Confirm(
            this,
            title,
            actionText,
            preview.Items,
            preview.Note);
        EnsureFileTargetCurrent(expectedGeneration);
        return confirmed;
    }

    private void EnsureFileTargetCurrent(long generation)
    {
        if (!_viewerClient.IsConnected || _viewerClient.InputConnectionGeneration != generation)
            throw new IOException("连接已改变，原文件确认已失效，请在当前连接重新选择文件。");
    }

    private void ShowFileTransferFailure(string message)
    {
        if (_isClosing || IsDisposed) return;
        SetViewerStatus(message, DangerColor);
        MessageBox.Show(this, message, "文件传输未完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private bool ConfirmRemoteClipboardFileTransfer(
        IReadOnlyList<FileTransferConfirmationItem> items,
        string? note)
        => ConfirmRemoteClipboardFileTransfer(items, note, null);

    private bool ConfirmRemoteClipboardFileTransfer(
        IReadOnlyList<FileTransferConfirmationItem> items,
        string? note,
        RemoteViewerWindow? requestedWindow)
    {
        if (_isClosing || IsDisposed || !IsHandleCreated || items.Count == 0)
        {
            return false;
        }

        bool confirmed = false;
        void ConfirmOnUi()
        {
            if (_isClosing || IsDisposed)
            {
                confirmed = false;
                return;
            }

            SetViewerStatus($"远端准备取回 {items.Count} 项文件，等待确认。", MutedTextColor);
            confirmed = FileTransferConfirmation.Confirm(
                requestedWindow is { IsDisposed: false, Visible: true } ? requestedWindow : GetRemoteFileConfirmationOwner(),
                "确认取回远端文件",
                "被控端准备把以下文件传回本机。确认后会保存到本机接收目录，并自动放入本机文件剪贴板，可在资源管理器按 Ctrl+V。",
                items,
                note);
            SetViewerStatus(
                confirmed
                    ? "已确认取回远端文件，正在接收…"
                    : "已取消取回远端文件。",
                confirmed ? MutedTextColor : DangerColor);
        }

        try
        {
            if (InvokeRequired)
            {
                Invoke((MethodInvoker)ConfirmOnUi);
            }
            else
            {
                ConfirmOnUi();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }

        return confirmed;
    }

    private IWin32Window GetRemoteFileConfirmationOwner()
    {
        if (_viewerWindow is { IsDisposed: false, Visible: true } viewerWindow)
        {
            return viewerWindow;
        }

        return this;
    }

    private async Task PullRemoteClipboardFilesAsync()
    {
        if (_pullingRemoteFilesFromMain || _viewerClient.IsRemoteClipboardFileRequestPending)
        {
            SetViewerStatus("远端文件正在取回，请等待当前操作完成。", MutedTextColor);
            return;
        }

        if (!CanConnectedViewer(RemoteDeviceCapabilities.FileSend))
        {
            SetViewerStatus("远程设备未声明文件回传能力。", MutedTextColor);
            return;
        }

        _remoteFilePullStatusStage = RemoteFilePullStatusStage.Waiting;
        SetRemoteFilePullPending(true);
        ShowTransferTasks();
        try
        {
            SetViewerStatus(
                $"正在请求取回远端剪贴板文件…（{RemoteFilePullUi.ShortcutText}）",
                MutedTextColor);
            bool requested = await _viewerClient.RequestRemoteClipboardFilesAsync();
            if (!requested && !_viewerClient.IsRemoteClipboardFileRequestPending)
            {
                SetRemoteFilePullPending(false);
            }
        }
        catch (Exception ex) when (ex is IOException or
            UnauthorizedAccessException or
            InvalidOperationException or
            ObjectDisposedException)
        {
            if (!_isClosing && !IsDisposed)
            {
                SetRemoteFilePullPending(false);
                SetViewerStatus($"取回远端文件失败：{ex.Message}", DangerColor);
            }
        }
        finally
        {
            if (!_isClosing &&
                !IsDisposed &&
                !_viewerClient.IsRemoteClipboardFileRequestPending)
            {
                SetRemoteFilePullPending(false);
            }
        }
    }

    private void OnViewerCaptureTargetsReceived(
        CaptureTargetsUpdate update)
    {
        OnUi(() =>
        {
            if (!_viewerClient.IsCurrentCaptureTargetsUpdate(
                    update))
            {
                return;
            }

            IReadOnlyList<CaptureTargetInfo> targets =
                update.Targets;
            string? restoreTargetId = _pendingViewerCaptureTargetRestore ? _settings.Viewer.CaptureTargetId : null;
            CaptureTargetInfo? previousSelected =
                _viewerCaptureTargetBox.SelectedItem as
                    CaptureTargetInfo;
            string? selectedId = restoreTargetId ??
                previousSelected?.Id;
            CaptureTargetInfo? selectedTarget = null;
            _updatingViewerCaptureTargets = true;
            try
            {
                _viewerCaptureTargetBox.Items.Clear();
                foreach (CaptureTargetInfo target in targets)
                {
                    _viewerCaptureTargetBox.Items.Add(target);
                }

                selectedTarget = targets.FirstOrDefault(target =>
                    string.Equals(
                        target.Id,
                        selectedId,
                        StringComparison.OrdinalIgnoreCase));
                if (selectedTarget is null &&
                    restoreTargetId is null &&
                    previousSelected is not null)
                {
                    // A physical target disappears from the refreshed list.
                    // Retain the host-owned selection until its dedicated
                    // availability transition arrives; choosing the first
                    // list item here would falsely imply an aggregate/primary
                    // fallback that the host deliberately does not perform.
                    selectedTarget = previousSelected;
                    _viewerCaptureTargetBox.Items.Add(
                        previousSelected);
                }

                selectedTarget ??= targets.FirstOrDefault();
                if (selectedTarget is not null)
                {
                    _viewerCaptureTargetBox.SelectedItem = selectedTarget;
                }
            }
            finally
            {
                _updatingViewerCaptureTargets = false;
            }

            if (selectedTarget is not null &&
                restoreTargetId is not null &&
                string.Equals(selectedTarget.Id, restoreTargetId, StringComparison.OrdinalIgnoreCase))
            {
                _pendingViewerCaptureTargetRestore = false;
                _ = _viewerClient.SelectCaptureTargetAsync(selectedTarget.Id);
            }
            else if (restoreTargetId is not null)
            {
                _pendingViewerCaptureTargetRestore = false;
            }

            _viewerWindow?.SetCaptureTargets(
                targets,
                (_viewerCaptureTargetBox.SelectedItem as
                    CaptureTargetInfo)?.Id);
        });
    }

    private void OnViewerCaptureTargetAvailabilityChanged(
        CaptureTargetAvailabilityUpdate update)
    {
        OnUi(() =>
        {
            if (!_viewerClient
                    .IsCurrentCaptureTargetAvailabilityUpdate(
                        update))
            {
                return;
            }

            CaptureTargetInfo displayTarget =
                update.IsAvailable
                    ? update.Target
                    : update.Target with
                    {
                        DisplayName =
                            update.Target.DisplayName +
                            "（暂不可用）"
                    };
            SelectViewerCaptureTarget(displayTarget);
            SetViewerStatus(
                update.DisplayMessage,
                update.IsAvailable
                    ? SuccessTextColor
                    : DangerColor);
        });
    }

    private void OnViewerClipboardStatusReceived(
        string message)
    {
        // A modern viewer has a dedicated capture-target status path. Keep
        // the client's legacy ClipboardStatus event intact for compatibility,
        // but do not label its machine envelope as a clipboard operation.
        if (CaptureTargetAvailabilityStatusCodec.TryParse(
                message,
                out _))
        {
            return;
        }

        OnUi(() => SetViewerStatus(
            message,
            MutedTextColor));
    }

    private void OnViewerDeviceInfoReceived(
        RemoteDeviceInfoUpdate update)
    {
        if (!_viewerClient.IsCurrentDeviceInfoUpdate(update))
        {
            return;
        }

        Interlocked.Exchange(
            ref _lastAcceptedViewerConnectionGeneration,
            update.ConnectionGeneration);

        ViewerReconnectIntent? qualifiedIntent = null;
        bool scheduleStabilityCheck = false;
        lock (_viewerReconnectLock)
        {
            long reconnectAttemptOrdinal =
                _viewerReconnectConnecting &&
                _viewerReconnectIntent is { } reconnecting
                    ? reconnecting
                        .ActiveReconnectAttemptOrdinal
                    : 0;
            ViewerReconnectQualificationResult qualification =
                _viewerReconnectQualification
                    .ObserveDeviceInfo(
                        update.ConnectionGeneration,
                        reconnectAttemptOrdinal);
            if (qualification.Accepted &&
                qualification.Connection is { } connection)
            {
                if (_viewerReconnectIntent is null &&
                    qualification.IntentCreated)
                {
                    _viewerReconnectIntent =
                        new ViewerReconnectIntent(
                            qualification.IntentId,
                            connection);
                    _nextViewerReconnectGeneration = Math.Max(
                        _nextViewerReconnectGeneration,
                        qualification.IntentId);
                    _viewerReconnectTask = null;
                    _viewerReconnectRequested = false;
                    _viewerReconnectConnecting = false;
                    _pendingViewerConnection = null;
                }

                if (_viewerReconnectIntent is { } intent &&
                    intent.Generation ==
                        qualification.IntentId &&
                    _viewerReconnectQualification.IsCurrent(
                        intent.Generation,
                        update.ConnectionGeneration))
                {
                    qualifiedIntent = intent;
                    scheduleStabilityCheck =
                        RegisterQualifiedViewerConnectionLocked(
                            intent,
                            update.ConnectionGeneration,
                            qualification
                                .ReconnectAttemptOrdinal);
                }
            }
        }

        if (scheduleStabilityCheck &&
            qualifiedIntent is not null)
        {
            _ = RunViewerReconnectStabilityWindowAsync(
                qualifiedIntent,
                update.ConnectionGeneration);
        }

        RegisterViewerTelemetryConnection(
            update.ConnectionGeneration,
            qualifiedIntent?.Generation ??
                GetCurrentViewerTelemetryIntentGeneration());

        OnUi(() =>
        {
            if (!_viewerClient.IsCurrentDeviceInfoUpdate(
                    update))
            {
                return;
            }

            RemoteDeviceDescriptor device = update.Device;
            _lastConnectedDeviceInfo = device;
            RefreshViewerWindowTitles();
            _connectedViewerCapabilities = NormalizeCapabilities(device.Capabilities);
            ApplyViewerCapabilityState(_viewerClient.IsConnected);
            _viewerWindow?.SetRemotePlatform(device.Platform);
            if (_viewerClient.IsConnected &&
                !_connectedViewerCapabilities.HasFlag(RemoteDeviceCapabilities.InputControl))
            {
                SetViewerStatus(
                    $"已加密连接 | 仅观看：远程设备未声明输入控制能力。远端版本 {RemoteDeskBuildInfo.FormatBuildStamp(device.BuildStamp)}",
                    MutedTextColor);
            }
            else if (_viewerClient.IsConnected && _viewerClient.IsLocalInputPaused)
            {
                SetViewerStatus($"已加密连接 | 仅观看（本地暂停输入） | 远端版本 {RemoteDeskBuildInfo.FormatBuildStamp(device.BuildStamp)}", MutedTextColor);
            }
            else if (_viewerClient.IsConnected)
            {
                SetViewerStatus(
                    $"已加密连接 | 远端版本 {RemoteDeskBuildInfo.FormatBuildStamp(device.BuildStamp)}",
                    SuccessTextColor);
            }

            RememberCurrentViewerDevice();
        });
    }

    private void OnViewerCaptureTargetChanged(
        CaptureTargetChangedUpdate update)
    {
        OnUi(() =>
        {
            if (!_viewerClient
                    .IsCurrentCaptureTargetChangedUpdate(
                        update))
            {
                return;
            }

            CaptureTargetInfo target = update.Target;
            SelectViewerCaptureTarget(target);
            _settings.Viewer.CaptureTargetId = target.Id;
            SaveSettingsFromUi();
            string inputMode = !_viewerClient.IsLocalInputPaused && NormalizeCapabilities(_connectedViewerCapabilities).HasFlag(RemoteDeviceCapabilities.InputControl)
                ? string.Empty
                : " | 仅观看";
            SetViewerStatus($"已加密连接{inputMode} | {target.DisplayName}", SuccessTextColor);
        });
    }

    private void SelectViewerCaptureTarget(CaptureTargetInfo target)
    {
        _updatingViewerCaptureTargets = true;
        try
        {
            for (int index = 0; index < _viewerCaptureTargetBox.Items.Count; index++)
            {
                if (_viewerCaptureTargetBox.Items[index] is CaptureTargetInfo current &&
                    string.Equals(current.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(
                            current.DisplayName,
                            target.DisplayName,
                            StringComparison.Ordinal))
                    {
                        _viewerCaptureTargetBox.Items[index] =
                            target;
                    }

                    _viewerCaptureTargetBox.SelectedIndex = index;
                    return;
                }
            }

            _viewerCaptureTargetBox.Items.Add(target);
            _viewerCaptureTargetBox.SelectedItem = target;
        }
        finally
        {
            _updatingViewerCaptureTargets = false;
        }
    }

    private static RemoteDeviceCapabilities DefaultViewerCapabilities =>
        RemoteDeviceCapabilityInfo.LegacyWindows(canRemoteStart: false);

    private void PrepareViewerCapabilitiesForConnection()
    {
        RemoteDeviceListItem? selectedDevice = GetSelectedRemoteDevice();
        _lastConnectedDeviceInfo = null;
        _connectedViewerCapabilities = NormalizeCapabilities(selectedDevice?.Capabilities ?? DefaultViewerCapabilities);
        ApplyViewerCapabilityState(_viewerClient.IsConnected);
    }

    private void ApplyViewerCapabilityState(bool connected)
    {
        RemoteDeviceCapabilities capabilities = NormalizeCapabilities(_connectedViewerCapabilities);
        _viewerCaptureTargetBox.Enabled = connected && capabilities.HasFlag(RemoteDeviceCapabilities.CaptureTargetSelection);
        _sendClipboardButton.Enabled = connected && !_viewerClient.IsLocalInputPaused && capabilities.HasFlag(RemoteDeviceCapabilities.ClipboardText);
        _viewerInputPauseButton.Enabled = connected || _viewerClient.IsLocalInputPaused;
        _viewerInputPauseButton.Text = _viewerClient.IsLocalInputPaused ? "仅观看：开" : "仅观看：关";
        _readClipboardButton.Enabled = connected && capabilities.HasFlag(RemoteDeviceCapabilities.ClipboardText);
        _sendFileButton.Enabled = connected && capabilities.HasFlag(RemoteDeviceCapabilities.FileReceive);
        _pasteFilesButton.Enabled = !_pastingClipboardFilesFromMain &&
            connected &&
            capabilities.HasFlag(RemoteDeviceCapabilities.FileReceive);
        _pullRemoteFilesButton.Enabled = !_pullingRemoteFilesFromMain &&
            connected &&
            capabilities.HasFlag(RemoteDeviceCapabilities.FileSend);
        _remoteUpdateButton.Enabled =
            connected &&
            RemoteUpdater.CanApplyRemoteUpdate &&
            capabilities.HasFlag(RemoteDeviceCapabilities.RemoteUpdate);
        _viewerWindow?.SetInputEnabled(connected && capabilities.HasFlag(RemoteDeviceCapabilities.InputControl));
        _viewerWindow?.SetClipboardTextEnabled(connected && capabilities.HasFlag(RemoteDeviceCapabilities.ClipboardText));
        _viewerWindow?.SetFilePasteEnabled(connected && capabilities.HasFlag(RemoteDeviceCapabilities.FileReceive));
        _viewerWindow?.SetFileDropPasteEnabled(connected && capabilities.HasFlag(RemoteDeviceCapabilities.FileDropPaste));
        _viewerWindow?.SetRemoteFilePullEnabled(connected && capabilities.HasFlag(RemoteDeviceCapabilities.FileSend));
        _viewerWindow?.SetCaptureTargetSelectionEnabled(
            connected &&
            capabilities.HasFlag(
                RemoteDeviceCapabilities
                    .CaptureTargetSelection));
        UpdateViewerCapabilityToolTips(connected, capabilities);
    }

    private void UpdateViewerCapabilityToolTips(bool connected, RemoteDeviceCapabilities capabilities)
    {
        string disconnected = "连接成功后可用。";
        string checksumSuffix = capabilities.HasFlag(RemoteDeviceCapabilities.FileChecksum)
            ? " 支持时会自动校验 SHA-256。"
            : string.Empty;
        SetToolTip(
            _sendClipboardButton,
            _viewerClient.IsLocalInputPaused ? "仅观看已开启；恢复控制后才能向远端写入剪贴板。" :
            connected && capabilities.HasFlag(RemoteDeviceCapabilities.ClipboardText)
                ? "把本机文本剪贴板写入远端；远程窗口 Ctrl+V 使用远端剪贴板。"
                : disconnected);
        SetToolTip(
            _readClipboardButton,
            connected && capabilities.HasFlag(RemoteDeviceCapabilities.ClipboardText)
                ? "读取远端文本剪贴板到本机。远程窗口 Ctrl+C/Ctrl+X 后也会自动读取。"
                : disconnected);
        SetToolTip(
            _sendFileButton,
            connected && capabilities.HasFlag(RemoteDeviceCapabilities.FileReceive)
                ? $"选择本机文件发送到远端接收目录（一次最多 {MaxClipboardFilePasteCount} 项）；传输前确认清单，传输任务中可查看进度和取消。{checksumSuffix}"
                : disconnected);
        SetToolTip(_sendAccountPackageButton, connected ? "在当前远端登录 Codex 或 Claude Code。" : "在本机终端打开 Codex 或 Claude Code 官方登录。");
        SetToolTip(
            _pasteFilesButton,
            connected && capabilities.HasFlag(RemoteDeviceCapabilities.FileReceive)
                ? capabilities.HasFlag(RemoteDeviceCapabilities.FileDropPaste)
                    ? $"把资源管理器已复制的本机文件发送到远端；远程窗口拖放会尝试粘贴到远端当前位置。{checksumSuffix}"
                    : $"把资源管理器已复制的本机文件发送到远端下载目录。{checksumSuffix}"
                : disconnected);
        SetToolTip(
            _pullRemoteFilesButton,
            connected && capabilities.HasFlag(RemoteDeviceCapabilities.FileSend)
                ? RemoteFilePullUi.BuildAvailableToolTip(
                    capabilities.HasFlag(RemoteDeviceCapabilities.FileChecksum))
                : disconnected);
        SetToolTip(
            _remoteUpdateButton,
            connected && capabilities.HasFlag(RemoteDeviceCapabilities.RemoteUpdate)
                ? "自动比较本机和远端版本；本机较新则推送更新远端，远端较新则拉回更新本机。连接会短暂断开。"
                : connected
                    ? "当前远程设备不支持远程自更新。"
                    : disconnected);
        SetToolTip(
            _viewerCaptureTargetBox,
            connected && capabilities.HasFlag(RemoteDeviceCapabilities.CaptureTargetSelection)
                ? "切换被控端捕获的屏幕。"
                : disconnected);
    }

    private bool CanConnectedViewer(RemoteDeviceCapabilities capability)
    {
        return _viewerClient.IsConnected && NormalizeCapabilities(_connectedViewerCapabilities).HasFlag(capability);
    }

    private static RemoteDeviceCapabilities NormalizeCapabilities(RemoteDeviceCapabilities capabilities)
    {
        return capabilities == RemoteDeviceCapabilities.None ? DefaultViewerCapabilities : capabilities;
    }

    private void ClearViewerCaptureTargets()
    {
        _updatingViewerCaptureTargets = true;
        try
        {
            _viewerCaptureTargetBox.Items.Clear();
        }
        finally
        {
            _updatingViewerCaptureTargets = false;
        }

        _viewerWindow?.SetCaptureTargets(
            Array.Empty<CaptureTargetInfo>(),
            selectedTargetId: null);
    }

    private void OnUi(Action action)
    {
        if (_isClosing || IsDisposed)
        {
            return;
        }

        try
        {
            if (InvokeRequired)
            {
                if (!IsHandleCreated)
                {
                    return;
                }

                BeginInvoke((Action)(() => RunUiAction(action)));
            }
            else
            {
                RunUiAction(action);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private void RunUiAction(Action action)
    {
        if (_isClosing || IsDisposed)
        {
            return;
        }

        try
        {
            action();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private TabPage CreatePage(string title)
    {
        return new TabPage(title)
        {
            AutoScroll = true,
            BackColor = AppBackColor,
            Padding = new Padding(0)
        };
    }

    private TableLayoutPanel CreateSection(
        string title,
        string? subtitle = null,
        bool sizeToContent = false,
        Control? headerAction = null)
    {
        var shell = new BufferedTableLayoutPanel
        {
            Dock = sizeToContent
                ? DockStyle.Top
                : DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = sizeToContent
                ? AutoSizeMode.GrowAndShrink
                : AutoSizeMode.GrowOnly,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = SurfaceBackColor,
            Margin = new Padding(0, 0, 12, 0)
        };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        shell.RowStyles.Add(new RowStyle(
            sizeToContent
                ? SizeType.AutoSize
                : SizeType.Percent,
            sizeToContent ? 0 : 100));
        shell.Paint += (_, args) =>
        {
            using var pen = new Pen(PanelBorderColor);
            Rectangle bounds = shell.ClientRectangle;
            bounds.Width -= 1;
            bounds.Height -= 1;
            args.Graphics.DrawRectangle(pen, bounds);
        };

        var header = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = string.IsNullOrWhiteSpace(subtitle) ? 1 : 2,
            BackColor = SurfaceMutedColor,
            Padding = new Padding(14, 10, 14, 9),
            Margin = new Padding(1, 1, 1, 0)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var titleLabel = new Label
        {
            Text = title,
            Dock = DockStyle.Top,
            AutoSize = true,
            BackColor = SurfaceMutedColor,
            ForeColor = TextColor,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0)
        };
        header.Controls.Add(titleLabel, 0, 0);
        if (headerAction is not null)
        {
            header.ColumnCount = 2;
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            titleLabel.Dock = DockStyle.Fill;
            titleLabel.TextAlign = ContentAlignment.MiddleLeft;
            headerAction.Margin = Padding.Empty;
            headerAction.Padding = new Padding(9, 3, 9, 3);
            headerAction.MinimumSize = new Size(84, 30);
            header.Controls.Add(headerAction, 1, 0);
            if (header.RowCount == 2) header.SetRowSpan(headerAction, 2);
        }
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            header.Controls.Add(new Label
            {
                Text = subtitle,
                Dock = DockStyle.Top,
                AutoSize = true,
                BackColor = SurfaceMutedColor,
                ForeColor = MutedTextColor,
                Font = new Font(Font.FontFamily, 8.5F, FontStyle.Regular),
                Margin = new Padding(0, 2, 0, 0)
            }, 0, 1);
        }

        var content = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = sizeToContent
                ? AutoSizeMode.GrowAndShrink
                : AutoSizeMode.GrowOnly,
            ColumnCount = 2,
            Padding = new Padding(14),
            BackColor = SurfaceBackColor,
            Margin = new Padding(1, 0, 1, 1)
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        int desiredLabelWidth = 104;
        bool sizingLabels = false;
        void FitLabelColumn(bool measure)
        {
            if (sizingLabels || content.IsDisposed) return;
            sizingLabels = true;
            try
            {
                if (measure)
                    desiredLabelWidth = Math.Max(ResponsiveWindowLayout.ScaleLogical(104, content.DeviceDpi),
                        content.Controls.OfType<Label>().Where(label => content.GetColumn(label) == 0 && content.GetColumnSpan(label) == 1)
                            .Select(label => TextRenderer.MeasureText(label.Text, label.Font, Size.Empty,
                                TextFormatFlags.SingleLine).Width + label.Margin.Horizontal + label.Padding.Horizontal + 4)
                            .DefaultIfEmpty(0).Max());
                int available = content.ClientSize.Width - content.Padding.Horizontal;
                if (available <= 0) return;
                int width = Math.Min(desiredLabelWidth, Math.Max(40, (int)(available * .45)));
                if (Math.Abs(content.ColumnStyles[0].Width - width) >= 1) content.ColumnStyles[0].Width = width;
            }
            finally { sizingLabels = false; }
        }
        content.ControlAdded += (_, args) =>
        {
            if (args.Control is Label label)
            {
                // An inherited font reaches the child after the parent's
                // FontChanged event. Re-measure using the final child font.
                label.FontChanged += (_, _) => FitLabelColumn(measure: true);
                label.TextChanged += (_, _) => FitLabelColumn(measure: true);
            }
            FitLabelColumn(measure: true);
        };
        content.FontChanged += (_, _) => FitLabelColumn(measure: true);
        content.DpiChangedAfterParent += (_, _) => FitLabelColumn(measure: true);
        content.ClientSizeChanged += (_, _) => FitLabelColumn(measure: false);

        shell.Controls.Add(header, 0, 0);
        shell.Controls.Add(content, 0, 1);
        return content;
    }

    private static NumericUpDown CreatePortInput()
    {
        var input = new NumericUpDown
        {
            Minimum = 1024,
            Maximum = 65535,
            Value = Protocol.DefaultPort,
            Width = 96
        };
        StyleInput(input);
        return input;
    }

    private static TextBox CreatePasswordInput()
    {
        var input = new TextBox
        {
            Width = 180,
            PlaceholderText = "设备密钥",
            UseSystemPasswordChar = true
        };
        StyleInput(input);
        return input;
    }

    private static Label CreateToolbarLabel(string text)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = MutedTextColor,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(8, 8, 4, 0)
        };
    }

    internal static FlowLayoutPanel
        CreateNonWrappingToolbarField(
            string labelText,
            Control input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(labelText);
        ArgumentNullException.ThrowIfNull(input);

        var field = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0),
            Margin = new Padding(0),
            TabStop = false
        };
        field.Controls.Add(CreateToolbarLabel(labelText));
        field.Controls.Add(input);
        return field;
    }

    private static Label CreateMutedLabel(string text)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = MutedTextColor,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(8, 6, 2, 0)
        };
    }

    private static Label CreateFieldLabel(string text)
    {
        return new Label
        {
            Text = text,
            Dock = DockStyle.Fill,
            AutoSize = true,
            ForeColor = MutedTextColor,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 7, 8, 7)
        };
    }

    private static Label CreateStatusBadge(string text, Color backColor, Color foreColor)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            BackColor = backColor,
            ForeColor = foreColor,
            Padding = new Padding(11, 7, 11, 7),
            Margin = new Padding(8, 3, 0, 0),
            TextAlign = ContentAlignment.MiddleCenter
        };
    }

    private static Label CreateStatusLine(string text)
    {
        return new Label
        {
            Text = text,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoEllipsis = false,
            ForeColor = MutedTextColor,
            TextAlign = ContentAlignment.TopLeft,
            Margin = new Padding(0),
            UseMnemonic = false
        };
    }

    private static Button CreatePrimaryButton(string text)
    {
        return CreateButton(text, PrimaryColor, Color.White, PrimaryColor);
    }

    private static Button CreateSecondaryButton(string text)
    {
        return CreateButton(text, SurfaceBackColor, TextColor, PanelBorderColor);
    }

    private static Button CreateButton(string text, Color backColor, Color foreColor, Color borderColor)
    {
        var button = new WrappingActionButton
        {
            Text = text,
            AutoSize = true,
            MinimumSize = new Size(96, 36),
            Padding = new Padding(13, 5, 13, 5),
            Margin = new Padding(0, 0, 8, 8),
            FlatStyle = FlatStyle.Flat,
            BackColor = backColor,
            ForeColor = foreColor,
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderColor = borderColor;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.MouseOverBackColor = GetButtonHoverColor(backColor);
        button.FlatAppearance.MouseDownBackColor = GetButtonPressedColor(backColor);
        return button;
    }

    private static void ApplyButtonStyle(Button button, Color backColor, Color foreColor, Color borderColor)
    {
        button.BackColor = backColor;
        button.ForeColor = foreColor;
        button.FlatAppearance.BorderColor = borderColor;
        button.FlatAppearance.MouseOverBackColor = GetButtonHoverColor(backColor);
        button.FlatAppearance.MouseDownBackColor = GetButtonPressedColor(backColor);
        button.UseVisualStyleBackColor = false;
    }

    private static Color GetButtonHoverColor(Color backColor)
    {
        if (backColor == PrimaryColor)
        {
            return Color.FromArgb(29, 78, 216);
        }

        if (backColor == DangerColor)
        {
            return Color.FromArgb(185, 28, 28);
        }

        return Color.FromArgb(248, 250, 252);
    }

    private static Color GetButtonPressedColor(Color backColor)
    {
        if (backColor == PrimaryColor)
        {
            return Color.FromArgb(30, 64, 175);
        }

        if (backColor == DangerColor)
        {
            return Color.FromArgb(153, 27, 27);
        }

        return Color.FromArgb(241, 245, 249);
    }

    private static void SetStatusBadge(Label label, string text, Color backColor, Color foreColor)
    {
        label.Text = text;
        label.BackColor = backColor;
        label.ForeColor = foreColor;
    }

    private static void StyleInput(Control control)
    {
        control.Margin = new Padding(0, 3, 12, 3);

        switch (control)
        {
            case TextBox textBox:
                textBox.BorderStyle = BorderStyle.FixedSingle;
                textBox.BackColor = SurfaceBackColor;
                textBox.ForeColor = TextColor;
                textBox.MinimumSize = new Size(0, Math.Max(30, textBox.MinimumSize.Height));
                break;
            case ComboBox comboBox:
                comboBox.FlatStyle = FlatStyle.Flat;
                comboBox.BackColor = SurfaceBackColor;
                comboBox.ForeColor = TextColor;
                comboBox.MinimumSize = new Size(0, 30);
                break;
            case NumericUpDown numericUpDown:
                numericUpDown.BorderStyle = BorderStyle.FixedSingle;
                numericUpDown.BackColor = SurfaceBackColor;
                numericUpDown.ForeColor = TextColor;
                numericUpDown.MinimumSize = new Size(0, 30);
                break;
            case TrackBar trackBar:
                trackBar.Height = 32;
                break;
            case CheckBox checkBox:
                checkBox.ForeColor = TextColor;
                checkBox.Margin = new Padding(0, 7, 12, 7);
                checkBox.Cursor = Cursors.Hand;
                break;
        }
    }

    private static void AddSettingRow(
        TableLayoutPanel table,
        int row,
        string label,
        Control control)
    {
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        StyleInput(control);
        if (control is TextBox or ComboBox)
        {
            // A fixed, unanchored input in an AutoSize percent column can
            // retain a zero-width measurement from an initially hidden tab.
            // Let the actual settings column assign its width instead.
            control.Dock = DockStyle.Top;
        }
        else if (control is NumericUpDown)
        {
            control.MinimumSize = new Size(control.Width, control.MinimumSize.Height);
        }
        table.Controls.Add(CreateFieldLabel(label), 0, row);
        table.Controls.Add(control, 1, row);
        if (control is CheckBox checkBox) ResponsiveWindowLayout.ConfigureWrappedCheckBox(checkBox);
    }

    private sealed class BufferedTabControl : TabControl
    {
        public BufferedTabControl()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
        }
    }

    private sealed class BufferedTableLayoutPanel : TableLayoutPanel
    {
        public BufferedTableLayoutPanel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
        }
    }

    private sealed class BufferedPanel : Panel
    {
        public BufferedPanel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
        }
    }

    internal sealed class RemoteDeviceListItem
    {
        private RemoteDeviceListItem(
            string machineName,
            string? remark,
            string address,
            int port,
            string captureTarget,
            string platform,
            RemoteDeviceCapabilities capabilities,
            string? buildStamp,
            bool isHostRunning,
            bool canRemoteStart,
            bool isSaved,
            bool isSavedOnly,
            DateTimeOffset? lastConnectedAt,
            string? deviceId = null)
        {
            MachineName = machineName;
            DeviceId = RemoteDeviceIdentity.Normalize(deviceId);
            Remark = AppSettingsService
                .NormalizeSavedDeviceRemark(remark);
            Address = address;
            Port = port;
            CaptureTarget = captureTarget;
            Platform = platform;
            Capabilities = capabilities;
            BuildStamp = RemoteDeskBuildInfo.NormalizeBuildStamp(buildStamp);
            IsHostRunning = isHostRunning;
            CanRemoteStart = canRemoteStart;
            IsSaved = isSaved;
            IsSavedOnly = isSavedOnly;
            LastConnectedAt = lastConnectedAt;
        }

        public string MachineName { get; }
        public string? DeviceId { get; }

        public string? Remark { get; }

        public string? SharedName { get; private init; }
        public string? DirectoryDeviceId { get; private init; }
        public bool ReplacedAtAddress { get; private init; }
        public bool IsRelayReported { get; private init; }
        public int? WindowsSshPort { get; private init; }
        public string? KnownPlatform { get; private init; }
        public string DisplayName => SharedName ?? Remark ?? MachineName;
        public string ListTitle => ReplacedAtAddress ? DisplayName + "（旧记录）" : DisplayName;
        public string SelectionStatus => $"已选择 {ListTitle} ({NetworkUtils.FormatEndpoint(Address, Port)})，{GetLongStatus()}";

        public string Address { get; }

        public int Port { get; }

        public string CaptureTarget { get; }

        public string Platform { get; }

        public RemoteDeviceCapabilities Capabilities { get; }

        public string? BuildStamp { get; }

        public bool IsHostRunning { get; }

        public bool CanRemoteStart { get; }

        public bool IsSaved { get; }

        public bool IsSavedOnly { get; }

        public DateTimeOffset? LastConnectedAt { get; }

        public bool CanOpenViewerNow => IsRelayReported ? Capabilities.HasFlag(RemoteDeviceCapabilities.RemoteDesktop) :
            IsSavedOnly || IsHostRunning || CanRemoteStart;

        internal bool HasSameSnapshot(RemoteDeviceListItem other) =>
            MachineName == other.MachineName && DeviceId == other.DeviceId && Remark == other.Remark &&
            SharedName == other.SharedName && DirectoryDeviceId == other.DirectoryDeviceId && ReplacedAtAddress == other.ReplacedAtAddress &&
            IsRelayReported == other.IsRelayReported &&
            WindowsSshPort == other.WindowsSshPort && KnownPlatform == other.KnownPlatform &&
            Address == other.Address && Port == other.Port && CaptureTarget == other.CaptureTarget &&
            Platform == other.Platform && Capabilities == other.Capabilities && BuildStamp == other.BuildStamp &&
            IsHostRunning == other.IsHostRunning && CanRemoteStart == other.CanRemoteStart &&
            IsSaved == other.IsSaved && IsSavedOnly == other.IsSavedOnly && LastConnectedAt == other.LastConnectedAt;

        public static RemoteDeviceListItem FromDiscovered(DiscoveredHost host, SavedRemoteDevice? savedDevice, string? sharedName = null)
        {
            return new RemoteDeviceListItem(
                string.IsNullOrWhiteSpace(host.MachineName) ? host.Address : host.MachineName,
                savedDevice?.Remark,
                host.Address,
                host.Port,
                host.CaptureTarget,
                RemoteDevicePlatforms.Normalize(host.Platform, RemoteDevicePlatforms.Windows),
                host.Capabilities,
                host.BuildStamp,
                host.IsHostRunning,
                host.CanRemoteStart,
                isSaved: savedDevice is not null,
                isSavedOnly: false,
                GetSavedLastConnectedAt(savedDevice), host.DeviceId ?? savedDevice?.DeviceId)
            { SharedName = sharedName, DirectoryDeviceId = RemoteDeviceIdentity.Normalize(host.DeviceId),
                KnownPlatform = host.Platform, WindowsSshPort = host.WindowsSshPort };
        }

        public static RemoteDeviceListItem FromRelay(RelayDirectEndpoint endpoint, SavedRemoteDevice? saved, string? sharedName)
        {
            string platform = RemoteDevicePlatforms.Normalize(endpoint.Platform, RemoteDevicePlatforms.Unknown);
            return new RemoteDeviceListItem(endpoint.MachineName, saved?.Remark, endpoint.Address, endpoint.Port, "", platform,
                endpoint.SupportsDesktop ? RemoteDeviceCapabilities.RemoteDesktop : RemoteDeviceCapabilities.None, null,
                isHostRunning: false, canRemoteStart: false, isSaved: saved is not null, isSavedOnly: false,
                GetSavedLastConnectedAt(saved), endpoint.DeviceId)
            { DirectoryDeviceId = endpoint.DeviceId, KnownPlatform = platform, SharedName = sharedName, IsRelayReported = true };
        }

        public static RemoteDeviceListItem FromSaved(SavedRemoteDevice savedDevice, string? sharedName = null, bool replaced = false)
        {
            string address = savedDevice.Address?.Trim() ?? string.Empty;
            string machineName = string.IsNullOrWhiteSpace(savedDevice.MachineName)
                ? address
                : savedDevice.MachineName.Trim();

            return new RemoteDeviceListItem(
                machineName,
                savedDevice.Remark,
                address,
                savedDevice.Port,
                savedDevice.CaptureTarget ?? string.Empty,
                RemoteDevicePlatforms.Normalize(savedDevice.Platform, RemoteDevicePlatforms.Windows),
                savedDevice.Capabilities == RemoteDeviceCapabilities.None
                    ? RemoteDeviceCapabilityInfo.LegacyWindows(canRemoteStart: false)
                    : savedDevice.Capabilities,
                savedDevice.BuildStamp,
                isHostRunning: false,
                canRemoteStart: false,
                isSaved: true,
                isSavedOnly: true,
                GetSavedLastConnectedAt(savedDevice), savedDevice.DeviceId)
            { SharedName = sharedName, DirectoryDeviceId = RemoteDeviceIdentity.Normalize(savedDevice.DeviceId),
                KnownPlatform = savedDevice.Platform, ReplacedAtAddress = replaced };
        }

        private static DateTimeOffset? GetSavedLastConnectedAt(SavedRemoteDevice? savedDevice)
        {
            if (savedDevice is null || savedDevice.LastConnectedAt == default)
            {
                return null;
            }

            return savedDevice.LastConnectedAt;
        }

        public string GetShortStatus()
        {
            if (ReplacedAtAddress) return "此地址当前由另一个设备 ID 使用";
            if (IsRelayReported) return CanOpenViewerNow ? "中继上报 · 直连待验证" : "中继上报 · 仅 SSH";
            if (!IsSavedOnly)
            {
                if (!CanOpenViewerNow)
                {
                    return GetBlockedShortStatus();
                }

                string status = IsHostRunning ? "正在监听" : "可远程启动";
                return $"{status}，版本 {RemoteDeskBuildInfo.FormatShortBuildStamp(BuildStamp)}，{RemoteDeviceCapabilityInfo.Format(Capabilities)}";
            }

            return LastConnectedAt is null
                ? $"历史设备，版本 {RemoteDeskBuildInfo.FormatShortBuildStamp(BuildStamp)}"
                : $"历史设备，上次 {LastConnectedAt.Value.LocalDateTime:MM-dd HH:mm}，版本 {RemoteDeskBuildInfo.FormatShortBuildStamp(BuildStamp)}";
        }

        public string GetListSecondaryText(
            string status)
        {
            string detail = SharedName is not null && Remark is not null && Remark != DisplayName ? $" | 本机备注 {Remark}" : "";
            string original = MachineName != DisplayName ? $" | {MachineName}" : "";
            return $"{Platform} | {NetworkUtils.FormatEndpoint(Address, Port)}{detail}{original} | {status}";
        }

        public string GetLongStatus()
        {
            if (ReplacedAtAddress) return "已保存的旧设备记录。当前在此地址监听的设备 ID 已变化。";
            if (IsRelayReported) return CanOpenViewerNow
                ? "中继已上报此地址。本机尚未确认直连，点击「连接」会尝试通过 IP 访问。"
                : GetBlockedActionHint();
            if (!IsSavedOnly)
            {
                if (!CanOpenViewerNow)
                {
                    return GetBlockedActionHint();
                }

                string status = IsHostRunning ? "被控端正在监听" : "软件已运行，可远程启动被控端";
                return $"{status}；平台 {Platform}；版本：{RemoteDeskBuildInfo.FormatBuildStamp(BuildStamp)}；能力：{RemoteDeviceCapabilityInfo.Format(Capabilities)}";
            }

            string capabilitiesText = RemoteDeviceCapabilityInfo.Format(Capabilities);
            return LastConnectedAt is null
                ? $"历史设备，平台 {Platform}，版本 {RemoteDeskBuildInfo.FormatBuildStamp(BuildStamp)}，能力：{capabilitiesText}，当前未扫描到在线状态"
                : $"历史设备，平台 {Platform}，版本 {RemoteDeskBuildInfo.FormatBuildStamp(BuildStamp)}，能力：{capabilitiesText}，上次连接 {LastConnectedAt.Value.LocalDateTime:yyyy-MM-dd HH:mm}，当前未扫描到在线状态";
        }

        public override string ToString()
        {
            return $"{ListTitle} " +
                $"[{Platform}] ({NetworkUtils.FormatEndpoint(Address, Port)}) - " +
                GetShortStatus();
        }

        public string GetBlockedActionText()
        {
            if (IsRelayReported) return "仅 SSH";
            return string.Equals(Platform, RemoteDevicePlatforms.Android, StringComparison.OrdinalIgnoreCase)
                ? "等待手机启动"
                : "等待对方启动";
        }

        public string GetBlockedActionHint()
        {
            if (IsRelayReported) return "此设备仅上报了 SSH 服务。可用「SSH」打开终端或 VS Code。";
            if (string.Equals(Platform, RemoteDevicePlatforms.Android, StringComparison.OrdinalIgnoreCase))
            {
                return "Android App 已在线，但手机端尚未启动被控端；请在手机上设置设备密钥、点击“启动被控端”并授权屏幕录制后再连接。";
            }

            return "对方软件已在线，但被控端尚未监听，且未启用远程启动。请在对方机器启动被控端后再连接。";
        }

        private string GetBlockedShortStatus()
        {
            return string.Equals(Platform, RemoteDevicePlatforms.Android, StringComparison.OrdinalIgnoreCase)
                ? "等待手机录屏授权"
                : "仅软件运行，未开放远程启动";
        }
    }
}
