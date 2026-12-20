using System.Diagnostics;

namespace RemoteDesk;

/// <summary>
/// Leaves headroom on a persistently bandwidth-bound TCP video stream. Admission
/// drops independently decodable frames before serialization, never reduces the
/// encoder's per-frame quality and never queues or delays a selected frame.
/// Socket-write occupancy is evidence of pressure, not an RTT measurement.
/// </summary>
internal sealed class ReliableH264FramePacer(int configuredFps, bool enabled, bool adaptiveRelay = false)
{
    internal const double PressureSeconds = 3;
    internal const double RecoverySeconds = 10;
    private readonly int _maximumFps = Math.Clamp(configuredFps, 1, 60);
    private double _pressureSeconds;
    private double _comfortableSeconds;
    private long _nextFrameAt, _lastSourceAt, _proposedNextAt, _retryUntil;
    private readonly bool _probeRelay = enabled && adaptiveRelay && configuredFps > 30;
    private double _cooldownSeconds;
    private int _failedProbes;

    internal int FramesPerSecond { get; private set; } =
        Math.Clamp(configuredFps, 1, enabled && adaptiveRelay ? 30 : 60);
    internal bool IsLimited => enabled && FramesPerSecond < _maximumFps;

    internal bool Observe(TimeSpan elapsed, double actualFps, double averageSocketWriteMilliseconds,
        bool reliableVideo, RelayRateSample feedback = default)
    {
        double seconds = elapsed.TotalSeconds;
        if (!enabled || !reliableVideo || !double.IsFinite(seconds) || seconds <= 0 ||
            !double.IsFinite(actualFps) || actualFps <= 0 ||
            !double.IsFinite(averageSocketWriteMilliseconds) || averageSocketWriteMilliseconds < 0)
        {
            _pressureSeconds = _comfortableSeconds = 0;
            return _probeRelay && FramesPerSecond > 30 && ChangeRate(30);
        }

        // Static/encoder-limited sources and CPU/lock contention are not network
        // pressure. Use only actual socket writes, not total frame-send time.
        double writeOccupancy = actualFps * averageSocketWriteMilliseconds / 1000;
        double evidence = Math.Min(seconds, 1.5);
        if (_probeRelay)
        {
            bool backoff = feedback.Congested || !feedback.Fresh || writeOccupancy >= .40 ||
                feedback.Rejected >= Math.Max(1, actualFps * seconds * .05);
            if (backoff) _cooldownSeconds = Math.Max(_cooldownSeconds, RecoverySeconds);
            else _cooldownSeconds = Math.Max(0, _cooldownSeconds - evidence);
            if (FramesPerSecond > 30 && seconds > 2) return ChangeRate(30);
            if (FramesPerSecond > 30 && backoff)
            {
                // A failed 60 Hz probe need not discard the proven 45 Hz tier.
                // Retain it only when delivery still sustains that rate without
                // a growing queue. Lost feedback or real congestion goes to 30.
                bool keepMiddle = FramesPerSecond > 45 && actualFps >= 45 &&
                    feedback.Fresh && feedback.Receipts >= 10 && writeOccupancy <= .10 &&
                    feedback.PeakRoundTripMs < 150 && feedback.PeakQueueMs < ReliableVideoSendWindow.QueueBudgetMilliseconds &&
                    feedback.Rejected <= actualFps * seconds * .25;
                _failedProbes = Math.Min(3, _failedProbes + 1);
                _cooldownSeconds = RecoverySeconds * _failedProbes;
                return ChangeRate(keepMiddle ? 45 : 30);
            }
            if (FramesPerSecond >= 30 && writeOccupancy < .65)
            {
                // Demand sustained motion and end-to-end evidence before each
                // small trial. Silence and coalesced bursts cannot earn a boost.
                bool ready = _cooldownSeconds == 0 && seconds is >= .75 and <= 2 &&
                    actualFps >= FramesPerSecond * .80 && writeOccupancy <= .10 &&
                    feedback.Fresh && feedback.Receipts >= 10 && feedback.Rejected == 0 &&
                    feedback.PeakRoundTripMs <= 75 && feedback.PeakQueueMs <= 50;
                _pressureSeconds = 0;
                _comfortableSeconds = ready ? _comfortableSeconds + evidence : 0;
                if (!IsLimited && _comfortableSeconds >= RecoverySeconds) _failedProbes = 0;
                return IsLimited && _comfortableSeconds >= 4 && ChangeRate(FramesPerSecond + 15);
            }
        }
        // After a successful reduction, a one-FPS recovery probe can refill
        // the queues while still delivering almost every requested frame.
        // Do not demand another 10% FPS loss before restoring headroom.
        bool congested = writeOccupancy >= 0.65 &&
            (IsLimited && (!_probeRelay || FramesPerSecond < 30) || actualFps < FramesPerSecond * 0.90);
        _pressureSeconds = congested ? _pressureSeconds + evidence : 0;
        if (_pressureSeconds >= PressureSeconds)
        {
            int next = Math.Clamp((int)Math.Floor(actualFps * 0.85), 1, FramesPerSecond);
            if (next < FramesPerSecond) return ChangeRate(next);
        }

        bool comfortable = IsLimited && (!_probeRelay || FramesPerSecond < 30) &&
            actualFps >= FramesPerSecond * 0.90 && writeOccupancy <= 0.10;
        _comfortableSeconds = comfortable ? _comfortableSeconds + evidence : 0;
        // Slow, one-FPS probes avoid repeatedly refilling the TCP/TLS/relay
        // queues. No assumption that a fast small write proves spare bandwidth.
        return _comfortableSeconds >= RecoverySeconds && ChangeRate(FramesPerSecond + 1);
    }

