package com.remotedesk.agent;

import org.junit.Test;
import static org.junit.Assert.*;
import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;

public class AndroidFileSenderTest {
    private static final int CAPS = RemoteDeskProtocol.CAPABILITY_FILE_CHECKSUM |
        RemoteDeskProtocol.CAPABILITY_FILE_TRANSFER_CANCEL | RemoteDeskProtocol.CAPABILITY_FILE_TRANSFER_RECEIPT;

    @Test public void waitsForSaveAndIgnoresWrongFileReceipt() throws Exception {
        AndroidFileSender sender = new AndroidFileSender();
        var executor = Executors.newSingleThreadExecutor();
        CountDownLatch completed = new CountDownLatch(1);
        List<RemoteDeskTransport.ControlMessage> messages = new ArrayList<>();
        byte[] data = "中文😀\r\n".getBytes(java.nio.charset.StandardCharsets.UTF_8);
        try {
            var task = executor.submit(() -> sender.send(new ByteArrayInputStream(data), "中文.txt", data.length, CAPS, payload -> {
                var message = RemoteDeskTransport.decodeControl(payload); messages.add(message);
                if (message.kind == RemoteDeskProtocol.CONTROL_FILE_TRANSFER_COMPLETE) completed.countDown();
            }, () -> true, text -> {}));
            assertTrue(completed.await(2, TimeUnit.SECONDS));
            sender.receive(RemoteDeskTransport.decodeControl(RemoteDeskTransport.encodeFileTransferReceipt("wrong", true, "wrong")));
            assertFalse(task.isDone());
            sender.receive(RemoteDeskTransport.decodeControl(RemoteDeskTransport.encodeFileTransferReceipt(sender.transferId, true, "已保存😀")));
            assertEquals("已保存😀", task.get(2, TimeUnit.SECONDS));
            assertTrue(messages.stream().anyMatch(m -> m.kind == RemoteDeskProtocol.CONTROL_FILE_TRANSFER_CHECKSUM));
        } finally { executor.shutdownNow(); }
    }

    @Test public void rejectedSaveTimeoutCancelAndTruncatedInputsFail() throws Exception {
        for (String scenario : new String[] { "rejected", "timeout", "cancel", "short", "grown", "disconnect" }) {
            AndroidFileSender sender = new AndroidFileSender(); sender.receiptTimeoutMillis = 1;
            List<Integer> sent = new ArrayList<>();
            try {
                sender.send(new ByteArrayInputStream(new byte[] {1}), "test.bin", scenario.equals("short") ? 2 : scenario.equals("grown") ? 0 : 1, CAPS,
                    payload -> {
                        var message = RemoteDeskTransport.decodeControl(payload); sent.add(message.kind);
                        if (message.kind == RemoteDeskProtocol.CONTROL_FILE_TRANSFER_START) {
                            if (scenario.equals("cancel")) sender.cancel();
                            if (scenario.equals("rejected")) sender.receive(RemoteDeskTransport.decodeControl(
                                RemoteDeskTransport.encodeFileTransferReceipt(sender.transferId, false, "disk full")));
                        }
                    }, () -> !scenario.equals("disconnect"), ignored -> {});
                fail(scenario);
            } catch (IOException expected) {
                assertEquals(scenario, !scenario.equals("disconnect") && !scenario.equals("timeout"),
                    sent.contains(RemoteDeskProtocol.CONTROL_FILE_TRANSFER_CANCEL));
                if (scenario.equals("timeout")) assertEquals(AndroidFileSender.Failure.UNCONFIRMED, sender.failure());
                if (scenario.equals("short") || scenario.equals("grown")) assertFalse(sent.contains(RemoteDeskProtocol.CONTROL_FILE_TRANSFER_COMPLETE));
            }
        }
    }

