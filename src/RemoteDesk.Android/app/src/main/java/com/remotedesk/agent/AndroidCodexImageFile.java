package com.remotedesk.agent;

import com.jcraft.jsch.ChannelSftp;
import com.jcraft.jsch.SftpATTRS;
import com.jcraft.jsch.SftpException;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.Locale;
import java.util.concurrent.Callable;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;
import java.util.regex.Pattern;

/** A single, explicitly approved remote image. Never resolves a URL or runs a shell. */
final class AndroidCodexImageFile {
    private static final int MAX_BYTES = 8 * 1024 * 1024;
    private static final int HEADER_BYTES = 16;
    private static final Pattern DRIVE = Pattern.compile("^/?([a-zA-Z]):[/\\\\]");
    private static final Pattern UNSAFE = Pattern.compile(
        "[\\\\:*?\"<>|%#\\[\\]{}\\p{Cc}\\p{Cf}\\p{Cs}\\p{Zl}\\p{Zp}]");
    private static final Pattern DEVICE = Pattern.compile(
        "(?i)(?:con|prn|aux|nul|conin\\$|conout\\$|(?:com|lpt)[0-9¹²³]) *(?:\\..*)?");
    private static final Pattern IMAGE = Pattern.compile("(?i).+\\.(?:png|jpe?g|webp|gif)");

    private AndroidCodexImageFile() { }

    // Pure validation for the confirmation dialog. JSch treats even C:/... as
    // relative, so display and pass the exact same /C:/... spelling to SFTP.
    static String normalize(String path) {
        if (path == null || path.length() > 2048) return null;
        var drive = DRIVE.matcher(path);
        boolean windows = drive.find();
        if (!windows && !path.startsWith("/")) return null;
        String root = windows ? "/" + drive.group(1).toUpperCase(Locale.ROOT) + ":/" : "/";
        String rest = windows ? path.substring(drive.end()).replace('\\', '/') : path.substring(1);
        if (root.length() + rest.length() > 2048 || UNSAFE.matcher(rest).find()) return null;
        String[] parts = rest.split("/", -1);
        if (parts.length > 48 || !IMAGE.matcher(parts[parts.length - 1]).matches()) return null;
        for (int i = 0; i < parts.length; ++i) {
            String part = parts[i];
            if (part.isEmpty() || part.length() > 255 || part.endsWith(".") ||
                    Character.isSpaceChar(part.charAt(0)) || Character.isSpaceChar(part.charAt(part.length() - 1)))
                return null;
            // Hidden configuration and credential trees are out of scope.
            if (part.startsWith(".") && !(part.equals(".codex") && i + 2 < parts.length &&
                    parts[i + 1].equals("generated_images"))) return null;
            if (DEVICE.matcher(part).matches() || (windows && part.contains("~"))) return null;
            switch (part.toLowerCase(Locale.ROOT)) {
                case "windows", "appdata", "programdata", "system volume information", "$recycle.bin",
                     "application data", "system32", "syswow64" -> { return null; }
                case "dev", "proc", "sys", "etc", "run", "boot" -> { if (!windows && i == 0) return null; }
            }
        }
        return root + rest;
    }

    private static final class Rejected extends IOException {
        Rejected(String message) { super(message); }
    }

