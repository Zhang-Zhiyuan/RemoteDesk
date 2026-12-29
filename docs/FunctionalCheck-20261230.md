# RemoteDesk 三端功能实测清单

2026 年 12 月 30 日 · 1.0.120

## 本轮记录

下表列出操作步骤和预期结果。仅本节明确记录的项目已实测。测试文件供复查相关逻辑，单个文件通常只覆盖一行中的部分行为。

| 环境 | 实际操作与结果 |
| --- | --- |
| Windows | 243 项定向 Release 测试通过。两条独立的本地测试连接复现了副屏仍能输入的问题。修复后，从任一窗口切换仅观看都会同步暂停，释放各自的按键和鼠标。已检查新增窗口继承暂停状态、重连淘汰旧窗口、窄窗口优先显示安卓返回和主页。 |
| 安卓终端 | Android 16 模拟器通过实际 SSH 协议连接本机测试服务，服务仅收发合成文本。在设备列表唤回时复用了原连接。远端后台发两段输出并关闭后，旧版约 90 秒后仍显示虚假在线。新版在 6 秒复查时已移除保活与入口。通过最近任务回到终端，复制预览中两段输出、跨包的汉字均完整，点返回登录再返回设备成功。 |
| 安卓启动 | 模拟器冷启动旧版时发生过一次焦点切换超时，主线程位于 WebView 构造函数。新版登录表单按需加载终端，覆盖安装后未再次观察到超时。模拟器已预热，首次真正加载系统 WebView 仍受设备性能影响。 |
| 安卓远程桌面 | 使用本机加密测试端发送 1080p H.264 测试图。触控板点击收到按下和松开，切换仅观看后点击未增加事件，恢复后直接触摸、键盘发送 6 个字符均与接收记录吻合。打开原始比例、文字剪贴板和断开菜单，取消后仍收帧，再按系统返回并确认，回到应用设备页。 |
| Codex | Chrome 中运行真实界面并模拟服务，共 56 个交互断言通过。随后补测了刷新与轮询时新审批先于状态通知到达的情况。最终 128 项 Codex 测试和 1 项终端脚本测试通过。未登录真实账号，未消耗额度或使用重置卡。 |
| Linux 隔离桌面 | 在 Ubuntu 24.04 的独立 Xvfb 和临时用户目录中，585 个不同测试用例通过。96、120、144、192 DPI 各跑了 9 项布局和鼠标检查，重复运行未重复计数。 |
| Linux 键鼠 | 用 X11 XTest 驱动真实 Tk 窗口，左、中、右键各在画面内、黑边、窗外松开，9 种组合均收到对应松开事件。双向滚轮、仅观看和恢复输入通过。远端发送接口用测试替身记录。 |
| Linux 会话 | 真实 Tk 界面配合模拟连接和屏幕信息。直连后从第一屏切到第二屏，开启仅观看，模拟断线重连。界面重新请求第二屏，输入仍暂停，文件按钮可用。恢复后保留草稿，主动断开后可重新连接。 |
| Linux 文件 | 用临时文件和本机加密套接字对验证上传取消后同一连接仍能应答。用例为 `test_linux_session_controls.py` 中的 `test_real_encrypted_upload_cancel_keeps_transport_usable`。未连接外部设备。 |

安卓从历史记录重新连接成功，测试服务收到了切换到第二屏的请求，确认断开后再次回到原设备页。两屏使用同一段 H.264 码流，这一步只验证选择指令和导航。文字剪贴板打开了菜单，未在这个测试端执行跨机读写。

### 已修复的 Linux 拖动问题

在横向窗口中显示竖屏画面，按住左键在画面内移动，再移到黑边松开。修复前，查看端仍记录着一个按下的按钮，再次移动时远端可能继续拖动。现在会用最后一次有效坐标释放该按钮。从黑边按下再移入画面松开，也不会多发松开事件。

修复位于 `scripts/linux/remotedesk_linux_app.py`。回归用例为 `test_linux_adaptive_layout.py` 中的 `test_drag_release_outside_image_balances_only_the_pressed_button`。

