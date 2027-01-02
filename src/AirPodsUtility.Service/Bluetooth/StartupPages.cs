namespace AirPodsUtility.Service;

// HCI has no "user clicked" flag. Guard a bounded startup window and the contiguous
// reconnect sweep after page scan turns on. No running timer or queued replay.
// Other peers pass through and merely define the end of one page attempt.
internal sealed class StartupPages
{
    private long _until = -1, _next = -1;
    private ulong _pending, _pendingName;
    private bool _suppressed;
    private bool _enabled, _first, _late;
    private const int FirstPageMs = 3000, EarlyPageMs = 1000, NextPageMs = 20;

    // A client request may sit behind other peers in the Windows paging queue.
    // Scope the exception to the requesting pipe, independent of scan changes.
    private readonly Dictionary<ulong, object> _intents = new();
    internal void BeginConnect(ulong peer, object owner) => _intents[peer] = owner;
    internal void EndConnect(ulong peer, object owner)
    {
        if (_intents.GetValueOrDefault(peer) == owner) _intents.Remove(peer);
    }

    internal void Reset()
    {
        _enabled = false;
        End();
    }

    internal void Scan(bool enabled, long now)
    {
        if (!enabled) Reset();
        else if (!_enabled)
        {
            _enabled = _first = true;
            _until = now + FirstPageMs;
        }
    }

    internal void Complete(ulong peer, long now, byte status = 0)
    {
        if (_pending == 0 || _pending != peer) return;
        _pending = 0;
        if (_late && status != 0x04)
        {
            _late = false;
            return;
        }
        _late = false;
        _next = now + NextPageMs;
    }

    // A Remote Name Request also occupies the controller's paging queue.
    // Only the matching timeout after a suppressed page can continue a sweep.
    internal void CompleteName(ulong peer, long now, byte status)
    {
        if (_pendingName == 0 || _pendingName != peer) return;
        _pendingName = 0;
        if (status == 0x04) _next = now + NextPageMs;
    }

    internal void CancelName() => _pendingName = 0;

    internal void End()
    {
        _first = _late = _suppressed = false;
        _pending = _pendingName = 0;
        _until = _next = -1;
    }

    internal bool Skip(ulong peer, bool nameOnly, bool eligible, long now)
    {
        if (eligible && _intents.ContainsKey(peer)) return false;
        bool first = _first;
        _first = false;
        if (peer == 0) return false;
        if (!ShouldObserve(now)) return false;
        // A delayed first page for another peer is weak evidence. Continue
        // its batch only on page timeout, never on a successful connection.
        if (first && !eligible && !nameOnly)
            _late = now > _until - FirstPageMs + EarlyPageMs;
        // A rejected Create Connection may immediately cause a name query
        // and another Create Connection. Neither extends the deadline.
        if (eligible)
        {
            if (!nameOnly) _suppressed = true;
            return true;
        }
        if (nameOnly)
        {
            if (_suppressed) _pendingName = peer;
        }
        else
        {
            _pending = peer;
            _next = -1;
        }
        return false;
    }

    internal bool ShouldObserve(long now) => now <= _until || now <= _next;
}