    // Only called after confirmation. Channel.connect's timeout doesn't cover
    // SFTP startup or reads. Never alter timeouts on the shared SSH transport.
    static byte[] read(String path, Callable<ChannelSftp> open, int timeoutMs) throws IOException {
        if (path == null || !path.equals(normalize(path))) throw new IOException("不支持此图片路径。");
        if (Thread.currentThread().isInterrupted()) throw new IOException("已取消读取图片。");
        ChannelSftp sftp;
        try { sftp = open.call(); }
        catch (Exception ex) { throw new IOException("无法打开 SFTP 通道。"); }
        if (sftp == null) throw new IOException("无法打开 SFTP 通道。");
        FutureTask<byte[]> task = new FutureTask<>(() -> {
            try {
                sftp.connect(Math.min(10000, timeoutMs));
                return readChecked(sftp, path);
            } finally { sftp.disconnect(); }
        });
        AndroidRelay.thread("CodexImageRead", task).start();
        try {
            return task.get(timeoutMs, TimeUnit.MILLISECONDS);
        } catch (InterruptedException ex) {
            Thread.currentThread().interrupt();
            throw new IOException("已取消读取图片。");
        } catch (TimeoutException ex) {
            throw new IOException("读取远端图片超时。");
        } catch (ExecutionException ex) {
            // Server messages, stream errors and even suppressed close errors can contain paths.
            if (ex.getCause() instanceof Rejected rejected) throw new IOException(rejected.getMessage());
            throw new IOException("无法通过 SFTP 读取图片。");
        } finally {
            // A channel close can itself block on a transport write.
            if (task.cancel(true)) AndroidRelay.thread("CodexImageClose", sftp::disconnect).start();
        }
    }

    private static SftpATTRS inspect(ChannelSftp sftp, String path) throws SftpException, IOException {
        // lstat only checks the final component. Walk from the root so a
        // symlink in a parent cannot silently redirect the confirmed path.
        int start = DRIVE.matcher(path).find() ? 4 : 1;
        for (int i = path.indexOf('/', start); i >= 0; i = path.indexOf('/', i + 1)) {
            SftpATTRS dir = sftp.lstat(path.substring(0, i));
            if (dir.isLink() || !dir.isDir()) throw new Rejected("不支持链接或非目录路径。");
        }
        SftpATTRS file = sftp.lstat(path);
        if (file.isLink() || !file.isReg() || !path.equals(sftp.realpath(path)))
            throw new Rejected("只支持原路径下的普通图片文件。");
        if ((file.getFlags() & SftpATTRS.SSH_FILEXFER_ATTR_SIZE) == 0 || file.getSize() < HEADER_BYTES)
            throw new Rejected("图片内容无效。");
        if (file.getSize() > MAX_BYTES) throw new Rejected("图片超过 8 MiB。");
        return file;
    }

    private static byte[] readChecked(ChannelSftp sftp, String path) throws IOException, SftpException {
        SftpATTRS before = inspect(sftp, path);
        byte[] data = new byte[(int)before.getSize()];
        try (InputStream stream = sftp.get(path)) {
            readFully(stream, data, 0, HEADER_BYTES);
            String header = new String(data, 0, HEADER_BYTES, StandardCharsets.ISO_8859_1);
            boolean valid = switch (path.substring(path.lastIndexOf('.') + 1).toLowerCase(Locale.ROOT)) {
                case "png" -> header.equals("\u0089PNG\r\n\u001a\n\0\0\0\rIHDR");
                case "jpg", "jpeg" -> header.startsWith("\u00ff\u00d8\u00ff");
                case "gif" -> header.startsWith("GIF87a") || header.startsWith("GIF89a");
                case "webp" -> header.startsWith("RIFF") && (header.endsWith("WEBPVP8 ") ||
                    header.endsWith("WEBPVP8L") || header.endsWith("WEBPVP8X"));
                default -> false;
            };
            if (!valid) throw new Rejected("图片格式与扩展名不符。");
            readFully(stream, data, HEADER_BYTES, data.length);
            if (stream.read() != -1) throw new Rejected("图片大小已变化。");
        }
        // SFTP v3 has no atomic no-follow open. Discard the result if the
        // reported path, type, size or modification time has changed.
        SftpATTRS after = inspect(sftp, path);
        if (before.getSize() != after.getSize() || before.getMTime() != after.getMTime())
            throw new Rejected("图片已变化，请重新确认。");
        return data;
    }

    private static void readFully(InputStream stream, byte[] data, int offset, int end) throws IOException {
        while (offset < end) {
            if (Thread.currentThread().isInterrupted()) throw new Rejected("已取消读取图片。");
            int count = stream.read(data, offset, end - offset);
            if (count <= 0 || count > end - offset) throw new Rejected("图片内容不完整。");
            offset += count;
        }
    }
}
