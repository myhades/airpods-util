namespace AirPodsUtility.Service;

// One per ACL. Observations from a retired control channel cannot authorize
// a transfer, advertise a player or satisfy an outstanding request.
internal sealed class LinkRouting
{
    internal RoutingState? Current { get; private set; }
    internal long HandoffUntil { get; private set; }
    internal long IncomingUntil { get; private set; }
    internal bool YieldedSlot { get; private set; }
    internal long ChangedAt { get; private set; }
    internal ulong? Source { get; private set; }
    // Per host policy survives a control channel replacement on this ACL.
    private byte _activity = 2;
    private long _idleAt;

    internal bool ObserveActivity(ReadOnlySpan<byte> packet, long now)
    {
        if (packet.Length != 12 || !packet[..11].SequenceEqual("\x04\0\x04\0\x44\0\x04\0\x02\0\x03"u8) ||
            packet[11] is not (1 or 2 or 6 or 7 or 8) || packet[11] == _activity) return false;
        _activity = packet[11];
        _idleAt = now;
        return true;
    }

    internal byte[] Identity(ulong local, RoutingState route, long now, bool initial = true) =>
        SmartRouting.Identity(local, route.Peer, _activity == 1 ? (int)((now - _idleAt) / 1000) : 0,
            route.MacLabel, _activity, initial);

    internal bool LastConnectedOnly { get; set; }
    internal bool AllowsPlayback(ulong local, long now) =>
        !LastConnectedOnly || Current is not { } pair || pair.Switching(now) ||
        !pair.Yielding && (local != 0 && Source == local || pair.OwnsAudio && Source != pair.Peer);

    internal bool Call { get; private set; }
    private long _stamp = -1;
    // A peer joining an established local connection must never be treated
    // as a local START that outran control negotiation.
    private bool _seenConnected;
    internal bool InitialDual { get; private set; }
    private ulong _lastPeer;
    private (ulong Peer, RoutingAnnouncement.Protection Guard)? _prior;

    internal void ControlLost()
    {
        if (Current != null) _prior = (Current.Peer, Current.Deadlines);
        Current = null;
        Source = null;
        Call = YieldedSlot = false;
        HandoffUntil = IncomingUntil = 0;
        _stamp = -1;
        _lastPeer = 0;
    }

    internal void ObserveSource(ulong address, int state, long now)
    {
        ulong source = state == 2 ? address : 0;
        bool call = state is not (0 or 2);
        if (Source != source || Call != call) ChangedAt = now;
        Source = source;
        Call = call;
        if (Current != null) Current.Call = call;
    }

    internal bool ObserveHosts(TiPiTable.Snapshot hosts, int length, long now)
    {
        IncomingUntil = hosts.Incoming ? now + TiPiTable.IncomingMs : 0;
        long stamp = ((long)length << 24) | ((long)hosts.LocalState << 16) |
            ((long)hosts.LocalFlags << 8) | hosts.PeerFlags;
        if (_stamp == stamp && _lastPeer == hosts.Peer) return false;
        _lastPeer = hosts.Peer;
        _stamp = stamp;
        ChangedAt = now;
        return true;
    }

    internal bool Bind(TiPiTable.Snapshot hosts, bool macLabel, long now, ulong local)
    {
        ulong peer = hosts.Peer;
        InitialDual = !_seenConnected && hosts.LocalState == TiPiTable.Connected && peer != 0;
        _seenConnected |= hosts.LocalState == TiPiTable.Connected;
        bool owner = (hosts.LocalFlags & 2) != 0;
        var prior = _prior;
        _prior = null;
        if (peer == (Current?.Peer ?? 0))
        {
            Current?.SetOwnership(owner);
            if (peer == 0 && !hosts.Third) HandoffUntil = 0;
            if (peer == 0 && hosts.Third && hosts.LocalState == 0 && HandoffUntil != 0)
                YieldedSlot = true;
            return false;
        }
        HandoffUntil = peer == 0 && Current is { Call: false } && hosts.Third
            ? now + TiPiTable.SwapMs : 0;
        YieldedSlot = HandoffUntil != 0 && hosts.LocalState == 0;
        Current = null;
        if (peer != 0)
        {
            var route = Current = new RoutingState(peer) { MacLabel = macLabel, Call = Call };
            route.SetOwnership(owner);
            if (prior is { } saved && saved.Peer == peer && !Call &&
                (Source is null or 0 || Source == (owner ? local : peer)))
                route.RestoreProtection(saved.Guard);
        }
        return true;
    }

    internal byte LossMarker(byte reason, bool active, ulong local, long now) =>
        SmartRouting.LossMarker(reason, Current is { Call: false }, Current == null && now < HandoffUntil,
            YieldedSlot, active, local != 0 && Source == local, now < IncomingUntil);
}