## 复测方法

用测试设备、临时账号和合成内容。每次记录控制端与被控端的平台、版本、连接方式、预期和实际差异。记录中省略设备名、地址、凭据、文件路径及会话内容。安装服务、修改配对、升级和清空日志均在可恢复的测试环境操作。

三端分别充当控制端和被控端。每个方向各测一次 IP 直连和公网中继，同平台用两台设备。先确认首帧、输入权限、文本、文件和断开，再按下表检查平台特有功能。按远端公布的能力检查按钮显示、禁用状态及说明。

测试文件按名称在以下目录查找。

- Windows 用例位于 `tests/RemoteDesk.Tests/`。
- Linux、跨端和网页用例位于 `tests/`。
- Android 用例位于 `src/RemoteDesk.Android/app/src/test/java/com/remotedesk/agent/`。

## 设备与网络

| 入口 | 操作与预期 | 相关测试 | 真机复核 |
| --- | --- | --- | --- |
| IP 直连 | Windows 点「查找设备」，Linux 和 Android 点「查找附近设备」。切换自动探测和手填端口，分别用 IPv4、带方括号的 IPv6 和主机名连接。Android 点「控制远端」。 | `MainFormDiscoveryTests.cs`、`AndroidLanDiscoveryTest.java`、`test_ipv6_network.py` | 跨网段、多个端口、发现超时后手填 |
| 直连设备 | 「新增设备」后重开，修改备注，换地址重连，再取消和确认删除记录。同一标识合并并保留备注，同名不同设备分开。切换目标时核对密钥不会串用。 | `DeviceDirectoryTests.cs`、`test_linux_device_panel.py`、`AndroidConnectionHistoryTest.java` | 双网卡、设备换 IP、旧端缺标识 |
| 连接前检查 | Windows 点「诊断连接」。依次尝试空密钥、错误密钥、离线设备、本机地址和自己的中继条目。失败原因可见，修正后可重新连接。 | `ConnectionDiagnosticsTests.cs`、`test_linux_self_connection.py`、`AndroidSelfConnectionGuardTest.java` | 主机名解析到本机、无 IPv6 路由 |
| 公网中继 | Windows 展开「中继设置」检查「部署 / 更新服务器」。三端登录、取消、重新登录，切换本机上线，重启核对状态，再退出服务器。保留设备记录。 | `RelaySetupDialogTests.cs`、`test_relay_ui_workflow.py`、`AndroidRelayEnrollmentTest.java` | 首次信任、服务器身份变化、断网取消 |
| 在线列表 | 「刷新在线设备」后改共享名称，在第二端刷新。点「立即上报本机 IP」，Windows 从「查看直连地址」填入直连，Linux 和 Android 点「查看 / 使用 IP」。换地址后再按设备标识中继连接。 | `test_relay_names.py`、`test_relay_address_report.py`、`AndroidRelayDeviceListTest.java` | 地址变化、仅 SSH 设备、旧服务器 |
| 中继连接 | Windows 点「连接所选设备」，Linux 点「连接选中设备」，Android 点设备行，再从行内菜单选「更换设备密钥并连接」。分别试错误和正确的设备密钥，核对仅认证成功后更新对应记录。 | `RelayDeviceKeySelectionTests.cs`、`test_relay_ui_workflow.py`、`AndroidRelayStorageTest.java` | 刷新时切换设备、同名设备、换服务器 |
| 网络切换 | 连接时切换网络，观察中继恢复、在线状态和重复条目。Windows 另测「自动优化双网卡中继线路」启停。 | `WindowsRelayNetworkOptimizerTests.cs`、`test_relay_path_stability.py`、`AndroidNetworkGenerationTest.java` | 有线与无线并存、蜂窝切换、弱网 |

## 被控设置与系统权限

