using System.Buffers.Binary;

namespace AirPodsUtility.Host.Core;

// Single writer on the AAP read loop. Source addresses are HCI order,
// host table entries are network order. A table alone never proves playback.
internal sealed class Handoff
{
    private ulong _first, _second, _candidate;
    private long _until;
    private bool _wasLocal;
    private long _remote;
    public bool RemotePlaying => _active && Remote != 0;
    private volatile bool _active;
    public ulong Remote => (ulong)Volatile.Read(ref _remote);
    public ulong Replacement(long now) => now < _until ? _candidate : 0;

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
            bool moved = _wasLocal && !local && state == 2 && dual;
            _wasLocal = local;
            Volatile.Write(ref _remote, !local && state == 2 ? (long)source : 0);
            return moved ? source : 0;
        }
        if (packet[4] != 0x2E || packet[5] != 0 || packet.Length < 9 || packet.Length != 9 + packet[8] * 8) return 0;
        _candidate = 0;
        _until = 0;
        ulong a = 0, b = 0, third = 0;
        int known = 0;
        for (int i = 9; i < packet.Length; i += 8)
        {
            ulong id = BinaryPrimitives.ReadUInt64BigEndian(packet[i..]) >> 16;
            if (id is 0 or 0xFFFFFFFFFFFF) return 0;
            if (id == _first) known |= 1;
            else if (id == _second) known |= 2;
            else third = id;
            if (packet[i + 6] != 2) continue;
            if (a == 0) a = id;
            else b = id;
        }
        if (dual && a != 0 && b != 0)
            (_first, _second) = (a, b);
        else if (!dual && packet[8] == 3 && known == 3)
        {
            // An inference, only consumed on a subsequent service-confirmed
            // remote loss. Never infer a handoff from radio loss alone.
            _candidate = third;
            _until = now + 6000;
        }
        else if (packet[8] < 2)
        {
            _first = _second = 0;
            _wasLocal = false;
            Volatile.Write(ref _remote, 0);
        }
        return 0;
    }
}
