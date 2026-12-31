package com.remotedesk.agent;

import android.content.Context;
import com.jcraft.jsch.Channel;
import com.jcraft.jsch.ChannelExec;
import com.jcraft.jsch.ChannelSftp;
import com.jcraft.jsch.ChannelShell;
import com.jcraft.jsch.HostKey;
import com.jcraft.jsch.HostKeyRepository;
import com.jcraft.jsch.JSch;
import com.jcraft.jsch.Session;
import com.jcraft.jsch.SocketFactory;
import com.jcraft.jsch.UserInfo;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import javax.net.ssl.SSLSocket;

/** One authenticated terminal or Codex app-server session. */
final class AndroidSshConnection implements AutoCloseable {
    interface Listener {
        boolean confirmHostKey(String fingerprint) throws Exception;
        void verifyRegistration(String fingerprint, String phoneFingerprint);
        void verified(AndroidSshPairing.Profile profile);
        void deviceKeyRejected(String text);
        void pairingRejected(String text);
        void status(String text);
        void connected();
        void output(byte[] bytes) throws Exception; // Backpressure: caller acknowledges parsing before returning.
        void ended(String text, boolean transientFailure);
    }
    private static final ScheduledExecutorService DEADLINES = Executors.newSingleThreadScheduledExecutor(
        r -> AndroidRelay.thread("SshDeadline", r));
    private final Context context;
    private final Listener listener;
    private final AndroidSshHostKeys hostKeys;
    private final boolean codex;
    private final String pairedScope, phoneFingerprint;
    private String registerUnix, verifyUnix;
    boolean isCodexSession() { return codex; }
    private final AndroidRelayNetworkSelector.Dial dial = new AndroidRelayNetworkSelector.Dial();
    private final AtomicBoolean closed = new AtomicBoolean();
    private final AtomicBoolean readingImage = new AtomicBoolean();
    private final ArrayBlockingQueue<byte[]> input = new ArrayBlockingQueue<>(16);
    private volatile Session session;
    private volatile Channel channel;
    // The reader may be blocked waiting for a hidden WebView to acknowledge
    // a chunk. JSch's transport thread still observes EOF independently.
    boolean outputEnded() {
        Channel stream = channel;
        Session transport = session;
        return stream != null && (stream.isEOF() || stream.isClosed() ||
            (transport != null && !transport.isConnected()));
    }
    private volatile Thread writer;
    private volatile int columns = 80, rows = 24;
    private volatile boolean resizePending = true;
    private volatile String trustFailure;
    private volatile String hostFingerprint;
    String hostFingerprint() { return hostFingerprint; }

    AndroidSshConnection(Context context, Listener listener) {
        this(context, listener, false);
    }

    AndroidSshConnection(Context context, Listener listener, boolean codex) {
        this(context, listener, codex, null);
    }

    AndroidSshConnection(Context context, Listener listener, boolean codex, String expectedFingerprint) {
        this(context, listener, codex, expectedFingerprint, null, null);
    }

    AndroidSshConnection(Context context, Listener listener, boolean codex, String expectedFingerprint,
                         String pairedScope, String phoneFingerprint) {
        this.context = context.getApplicationContext(); this.listener = listener;
        this.codex = codex;
        this.pairedScope = pairedScope;
        this.phoneFingerprint = phoneFingerprint;
        hostFingerprint = expectedFingerprint;
        hostKeys = new AndroidSshHostKeys(this.context);
    }

    void start(AndroidRelay.Options target, String key, String username, byte[] password) {
        start(target, key, username, password, null);
    }

    // One explicit enrollment, then a separate, pinned public-key login.
    // Neither operation is enabled on normal connections or after reconnect.
    void unixRegistration(String profile, boolean verify) {
        if (profile == null || !(profile.startsWith("linux/") || profile.startsWith("wsl/")) ||
                verify != (pairedScope != null)) throw new IllegalArgumentException();
        if (verify) verifyUnix = profile;
        else registerUnix = profile;
    }