| 入口 | 操作与预期 | 相关测试 | 真机复核 |
| --- | --- | --- | --- |
| Windows「被控端」 | 设监听端口、设备密钥、捕获屏幕、传输缩放和帧率。切换自适应，启动、刷新 IP/屏幕、停止。分别允许和禁止相同设备密钥远程启动，核对实际状态。 | `RemoteHostServerTests.cs`、`AdaptiveRelayVideoTests.cs` | 屏幕热插拔、端口占用、带宽下降 |
| Windows「被控权限设置」 | 检查管理员权限、登录后自动可控、安装或更新及停用锁屏控制。测试取消授权与重开。核对开机自启、被控自启、收入托盘、托盘打开和退出。 | `WindowsPersistentStartupTests.cs`、`WindowsSecureDesktopTests.cs` | UAC、重启、锁屏。首次登录前和安全注意序列不在支持范围 |
| Linux「本机被控」 | 设采集方式、目标帧率和画面尺寸。启停被控，检查实时日志。切换「加密保存设备密钥与被控状态」「登录桌面后自动启动」。手动停止后重开应保持停止。 | `test_linux_startup.py`、`test_linux_low_latency.py` | 已登录 Xorg、Wayland 能力限制、注销重登 |
| 桌面电源与被控提示 | 切换「接电时保持在线」，拔电、接电、停止被控后核对状态。认证后检查被控提示，从提示条断开。Windows 多屏任选一条结束会话。 | `WindowsHostPowerTests.cs`、`test_linux_host_power.py`、`RemoteControlNoticeTests.cs`、`test_linux_control_notice.py` | 熄屏、手动睡眠、合盖、WSL 由 Windows 管理电源 |
| Android「本机被控」 | 「后台保持设备发现」后核对仅可发现。启动被控，先取消录屏，再选整个屏幕，点「返回桌面，保持被控」。从常驻通知或「停止被控与后台发现」结束。 | `AndroidHostLaunchPolicyTest.java`、`AndroidProjectionStateTest.java`、`RemoteDeskForegroundServiceTest.java` | 系统撤销录屏、旋转、应用退后台 |
| Android「设置」 | 分别打开无障碍、通知、电池优化设置，返回后刷新状态。关闭无障碍时核对普通录屏仍可观看，恢复后测试输入。仅控制其他设备时无需本机录屏。 | `AndroidBatteryOptimizationTest.java`、`AndroidViewerInputCapabilityPolicyTest.java` | 厂商限制、后台回收、系统更新后重新授权 |
| Android 被控选项 | 在支持的系统上切换「免重复录屏授权（无障碍兼容模式）」和「远控连接期间保持屏幕亮起」。用测试机设置、清除自动解锁 PIN，确认失败后不会自动重试。 | `AndroidScreenshotGateTest.java`、`AndroidScreenAwakeControllerTest.java`、`AndroidPinUnlockPolicyTest.java` | Android 11 及以上兼容模式、受保护页面、重启后手动首次解锁 |

## 会话、画面与输入

