using AirPodsUtility.Host.Audio;

namespace AirPodsUtility.Host.Ui;

// UI-thread owner of one fallback endpoint. A token identifies an attempt,
// not just an address. Old continuations cannot finish a newer operation.
internal sealed class MediaReturnCycle(ulong address)
{
    internal enum Phase { Preparing, Armed, Retiring, Watching, PassiveJoin, Returning, Pausing, Closed }
    internal Phase State { get; private set; } = Phase.Preparing;
    internal ulong Address { get; } = address;
    internal StandbyOutput? Output { get; private set; }
    internal StandbyOutput Prepare()
    {
        if (State != Phase.Preparing || Output != null) throw new InvalidOperationException("Fallback already prepared");
        return Output = new StandbyOutput(Address);
    }
    internal bool Preparing => State == Phase.Preparing;
    internal void Prepared() { if (Preparing) Arm(_epoch); }
    internal Task<string?>? Connection { get; private set; }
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
        Deadline = 0;
        Connection = null;
        Enter(Phase.Armed);
    }

    internal int Retire() => State == Phase.Armed ? Enter(Phase.Retiring) : -1;
    internal bool BeginWatch()
    {
        if (State is not (Phase.Armed or Phase.Retiring or Phase.Preparing or Phase.Watching)) return false;
        Enter(Phase.Watching);
        return true;
    }

    internal void EndWatch()
    {
        if (State == Phase.Watching) Arm(_epoch);
    }

    internal int Join(Func<Task<string?>> connect)
    {
        if (State != Phase.Watching) return -1;
        int token = Enter(Phase.PassiveJoin);
        var task = connect();
        if (Current(token)) Connection = task;
        return token;
    }

    internal void EndJoin(int token)
    {
        if (!Current(token) || State != Phase.PassiveJoin) return;
        Connection = null;
        Enter(Phase.Watching);
    }

    internal int Return(long deadline)
    {
        if (State is not (Phase.Watching or Phase.PassiveJoin)) return -1;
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
        Connection = null;
        Deadline = 0;
        Enter(Phase.Closed);
    }
}
