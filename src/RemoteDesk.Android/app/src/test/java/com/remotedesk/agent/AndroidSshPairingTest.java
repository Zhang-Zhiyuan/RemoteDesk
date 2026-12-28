package com.remotedesk.agent;

import com.jcraft.jsch.JSch;
import com.jcraft.jsch.KeyPair;
import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.KeyPairGenerator;
import java.security.spec.ECGenParameterSpec;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;
import org.json.JSONObject;
import org.json.JSONTokener;
import org.junit.Test;
import static org.junit.Assert.*;

public class AndroidSshPairingTest {
    private static final String ID = "11111111-1111-4111-8111-111111111111";
    private static final String PUB = "ecdsa-sha2-nistp256 testFixture";

    @Test public void phoneKeySignsAnOpenSshChallengeWithoutExportingTheSigningKey() throws Exception {
        KeyPairGenerator gen = KeyPairGenerator.getInstance("EC");
        gen.initialize(new ECGenParameterSpec("secp256r1"));
        AndroidSshIdentity identity = new AndroidSshIdentity(gen.generateKeyPair());
        KeyPair pub = KeyPair.load(new JSch(), null, (identity.publicLine() + "\n").getBytes(StandardCharsets.US_ASCII));
        try {
            byte[] data = "isolated signing test".getBytes(StandardCharsets.US_ASCII);
            assertArrayEquals(identity.getPublicKeyBlob(), pub.getPublicKeyBlob());
            for (int i = 0; i < 10; i++) {
                byte[] signature = identity.getSignature(data);
                var verifier = pub.getVerifier();
                verifier.update(data);
                assertTrue(verifier.verify(signature));
            }
            identity.clear();
            assertNull(identity.getSignature(data));
        } finally { pub.dispose(); }
    }

    @Test public void scopesKeepDistinctDevicesSystemsAndAccountsSeparate() {
        var desk = new AndroidDirectSshTarget("Example.TEST", 56565);
        String windows = AndroidSshPairing.scope(null, desk, ID);
        assertNotEquals(windows, AndroidSshPairing.scope(null, new AndroidDirectSshTarget("example.test", 56566), ID));
        assertNotEquals(windows, AndroidSshPairing.scope(null, desk, ""));
        var route = new AndroidRelay.Options("example.test",56567,"a".repeat(40),"AB".repeat(32),ID,false);
        assertNotEquals(windows, AndroidSshPairing.scope(route,null,ID));
        assertNotEquals(AndroidSshPairing.scope(route,null,ID),
            AndroidSshPairing.scope(route.target("22222222-2222-4222-8222-222222222222"),null,ID));
        String linux = AndroidSshPairing.unixScope(AndroidSshLogin.LINUX, desk.alias());
        assertNotEquals(linux, AndroidSshPairing.unixScope(AndroidSshLogin.WSL, desk.alias()));
        assertNotEquals(AndroidSshPairing.signer(linux,"a"), AndroidSshPairing.signer(linux,"b"));
        assertNotEquals(windows, AndroidSshPairing.signer(linux,"a"));
        assertEquals(windows, AndroidSshPairing.signer(windows,"a"));
    }

    @Test public void directDiscoveryCanFillOrOmitIdOnlyForOneMatchingAddress() {
        var desk = new AndroidDirectSshTarget("Example.TEST", 56565);
        String known = AndroidSshPairing.scope(null, desk, ID);
        String manual = AndroidSshPairing.scope(null, desk, "");
        String another = manual + "22222222-2222-4222-8222-222222222222";
        String differentPort = AndroidSshPairing.scope(null, new AndroidDirectSshTarget("example.test", 56566), ID);
        assertEquals(known, AndroidSshPairing.directCandidate(desk, "", java.util.Set.of(known, differentPort)));
        assertEquals(manual, AndroidSshPairing.directCandidate(desk, ID, java.util.Set.of(manual)));
        assertNull(AndroidSshPairing.directCandidate(desk, ID, java.util.Set.of(another)));
        assertNull(AndroidSshPairing.directCandidate(desk, "", java.util.Set.of(known, another)));
        assertNull(AndroidSshPairing.directCandidate(desk, ID, java.util.Set.of(another, manual)));
        assertNull(AndroidSshPairing.directCandidate(desk, ID, java.util.Set.of(manual, known)));
        assertNull(AndroidSshPairing.directCandidate(desk, "", java.util.Set.of(differentPort, "windows/relay")));
    }

    @Test public void lostOrReplacedPhoneKeyDoesNotAuthenticateFromSavedMetadata() throws Exception {
        byte[] current = { 1, 2, 3 };
        String expected = AndroidSshProtocol.fingerprint(current);
        AndroidSshPairing.checkPhoneKey(expected, current);
        assertThrows(AndroidSshPairing.MissingIdentity.class, () ->
            AndroidSshPairing.checkPhoneKey(expected, new byte[]{3, 2, 1}));
        assertThrows(AndroidSshPairing.MissingIdentity.class, () -> AndroidSshPairing.checkPhoneKey(null, current));
        assertThrows(AndroidSshPairing.MissingIdentity.class, () -> AndroidSshPairing.checkPhoneKey("", current));
    }