| 入口 | 操作与预期 | 相关测试 | 真机复核 |
| --- | --- | --- | --- |
| 工具栏 | Windows 点「展开会话工具」，缩窄远控窗口检查「更多」。Linux 打开「更多操作」。Android 左右滑动底部操作栏。放大字体后逐项点按，确认菜单与原按钮权限一致。 | `ViewerActionOverflowTests.cs`、`test_linux_dpi_layout.py`、`AndroidAdaptiveLayoutTest.java` | 跨 DPI 拖窗、窄屏和长设备名称 |
| 连接状态 | Windows 右击状态栏「复制当前状态」，Linux 双击状态或选「完整连接状态」。Android 点顶部或「更多 → 连接诊断」。核对当前会话、帧率和断线原因。 | `test_viewer_window_title.py`、`AndroidViewerHealthFormatterTest.java` | 连接中改选其他设备、重连后状态刷新 |
| 切屏与分窗 | Windows「切换屏幕」、Linux「远程屏幕」、Android「屏幕」依次选两块屏，快速切回并断线重连。Windows 对 Windows 再用「多屏分窗」打开独立屏幕，关闭一窗后操作另一窗。 | `IndependentScreenSessionTests.cs`、`test_linux_capture_targets.py` | 最多 4 屏、同名屏、屏幕拔除、坐标映射 |
| Windows「画面」 | 切换适应窗口和限制放大。依次选文字优先、照片优先、平滑、保留像素边缘、显卡驱动锐化、系统缩放。开关「静止时补清文字」，拖动后停下观察。用「全屏」和 F11 切换，再最小化主窗核对远控窗仍可用。 | `ExperimentalUpscalingTests.cs`、`NativeDetailSessionTests.cs`、`MainFormViewerWindowTests.cs` | 硬解与回退、4K、小字和多显示器 |
| Linux「画面」 | 在适应窗口与限制放大间切换，点击中心和四角。切换 GPU 放大增强，检查不支持的显示后端禁用该项。 | `test_linux_adaptive_layout.py`、`test_linux_upscaling.py` | mpv 原生显示、软件回退、竖屏 |
| Android「画面」「更多」 | 用加减键、适应窗口、原始像素切换比例。开关 GPU 放大增强，在传输画质中切换 H.264 与 JPEG 偏好。切换全屏和工具栏，分别选跟随系统、横屏、竖屏。 | `AndroidViewerScalePolicyTest.java`、`AndroidVideoStreamSettingsTest.java` | 解码器切换、折叠屏。Windows 被控端不提供 JPEG |
| 桌面键鼠 | 测左右修饰键、组合键、滚轮、拖动出界和失焦释放。Windows 点「远端输入法」，Linux 输入中文后按回车和「发送文本」。检查无重复字符或卡键。 | `RemoteViewerImeTests.cs`、`RemoteInputOwnershipTrackerTests.cs`、`test_linux_keyboard_shortcuts.py` | 中英文输入法、非美式键盘、窗口失焦 |
| Android「更多 → 手势帮助」 | 切换「触控板」「直接触摸」，试单击、双击、长按拖动、双指轻触、滚动、缩放和平移。打开「鼠标」，测左键、右键、拖动锁定、结束拖动。 | `AndroidViewerGesturesTest.java`、`AndroidDragGesturePumpTest.java` | 多指中断、锁定时切换模式或失焦 |
| Android「键盘」 | 编辑中文，点发送和收起。窄屏切换「按键」「文字」。逐个试 Esc、Tab、Ctrl+A/C/V、Alt+Tab、方向键、退格和 Enter。 | `AndroidViewerKeyboardTest.java`、`AndroidFocusedTextEditTest.java` | 第三方输入法、横屏软键盘、发送失败保留草稿 |
| Android 作为被控端 | 桌面点「返回」「主页」「最近任务」，手机点「远端返回」「远端主页」「远端任务」。换成非手机目标后检查导航栏收起。 | `AndroidNavigationTests.cs`、`test_android_navigation.py`、`AndroidViewerNavigationTest.java` | 手势导航与三键导航、无障碍撤销 |
| 「仅观看」 | 按住键或拖动时开启。检查按键释放、禁止远端输入和剪贴板写入，画面与已确认传输继续。断线重连仍暂停，恢复时不自动发草稿。 | `SharedRemoteInputOwnershipTests.cs`、`test_linux_session_controls.py`、`AndroidViewerPauseInputTest.java` | Windows 多窗联动、远端未授权输入 |
| 「隐私屏」 | 在支持的 Windows 被控端授权。三端分别开关，桌面右击或手机长按刷新、恢复。用本机 Ctrl+Alt+Shift+P 和断开会话分别恢复。 | `PrivacyScreenTests.cs`、`test_privacy_screen.py`、`AndroidPrivacyScreenTest.java` | 本地各屏遮挡、远端仍可见。锁屏和 UAC 不遮挡 |

## 剪贴板与文件

