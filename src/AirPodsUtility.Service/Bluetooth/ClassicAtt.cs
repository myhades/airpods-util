using System.Buffers.Binary;

namespace AirPodsUtility.Service;

// Per-ACL, unenhanced ATT over classic L2CAP. The AirPods initiate. Discover
// primary service ranges once, never read values, subscribe, write or poll.
// Only a client: no local attribute database or LE fixed-channel traffic.
internal sealed class ClassicAtt(ushort local, ushort remote)
{
    internal const ushort Psm = 0x001F;
    internal const int Mtu = 672;
    internal ushort Local { get; } = local;
    internal ushort Remote { get; } = remote;
    internal bool Closing { get; set; }
    private bool _in, _out, _started;
    private ushort _next;
    private int _mtu = Mtu, _pages;

    private static ushort Word(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16LittleEndian(data);

    // One basic-mode configuration per direction. No Exchange MTU on BR/EDR.
    internal bool ConfigurePeer(ReadOnlySpan<byte> options)
    {
        int mtu = Mtu;
        while (!options.IsEmpty)
        {
            if (options.Length < 2 || options[1] > options.Length - 2) return false;
            var value = options.Slice(2, options[1]);
            switch (options[0] & 127)
            {
                case 1 when value.Length == 2 && Word(value) >= 48:
                    mtu = Math.Min(Mtu, (int)Word(value));
                    break;
                case 2 when value.Length == 2: // flush timeout
                case 4 when value.Length == 9 && value[0] == 0: // basic mode
                    break;
                default:
                    if ((options[0] & 128) == 0) return false;
                    break;
            }
            options = options[(value.Length + 2)..];
        }
        _mtu = mtu;
        return true;
    }

    internal byte[]? Configured(bool fromPeer)
    {
        if (fromPeer) _in = true;
        else _out = true;
        if (_started || Closing || !_in || !_out) return null;
        _started = true;
        return Discover(1);
    }

    private byte[] Discover(ushort start)
    {
        _next = start;
        return [0x10, (byte)start, (byte)(start >> 8), 0xFF, 0xFF, 0x00, 0x28];
    }

    internal byte[]? Receive(ReadOnlySpan<byte> p)
    {
        if (!_started || Closing || p.IsEmpty || p.Length > _mtu) return null;
        byte op = p[0];
        if (op == 0x11 && _next != 0)
        {
            // Validate every group and cap work even if a peer never reports EOF.
            int first = _next;
            _next = 0;
            if (p.Length < 3 || p[1] is not (6 or 20) || (p.Length - 2) % p[1] != 0) return null;
            for (int i = 2; i < p.Length; i += p[1])
            {
                int start = Word(p[i..]), end = Word(p[(i + 2)..]);
                if (start < first || end < start) return null;
                first = end + 1;
            }
            return first <= ushort.MaxValue && ++_pages < 32 ? Discover((ushort)first) : null;
        }
        if (op == 1 && p.Length == 5 && p[1] == 0x10) _next = 0;
        if (op == 0x1D && p.Length >= 3) return [0x1E]; // confirm an indication
        if (op is 4 or 6 or 8 or 16 && p.Length >= 5)
            return [1, op, p[1], p[2], 0x0A]; // no local attributes
        if (op is 2 or 4 or 6 or 8 or 10 or 12 or 14 or 16 or 18 or 22 or 24 or 32)
            return [1, op, 0, 0, 6]; // request not supported
        return null; // notifications, commands and responses never get errors
    }
}
