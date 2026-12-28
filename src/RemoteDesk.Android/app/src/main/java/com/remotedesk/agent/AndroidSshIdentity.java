package com.remotedesk.agent;

import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import com.jcraft.jsch.Identity;
import java.io.IOException;
import java.math.BigInteger;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.KeyPair;
import java.security.KeyPairGenerator;
import java.security.KeyStore;
import java.security.MessageDigest;
import java.security.PrivateKey;
import java.security.Signature;
import java.security.interfaces.ECPublicKey;
import java.security.spec.ECGenParameterSpec;
import java.util.Base64;
import org.bouncycastle.crypto.signers.StandardDSAEncoding;
import org.bouncycastle.util.BigIntegers;

/** A signing handle for a single RemoteDesk target. No private key bytes leave AndroidKeyStore. */
final class AndroidSshIdentity implements Identity {
    private static final String ALGORITHM = "ecdsa-sha2-nistp256";
    private static final byte[] TYPE = ALGORITHM.getBytes(StandardCharsets.US_ASCII);
    private final byte[] publicBlob;
    private final BigInteger order;
    private volatile PrivateKey signer;

    static synchronized AndroidSshIdentity load(String scope, boolean create) throws IOException {
        try {
            byte[] digest = MessageDigest.getInstance("SHA-256").digest(scope.getBytes(StandardCharsets.UTF_8));
            String alias = "RemoteDesk.Ssh." + Base64.getUrlEncoder().withoutPadding().encodeToString(digest);
            KeyStore store = KeyStore.getInstance("AndroidKeyStore");
            store.load(null);
            if (store.containsAlias(alias)) {
                KeyStore.PrivateKeyEntry entry = (KeyStore.PrivateKeyEntry)store.getEntry(alias, null);
                return new AndroidSshIdentity(new KeyPair(entry.getCertificate().getPublicKey(), entry.getPrivateKey()));
            }
            if (!create) throw new AndroidSshPairing.MissingIdentity();
            KeyPairGenerator gen = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore");
            gen.initialize(new KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
                .setAlgorithmParameterSpec(new ECGenParameterSpec("secp256r1"))
                .setDigests(KeyProperties.DIGEST_SHA256).build());
            return new AndroidSshIdentity(gen.generateKeyPair());
        } catch (IOException ex) { throw ex; }
        catch (Exception ex) { throw new IOException("无法使用手机系统密钥库，请检查设备或选择手动登录。", ex); }
    }

    AndroidSshIdentity(KeyPair pair) {
        ECPublicKey key = (ECPublicKey)pair.getPublic();
        order = key.getParams().getOrder();
        signer = pair.getPrivate();
        byte[] point = ByteBuffer.allocate(65).put((byte)4)
            .put(BigIntegers.asUnsignedByteArray(32, key.getW().getAffineX()))
            .put(BigIntegers.asUnsignedByteArray(32, key.getW().getAffineY())).array();
        publicBlob = fields(TYPE, "nistp256".getBytes(StandardCharsets.US_ASCII), point);
    }

    private static byte[] fields(byte[]... fields) {
        int size = 0;
        for (byte[] field : fields) size += 4 + field.length;
        ByteBuffer result = ByteBuffer.allocate(size);
        for (byte[] field : fields) result.putInt(field.length).put(field);
        return result.array();
    }

    String publicLine() { return ALGORITHM + " " + Base64.getEncoder().encodeToString(publicBlob); }
    @Override public byte[] getPublicKeyBlob() { return publicBlob.clone(); }
    @Override public byte[] getSignature(byte[] data) {
        PrivateKey handle = signer;
        if (handle == null) return null;
        try {
            Signature sign = Signature.getInstance("SHA256withECDSA");
            sign.initSign(handle);
            sign.update(data);
            // Android returns ASN.1 DER. OpenSSH expects two SSH mpints.
            BigInteger[] parts = StandardDSAEncoding.INSTANCE.decode(order, sign.sign());
            return fields(TYPE, fields(parts[0].toByteArray(), parts[1].toByteArray()));
        } catch (Exception invalidated) { return null; }
    }
    @Override public String getAlgName() { return ALGORITHM; }
    @Override public String getName() { return "RemoteDesk Android"; }
    @Override public boolean isEncrypted() { return false; }
    @Override public boolean setPassphrase(byte[] ignored) { return true; }
    @Override public void clear() { signer = null; }
}
