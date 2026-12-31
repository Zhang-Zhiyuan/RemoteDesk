using System.Security.Cryptography;
using System.Text;

namespace RemoteDesk;

// One coordinator per connection. No file enumeration, no unsolicited legacy
// replies, and no clipboard writes after a new local copy or session transition.
internal sealed class ClipboardAutoSyncCoordinator(
    Func<uint> readSequence,
    Func<Task<string>> readText,
    Func<string, Task<bool>> sendText,
    Func<string, Task<RemoteControlMessage?>> getSnapshot,
    Func<string, Func<bool>, Task<uint>> applyText,
    Func<bool> isCurrent)
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sync = new(1, 1);
    private uint _observedSequence = readSequence();
    private string _remoteRevision = "";
    private bool _baselined;
    private enum LocalState { Initial, Synchronized, Oversized }
    private LocalState _localState;
    private long _epoch;

    internal static string Revision(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // Manual Ctrl+C/read-button writes must not be echoed back as a fresh local copy.
    internal void ObserveAppliedText(uint sequence, string text)
    {
        lock (_gate)
        {
            _observedSequence = sequence;
            _remoteRevision = Revision(text);
            _baselined = true;
            _localState = LocalState.Synchronized;
            _epoch++;
        }
    }

    internal async Task<bool> SyncAsync(bool ensureLocalBeforeInput, bool allowLocalPush)
    {
        await _sync.WaitAsync();
        try
        {
            if (!isCurrent()) return false;
            uint sequence = readSequence();
            // Zero means no reliable clipboard sequence on this desktop (for
            // example during locking); it cannot fence an automatic write.
            if (sequence == 0) return false;
            uint observed;
            string revision;
            bool baseline;
            LocalState localState;
            long epoch;
            lock (_gate)
            {
                // Starting on a locked desktop can yield sequence zero. The first
                // readable value is a baseline, not evidence of a new local copy.
                if (_observedSequence == 0) _observedSequence = sequence;
                observed = _observedSequence;
                revision = _remoteRevision;
                baseline = _baselined;
                localState = _localState;
                epoch = _epoch;
            }
            bool Current()
            {
                lock (_gate) return _epoch == epoch && isCurrent();
            }
            bool LocalUnchanged() => Current() && readSequence() == sequence;

            bool localChanged = sequence != observed;
            bool oversized = false;
            if (localChanged || (ensureLocalBeforeInput && localState == LocalState.Initial))
            {
                if (!allowLocalPush) return false;
                string text = await readText();
                if (!LocalUnchanged()) return false;
                oversized = text.Length > RemoteMessageCodec.MaxClipboardSnapshotTextChars;
                if (!oversized && !string.IsNullOrEmpty(text))
                {
                    string localRevision = Revision(text);
                    // A new sequence is a fresh local copy even if its text
                    // matches our previous revision: the peer may have copied
                    // something else since the last snapshot.
                    if ((localChanged || localRevision != revision) && !await sendText(text)) return false;
                    if (!LocalUnchanged()) return false;
                    lock (_gate)
                    {
                        if (_epoch != epoch) return false;
                        _observedSequence = sequence;
                        _remoteRevision = localRevision;
                        _baselined = true;
                        _localState = LocalState.Synchronized;
                    }
                    return true;
                }
                // Ignore the peer's pre-existing text for this local copy. Remember
                // oversize copies so we can poll for a new remote copy without
                // re-reading a large string or reporting it ready for a paste.
                baseline = false;
                lock (_gate)
                {
                    if (_epoch != epoch) return false;
                    _observedSequence = sequence;
                    _baselined = false;
                    _localState = oversized ? LocalState.Oversized : LocalState.Synchronized;
                }
            }
            else if (ensureLocalBeforeInput) return localState != LocalState.Oversized;

            RemoteControlMessage? reply = await getSnapshot(revision);
            if (!Current() || reply is not { Success: true, ClipboardRevision: { } remoteRevision }) return false;
            if (!LocalUnchanged()) return false;
            if (baseline && reply.ClipboardChanged && reply.ClipboardHasText && !string.IsNullOrEmpty(reply.Text))
            {
                uint appliedSequence = await applyText(reply.Text, LocalUnchanged);
                if (!Current()) return false;
                lock (_gate)
                {
                    if (_epoch != epoch) return false;
                    _observedSequence = appliedSequence;
                    _localState = LocalState.Synchronized;
                }
            }
            lock (_gate)
            {
                if (_epoch != epoch) return false;
                // A remote file/image copy after the baseline also takes
                // precedence over pre-session text on the first right click.
                if (baseline && reply.ClipboardChanged && !reply.ClipboardHasText &&
                    _localState == LocalState.Initial)
                    _localState = LocalState.Synchronized;
                _remoteRevision = remoteRevision;
                _baselined = true;
            }
            return !oversized;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or
            System.Runtime.InteropServices.ExternalException or InvalidOperationException or TimeoutException)
        {
            return false;
        }
        finally { _sync.Release(); }
    }
}
