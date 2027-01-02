using AirPodsUtility.Host.Audio;

namespace AirPodsUtility.Host.Core;

// Coordinator-context owner of one fallback endpoint. A token identifies an attempt,
// not just an address. Old continuations cannot finish a newer operation.
internal sealed class MediaReturnCycle(ulong address)
{
    internal enum Phase { Preparing, Armed, Retiring, Watching, Returning, Pausing, Closed }
    internal Phase State { get; private set; } = Phase.Preparing;
    internal ulong Address { get; } = address;
    internal StandbyOutput? Output { get; private set; }
    internal StandbyOutput Prepare()
    {
        if (State != Phase.Preparing || Output != null) throw new InvalidOperationException("Fallback already prepared");
        return Output = new StandbyOutput(Address);
    }
    // A render notification and Connect completion can race. Share their
    // work only within the same control session and fallback selection.
    private AudioRoute? _restoringRoute;
    private Task _transfer = Task.CompletedTask;
    internal Task RestoreAsync(AudioRoute route, Func<Task> transfer)
    {
        if (State is Phase.Pausing or Phase.Closed) return Task.CompletedTask;
        if (_restoringRoute == route) return _transfer;
        _restoringRoute = route;
        return _transfer = TransferAfterAsync(_transfer, route, transfer);
    }

    private async Task TransferAfterAsync(Task previous, AudioRoute route, Func<Task> transfer)
    {
        // A replaced session must release its prime before its successor
        // selects an endpoint. Its failure is reported by the original caller.
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (_restoringRoute == route && State is not (Phase.Pausing or Phase.Closed))
            await transfer();
    }

    internal bool Preparing => State == Phase.Preparing;
    internal void Prepared() { if (Preparing) Arm(_epoch); }
    internal bool Promoted { get; private set; }
    // The player's deadline includes waiting for a usable sighting. Only a
    // real link or a dispatched connection request warrants a connecting HUD.
    internal bool Connecting { get; private set; }
    internal bool CanRequest(long now, bool nearby, long lastRequest) =>
        State == Phase.Returning && now < Deadline && !Result.IsCompleted &&
        (Promoted || nearby && now - lastRequest >= TimeoutMs);
    internal bool StartConnection(int token, long now)
    {
        if (!Current(token) || State != Phase.Returning || Connecting || now >= Deadline) return false;
        Connecting = true;
        return true;
    }
    internal int Epoch => _epoch;
    internal const int TimeoutMs = 6000;
    internal long Deadline { get; private set; }
    private TaskCompletionSource<bool>? _result;
    internal Task<bool> Result => _result?.Task ?? Task.FromResult(false);
    internal bool Restored(long now)
    {
        return State == Phase.Returning && now < Deadline && _result?.TrySetResult(true) == true;
    }
    private int _epoch;
    internal bool Current(int token) => token == _epoch && State != Phase.Closed;

    private int Enter(Phase phase)
    {
        State = phase;
        return ++_epoch;
    }

    internal void Arm(int token)
    {
        if (!Current(token)) return;
        Connecting = false;
        Deadline = 0;
        Promoted = false;
        Enter(Phase.Armed);
    }

    internal int Retire() => State == Phase.Armed ? Enter(Phase.Retiring) : -1;
    // Retiring waits for link-loss classification. Once a bud swap is
    // confirmed, this idle grace period must not veto the one rejoin.
    internal bool CanPrepare(bool active, bool restoring) =>
        !active && (State is Phase.Watching or Phase.Armed || restoring && State == Phase.Retiring);

    internal bool CanFollowRender => State is Phase.Armed or Phase.Retiring;
    internal bool BeginWatch()
    {
        if (State is not (Phase.Armed or Phase.Retiring or Phase.Preparing or Phase.Watching)) return false;
        _restoringRoute = null;
        Enter(Phase.Watching);
        return true;
    }

    // An ACL and even a control session can precede usable audio. Stop
    // accepting new edges only when the physical transfer takes ownership.
    internal bool CanWatch(ulong? shown, bool pending) =>
        State == Phase.Watching && (shown == null || shown == Address) && !pending;

    internal void EndWatch()
    {
        if (State == Phase.Watching) Arm(_epoch);
    }

    internal bool Promote(long now)
    {
        if (State != Phase.Returning || Promoted || now >= Deadline || Result.IsCompleted) return false;
        Promoted = true;
        Deadline = now + TimeoutMs;
        return true;
    }

    internal int Return(long deadline)
    {
        if (State != Phase.Watching) return -1;
        _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Deadline = deadline;
        return Enter(Phase.Returning);
    }

    internal void Pause(int token)
    {
        if (!Current(token) || State != Phase.Returning) return;
        if (_result?.TrySetResult(false) != true) return;
        State = Phase.Pausing;
        Deadline = 0;
    }

    internal void Close()
    {
        _result?.TrySetResult(false);
        Connecting = false;
        Promoted = false;
        Deadline = 0;
        Enter(Phase.Closed);
    }
}
