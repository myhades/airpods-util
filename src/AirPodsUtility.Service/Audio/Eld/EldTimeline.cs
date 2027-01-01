using System.Buffers.Binary;
namespace AirPodsUtility.Service;

// 48 kHz stereo. Source and transport use the same timeline; do not
// change the RTP clock to implement wall-clock drift.
internal sealed class EldTimeline
{
    // RTP sequence and AU index count transmitted packets. The sample clock
    // also includes complete frames discarded while controller credits ran out.
    internal long Skipped { get; private set; }
    internal int SkipLate(long lateMs)
    {
        if (lateMs < 10) return 0;
        int blocks = checked((int)(lateMs / 10));
        NextMs += blocks * 10L;
        Skipped += blocks;
        return blocks;
    }

    internal int Index { get; private set; }
    internal long NextMs { get; private set; }
    internal int RemainingMs { get; private set; }
    private int _report, _target;
    private long _until;

    internal void Request(int target, int report)
    {
        if (target is not (30 or 60 or 150)) throw new ArgumentOutOfRangeException(nameof(target));
        _target = target;
        _report = report;
        RemainingMs = 0;
        _until = NextMs + 2000;
    }

    internal bool Feedback(int report, int tenths)
    {
        if (_target == 0 || NextMs >= _until || report <= _report || tenths is <= 0 or >= 65535) return false;
        int diff = tenths / 10 - _target;
        if (_target != 150 && Math.Abs(diff) > 10) diff -= Math.Sign(diff) * 10;
        RemainingMs = Math.Clamp(diff, -150, 150);
        _target = 0;
        return true;
    }

    // A real endpoint cannot be pulled faster like the USB test source.
    // Only spend available PCM headroom, with a one-block jitter reserve.
    internal void Advance(int? availableFrames = null)
    {
        int step = Math.Sign(RemainingMs);
        if (availableFrames is int available &&
            (NextMs >= _until || (step < 0 && available < 1440) || (step > 0 && available > 960)))
            step = 0;
        RemainingMs -= step;
        NextMs += 10 + step;
        Index++;
    }

    internal void Packet(Span<byte> dest, ushort sequence, ReadOnlySpan<byte> au)
    {
        if (au.Length is < 1 or > 321 || dest.Length != au.Length + 16)
            throw new ArgumentException("Expected one raw AAC-ELD frame and its 16-byte header");
        dest[0] = 0x80;
        dest[1] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(dest[2..], sequence);
        BinaryPrimitives.WriteUInt32BigEndian(dest[4..], unchecked((uint)(Index + Skipped) * 480));
        BinaryPrimitives.WriteUInt32BigEndian(dest[8..], 0x11223344);
        BinaryPrimitives.WriteUInt16BigEndian(dest[12..], (ushort)(0xB000 | ((Index + 1) & 4095)));
        BinaryPrimitives.WriteUInt16BigEndian(dest[14..], (ushort)(0x1000 | au.Length));
        au.CopyTo(dest[16..]);
    }
}
