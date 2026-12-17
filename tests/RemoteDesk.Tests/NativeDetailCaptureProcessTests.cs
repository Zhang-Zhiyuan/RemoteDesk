using System.Diagnostics;
using System.Drawing;
using RemoteDesk.NativeDetail;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class NativeDetailCaptureProcessTests
{
    private static readonly NativeCaptureProfile Profile = new(
        new WindowsDesktopDuplicationTarget(0, 1, 0x10de, "adapter", "left", new Rectangle(-3840, 0, 3840, 2160)),
        1, new Size(1920, 1080), 60, 18_000_000);
    private static readonly DetailContext Context = new(1, 1, 3840, 2160);

    [Theory]
    [InlineData(7, false, true, false, 0, true)]
    [InlineData(7, false, true, false, 100, true)]
    [InlineData(8, false, true, false, 20, false)]
    [InlineData(7, true, true, false, 20, false)]
    [InlineData(7, false, false, false, 20, false)]
    [InlineData(7, false, true, true, 20, false)]
    [InlineData(7, false, true, false, 101, false)]
    [InlineData(7, false, true, false, -1, false)]
    public void HandoffAcceptsOnlyLiveFramesUntilReplacementIsReady(int generation, bool paused,
        bool available, bool started, int ageMs, bool expected)
    {
        Assert.Equal(expected, RemoteHostServer.CanSendHandoffFrame(generation, 7, paused, available,
            started, TimeSpan.FromMilliseconds(ageMs)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(14)]
    [InlineData(29)]
    public void CoalescedReceiptReleasesCreditEvenWithinOneWindowsClockTick(int delay)
    {
        long origin = Stopwatch.Frequency * 30L;
        long start = VideoFeedbackClock.MillisecondsAt(origin);
        long end = VideoFeedbackClock.MillisecondsAt(origin + Stopwatch.Frequency * delay / 1000L);
        Assert.InRange(end - start, delay - 1L, delay + 1L);

        var window = new ReliableVideoSendWindow();
        Assert.True(window.TryReserve(4096, start, out long sequence));
        Assert.False(window.Observe(new(sequence, 4096, delay + 5), end));
        Assert.True(window.Observe(new(sequence, 4096, delay), end));
        Assert.True(window.TryReserve(4096, end + 100, out _));

        var link = new NativeDetailLinkBudget();
        link.BeginCapture();
        link.RecordSent(Context, 1, 4096, start);
        var receipt = new NativeDetailFeedback(Context, 1, 1, 4096, AcknowledgementDelayMilliseconds: delay);
        Assert.False(link.Observe(receipt with { AcknowledgementDelayMilliseconds = delay + 5 }, end));
        Assert.True(link.Observe(receipt, end));
        Assert.Equal(4096, link.AcknowledgedBytes);
    }

    [Fact]
    public async Task WorkerPreservesDesktopGeometryAndPagedTileFeedback()
    {
        using var pipe = new MemoryStream();
        var start = new NativeDetailCaptureWorker.Start(Profile, 134);
        var control = new NativeDetailCaptureWorker.Control(
            new(Context, new DetailRect(0, 0, 3840, 2160), true, true),
            new NativeDetailFeedback(Context, 144, 143, 190000, 0xFF, 3) { TilePage = 2 }, 1100, true, true, false);
        await NativeDetailCaptureWorker.WriteHeaderAsync(pipe, start, default);
        await NativeDetailCaptureWorker.WriteHeaderAsync(pipe, control, default);
        pipe.Position = 0;
        Assert.Equal(start, await NativeDetailCaptureWorker.ReadHeaderAsync<NativeDetailCaptureWorker.Start>(pipe, default));
        Assert.Equal(control, await NativeDetailCaptureWorker.ReadControlAsync(pipe, Profile, default));
        Assert.Equal(pipe.Length, pipe.Position);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(16385)]
    [InlineData(int.MaxValue)]
    public async Task InvalidLengthIsRejectedBeforeReadingBody(int length)
    {
        using var pipe = new MemoryStream(BitConverter.GetBytes(length));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeDetailCaptureWorker.ReadHeaderAsync<NativeDetailCaptureWorker.Packet>(pipe, default));
    }

    [Fact]
    public async Task WorkerExitMidPacketEndsRead()
    {
        using var pipe = new MemoryStream(BitConverter.GetBytes(256));
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            NativeDetailCaptureWorker.ReadHeaderAsync<NativeDetailCaptureWorker.Packet>(pipe, default));
    }

    [Theory]
    [InlineData(false, 3840)]
    [InlineData(true, 1920)]
    public async Task RetiredAndResizedRequestsCannotReuseCapture(bool enabled, int width)
    {
        using var pipe = new MemoryStream();
        var request = new NativeDetailRequest(Context with { Width = width }, new DetailRect(0, 0, width, 2160), enabled);
        var control = new NativeDetailCaptureWorker.Control(request, null, 0, false, false, false);
        await NativeDetailCaptureWorker.WriteHeaderAsync(pipe, control, default);
        pipe.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeDetailCaptureWorker.ReadControlAsync(pipe, Profile, default));
    }
}
