using System.Buffers.Binary;
using System.Text;

namespace AirPodsUtility.Service;

// AAP connected-host reports use network order; source reports and routing destinations use HCI order.
internal static partial class SmartRouting
{
    internal readonly record struct Hosts(ulong Peer, bool Third, int LocalState, byte LocalFlags, byte PeerFlags, bool Incoming);

    internal static ulong OtherHost(ReadOnlySpan<byte> report, ulong local) => ReadHosts(report, local).Peer;

    internal static Hosts ReadHosts(ReadOnlySpan<byte> report, ulong local)
    {
        if (local == 0 || report.Length < 9 || !report.StartsWith("\x04\0\x04\0\x2E\0"u8) ||
            report[8] is < 1 or > 4 || report.Length != 9 + report[8] * 8) return default;
        int localState = -1, established = 0;
        int joining = 0;
        ulong peer = 0;
        byte localFlags = 0, peerFlags = 0;
        for (int i = 9; i < report.Length; i += 8)
        {
            ulong address = BinaryPrimitives.ReadUInt64BigEndian(report[i..]) >> 16;
            if (address is 0 or 0xFFFFFFFFFFFF || report[i + 6] > 2) return default;
            for (int j = 9; j < i; j += 8)
                if (report[j..(j + 6)].SequenceEqual(report[i..(i + 6)])) return default;
            byte state = report[i + 6];
            if (state == 1) joining++;
            if (state == 2) established++;
            if (address == local)
            {
                localState = state;
                localFlags = report[i + 7];
            }
            else if (state == 2)
            {
                peer = address;
                peerFlags = report[i + 7];
            }
        }
        // Never address a pending host or an ambiguous three-way link.
        bool dual = joining == 0 && localState == 2 && established == 2;
        // An offline history entry is not a third source. A manual selection
        // can also interrupt a sole player while there is still a free slot.
        bool incoming = joining == 1 && established == 1 && localState == 2 && (localFlags & 6) == 6;
        bool third = report[8] >= 3 && localState >= 0 &&
            (joining != 0 || established > 2 || localState == 0);
        return new(dual ? peer : 0, third, localState, localFlags, peerFlags, incoming);
    }

    // 1 = ordinary remote loss, 2 = require a new verified proximity report.
    // 0x14 by itself does not identify a third host, even during playback.
    // 3 = interrupted handoff only. The client must also match a specific
    // newly joining peer, and cannot use this marker for Active recovery.
    internal static byte LossMarker(byte reason, bool dual, bool swapping, bool yielded,
        bool active = true, bool localPlaying = false, bool incoming = false) =>
        !active || (!dual && !swapping)
            ? (byte)(reason == 0x14 && localPlaying && incoming ? 3 : 0)
            : reason switch
        {
            0x08 or 0x13 => (byte)1,
            0x14 => swapping && yielded ? (byte)1 : (byte)2,
            _ => (byte)0
        };

    // 301/301 was accepted, 301/300 explicitly refused. Avoid treating
    // unknown categories, notifications or an ongoing call as a media handoff.
    internal static bool AllowIncoming(int local, int incoming) =>
        local is 100 or 301 && incoming is 201 or 300 or 301 or 501 && incoming >= local;

    private static string Address(ulong address) =>
        string.Join(":", Enumerable.Range(0, 6).Select(i => ((byte)(address >> (40 - 8 * i))).ToString("X2")));

    internal static byte[] Identity(ulong local, ulong peer, int idleSeconds, bool mac = false, bool playing = true) =>
        Frame(peer, ("btName", mac ? "Mac" : "Windows"), ("btAddress", Address(local)), ("newTipi", true),
            ("idleTime", Math.Clamp(idleSeconds, 0, 65535)), ("nearbyAudioScore", playing && idleSeconds == 0 ? 6 : 2));

    internal static byte[] Playback(ulong local, ulong peer, bool playing, bool mac = false) =>
        Frame(peer, ("btName", mac ? "Mac" : "Windows"), ("btAddress", Address(local)),
            ("playingApp", playing ? "AirPods Utility" : ""), ("hostStreamingState", playing ? "YES" : "NO"),
            ("otherDeviceAudioCategory", playing ? 301 : 100));

