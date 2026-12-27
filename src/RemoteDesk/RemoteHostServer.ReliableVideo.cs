using System.Net.Sockets;

namespace RemoteDesk;

internal sealed partial class RemoteHostServer
{
    private static string DescribeReliableVideoWindow(ViewerSessionState viewer) =>
        viewer.Capabilities.HasFlag(RemoteDeviceCapabilities.ReliableVideoFeedback)
            ? FormatReliableVideoWindow(viewer.ReliableVideo.TakeDiagnostics(VideoFeedbackClock.NowMilliseconds))
            : string.Empty;

    internal static string FormatReliableVideoWindow(ReliableVideoWindowDiagnostics window)
    {
        string receipt = window.LastReceiptAgeMilliseconds is not long age
            ? "尚未收到回执"
            : window.NewReceipts == 0
                ? $"无新回执，上次距今 {age}ms"
                : $"新增回执 {window.NewReceipts} 次，最近距今 {age}ms";
        return $"，收帧回执 {window.LastRoundTripMilliseconds:F0}ms，未确认 {window.PendingBytes / 1024}KiB/{window.PendingFrames} 帧，发送前跳过 {window.DroppedFrames} 帧，{receipt}，最早未确认帧已等 {window.OldestPendingMilliseconds}ms";
    }

    private static async Task<ProtocolFrameWriteTimings?> WriteReliableH264Async(NetworkStream stream,
        ViewerSessionState viewer, int width, int height, RemoteFrameFlags flags,
        double captureMs, double encodeMs, ReadOnlyMemory<byte> bytes, SecureSession session,
        SemaphoreSlim writeLock, CancellationToken token, bool independentFrames = true, bool highRateTrial = false,
        bool retry = false)
    {
        if (independentFrames && viewer.Capabilities.HasFlag(RemoteDeviceCapabilities.ReliableVideoFeedback))
        {
            if (!viewer.ReliableVideo.TryReserve(checked(bytes.Length + ReliableVideoFeedbackProtocol.FrameOverhead),
                    VideoFeedbackClock.NowMilliseconds, out long sequence, highRateTrial, retry)) return null;
            return await Protocol.WriteTrackedVideoFrameAsync(stream, sequence, width, height, flags,
                captureMs, encodeMs, bytes, session, writeLock, token).ConfigureAwait(false);
        }
        return await Protocol.WriteVideoFrameMessageAsync(stream, width, height, RemoteFrameEncoding.H264AnnexB,
            flags, captureMs, encodeMs, bytes, session, writeLock, token).ConfigureAwait(false);
    }
}
