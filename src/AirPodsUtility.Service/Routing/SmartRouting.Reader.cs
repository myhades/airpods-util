using System.Buffers.Binary;

namespace AirPodsUtility.Service;

internal static partial class SmartRouting
{
    internal enum Kind { None, Playback, Request, Answer, Takeover, Reverse, Routed, Manual, Proactive, Activity }
    internal readonly record struct Relay(Kind Kind, int Score = 0, uint Id = 0, int Result = 0, int IdleSeconds = 0);

    [Flags]
    private enum Field
    {
        RequestId = 1,
        Score = 2,
        Request = 4,
        Answer = 8,
        RemoteScore = 16,
        Category = 32,
        Streaming = 64,
        Release = 128,
        Reverse = 256,
        Reason = 512,
        Nearby = 1024, Idle = 2048, NewPair = 4096,
    }

    // Flat, bounded subset of OPACK observed on the audio arbitration relay.
    // Keep references as offsets into this packet. Never materialize app or device names.
    private ref struct Reader(ReadOnlySpan<byte> bytes, Span<int> slots)
    {
        private readonly ReadOnlySpan<byte> data = bytes;
        private readonly Span<int> references = slots;
        private int _pos, _count;
        public readonly bool Done => _pos == data.Length;

        public bool Read(out ReadOnlySpan<byte> text, out long value)
        {
            text = default;
            value = -1;
            if (_pos >= data.Length) return false;
            int start = _pos;
            int tag = data[start];
            bool reference = tag is >= 0xA0 and <= 0xC0;
            if (reference)
            {
                if (tag - 0xA0 >= _count) return false;
                start = references[tag - 0xA0];
                tag = data[start];
            }
            int next = start + 1;
            if (tag is 1 or 2) value = tag == 1 ? -2 : -3;
            else if (tag is >= 8 and < 0x30) value = tag - 8;
            else if (tag is >= 0x30 and <= 0x33)
            {
                int size = 1 << (tag - 0x30);
                if (next + size > data.Length) return false;
                value = size switch
                {
                    1 => data[next],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(data[next..]),
                    4 => BinaryPrimitives.ReadUInt32LittleEndian(data[next..]),
                    _ => BinaryPrimitives.ReadInt64LittleEndian(data[next..])
                };
                if (value is < 0 or > uint.MaxValue) return false;
                next += size;
            }
            else if (tag is >= 0x40 and <= 0x62)
            {
                int size = tag - 0x40;
                if (tag >= 0x61)
                {
                    if (next + tag - 0x60 > data.Length) return false;
                    size = tag == 0x61 ? data[next] : BinaryPrimitives.ReadUInt16LittleEndian(data[next..]);
                    next += tag - 0x60;
                }
                if (next + size > data.Length) return false;
                text = data.Slice(next, size);
                next += size;
            }
            else return false;
            if (!reference && next > start + 1) references[_count++] = start;
            _pos = reference ? _pos + 1 : next;
            return true;
        }
    }

