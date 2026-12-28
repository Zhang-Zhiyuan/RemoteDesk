package com.remotedesk.agent;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.Set;
import java.util.function.Consumer;
import org.json.JSONObject;

/** Account metadata and the client side of WindowsSshPairing. No desktop session. */
final class AndroidSshPairing {
    private AndroidSshPairing() { }

    static final class Profile {
        final String user;
        final String fingerprint;
        final int port; // zero means the SSH service has no direct listener
        Profile(String user, int port) throws IOException {
            this(user, port, "");
        }
        private Profile(String user, int port, String fingerprint) throws IOException {
            if (!user.matches("[\\p{L}\\p{Nd}_@.\\\\-]{1,128}") || user.startsWith("-") || port < 0 || port > 65535)
                throw new IOException("目标返回了无效的 Windows 账号或 SSH 端口。");
            this.user = user; this.port = port; this.fingerprint = fingerprint;
        }
    }

    static String scope(AndroidRelay.Options relay, AndroidDirectSshTarget desk, String deviceId) {
        if ((relay == null) == (desk == null)) throw new IllegalArgumentException();
        return relay != null ? "windows/" + AndroidSshProtocol.alias(relay) :
            "windows/direct/" + desk.address() + "/" + deviceId;
    }

    static String unixScope(AndroidSshLogin login, String alias) {
        return (login == AndroidSshLogin.WSL ? "wsl/" : "linux/") + alias;
    }

    // Manual entry may lack the device ID returned by LAN discovery. Only bridge
    // that difference for one unambiguous endpoint with a previously pinned host.
    static String directCandidate(AndroidDirectSshTarget desk, String deviceId, Set<String> scopes) {
        String prefix = scope(null, desk, "");
        if (scopes.contains(prefix + deviceId)) return null;
        String only = null;
        for (String entry : scopes) {
            if (!entry.startsWith(prefix)) continue;
            if (only != null || (!deviceId.isEmpty() && !entry.equals(prefix))) return null;
            only = entry;
        }
        return only;
    }

    static String directCandidate(Context context, AndroidDirectSshTarget desk, String deviceId) {
        return directCandidate(desk, deviceId, prefs(context).getAll().keySet());
    }

    static final class MissingIdentity extends IOException {
        MissingIdentity() { super("手机登录密钥已丢失或更换，请重新配对。"); }
    }

    static void checkPhoneKey(String expected, byte[] publicKey) throws Exception {
        if (expected == null || !AndroidSshProtocol.fingerprint(publicKey).equals(expected))
            throw new MissingIdentity();
    }

    static String signer(String scope, String user) {
        return scope.startsWith("windows/") ? scope : scope + "/user/" + user;
    }

    private static SharedPreferences prefs(Context context) {
        return context.getSharedPreferences("ssh_device_pairings", Context.MODE_PRIVATE);
    }

    static Profile saved(Context context, String scope) {
        try {
            String value = prefs(context).getString(scope, null);
            if (value == null) return null;
            JSONObject saved = new JSONObject(value);
            Profile profile = parseProfile(saved);
            return new Profile(profile.user, profile.port, saved.optString("PhoneKey", ""));
        } catch (Exception invalid) { return null; }
    }

    static Profile save(Context context, String scope, Profile profile, String registeredKey) throws Exception {
        SharedPreferences p = prefs(context);
        if (!p.contains(scope) && p.getAll().size() >= 256) throw new IOException("手机上已保存的 SSH 配对过多。");
        JSONObject data = new JSONObject().put("Username", profile.user);
        AndroidSshIdentity local = AndroidSshIdentity.load(signer(scope, profile.user), false);
        try { checkPhoneKey(registeredKey, local.getPublicKeyBlob()); }
        finally { local.clear(); }
        data.put("PhoneKey", registeredKey);
        if (profile.port != 0) data.put("Port", profile.port);
        if (!p.edit().putString(scope, data.toString()).commit()) throw new IOException("无法保存配对结果，请检查手机存储空间。");
        return new Profile(profile.user, profile.port, registeredKey);
    }

    private static Profile parseProfile(JSONObject reply) throws IOException {
        Object user = reply.opt("Username"), port = reply.opt("Port");
        if (!(user instanceof String) || (!reply.isNull("Port") && (!(port instanceof Integer) || (int)port <= 0)))
            throw new IOException("无法核对配对结果，请检查被控端版本。");
        return new Profile((String)user, reply.isNull("Port") ? 0 : (int)port);
    }

