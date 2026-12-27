package com.remotedesk.agent;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageInstaller;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;
import org.json.JSONObject;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.Signature;
import java.security.cert.CertificateFactory;
import java.util.Base64;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.BooleanSupplier;
import java.util.function.Consumer;
import javax.net.ssl.SSLSocket;

public final class AndroidFleetUpdate extends BroadcastReceiver {
    static final AtomicInteger viewers = new AtomicInteger();
    private static final int NOTICE = 3256;
    private static final String CHANNEL = "remotedesk_updates";
    private static final String VERSION = "(?:0|[1-9][0-9]{0,4})(?:\\.(?:0|[1-9][0-9]{0,4})){2}";
    private static volatile long retryAfter;
    private static volatile Intent confirmation;
    private static volatile boolean openConfirmation;
    private static volatile Job current;
    private static AndroidRelay.Options offerSource;
    private static JSONObject lastOffer;

    private static final class Job {
        final AndroidRelay.Options options;
        volatile boolean manual, running = true, requestPermission;
        volatile String message = "正在向中继检查 Android 版本…";
        volatile String target = "", stage = "verify";
        volatile int percent;
        Job(AndroidRelay.Options options, boolean manual) {
            this.options = options;
            this.manual = manual;
        }
    }

    private static SharedPreferences prefs(Context context) {
        return context.getSharedPreferences("fleet-updates", Context.MODE_PRIVATE);
    }
    static boolean enabled(Context context) { return prefs(context).getBoolean("enabled", true); }
    static synchronized void setEnabled(Context context, boolean value) {
        prefs(context).edit().putBoolean("enabled", value).apply();
        if (!value && !prefs(context).getBoolean("manual", false) && (current == null || !current.manual))
            abandon(context);
    }
    private static synchronized void clearPending(Context context, int id) {
        if (id != prefs(context).getInt("session", -1)) return;
        confirmation = null;
        openConfirmation = false;
        prefs(context).edit().remove("session").remove("committed").remove("started")
            .remove("manual").remove("source").remove("version").apply();
        context.getSystemService(NotificationManager.class).cancel(NOTICE);
    }
    private static synchronized void abandon(Context context) {
        int id = prefs(context).getInt("session", -1);
        if (id >= 0) {
            try { context.getPackageManager().getPackageInstaller().abandonSession(id); }
            catch (RuntimeException ignored) { }
            clearPending(context, id);
        }
    }
    static synchronized void relayChanged(Context context) {
        current = null;
        offerSource = null;
        lastOffer = null;
        retryAfter = 0;
        prefs(context).edit().remove("permissionSource").remove("retryAt").apply();
        abandon(context);
    }
    private static String source(AndroidRelay.Options options) {
        return options.serverAddress + ":" + options.port + "/" + options.tlsCertificateSha256;
    }
    static String message(AndroidRelay.Options options) {
        Job job = current;
        return job != null && AndroidRelaySettings.sameSshLogin(options, job.options) ? job.message
            : "当前版本 " + BuildConfig.VERSION_NAME + (options == null ? " · 登录中继后可检查更新" : "");
    }
    static boolean running() { Job job = current; return job != null && job.running; }
    static boolean manualRunning() { Job job = current; return job != null && job.running && job.manual; }
    static boolean hasConfirmation() { return confirmation != null; }

    // This diagnostic is scoped to the existing relay login. Keep installer
    // messages and exceptions local, and never attach the signed offer.
    static synchronized JSONObject report(Context context, AndroidRelay.Options options,
                                          BooleanSupplier idle) throws org.json.JSONException {
        if (context == null || BuildConfig.DEBUG || lastOffer == null ||
            !AndroidRelaySettings.sameSshLogin(options, offerSource)) return null;
        String target = lastOffer.optString("version", "");
        if (!target.matches(VERSION)) return null;
        Job job = current;
        if (job != null && (!AndroidRelaySettings.sameSshLogin(options, job.options)
            || !target.equals(job.target))) job = null;
        String stage;
        if (confirmation != null || prefs(context).contains("permissionSource")) stage = "approval";
        else if (job != null && (job.running || "install".equals(job.stage))) stage = job.stage;
        else if (!enabled(context)) stage = "disabled";
        else if (!idle.getAsBoolean()) stage = viewers.get() > 0 ? "viewing" :
            AndroidSshKeepAliveService.hasSessions() ? "ssh" : "hosting";
        else if (job != null && !"download".equals(job.stage) && !"verify".equals(job.stage)) stage = job.stage;
        else return null;
        JSONObject status = new JSONObject().put("target", target).put("stage", stage);
        if (job != null && "download".equals(stage)) status.put("percent", job.percent);
        return status;
    }

