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
    private ulong _local;
    private byte _side, _idleDeparture;
    private ulong _listedPeer, _returningPeer;
    private long _returnUntil;

    // Priority is per primary bud. A replacement primary can list an old,
    // offline partner even while the actual companion is already joining.
    // Never write a pair just because the other host went away: 0x14 can
    // evict hosts outside the list. Require the exact live pair on this ACL.
    internal byte[]? ObservePriority(TiPiTable table, ulong local, long now)
    {
        if (table.Count == 0 || local == 0 || Call)
        {
            _listedPeer = _returningPeer = 0;
            return null;
        }
        TiPiTable.Host self = default, peer = default;
        bool contested = false;
        for (int i = 0; i < table.Count; i++)
        {
            var row = table[i];
            if (row.Address == local) self = row;
            else if (row.State != TiPiTable.Offline)
            {
                if (peer.Address != 0) contested = true;
                peer = row;
            }
        }
        if (!self.Owner || contested || peer.State == TiPiTable.Connected)
        {
            _returningPeer = 0;
            _listedPeer = !contested && self.Owner && self.TiPiState &&
                peer.State == TiPiTable.Connected && peer.TiPiState ? peer.Address : 0;
            return null;
        }
        if (peer.State == TiPiTable.Offline) return null;
        // A newly promoted bud can briefly report its obsolete partner
        // joining. Don't target it or consume the observed departure until
        // the original peer is the sole arrival. A completed join cancels it.
        if (peer.Address != _returningPeer || now >= _returnUntil) return null;
        _returningPeer = 0;
        if (self.TiPiState && peer.TiPiState) return null;
        return SmartRouting.PriorityList(local, peer.Address);
    }
    private bool _primaryOut;
    internal void ObserveWear(ReadOnlySpan<byte> wear) =>
        _primaryOut = wear is [1, 0];
    private ulong _departed, _budPartner;
    private long _departedUntil;
    internal ulong Partner => Current?.Peer ?? _prior?.Peer ?? _departed;

    // On a continuing ACL a previously connected host can drop out just
    // before the primary changes. Its return is not evidence of a move.
    internal void ObserveRole(ReadOnlySpan<byte> role, long now)
    {
        if (role.Length != 4 || role[0] is not (1 or 2)) return;
        if (_side != 0 && _side != role[0])
        {
            _budPartner = role[3] == 1 && now < _departedUntil ? _departed : 0;
            _returningPeer = _budPartner == _listedPeer && !Call ? _budPartner : 0;
            _returnUntil = _departedUntil;
            _listedPeer = 0;
        }
        _side = role[0];
    }

    internal TiPiTable.Snapshot Describe(TiPiTable table, ulong local, long now)
    {
        var hosts = table.Describe(local, Partner);
        _idleDeparture = 0;
        if (Current is { Call: false } pair && hosts.LocalState == TiPiTable.Offline &&
            !hosts.Third && hosts.First == 0 && Source != local && _side is 1 or 2)
        {
            for (int i = 0; i < table.Count; i++)
                if (table[i].Address == pair.Peer && table[i].Owner)
                    _idleDeparture = _side == 1 ? BudDeparture.Left : BudDeparture.Right;
        }
        if (Current != null && hosts.LocalState == TiPiTable.Connected &&
            hosts.ReturningPeer == Current.Peer && !hosts.Incoming && !hosts.Third)
        {
            _departed = Current.Peer;
            _departedUntil = now + TiPiTable.SwapMs;
        }
        // The new primary may initially report only the surviving host.
        // Never synthesize a connected row or extend a reverse deadline.
        if (_budPartner != 0 && now < _departedUntil && table.Count == 1 &&
            hosts.LocalState == TiPiTable.Connected)
            return hosts with { ReturningPeer = _budPartner };
        if (now >= _departedUntil || hosts.ReturningPeer != _departed || hosts.Peer != 0)
            _departed = _budPartner = 0;
        return hosts;
    }

    internal void ObserveOwnership(bool local)
    {
        if (_prior is { } saved && (local ? saved.Guard.SelectedUntil : saved.Guard.BlockedUntil) == 0)
            _prior = null;
        Current?.SetOwnership(local);
    }

    internal void ControlLost()
    {
        if (Current != null) _prior = (Current.Peer, Current.Deadlines);
        Current = null;
        Source = null;
        Call = YieldedSlot = false;
        HandoffUntil = IncomingUntil = 0;
        _side = _idleDeparture = 0;
        _primaryOut = false;
        _departed = _budPartner = 0;
        _listedPeer = _returningPeer = 0;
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
        if (_prior is { } saved && (call || source != 0 &&
            source != (saved.Guard.SelectedUntil > now ? _local : saved.Peer)))
            _prior = null;
    }

    internal bool ObserveHosts(TiPiTable.Snapshot hosts, int length, long now)
    {
        bool returning = _budPartner != 0 && hosts.Pending == _budPartner && now < _departedUntil;
        IncomingUntil = hosts.Incoming && !returning ? now + TiPiTable.IncomingMs : 0;
        long stamp = (hosts.Incoming ? 1L << 41 : 0) | (hosts.Third ? 1L << 40 : 0) |
            ((long)length << 24) | ((long)hosts.LocalState << 16) |
            ((long)hosts.LocalFlags << 8) | hosts.PeerFlags;
        if (_stamp == stamp && _lastPeer == hosts.Peer) return false;
        _lastPeer = hosts.Peer;
        _stamp = stamp;
        ChangedAt = now;
        return true;
    }

    internal bool Bind(TiPiTable.Snapshot hosts, bool macLabel, long now, ulong local)
    {
        _local = local;
        ulong peer = hosts.Peer;
        InitialDual = !_seenConnected && hosts.LocalState == TiPiTable.Connected && peer != 0;
        _seenConnected |= hosts.LocalState == TiPiTable.Connected;
        bool owner = (hosts.LocalFlags & 2) != 0;
        // Retire arbitration immediately. Only absolute reverse deadlines
        // can cross an unambiguous same-partner gap on this physical ACL.
        if (Current is { Call: false } previous && peer == 0)
            _prior = (previous.Peer, previous.Deadlines);
        var prior = _prior;
        _prior = null;
        if (peer == 0 && prior is { } gap && hosts.ReturningPeer == gap.Peer && !Call &&
            (owner ? gap.Guard.SelectedUntil : gap.Guard.BlockedUntil) > now &&
            (Source is null or 0 || Source == (owner ? local : gap.Peer)))
            _prior = gap;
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

    internal byte LossMarker(byte reason, bool active, ulong local, long now)
    {
        if (reason == 0x15 && !Call && Source != local)
        {
            if (_idleDeparture != 0) return _idleDeparture;
            // The ACL can end before the final table. Only retain a candidate
            // when the primary alone was removed on an idle secondary host.
            if (_primaryOut && Current is { OwnsAudio: false } && _side is 1 or 2)
                return _side == 1 ? BudDeparture.Left : BudDeparture.Right;
        }
        return SmartRouting.LossMarker(reason, Current is { Call: false }, Current == null && now < HandoffUntil,
            YieldedSlot, active, local != 0 && Source == local, now < IncomingUntil);
    }
}
