using System.Buffers.Binary;
using System.Diagnostics;

namespace AirPodsUtility.Service;
internal sealed partial class HciProxy
{
    private AudioTiming? _signalBody;

    internal sealed class AudioTiming
    {
        // Routing consumes only 20 bytes (12 after ACL/L2CAP headers).
        // Observe the rest without holding up Windows, even across ACL fragments.
        private readonly byte[] _signal = new byte[64];
        private int _expected, _received;
        public bool PendingSignal => _received < _expected;
        public void BeginSignal(int length)
        {
            _received = 0;
            _expected = Session.Enabled || Session.Watching ? Math.Min(length, _signal.Length) : 0;
        }
        public void AppendSignal(ReadOnlySpan<byte> bytes)
        {
            if (!PendingSignal) return;
            int n = Math.Min(bytes.Length, _expected - _received);
            bytes[..n].CopyTo(_signal.AsSpan(_received));
            _received += n;
            if (!PendingSignal) Signal(false, _signal.AsSpan(0, _received));
        }

        public void Signal(bool outgoing, ReadOnlySpan<byte> data)
        {
            if (Session.Watching) Session.Observe(outgoing, data);
        }
        internal readonly EldSession Session = new();

        public void Submitted(Link link, bool own, int pb, ReadOnlySpan<byte> p)
        {
            if (!own || !Session.Enabled) return;
            bool media = pb != 1 && p.Length >= 16 &&
                BinaryPrimitives.ReadUInt16LittleEndian(p[2..]) == link.Avdtp?.MediaRemote &&
                (p[4] >> 6) == 2;
            int seq = media ? BinaryPrimitives.ReadUInt16BigEndian(p[6..]) : -1;
            long now = Stopwatch.GetTimestamp();
            if (media)
            {
                Session.Submitted++;
                if (Session.Pending.TryDequeue(out long enqueue) && now - enqueue > Stopwatch.Frequency / 100)
                    Log.Info("eld-credit", $"seq={seq} queued={(now-enqueue)*1000.0/Stopwatch.Frequency:F2}");
            }
        }
    }
}
