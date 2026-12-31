package com.remotedesk.agent;

import java.io.IOException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.LinkedHashSet;
import java.util.List;

/** One explicitly confirmed batch; cancellation also fences the next file. */
final class AndroidFileUploadQueue<T> {
    static final int MAX_FILES = 32;
    enum State { WAITING, SENDING, SAVED, SENT_UNCONFIRMED, FAILED, CANCELLED }
    static final class Entry<T> {
        final T source;
        final String name;
        final long bytes;
        State state = State.WAITING;
        String detail = "等待发送";
        Entry(T source, String name, long bytes) { this.source = source; this.name = name; this.bytes = bytes; }
    }
    final List<Entry<T>> entries;
    private boolean cancelled;
    private AndroidFileSender sender;
    private boolean activeCancellationSupported = true;

    AndroidFileUploadQueue(List<Entry<T>> entries) {
        if (entries.isEmpty() || entries.size() > MAX_FILES) throw new IllegalArgumentException("Invalid batch size");
        this.entries = Collections.unmodifiableList(new ArrayList<>(entries));
    }

    static <T> List<T> selection(List<T> selected, T fallback) throws IOException {
        LinkedHashSet<T> unique = new LinkedHashSet<>();
        if (selected != null) for (T source : selected) if (source != null) unique.add(source);
        if (fallback != null) unique.add(fallback);
        if (unique.isEmpty()) throw new IOException("未选择可读取的文件");
        if (unique.size() > MAX_FILES) throw new IOException("每批最多选择 " + MAX_FILES + " 个文件，请分批发送");
        return new ArrayList<>(unique);
    }

    static String fileName(String name) throws IOException {
        if (name == null) throw new IOException("文件未提供名称，请先保存到手机本地");
        String safe = name.replaceAll("[\\\\/\\p{Cntrl}]", "_");
        if (safe.trim().isEmpty() || safe.length() > 240) throw new IOException("文件名为空或过长，请重命名后再发送");
        return safe;
    }

    static void validateSize(String fileName, long bytes) throws IOException {
        if (bytes < 0) throw new IOException(fileName + "：未提供大小，请先下载到手机本地再选择发送");
        if (bytes > AndroidFileSender.MAX_BYTES) throw new IOException(fileName + "：单个文件不能超过 1 GB");
    }

    synchronized AndroidFileSender start(Entry<T> entry) {
        return start(entry, true);
    }

    synchronized AndroidFileSender start(Entry<T> entry, boolean canCancelActive) {
        if (cancelled || sender != null || entry.state != State.WAITING) return null;
        activeCancellationSupported = canCancelActive;
        entry.state = State.SENDING;
        entry.detail = "准备发送";
        sender = new AndroidFileSender();
        return sender;
    }

    synchronized void progress(Entry<T> entry, String detail) { entry.detail = detail; }

    synchronized void finish(Entry<T> entry, boolean success, boolean receipt, String detail) {
        // Cancelling the batch does not determine the outcome of the active file.
        if (success) entry.state = receipt ? State.SAVED : State.SENT_UNCONFIRMED;
        else if (sender.failure() == AndroidFileSender.Failure.UNCONFIRMED) entry.state = State.SENT_UNCONFIRMED;
        else if (sender.failure() == AndroidFileSender.Failure.CANCELLED) entry.state = State.CANCELLED;
        else entry.state = State.FAILED;
        entry.detail = detail;
        sender = null;
    }

    synchronized void cancel() {
        cancelled = true;
        if (sender != null) {
            if (activeCancellationSupported || sender.completionSent()) sender.cancel();
            else sender.cancelBeforeStart();
        }
        for (Entry<T> entry : entries) if (entry.state == State.WAITING) {
            entry.state = State.CANCELLED; entry.detail = "未开始，已取消";
        }
    }

    synchronized boolean cancelled() { return cancelled; }

    synchronized String cancellationStatus() {
        if (sender != null && sender.completionSent())
            return "当前文件已发送，无法撤回。未开始的文件已取消。";
        return sender != null && !activeCancellationSupported
            ? "已取消未开始的文件；远端不支持中止，当前文件将继续完成发送与保存确认。"
            : "正在取消当前文件和剩余队列…";
    }

    synchronized String resultTitle() {
        int stopped = 0;
        boolean unconfirmed = false;
        for (Entry<T> entry : entries) {
            if (entry.state == State.FAILED) return "文件传输有失败项";
            if (entry.state == State.SENT_UNCONFIRMED) unconfirmed = true;
            if (entry.state == State.CANCELLED) stopped++;
        }
        if (unconfirmed) return "已发送，请核实保存位置";
        if (stopped == entries.size()) return "文件任务已取消";
        if (stopped > 0) return "部分文件已取消";
        return "文件传输结果";
    }

    // Keep the active item visible even when the queue is longer than the
    // viewport. Full per-file receipts remain available in the final report.
    synchronized String progressText() {
        if (cancelled && sender != null) return cancellationStatus();
        for (int i = 0; i < entries.size(); i++) {
            Entry<T> entry = entries.get(i);
            if (entry.state != State.SENDING) continue;
            String prefix = "正在发送 " + entry.name + "：";
            String detail = entry.detail.startsWith(prefix) ? entry.detail.substring(prefix.length()) : entry.detail;
            return "第 " + (i + 1) + " / " + entries.size() + " 个文件  ·  " + detail + "\n" + entry.name;
        }
        if (cancelled) return "正在核对已发送的文件…";
        for (Entry<T> entry : entries) if (entry.state == State.WAITING)
            return "准备发送 " + entries.size() + " 个文件…";
        return statusLine();
    }

    synchronized String statusLine() {
        int saved = 0, unconfirmed = 0, failed = 0, stopped = 0;
        for (Entry<T> entry : entries) {
            if (entry.state == State.SAVED) saved++;
            else if (entry.state == State.SENT_UNCONFIRMED) unconfirmed++;
            else if (entry.state == State.FAILED) failed++;
            else if (entry.state == State.CANCELLED) stopped++;
        }
        StringBuilder text = new StringBuilder("共 ").append(entries.size()).append(" 个文件 · 已确认保存 ")
            .append(saved);
        if (unconfirmed > 0) text.append(" · 已发送待核实 ").append(unconfirmed);
        if (failed > 0) text.append(" · 失败 ").append(failed);
        if (stopped > 0) text.append(" · 取消 ").append(stopped);
        return text.toString();
    }

    synchronized String summary() {
        StringBuilder text = new StringBuilder(statusLine());
        if (cancelled && sender != null)
            text.append("\n").append(cancellationStatus());
        for (int i = 0; i < entries.size(); i++) {
            Entry<T> entry = entries.get(i);
            text.append("\n\n").append(i + 1).append(". ").append(entry.name).append("\n").append(entry.detail);
        }
        return text.append("\n\n文件仅保存到接收目录，不会自动粘贴到远端应用。").toString();
    }
}