    static Profile request(Context context, AndroidRelayNetworkSelector.Dial dial, AndroidRelay.Options relay,
            AndroidDirectSshTarget desk, String deviceId, String deviceKey, Consumer<String> showCode, Check active) throws Exception {
        String scope = scope(relay, desk, deviceId);
        AndroidSshIdentity identity = AndroidSshIdentity.load(scope, true);
        String publicKey = identity.publicLine();
        identity.clear();
        dial.checkOpen();
        try (Socket socket = relay == null ? AndroidSshConnection.openDirect(desk, dial) :
                AndroidRelay.connectDirectoryPage(dial, page -> AndroidRelayNetworkSelector.connect(context, relay, page))) {
            socket.setSoTimeout(18000);
            if (relay == null) {
                AndroidSelfConnectionGuard.requireResolvedRemote(socket.getInetAddress(), BuildConfig.ALLOW_LOOPBACK_FIXTURES);
                AndroidSelfConnectionGuard.requireRemote(socket, BuildConfig.ALLOW_LOOPBACK_FIXTURES);
            } else {
                AndroidRelay.pairViewer(socket, relay);
            }
            dial.checkOpen();
            InputStream input = socket.getInputStream();
            OutputStream output = socket.getOutputStream();
            RemoteDeskTransport.SecureSession session;
            try { session = RemoteDeskTransport.authenticateSshPairing(input, output, deviceKey); }
            catch (SecurityException rejected) {
                throw new AndroidSshProtocol.DeviceKeyRejected("设备密钥验证失败，请核对密钥并确认目标支持 Windows 配对。");
            }
            socket.setSoTimeout(75000);
            String computer = "Android-" + Build.MODEL.replaceAll("[^a-zA-Z0-9_.-]", "-");
            Profile profile = exchange(input, output, session, relay == null ? deviceId : relay.deviceId,
                computer.substring(0, Math.min(63, computer.length())), publicKey, showCode, () -> {
                    active.check();
                    dial.checkOpen();
                    if (relay != null && !AndroidRelaySettings.sameSshLogin(relay, AndroidRelaySettings.load(context)))
                        throw new IOException("服务器登录已变化，已取消配对。");
                });
            dial.checkOpen();
            if (relay == null && profile.port == 0)
                throw new IOException("授权已确认，但 Windows SSH 仅监听本机。请改从公网中继连接。");
            return save(context, scope, profile, AndroidSshProtocol.fingerprint(identity.getPublicKeyBlob()));
        } catch (EOFException end) {
            throw new IOException("目标未完成配对。请确认被控端为新版 Windows RemoteDesk，且已开启 SSH。");
        }
    }

    interface Check { void check() throws Exception; }

    static Profile exchange(InputStream input, OutputStream output, RemoteDeskTransport.SecureSession session,
                            String id, String computer, String publicKey, Consumer<String> showCode, Check live) throws Exception {
        byte[] random = new byte[16];
        new SecureRandom().nextBytes(random);
        String nonce = hex(random, random.length);
        JSONObject offer = new JSONObject().put("DeviceId", id).put("Computer", computer)
            .put("PublicKey", publicKey).put("Nonce", nonce).put("WaitForClose", true);
        live.check();
        write(output, session, offer.toString());
        showCode.accept(code(publicKey, nonce));
        JSONObject reply = read(input, session);
        if ("reviewed".equals(reply.optString("Status"))) {
            live.check(); // Never acknowledge an expired, canceled or superseded request.
            write(output, session, JSONObject.quote(nonce));
            reply = read(input, session);
            if ("paired".equals(reply.optString("Status"))) return parseProfile(reply);
        }
        throw new IOException(switch (reply.optString("Status")) {
            case "wrong-device" -> "设备身份已变化，请重新选择设备。";
            case "disabled" -> "请在目标电脑检查「被控端 → SSH 登录」和 Windows SSH 服务。";
            case "busy" -> "请先解锁电脑、断开该电脑的远控桌面，再重试配对。";
            case "declined" -> "目标电脑未同意本次配对。";
            case "failed" -> "目标电脑未完成授权，请查看被控端 SSH 提示。";
            default -> "无法核对配对结果，请检查被控端版本。";
        });
    }

    static String code(String publicKey, String nonce) throws Exception {
        return hex(MessageDigest.getInstance("SHA-256").digest(
            (publicKey + "\n" + nonce).getBytes(StandardCharsets.US_ASCII)), 4);
    }

    private static String hex(byte[] bytes, int count) {
        String digits = "0123456789ABCDEF";
        StringBuilder result = new StringBuilder(count * 2);
        for (int i = 0; i < count; i++)
            result.append(digits.charAt((bytes[i] & 255) >> 4)).append(digits.charAt(bytes[i] & 15));
        return result.toString();
    }

    private static void write(OutputStream output, RemoteDeskTransport.SecureSession session, String text) throws Exception {
        RemoteDeskTransport.writeMessage(output, RemoteDeskProtocol.MESSAGE_CONTROL, text.getBytes(StandardCharsets.UTF_8), session, session);
    }

    private static JSONObject read(InputStream input, RemoteDeskTransport.SecureSession session) throws Exception {
        var message = RemoteDeskTransport.readPairingMessage(input, session);
        if (message.messageType != RemoteDeskProtocol.MESSAGE_CONTROL) throw new IOException("配对消息类型错误。");
        return new JSONObject(new String(message.payload, StandardCharsets.UTF_8));
    }
}
