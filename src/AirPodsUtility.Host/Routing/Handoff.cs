using System.Buffers.Binary;

namespace AirPodsUtility.Host.Core;

// Single writer on the AAP read loop. Source addresses are HCI order,
// host table entries are network order. A table alone never proves playback.
internal sealed class Handoff
{
    private ulong _first, _second, _candidate, _local;
    private bool _incoming;
    private long _until;
    private bool _wasLocal;
    private long _remote;
    // The local source report and explicit ownership confirmation may
    // arrive in either order. Announce only the first one per handoff.
    private int _returnPending;
    internal bool ReturnPending => Volatile.Read(ref _returnPending) != 0;
    internal bool ConsumeReturn() => Interlocked.Exchange(ref _returnPending, 0) != 0;
    // A confirmed move may have arrived before the final link-loss frame.
    // Preserve that arrow without inventing a second move or rearming it.
    internal ulong ReturnPeer(ulong replacement) => replacement != 0 ? replacement : ReturnPending ? Remote : 0;
    public bool RemotePlaying => _active && Remote != 0;
    private volatile bool _active;
    public ulong Remote => (ulong)Volatile.Read(ref _remote);
    public ulong Replacement(long now) => now < _until ? _candidate : 0;

    // A pending connection alone can just be a wake-up. Only consume
    // this candidate after the service also confirms a remote loss.
    public ulong InterruptedBy(long now) => _wasLocal && _incoming ? Replacement(now) : 0;

    internal readonly record struct Loss(ulong Destination, bool Interrupted, long? RecoveryAfter);

    // Wire markers describe what the service observed. None of them grants
    // permission to pause: that decision belongs to the physical endpoint.
    internal Loss ClassifyLoss(byte marker, long now, bool playing, bool ready, bool worn, bool active)
    {
        if (!ready || marker is not (1 or 2 or 3)) return default;
        ulong incoming = playing ? InterruptedBy(now) : 0;
        // An idle computer can lose a slot while the other peer keeps
        // ownership. The joining host alone is not the audio destination.
        long? recovery = active && worn && marker != 3 ? (marker == 2 ? now : 0) : null;
        return new(incoming, incoming != 0, recovery);
    }

    public bool Manual(ulong peer)
    {
        if (!_wasLocal || peer == 0 || peer == _local || (peer != _first && peer != _second)) return false;
        _wasLocal = false;
        _active = false;
        Volatile.Write(ref _returnPending, 1);
        Volatile.Write(ref _remote, (long)peer);
        return true;
    }

    public ulong Observe(ReadOnlySpan<byte> packet, bool local, bool dual, long now)
    {
        if (packet.Length < 6 || !packet.StartsWith("\x04\0\x04\0"u8)) return 0;
        if (packet.Length == 13 && packet[4] == 14 && packet[5] == 0)
        {
            int state = packet[12] & 31;
            // An idle report often falls between the two media reports.
            _active = state == 2 && !local;
            if (state == 0) return 0;
            ulong source = BinaryPrimitives.ReadUInt64LittleEndian(packet[4..]) >> 16;
            if (local && state == 2) _local = source;
            if (!local && state == 2 && source != 0) Volatile.Write(ref _returnPending, 1);
            else if (state != 2) Volatile.Write(ref _returnPending, 0);
            bool moved = _wasLocal && !local && state == 2 && dual;
            _wasLocal = local;
            Volatile.Write(ref _remote, !local && state == 2 ? (long)source : 0);
            return moved ? source : 0;
        }
        if (packet[4] != 0x2E || packet[5] != 0) return 0;
        _candidate = 0;
        _incoming = false;
        _until = 0;
        var table = TiPiTable.Read(packet);
        if (table.Count == 0) return 0;
        var hosts = table.Describe(_local);
        if (dual)
        {
            (_first, _second) = (hosts.First, hosts.Second);
            return 0;
        }
        if (hosts.Incoming && local)
        {
            // A manual selection can interrupt even a sole player.
            _candidate = hosts.Pending;
            _incoming = true;
            _until = now + TiPiTable.IncomingMs;
        }
        else if (table.Count >= 3 && _first != 0 && _second != 0)
        {
            // Retain a possible destination for a confirmed slot swap only.
            // Offline history must never count as a new contender.
            ulong next = 0;
            int known = 0;
            for (int i = 0; i < table.Count; i++)
            {
                var host = table[i];
                if (host.Address == _first || host.Address == _second) known++;
                else if (host.State != TiPiTable.Offline)
                {
                    if (next != 0) return 0;
                    next = host.Address;
                }
            }
            if (known == 2 && next != 0)
            {
                _candidate = next;
                _until = now + TiPiTable.SwapMs;
            }
        }
        else if (table.Count < 2)
        {
            _first = _second = 0;
            Volatile.Write(ref _returnPending, 0);
            _wasLocal &= local;
            Volatile.Write(ref _remote, 0);
        }
        return 0;
    }
}
