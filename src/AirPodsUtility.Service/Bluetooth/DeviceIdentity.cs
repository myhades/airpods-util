using System.Buffers.Binary;
using System.Globalization;
using Microsoft.Win32;

namespace AirPodsUtility.Service;

// Opt-in, one classic peer. The selector survives re-pairing (when Windows has no
// cached remote services yet). Never change the local SDP database or the radio.
internal sealed class DeviceIdentity
{
    private readonly bool _apple;
    // A standby host must keep its service-level connection even without SCO audio.
    internal bool KeepHandsFreeControl => _apple;
    // A/B tests only on this selected pair. No changes to the adapter's Bluetooth name.
    internal bool MacLabel { get; private set; }
    private readonly Action<string> _trace;
    private ushort _remote, _local, _transaction;
    private byte _id, _expected;
    private bool _pnp;
    private uint? _pnpHandle;

    private DeviceIdentity(bool apple, Action<string> trace)
    {
        _apple = apple;
        _trace = trace;
        trace(apple ? "target link: Apple identity" : "target link: observe only");
    }

    // The client may toggle the existing target only. It cannot enroll or retarget a device.
    internal static string? ModeFor(ulong address, string? current, bool enabled) =>
        Select(address, current, static _ => { }) == null ? null :
            $"{(enabled ? "Apple" : "Observe")}:{address:X12}";

    internal static bool ProtectStartup(ulong address, string? target, object? preference) =>
        Select(address, target, static _ => { }) is { } identity && (identity._apple || preference is 1);