    // Only the single capture loop owns this clock. A candidate may still lose
    // admission to control traffic or the receiver window. Only CommitFrame
    // consumes its slot. A fresh frame may replace it without waiting a period.
    internal bool IsRetry { get; private set; }

    internal bool TryBeginFrame(long timestamp, bool recoveryRequested = false)
    {
        if (_probeRelay)
        {
            if (_lastSourceAt > 0 && timestamp - _lastSourceAt >= Stopwatch.Frequency * 2)
                ChangeRate(Math.Min(30, FramesPerSecond));
            _lastSourceAt = timestamp;
        }
        if (!IsLimited) return true; // Healthy capture clocks are not paced twice.
        if (timestamp <= 0) throw new ArgumentOutOfRangeException(nameof(timestamp));
        // A 60 Hz capture clock can straddle every other 30 Hz deadline by
        // fractions of a millisecond. Keep the phase instead of alternating
        // 16 and 50 ms gaps. Never add the tolerance to the next deadline.
        long tolerance = _probeRelay && FramesPerSecond >= 30 ? Stopwatch.Frequency / 1000 : 0;
        if (!recoveryRequested && _nextFrameAt - timestamp > tolerance) return false;
        long interval = Math.Max(1, Stopwatch.Frequency / FramesPerSecond);
        IsRetry = _retryUntil - timestamp > tolerance;
        if (!IsRetry) _retryUntil = timestamp + interval;
        // After a refusal or a long gap, start a new period at the accepted
        // frame. Never spend accumulated credit in a burst.
        bool rebase = recoveryRequested || _nextFrameAt == 0 || _proposedNextAt != 0 ||
            timestamp - _nextFrameAt >= interval;
        _proposedNextAt = (rebase ? timestamp : _nextFrameAt) + interval;
        return true;
    }

    internal void CommitFrame()
    {
        _nextFrameAt = _proposedNextAt;
        _proposedNextAt = _retryUntil = 0;
        IsRetry = false;
    }

    private bool ChangeRate(int fps)
    {
        FramesPerSecond = Math.Clamp(fps, 1, _maximumFps);
        _pressureSeconds = _comfortableSeconds = 0;
        _nextFrameAt = _proposedNextAt = _retryUntil = 0;
        IsRetry = false;
        return true;
    }
}
