namespace RemoteDesk;

internal sealed partial class RemoteViewerClient
{
    // Independent windows have separate transports, queues and held inputs.
    // Only the user's pause preference is shared across the current screens.
    private readonly HashSet<RemoteViewerClient> _inputScreens;
    private int _localInputPaused;
    private long _localInputIntentRevision;
    private long _dropTargetRevision;
    internal long DropTargetRevision => Interlocked.Read(ref _dropTargetRevision);
    internal void InvalidateDropTarget() => Interlocked.Increment(ref _dropTargetRevision);
    internal bool IsDropTargetCurrent(long revision) =>
        !IsLocalInputPaused && !ScreenSelectionPending && DropTargetRevision == revision;
    // Only commands admitted to the encrypted writer are held. Queue-only downs are
    // discarded on pause; an already encoded down gets a matching reliable up next.
    private readonly Dictionary<RemotePhysicalKey, RemoteInputCommand> _localHeldKeys = [];
    private readonly Dictionary<RemoteMouseButton, RemoteInputCommand> _localHeldButtons = [];
    private RemoteInputCommand? _localLastPointerInput;

    public bool IsLocalInputPaused => Volatile.Read(ref _localInputPaused) != 0;
    public event Action<bool>? LocalInputPausedChanged;

    public void SetLocalInputPaused(bool paused)
    {
        RemoteViewerClient[] screens;
        lock (_inputScreens)
        {
            if (!_inputScreens.Contains(this) || IsLocalInputPaused == paused) return;
            screens = _inputScreens.ToArray();
            foreach (var screen in screens) screen.ApplyLocalInputPause(paused);
        }
        // UI subscribers can query or close other windows. Notify only after
        // every queue has transitioned and all input locks have been released.
        foreach (var screen in screens)
            if (screen.IsLocalInputPaused == paused) screen.LocalInputPausedChanged?.Invoke(paused);
    }

    private void ApplyLocalInputPause(bool paused)
    {
        lock (_inputLock)
        {
            Volatile.Write(ref _localInputPaused, paused ? 1 : 0);
            Interlocked.Increment(ref _localInputIntentRevision);
            InvalidateDropTarget();
            if (paused)
            {
                Volatile.Read(ref _idleH264Refresh)?.CancelInput();
                _lowLatencyVideoTransport?.DiscardPendingMouseMove();
                Interlocked.Increment(ref _mouseRouteGeneration);
            }
            // An old batch may already be waiting on the writer. Rebuild releases on
            // both transitions from downs admitted to that writer under this same lock.
            while (_inputQueue.TryDequeue(out var previous))
            {
                if (IsReliablePointerInput(previous))
                    _pendingReliablePointerInputs = Math.Max(0, _pendingReliablePointerInputs - 1);
            }
            int capacity = Math.Max(MaxQueuedInputs, _localHeldKeys.Count + _localHeldButtons.Count);
            foreach (var key in _localHeldKeys.Values)
                _inputQueue.Enqueue(key with { Kind = RemoteInputKind.KeyUp }, capacity);
            foreach (var button in _localHeldButtons.Values)
            {
                _inputQueue.Enqueue(button with
                {
                    Kind = RemoteInputKind.MouseUp,
                    X = _localLastPointerInput?.X ?? button.X,
                    Y = _localLastPointerInput?.Y ?? button.Y
                }, capacity);
                _pendingReliablePointerInputs++;
            }
            if (!_inputWriteInProgress && _inputQueue.Count == 0)
            {
                foreach (var waiter in _inputFlushWaiters) waiter.TrySetResult(true);
                _inputFlushWaiters.Clear();
            }
        }
        ReleaseInputLoop();
    }

    private static bool IsLocalInputRelease(RemoteInputCommand command) =>
        command.Kind is RemoteInputKind.KeyUp or RemoteInputKind.MouseUp;

    // Track admitted pointer intent on both TCP and UDP routes. A pause release,
    // like the viewer's ownership cleanup, must use the latest pointer position,
    // not the old down position (MouseUp itself also moves the remote pointer).
    private void ObserveLocalPointerInput(RemoteInputCommand command)
    {
        if (command.Kind is RemoteInputKind.MouseMove or RemoteInputKind.MouseDown or
            RemoteInputKind.MouseUp or RemoteInputKind.MouseWheel)
            _localLastPointerInput = command;
    }

    private bool IsLocalInputIntentCurrent(long revision) =>
        !IsLocalInputPaused && Interlocked.Read(ref _localInputIntentRevision) == revision;

    internal bool TryQueueDropFocusClick(Point point, long expectedGeneration, long targetRevision)
    {
        CancellationTokenSource? owner = _cancellationTokenSource;
        lock (_inputLock)
        {
            // Do not send a lone MouseUp (which also moves the pointer) if
            // selection is pending or the queue cannot accept a full click.
            if (_inputConnectionGeneration != expectedGeneration || !CanQueueInput(owner) ||
                !IsDropTargetCurrent(targetRevision) ||
                _inputQueue.Count > MaxQueuedInputs - 2 ||
                !TryQueueInputLocked(RemoteInputCommand.MouseDown(RemoteMouseButton.Left, point.X, point.Y)))
                return false;

            // The same lock fences pause, screen selection and queue capacity.
            TryQueueInputLocked(RemoteInputCommand.MouseUp(RemoteMouseButton.Left, point.X, point.Y));
        }
        ReleaseInputLoop();
        return true;
    }

    private bool AdmitInputToWire(RemoteInputCommand command, long generation,
        long intentRevision, long mouseRouteGeneration)
    {
        lock (_inputLock)
        {
            if (generation != _inputConnectionGeneration || intentRevision != _localInputIntentRevision ||
                (IsLocalInputPaused && !IsLocalInputRelease(command)) ||
                (command.Kind == RemoteInputKind.MouseMove && mouseRouteGeneration != Interlocked.Read(ref _mouseRouteGeneration)))
                return false;
            switch (command.Kind)
            {
                case RemoteInputKind.KeyDown:
                    _localHeldKeys[RemoteKeyboardInput.PhysicalKey(command)] = command;
                    break;
                case RemoteInputKind.KeyUp:
                    foreach (RemotePhysicalKey key in _localHeldKeys.Where(pair =>
                        pair.Key == RemoteKeyboardInput.PhysicalKey(command) ||
                        RemoteKeyboardInput.MatchesLegacyRelease(pair.Value, command)).Select(pair => pair.Key).ToArray())
                        _localHeldKeys.Remove(key);
                    break;
                case RemoteInputKind.MouseDown:
                    _localHeldButtons[command.Button] = command;
                    break;
                case RemoteInputKind.MouseUp:
                    _localHeldButtons.Remove(command.Button);
                    break;
            }
            return true;
        }
    }
}