    private String registerPhone(String scope, String user) throws Exception {
        listener.status("正在为已登录的 Linux 账号登记手机公钥…");
        var identity = AndroidSshIdentity.load(AndroidSshPairing.signer(scope, user), true);
        byte[] line = (identity.publicLine() + "\n").getBytes(StandardCharsets.US_ASCII);
        identity.clear();
        // Same installer as the desktop client. The script is fixed, and
        // stdin contains just our public key, never a username or password.
        java.io.ByteArrayOutputStream content = new java.io.ByteArrayOutputStream();
        try (InputStream src = context.getAssets().open("remotedesk_authorize_key.py")) {
            byte[] buffer = new byte[4096];
            int n;
            while ((n = src.read(buffer)) >= 0) content.write(buffer, 0, n);
        }
        String script = content.toString("UTF-8").replace("\r\n", "\n");
        checkOpen();
        ChannelExec setup = (ChannelExec)session.openChannel("exec");
        setup.setPty(false);
        setup.setCommand("python3 -c '" + script.replace("'", "'\\''") + "'");
        setup.setInputStream(new java.io.ByteArrayInputStream(line));
        ScheduledFuture<?> deadline = DEADLINES.schedule(dial::close, 20, TimeUnit.SECONDS);
        try {
            setup.connect(12000);
            while (!setup.isClosed()) { checkOpen(); Thread.sleep(75); }
            checkOpen();
            if (setup.getExitStatus() != 0)
                throw new IOException("手机公钥登记失败，请确认目标为 Linux / WSL，已安装 Python 3，且此账号可更新 SSH 授权文件。");
            return AndroidSshProtocol.fingerprint(identity.getPublicKeyBlob());
        } finally {
            deadline.cancel(false);
            setup.disconnect();
        }
    }
    void start(AndroidRelay.Options target, String key, String username, byte[] password, byte[] privateKey) {
        AndroidRelay.thread("SshConnect", () -> run(target, null, key, username, password, privateKey)).start();
    }

    void startDirect(AndroidDirectSshTarget address, String username, byte[] password, byte[] privateKey) {
        AndroidRelay.thread("SshConnect", () -> run(null, address, "", username, password, privateKey)).start();
    }

    private Socket openRelay(AndroidRelay.Options target, String key) throws Exception {
        boolean available = false;
        for (AndroidRelay.Device device : AndroidRelay.listDevices(context, target, operation -> {
            if (operation != null) try { dial.add(operation); } catch (IOException ex) { AndroidRelay.close(operation); }
        })) if (AndroidSshProtocol.advertisesSsh(device, target.deviceId)) available = true;
        if (!available) throw new java.net.ConnectException("目标未上线或未启用 SSH；请返回刷新在线列表。");
        checkOpen();
        SSLSocket socket = AndroidRelay.connectDirectoryPage(dial, page -> AndroidRelayNetworkSelector.connect(context, target, page));
        socket.setSoTimeout(20000);
        AndroidSshProtocol.paired(AndroidRelay.exchange(socket,
            AndroidRelay.request(target, "ssh-viewer").put("deviceId", target.deviceId)));
        AndroidSshProtocol.authenticate(socket.getInputStream(), socket.getOutputStream(), target.deviceId, key);
        dial.checkOpen();
        return socket;
    }

    static Socket openDirect(AndroidDirectSshTarget endpoint, AndroidRelayNetworkSelector.Dial dial) throws Exception {
        var addresses = AndroidRelay.relayAddresses(java.net.InetAddress.getAllByName(endpoint.host), false);
        return AndroidRelay.connectAddresses(addresses, dial, (address, timeout) -> {
            // JSch reads on a worker while the shell thread writes. The stream adaptors of
            // a blocking SocketChannel can serialize these operations on the same lock.
            Socket socket = new Socket();
            dial.add(socket);
            try {
                socket.setTcpNoDelay(true);
                socket.connect(new java.net.InetSocketAddress(address, endpoint.port), timeout);
                dial.checkOpen();
                return socket;
            } catch (Exception ex) { dial.release(socket); throw ex; }
        });
    }

