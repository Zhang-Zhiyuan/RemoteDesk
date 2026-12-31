using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class RemoteViewerClientTransferTaskTests
{
    private const RemoteDeviceCapabilities Modern = RemoteDeviceCapabilities.InputControl |
        RemoteDeviceCapabilities.ClipboardText | RemoteDeviceCapabilities.FileReceive |
        RemoteDeviceCapabilities.FileSend | RemoteDeviceCapabilities.FileTransferPreview |
        RemoteDeviceCapabilities.FileTransferCancel | RemoteDeviceCapabilities.FileTransferReceipt |
        RemoteDeviceCapabilities.FileDropPaste;

    [Theory]
    [InlineData(1, 2048)]
    [InlineData(5, 8192)]
    [InlineData(20, 32768)]
    public void UploadChunksAdaptToSlowWritesButDoNotGrowOnOneFastSample(int mbps, int expectedBytes)
    {
        const int full = RemoteMessageCodec.RecommendedFileTransferChunkBytes;
        var sizing = new RemoteViewerClient.UploadChunkSizer();
        sizing.Observe(full, TimeSpan.FromMilliseconds(full * 8d / (mbps * 1000)));
        Assert.Equal(expectedBytes, sizing.ChunkBytes);
        for (int bytes = 0; bytes < full; bytes += expectedBytes)
            sizing.Observe(expectedBytes, TimeSpan.Zero);
        Assert.Equal(expectedBytes, sizing.ChunkBytes);
        for (int i = 0; i < 256; i++)
            sizing.Observe(sizing.ChunkBytes, TimeSpan.Zero);
        Assert.Equal(full, sizing.ChunkBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContendedUploadLetsInputAndLatestTimedFeedbackThroughBeforeNextChunk(bool cancel)
    {
        await using var peer = await Peer.StartAsync(Modern | RemoteDeviceCapabilities.ReliableVideoFeedback);
        var wire = new ConcurrentQueue<ProtocolMessage>();
        peer.Received += wire.Enqueue;
        int frames = 0;
        peer.Client.FrameReceived += _ => Interlocked.Increment(ref frames);
        var gate = peer.ClientWriteGate;
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Client.FileTransferStatusReceived += (_, status) =>
        {
            if (status.EndsWith(" 25%", StringComparison.Ordinal)) held.TrySetResult(gate.Wait(0));
        };
        const int full = RemoteMessageCodec.RecommendedFileTransferChunkBytes;
        Task send = peer.Client.SendFileToRemoteAsync(peer.CreateFile("priority.bin", full * 4));
        Assert.True(await held.Task.WaitAsync(peer.Token));
        try
        {
            await peer.SendTrackedFrameAsync(1);
            await peer.WaitUntilAsync(() => Volatile.Read(ref frames) == 1);
            await peer.Client.SendInputAsync(RemoteInputCommand.MouseMove(123, 456));
            await peer.SendTrackedFrameAsync(2);
            await peer.WaitUntilAsync(() => Volatile.Read(ref frames) == 2);
            // Deliberately hold the shared writer for a measurable local ACK delay.
            await Task.Delay(120, peer.Token);
            if (cancel)
            {
                var task = Assert.Single(peer.Client.FileTransferTasks);
                Assert.True(await peer.Client.CancelFileTransferAsync(task.TaskId, task.ConnectionGeneration));
            }
        }
        finally { gate.Release(); }

        if (cancel)
        {
            await Assert.ThrowsAsync<RemoteFileTransferCancelledException>(() => send);
            await peer.WaitControlAsync(RemoteControlKind.FileTransferCancel);
            Assert.DoesNotContain(peer.Controls, item => item.Kind == RemoteControlKind.FileTransferComplete);
        }
        else
        {
            var complete = await peer.WaitControlAsync(RemoteControlKind.FileTransferComplete);
            await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(complete.TransferId!, true, "saved"));
            await send.WaitAsync(peer.Token);
        }
        await peer.WaitUntilAsync(() => peer.Inputs.Count > 0 && wire.Any(m => m.Type == MessageType.ReliableVideoFeedback));
        var relevant = wire.Where(m => m.Type is MessageType.Input or MessageType.ReliableVideoFeedback ||
            m.Type == MessageType.Control && m.PayloadSpan[0] == (byte)RemoteControlKind.FileTransferChunk).ToArray();
        Assert.Equal(MessageType.Control, relevant[0].Type);
        Assert.Contains(relevant[1..3], m => m.Type == MessageType.Input);
        var feedback = Assert.Single(relevant, m => m.Type == MessageType.ReliableVideoFeedback);
        Assert.Contains(feedback, relevant[1..3]);
        var ack = ReliableVideoFeedbackProtocol.DecodeReceipt(feedback.PayloadSpan);
        Assert.Equal(2, ack.Sequence);
        Assert.InRange(ack.AckDelayMilliseconds, 80, 500);
        var chunks = peer.Controls.Where(item => item.Kind == RemoteControlKind.FileTransferChunk).ToArray();
        Assert.Equal(cancel ? full : full * 4, chunks.Sum(item => item.FileBytes.Length));
        if (!cancel)
        {
            Assert.Equal(MessageType.Control, relevant[3].Type);
            Assert.True(chunks[2].FileBytes.Length < full);
        }
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task QueuedSelectionsWriteOnlyLatestTargetAndDisconnectClearsPending()
    {
        await using var peer = await Peer.StartAsync(Modern);
        await peer.ClientWriteGate.WaitAsync(peer.Token);
        Task first, last;
        try
        {
            first = peer.Client.SelectCaptureTargetAsync("first");
            last = peer.Client.SelectCaptureTargetAsync("last");
        }
        finally { peer.ClientWriteGate.Release(); }
        await Task.WhenAll(first, last).WaitAsync(peer.Token);
        var selected = await peer.WaitControlAsync(RemoteControlKind.SelectCaptureTarget);
        Assert.Equal("last", selected.TargetId);
        Assert.True(peer.Client.ScreenSelectionPending);
        await peer.Client.DisconnectAsync().WaitAsync(peer.Token);
        Assert.False(peer.Client.ScreenSelectionPending);
    }

    [Fact]
    public async Task UnansweredSelectionRetriesWithoutAllowingOldCoordinates()
    {
        await using var peer = await Peer.StartAsync(Modern);
        var target = new CaptureTargetInfo("portrait", "Portrait");
        await peer.Client.SelectCaptureTargetAsync(target.Id);
        await peer.WaitUntilAsync(() => peer.Controls.Count(item =>
            item.Kind == RemoteControlKind.SelectCaptureTarget) == 2);
        Assert.True(peer.Client.ScreenSelectionPending);
        await peer.SendAsync(RemoteMessageCodec.EncodeCaptureTargetChanged(target));
        await peer.WaitUntilAsync(() => !peer.Client.ScreenSelectionPending);
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task OldSelectionCannotUnlockCoordinatesBeforeNewRequestIsWritten()
    {
        await using var peer = await Peer.StartAsync(Modern);
        var target = new CaptureTargetInfo("portrait", "Portrait");
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Client.CaptureTargetChanged += _ => observed.TrySetResult(true);
        await peer.ClientWriteGate.WaitAsync(peer.Token);
        Task select;
        try
        {
            select = peer.Client.SelectCaptureTargetAsync(target.Id);
            Assert.True(peer.Client.ScreenSelectionPending);
            await peer.SendAsync(RemoteMessageCodec.EncodeCaptureTargetChanged(target));
            await observed.Task.WaitAsync(peer.Token);
            Assert.True(peer.Client.ScreenSelectionPending);
        }
        finally { peer.ClientWriteGate.Release(); }
        await select.WaitAsync(peer.Token);
        await peer.WaitControlAsync(RemoteControlKind.SelectCaptureTarget);
        await peer.SendAsync(RemoteMessageCodec.EncodeCaptureTargetChanged(target));
        await peer.WaitUntilAsync(() => !peer.Client.ScreenSelectionPending);
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task RecoveredTargetReleasesPointerOnlyAfterMatchingAvailabilityCallback()
    {
        await using var peer = await Peer.StartAsync(Modern);
        var target = new CaptureTargetInfo("portrait", "Portrait");
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var statuses = new List<bool>();
        peer.Client.CaptureTargetAvailabilityChanged += _ => statuses.Add(peer.Client.ScreenSelectionPending);
        peer.Client.ClipboardStatusReceived += _ =>
        {
            if (statuses.Count == 3) observed.TrySetResult(peer.Client.ScreenSelectionPending);
        };
        await peer.Client.SelectCaptureTargetAsync(target.Id);
        await peer.WaitControlAsync(RemoteControlKind.SelectCaptureTarget);
        foreach (var status in new[]
        {
            CaptureTargetAvailabilityStatusCodec.Create(true, new CaptureTargetInfo("other", "Other")),
            CaptureTargetAvailabilityStatusCodec.Create(false, target),
            CaptureTargetAvailabilityStatusCodec.Create(true, target)
        })
            await peer.SendAsync(RemoteMessageCodec.EncodeClipboardStatus(status.IsAvailable,
                CaptureTargetAvailabilityStatusCodec.Encode(status)));
        Assert.False(await observed.Task.WaitAsync(peer.Token));
        Assert.Equal(new[] { true, true, true }, statuses);
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task UploadCancellationStopsBatchAndKeepsEncryptedInputSessionUsable()
    {
        await using var peer = await Peer.StartAsync(Modern);
        string first = peer.CreateFile("first.bin", 1024 * 1024);
        string second = peer.CreateFile("never-started.bin", 3);
        bool cancelAccepted = false;
        peer.Client.FileTransferStatusReceived += (_, _) =>
        {
            RemoteFileTransferTaskSnapshot? snapshot = peer.Client.FileTransferTasks.FirstOrDefault();
            if (snapshot is null) return;
            if (snapshot.BytesTransferred > 0 && snapshot.CanCancel && !cancelAccepted)
                cancelAccepted = peer.Client.CancelFileTransferAsync(snapshot.TaskId, snapshot.ConnectionGeneration).GetAwaiter().GetResult();
        };
        RemoteFilePasteResult result = await peer.Client.SendFilesToRemoteAsync([first, second], 2).WaitAsync(peer.Token);
        Assert.True(cancelAccepted);
        Assert.True(result.Cancelled);
        Assert.Equal(0, result.SentFiles);
        Assert.Equal(2, result.FailedFiles);
        await peer.WaitControlAsync(RemoteControlKind.FileTransferCancel);
        Assert.Single(peer.Controls, item => item.Kind == RemoteControlKind.FileTransferStart);
        Assert.DoesNotContain(peer.Controls, item => item.Kind == RemoteControlKind.FileTransferComplete);
        RemoteFileTransferTaskSnapshot snapshot = Assert.Single(peer.Client.FileTransferTasks);
        Assert.Equal(RemoteFileTransferTaskState.Cancelled, snapshot.State);
        Assert.InRange(snapshot.BytesTransferred, 1, 1024 * 1024 - 1);
        Assert.Equal(1024 * 1024 + 3, snapshot.TotalBytes);
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task QueuedCancellationIsIndependentAndWrongGenerationCannotCancelActiveTask()
    {
        await using var peer = await Peer.StartAsync(Modern);
        string file = peer.CreateFile("saved.txt", 8);
        Task active = peer.Client.SendFileToRemoteAsync(file);
        RemoteControlMessage firstComplete = await peer.WaitControlAsync(RemoteControlKind.FileTransferComplete);
        Task queued = peer.Client.SendFileToRemoteAsync(file);
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Count == 2);
        var first = peer.Client.FileTransferTasks[0];
        var second = peer.Client.FileTransferTasks[1];
        Assert.Equal(RemoteFileTransferTaskState.Queued, second.State);
        Assert.False(await peer.Client.CancelFileTransferAsync(first.TaskId, first.ConnectionGeneration + 1));
        Assert.True(await peer.Client.CancelFileTransferAsync(second.TaskId, second.ConnectionGeneration));
        await Assert.ThrowsAsync<RemoteFileTransferCancelledException>(() => queued);
        Assert.False(active.IsCompleted);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(firstComplete.TransferId!, true, @"已保存：C:\receive\saved.txt"));
        await active.WaitAsync(peer.Token);
        Assert.Equal(RemoteFileTransferTaskState.Completed, peer.Client.FileTransferTasks[0].State);
        Assert.Contains(@"C:\receive\saved.txt", peer.Client.FileTransferTasks[0].Destination);
        Assert.Equal(1, peer.Client.FileTransferTasks[0].CompletedItems);
        Assert.False(await peer.Client.CancelFileTransferAsync(first.TaskId, first.ConnectionGeneration));
        Assert.Single(peer.Controls, item => item.Kind == RemoteControlKind.FileTransferStart);
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task LegacyActiveTransferExplainsCancellationLimitAndKeepsUnconfirmedReceiptWording()
    {
        await using var peer = await Peer.StartAsync(Modern & ~RemoteDeviceCapabilities.FileTransferCancel & ~RemoteDeviceCapabilities.FileTransferReceipt);
        bool? cancellation = null;
        RemoteFileTransferTaskSnapshot? activeSnapshot = null;
        peer.Client.FileTransferTaskChanged += snapshot =>
        {
            if (snapshot.State != RemoteFileTransferTaskState.Transferring || activeSnapshot is not null) return;
            activeSnapshot = snapshot;
            cancellation = peer.Client.CancelFileTransferAsync(snapshot.TaskId, snapshot.ConnectionGeneration).GetAwaiter().GetResult();
        };
        await peer.Client.SendFileToRemoteAsync(peer.CreateFile("legacy.txt", 32)).WaitAsync(peer.Token);
        Assert.NotNull(activeSnapshot);
        Assert.False(activeSnapshot.CanCancel);
        Assert.Contains("旧版", activeSnapshot.CancellationUnavailableReason);
        Assert.False(cancellation);
        var completed = Assert.Single(peer.Client.FileTransferTasks);
        Assert.Equal(RemoteFileTransferTaskState.Completed, completed.State);
        Assert.Contains("未返回保存确认", completed.Status);
        Assert.Null(completed.Destination);
        await peer.AssertInputStillWorksAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedConfirmedFileDropStillSavesButNeverPastes(bool pauseAfterBegin)
    {
        await using var peer = await Peer.StartAsync(Modern);
        if (!pauseAfterBegin) peer.Client.SetLocalInputPaused(true);
        else peer.Client.FileTransferTaskChanged += snapshot =>
        {
            if (snapshot.BytesTransferred > 0)
            {
                peer.Client.SetLocalInputPaused(true);
                peer.Client.SetLocalInputPaused(false); // Resuming must not restore the old paste intent.
            }
        };
        Task<RemoteFileDropPasteResult> send = peer.Client.SendFilesToRemoteDropPasteAsync([peer.CreateFile("drop.txt", 24)], 1);
        RemoteControlMessage complete = await peer.WaitControlAsync(RemoteControlKind.FileTransferComplete);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(complete.TransferId!, true, "已保存 drop.txt"));
        var result = await send.WaitAsync(peer.Token);
        Assert.Equal(1, result.TransferResult.SentFiles);
        Assert.False(result.RemotePasteRequested);
        if (pauseAfterBegin) await peer.WaitControlAsync(RemoteControlKind.FileDropPasteCancel);
        Assert.DoesNotContain(peer.Controls, item => item.Kind == RemoteControlKind.FileDropPasteCommit);
        if (!pauseAfterBegin) Assert.DoesNotContain(peer.Controls, item => item.Kind == RemoteControlKind.FileDropPasteBegin);
        Assert.True(peer.Client.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DropChecksTargetAgainWhenWriterBecomesAvailable(bool targetChanged)
    {
        await using var peer = await Peer.StartAsync(Modern);
        var client = peer.Client;
        var plan = RemoteViewerClient.CreateFilePastePlan([peer.CreateFile("waiting.txt", 24)], 1, File.Exists, Directory.Exists);
        await peer.ClientWriteGate.WaitAsync(peer.Token);
        Task<RemoteFileDropPasteResult> send;
        try
        {
            send = client.SendFilePastePlanToRemoteDropPasteAsync(plan, client.InputConnectionGeneration, client.DropTargetRevision);
            if (targetChanged) client.InvalidateDropTarget();
        }
        finally { peer.ClientWriteGate.Release(); }
        var complete = await peer.WaitControlAsync(RemoteControlKind.FileTransferComplete);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(complete.TransferId!, true, "已保存 waiting.txt"));
        var result = await send.WaitAsync(peer.Token);
        Assert.Equal(1, result.TransferResult.SentFiles);
        Assert.Equal(!targetChanged, result.RemotePasteRequested);
        if (!targetChanged) await peer.WaitControlAsync(RemoteControlKind.FileDropPasteCommit);
        Assert.Equal(targetChanged ? 0 : 1, peer.Controls.Count(item => item.Kind == RemoteControlKind.FileDropPasteBegin));
        Assert.Equal(targetChanged ? 0 : 1, peer.Controls.Count(item => item.Kind == RemoteControlKind.FileDropPasteCommit));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedDropSurvivesScreenChangeWithoutPastingIntoTheReplacementScreen(bool switchDuringTransfer)
    {
        await using var peer = await Peer.StartAsync(Modern);
        var client = peer.Client;
        long generation = client.InputConnectionGeneration;
        long revision = client.DropTargetRevision;
        var plan = RemoteViewerClient.CreateFilePastePlan([peer.CreateFile("screen.txt", 24)], 1, File.Exists, Directory.Exists);
        var target = new CaptureTargetInfo("portrait", "Portrait");
        async Task SwitchScreen()
        {
            await client.SelectCaptureTargetAsync(target.Id);
            await peer.WaitControlAsync(RemoteControlKind.SelectCaptureTarget);
            Assert.False(client.TryQueueDropFocusClick(new(10, 20), generation, client.DropTargetRevision));
            await peer.SendAsync(RemoteMessageCodec.EncodeCaptureTargetChanged(target));
            await peer.WaitUntilAsync(() => !client.ScreenSelectionPending);
            Assert.False(client.TryQueueDropFocusClick(new(10, 20), generation, revision));
        }
        if (!switchDuringTransfer) await SwitchScreen();
        var send = client.SendFilePastePlanToRemoteDropPasteAsync(plan, generation, revision);
        var complete = await peer.WaitControlAsync(RemoteControlKind.FileTransferComplete);
        if (switchDuringTransfer) await SwitchScreen();
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(complete.TransferId!, true, "已保存 screen.txt"));
        var result = await send.WaitAsync(peer.Token);
        Assert.Equal(1, result.TransferResult.SentFiles);
        Assert.False(result.RemotePasteRequested);
        if (switchDuringTransfer) await peer.WaitControlAsync(RemoteControlKind.FileDropPasteCancel);
        else Assert.DoesNotContain(peer.Controls, item => item.Kind == RemoteControlKind.FileDropPasteBegin);
        Assert.DoesNotContain(peer.Controls, item => item.Kind == RemoteControlKind.FileDropPasteCommit);
        Assert.Empty(peer.Inputs);
        Assert.True(client.TryQueueDropFocusClick(new(33, 44), generation, client.DropTargetRevision));
        await peer.WaitUntilAsync(() => peer.Inputs.Count >= 2);
        Assert.Equal(new[] { RemoteInputCommand.MouseDown(RemoteMouseButton.Left, 33, 44),
            RemoteInputCommand.MouseUp(RemoteMouseButton.Left, 33, 44) }, peer.Inputs.ToArray());
    }

    [Fact]
    public async Task PausingReleasesWireHeldInputsPreservesQueuedUpsAndBlocksTextChordAndClipboard()
    {
        await using var peer = await Peer.StartAsync(Modern);
        var down = RemoteInputCommand.KeyDown(0xA3, 0x1D, RemoteKeyboardFlags.HasScanCode | RemoteKeyboardFlags.Extended);
        await peer.Client.SendInputAsync(down);
        await peer.Client.SendInputAsync(RemoteInputCommand.MouseDown(RemoteMouseButton.Left, 20, 30));
        await peer.Client.FlushInputAsync(peer.Token);
        await peer.WaitUntilAsync(() => peer.Inputs.Count == 2);
        SemaphoreSlim gate = peer.ClientWriteGate;
        await gate.WaitAsync(peer.Token);
        try
        {
            await peer.Client.SendInputAsync(down with { Kind = RemoteInputKind.KeyUp });
            await peer.Client.SendInputAsync(RemoteInputCommand.KeyDown(65));
            Task<bool> staleClipboard = peer.Client.SendClipboardTextToRemoteAsync("must not be written");
            peer.Client.SetLocalInputPaused(true);
            Assert.Equal(0, peer.Client.SendTextInput("禁止输入").SentCodePoints);
            Assert.False(peer.Client.TryQueueKeyboardChord([RemoteInputCommand.KeyDown(66), RemoteInputCommand.KeyUp(66)], peer.Client.InputConnectionGeneration));
            Assert.False(await peer.Client.SendClipboardTextToRemoteAsync("blocked"));
            await peer.Client.SendInputAsync(RemoteInputCommand.MouseWheel(120, 20, 30));
            // A queued write/chord from before pause must stay stale even after resume.
            peer.Client.SetLocalInputPaused(false);
            gate.Release();
            gate = null!;
            Assert.False(await staleClipboard.WaitAsync(peer.Token));
            await peer.Client.FlushInputAsync(peer.Token);
            await peer.WaitUntilAsync(() => peer.Inputs.Any(input => input.Kind == RemoteInputKind.MouseUp));
            Assert.Contains(down with { Kind = RemoteInputKind.KeyUp }, peer.Inputs);
            Assert.DoesNotContain(peer.Inputs, input => input.Data == 65 && input.Kind == RemoteInputKind.KeyDown);
            Assert.DoesNotContain(peer.Inputs, input => input.Kind is RemoteInputKind.TextInput or RemoteInputKind.MouseWheel);
            Assert.DoesNotContain(peer.Controls, control => control.Kind == RemoteControlKind.ClipboardSetText);
        }
        finally { gate?.Release(); }
        await peer.AssertInputStillWorksAsync();
    }

    [Theory]
    [InlineData((int)RemoteMouseButton.Left)]
    [InlineData((int)RemoteMouseButton.Right)]
    [InlineData((int)RemoteMouseButton.Middle)]
    public async Task PausingAfterDraggingReleasesAtLatestPointerPositionInsteadOfJumpingBack(int buttonValue)
    {
        await using var peer = await Peer.StartAsync(Modern);
        var button = (RemoteMouseButton)buttonValue;
        await peer.Client.SendInputAsync(RemoteInputCommand.MouseDown(button, 20, 30));
        await peer.Client.SendInputAsync(RemoteInputCommand.MouseMove(80, 90));
        await peer.Client.FlushInputAsync(peer.Token);
        await peer.WaitUntilAsync(() => peer.Inputs.Count == 2);
        peer.Client.SetLocalInputPaused(true);
        await peer.Client.FlushInputAsync(peer.Token);
        await peer.WaitUntilAsync(() => peer.Inputs.Any(input => input.Kind == RemoteInputKind.MouseUp));
        RemoteInputCommand released = Assert.Single(peer.Inputs, input => input.Kind == RemoteInputKind.MouseUp);
        Assert.Equal(RemoteInputCommand.MouseUp(button, 80, 90), released);
        Assert.True(peer.Client.IsConnected);
    }

    [Fact]
    public async Task QuickResumeReleasesOnlyHeldInputsAndIgnoresLateMouseAndKeyUps()
    {
        await using var peer = await Peer.StartAsync(Modern);
        var held = RemoteInputCommand.MouseDown(RemoteMouseButton.Left, 20, 30);
        var shift = RemoteInputCommand.KeyDown(0xA1, 0x36, RemoteKeyboardFlags.HasScanCode);
        await peer.Client.SendInputAsync(held);
        await peer.Client.SendInputAsync(shift);
        await peer.Client.FlushInputAsync(peer.Token);
        await peer.WaitUntilAsync(() => peer.Inputs.Contains(shift));

        var gate = peer.ClientWriteGate;
        await gate.WaitAsync(peer.Token);
        try
        {
            await peer.Client.SendInputAsync(RemoteInputCommand.KeyUp(0x41));
            peer.Client.SetLocalInputPaused(true);
            await peer.Client.SendInputAsync(RemoteInputCommand.MouseUp(RemoteMouseButton.Left, 700, 800));
            await peer.Client.SendInputAsync(RemoteInputCommand.KeyUp(0x42));
            peer.Client.SetLocalInputPaused(false);
        }
        finally { gate.Release(); }

        // The peer seeing new input on this connection orders all earlier packets.
        await peer.AssertInputStillWorksAsync();
        Assert.Equal(RemoteInputCommand.MouseUp(RemoteMouseButton.Left, 20, 30),
            Assert.Single(peer.Inputs, input => input.Kind == RemoteInputKind.MouseUp));
        Assert.Equal(shift with { Kind = RemoteInputKind.KeyUp },
            Assert.Single(peer.Inputs, input => input.Kind == RemoteInputKind.KeyUp));
    }

    [Fact]
    public async Task CancelPullBeforeWriterAdmissionDoesNotSendOrRetainAnUnneededDrainBarrier()
    {
        await using var peer = await Peer.StartAsync(Modern);
        SemaphoreSlim gate = peer.ClientWriteGate;
        await gate.WaitAsync(peer.Token);
        Task<bool> request;
        Task<bool> cancel;
        try
        {
            request = peer.Client.RequestRemoteClipboardFilesAsync();
            var task = Assert.Single(peer.Client.FileTransferTasks);
            cancel = peer.Client.CancelFileTransferAsync(task.TaskId, task.ConnectionGeneration);
        }
        finally { gate.Release(); }
        await request.WaitAsync(peer.Token);
        Assert.True(await cancel.WaitAsync(peer.Token));
        await peer.AssertInputStillWorksAsync();
        Assert.DoesNotContain(peer.Controls, control => control.Kind is RemoteControlKind.FileTransferRequestClipboardFiles
            or RemoteControlKind.FileTransferRejectClipboardFiles);
        Assert.False(peer.Client.IsRemoteClipboardFileRequestPending);
        Assert.Equal(RemoteFileTransferTaskState.Cancelled, Assert.Single(peer.Client.FileTransferTasks).State);
    }

    [Fact]
    public async Task DragOutCannotResumeAnUnsentRequestAfterPausingInput()
    {
        await using var peer = await Peer.StartAsync(Modern);
        await peer.ClientWriteGate.WaitAsync(peer.Token);
        Task<ReturnedClipboardFileBatchResult> request;
        try
        {
            request = peer.Client.RequestRemoteClipboardFilesForDragOutAsync(peer.Token);
            Assert.True(peer.Client.IsRemoteClipboardFileRequestPending);
            peer.Client.SetLocalInputPaused(true);
            peer.Client.SetLocalInputPaused(false);
        }
        finally { peer.ClientWriteGate.Release(); }
        await peer.WaitUntilAsync(() => request.IsCompleted || peer.Controls.Any(
            c => c.Kind == RemoteControlKind.FileTransferRequestClipboardFiles));
        Assert.DoesNotContain(peer.Controls, c => c.Kind == RemoteControlKind.FileTransferRequestClipboardFiles);
        Assert.Equal(ReturnedClipboardFileBatchOutcome.Cancelled, (await request.WaitAsync(peer.Token)).Outcome);
        Assert.False(peer.Client.IsRemoteClipboardFileRequestPending);
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task DragOutRejectsPreviewIfScreenChangesBeforeConfirmation()
    {
        await using var peer = await Peer.StartAsync(Modern);
        var request = peer.Client.RequestRemoteClipboardFilesForDragOutAsync(peer.Token);
        await peer.WaitControlAsync(RemoteControlKind.FileTransferRequestClipboardFiles);
        await peer.Client.SelectCaptureTargetAsync("another");
        await peer.WaitControlAsync(RemoteControlKind.SelectCaptureTarget);
        await peer.SendAsync(RemoteMessageCodec.EncodeCaptureTargetChanged(new("another", "Another")));
        await peer.WaitUntilAsync(() => !peer.Client.ScreenSelectionPending);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferClipboardFilesPreview(
            [new("文件", "/remote/different.bin", "different.bin", 4, "unused")], null));
        await peer.WaitUntilAsync(() => peer.Controls.Any(c => c.Kind is
            RemoteControlKind.FileTransferConfirmClipboardFiles or RemoteControlKind.FileTransferRejectClipboardFiles));
        Assert.DoesNotContain(peer.Controls, c => c.Kind == RemoteControlKind.FileTransferConfirmClipboardFiles);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStatus(false, "远端文件回传已取消"));
        Assert.Equal(ReturnedClipboardFileBatchOutcome.Cancelled, (await request.WaitAsync(peer.Token)).Outcome);
        await peer.AssertInputStillWorksAsync();
        Assert.True(await peer.Client.RequestRemoteClipboardFilesAsync());
    }

    [Fact]
    public async Task CancelDragPullBeforeWriterAdmissionReleasesSlotWithoutAnyWireRequest()
    {
        await using var peer = await Peer.StartAsync(Modern);
        using var cancel = new CancellationTokenSource();
        SemaphoreSlim gate = peer.ClientWriteGate;
        await gate.WaitAsync(peer.Token);
        Task<ReturnedClipboardFileBatchResult> request;
        try
        {
            request = peer.Client.RequestRemoteClipboardFilesForDragOutAsync(cancel.Token);
            Assert.Single(peer.Client.FileTransferTasks);
            cancel.Cancel();
        }
        finally { gate.Release(); }
        Assert.Equal(ReturnedClipboardFileBatchOutcome.Cancelled, (await request.WaitAsync(peer.Token)).Outcome);
        await peer.AssertInputStillWorksAsync();
        Assert.DoesNotContain(peer.Controls, control => control.Kind is RemoteControlKind.FileTransferRequestClipboardFiles
            or RemoteControlKind.FileTransferRejectClipboardFiles);
        Assert.False(peer.Client.IsRemoteClipboardFileRequestPending);
        Assert.Equal(RemoteFileTransferTaskState.Cancelled, Assert.Single(peer.Client.FileTransferTasks).State);
        Assert.True(await peer.Client.RequestRemoteClipboardFilesAsync());
        await peer.WaitControlAsync(RemoteControlKind.FileTransferRequestClipboardFiles);
    }

    [Fact]
    public async Task ViewOnlyAppliesToIndependentScreenConnectionsInBothDirections()
    {
        const RemoteDeviceCapabilities screens = Modern | RemoteDeviceCapabilities.IndependentScreenSessions;
        await using var primary = await Peer.StartAsync(screens);
        await primary.SendAsync(RemoteMessageCodec.EncodeScreenAttachmentOffer(new string('A', 64)));
        await primary.WaitUntilAsync(() => primary.Client.CanOpenAdditionalScreen);
        primary.Client.SetLocalInputPaused(true);
        await using var secondary = await Peer.StartAsync(screens, primary.Client.CreateAdditionalScreenClient("DISPLAY2"));
        Assert.True(secondary.Client.IsLocalInputPaused);
        Assert.False(await secondary.Client.SendClipboardTextToRemoteAsync("paused"));
        Assert.Equal(0, secondary.Client.SendTextInput("paused").SentCodePoints);

        secondary.Client.SetLocalInputPaused(false);
        Assert.False(primary.Client.IsLocalInputPaused);
        var key = RemoteInputCommand.KeyDown(65);
        var mouse = RemoteInputCommand.MouseDown(RemoteMouseButton.Left, 30, 40);
        await primary.Client.SendInputAsync(key);
        await secondary.Client.SendInputAsync(mouse);
        await primary.WaitUntilAsync(() => primary.Inputs.Contains(key));
        await secondary.WaitUntilAsync(() => secondary.Inputs.Contains(mouse));
        primary.Client.SetLocalInputPaused(true);
        await primary.WaitUntilAsync(() => primary.Inputs.Count == 2);
        await secondary.WaitUntilAsync(() => secondary.Inputs.Count == 2);
        Assert.Equal(key with { Kind = RemoteInputKind.KeyUp }, primary.Inputs.Last());
        Assert.Equal(mouse with { Kind = RemoteInputKind.MouseUp }, secondary.Inputs.Last());
        Assert.DoesNotContain(secondary.Controls, control => control.Kind == RemoteControlKind.ClipboardSetText);
        Assert.DoesNotContain(secondary.Inputs, input => input.Kind == RemoteInputKind.TextInput);

        using var third = primary.Client.CreateAdditionalScreenClient("DISPLAY3");
        Assert.True(third.IsLocalInputPaused);
        primary.Client.SetLocalInputPaused(false);
        Assert.False(third.IsLocalInputPaused);
        await primary.AssertInputStillWorksAsync();
        await secondary.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task ClosedAndPreviousGenerationScreensCannotResumeTheController()
    {
        const RemoteDeviceCapabilities screens = Modern | RemoteDeviceCapabilities.IndependentScreenSessions;
        await using var primary = await Peer.StartAsync(screens);
        await primary.SendAsync(RemoteMessageCodec.EncodeScreenAttachmentOffer(new string('A', 64)));
        await primary.WaitUntilAsync(() => primary.Client.CanOpenAdditionalScreen);
        using var old = primary.Client.CreateAdditionalScreenClient("DISPLAY2");
        var closed = primary.Client.CreateAdditionalScreenClient("DISPLAY3");
        int notifications = 0;
        closed.LocalInputPausedChanged += _ => notifications++;
        closed.Dispose();
        old.SetLocalInputPaused(true);
        Assert.True(primary.Client.IsLocalInputPaused);
        Assert.Equal(0, notifications);

        await primary.ReconnectAsync(screens);
        old.SetLocalInputPaused(false);
        Assert.True(primary.Client.IsLocalInputPaused);
        await primary.SendAsync(RemoteMessageCodec.EncodeScreenAttachmentOffer(new string('B', 64)));
        await primary.WaitUntilAsync(() => primary.Client.CanOpenAdditionalScreen);
        using var replacement = primary.Client.CreateAdditionalScreenClient("DISPLAY2");
        Assert.True(replacement.IsLocalInputPaused);
        replacement.SetLocalInputPaused(false);
        await primary.AssertInputStillWorksAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausingSharedClientReleasesBothViewerOwnersAtLatestGlobalPosition(bool fromViewer)
    {
        await using var peer = await Peer.StartAsync(Modern);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                // Real viewer controls, never shown, no clipboard or desktop input.
                using var first = new RemoteViewerWindow(peer.Client, "Owned test 1", true, false, false, false, false, false);
                using var second = new RemoteViewerWindow(peer.Client, "Owned test 2", true, false, false, false, false, false);
                void Complete(Task task)
                {
                    // WinForms installs a synchronization context as controls are
                    // constructed. Pump async flush continuations even under the
                    // full suite's heavier load; never block the UI thread on them.
                    while (!task.IsCompleted && !peer.Token.IsCancellationRequested)
                    {
                        Application.DoEvents();
                        Thread.Sleep(1);
                    }
                    peer.Token.ThrowIfCancellationRequested();
                    task.GetAwaiter().GetResult();
                }
                RemoteInputOwnershipTracker Owner(RemoteViewerWindow viewer) =>
                    (RemoteInputOwnershipTracker)typeof(RemoteViewerWindow).GetField("_remoteInputOwnership",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
                Assert.True(Owner(first).TryQueueMouseDown(RemoteMouseButton.Right, new(20, 30), peer.Client.TryQueueOwnedInput));
                Assert.True(Owner(second).TryQueueMouseDown(RemoteMouseButton.Middle, new(40, 50), peer.Client.TryQueueOwnedInput));
                Complete(peer.Client.SendInputAsync(RemoteInputCommand.MouseMove(80, 90)));
                Complete(peer.Client.FlushInputAsync(peer.Token));
                Complete(peer.WaitUntilAsync(() => peer.Inputs.Count == 3));
                if (fromViewer)
                    typeof(RemoteViewerWindow).GetMethod("ToggleLocalInputPause",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(first, null);
                else
                    peer.Client.SetLocalInputPaused(true);
                Assert.True(first.LocalInputPausedForTests);
                Assert.True(second.LocalInputPausedForTests);
                Assert.Equal(0, Owner(first).PressedMouseButtonCount);
                Assert.Equal(0, Owner(second).PressedMouseButtonCount);
                Complete(peer.Client.FlushInputAsync(peer.Token));
            }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(25)));
        Assert.Null(failure);
        peer.Client.SetLocalInputPaused(false);
        await peer.AssertInputStillWorksAsync();
        foreach (var button in new[] { RemoteMouseButton.Right, RemoteMouseButton.Middle })
            Assert.Equal(RemoteInputCommand.MouseUp(button, 80, 90),
                Assert.Single(peer.Inputs, input => input.Kind == RemoteInputKind.MouseUp && input.Button == button));
        Assert.True(peer.Client.IsConnected);
    }

    [Fact]
    public async Task PasteShortcutDoesNotDiscardMouseReleaseQueuedBehindClipboardSync()
    {
        await using var peer = await Peer.StartAsync(Modern);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var viewer = new RemoteViewerWindow(peer.Client, "Pointer test", true, true, false, false, false, false);
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                FieldInfo Field(string name) => typeof(RemoteViewerWindow).GetField(name, flags)!;
                var owner = (RemoteInputOwnershipTracker)Field("_remoteInputOwnership").GetValue(viewer)!;
                Assert.True(owner.TryQueueMouseDown(RemoteMouseButton.Middle, new(20, 30), peer.Client.TryQueueOwnedInput));

                // Hold the context-click synchronization and the new paste separately.
                // Never show a window or let the paste access the real clipboard.
                var pointer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var paste = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Field("_clipboardAutoTask").SetValue(viewer, pointer.Task);
                typeof(RemoteViewerWindow).GetMethod("QueueClipboardPointer", flags)!
                    .Invoke(viewer, [new Action(() => { }), true]);
                Field("_clipboardAutoTask").SetValue(viewer, paste.Task);
                typeof(RemoteViewerWindow).GetMethod("PictureBox_MouseUp", flags)!.Invoke(viewer,
                    [null, new MouseEventArgs(MouseButtons.Middle, 1, 20, 30, 0)]);
                var release = (Task)Field("_clipboardPointerTask").GetValue(viewer)!;
                Assert.False(release.IsCompleted);
                Assert.True((bool)typeof(RemoteViewerWindow).GetMethod("TryHandleClipboardPasteKey", flags)!
                    .Invoke(viewer, [RemoteInputKind.KeyDown, new KeyEventArgs(Keys.Control | Keys.V)])!);
                pointer.SetResult(true);
                while (!release.IsCompleted && !peer.Token.IsCancellationRequested)
                {
                    Application.DoEvents();
                    Thread.Sleep(1);
                }
                peer.Token.ThrowIfCancellationRequested();
                release.GetAwaiter().GetResult();
                Assert.Equal(0, owner.PressedMouseButtonCount);
                typeof(RemoteViewerWindow).GetMethod("ReleaseRemoteInputsForFocusLoss", flags)!.Invoke(viewer, null);
                paste.SetResult(true);
                while ((bool)Field("_clipboardPasteInProgress").GetValue(viewer)! && !peer.Token.IsCancellationRequested)
                {
                    Application.DoEvents();
                    Thread.Sleep(1);
                }
                peer.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(25)));
        Assert.Null(failure);
        await peer.AssertInputStillWorksAsync();
        Assert.Equal(RemoteInputCommand.MouseUp(RemoteMouseButton.Middle, 20, 30),
            Assert.Single(peer.Inputs, input => input.Kind == RemoteInputKind.MouseUp));
    }

    [Fact]
    public async Task PullTaskShowsPreviewAndBytesAndCancellationDrainsWithoutClosingDesktop()
    {
        await using var peer = await Peer.StartAsync(Modern);
        int confirmations = 0;
        peer.Client.ConfirmRemoteClipboardFileTransfer = (_, _) => { confirmations++; return true; };
        Assert.True(await peer.Client.RequestRemoteClipboardFilesAsync());
        await peer.WaitControlAsync(RemoteControlKind.FileTransferRequestClipboardFiles);
        var item = new FileTransferConfirmationItem("文件", "/remote/data.bin", "data.bin", 100, "ignored");
        var lateItem = new FileTransferConfirmationItem("文件", "/remote/late.bin", "late.bin", 1, "ignored");
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferClipboardFilesPreview([item, lateItem], null));
        await peer.WaitControlAsync(RemoteControlKind.FileTransferConfirmClipboardFiles);
        Assert.Equal(1, confirmations);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStart("pull-task", "data.bin", 100));
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferChunk("pull-task", 0, new byte[10]));
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Single().BytesTransferred == 10);
        var task = Assert.Single(peer.Client.FileTransferTasks);
        Assert.Equal(RemoteFileTransferDirection.Download, task.Direction);
        Assert.Equal(101, task.TotalBytes);
        Assert.Equal(2, task.TotalItems);
        Assert.True(await peer.Client.CancelFileTransferAsync(task.TaskId, task.ConnectionGeneration));
        await peer.WaitControlAsync(RemoteControlKind.FileTransferRejectClipboardFiles);
        Assert.True(peer.Client.IsRemoteClipboardFileRequestPending);
        // A peer may already have buffered the next approved item when it sees Reject.
        // It must not reopen a local receiver during this exact cancelled batch's drain.
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStart("late-file", "late.bin", 1));
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferChunk("late-file", 0, new byte[] { 7 }));
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferComplete("late-file"));
        await peer.WaitUntilAsync(() => peer.Controls.Any(control => control.Kind == RemoteControlKind.FileTransferReceipt &&
            control.TransferId == "late-file" && !control.Success));
        Assert.True(await peer.Client.RequestRemoteClipboardFilesAsync()); // Existing API treats an already pending pull as handled.
        await peer.AssertInputStillWorksAsync();
        Assert.Single(peer.Controls, control => control.Kind == RemoteControlKind.FileTransferRequestClipboardFiles);
        // The request slot is detached before the finished task and its public
        // completion notification are published. Observing Pending=false alone
        // races that publication; wait for the batch's actual completion event.
        var completed = new TaskCompletionSource<ReturnedClipboardFileBatchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Client.RemoteClipboardFileBatchCompleted += result => completed.TrySetResult(result);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStatus(false, "远端文件回传已取消"));
        await completed.Task.WaitAsync(peer.Token);
        Assert.False(peer.Client.IsRemoteClipboardFileRequestPending);
        Assert.Equal(RemoteFileTransferTaskState.Cancelled, peer.Client.FileTransferTasks.Single().State);
        Assert.False(File.Exists(Path.Combine(peer.DirectoryPath, "data.bin")));
        Assert.False(File.Exists(Path.Combine(peer.DirectoryPath, "late.bin")));
        Assert.Empty(Directory.GetFiles(peer.DirectoryPath, "*.part", SearchOption.AllDirectories));
        Assert.Equal(0, peer.ClipboardCommitCount);
        Assert.True(peer.Client.IsConnected);
    }

    [Fact]
    public async Task PullWithoutCancelCapabilityIsVisibleButNotCancellable()
    {
        await using var peer = await Peer.StartAsync(Modern & ~RemoteDeviceCapabilities.FileTransferCancel);
        Assert.True(await peer.Client.RequestRemoteClipboardFilesAsync());
        var task = Assert.Single(peer.Client.FileTransferTasks);
        Assert.False(task.CanCancel);
        Assert.NotNull(task.CancellationUnavailableReason);
        Assert.False(await peer.Client.CancelFileTransferAsync(task.TaskId, task.ConnectionGeneration));
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStatus(false, "远端剪贴板没有可回传文件"));
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Single().IsTerminal);
        Assert.True(peer.Client.IsConnected);
    }

    [Fact]
    public async Task InputPausePreferenceSurvivesDisconnectAndGenerationReset()
    {
        await using var peer = await Peer.StartAsync(Modern);
        peer.Client.SetLocalInputPaused(true);
        long generation = peer.Client.InputConnectionGeneration;
        await peer.ReconnectAsync(Modern);
        Assert.True(peer.Client.IsLocalInputPaused);
        Assert.NotEqual(generation, peer.Client.InputConnectionGeneration);
        Assert.Equal(0, peer.Client.SendTextInput("blocked").SentCodePoints);
        Assert.True(peer.Client.IsConnected);
        peer.Client.SetLocalInputPaused(false);
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task MissingPullCancelAcknowledgementKeepsDesktopAndQuarantinesOldBatch()
    {
        await using var peer = await Peer.StartAsync(Modern);
        Assert.True(await peer.Client.RequestRemoteClipboardFilesAsync());
        var task = Assert.Single(peer.Client.FileTransferTasks);
        Assert.True(await peer.Client.CancelFileTransferAsync(task.TaskId, task.ConnectionGeneration));
        await peer.WaitControlAsync(RemoteControlKind.FileTransferRejectClipboardFiles);
        object request = typeof(RemoteViewerClient).GetField("_returnedClipboardFileRequest",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peer.Client)!;
        typeof(RemoteViewerClient).GetMethod("HandleReturnedClipboardFileRequestIdleTimeout",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(peer.Client, [request]);
        Assert.Equal(RemoteFileTransferTaskState.Cancelled, peer.Client.FileTransferTasks.Single().State);
        Assert.Contains("桌面连接保留", peer.Client.FileTransferTasks.Single().Status);
        Assert.True(peer.Client.IsRemoteClipboardFileRequestPending);
        await peer.Client.RequestRemoteClipboardFilesAsync();
        await peer.AssertInputStillWorksAsync();
        Assert.Single(peer.Controls, control => control.Kind == RemoteControlKind.FileTransferRequestClipboardFiles);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStatus(false, "远端文件回传已取消"));
        await peer.WaitUntilAsync(() => !peer.Client.IsRemoteClipboardFileRequestPending);
        Assert.True(peer.Client.IsConnected);
    }

    [Fact]
    public async Task SuccessfulPullRetainsConfirmationSaveReceiptAndActualDestination()
    {
        await using var peer = await Peer.StartAsync(Modern);
        int confirmations = 0;
        peer.Client.ConfirmRemoteClipboardFileTransfer = (_, _) => { confirmations++; return true; };
        Assert.True(await peer.Client.RequestRemoteClipboardFilesAsync());
        await peer.WaitControlAsync(RemoteControlKind.FileTransferRequestClipboardFiles);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferClipboardFilesPreview(
            [new("文件", "/remote/saved.bin", "saved.bin", 4, "unused")], null));
        await peer.WaitControlAsync(RemoteControlKind.FileTransferConfirmClipboardFiles);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStart("successful-pull", "saved.bin", 4));
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferChunk("successful-pull", 0, new byte[] { 1, 2, 3, 4 }));
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferComplete("successful-pull"));
        RemoteControlMessage receipt = await peer.WaitControlAsync(RemoteControlKind.FileTransferReceipt);
        Assert.True(receipt.Success);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStatus(true, "远端文件回传完成：1 个文件。"));
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Single().IsTerminal);
        var result = peer.Client.FileTransferTasks.Single();
        Assert.Equal(1, confirmations);
        Assert.Equal(RemoteFileTransferTaskState.Completed, result.State);
        Assert.Equal(4, result.BytesTransferred);
        Assert.Equal(4, result.TotalBytes);
        Assert.Equal(1, result.CompletedItems);
        Assert.Equal(Path.Combine(peer.DirectoryPath, "saved.bin"), result.Destination);
        Assert.Equal(1, peer.ClipboardCommitCount);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(result.Destination!));
        await peer.AssertInputStillWorksAsync();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(8192, false)]
    [InlineData(0, true)]
    [InlineData(8192, true)]
    public async Task FolderPullUsesActualZipLengthOnlyWhenWholeBatchHasOneItem(long sourceSize, bool multiItem)
    {
        await using var peer = await Peer.StartAsync(Modern);
        long? previewTotal = -1;
        peer.Client.ConfirmRemoteClipboardFileTransfer = (_, _) =>
        {
            previewTotal = peer.Client.FileTransferTasks.Single().TotalBytes;
            return true;
        };
        using var zipData = new MemoryStream();
        using (var archive = new ZipArchive(zipData, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = archive.CreateEntry("inside.txt").Open();
            entry.Write(new byte[] { 1, 2, 3, 4 });
        }
        byte[] zipBytes = zipData.ToArray();
        var items = new List<FileTransferConfirmationItem>
        {
            new("文件夹", "/remote/folder", "folder.zip", sourceSize, "unused")
        };
        if (multiItem) items.Add(new("文件", "/remote/other.txt", "other.txt", 3, "unused"));
        Assert.True(await peer.Client.RequestRemoteClipboardFilesAsync());
        await peer.WaitControlAsync(RemoteControlKind.FileTransferRequestClipboardFiles);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferClipboardFilesPreview(items, null));
        await peer.WaitControlAsync(RemoteControlKind.FileTransferConfirmClipboardFiles);
        Assert.Null(previewTotal); // Directory source bytes (including zero) are not ZIP wire bytes.

        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStart("folder-pull", "folder.zip", zipBytes.Length));
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Single().State == RemoteFileTransferTaskState.Transferring);
        Assert.Equal(multiItem ? null : (long?)zipBytes.Length, peer.Client.FileTransferTasks.Single().TotalBytes);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferChunk("folder-pull", 0, zipBytes));
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferComplete("folder-pull"));
        Assert.True((await peer.WaitControlAsync(RemoteControlKind.FileTransferReceipt)).Success);
        if (multiItem)
        {
            await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStart("other-pull", "other.txt", 3));
            await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferChunk("other-pull", 0, new byte[] { 5, 6, 7 }));
            await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferComplete("other-pull"));
            await peer.WaitUntilAsync(() => peer.Controls.Any(control => control.Kind == RemoteControlKind.FileTransferReceipt &&
                control.TransferId == "other-pull" && control.Success));
        }
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStatus(true, "远端文件回传完成"));
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Single().IsTerminal);
        var snapshot = peer.Client.FileTransferTasks.Single();
        Assert.Equal(RemoteFileTransferTaskState.Completed, snapshot.State);
        Assert.Equal(zipBytes.Length + (multiItem ? 3 : 0), snapshot.BytesTransferred);
        Assert.Equal(multiItem ? null : (long?)zipBytes.Length, snapshot.TotalBytes);
        Assert.Equal(zipBytes, File.ReadAllBytes(Path.Combine(peer.DirectoryPath, "folder.zip")));
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task CancelAwaitingReceiptWarnsAboutPossiblySavedFileAndCannotAffectNextConnection()
    {
        await using var peer = await Peer.StartAsync(Modern);
        Task send = peer.Client.SendFileToRemoteAsync(peer.CreateFile("waiting.txt", 4));
        await peer.WaitControlAsync(RemoteControlKind.FileTransferComplete);
        var task = Assert.Single(peer.Client.FileTransferTasks);
        Assert.Equal(RemoteFileTransferTaskState.AwaitingReceipt, task.State);
        Assert.True(await peer.Client.CancelFileTransferAsync(task.TaskId, task.ConnectionGeneration));
        await Assert.ThrowsAsync<RemoteFileTransferCancelledException>(() => send);
        Assert.Contains("核对接收目录", peer.Client.FileTransferTasks.Single().Status);
        await peer.WaitControlAsync(RemoteControlKind.FileTransferCancel);
        await peer.ReconnectAsync(Modern);
        Assert.False(await peer.Client.CancelFileTransferAsync(task.TaskId, task.ConnectionGeneration));
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task CancellationWhileCompleteIsWaitingForWriterCannotCommitTheFile()
    {
        await using var peer = await Peer.StartAsync(Modern);
        SemaphoreSlim gate = peer.ClientWriteGate;
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Client.FileTransferStatusReceived += (_, status) =>
        {
            if (status.EndsWith("100%", StringComparison.Ordinal)) held.TrySetResult(gate.Wait(0));
        };
        Task send = peer.Client.SendFileToRemoteAsync(peer.CreateFile("cancel-before-commit.txt", 32));
        Assert.True(await held.Task.WaitAsync(peer.Token));
        try
        {
            var task = Assert.Single(peer.Client.FileTransferTasks);
            Assert.True(await peer.Client.CancelFileTransferAsync(task.TaskId, task.ConnectionGeneration));
        }
        finally { gate.Release(); }
        await Assert.ThrowsAsync<RemoteFileTransferCancelledException>(() => send);
        await peer.WaitControlAsync(RemoteControlKind.FileTransferCancel);
        await peer.AssertInputStillWorksAsync();
        Assert.DoesNotContain(peer.Controls, control => control.Kind == RemoteControlKind.FileTransferComplete);
    }

    [Fact]
    public async Task DisconnectDuringUploadDoesNotTurnQueuedDropIntoAnUnhandledTaskCancellation()
    {
        await using var peer = await Peer.StartAsync(Modern);
        string activePath = peer.CreateFile("大文件.bin", 1024 * 1024);
        var active = peer.Client.SendFileToRemoteAsync(activePath);
        var complete = await peer.WaitControlAsync(RemoteControlKind.FileTransferComplete);
        var queued = peer.Client.SendFilesToRemoteDropPasteAsync([peer.CreateFile("queued.txt", 7)], 1);
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Count == 2);
        Assert.Equal(RemoteFileTransferTaskState.Queued, peer.Client.FileTransferTasks[1].State);

        await peer.ReconnectAsync(Modern);
        var queuedError = await Assert.ThrowsAsync<IOException>(() => queued.WaitAsync(peer.Token));
        Assert.Contains("未开始", queuedError.Message);
        var sentError = await Assert.ThrowsAsync<IOException>(() => active.WaitAsync(peer.Token));
        Assert.Contains("保存状态未确认", sentError.Message);
        var previous = peer.Client.FileTransferTasks;
        Assert.All(previous, old => Assert.Equal(RemoteFileTransferTaskState.Failed, old.State));
        Assert.Equal(new FileInfo(activePath).Length, previous[0].BytesTransferred);
        Assert.Equal(0, previous[1].BytesTransferred);
        Assert.DoesNotContain(peer.Controls, item => item.Kind == RemoteControlKind.FileDropPasteBegin);

        var retry = peer.Client.SendFileToRemoteAsync(activePath);
        await peer.WaitUntilAsync(() => peer.Controls.Count(c => c.Kind == RemoteControlKind.FileTransferComplete) == 2);
        var retryComplete = peer.Controls.Last(c => c.Kind == RemoteControlKind.FileTransferComplete);
        Assert.NotEqual(complete.TransferId, retryComplete.TransferId);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(complete.TransferId!, true, "old"));
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(retryComplete.TransferId!, true, "new"));
        await retry.WaitAsync(peer.Token);
        var last = peer.Client.FileTransferTasks.Last();
        Assert.Equal(RemoteFileTransferTaskState.Completed, last.State);
        Assert.Equal("new", last.Destination);
        await peer.AssertInputStillWorksAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationAfterSaveReceiptAffectsOnlyRemainingFiles(bool morePending)
    {
        await using var peer = await Peer.StartAsync(Modern);
        bool? accepted = null;
        peer.Client.FileTransferStatusReceived += (_, message) =>
        {
            if (message != "confirmed") return;
            var snapshot = Assert.Single(peer.Client.FileTransferTasks);
            accepted = peer.Client.CancelFileTransferAsync(snapshot.TaskId, snapshot.ConnectionGeneration)
                .GetAwaiter().GetResult();
        };
        var paths = new List<string> { peer.CreateFile("accepted.bin", 1024) };
        if (morePending) paths.Add(peer.CreateFile("not-started.txt", 32));
        var send = peer.Client.SendFilesToRemoteAsync(paths, 2);
        var complete = await peer.WaitControlAsync(RemoteControlKind.FileTransferComplete);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(complete.TransferId!, true, "confirmed"));
        var result = await send.WaitAsync(peer.Token);
        Assert.Equal(morePending, accepted);
        Assert.Equal(morePending, result.Cancelled);
        Assert.True(result.Results![0].SaveConfirmed);
        Assert.Equal(1, result.SentFiles);
        Assert.Equal(morePending ? 1 : 0, result.FailedFiles);
        if (morePending) Assert.Contains("未开始发送", result.Results[1].Details);
        Assert.Single(peer.Controls, c => c.Kind == RemoteControlKind.FileTransferStart);
        Assert.Equal(morePending ? RemoteFileTransferTaskState.Cancelled : RemoteFileTransferTaskState.Completed,
            Assert.Single(peer.Client.FileTransferTasks).State);
    }

    [Fact]
    public async Task InterruptedLargeDownloadDeletesOnlyPartialAndAllowsSameNameRetryAfterReconnect()
    {
        await using var peer = await Peer.StartAsync(Modern);
        peer.Client.ConfirmRemoteClipboardFileTransfer = (_, _) => true;
        byte[] bytes = new byte[1024 * 1024 + 11];
        new Random(7).NextBytes(bytes);
        const string name = "中文 + 数据.bin";
        async Task BeginAsync(string id, int attempt)
        {
            Assert.True(await peer.Client.RequestRemoteClipboardFilesAsync());
            await peer.WaitUntilAsync(() => peer.Controls.Count(c =>
                c.Kind == RemoteControlKind.FileTransferRequestClipboardFiles) == attempt);
            await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferClipboardFilesPreview(
                [new("文件", "/remote/" + name, name, bytes.Length, "unused")], null));
            await peer.WaitUntilAsync(() => peer.Controls.Count(c =>
                c.Kind == RemoteControlKind.FileTransferConfirmClipboardFiles) == attempt);
            await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStart(id, name, bytes.Length));
        }
        async Task SendChunksAsync(string id, int length)
        {
            const int chunk = RemoteMessageCodec.RecommendedFileTransferChunkBytes;
            for (int offset = 0; offset < length; offset += chunk)
                await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferChunk(id, offset,
                    bytes.AsMemory(offset, Math.Min(chunk, length - offset))));
        }

        var unrelated = peer.CreateFile("keep.txt", 3);
        await BeginAsync("partial", 1);
        await SendChunksAsync("partial", 512 * 1024);
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Single().BytesTransferred == 512 * 1024);
        Assert.Equal(2, Directory.GetFiles(peer.DirectoryPath).Length);
        peer.DropConnection();
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Single().IsTerminal);
        await peer.ReconnectAsync(Modern);
        var failed = Assert.Single(peer.Client.FileTransferTasks);
        Assert.Equal(RemoteFileTransferTaskState.Failed, failed.State);
        Assert.False(failed.CanReuseFiles);
        Assert.Equal(0, peer.ClipboardCommitCount);
        Assert.Equal(unrelated, Assert.Single(Directory.GetFiles(peer.DirectoryPath)));

        await BeginAsync("retry", 2);
        await SendChunksAsync("retry", bytes.Length);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferComplete("retry"));
        var receipt = await peer.WaitControlAsync(RemoteControlKind.FileTransferReceipt);
        Assert.Equal("retry", receipt.TransferId);
        Assert.True(receipt.Success);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferStatus(true, "远端文件回传完成"));
        await peer.WaitUntilAsync(() => peer.Client.FileTransferTasks.Last().IsTerminal);
        var retry = peer.Client.FileTransferTasks.Last();
        Assert.Equal(RemoteFileTransferTaskState.Completed, retry.State);
        Assert.Equal(bytes.Length, retry.BytesTransferred);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(peer.DirectoryPath, name)));
        Assert.Equal(1, peer.ClipboardCommitCount);
        Assert.Equal(2, Directory.GetFiles(peer.DirectoryPath).Length);
        await peer.AssertInputStillWorksAsync();
    }

    [Fact]
    public async Task BatchHistoryKeepsAllSaveReceiptsAfterResultDialogIsGone()
    {
        await using var peer = await Peer.StartAsync(Modern);
        var send = peer.Client.SendFilesToRemoteAsync([peer.CreateFile("first.txt", 3), peer.CreateFile("second.txt", 4)], 2);
        RemoteControlMessage first = await peer.WaitControlAsync(RemoteControlKind.FileTransferComplete);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(first.TransferId!, true, @"已保存：C:\receive\first.txt"));
        await peer.WaitUntilAsync(() => peer.Controls.Count(control => control.Kind == RemoteControlKind.FileTransferComplete) == 2);
        RemoteControlMessage second = peer.Controls.Last(control => control.Kind == RemoteControlKind.FileTransferComplete);
        await peer.SendAsync(RemoteMessageCodec.EncodeFileTransferReceipt(second.TransferId!, true, @"已保存：C:\receive\second.txt"));
        var result = await send.WaitAsync(peer.Token);
        Assert.Equal(2, result.SentFiles);
        var snapshot = Assert.Single(peer.Client.FileTransferTasks);
        Assert.Equal(7, snapshot.BytesTransferred);
        Assert.Equal(7, snapshot.TotalBytes);
        Assert.Equal(2, snapshot.CompletedItems);
        Assert.Contains(@"C:\receive\first.txt", snapshot.Status);
        Assert.Contains(@"C:\receive\second.txt", snapshot.Status);
        Assert.Contains(@"C:\receive\first.txt", snapshot.Destination);
        Assert.Contains(@"C:\receive\second.txt", snapshot.Destination);
    }

    private sealed class Peer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lifetime = new(TimeSpan.FromSeconds(20));
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly SemaphoreSlim _hostWriteGate = new(1, 1);
        private readonly TaskCompletionSource<bool> _deviceReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _host = Task.CompletedTask;
        private NetworkStream? _stream;
        private SecureSession? _session;
        private int _clipboardCommitCount;
        public RemoteViewerClient Client { get; }
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "RemoteDeskTransferTasks-" + Guid.NewGuid().ToString("N"));
        public ConcurrentQueue<RemoteControlMessage> Controls { get; } = new();
        public ConcurrentQueue<RemoteInputCommand> Inputs { get; } = new();
        public event Action<ProtocolMessage>? Received;
        public int ClipboardCommitCount => _clipboardCommitCount;
        public CancellationToken Token => _lifetime.Token;
        public SemaphoreSlim ClientWriteGate => (SemaphoreSlim)typeof(RemoteViewerClient)
            .GetField("_writeLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Client)!;

        private Peer(RemoteViewerClient? attachedClient)
        {
            Directory.CreateDirectory(DirectoryPath);
            Client = attachedClient ?? new RemoteViewerClient(true, () => DirectoryPath,
                _ => { Interlocked.Increment(ref _clipboardCommitCount); return Task.CompletedTask; });
            Client.DeviceInfoReceived += _ => _deviceReady.TrySetResult(true);
        }

        public static async Task<Peer> StartAsync(RemoteDeviceCapabilities capabilities, RemoteViewerClient? attachedClient = null)
        {
            var peer = new Peer(attachedClient);
            peer._listener.Start();
            peer._host = peer.RunHostAsync(capabilities);
            await peer.Client.ConnectAsync("127.0.0.1", ((IPEndPoint)peer._listener.LocalEndpoint).Port,
                "isolated-task-tests", ViewerVideoMode.StableJpeg, peer.Token);
            await peer._deviceReady.Task.WaitAsync(peer.Token);
            return peer;
        }

        public async Task ReconnectAsync(RemoteDeviceCapabilities capabilities)
        {
            await Client.DisconnectAsync();
            await _host.WaitAsync(Token);
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDevice(RemoteDeviceDescriptor _) => ready.TrySetResult(true);
            Client.DeviceInfoReceived += OnDevice;
            try
            {
                _host = RunHostAsync(capabilities);
                await Client.ConnectAsync("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port,
                    "isolated-task-tests", ViewerVideoMode.StableJpeg, Token);
                await ready.Task.WaitAsync(Token);
            }
            finally { Client.DeviceInfoReceived -= OnDevice; }
        }

        private async Task RunHostAsync(RemoteDeviceCapabilities capabilities)
        {
            try
            {
                using TcpClient socket = await _listener.AcceptTcpClientAsync(Token);
                await using NetworkStream stream = socket.GetStream();
                var auth = await Protocol.AuthenticateServerDetailedAsync(stream, "isolated-task-tests", Token);
                Assert.True(auth.IsAuthenticated);
                using SecureSession session = auth.Session!;
                _stream = stream; _session = session;
                if (auth.IsScreenAttachment)
                {
                    var join = await Protocol.ReadMessageAsync(stream, session, Token);
                    Assert.Equal(RemoteControlKind.ScreenAttachmentJoin, RemoteMessageCodec.DecodeControl(join.PayloadMemory).Kind);
                    await SendAsync(RemoteMessageCodec.EncodeScreenAttachmentAccepted());
                }
                await SendAsync(RemoteMessageCodec.EncodeDeviceInfo(new RemoteDeviceDescriptor("task-test", RemoteDevicePlatforms.Windows, capabilities)));
                while (!Token.IsCancellationRequested)
                {
                    ProtocolMessage message = await Protocol.ReadMessageAsync(stream, session, Token);
                    Received?.Invoke(message);
                    if (message.Type == MessageType.Input) Inputs.Enqueue(RemoteMessageCodec.DecodeInput(message.PayloadSpan));
                    else if (message.Type == MessageType.Control)
                        Controls.Enqueue(RemoteMessageCodec.DecodeControl(message.PayloadMemory));
                    else if (message.Type == MessageType.Ping)
                        await Protocol.WriteMessageAsync(stream, MessageType.Pong, ReadOnlyMemory<byte>.Empty, session, _hostWriteGate, Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        }

        public Task SendAsync(byte[] payload) => Protocol.WriteMessageAsync(_stream!, MessageType.Control,
            payload, _session!, _hostWriteGate, Token);

        public void DropConnection() => _stream!.Close();

        public Task SendTrackedFrameAsync(long sequence) =>
            Protocol.WriteTrackedVideoFrameAsync(_stream!, sequence, 640, 480, RemoteFrameFlags.KeyFrame,
                0, 0, new byte[] { 0, 0, 0, 1, 0x65, 0x11 }, _session!, _hostWriteGate, Token);

        public string CreateFile(string name, int size)
        {
            string path = Path.Combine(DirectoryPath, name);
            File.WriteAllBytes(path, new byte[size]);
            return path;
        }

        public async Task WaitUntilAsync(Func<bool> condition)
        {
            while (!condition())
            {
                if (_host.IsFaulted) await _host;
                await Task.Delay(10, Token);
            }
        }

        public async Task<RemoteControlMessage> WaitControlAsync(RemoteControlKind kind)
        {
            await WaitUntilAsync(() => Controls.Any(item => item.Kind == kind));
            return Controls.First(item => item.Kind == kind);
        }

        public async Task AssertInputStillWorksAsync()
        {
            var command = RemoteInputCommand.MouseMove(321, 654);
            await Client.SendInputAsync(command);
            await Client.FlushInputAsync(Token);
            await WaitUntilAsync(() => Inputs.Contains(command));
            Assert.True(Client.IsConnected);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisconnectAsync();
            _lifetime.Cancel();
            _listener.Stop();
            await _host;
            Client.Dispose();
            _hostWriteGate.Dispose();
            _lifetime.Dispose();
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}
