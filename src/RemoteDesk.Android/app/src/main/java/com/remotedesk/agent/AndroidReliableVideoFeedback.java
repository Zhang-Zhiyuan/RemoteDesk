package com.remotedesk.agent;

import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/** Cumulative tracker for one authenticated TCP connection, including screen and codec changes. */
final class AndroidReliableVideoFeedback {
    static final int SEQUENCE_BYTES = Long.BYTES;
    static final int RECEIPT_BYTES = 32;
    private static final int MAGIC = 0x31465652; // RVF1, little-endian.
    private long sequence;
    private long wireBytes;

    synchronized RemoteDeskTransport.FrameMessage decode(byte[] payload) throws IOException {
        if (payload == null || payload.length < SEQUENCE_BYTES) {
            throw new IOException("Missing tracked video sequence.");
        }
        long next = RemoteDeskTransport.readInt64LittleEndian(payload, 0);
        if (next <= 0 || next != sequence + 1) {
            throw new IOException("Non-contiguous tracked video sequence.");
        }
        long recordBytes = (long) payload.length + RemoteDeskTransport.ENCRYPTED_RECORD_OVERHEAD;
        if (recordBytes > Long.MAX_VALUE - wireBytes) {
            throw new IOException("Tracked video byte count overflow.");
        }
        RemoteDeskTransport.FrameMessage frame = RemoteDeskTransport.decodeVideoFrame(payload, true);
        sequence = next;
        wireBytes += recordBytes;
        return frame;
    }

    /** A fresh snapshot. The sender can fill in its delay at byte 24 without changing later receipts. */
    synchronized byte[] receipt() {
        if (sequence == 0) throw new IllegalStateException("No tracked video frame received.");
        return ByteBuffer.allocate(RECEIPT_BYTES).order(ByteOrder.LITTLE_ENDIAN)
            .putInt(MAGIC).putInt(0).putLong(sequence).putLong(wireBytes).putInt(0).putInt(0).array();
    }
}