    internal static bool ProtectStartup(ulong address)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\AirPodsUtility");
            return ProtectStartup(address, key?.GetValue("DidTrial") as string, key?.GetValue($"StartupGuard-{address:X12}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static bool SetStartupGuard(ulong address, bool enabled)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\AirPodsUtility", writable: true);
            if (key == null || Select(address, key.GetValue("DidTrial") as string, static _ => { }) is not { KeepHandsFreeControl: false }) return false;
            string name = $"StartupGuard-{address:X12}";
            key.SetValue(name, enabled ? 1 : 0, RegistryValueKind.DWord);
            return key.GetValue(name) is int stored && stored == (enabled ? 1 : 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static bool SetEnabled(ulong address, bool enabled)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\AirPodsUtility", writable: true);
            if (key == null) return false;
            var current = key.GetValue("DidTrial") as string;
            var desired = ModeFor(address, current, enabled);
            if (desired == null) return false;
            if (desired != current) key.SetValue("DidTrial", desired, RegistryValueKind.String);
            return key.GetValue("DidTrial") as string == desired;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static DeviceIdentity? Open(ulong address, Action<string> trace)
    {
        try
        {
            var value = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\AirPodsUtility", "DidTrial", null) as string;
            var identity = Select(address, value, trace);
            if (identity?.KeepHandsFreeControl == true)
            {
                const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\AirPodsUtility";
                identity.MacLabel = Registry.GetValue(key, "RoutingLabel", null) is "Mac";
            }
            return identity;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static DeviceIdentity? Select(ulong address, string? value, Action<string> trace)
    {
        if (address == 0 || value?.Split(':') is not [string mode, string peer] ||
            mode is not ("Observe" or "Apple") || peer.Length != 12 ||
            !ulong.TryParse(peer, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong target) ||
            address != target) return null;
        return new DeviceIdentity(mode == "Apple", trace);
    }

    private static ushort Le(ReadOnlySpan<byte> p) => BinaryPrimitives.ReadUInt16LittleEndian(p);
    private static ushort Be(ReadOnlySpan<byte> p) => BinaryPrimitives.ReadUInt16BigEndian(p);

    // Track native BR/EDR ATT separately. Never take a channel Windows
    // has already requested or accepted. Do not log attribute values.
    internal bool NativeAtt => _attLocal != 0 || _attRemote != 0;
    private ushort _attLocal, _attRemote;
    private byte _attId;
    private bool _attOutgoing;
    private int _attLogBudget;

    private void ObserveAttSignal(bool outgoing, byte code, byte id, ReadOnlySpan<byte> data)
    {
        ushort a = Le(data), b = Le(data[2..]);
        if (code == 2 && b >= 0x40)
            _trace($"L2CAP {(outgoing ? "Windows" : "peer")} request PSM 0x{a:X4}");
        if (code == 2 && a == 0x001F && b >= 0x40)
        {
            _attId = id;
            _attOutgoing = outgoing;
            _attLocal = outgoing ? b : (ushort)0;
            _attRemote = outgoing ? (ushort)0 : b;
            _trace(outgoing ? "ATT requested by Windows" : "ATT requested by peer");
        }
        else if (code == 3 && data.Length == 8 && id == _attId && outgoing != _attOutgoing &&
                 b >= 0x40 && b == (outgoing ? _attRemote : _attLocal))
        {
            ushort result = Le(data[4..]);
            if (result == 1) return;
            if (result == 0 && a >= 0x40)
            {
                if (outgoing) _attLocal = a;
                else _attRemote = a;
                _attLogBudget = 12;
                _trace("ATT accepted");
            }
            else
            {
                _trace($"ATT refused, result {result}");
                _attLocal = _attRemote = 0;
            }
        }
        else if (code is 6 or 7 && _attLocal != 0 && _attRemote != 0 &&
                 (outgoing ? a == _attRemote && b == _attLocal : a == _attLocal && b == _attRemote))
        {
            _trace(outgoing ? "ATT closed by Windows" : "ATT closed by peer");
            _attLocal = _attRemote = 0;
        }
    }

    internal void ObserveAtt(bool outgoing, ushort cid, ReadOnlySpan<byte> packet)
    {
        if (_attLogBudget <= 0 || _attLocal == 0 || _attRemote == 0 ||
            cid != (outgoing ? _attRemote : _attLocal) || packet.IsEmpty) return;
        _attLogBudget--;
        _trace($"ATT {(outgoing ? "out" : "in")} opcode 0x{packet[0]:X2}");
    }

    // Field offsets cross-checked against pabloaul/apple-wireshark
    // plugins/fastconnect. Only the v5 prefix is understood.
    internal static (ushort Cid, uint Profiles)? FastConnectEcho(byte code, ReadOnlySpan<byte> data) =>
        FastConnectEcho(code, data, data.Length);

    private static (ushort Cid, uint Profiles)? FastConnectEcho(byte code, ReadOnlySpan<byte> data, int length)
    {
        if (code == 8)
        {
            if (data.Length < 46 || Le(data) != length - 2) return null;
            data = data[2..];
        }
        else if (code != 9 || data.Length < 42) return null;
        if (Le(data) != code - 7 || Le(data[2..]) != 5 || Le(data[4..]) < 0x40) return null;
        return (Le(data[4..]), BinaryPrimitives.ReadUInt32LittleEndian(data[8..]));
    }

    // A signaling identifier is scoped to the requester and ACL. Keep only
    // metadata for the last v5 probe per direction. A reply is never proof
    // that a profile was configured, even if both peers list the same mask.
    private (byte Id, uint Mask)? _hostProbe, _peerProbe;

    // The forwarding decision sees only 20 bytes (8 after both headers
    // and the signaling header). Observe the rest without coalescing or
    // delaying the Windows packet. A stream belongs to one ACL direction.
    private readonly EchoStream _inbound = new(), _outbound = new();

    internal void EchoStart(bool windows, ReadOnlySpan<byte> l2cap)
    {
        var stream = windows ? _outbound : _inbound;
        stream.Remaining = l2cap.Length >= 4 && Le(l2cap[2..]) == 1 ? Le(l2cap) : 0;
        stream.Have = 0;
        if (stream.Remaining != 0) EchoContinue(windows, l2cap[4..]);
    }

    private sealed class EchoStream
    {
        internal readonly byte[] Prefix = new byte[4 + 46];
        internal int Have, Remaining;
    }

    internal void EchoContinue(bool windows, ReadOnlySpan<byte> fragment)
    {
        var stream = windows ? _outbound : _inbound;
        var prefix = stream.Prefix.AsSpan();
        while (stream.Remaining > 0 && !fragment.IsEmpty)
        {
            int end = stream.Have < 4 ? 4 : 4 + Le(prefix[2..]);
            int take = Math.Min(Math.Min(end - stream.Have, fragment.Length), stream.Remaining);
            if (stream.Have < 4 || (stream.Have < prefix.Length && prefix[0] is 8 or 9))
                fragment[..Math.Min(take, prefix.Length - stream.Have)].CopyTo(prefix[stream.Have..]);
            fragment = fragment[take..];
            stream.Have += take;
            stream.Remaining -= take;
            if (stream.Have < 4) continue;
            int length = Le(prefix[2..]);
            if (stream.Have != 4 + length) continue;
            if (prefix[0] is 8 or 9)
                ObserveEcho(windows, prefix[0], prefix[1], prefix.Slice(4, Math.Min(length, 46)), length);
            stream.Have = 0;
        }
    }

    private void ObserveEcho(bool outgoing, byte code, byte id, ReadOnlySpan<byte> data, int length)
    {
        if (id == 0) return;
        ref var pending = ref ((outgoing == (code == 8)) ? ref _hostProbe : ref _peerProbe);
        var header = FastConnectEcho(code, data, length);
        string direction = outgoing ? "out" : "in";
        if (code == 8)
        {
            if (pending?.Id == id) pending = null;
            if (header is not { } probe)
            {
                if (length >= 4) _trace($"L2CAP {direction} echo request id={id} bytes={length} unclassified");
                return;
            }
            pending = (id, probe.Profiles);
            _trace($"FastConnect {direction} echo=8 id={id} cid={probe.Cid:X4} mask={probe.Profiles:X8} bytes={length}");
            return;
        }
        bool matched = pending?.Id == id;
        uint offered = pending?.Mask ?? 0;
        if (matched) pending = null;
        if (header is { } reply)
            _trace($"FastConnect {direction} echo=9 id={id} cid={reply.Cid:X4} mask={reply.Profiles:X8} bytes={length} matched={matched} common={(matched ? offered & reply.Profiles : 0):X8}");
        else if (matched)
            _trace($"FastConnect {direction} echo=9 id={id} bytes={length} requestShape={FastConnectEcho(8, data, length) != null} validReply=False");
    }

    // Follow only SDP channels initiated by the peer. Windows' own discovery of
    // remote services uses the opposite direction. State dies with the ACL link.
    internal void Signal(bool outgoing, byte code, byte id, ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return;
        // Observe only. An ordinary echo or a reflected request is not a
        // negotiated channel. Never claim the CID or advertise native profiles.
        if (code is 8 or 9)
        {
            ObserveEcho(outgoing, code, id, data, data.Length);
            return;
        }
        ObserveAttSignal(outgoing, code, id, data);
        ushort a = Le(data), b = Le(data[2..]);
        if (!outgoing && code == 2 && a == 1 && b >= 0x40)
        {
            _id = id;
            _remote = b;
            _local = _expected = 0;
            _trace($"peer requested SDP cid={b:X4}");
        }
        else if (outgoing && code == 3 && id == _id && _remote != 0 && b == _remote && data.Length == 8)
        {
            ushort result = Le(data[4..]);
            if (result == 0 && a >= 0x40)
            {
                _local = a;
                _trace($"Windows accepted SDP cid={a:X4}");
            }
            else if (result != 1) _remote = _local = _expected = 0;
        }
        else if (code is 6 or 7 && _local != 0 && ((a == _local && b == _remote) || (a == _remote && b == _local)))
            _remote = _local = _expected = 0;
    }

    // Only the leading 12 bytes are guaranteed in the proxy's inbound routing header.
    internal void Request(ushort cid, ReadOnlySpan<byte> head)
    {
        if (_local == 0 || cid != _local) return;
        _expected = 0;
        if (head.Length < 5 || head[0] is not (2 or 4 or 6)) return;
        _expected = (byte)(head[0] + 1);
        _transaction = Be(head[1..]);
        _pnp = head[0] == 4
            ? head.Length >= 9 && _pnpHandle == BinaryPrimitives.ReadUInt32BigEndian(head[5..])
            : head[5..].StartsWith<byte>([0x35, 3, 0x19, 0x12, 0]) || head[5..].StartsWith<byte>([0x36, 0, 3, 0x19, 0x12, 0]);
        var service = head[0] is 2 or 6 && head.Length >= 10 && head[5..].StartsWith<byte>([0x35, 3, 0x19])
            ? $" uuid=0x{Be(head[8..]):X4}" : "";
        _trace($"query op={head[0]:X2} tid={_transaction:X4} did={_pnp}{service}");
    }

    internal void Response(ushort cid, Span<byte> pdu)
    {
        if (_local == 0 || cid != _remote || _expected == 0 || pdu.Length < 5 || Be(pdu[1..]) != _transaction) return;
        byte expected = _expected;
        _expected = 0;
        if (pdu[0] != expected || Be(pdu[3..]) != pdu.Length - 5) return;
        if (expected == 3)
        {
            if (_pnp && pdu.Length == 14 && Be(pdu[5..]) == 1 && Be(pdu[7..]) == 1 && pdu[^1] == 0)
                _pnpHandle = BinaryPrimitives.ReadUInt32BigEndian(pdu[9..]);
            _trace($"search reply did={_pnp} handleKnown={_pnpHandle.HasValue}");
            return;
        }

        // Only handle complete single-response lists. Leave continuation, truncated
        // and ambiguous records byte-for-byte unchanged.
        if (pdu.Length < 8 || pdu[^1] != 0 || Be(pdu[5..]) != pdu.Length - 8)
        {
            _trace("incomplete SDP list, unchanged");
            return;
        }
        var lists = pdu[7..^1];
        int offset = VendorOffset(lists, expected == 7, _pnp);
        if (offset < 0)
        {
            _trace($"reply op={expected:X2} bytes={lists.Length} no matching DID record");
            return;
        }
        if (_apple) BinaryPrimitives.WriteUInt16BigEndian(lists[offset..], 0x004C);
        _trace($"DID tid={_transaction:X4} source=0001 original=0006 forwarded={Be(lists[offset..]):X4}");
    }

    private static int VendorOffset(ReadOnlySpan<byte> lists, bool multiple, bool pnp)
    {
        if (!Sequence(lists, out int start, out int end) || end != lists.Length) return -1;
        if (!multiple)
        {
            int offset = FindVendor(lists[start..], pnp);
            return offset < 0 ? -1 : start + offset;
        }
        int found = -1;
        for (int i = start; i < end;)
        {
            if (!Sequence(lists[i..], out int header, out int length)) return -1;
            int vendor = FindVendor(lists.Slice(i + header, length - header), pnp);
            if (vendor >= 0)
            {
                if (found >= 0) return -1;
                found = i + header + vendor;
            }
            i += length;
        }
        return found;
    }

    private static int FindVendor(ReadOnlySpan<byte> record, bool pnp)
    {
        int vendor = -1;
        bool source = false;
        int previous = -1;
        for (int at = 0; at < record.Length;)
        {
            if (record.Length - at < 4 || record[at] != 9) return -1;
            int attr = Be(record[(at + 1)..]);
            if (attr <= previous) return -1;
            previous = attr;
            at += 3;
            int size = ElementLength(record[at..], out _);
            if (size <= 0) return -1;
            var value = record.Slice(at, size);
            if (attr == 1)
            {
                if (!Sequence(value, out int header, out _) || !value[header..].SequenceEqual<byte>([0x19, 0x12, 0])) return -1;
                pnp = true;
            }
            if (attr == 0x201 && value.SequenceEqual<byte>([9, 0, 6])) vendor = at + 1;
            if (attr == 0x205) source = value.SequenceEqual<byte>([9, 0, 1]);
            at += size;
        }
        return pnp && source ? vendor : -1;
    }

    private static bool Sequence(ReadOnlySpan<byte> p, out int header, out int size)
    {
        size = ElementLength(p, out header);
        return size > 0 && p[0] is 0x35 or 0x36 or 0x37;
    }

    private static int ElementLength(ReadOnlySpan<byte> p, out int header)
    {
        header = 1;
        if (p.IsEmpty) return -1;
        int tag = p[0] & 7;
        if (tag >= 5) header += 1 << (tag - 5);
        if (header > p.Length) return -1;
        long body = tag switch
        {
            5 => p[1],
            6 => Be(p[1..]),
            7 => BinaryPrimitives.ReadUInt32BigEndian(p[1..]),
            _ => p[0] == 0 ? 0 : 1 << tag
        };
        return body <= p.Length - header ? header + (int)body : -1;
    }
}