    @Test public void pairOnlyHandshakeHasNoDesktopFallback() throws Exception {
        byte[] greeting = new byte[37];
        System.arraycopy("RDK1".getBytes(StandardCharsets.US_ASCII),0,greeting,0,4);
        var output = new ByteArrayOutputStream();
        assertThrows(SecurityException.class, () -> RemoteDeskTransport.authenticateSshPairing(
            new ByteArrayInputStream(greeting),output,"fixture"));
        assertEquals("PAIR",new String(output.toByteArray(),0,4,StandardCharsets.US_ASCII));
        assertEquals(36,output.size());
    }

    private static final class Exchange {
        final byte[] a = new byte[32], b = new byte[32];
        final RemoteDeskTransport.SecureSession peer, client;
        final ByteArrayOutputStream sent = new ByteArrayOutputStream(), received = new ByteArrayOutputStream();
        final AtomicReference<String> code = new AtomicReference<>();
        Exchange() {
            a[0] = 1; b[0] = 2;
            peer = new RemoteDeskTransport.SecureSession(a,b);
            client = new RemoteDeskTransport.SecureSession(b,a);
        }
        Exchange reply(String json) throws Exception {
            RemoteDeskTransport.writeMessage(received,RemoteDeskProtocol.MESSAGE_CONTROL,
                json.getBytes(StandardCharsets.UTF_8),peer,peer);
            return this;
        }
        AndroidSshPairing.Profile run(AndroidSshPairing.Check active) throws Exception {
            return AndroidSshPairing.exchange(new ByteArrayInputStream(received.toByteArray()),
                sent,client,ID,"Android-QA",PUB,code::set,active);
        }
        String read(ByteArrayInputStream input) throws Exception {
            return new String(RemoteDeskTransport.readPairingMessage(input,peer).payload, StandardCharsets.UTF_8);
        }
    }

    @Test public void onlyTheHostApprovedLoginAndPortAreUsed() throws Exception {
        Exchange test = new Exchange().reply("{\"Status\":\"reviewed\"}")
            .reply("{\"Status\":\"paired\",\"Username\":\"win-user\",\"Port\":2203}");
        var profile = test.run(() -> {});
        assertEquals("win-user", profile.user);
        assertEquals(2203, profile.port);
        var sent = new ByteArrayInputStream(test.sent.toByteArray());
        JSONObject offer = new JSONObject(test.read(sent));
        assertEquals(5,offer.length());
        assertTrue(offer.getBoolean("WaitForClose"));
        assertEquals(ID,offer.getString("DeviceId"));
        assertEquals(PUB,offer.getString("PublicKey"));
        String nonce = offer.getString("Nonce");
        assertTrue(nonce.matches("[A-F0-9]{32}"));
        assertEquals(AndroidSshPairing.code(PUB,nonce),test.code.get());
        assertEquals(nonce,new JSONTokener(test.read(sent)).nextValue());
        assertEquals(0,sent.available());
        assertEquals(0,new Exchange().reply("{\"Status\":\"reviewed\"}")
            .reply("{\"Status\":\"paired\",\"Username\":\"demo\",\"Port\":null}").run(()->{}).port);
    }

    @Test public void canceledReviewCannotSendAnAcknowledgement() throws Exception {
        Exchange test = new Exchange().reply("{\"Status\":\"reviewed\"}");
        AtomicInteger checks = new AtomicInteger();
        assertThrows(IOException.class,() -> test.run(() -> { if (checks.incrementAndGet() == 2) throw new IOException(); }));
        assertEquals(2,checks.get());
        var sent = new ByteArrayInputStream(test.sent.toByteArray());
        assertTrue(new JSONObject(test.read(sent)).has("Nonce"));
        assertEquals(0,sent.available());
    }

    @Test public void rejectUnreviewedOrMalformedResponses() throws Exception {
        for (String status : new String[]{"paired","wrong-device","busy","disabled","declined","failed","unknown"}) {
            Exchange test = new Exchange().reply("{\"Status\":\""+status+"\",\"Username\":\"demo\",\"Port\":22}");
            assertThrows(IOException.class,() -> test.run(()->{}));
            var sent = new ByteArrayInputStream(test.sent.toByteArray());
            test.read(sent);
            assertEquals(0,sent.available());
        }
        for (String field : new String[]{"\"Port\":-1","\"Port\":65536","\"Port\":\"22\"","\"Port\":0",
            "\"Username\":\"-option\"","\"Username\":\"abc\\nfoo\"","\"Username\":123"}) {
            JSONObject result = new JSONObject("{"+field+"}").put("Status","paired");
            if (!result.has("Username")) result.put("Username","demo");
            Exchange test = new Exchange().reply("{\"Status\":\"reviewed\"}").reply(result.toString());
            assertThrows(IOException.class,() -> test.run(()->{}));
        }
    }

    @Test public void oversizedPairingResponseRejectedBeforeAllocation() {
        var test = new Exchange();
        assertThrows(IOException.class,() -> RemoteDeskTransport.readPairingMessage(
            new ByteArrayInputStream(new byte[]{1,96,0,0}),test.client));
    }
}