| 入口 | 操作与预期 | 相关测试 | 真机复核 |
| --- | --- | --- | --- |
| 文字剪贴板 | Windows 点「发送剪贴板」「读取剪贴板」。Linux 点「发送本机剪贴板」「取回远端剪贴板」「粘贴到远端」。Android 从「更多 → 文字剪贴板」依次发送、取回和粘贴。核对中文、换行和焦点。 | `ClipboardTextServiceTests.cs`、`test_linux_clipboard_snapshot.py`、`AndroidViewerClipboardTest.java` | Android 前后台限制、Linux 缺少剪贴板工具 |
| 复制与粘贴 | 试 Ctrl+C/X/V、右键复制粘贴和等待回执时失焦。检查新复制的文字不被旧回复覆盖，复制文件不会自动上传。 | `ClipboardAutoSyncCoordinatorTests.cs`、`test_linux_clipboard_auto_sync.py` | 跨应用、连续复制、网络延迟 |
| 发文件 | Windows「发送文件」「粘贴文件」和拖入，Linux「发送文件」「发送文件夹」，Android「更多 → 发送多个文件」。先取消再确认，核对清单、目录、大小、重名处理和实际落盘路径。 | `FileTransferConfirmationTests.cs`、`test_linux_file_transfer.py`、`AndroidFileUploadQueueTest.java` | 空文件、中文目录、手机选 32 和 33 个文件、旧端位置未确认 |
| 取回与查看 | 在远端复制测试文件。Windows 试「取回文件」、Ctrl+Shift+R 和「接收目录」，Linux 点「取回远端文件」。先拒绝再确认，核对文件内容。Android「设置 → 查看接收文件」中打开、分享测试文件。 | `RemoteFilePullUiTests.cs`、`test_file_receipts.py`、`RemoteDeskFileProviderTest.java` | 手机其他应用复制的文件不能直接取回，粘贴请求与实际保存分开核对 |
| Windows 拖出文件 | 从远端资源管理器拖出文件到本机测试目录，分别完成和中途松手。核对鼠标释放、落盘结果和剪贴板提示。 | `RemoteDragOutKeyboardSafetyTests.cs`、`ViewerFileOperationLifetimeTests.cs` | 本机拒绝拖放、拖出途中失焦或断线 |
| 传输任务 | 桌面关闭、重开「传输任务」。手机看「文件发送队列」。中途取消，确认已完成文件保留、未完成文件清理，随后重试。 | `RemoteViewerClientTransferTaskTests.cs`、`test_linux_session_controls.py`、`AndroidFileTransferLivenessTest.java` | 磁盘满、校验失败、断线、旧端不支持安全取消 |

## SSH 与开发工具

| 入口 | 操作与预期 | 相关测试 | 真机复核 |
| --- | --- | --- | --- |
| SSH 直连 | Windows 从「IP 直连 → SSH · 选择系统」，Linux 和 Android 点「SSH / Codex 直连」。分别选 Windows、Linux、WSL，核对端口、账号和主机指纹，取消后再连。桌面试「打开终端」「用 VS Code 打开」。 | `DirectSshLoginTests.cs`、`test_linux_ssh_ui.py`、`AndroidSshLoginTest.java` | 系统 SSH、编辑器、指纹变化和 WSL 停止 |
| 中继 SSH | 允许本机 SSH 中继，检查服务。从在线设备选目标系统，打开终端，再换账号或新建终端。开关桌面仅观看，确认终端独立。关闭 SSH 中继后复查桌面。 | `SshRelayIntegrationTests.cs`、`test_relay_ssh.py`、`test_linux_ssh_ui.py` | 仅回环监听、多个发行版、多终端并行 |
| 配对与别名 | Windows 用设备密钥配对，先拒绝，再核对配对码允许。Linux 或 WSL 配置免密登录。桌面从「终端选项」建立、修改、移除测试别名。手机试「配对这台手机」。 | `WindowsSshPairingTests.cs`、`test_linux_ssh_alias.py`、`AndroidSshPairingTest.java` | 过期、撤销、公钥变化、已有别名冲突 |
| Android SSH 终端 | 冷启动后记录登录表单出现时间和「连接终端」可用时间。试密码、私钥选择、更多设置和主机身份管理。连接后试键盘、Ctrl、Tab、Esc、方向键、复制、粘贴、返回设备和断开。 | `AndroidSshOutputTimeoutTest.java`、`ssh_terminal_output.test.cjs` | WebView 首次初始化或不可用，后台通知返回、任务移除 |
| 账号登录 | 桌面主页和远控工具分别打开「Codex / Claude 登录」。手机 SSH 工具栏点「账号登录」。核对执行命令的目标，取消授权。用合成加密账号包检查预览和取消。 | `AccountLoginPackageTests.cs`、`test_linux_account_login_package.py`、`AccountLoginPackageTest.java` | 客户端未安装、未登录、目标在确认期间变更 |

