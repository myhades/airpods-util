using System.Buffers.Binary;
using System.Text;

namespace AirPodsUtility.Service;

// AAP connected-host reports use network order; source reports and routing destinations use HCI order.
internal static class SmartRouting
{
    internal static ulong OtherHost(ReadOnlySpan<byte> report, ulong local)
    {
        // A 9B47 TiPi table can retain the host that just yielded its slot. Only
        // route between two established hosts; never target a departing or pending peer.
        if (local == 0 || report.Length < 9 || !report.StartsWith("\x04\0\x04\0\x2E\0"u8) ||
            report[8] is not (2 or 3) || report.Length != 9 + report[8] * 8) return 0;
        bool here = false;
        ulong peer = 0;
        for (int i = 9; i < report.Length; i += 8)
        {
            ulong address = BinaryPrimitives.ReadUInt64BigEndian(report[i..]) >> 16;
            if (address is 0 or 0xFFFFFFFFFFFF) return 0;
            for (int j = 9; j < i; j += 8)
                if (report[j..(j + 6)].SequenceEqual(report[i..(i + 6)])) return 0;
            byte state = report[i + 6];
            if (state == 0) continue;
            if (state != 2) return 0;
            if (address == local) here = true;
            else if (peer == 0) peer = address;
            else return 0;
        }
        return here ? peer : 0;
    }

    private static string Address(ulong address) =>
        string.Join(":", Enumerable.Range(0, 6).Select(i => ((byte)(address >> (40 - 8 * i))).ToString("X2")));

    internal static byte[] Identity(ulong local, ulong peer, int idleSeconds) =>
        Frame(peer, ("btName", "Windows"), ("btAddress", Address(local)), ("newTipi", true),
            ("idleTime", Math.Clamp(idleSeconds, 0, 65535)), ("nearbyAudioScore", idleSeconds == 0 ? 7 : 1));

    internal static byte[] Playback(ulong local, ulong peer, bool playing) =>
        Frame(peer, ("btName", "Windows"), ("btAddress", Address(local)),
            ("playingApp", playing ? "AirPods Utility" : ""), ("hostStreamingState", playing ? "YES" : "NO"),
            ("otherDeviceAudioCategory", playing ? 301 : 100));

    internal static byte[] TakeOver(ulong peer) =>
        Frame(peer, ("localscore", 100), ("reason", "Hijackv2"), ("audioRoutingScore", 301),
            ("audioRoutingSetOwnershipToFalse", true), ("remotescore", -1));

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
        foreach (var (key, value) in fields)
        {
            Text(key);
            switch (value)
            {
                case string text: Text(text); break;
                case true: writer.Write((byte)1); break;
                // Reference to the earlier score in the takeover dictionary.
                case -1: writer.Write((byte)0xA5); break;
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
