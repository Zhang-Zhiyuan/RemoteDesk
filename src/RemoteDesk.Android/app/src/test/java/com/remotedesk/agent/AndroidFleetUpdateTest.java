package com.remotedesk.agent;

import org.json.JSONObject;
import org.junit.Test;
import java.nio.charset.StandardCharsets;
import java.security.KeyPair;
import java.security.KeyPairGenerator;
import java.security.Signature;
import java.util.Base64;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;

public final class AndroidFleetUpdateTest {
    @Test public void updateCenterShowsProgressAndNeverEchoesUntrustedStatusText() throws Exception {
        JSONObject info = new JSONObject().put("stage", "download").put("target", "1.0.102").put("percent", 71);
        JSONObject device = new JSONObject().put("appVersion", "1.0.101").put("updateStatus", info);
        assertEquals("当前 1.0.101  ·  中继 1.0.102\n下载中 71%", AndroidFleetUpdate.describeDevice(device));
        info.put("percent", -1);
        assertTrue(AndroidFleetUpdate.describeDevice(device).endsWith("下载中"));
        info.put("stage", "viewing");
        assertTrue(AndroidFleetUpdate.describeDevice(device).endsWith("正在控制其他设备"));
        info.put("stage", "capacity");
        assertTrue(AndroidFleetUpdate.describeDevice(device).endsWith("中继下载繁忙 · 等待自动重试"));
        info.put("stage", "untrusted").put("target", "unknown");
        assertEquals("当前 1.0.101\n中继未提供更新状态", AndroidFleetUpdate.describeDevice(device));
    }

    @Test public void manualCheckComparesNumericVersionsAndRejectsMalformedAnnouncements() {
        assertTrue(AndroidFleetUpdate.compareVersions("1.10.0", "1.9.999") > 0);
        assertTrue(AndroidFleetUpdate.compareVersions("1.0.9", "1.0.76") < 0);
        assertEquals(0, AndroidFleetUpdate.compareVersions("1.0.76", "1.0.76"));
        assertThrows(IllegalArgumentException.class, () -> AndroidFleetUpdate.compareVersions("1.0.076", "1.0.76"));
        assertThrows(IllegalArgumentException.class, () -> AndroidFleetUpdate.compareVersions("1.0", "1.0.76"));
    }

    @Test public void pinsPackagePlatformVersionAndDigestBeforeOpeningAnInstallerSession() throws Exception {
        KeyPairGenerator generator = KeyPairGenerator.getInstance("RSA");
        generator.initialize(2048);
        KeyPair publisher = generator.generateKeyPair();
        String hash = "a".repeat(64);
        Signature signature = Signature.getInstance("SHA256withRSA");
        signature.initSign(publisher.getPrivate());
        signature.update(("RemoteDesk/fleet/v1\n1.0.56\n20261120000000\nandroid\n5\n" + hash)
            .getBytes(StandardCharsets.US_ASCII));
        JSONObject ticket = new JSONObject().put("platform", "android").put("version", "1.0.56").put("size", 5)
            .put("sha256", hash).put("build", "20261120000000").put("signature", Base64.getEncoder().encodeToString(signature.sign()));
        AndroidFleetUpdate.verify(ticket, "1.0.55", publisher.getPublic());
        assertThrows(SecurityException.class, () -> AndroidFleetUpdate.verify(ticket, "1.0.56", publisher.getPublic()));
        assertThrows(SecurityException.class, () -> AndroidFleetUpdate.verify(ticket, "2.0.0", publisher.getPublic()));
        ticket.put("size", 6);
        assertThrows(SecurityException.class, () -> AndroidFleetUpdate.verify(ticket, "1.0.55", publisher.getPublic()));
        ticket.put("platform", "win-x64");
        assertThrows(SecurityException.class, () -> AndroidFleetUpdate.verify(ticket, "1.0.55", publisher.getPublic()));
    }
}