    static String describeDevice(JSONObject device) {
        String installed = device.optString("appVersion", "");
        JSONObject status = device.optJSONObject("updateStatus");
        String target = status == null ? "" : status.optString("target", "");
        String version = "当前 " + (installed.matches(VERSION) ? installed : "未知") +
            (target.matches(VERSION) ? "  ·  中继 " + target : "");
        String stage = status == null ? "" : status.optString("stage", "");
        String detail = switch (stage) {
            case "current" -> "已是最新";
            case "available" -> "有新版 · 等待设备上报";
            case "unpublished" -> "中继暂无此平台的更新包";
            case "unsupported" -> "当前安装方式不支持自动更新";
            case "disabled" -> "自动更新已关闭";
            case "viewing" -> "已暂缓 · 正在控制其他设备";
            case "hosting" -> "已暂缓 · 正在被控";
            case "ssh" -> "已暂缓 · SSH 会话中";
            case "busy" -> "已暂缓 · 设备忙碌";
            case "download" -> status.opt("percent") instanceof Integer p && p >= 0 && p <= 100 ?
                "下载中 " + p + "%" : "下载中";
            case "verify" -> "正在校验";
            case "install" -> "安装中 · 等待重新上线";
            case "approval" -> "等待本机确认安装";
            case "capacity" -> "中继下载繁忙 · 等待自动重试";
            case "network" -> "下载中断 · 稍后重试";
            case "invalid" -> "签名或更新包校验失败";
            case "retry" -> "上次安装未完成 · 等待重试";
            case "space" -> "存储空间不足";
            case "failed" -> "更新失败 · 请检查设备日志";
            default -> "中继未提供更新状态";
        };
        return version + "\n" + detail;
    }

    static int notifyUpdates(Context context, AndroidRelay.Options options, AndroidRelayNetworkSelector.Dial dial)
            throws Exception {
        try (SSLSocket socket = AndroidRelayNetworkSelector.connect(context, options, dial)) {
            socket.setSoTimeout(12000);
            JSONObject reply = AndroidRelay.exchange(socket, AndroidRelay.request(options, "update-check"));
            int count = reply.getInt("notified");
            if (count < 0 || count > 512) throw new java.io.IOException("中继未确认更新请求。");
            return count;
        }
    }

    static synchronized void checkNow(Context context, AndroidRelay.Options options) {
        if (options == null) return;
        SharedPreferences state = prefs(context);
        if (confirmation != null && source(options).equals(state.getString("source", ""))) {
            state.edit().putBoolean("manual", true).apply();
            openConfirmation = true;
            return;
        }
        if (running() && AndroidRelaySettings.sameSshLogin(current.options, options)) {
            current.manual = true;
            return;
        }
        start(context.getApplicationContext(), options, null, () -> true, ignored -> { });
    }

