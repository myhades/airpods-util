namespace AirPodsUtility.Host.Core;

// Serialized by the coordinator. A promotion extends the existing attempt
// and keeps its token, so the radio receives only one request.
internal sealed class ConnectionAttempts
{
    private readonly Dictionary<ulong, CancellationTokenSource> _pending = [];
    private readonly HashSet<ulong> _cancelled = [];
    internal IReadOnlyCollection<ulong> Pending => _pending.Keys;
    internal IReadOnlySet<ulong> Cancelled => _cancelled;

    internal static int Remaining(long deadline) =>
        (int)Math.Clamp(deadline - Environment.TickCount64, 0, MediaReturnCycle.TimeoutMs);

    internal CancellationTokenSource? Begin(ulong address, long deadline)
    {
        if (_pending.ContainsKey(address)) return null;
        _cancelled.Remove(address);
        return _pending[address] = new CancellationTokenSource(Remaining(deadline));
    }

    internal void Renew(ulong address, long deadline)
    {
        if (_pending.TryGetValue(address, out var pending) && !pending.IsCancellationRequested)
            pending.CancelAfter(Remaining(deadline));
    }

    internal void Cancel(ulong address)
    {
        if (!_pending.ContainsKey(address)) return;
        _cancelled.Add(address);
        Abort(address);
    }

    internal void Abort(ulong address) => _pending.GetValueOrDefault(address)?.Cancel();
    internal void AbortAll()
    {
        foreach (var pending in _pending.Values.ToArray()) pending.Cancel();
    }

    internal bool End(ulong address)
    {
        _pending.Remove(address);
        return _cancelled.Remove(address);
    }
}