    @Test public void receiptAfterCompleteWinsOverConcurrentCancelForSuccessAndRejection() throws Exception {
        for (boolean saved : new boolean[] { true, false }) {
            AndroidFileSender sender = new AndroidFileSender();
            List<Integer> writes = new ArrayList<>();
            String receipt = saved ? "已保存" : "磁盘已满";
            try {
                String result = sender.send(new ByteArrayInputStream(new byte[0]), "test.bin", 0, CAPS,
                    sender.withCancellationFence(new Object(), payload -> {
                        int kind = payload[0] & 255;
                        writes.add(kind);
                        if (kind == RemoteDeskProtocol.CONTROL_FILE_TRANSFER_COMPLETE) {
                            sender.receive(RemoteDeskTransport.decodeControl(
                                RemoteDeskTransport.encodeFileTransferReceipt(sender.transferId, saved, receipt)));
                            sender.cancel();
                        }
                    }), () -> true, ignored -> {});
                assertTrue(saved);
                assertEquals(receipt, result);
            } catch (IOException rejection) {
                assertFalse(saved);
                assertEquals(receipt, rejection.getMessage());
                assertEquals(AndroidFileSender.Failure.OTHER, sender.failure());
            }
            assertFalse(writes.contains(RemoteDeskProtocol.CONTROL_FILE_TRANSFER_CANCEL));
        }
    }

    @Test public void legacyPeerGetsExplicitUnconfirmedResultAndEmptyFileWorks() throws Exception {
        AndroidFileSender sender = new AndroidFileSender();
        String result = sender.send(new ByteArrayInputStream(new byte[0]), "empty.txt", 0, 0, ignored -> {}, () -> true, ignored -> {});
        assertTrue(result.contains("旧版")); assertTrue(result.contains("确认是否保存"));
    }

    @Test public void publicationKeepsReceiptIdAcrossAsyncQueue() throws Exception {
        CountDownLatch done = new CountDownLatch(1);
        List<String> ids = new ArrayList<>();
        try (AndroidFileCompletionCoordinator worker = new AndroidFileCompletionCoordinator(1, new AndroidFileCompletionCoordinator.Owner() {
            public boolean isCurrent(long generation) { return true; }
            public void publish(long generation, String message, Throwable failure) { fail("lost transfer id"); }
            public void publishTransfer(long generation, String id, String message, Throwable failure) {
                ids.add(id); done.countDown();
            }
        })) {
            assertTrue(worker.offer("file-id", cancel -> "saved", () -> {}));
            assertTrue(done.await(2, TimeUnit.SECONDS)); assertEquals("file-id", ids.get(0));
        }
    }

    @Test public void cancelledFramesWaitingForWriteLockNeverStartOrCommitButCleanupIsAllowed() throws Exception {
        var executor = Executors.newSingleThreadExecutor();
        try {
            for (int kind : new int[] { RemoteDeskProtocol.CONTROL_FILE_TRANSFER_START,
                    RemoteDeskProtocol.CONTROL_FILE_TRANSFER_CHUNK, RemoteDeskProtocol.CONTROL_FILE_TRANSFER_COMPLETE }) {
                AndroidFileSender sender = new AndroidFileSender();
                Object lock = new Object();
                List<Integer> writes = new ArrayList<>();
                AndroidFileSender.Writer guarded = sender.withCancellationFence(lock, payload -> writes.add(payload[0] & 255));
                CountDownLatch waiting = new CountDownLatch(1);
                java.util.concurrent.Future<?> queued;
                synchronized (lock) {
                    queued = executor.submit(() -> { waiting.countDown(); guarded.write(new byte[] {(byte)kind}); return null; });
                    assertTrue(waiting.await(1, TimeUnit.SECONDS));
                    sender.cancel();
                }
                try { queued.get(1, TimeUnit.SECONDS); fail("queued frame sent after cancellation: " + kind); }
                catch (java.util.concurrent.ExecutionException expected) { assertTrue(expected.getCause() instanceof java.io.InterruptedIOException); }
                assertTrue(writes.isEmpty());
                guarded.write(new byte[] {RemoteDeskProtocol.CONTROL_FILE_TRANSFER_CANCEL});
                assertEquals(java.util.Collections.singletonList((int)RemoteDeskProtocol.CONTROL_FILE_TRANSFER_CANCEL), writes);
            }
        } finally { executor.shutdownNow(); }
    }

    @Test public void legacyCancelBeforeStartDoesNotSendANewFile() throws Exception {
        AndroidFileSender sender = new AndroidFileSender();
        List<Integer> writes = new ArrayList<>();
        sender.cancelBeforeStart();
        try {
            sender.send(new ByteArrayInputStream(new byte[0]), "not-started", 0, 0,
                sender.withCancellationFence(new Object(), payload -> writes.add(payload[0] & 255)), () -> true, ignored -> {});
            fail("legacy cancellation should not start a file still waiting for its first write");
        } catch (java.io.InterruptedIOException expected) { assertTrue(writes.isEmpty()); }
    }
}
