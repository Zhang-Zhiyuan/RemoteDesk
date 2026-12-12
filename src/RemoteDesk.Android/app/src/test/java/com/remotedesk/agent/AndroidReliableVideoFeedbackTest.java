package com.remotedesk.agent;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertThrows;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.Arrays;
import org.junit.Test;

public final class AndroidReliableVideoFeedbackTest {
    private static final byte[] IDR = {0, 0, 1, 0x65, 0x11};

    // Linux encode_video_frame: <q + <iiiidd, followed by the H.264 access unit.
    private static byte[] frame(long sequence, int flags) {
        return ByteBuffer.allocate(40 + IDR.length).order(ByteOrder.LITTLE_ENDIAN)
            .putLong(sequence).putInt(2).putInt(64).putInt(48).putInt(flags)
            .putDouble(1.25).putDouble(2.5).put(IDR).array();
    }

    @Test public void highCapabilityBitSurvivesBothControlMessages() throws IOException {
        int capabilities = RemoteDeskProtocol.CAPABILITY_RELIABLE_VIDEO_FEEDBACK | 1;
        byte[] viewer = RemoteDeskTransport.encodeViewerCapabilities(capabilities);
        assertArrayEquals(new byte[] {20, 1, 0, 0, (byte) 0x80}, viewer);
        assertEquals(capabilities, RemoteDeskTransport.decodeControl(viewer).capabilities);
        assertEquals(capabilities, RemoteDeskTransport.decodeControl(
            RemoteDeskTransport.encodeDeviceInfo("test", capabilities)).capabilities);
    }

    @Test public void encryptedRecordsMatchWireTypesAndExactReceiptLayout() throws Exception {
        assertEquals(14, RemoteDeskProtocol.MESSAGE_TRACKED_VIDEO_FRAME);
        assertEquals(15, RemoteDeskProtocol.MESSAGE_RELIABLE_VIDEO_FEEDBACK);
        byte[] key = new byte[32];
        RemoteDeskTransport.SecureSession writer = new RemoteDeskTransport.SecureSession(key, key);
        RemoteDeskTransport.SecureSession reader = new RemoteDeskTransport.SecureSession(key, key);
        ByteArrayOutputStream wire = new ByteArrayOutputStream();
        RemoteDeskTransport.writeMessage(wire, 14, frame(1, 3), writer, new Object());
        assertEquals(70, wire.size());
        RemoteDeskTransport.ProtocolMessage message = RemoteDeskTransport.readMessage(
            new ByteArrayInputStream(wire.toByteArray()), reader);
        assertEquals(14, message.messageType);
        AndroidReliableVideoFeedback feedback = new AndroidReliableVideoFeedback();
        RemoteDeskTransport.FrameMessage decoded = feedback.decode(message.payload);
        assertEquals(64, decoded.width);
        assertEquals(48, decoded.height);
        assertEquals(3, decoded.flags);
        assertEquals(2, decoded.encoding);
        assertEquals(1.25, decoded.captureMillis, 0);
        assertEquals(2.5, decoded.encodeMillis, 0);
        assertArrayEquals(IDR, decoded.encodedBytes);
        wire.reset();
        RemoteDeskTransport.writeMessage(wire, 15, feedback.receipt(), writer, new Object());
        message = RemoteDeskTransport.readMessage(new ByteArrayInputStream(wire.toByteArray()), reader);
        assertEquals(15, message.messageType);
        assertArrayEquals(new byte[] {
            'R','V','F','1', 0,0,0,0, 1,0,0,0,0,0,0,0,
            70,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0
        }, message.payload);
        assertThrows(IOException.class, () ->
            RemoteDeskTransport.writeMessage(wire, 15, new byte[33], writer, new Object()));
    }

    @Test public void onlyTrackedRecordsCountAndCoalescedReceiptsAreIndependent() throws IOException {
        AndroidReliableVideoFeedback feedback = new AndroidReliableVideoFeedback();
        feedback.decode(frame(1, 1)); // A Windows keyframe need not carry the codec-config flag.
        byte[] first = feedback.receipt();
        first[24] = 17;
        assertEquals(0, feedback.receipt()[24]);
        byte[] delta = frame(0, 0);
        assertArrayEquals(IDR, RemoteDeskTransport.decodeVideoFrame(
            Arrays.copyOfRange(delta, 8, delta.length)).encodedBytes);
        byte[] second = Arrays.copyOf(frame(2, 3), 1536);
        feedback.decode(second);
        ByteBuffer latest = ByteBuffer.wrap(feedback.receipt()).order(ByteOrder.LITTLE_ENDIAN);
        assertEquals(2, latest.getLong(8));
        assertEquals(70L + 1536L + 25L, latest.getLong(16));
        assertEquals(0, latest.getInt(24));
        assertEquals(17, first[24]);
        assertEquals(1, first[8]);
    }

    @Test public void requiresContiguousPositiveSequencePerConnection() throws IOException {
        AndroidReliableVideoFeedback owner = new AndroidReliableVideoFeedback();
        assertThrows(IllegalStateException.class, owner::receipt);
        for (long sequence : new long[]{0, -1, 2, 0x100000001L, Long.MAX_VALUE}) {
            assertThrows(IOException.class, () -> owner.decode(frame(sequence, 1)));
        }
        owner.decode(frame(1, 1));
        assertThrows(IOException.class, () -> owner.decode(frame(1, 1)));
        assertThrows(IOException.class, () -> owner.decode(frame(3, 1)));
        AndroidReliableVideoFeedback next = new AndroidReliableVideoFeedback();
        assertThrows(IOException.class, () -> next.decode(frame(2, 1)));
        next.decode(frame(1, 1));
        assertArrayEquals(owner.receipt(), next.receipt());
    }

    @Test public void malformedVideoCannotAdvanceOrPoisonCumulativeCredit() throws IOException {
        AndroidReliableVideoFeedback feedback = new AndroidReliableVideoFeedback();
        feedback.decode(frame(1, 1));
        byte[] before = feedback.receipt();
        byte[] jpeg = frame(2, 1);
        jpeg[8] = 1;
        byte[] noWidth = frame(2, 1);
        noWidth[12] = 0;
        for (byte[] malformed : new byte[][] {
            null, new byte[7], Arrays.copyOf(frame(2, 1), 39), Arrays.copyOf(frame(2, 1), 40),
            jpeg, noWidth, frame(2, 0), frame(2, 2), frame(2, 5)
        }) {
            assertThrows(IOException.class, () -> feedback.decode(malformed));
            assertArrayEquals(before, feedback.receipt());
        }
        feedback.decode(frame(2, 3));
        assertEquals(140L, ByteBuffer.wrap(feedback.receipt()).order(ByteOrder.LITTLE_ENDIAN).getLong(16));
    }
}