    internal static byte[] Request(ulong peer, uint id) =>
        Frame(peer, ("audioRoutingHijackRequest", true), ("audioRoutingScore", 301), ("audioRoutingRequestID", id));

    internal static byte[] Answer(ulong peer, uint id, int score, bool allow) =>
        Frame(peer, ("remotescore", score), ("audioRoutingRequestID", id), ("audioRoutingHijackAnswer", allow ? 1 : 3));

    internal static byte[] Reverse(ulong peer) =>
        Frame(peer, ("audioRoutingSetOwnershipToFalse", true), ("audioRoutingShowReverseUI", true),
            ("reason", "ReverseBannerTapped"));

    internal static byte[] TakeOver(ulong peer, int previousScore = 100) =>
        Frame(peer, ("localscore", previousScore), ("reason", "Hijackv2"), ("audioRoutingScore", 301),
            ("audioRoutingSetOwnershipToFalse", true), ("remotescore", 301));

    // The short OPACK dictionary used by Smart Routing. No arbitrary app metadata or user names.
    private static byte[] Frame(ulong peer, params (string Key, object Value)[] fields)
    {
        using var buffer = new MemoryStream(192);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(0x00040004);
        writer.Write((ushort)0x10);
        writer.Write(peer & 0xFFFFFFFFFFFFUL);
        writer.Write((byte)1);
        writer.Write((byte)(0xE0 + fields.Length));
        void Text(string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            if (data.Length > 32) throw new ArgumentOutOfRangeException(nameof(text));
            writer.Write((byte)(0x40 + data.Length));
            writer.Write(data);
        }
        // Multi-byte values participate in OPACK's object reference table.
        // In particular, both hosts can have score 301. Reference its first occurrence.
        int index = 0;
        Dictionary<int, byte> numbers = [];
        foreach (var (key, value) in fields)
        {
            Text(key);
            index++;
            if (value is int number && number >= 40)
            {
                if (numbers.TryGetValue(number, out byte reference)) { writer.Write(reference); continue; }
                numbers[number] = checked((byte)(0xA0 + index++));
            }
            switch (value)
            {
                case string text: Text(text); if (text.Length != 0) index++; break;
                case true: writer.Write((byte)1); break;
                // Apple encodes unsigned request IDs above Int32.MaxValue in eight bytes.
                case uint id when id > int.MaxValue: writer.Write((byte)0x33); writer.Write((ulong)id); break;
                case uint id: writer.Write((byte)0x32); writer.Write(id); break;
                case int n when n is >= 0 and < 40: writer.Write((byte)(8 + n)); break;
                case int n when n is >= 40 and <= 255: writer.Write((byte)0x30); writer.Write((byte)n); break;
                case int n when n is > 255 and <= 65535: writer.Write((byte)0x31); writer.Write((ushort)n); break;
                default: throw new ArgumentOutOfRangeException(nameof(fields));
            }
        }
        byte[] frame = buffer.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(12), checked((ushort)(frame.Length - 14)));
        return frame;
    }
}

internal enum PlaybackIntent : byte { Idle, SystemSound, Application, Media, Fullscreen, Unavailable }

// A desktop alert can stay audible for more than 1.2 s. Require a continuous
// run for unclassified audio only. Never accumulate separate bursts.
internal sealed class PlaybackGate(bool waitForPause = false)
{
    private long _first = -1, _last = -1;
    internal bool WaitingForPause => waitForPause;

    internal bool Accept(PlaybackIntent intent, long now)
    {
        if (waitForPause)
        {
            if (intent is PlaybackIntent.Idle or PlaybackIntent.SystemSound) waitForPause = false;
            return false;
        }
        if (intent is PlaybackIntent.Media or PlaybackIntent.Fullscreen or PlaybackIntent.Unavailable) return true;
        if (intent != PlaybackIntent.Application)
        {
            _first = -1;
            return false;
        }
        if (_first < 0 || now - _last > 650) _first = now;
        _last = now;
        return now - _first >= 2000;
    }
}
