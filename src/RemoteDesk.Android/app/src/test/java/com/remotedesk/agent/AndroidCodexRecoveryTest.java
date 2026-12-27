package com.remotedesk.agent;

import static org.junit.Assert.*;
import org.junit.Test;

public final class AndroidCodexRecoveryTest {
    @Test public void retryTransientTransportOnlyAndStopOnLoginOrTrustFailures() {
        assertTrue(AndroidSshConnection.networkFailure(new java.net.ConnectException()));
        assertTrue(AndroidSshConnection.networkFailure(new java.net.SocketTimeoutException()));
        assertTrue(AndroidSshConnection.networkFailure(new java.io.EOFException()));
        assertFalse(AndroidSshConnection.networkFailure(new javax.net.ssl.SSLHandshakeException("pin")));
        assertFalse(AndroidSshConnection.networkFailure(new com.jcraft.jsch.JSchException("Auth fail")));
        assertFalse(AndroidSshConnection.networkFailure(new java.io.IOException("SSH device refused")));
    }

    @Test public void reconnectRequiresAConfirmedSessionAndStopsAfterFourTries() {
        try (var state = new AndroidCodexRecovery(new byte[0], null)) {
            assertEquals(-1, state.nextDelay(0));
            state.initialized(1);
            assertEquals(1000, state.nextDelay(40));
            assertEquals(3000, state.nextDelay(2000));
            state.initialized(6000);
            assertEquals(8000, state.nextDelay(6800));
            assertEquals(15000, state.nextDelay(17000));
            assertEquals(-1, state.nextDelay(90000));
            assertEquals(state.limit(), state.attempts());
            state.initialized(100000);
            assertEquals(1000, state.nextDelay(160000));
            assertEquals(1, state.attempts());
        }
    }

    @Test public void everyConnectionGetsItsOwnLoginBuffersAndCloseIsFinal() {
        byte[] password = {8}, identity = {9};
        var state = new AndroidCodexRecovery(password, identity);
        password[0] = identity[0] = 0;
        state.password()[0] = state.privateKey()[0] = 0;
        assertArrayEquals(new byte[]{8}, state.password());
        assertArrayEquals(new byte[]{9}, state.privateKey());
        state.close();
        state.initialized(1);
        assertEquals(-1, state.nextDelay(2));
        assertThrows(IllegalStateException.class, state::password);
        assertThrows(IllegalStateException.class, state::privateKey);
    }
}
