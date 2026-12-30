using System.Buffers.Binary;

namespace AirPodsUtility.Host.Core;

// Single writer on the AAP read loop. Source addresses are HCI order,
// host table entries are network order. A table alone never proves playback.
internal sealed class Handoff
{
    private ulong _first, _second, _candidate, _local;
    private bool _vacated;
    private long _until;
    private bool _wasLocal;
    private long _remote;
    public bool RemotePlaying => _active && Remote != 0;
    private volatile bool _active;
    public ulong Remote => (ulong)Volatile.Read(ref _remote);
    public ulong Replacement(long now) => now < _until ? _candidate : 0;

    // A pending connection alone can just be a wake-up. Only consume
    // this candidate after the service also confirms a remote loss.
    public ulong InterruptedBy(long now) => _wasLocal && _vacated ? Replacement(now) : 0;

    public bool Manual(ulong peer)
    {
        if (!_wasLocal || peer == 0 || peer == _local || (peer != _first && peer != _second)) return false;
        _wasLocal = false;
        _active = false;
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
            bool moved = _wasLocal && !local && state == 2 && dual;
            _wasLocal = local;
            Volatile.Write(ref _remote, !local && state == 2 ? (long)source : 0);
            return moved ? source : 0;
        }
        if (packet[4] != 0x2E || packet[5] != 0) return 0;
        _candidate = 0;
        _vacated = false;
        if (packet.Length < 9 || packet[8] > 4 || packet.Length != 9 + packet[8] * 8) return 0;
        bool owner = false, previousGone = false, joining = false;
        _until = 0;
        ulong a = 0, b = 0, third = 0;
        int known = 0, connected = 0;
        ulong pending = 0;
        for (int i = 9; i < packet.Length; i += 8)
        {
            ulong id = BinaryPrimitives.ReadUInt64BigEndian(packet[i..]) >> 16;
            int state = packet[i + 6];
            if (id is 0 or 0xFFFFFFFFFFFF || state > 2) return 0;
            for (int j = 9; j < i; j += 8)
                if (packet[j..(j + 6)].SequenceEqual(packet[i..(i + 6)])) return 0;
            if (state == 1)
            {
                if (pending != 0) return 0;
                pending = id;
            }
            if (id == _local) owner = state == 2 && (packet[i + 7] & 6) == 6;
            if (id == _first || id == _second)
            {
                known |= id == _first ? 1 : 2;
                if (id != _local) previousGone = state == 0;
            }
            else if (!dual && state != 0 && id != _local)
            {
                // Inactive history (e.g. an iPad) is not another contender.
                if (third != 0) return 0;
                third = id;
                joining = state == 1;
            }
            if (packet[i + 6] != 2) continue;
            connected++;
            if (a == 0) a = id;
            else b = id;
        }
        if (dual && connected == 2 && pending == 0)
            (_first, _second) = (a, b);
        else if (!dual && packet[8] >= 3 && known == 3 && third != 0)
        {
            // An inference, only consumed on a subsequent service-confirmed
            // remote loss. Never infer a handoff from radio loss alone.
            _candidate = third;
            _vacated = owner && previousGone && joining;
            _until = now + 6000;
        }
        else if (!dual && local && owner && connected == 1 && pending != 0)
        {
            // The former peer may be in the history or absent altogether.
            // A free slot does not prevent an SR Hijack on manual selection.
            _candidate = pending;
            _vacated = true;
            _until = now + 2000;
        }
        else if (packet[8] < 2)
        {
            _first = _second = 0;
            _wasLocal &= local;
            Volatile.Write(ref _remote, 0);
        }
        return 0;
    }
}