    internal static Relay Parse(ReadOnlySpan<byte> packet, ulong peer)
    {
        if (peer == 0 || packet.Length is < 16 or > 1024 ||
            !packet.StartsWith("\x04\0\x04\0\x11\0"u8) ||
            (BinaryPrimitives.ReadUInt64LittleEndian(packet[6..]) & 0xFFFFFFFFFFFF) != peer ||
            BinaryPrimitives.ReadUInt16LittleEndian(packet[12..]) != packet.Length - 14 ||
            packet[14] != 1 || packet[15] is < 0xE1 or > 0xEE) return default;
        var reader = new Reader(packet[16..], stackalloc int[28]);
        long id = 0, score = 0, remote = 0, answer = 0, category = 0;
        bool request = false, release = false, reverse = false;
        int state = 0;
        long nearby = -1, idle = -1, fresh = 0;
        Kind reason = Kind.None;
        Field seen = 0;
        for (int i = 0; i < packet[15] - 0xE0; i++)
        {
            if (!reader.Read(out var key, out _) || key.IsEmpty || !reader.Read(out var text, out var n)) return default;
            Field field;
            if (key.SequenceEqual("audioRoutingRequestID"u8)) { field = Field.RequestId; id = n; }
            else if (key.SequenceEqual("audioRoutingScore"u8)) { field = Field.Score; score = n; }
            else if (key.SequenceEqual("audioRoutingHijackRequest"u8)) { field = Field.Request; request = n == -2; }
            else if (key.SequenceEqual("audioRoutingHijackAnswer"u8)) { field = Field.Answer; answer = n; }
            else if (key.SequenceEqual("remotescore"u8)) { field = Field.RemoteScore; remote = n; }
            else if (key.SequenceEqual("otherDeviceAudioCategory"u8)) { field = Field.Category; category = n; }
            else if (key.SequenceEqual("hostStreamingState"u8))
            {
                field = Field.Streaming;
                state = text.SequenceEqual("YES"u8) ? 1 : text.SequenceEqual("NO"u8) ? 2 : 0;
            }
            else if (key.SequenceEqual("audioRoutingSetOwnershipToFalse"u8)) { field = Field.Release; release = n == -2; }
            else if (key.SequenceEqual("audioRoutingShowReverseUI"u8)) { field = Field.Reverse; reverse = n == -2; }
            else if (key.SequenceEqual("reason"u8))
            {
                field = Field.Reason;
                reason = text.SequenceEqual("Hijackv2"u8) ? Kind.Takeover :
                    text.SequenceEqual("ReverseBannerTapped"u8) ? Kind.Reverse :
                    text.SequenceEqual("RoutedToBluetooth"u8) ? Kind.Routed :
                    text.SequenceEqual("ManualRoute"u8) ? Kind.Manual :
                    text.SequenceEqual("ProactiveRouting"u8) ? Kind.Proactive : Kind.None;
            }
            else if (key.SequenceEqual("nearbyAudioScore"u8)) { field = Field.Nearby; nearby = n; }
            else if (key.SequenceEqual("idleTime"u8)) { field = Field.Idle; idle = n; }
            else if (key.SequenceEqual("newTipi"u8)) { field = Field.NewPair; fresh = n; }
            else continue;
            if ((seen & field) != 0) return default;
            seen |= field;
        }
        if (!reader.Done) return default;
        return seen switch
        {
            // Proximity score is independent of audio category and grants no ownership.
            Field.Nearby | Field.Idle or Field.Nearby | Field.Idle | Field.NewPair
                when nearby is >= 0 and <= 255 && idle is >= 0 and <= int.MaxValue =>
                    new(Kind.Activity, (int)nearby, Result: fresh == -2 ? 1 : 0, IdleSeconds: (int)idle),
            Field.RequestId | Field.Score | Field.Request when request && id > 0 && score is >= 100 and <= 999 => new(Kind.Request, (int)score, (uint)id),
            Field.RequestId | Field.Answer | Field.RemoteScore when id > 0 && answer is >= 1 and <= 255 && remote is >= 0 and <= 999 =>
                new(Kind.Answer, (int)remote, (uint)id, (int)answer),
            Field.Category | Field.Streaming when state != 0 && category is >= 0 and <= 999 => new(Kind.Playback, (int)category, Result: state),
            Field.Release | Field.Reason | Field.Score | Field.RemoteScore when release && reason == Kind.Takeover && score is >= 100 and <= 999 => new(Kind.Takeover, (int)score),
            Field.Release | Field.Reason | Field.Reverse when release && reverse && reason == Kind.Reverse => new(Kind.Reverse),
            Field.Release | Field.Reason when release && reason == Kind.Routed => new(Kind.Routed),
            Field.Release | Field.Reason when release && reason == Kind.Manual => new(Kind.Manual),
            Field.Release | Field.Reason when release && reason == Kind.Proactive => new(Kind.Proactive),
            _ => default
        };
    }
}
