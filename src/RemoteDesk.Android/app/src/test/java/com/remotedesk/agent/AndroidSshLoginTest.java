package com.remotedesk.agent;

import static com.remotedesk.agent.AndroidSshLogin.Issue;
import static com.remotedesk.agent.AndroidSshLogin.validate;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.nio.charset.StandardCharsets;
import org.junit.Test;

public final class AndroidSshLoginTest {
    @Test public void selectedWslOverridesParentOperatingSystem() {
        assertEquals(AndroidSshLogin.WSL, AndroidSshLogin.target("Windows", true));
        assertEquals(AndroidSshLogin.WSL, AndroidSshLogin.target(null, true));
        assertEquals(AndroidSshLogin.WINDOWS, AndroidSshLogin.target("windows", false));
        assertEquals(AndroidSshLogin.LINUX, AndroidSshLogin.target("Linux", false));
        assertEquals(AndroidSshLogin.SYSTEM, AndroidSshLogin.target(null, false));
        assertEquals(AndroidSshLogin.SYSTEM, AndroidSshLogin.target("unknown", false));
    }

    @Test public void deviceKeyIsNotAnSshPasswordOnEitherRoute() {
        assertEquals(Issue.PASSWORD, validate("test", 0, false, false, 0));
        assertEquals(Issue.PASSWORD, validate("test", 0, false, true, 12));
        assertEquals(Issue.NONE, validate("test", 8, false, true, 12));
        assertEquals(Issue.NONE, validate("test", 8, false, false, 0));
    }

    @Test public void keyAuthenticationStillRequiresTheAccountAndRelayDeviceKey() {
        assertEquals(Issue.USERNAME, validate("", 0, true, true, 1));
        assertEquals(Issue.USERNAME, validate("   ", 10, true, false, 0));
        assertEquals(Issue.DEVICE_KEY, validate("test", 0, true, true, 0));
        assertEquals(Issue.NONE, validate("test", 0, true, true, 10));
        assertEquals(Issue.NONE, validate("test", 0, true, false, 0));
        assertEquals(Issue.NONE, validate("test", 11, true, false, 0));
    }

    @Test public void accountAndCredentialLimitsApplyBeforeConnecting() {
        assertEquals(Issue.USERNAME, validate("a\r\nb", 8, false, false, 0));
        assertEquals(Issue.USERNAME, validate("a".repeat(129), 8, false, false, 0));
        assertEquals(Issue.DEVICE_KEY, validate("test", 8, false, true, 4097));
        assertEquals(Issue.CREDENTIAL_LENGTH, validate("test", 4097, true, false, 0));
        assertEquals(Issue.NONE, validate("a".repeat(128), 4096, false, true, 4096));
    }

    @Test public void publicDocumentsAreDistinguishedWithoutPersistingKeyMaterial() {
        for (String header : new String[] {"ssh-ed25519 ", "  ssh-rsa ", "ecdsa-sha2-nistp256 ",
                "sk-ssh-ed25519@openssh.com ", "-----BEGIN PUBLIC KEY-----",
                "---- BEGIN SSH2 PUBLIC KEY ----", "-----BEGIN RSA PUBLIC KEY-----"}) {
            assertTrue(AndroidSshProtocol.isPublicKeyDocument(header.getBytes(StandardCharsets.US_ASCII)));
        }
        for (String header : new String[] {"", "ssh", "-----BEGIN OPENSSH PRIVATE KEY-----",
                "-----BEGIN ENCRYPTED PRIVATE KEY-----", "-----BEGIN RSA PRIVATE KEY-----"}) {
            assertFalse(AndroidSshProtocol.isPublicKeyDocument(header.getBytes(StandardCharsets.US_ASCII)));
        }
    }
}
