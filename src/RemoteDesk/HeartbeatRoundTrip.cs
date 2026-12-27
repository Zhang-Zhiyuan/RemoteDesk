using System.Diagnostics;

namespace RemoteDesk;

// One tracker per connection. Pongs carry no ID and the host may coalesce
// replies. Keep sending keepalives, but don't report an old Pong against a
// newer Ping when more than one request was outstanding.
internal sealed class HeartbeatRoundTrip
{
    private readonly object _gate = new();
    private long? _sent;
    private bool _ambiguous;

    internal void Sent(long timestamp)
    {
        lock (_gate)
        {
            _ambiguous = _sent.HasValue;
            _sent = timestamp;
        }
    }

    internal TimeSpan? Received(long timestamp)
    {
        lock (_gate)
        {
            long? sent = _sent;
            _sent = null;
            return _ambiguous || sent is not long start || timestamp < start
                ? null : Stopwatch.GetElapsedTime(start, timestamp);
        }
    }
}