## 远端 Codex 会话

| 入口 | 操作与预期 | 相关测试 | 真机复核 |
| --- | --- | --- | --- |
| 进入与历史 | 桌面点「远端 Codex 会话」，手机从 SSH 点「Codex 会话」。选直连和中继。刷新、筛选、查看归档、加载更多对话与更早消息、回到最新。换对话再返回核对草稿。 | `test_codex_panel.py`、`codex_wire.test.cjs` | Windows 与 WSL 历史隔离、长列表 |
| 新对话与任务 | 选模型、推理力度和速度。发送测试文字，开始回复后新建对话，查看后台任务、待确认操作和待回答问题。试稍后回答、提交、分支与停止生成，核对仅影响目标任务。 | `codex_wire.test.cjs`、`CodexTurnLifetimeTests.cs` | 多窗口占用、旧版本、审批等待 |
| 图片与排版 | 「＋ 图片」选择、预览、移除，再试桌面粘贴与拖入。核对 4 张上限、原始尺寸、表格、代码、复制原文和复制代码。 | `codex_images.test.cjs`、`codex_markdown.test.cjs`、`AndroidCodexUploadTest.java` | 大图压缩、外部图片、仅有远端路径 |
| 额度与恢复 | 打开额度、刷新、查看重置时间，选卡后取消。发送超时点「核对发送结果」。断线后检查历史、阅读位置和任务状态，不自动重发。最后点「断开」。 | `codex_quota.test.cjs`、`test_codex_reconnect.py`、`AndroidCodexRecoveryTest.java` | 不消费真实重置卡。分别核对可后台运行、需保留 SSH 和需保持连接 |

## 升级、诊断与异常恢复

| 入口 | 操作与预期 | 相关测试 | 真机复核 |
| --- | --- | --- | --- |
| 更新中心 | 先刷新状态，再显式通知设备检查更新。检查版本、下载、忙碌暂缓和离线补查。切换空闲自动安装，Android 另试「检查并更新」及取消安装。 | `FleetUpdateTests.cs`、`test_fleet_update.py`、`AndroidFleetUpdateTest.java` | 测试中继、系统安装授权、断网和空间不足 |
| 版本与依赖 | Windows「同步程序版本」核对目标、版本和确认步骤。测试缺少 FFmpeg 时的进度和重试。Linux 依赖对话框先取消，检查安装方案和错误详情。 | `RemoteUpdaterTests.cs`、`WindowsFfmpegDependencyTests.cs`、`test_linux_dependency_dialog.py` | 签名或校验失败、包冲突、更新后启动失败 |
| 会话中断 | 依次取消连接、模拟断网、取消重连、用第二端认证接管。确认原端停止重连，过期对话框不能向新会话发送。Linux 点「断开」，Android 从「更多 → 断开连接」取消再确认。 | `ViewerReconnectPolicyTests.cs`、`test_linux_ui_lifecycle.py`、`AndroidViewerReconnectPolicyTest.java` | 长时间丢包、认证失败、接管时正在拖动或传输 |
| 诊断与收尾 | Windows「导出日志」，Linux 浏览实时日志。Android「设置」中刷新状态、复制连接信息、导出及清空测试日志。核对错误原因可读，恢复测试前的权限、网络和电源设置。 | `WindowsDiagnosticLogTests.cs`、`AndroidSessionLogTest.java`、`AndroidConnectionInfoFormatterTest.java` | 日志导出失败、长错误文本。报告仅保留脱敏摘要 |
