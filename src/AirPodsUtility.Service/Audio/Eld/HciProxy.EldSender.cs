using System.Buffers.Binary;
using System.Diagnostics;
namespace AirPodsUtility.Service;

// Only substitute an exact, verified sink configuration.
internal sealed partial class HciProxy
{
    internal static readonly Urb CreditReady = new() { Internal = true };
    private bool _creditWake;
    internal sealed class EldSession
    {
        private readonly byte[] _endpoints = new byte[16];
        public byte Sink, Original;
        public int Mode;
        public bool Watching;
        public bool Enabled, Running, Finished;
        public int Generation, Report, Delay;
        public ushort Sequence; public ushort Submitted;
        public readonly Queue<long> Pending = new();
        public void Observe(bool outgoing, ReadOnlySpan<byte> d)
        {
            if (d.Length < 2 || (d[0] & 12) != 0) return;
            int label = d[0] >> 4;
            if (outgoing && (d[0]&3)==0) {
                _endpoints[label] = d.Length==3 && d[1]==12 ? d[2] : (byte)0;
                if(d[1] is 8 or 9 or 10) { Generation++; Finished=false; }
            }
            if (d[1] is 7 or 8 or 9) Log.Debug("eld",$"signal out={outgoing} {Convert.ToHexString(d)}");
            if (!outgoing && (d[0]&3)==2 && d[1]==12 && _endpoints[label]!=0 &&
                d[2..].SequenceEqual(Convert.FromHexString("0100071000FF4C00000001800080008C0083E8000800")))
            {
                Sink=_endpoints[label];
                Log.Info("eld",$"verified ELD sink {Sink>>2}");
            }
            if (!outgoing && d.Length==5 && (d[0]&3)==0 && d[1]==13) {
                int delay=BinaryPrimitives.ReadUInt16BigEndian(d[3..]);
                if(delay is >0 and <65535) { Delay=delay; Report++; }
            }
        }
    }