    private void run(AndroidRelay.Options target, AndroidDirectSshTarget direct, String key, String username, byte[] password, byte[] privateKey) {
        JSch jsch = new JSch();
        boolean readingOutput = false;
        boolean authenticating = false;
        try {
            // Check the registered identity before opening a network channel, including on retries.
            if (pairedScope != null) {
                var identity = AndroidSshIdentity.load(pairedScope, false);
                try {
                    AndroidSshPairing.checkPhoneKey(phoneFingerprint, identity.getPublicKeyBlob());
                    jsch.addIdentity(identity, null);
                } catch (Exception failure) { identity.clear(); throw failure; }
            }
            checkOpen();
            listener.status(direct == null ? "正在核对 SSH 能力与设备身份……" : "正在直连 " + direct.address() + "……");
            ScheduledFuture<?> timeout = DEADLINES.schedule(dial::close, 20, TimeUnit.SECONDS);
            Socket socket;
            try {
                socket = direct == null ? openRelay(target, key) : openDirect(direct, dial);
            } finally { timeout.cancel(false); }
            checkOpen();
            socket.setSoTimeout(0);
            String alias = direct == null ? AndroidSshProtocol.alias(target) : direct.alias();
            jsch.setHostKeyRepository(new HostKeyRepository() {
                @Override public int check(String host, byte[] keyBytes) {
                    try {
                        checkOpen();
                        if (!alias.equals(host)) return CHANGED;
                        String fingerprint = AndroidSshProtocol.fingerprint(keyBytes);
                        String saved = hostKeys.get(alias);
                        if (hostFingerprint != null && (!hostFingerprint.equals(fingerprint) || !hostFingerprint.equals(saved))) {
                            trustFailure = "SSH 主机身份已变化，已停止重连。请重新核对目标主机。";
                            return CHANGED;
                        }
                        if (!saved.isEmpty()) {
                            if (saved.equals(fingerprint)) { hostFingerprint = fingerprint; return OK; }
                            trustFailure = "SSH 主机密钥已变化，已拒绝连接。请先在目标主机核实；不会自动覆盖已保存身份。";
                            return CHANGED;
                        }
                        if (!listener.confirmHostKey(fingerprint)) {
                            trustFailure = "未确认 SSH 主机身份，连接已取消。"; return NOT_INCLUDED;
                        }
                        checkOpen();
                        hostKeys.trustFirst(alias, fingerprint);
                        hostFingerprint = fingerprint;
                        return OK;
                    } catch (Exception ex) {
                        trustFailure = "SSH 主机身份确认或保存未完成，连接已取消。"; return NOT_INCLUDED;
                    }
                }
                @Override public void add(HostKey key, UserInfo ui) { }
                @Override public void remove(String h, String t) { }
                @Override public void remove(String h, String t, byte[] k) { }
                @Override public String getKnownHostsRepositoryID() { return "RemoteDesk target SSH identities"; }
                @Override public HostKey[] getHostKey() { return new HostKey[0]; }
                @Override public HostKey[] getHostKey(String h, String t) { return new HostKey[0]; }
            });
            session = jsch.getSession(username, alias, 22);
            session.setHostKeyAlias(alias);
            session.setConfig("StrictHostKeyChecking", "yes");
            session.setConfig("PreferredAuthentications", privateKey == null && pairedScope == null ? "password" : "publickey");
            session.setConfig("NumberOfPasswordPrompts", "1");
            session.setSocketFactory(new SocketFactory() {
                @Override public Socket createSocket(String host, int port) throws IOException { checkOpen(); return socket; }
                @Override public InputStream getInputStream(Socket value) throws IOException { return value.getInputStream(); }
                @Override public OutputStream getOutputStream(Socket value) throws IOException { return value.getOutputStream(); }
            });
            if (pairedScope == null && privateKey == null) session.setPassword(password);
            else if (privateKey != null) try { jsch.addIdentity("selected-target-key", privateKey, null, password.length == 0 ? null : password); }
            catch (com.jcraft.jsch.JSchException ex) {
                throw new IOException("所选 SSH 私钥无法解析或算法不受当前 Android 加密组件支持；请检查私钥格式与口令。", ex);
            }
            listener.status("正在验证 SSH 主机身份并登录目标账号……");
            authenticating = true;
            try { session.connect(20000); authenticating = false; }
            finally {
                Arrays.fill(password, (byte) 0); session.setPassword((byte[]) null);
                if (privateKey != null) Arrays.fill(privateKey, (byte) 0);
                jsch.removeAllIdentity();
            }
            checkOpen();
            session.setServerAliveInterval(15000);
            session.setServerAliveCountMax(2);
            if (registerUnix != null) {
                String registered = registerPhone(registerUnix, username);
                session.disconnect();
                if (!closed.get()) listener.verifyRegistration(hostFingerprint, registered);
                return;
            }
            if (verifyUnix != null)
                listener.verified(AndroidSshPairing.save(context, verifyUnix,
                    new AndroidSshPairing.Profile(username, 0), phoneFingerprint));
            if (codex) {
                ChannelExec exec = (ChannelExec) session.openChannel("exec");
                exec.setPty(false);
                exec.setCommand(AndroidCodexView.command(context, session.getServerVersion()));
                channel = exec;
            } else {
                ChannelShell shell = (ChannelShell) session.openChannel("shell");
                shell.setPty(true);
                shell.setPtyType("xterm-256color", columns, rows, 0, 0);
                channel = shell;
            }
            InputStream output = channel.getInputStream();
            OutputStream terminalInput = channel.getOutputStream();
            channel.connect(15000);
            checkOpen();
            listener.connected();
            writer = AndroidRelay.thread("SshInput", () -> writeInput(terminalInput));
            writer.start();
            byte[] buffer = new byte[8192];
            int count;
            readingOutput = true;
            while (!closed.get() && (count = output.read(buffer)) != -1)
                if (count > 0) listener.output(Arrays.copyOf(buffer, count));
            if (!closed.get()) {
                String message = "SSH 会话已结束；不会自动重连或重放输入。";
                if (codex) message = channel.getExitStatus() == 127
                    ? "SSH 已连接，但此系统账号找不到 Codex。请安装 Codex CLI 或 VS Code 的 Codex 扩展。"
                    : channel.getExitStatus() == 78 ? "远端 Codex 后台服务未就绪。请在目标账号的普通终端运行 codex app-server daemon start，并确认该版本支持 app-server proxy。"
                    : "远端 Codex 已退出。请确认所选系统账号已安装 Codex 并已登录。";
                listener.ended(message, codex && channel.getExitStatus() != 78 && channel.getExitStatus() != 127);
            }
        } catch (Exception ex) {
            if (!closed.get() && ex instanceof AndroidSshProtocol.DeviceKeyRejected) {
                listener.deviceKeyRejected(ex.getMessage());
                return;
            }
            if (!closed.get() && pairedScope != null && trustFailure == null &&
                    (ex instanceof AndroidSshPairing.MissingIdentity ||
                     (authenticating && verifyUnix == null && ex instanceof com.jcraft.jsch.JSchException &&
                      String.valueOf(ex.getMessage()).startsWith("Auth fail")))) {
                listener.pairingRejected(ex instanceof AndroidSshPairing.MissingIdentity ? ex.getMessage() :
                    "目标未接受手机公钥。请核对账号或重新配对。");
                return;
            }
            if (!closed.get()) listener.ended(trustFailure != null ? trustFailure :
                ex instanceof AndroidRelay.IdentityFailure ? ex.getMessage() :
                ex instanceof IOException && ex.getMessage() != null && ex.getMessage().matches(".*[\\p{IsHan}].*") ? ex.getMessage() :
                ex instanceof com.jcraft.jsch.JSchException && String.valueOf(ex.getMessage()).contains("Algorithm negotiation fail") ?
                    "此 Android 与目标 SSH 服务没有共同可用的密钥或加密算法。请核对目标算法支持；不会关闭主机身份校验或自动启用旧弱算法。" :
                ex instanceof com.jcraft.jsch.JSchException && String.valueOf(ex.getMessage()).contains("Auth") ?
                    verifyUnix != null ? "已登记手机公钥，但验证失败，请检查目标 SSH 公钥登录设置。" :
                    pairedScope != null ? "目标拒绝了手机的登录授权。请检查账号或重新配对。" :
                    privateKey != null ? "SSH 私钥认证失败。请核对目标用户名、私钥口令和目标账号已授权的公钥。" :
                        "SSH 验证失败。请核对目标系统用户名和密码。未设置密码时，请选择与已授权公钥配对的私钥。" :
                    "SSH 连接未完成或已断开，请检查网络与目标 SSH 服务后重试。",
                    codex && trustFailure == null && (readingOutput && ex instanceof IOException || networkFailure(ex)));
        } finally {
            Arrays.fill(password, (byte) 0);
            if (privateKey != null) Arrays.fill(privateKey, (byte) 0);
            try { jsch.removeAllIdentity(); } catch (com.jcraft.jsch.JSchException ignored) { }
            close();
        }
    }