    // Called only on returning to a visible panel. Android can recreate the process in Settings.
    static synchronized void resumePermission(Context context, AndroidRelay.Options options) {
        SharedPreferences state = prefs(context);
        if (options == null || !source(options).equals(state.getString("permissionSource", ""))) return;
        state.edit().remove("permissionSource").apply();
        if (System.currentTimeMillis() - state.getLong("permissionAt", 0) > 1800000L) return;
        if (context.getPackageManager().canRequestPackageInstalls()) checkNow(context, options);
        else {
            current = new Job(options, true);
            current.running = false;
            current.message = "尚未允许安装。点“检查并更新”可以重试。";
        }
    }
    static synchronized void showForegroundAction(Context context, AndroidRelay.Options options) {
        if (options == null) return;
        Job job = current;
        try {
            if (job != null && !job.running && job.requestPermission && AndroidRelaySettings.sameSshLogin(options, job.options)) {
                job.requestPermission = false;
                prefs(context).edit().putString("permissionSource", source(options))
                    .putLong("permissionAt", System.currentTimeMillis()).apply();
                context.startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + context.getPackageName())));
            } else if (openConfirmation && confirmation != null && source(options).equals(prefs(context).getString("source", ""))) {
                openConfirmation = false;
                context.startActivity(confirmation);
            }
        } catch (RuntimeException unavailable) {
            prefs(context).edit().remove("permissionSource").apply();
            if (job != null) job.message = "未能打开系统安装界面，请重试或在系统设置中允许 RemoteDesk 安装应用。";
        }
    }

    static int compareVersions(String left, String right) {
        if (!left.matches(VERSION) || !right.matches(VERSION)) throw new IllegalArgumentException("更新版本号无效。");
        String[] a = left.split("\\."), b = right.split("\\.");
        for (int i = 0; i < 3; i++) {
            int cmp = Integer.compare(Integer.parseInt(a[i]), Integer.parseInt(b[i]));
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    static void verify(JSONObject ticket, String installed, java.security.PublicKey publisher) throws Exception {
        String version = ticket.getString("version"), build = ticket.getString("build"), hash = ticket.getString("sha256");
        long size = ticket.getLong("size");
        if (!version.matches(VERSION) || !installed.matches(VERSION) || !"android".equals(ticket.getString("platform")) ||
            !build.matches("[0-9]{14}") || !hash.matches("[0-9a-f]{64}") || size <= 0 || size > 268435456L)
            throw new SecurityException("更新清单格式无效。");
        if (compareVersions(version, installed) <= 0) throw new SecurityException("该版本已经安装。");
        Signature verifier = Signature.getInstance("SHA256withRSA");
        verifier.initVerify(publisher);
        verifier.update(String.join("\n", "RemoteDesk/fleet/v1", version, build, "android", Long.toString(size), hash)
            .getBytes(StandardCharsets.US_ASCII));
        if (!verifier.verify(Base64.getDecoder().decode(ticket.getString("signature")))) throw new SecurityException("更新签名无效。");
    }

    static synchronized void offer(Context context, AndroidRelay.Options options, JSONObject ticket, BooleanSupplier idle, Consumer<String> status) {
        if (context == null || ticket == null || BuildConfig.DEBUG) return;
        offerSource = options;
        lastOffer = ticket;
        AndroidFleetUpdate.class.notifyAll();
        SharedPreferences state = prefs(context);
        if (running() || (current != null && current.requestPermission) || state.contains("permissionSource") || confirmation != null
            || !enabled(context) || !idle.getAsBoolean() || android.os.SystemClock.elapsedRealtime() < retryAfter
            || state.getLong("retryAt", 0) > System.currentTimeMillis()) return;
        start(context.getApplicationContext(), options, ticket, idle, status);
    }

    private static JSONObject check(Context context, Job job) throws Exception {
        JSONObject reply;
        try (AndroidRelayNetworkSelector.Dial dial = new AndroidRelayNetworkSelector.Dial();
             SSLSocket socket = AndroidRelayNetworkSelector.connect(context, job.options, dial)) {
            socket.setSoTimeout(15000);
            reply = AndroidRelay.exchange(socket, AndroidRelay.request(job.options, "update-check")
                .put("updatePlatform", "android").put("appVersion", BuildConfig.VERSION_NAME));
        }
        JSONObject versions = reply.getJSONObject("versions");
        if (!versions.has("android")) { job.message = "中继尚未发布 Android 安装包。"; return null; }
        String version = versions.getString("android");
        int cmp = compareVersions(version, BuildConfig.VERSION_NAME);
        if (cmp <= 0) {
            job.message = cmp == 0 ? "已是最新版本 " + version : "当前版本 " + BuildConfig.VERSION_NAME + " 高于中继版本 " + version;
            return null;
        }
        JSONObject ticket = reply.optJSONObject("update");
        if (!reply.has("updatePlatform") && ticket == null) {
            // Older relays notify an already registered host asynchronously.
            synchronized (AndroidFleetUpdate.class) {
                long end = android.os.SystemClock.elapsedRealtime() + 1500;
                while (current == job && !(AndroidRelaySettings.sameSshLogin(offerSource, job.options)
                        && lastOffer != null && version.equals(lastOffer.optString("version")))) {
                    long remaining = end - android.os.SystemClock.elapsedRealtime();
                    if (remaining <= 0) break;
                    AndroidFleetUpdate.class.wait(remaining);
                }
                if (AndroidRelaySettings.sameSshLogin(offerSource, job.options) && lastOffer != null
                        && version.equals(lastOffer.optString("version"))) ticket = lastOffer;
            }
            if (ticket == null) throw new java.io.IOException("已发现 " + version + "，请将中继服务升级到 1.0.76 或更高版本后重试。");
        }
        if (ticket == null || !version.equals(ticket.optString("version"))) throw new SecurityException("中继返回的更新清单与发布版本不符。");
        return ticket;
    }

    private static synchronized void start(Context context, AndroidRelay.Options options, JSONObject offered,
                                          BooleanSupplier idle, Consumer<String> hostStatus) {
        Job job = new Job(options, offered == null);
        current = job;
        BooleanSupplier allowed = () -> current == job && (job.manual || (enabled(context) && idle.getAsBoolean()));
        AndroidRelay.thread("RelayPackageUpdate", () -> {
            try {
                JSONObject ticket = offered == null ? check(context, job) : offered;
                if (ticket == null || !allowed.getAsBoolean()) return;
                job.target = ticket.optString("version", "");
                try (InputStream cert = context.getAssets().open("fleet-publisher.cer")) {
                    verify(ticket, BuildConfig.VERSION_NAME, CertificateFactory.getInstance("X.509").generateCertificate(cert).getPublicKey());
                }
                String version = ticket.getString("version");
                if (BuildConfig.DEBUG) { job.message = "中继已发布 " + version + "。调试版请通过开发工具更新。"; return; }
                if (!context.getPackageManager().canRequestPackageInstalls()) {
                    job.stage = "approval";
                    job.message = "发现新版 " + version + "。请允许 RemoteDesk 安装应用。";
                    job.requestPermission = job.manual;
                    retryAfter = android.os.SystemClock.elapsedRealtime() + 30000;
                    return;
                }
                PackageInstaller installer = context.getPackageManager().getPackageInstaller();
                SharedPreferences state = prefs(context);
                synchronized (AndroidFleetUpdate.class) {
                    if (!allowed.getAsBoolean()) return;
                    int previous = state.getInt("session", -1);
                    if (previous >= 0 && installer.getSessionInfo(previous) != null) {
                        long age = System.currentTimeMillis() - state.getLong("started", 0);
                        if (state.getBoolean("committed", false) && age >= 0 && age < (job.manual ? 10000L : 86400000L)
                            && source(options).equals(state.getString("source", "")) && version.equals(state.getString("version", ""))) {
                            if (job.manual) state.edit().putBoolean("manual", true).apply();
                            job.stage = "install";
                            job.message = "已提交 " + version + "，正在等待系统安装。";
                            return;
                        }
                        abandon(context);
                    }
                }
                install(context, job, ticket, installer, allowed);
            } catch (AndroidRelay.UpdateDownloadBusy busy) {
                job.stage = "capacity";
                job.message = job.manual ? "中继下载繁忙，请稍后点按重试。" :
                    "中继下载繁忙，约 " + busy.retrySeconds + " 秒后在空闲时自动重试。";
                // This only gates future offers. No timer may bypass the local
                // auto-update switch, session guard or Android installation prompt.
                synchronized (AndroidFleetUpdate.class) {
                    if (current == job)
                        retryAfter = android.os.SystemClock.elapsedRealtime() + busy.retrySeconds * 1000L;
                }
            } catch (Exception ex) {
                job.stage = ex instanceof SecurityException || ex instanceof java.security.GeneralSecurityException ?
                    "invalid" : ex instanceof java.io.IOException ? "network" : "failed";
                retryAfter = android.os.SystemClock.elapsedRealtime() + 120000;
                job.message = "更新失败，可点按重试。" + (ex.getMessage() == null ? "" : " " + ex.getMessage());
            } finally {
                job.running = false;
                if (!job.manual && current == job) hostStatus.accept(job.message);
            }
        }).start();
    }

    private static void install(Context context, Job job, JSONObject ticket, PackageInstaller installer,
                                BooleanSupplier allowed) throws Exception {
        AndroidRelay.Options options = job.options;
        long size = ticket.getLong("size");
        String version = ticket.getString("version");
        PackageInstaller.SessionParams params = new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
        params.setAppPackageName(context.getPackageName());
        params.setSize(size);
        if (Build.VERSION.SDK_INT >= 31) params.setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_NOT_REQUIRED);
        int id;
        synchronized (AndroidFleetUpdate.class) {
            if (!allowed.getAsBoolean()) return;
            id = installer.createSession(params);
            prefs(context).edit().putInt("session", id).putBoolean("committed", false).putBoolean("manual", job.manual)
                .putString("source", source(options)).putString("version", version).putLong("started", System.currentTimeMillis()).apply();
        }
        boolean committed = false;
        job.stage = "download";
        job.message = "正在下载 " + version + "…";
        try (PackageInstaller.Session session = installer.openSession(id);
             AndroidRelayNetworkSelector.Dial dial = new AndroidRelayNetworkSelector.Dial();
             SSLSocket socket = AndroidRelayNetworkSelector.connect(context, options, dial)) {
            socket.setSoTimeout(30000);
            JSONObject reply = AndroidRelay.exchange(socket, AndroidRelay.request(options, "update-package")
                .put("updatePlatform", "android").put("sha256", ticket.getString("sha256")));
            if (reply.getLong("size") != size) throw new SecurityException("更新包长度有误。");
            MessageDigest hash = MessageDigest.getInstance("SHA-256");
            long deadline = android.os.SystemClock.elapsedRealtime() + 600000;
            try (OutputStream output = session.openWrite("base.apk", 0, size)) {
                byte[] buffer = new byte[65536];
                long remaining = size;
                while (remaining > 0) {
                    if (!allowed.getAsBoolean()) { job.message = "已暂停自动更新。"; return; }
                    if (android.os.SystemClock.elapsedRealtime() > deadline) throw new java.net.SocketTimeoutException("下载超时。");
                    int count = socket.getInputStream().read(buffer, 0, (int)Math.min(buffer.length, remaining));
                    if (count < 0) throw new java.io.EOFException("更新下载中断。");
                    hash.update(buffer, 0, count);
                    output.write(buffer, 0, count);
                    remaining -= count;
                    job.percent = (int)((size - remaining) * 100 / size);
                    job.message = "正在下载 " + version + " · " + job.percent + "%";
                }
                session.fsync(output);
            }
            job.stage = "verify";
            StringBuilder actual = new StringBuilder();
            for (byte value : hash.digest()) actual.append(String.format(java.util.Locale.ROOT, "%02x", value));
            if (!actual.toString().equals(ticket.getString("sha256"))) throw new SecurityException("安装包 SHA-256 校验失败。");
            Intent result = new Intent(context, AndroidFleetUpdate.class).setAction("com.remotedesk.agent.FLEET_INSTALL");
            int flags = PendingIntent.FLAG_UPDATE_CURRENT | (Build.VERSION.SDK_INT >= 31 ? PendingIntent.FLAG_MUTABLE : 0);
            PendingIntent callback = PendingIntent.getBroadcast(context, id, result, flags);
            synchronized (AndroidFleetUpdate.class) {
                if (!allowed.getAsBoolean()) { job.message = "已暂停自动更新。"; return; }
                job.message = "新版 " + version + " 已校验，正在等待系统安装。";
                job.stage = "install";
                prefs(context).edit().putBoolean("committed", true).putBoolean("manual", job.manual)
                    .putLong("started", System.currentTimeMillis()).apply();
                session.commit(callback.getIntentSender());
                committed = true;
            }
        } finally {
            if (!committed) {
                try { installer.abandonSession(id); } catch (RuntimeException ignored) { }
                clearPending(context, id);
            }
        }
    }

    @Override public void onReceive(Context context, Intent result) {
        synchronized (AndroidFleetUpdate.class) { handleResult(context, result); }
    }

    private static void handleResult(Context context, Intent result) {
        int id = result.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -1);
        if (!"com.remotedesk.agent.FLEET_INSTALL".equals(result.getAction()) ||
            id != prefs(context).getInt("session", -2)) return;
        int status = result.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE);
        Job job = current;
        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            @SuppressWarnings("deprecation") Intent prompt = result.getParcelableExtra(Intent.EXTRA_INTENT);
            if (prompt == null) return;
            confirmation = prompt;
            if (job != null) job.stage = "approval";
            openConfirmation = prefs(context).getBoolean("manual", false);
            if (job != null) job.message = "新版已下载，请在系统安装器中确认更新。";
            NotificationManager manager = context.getSystemService(NotificationManager.class);
            manager.createNotificationChannel(new NotificationChannel(CHANNEL, "软件更新", NotificationManager.IMPORTANCE_DEFAULT));
            PendingIntent tap = PendingIntent.getActivity(context, NOTICE, prompt, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
            try {
                manager.notify(NOTICE, new Notification.Builder(context, CHANNEL).setSmallIcon(android.R.drawable.stat_sys_download_done)
                    .setContentTitle("RemoteDesk 更新已就绪").setContentText("点此在系统安装器中确认。").setContentIntent(tap).build());
            } catch (SecurityException ignored) { /* The visible panel can still launch the installer. */ }
        } else {
            clearPending(context, id);
            if (job != null) job.stage = status == PackageInstaller.STATUS_SUCCESS ? "install"
                : status == PackageInstaller.STATUS_FAILURE_STORAGE ? "space" : "retry";
            if (job != null) job.message = status == PackageInstaller.STATUS_SUCCESS ? "更新安装完成。"
                : status == PackageInstaller.STATUS_FAILURE_ABORTED ? "已取消安装，可重新检查更新。"
                : "系统未能安装新版（" + status + "），请重试。";
            if (status != PackageInstaller.STATUS_SUCCESS)
                prefs(context).edit().putLong("retryAt", System.currentTimeMillis() + 3600000).apply();
        }
    }
}
