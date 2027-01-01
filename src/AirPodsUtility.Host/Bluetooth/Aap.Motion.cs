using System.Buffers.Binary;
using System.Numerics;

namespace AirPodsUtility.Host.Core;

internal static partial class Aap
{
    // A3065 short request, omits the envelope log type used by heart rate.
    internal static byte[] MotionStream(byte sequence, bool start) =>
    [
        4, 0, 4, 0, 0x17, 0, 0, 0, 0x10, 0, 15, 0,
        8, (byte)(sequence & 127), 0x42, 11, 8, 16, 16, 2, 26, 5, 1,
        start ? (byte)0x10 : (byte)0, start ? (byte)0x27 : (byte)0, 0, 0
    ];

    // Return true only for motion-only reports. Mixed reports must still
    // reach the regular sensor decoder. Validate the entire envelope first.
    internal static bool ReadMotion(ReadOnlySpan<byte> packet, HeadTracking? target, long now)
    {
        if (packet is not [4, 0, 4, 0, 0x17, 0, 0, 0, 16, 0, _, _, ..] ||
            BinaryPrimitives.ReadUInt16LittleEndian(packet[10..]) != packet.Length - 12) return false;
        var body = packet[12..];
        if (!IsMessage(body)) return false;
        int pos = 0;
        bool motion = false, other = false, confirmed = false, announced = false;
        while (ReadField(body, ref pos, out int field, out int wire, out _, out var entry))
        {
            if (wire == 2 && entry is [8, 16])
            {
                confirmed |= field == 9;
                announced |= field == 12;
            }
            if (field != 7 || wire != 2) continue;
            if (entry.Length != 62 || entry is not [8, 16, 26, 58, ..])
            {
                other = true;
                continue;
            }
            motion = true;
            if (target == null) continue;
            var data = entry[4..];
            static float Component(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadInt16LittleEndian(b) / 32768f;
            Vector3 xyz = new(Component(data[20..]), Component(data[22..]), Component(data[24..]));
            float norm = xyz.LengthSquared();
            if (norm is 0 or > 1.0001f) continue;
            target.Sample(BinaryPrimitives.ReadUInt64LittleEndian(data[12..]),
                new Quaternion(xyz, MathF.Sqrt(MathF.Max(0, 1 - norm))), now);
        }
        if (confirmed || announced) target?.SensorReport(confirmed, announced);
        return motion && !other;
    }
}