    static boolean networkFailure(Exception failure) {
        if (failure instanceof AndroidRelay.IdentityFailure || failure instanceof javax.net.ssl.SSLHandshakeException ||
                failure instanceof javax.net.ssl.SSLPeerUnverifiedException) return false;
        if (failure instanceof com.jcraft.jsch.JSchException) {
            String reason = String.valueOf(failure.getMessage());
            if (reason.contains("Auth") || reason.contains("HostKey")) return false;
            return reason.contains("Connection is closed") || reason.contains("session is down") ||
                reason.contains("channel is not opened") || reason.contains("SocketTimeoutException") ||
                failure.getCause() instanceof java.net.SocketException;
        }
        return failure instanceof java.net.SocketException || failure instanceof java.net.SocketTimeoutException ||
            failure instanceof java.net.UnknownHostException || failure instanceof java.io.EOFException ||
            failure instanceof javax.net.ssl.SSLException;
    }

    void handshakeLost() {
        if (codex && !closed.get()) {
            listener.ended("Codex 连接已断开。", true);
            close();
        }
    }

    private void requireActiveCodex(Session transport) throws IOException {
        Channel active = channel;
        if (!codex || closed.get() || hostFingerprint == null || trustFailure != null ||
                transport == null || transport != session || !transport.isConnected() ||
                !(active instanceof ChannelExec) || !active.isConnected() || active.isEOF() || active.isClosed())
            throw new IOException("Codex 连接已断开。");
    }

