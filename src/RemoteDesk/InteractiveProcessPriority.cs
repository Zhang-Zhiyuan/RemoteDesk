using System.ComponentModel;
using System.Diagnostics;

namespace RemoteDesk;

// The TCP bridge, frame sender and receipt handlers use the thread pool. A
// BelowNormal process can starve all three under load even when FFmpeg and
// its dedicated RTP reader are healthy. Only normalize our own process for
// authenticated desktop sessions, including overlapping viewers and screens.
internal sealed class InteractiveProcessPriority(
    Func<ProcessPriorityClass> read, Action<ProcessPriorityClass> write)
{
    internal static InteractiveProcessPriority Current { get; } = new(
        static () =>
        {
            using var process = Process.GetCurrentProcess();
            return process.PriorityClass;
        },
        static priority =>
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = priority;
        });

    private readonly object _gate = new();
    private int _sessions;
    private bool _changed;

    internal IDisposable Acquire()
    {
        lock (_gate)
        {
            if (_sessions++ == 0)
                _changed = TryChange(ProcessPriorityClass.BelowNormal, ProcessPriorityClass.Normal);
        }
        return new Lease(this);
    }

    private void Release()
    {
        lock (_gate)
        {
            if (--_sessions == 0 && _changed)
            {
                _changed = false;
                TryChange(ProcessPriorityClass.Normal, ProcessPriorityClass.BelowNormal);
            }
        }
    }

    private bool TryChange(ProcessPriorityClass expected, ProcessPriorityClass next)
    {
        try
        {
            if (read() != expected) return false;
            write(next);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class Lease(InteractiveProcessPriority owner) : IDisposable
    {
        private InteractiveProcessPriority? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
