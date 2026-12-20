using System.Diagnostics;
using RemoteDesk.NativeDetail;

namespace RemoteDesk;

// Owned by the capture thread. Never reduce polling for new desktop pixels.
internal sealed class NativeDetailCadence(NativeDetailRequest request)
{
    internal NativeDetailRequest Request { get; } = request;
    internal int[] Tiles { get; } = NativeDetailCaptureWorker.SelectTiles(request);
    private readonly long[] _confirmed = new long[request.Context.TileCount];
    private long _completeSince, _lastReceipt, _publishedAt;

    internal void Acknowledge(NativeDetailFeedback receipt, DetailManifest manifest, long now)
    {
        if (receipt.Context != Request.Context || manifest.Context != Request.Context ||
            receipt.PresentedSequence != manifest.Sequence || receipt.TilePage is < 0 or > 2) return;
        int start = receipt.TilePage * 64;
        if (start >= Tiles.Length) return;
        _lastReceipt = now;
        for (int i = start; i < Math.Min(Tiles.Length, start + 64); i++)
        {
            int tile = Tiles[i];
            _confirmed[tile] = (receipt.CachedTileMask & (1UL << (i - start))) != 0 ? manifest[tile] : 0;
        }
    }

    internal bool Confirmed(int tile, long version) => _confirmed[tile] == version;

    private bool Settled(long now, long inputAt) =>
        _completeSince != 0 && inputAt < _completeSince &&
        now - _completeSince >= Stopwatch.Frequency && now - _lastReceipt <= Stopwatch.Frequency;

    internal bool RepeatDue(long now, long lastSubmitAt, long inputAt)
    {
        if (!Request.Extended) return true;
        // Use the same clock as ShouldPublish. A discarded identical redraw
        // must not defer the next heartbeat by a second interval.
        return Settled(now, inputAt)
            ? now - _publishedAt >= Stopwatch.Frequency / 4
            : now - lastSubmitAt >= Stopwatch.Frequency / 11;
    }

    internal bool ShouldPublish(NativeSurfaceManifest frame, long now, long inputAt)
    {
        if (!Request.Extended) return true;
        bool complete = Tiles.Length > 0 && now - _lastReceipt <= Stopwatch.Frequency;
        if (complete)
            foreach (int tile in Tiles)
                if (!Confirmed(tile, frame[tile])) { complete = false; break; }

        // A receipt proves cache admission. Allow another second of presentations
        // for GPU uploads before reducing independent base refreshes to 4 Hz.
        if (!complete) _completeSince = 0;
        else if (inputAt >= _completeSince) _completeSince = now;

        // Some compositors continuously repaint a static desktop. Suppress an
        // encoded IDR only if every pixel was covered by the GPU comparison.
        // A changed tile or a missing GPU result gets a new version immediately.
        if (Tiles.Length == frame.Count && Settled(now, inputAt) &&
            now - _publishedAt < Stopwatch.Frequency / 4) return false;
        _publishedAt = now;
        return true;
    }
}