    // The caller has confirmed this exact path against this connection.
    byte[] readCodexImage(String normalizedPath) throws IOException {
        if (!readingImage.compareAndSet(false, true)) throw new IOException("正在读取另一张图片。");
        try {
            Session transport = session;
            byte[] data = AndroidCodexImageFile.read(normalizedPath, () -> {
                requireActiveCodex(transport);
                return (ChannelSftp)transport.openChannel("sftp");
            }, 20000);
            requireActiveCodex(transport);
            return data;
        } finally { readingImage.set(false); }
    }

    void resize(int columns, int rows) {
        if (columns < 2 || columns > 500 || rows < 1 || rows > 300) return;
        this.columns = columns; this.rows = rows; resizePending = true;
    }

    boolean send(byte[] bytes) {
        synchronized (input) {
            if (closed.get() || channel == null || !channel.isConnected() || bytes.length == 0 ||
                    bytes.length > (codex ? AndroidCodexUpload.MAX_TURN + 14 : 8192)) return false;
            if (codex) {
                // Keep large image turns from multiplying the 16-slot input queue's memory budget.
                int total = bytes.length;
                for (byte[] queued : input) total += queued.length;
                if (total > 4 * 1024 * 1024 + 16 * 14) return false;
            }
            byte[] copy = bytes.clone();
            if (input.offer(copy)) return true; // Never let congested SSH block the UI/IME thread.
            Arrays.fill(copy, (byte) 0); return false;
        }
    }

    private void writeInput(OutputStream stream) {
        try {
            while (!closed.get()) {
                if (resizePending) {
                    resizePending = false;
                    if (channel instanceof ChannelShell shell) shell.setPtySize(columns, rows, 0, 0);
                }
                byte[] bytes = input.poll(100, TimeUnit.MILLISECONDS);
                if (bytes == null) continue;
                try { checkOpen(); stream.write(bytes); stream.flush(); }
                finally { Arrays.fill(bytes, (byte) 0); }
            }
        } catch (Exception ex) {
            if (!closed.get()) listener.ended("SSH 输入通道已断开；未发送的输入已丢弃。", codex);
            close();
        }
    }

    private void checkOpen() throws IOException { if (closed.get()) throw new IOException("SSH 会话已关闭。"); dial.checkOpen(); }
    @Override public void close() {
        if (!closed.compareAndSet(false, true)) return;
        Thread currentWriter = writer;
        if (currentWriter != null) currentWriter.interrupt();
        synchronized (input) {
            byte[] bytes;
            while ((bytes = input.poll()) != null) Arrays.fill(bytes, (byte) 0);
        }
        // Conscrypt close() can send TLS close_notify. Even closing a socket must
        // not execute on the Activity/IME thread (NetworkOnMainThreadException).
        AndroidRelay.thread("SshClose", () -> {
            try { dial.close(); } catch (RuntimeException ignored) { }
            Session current = session;
            if (current != null) try { current.disconnect(); } catch (RuntimeException ignored) { }
        }).start();
    }
}
