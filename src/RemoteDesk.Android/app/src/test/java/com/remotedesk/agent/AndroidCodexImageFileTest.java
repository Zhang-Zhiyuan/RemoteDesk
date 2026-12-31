package com.remotedesk.agent;

import static org.junit.Assert.*;
import com.jcraft.jsch.ChannelSftp;
import com.jcraft.jsch.SftpATTRS;
import com.jcraft.jsch.SftpException;
import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Base64;
import java.util.List;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import org.junit.Test;

public class AndroidCodexImageFileTest {
    private static final String PATH = "/home/test/截图.png";
    private static final byte[] PNG = Base64.getDecoder().decode(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    @Test public void confirmationUsesTheExactAbsoluteSftpPath() {
        assertEquals(PATH, AndroidCodexImageFile.normalize(PATH));
        String windows = "/C:/Users/Test/.codex/generated_images/turn/结果 1.PNG";
        assertEquals(windows, AndroidCodexImageFile.normalize("c:\\Users\\Test\\.codex\\generated_images\\turn\\结果 1.PNG"));
        assertEquals(windows, AndroidCodexImageFile.normalize(windows));
        assertEquals("/D:/1.jpeg", AndroidCodexImageFile.normalize("D:/1.jpeg"));
        assertEquals("/D:/dev/project/1.gif", AndroidCodexImageFile.normalize("D:/dev/project/1.gif"));
        assertEquals("/图/文件 💡.WebP", AndroidCodexImageFile.normalize("/图/文件 💡.WebP"));
    }

    @Test public void rejectsRelativeUrlsGlobsDevicesTraversalHiddenAndAmbiguousPaths() {
        for (String path : new String[]{ null, "", "pic.png", "~/pic.jpg", "./p.jpg", "https://server/p.png",
                "file:///tmp/p.png", "content://images/p.png", "//server/p.png", "\\\\server\\share\\p.png",
                "\\\\?\\C:\\p.png", "\\\\.\\pipe\\p.png", "C:p.png", "C:/p.txt:p.png", "/x/C:/p.png",
                "C:/NUL.png", "C:/com1.jpg", "C:/lpt².jpg", "C:/PRN /p.png", "C:/PROGRA~1/p.png",
                "C:/windows/p.gif", "D:/ProgramData/p.png", "/dev/zero.png", "/proc/self/fd/3.png",
                "/etc/p.png", "/home/u/.ssh/p.png", "/u/.codex/auth.png", "/u/.git/p.png",
                "/tmp/*.png", "/tmp/p?.jpg", "/tmp/[x].png", "/tmp/{a,b}.png", "/tmp/p.jpg#x.png",
                "/tmp/../p.png", "C:\\..\\p.png", "/a//p.png", "/a/./p.png", "/a\\p.png", "/a./p.png",
                "/a /p.png", "/tmp/%2e%2e/p.png", "/tmp/\u202ep.png", "/tmp/\u2068p.png", "/p\u0000.png",
                "/p\n.png", "/p\u007f.png", "/p\u2029.png", "/p\ud800.png", "/tmp/p.png ", "/tmp/p.png/",
                "/p.svg", "/p.png.txt", "/p.avif", "/" + "a".repeat(2048) + ".png", "/a".repeat(49) + "/p.png" })
            assertNull(path, AndroidCodexImageFile.normalize(path));
    }

    @Test public void invalidOrUnconfirmedSpellingNeverOpensAChannel() {
        for (String path : new String[]{null, "p.png", "/tmp/*.png", "C:\\p.png", "/c:/p.png"})
            assertThrows(IOException.class, () -> AndroidCodexImageFile.read(path, () -> {
                throw new AssertionError("Unexpected channel open");
            }, 1000));
    }

    // No sessions, files, sockets or Android UI. Only the SFTP methods used
    // by the reader are implemented. Unknown types model FIFOs and devices.
    private static SftpATTRS attributes(String type, long size) {
        SftpATTRS attrs = new SftpATTRS() {
            @Override public boolean isReg() { return type.equals("file"); }
            @Override public boolean isLink() { return type.equals("link"); }
            @Override public boolean isDir() { return type.equals("dir"); }
        };
        attrs.setSIZE(size);
        return attrs;
    }

    private static class FakeSftp extends ChannelSftp {
        final CountDownLatch disconnected = new CountDownLatch(1);
        final List<String> checked = new ArrayList<>();
        final String expected;
        SftpATTRS file, changed;
        String link, redirect, opened;
        InputStream input;

        FakeSftp(String path, byte[] data) {
            expected = path;
            file = attributes("file", data.length);
            input = new ByteArrayInputStream(data);
        }
        FakeSftp() { this(PATH, PNG); }
        @Override public void connect(int timeout) { assertTrue(timeout > 0 && timeout <= 10000); }
        @Override public SftpATTRS lstat(String path) {
            checked.add(path);
            if (path.equals(link)) return attributes("link", PNG.length);
            if (!path.equals(expected)) return attributes("dir", 0);
            return opened == null || changed == null ? file : changed;
        }
        @Override public String realpath(String path) { return redirect == null ? path : redirect; }
        @Override public InputStream get(String path) throws SftpException {
            assertEquals(expected, path);
            assertNull(opened);
            opened = path;
            return input;
        }
        @Override public void disconnect() { disconnected.countDown(); }
        byte[] read() throws IOException {
            try { return AndroidCodexImageFile.read(expected, () -> this, 5000); }
            finally { assertEquals(0, disconnected.getCount()); }
        }
    }

    @Test public void checksEveryParentAndOnlyOpensTheConfirmedFile() throws IOException {
        FakeSftp remote = new FakeSftp("/C:/Users/Test/图.png", PNG);
        remote.input = new ByteArrayInputStream(PNG) {
            @Override public int read(byte[] data, int off, int len) { return super.read(data, off, Math.min(3, len)); }
        };
        assertArrayEquals(PNG, remote.read());
        assertEquals(Arrays.asList("/C:/Users", "/C:/Users/Test", remote.expected,
            "/C:/Users", "/C:/Users/Test", remote.expected), remote.checked);
        assertEquals(remote.expected, remote.opened);
    }

    @Test public void refusesLinksSpecialFilesAndChangedCanonicalPathsBeforeGet() {
        for (String link : new String[]{"/home", "/home/test", PATH}) {
            FakeSftp remote = new FakeSftp();
            remote.link = link;
            assertThrows(IOException.class, remote::read);
            assertNull(remote.opened);
            assertEquals(link, remote.checked.get(remote.checked.size() - 1));
        }
        for (String type : new String[]{"dir", "pipe", "unknown"}) {
            FakeSftp remote = new FakeSftp();
            remote.file = attributes(type, PNG.length);
            assertThrows(IOException.class, remote::read);
            assertNull(remote.opened);
        }
        FakeSftp redirected = new FakeSftp();
        redirected.redirect = "/other/截图.png";
        assertThrows(IOException.class, redirected::read);
        assertNull(redirected.opened);
    }

    @Test public void acceptsOnlyMatchingRasterSignatures() throws IOException {
        for (String[] sample : new String[][]{
                {"jpg", "\u00ff\u00d8\u00ff"}, {"JPEG", "\u00ff\u00d8\u00ff"},
                {"gif", "GIF87a"}, {"GIF", "GIF89a"}, {"webp", "RIFF....WEBPVP8 "},
                {"WebP", "RIFF....WEBPVP8L"}, {"webp", "RIFF....WEBPVP8X"} }) {
            byte[] bytes = Arrays.copyOf(sample[1].getBytes(StandardCharsets.ISO_8859_1), 32);
            String path = "/pic." + sample[0];
            assertArrayEquals(bytes, new FakeSftp(path, bytes).read());
            assertThrows(IOException.class, new FakeSftp(path, PNG)::read);
        }
        FakeSftp invalid = new FakeSftp(PATH, new byte[64]);
        assertThrows(IOException.class, invalid::read);
        assertEquals(48, invalid.input.available());
    }

    @Test public void enforcesSizeBeforeAndDuringReadsAndDiscardsReplacedFiles() throws IOException {
        int max = 8 * 1024 * 1024;
        for (long size : new long[]{-1, 0, 8, max + 1, Long.MAX_VALUE}) {
            FakeSftp remote = new FakeSftp();
            remote.file.setSIZE(size);
            assertThrows(IOException.class, remote::read);
            assertNull(remote.opened);
        }
        assertEquals(max, new FakeSftp(PATH, Arrays.copyOf(PNG, max)).read().length);
        for (int size : new int[]{PNG.length - 2, PNG.length + 1}) {
            FakeSftp remote = new FakeSftp();
            remote.file.setSIZE(size);
            assertThrows(IOException.class, remote::read);
        }
        FakeSftp replaced = new FakeSftp();
        replaced.changed = attributes("link", PNG.length);
        assertThrows(IOException.class, replaced::read);
    }

    @Test public void errorsNeverExposeRemotePaths() {
        FakeSftp remote = new FakeSftp() {
            @Override public InputStream get(String path) throws SftpException { throw new SftpException(2, path); }
        };
        IOException error = assertThrows(IOException.class, remote::read);
        assertFalse(error.getMessage().contains(PATH));
        assertNull(error.getCause());
    }

    @Test(timeout = 5000) public void stalledTransferIsCancelledAndChannelClosed() throws Exception {
        FakeSftp remote = new FakeSftp();
        remote.input = new InputStream() {
            @Override public int read() throws IOException {
                try { remote.disconnected.await(); }
                catch (InterruptedException ex) { throw new IOException(PATH); }
                return -1;
            }
        };
        IOException error = assertThrows(IOException.class,
            () -> AndroidCodexImageFile.read(PATH, () -> remote, 150));
        assertTrue(error.getMessage().contains("超时"));
        assertTrue(remote.disconnected.await(2, TimeUnit.SECONDS));
    }

    @Test(timeout = 5000) public void dismissingAnActiveReadPreservesTheCallerInterrupt() throws Exception {
        FakeSftp remote = new FakeSftp();
        Thread caller = Thread.currentThread();
        remote.input = new InputStream() {
            @Override public int read() throws IOException {
                caller.interrupt();
                try { remote.disconnected.await(); }
                catch (InterruptedException ex) { throw new IOException(PATH); }
                return -1;
            }
        };
        try {
            IOException error = assertThrows(IOException.class,
                () -> AndroidCodexImageFile.read(PATH, () -> remote, 3000));
            assertTrue(error.getMessage().contains("取消"));
            assertTrue(caller.isInterrupted());
        } finally { Thread.interrupted(); }
        assertTrue(remote.disconnected.await(2, TimeUnit.SECONDS));
    }
}