    private bool EldIntercept(Link link, AvdtpState a, ushort cid, Span<byte> p, bool single)
    {
        var t=link.Timing!.Session;
        var d=p[4..];
        if(cid==a.SignalRemote && d.Length>=3 && (d[0]&15)==0)
        {
            if(d[1]==3)
            {
                t.Generation++;
                t.Enabled=false;
                t.Mode = EldOutput.Target(link.Address);
                if (t.Mode == 0) return false;
                string? reason = !single ? "fragmented configuration" :
                    t.Sink == 0 ? "compatible AAC-ELD sink not confirmed" :
                    _aclMaxLength < 341 || _aclBuffers < 3 ? "controller packet capacity" :
                    d.Length != 18 || !d[4..].SequenceEqual(Convert.FromHexString("01000708000280008483E8000800"))
                        ? "unsupported Windows audio configuration" : null;
                if (reason != null)
                {
                    Log.Info("eld", $"Keeping Windows audio: {reason}");
                    return false;
                }
                var config=Convert.FromHexString("000300000100071000FF4C0000000180008000840083E8000800");
                config[0]=d[0]; config[2]=t.Sink; config[3]=d[3];
                t.Original=d[2]; t.Enabled=true;
                a.LocalSeid=(byte)(d[3]>>2); a.Seid=(byte)(t.Sink>>2); a.LastWindowsLabel=d[0]>>4;
                Log.Info("eld",$"configure {Convert.ToHexString(config)}");
                SendL2capLocked(link,cid,config);
                return true;
            }
            if(t.Enabled && d[2]==t.Original && d[1] is >=4 and <=10) d[2]=t.Sink;
        }
        if(!t.Enabled || cid!=a.MediaRemote || cid==0) return false;
        link.DroppingPdu=BinaryPrimitives.ReadUInt16LittleEndian(p)+4>p.Length;
        if(!t.Running && !t.Finished && a.Streaming && a.WindowsStreaming && !link.A2dpHeld)
        {
            t.Running=true;
            int epoch=t.Generation;
            new Thread(()=>RunEld(link,a,t,epoch)){IsBackground=true,Name="AAC-ELD",Priority=ThreadPriority.AboveNormal}.Start();
        }
        return true;
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint period);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeEndPeriod(uint period);
    private void RunEld(Link link, AvdtpState a,EldSession t,int epoch)
    {
        bool hires=timeBeginPeriod(1)==0;
        int n=0, target=150;
        var clock = new EldTimeline();
        long start=Stopwatch.GetTimestamp(), deadline=start;
        bool Live()=>_links.GetValueOrDefault(link.Handle)==link && link.Avdtp==a && t.Enabled;
        void SetBuffer(byte ms)
        {
            if(link.Aap is not {IsOpen:true} ch)return;
            SendL2capLocked(link,ch.RemoteCid,[4,0,4,0,9,0,11,ms,0,0,0]);
            clock.Request(ms,t.Report); target=ms;
            Log.Info("eld",$"n={n} request={ms} last={t.Delay} serial={t.Report}");
        }
        try
        {
            using var pacer = new EldPacer();
            using var source = new EldOutput();
            double trim = 0;
            byte[] rtp=new byte[337];
            start=deadline=Stopwatch.GetTimestamp();

            while(true)
            {
                pacer.Wait(deadline);
                lock (_gate)
                {
                    // A long controller stall must not kill the rest of the stream.
                    while (t.Pending.Count >= 5 && Live() && epoch == t.Generation &&
                        a.Streaming && a.WindowsStreaming && !link.A2dpHeld)
                        Monitor.Wait(_gate, 50);
                    if (!Live() || epoch != t.Generation || !a.Streaming || !a.WindowsStreaming || link.A2dpHeld) break;
                }
                long awake=Stopwatch.GetTimestamp();
                int missed = clock.SkipLate((awake - deadline) * 1000 / Stopwatch.Frequency);
                ReadOnlySpan<byte> au = source.Pull(missed);
                trim += source.ClockTrim;
                long ready=Stopwatch.GetTimestamp();
                lock(_gate)
                {
                    if(!Live() || epoch!=t.Generation || !a.Streaming || !a.WindowsStreaming ||
                       link.A2dpHeld || link.CallAudio || link.MicStreaming || link.MicReported) break;
                    if (n == 0)
                    {
                        start = Stopwatch.GetTimestamp();
                        Log.Info("eld", $"endpoint started seq={t.Sequence} target={t.Mode}");
                    }
                    if (target == 150 && link.Aap is { IsOpen: true }) SetBuffer((byte)t.Mode);
                    if(clock.Feedback(t.Report,t.Delay))
                        Log.Debug("eld",$"n={n} fresh report={t.Delay} adjustment={clock.RemainingMs}");
                    var packet=rtp.AsSpan(0,au.Length+16);
                    clock.Packet(packet,t.Sequence++,au);
                    long queue=Stopwatch.GetTimestamp();
                    if(n>0 && queue-deadline>Stopwatch.Frequency/200)
                        Log.Info("eld-stall",$"seq={unchecked((ushort)(t.Sequence-1))} wake={(awake-deadline)*1000.0/Stopwatch.Frequency:F2} fetch={(ready-awake)*1000.0/Stopwatch.Frequency:F2} gate={(queue-ready)*1000.0/Stopwatch.Frequency:F2}");
                    t.Pending.Enqueue(queue);
                    SendL2capLocked(link,a.MediaRemote,packet);
                    clock.Advance(source.AvailableFrames);
                    n=clock.Index;
                    deadline=start+clock.NextMs*Stopwatch.Frequency/1000;
                    deadline += (long)(trim * Stopwatch.Frequency / 1000);
                    if (missed > 0 && clock.Skipped == missed)
                        Log.Warn("eld", $"First missed send deadline: skipped={missed} queued={t.Pending.Count} pcm={source.AvailableFrames}");
                    if (missed != 0 || n % 1000 == 0)
                        Log.Debug("eld", $"progress n={n} skipped={missed}/{clock.Skipped} queued={t.Pending.Count} pcm={source.AvailableFrames} frames={source.Frames} signal={source.Nonzero} underrun={source.Underruns} overrun={source.Overruns} report={t.Report}/{t.Delay}");
                }
            }
        }
        catch(Exception ex){lock(_gate) if(epoch==t.Generation)t.Finished=true; Log.Error("eld", "Audio sender stopped unexpectedly", ex); }
        finally
        {
            if(hires)timeEndPeriod(1);
            lock(_gate){
                if(Live() && target!=150)SetBuffer(150);
                t.Running=false;
                Log.Info("eld",$"Stream stopped: slots={n} skipped={clock.Skipped}");
            }
        }
    }
}
