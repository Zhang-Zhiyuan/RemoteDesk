package com.remotedesk.agent;

import java.util.concurrent.CountDownLatch;

// One request per physical connection: legacy peers do not echo request IDs.
final class AndroidViewerClipboard {
    static final long TIMEOUT_MILLIS = 8000;
    static final long RELAY_TIMEOUT_MILLIS = 30000;
    private Request pending;
    private Object latestToken;

    synchronized Request begin(boolean read, long localRevision, long nowMillis) {
        return begin(read, localRevision, nowMillis, false);
    }

    synchronized Request begin(boolean read, long localRevision, long nowMillis, boolean slowRelayReply) {
        if (pending != null) return null;
        pending = new Request(read, localRevision,
            nowMillis + (slowRelayReply ? RELAY_TIMEOUT_MILLIS : TIMEOUT_MILLIS));
        latestToken = pending.token;
        return pending;
    }

    synchronized boolean receive(boolean textReply, boolean success, String text, long nowMillis) {
        Request request = pending;
        if (request == null || request.completed.getCount() == 0 ||
            (textReply && !request.read) || (!textReply && request.read && success)) return false;
        request.success = success;
        if (!success) request.failureReason = text;
        else if (request.read) request.text = text == null ? "" : text;
        request.completed.countDown();
        if (nowMillis >= request.deadlineMillis) pending = null;
        return true;
    }

    synchronized void finish(Request request, boolean sent) {
        // Do not assign a late response to a subsequent operation after timeout.
        if (pending == request && (!sent || request.completed.getCount() == 0)) pending = null;
    }

    synchronized boolean maySend(Request request, long localRevision, long nowMillis, boolean foreground) {
        return foreground && pending == request && request.completed.getCount() != 0 &&
            canApply(request, localRevision, nowMillis);
    }

    synchronized boolean canApply(Request request, long localRevision, long nowMillis) {
        return latestToken == request.token && request.localRevision == localRevision && nowMillis < request.deadlineMillis;
    }

    static final class Request {
        final Object token = new Object();
        final boolean read;
        final long localRevision, deadlineMillis;
        final CountDownLatch completed = new CountDownLatch(1);
        volatile boolean success;
        volatile String text = "";
        private volatile String failureReason;
        String resultError(long nowMillis) {
            if (nowMillis >= deadlineMillis || completed.getCount() != 0)
                return "等待远端剪贴板超时，未覆盖手机内容或触发粘贴。可重新连接后重试。";
            if (success) return null;
            return failureReason == null || failureReason.isEmpty() ? "远端未确认剪贴板操作，请重试。" : failureReason;
        }
        Request(boolean read, long revision, long deadline) {
            this.read = read; localRevision = revision; deadlineMillis = deadline;
        }
    }
}
