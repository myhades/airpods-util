using System.Buffers.Binary;

namespace AirPodsUtility;

// Session-end markers. These identify the old primary, not an audio transfer.
internal static class BudDeparture
{
    internal const byte Left = 4, Right = 5;
}

// Shared by the service and desktop client. 0x2E includes offline history.
// Addresses here are network-order, unlike the address in a source report.
internal readonly ref struct TiPiTable
{
    // Local inference bounds, not timeouts specified by the headphones.
    internal const int IncomingMs = 2000;
    internal const int SwapMs = 6000;
    internal const byte Offline = 0, Joining = 1, Connected = 2;
    private readonly ReadOnlySpan<byte> _rows;
    private TiPiTable(ReadOnlySpan<byte> rows) => _rows = rows;
    public int Count => _rows.Length / 8;
    public readonly record struct Host(ulong Address, byte State, byte Flags)
    {
        // macOS reports these flags even on offline history rows.
        public bool TiPiState => (Flags & 1) != 0;
        public bool OwnershipBit => (Flags & 2) != 0;
        public bool LastPlayer => (Flags & 4) != 0;
        public bool Owner => State == Connected && OwnershipBit;
    }
    public Host this[int index]
    {
        get
        {
            var row = _rows[(index * 8)..];
            return new(BinaryPrimitives.ReadUInt64BigEndian(row) >> 16, row[6], row[7]);
        }
    }

    public static TiPiTable Read(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 9 || !packet.StartsWith("\x04\0\x04\0\x2E\0"u8) ||
            packet[8] == 0 || packet.Length != 9 + packet[8] * 8) return default;
        var table = new TiPiTable(packet[9..]);
        for (int i = 0; i < table.Count; i++)
        {
            var host = table[i];
            if (host.Address is 0 or 0xFFFFFFFFFFFF || host.State > Connected) return default;
            for (int j = 0; j < i; j++)
                if (table[j].Address == host.Address) return default;
        }
        return table;
    }

    public readonly record struct Snapshot(ulong Peer, bool Third, int LocalState, byte LocalFlags,
        byte PeerFlags, ulong Pending, ulong First, ulong Second, ulong ReturningPeer = 0)
    {
        public bool Incoming => Pending != 0;
    }

    public Snapshot Describe(ulong local, ulong previous = 0)
    {
        if (Count == 0) return default;
        int connected = 0, joining = 0;
        ulong first = 0, second = 0, pending = 0;
        Host self = default, peer = default;
        ulong offline = 0;
        for (int i = 0; i < Count; ++i)
        {
            var host = this[i];
            if (host.Address == local) self = host;
            else if (host.State == Offline && (Count == 2 || host.Address == previous))
                offline = host.Address;
            if (host.State == Joining)
            {
                joining++;
                pending = host.Address;
            }
            if (host.State != Connected) continue;
            if (++connected == 1) first = host.Address;
            else second = host.Address;
            if (host.Address != local) peer = host;
        }
        bool dual = joining == 0 && connected == 2;
        // Flag 03 was observed on the current source during a three-host
        // swap. LastPlayer is history. The caller must verify live playback.
        bool incoming = joining == 1 && connected == 1 && self.Owner;
        bool third = Count >= 3 && self.Address != 0 &&
            (joining != 0 || connected > 2 || self.State == Offline);
        // Preserve the distinction between an unambiguous absent partner
        // and a different or contested admission. Pending requires ownership,
        // but the peer's reverse protection is relevant in either direction.
        ulong returning = self.State == Connected && connected == 1
            ? joining switch { 0 => offline, 1 => pending, _ => 0 }
            : 0;
        return new(dual && self.State == Connected ? peer.Address : 0, third,
            self.Address != 0 ? self.State : -1, self.Flags, peer.Flags, incoming ? pending : 0,
            dual ? first : 0, dual ? second : 0, returning);
    }
}
