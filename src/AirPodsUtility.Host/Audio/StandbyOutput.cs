using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AirPodsUtility.Service;
using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Audio;

// A disposable USB Audio Class 1 render endpoint, available before the physical
// endpoint disappears. Its clock only advances by one URB per pacing interval.
// Never record, forward or persist the temporary render packets.
internal sealed class StandbyOutput
{
    private const string Bus = "1-97";
    public ulong Address { get; }
    public SemaphoreSlim Started { get; } = new(0, 1);
    public bool Active => Volatile.Read(ref _alt) == 1;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;

    private long _startedAt;
    public long StartedAt => Volatile.Read(ref _startedAt);
    internal const int HoldLimit = 5000;
    internal static int HoldRemaining(long start, long now) => (int)Math.Clamp(start + HoldLimit - now, 0, HoldLimit);
    public bool Released => _drain.IsSet;
    private readonly ManualResetEventSlim _drain = new();
    public void ReleaseClock() => _drain.Set();

    private void SetAlt(byte alt)
    {
        if (alt == 1 && !Active) Volatile.Write(ref _startedAt, Environment.TickCount64);
        Volatile.Write(ref _alt, alt);
        if (alt == 1 && Started.CurrentCount == 0) Started.Release();
    }

    private CancellationTokenSource? _follow;
    private Task _volumeTask = Task.CompletedTask;
    private readonly ManualResetEvent _synced = new(false);
    public bool VolumeSynced => _synced.WaitOne(0);
    public bool WasDefault { get; set; }
    public Task? Restoring { get; set; }

    // Only the active side writes. The connected listener sleeps on a Core
    // Audio notification; while detached the virtual volume is authoritative.
    public void FollowVolume()
    {
        if (_follow != null || _stop.IsCancellationRequested) return;
        _synced.Reset();
        var source = _follow = new CancellationTokenSource();
        _volumeTask = Task.Factory.StartNew(() =>
        {
            int hr = Native.apu_standby_volume(Address, source.Token.WaitHandle.SafeWaitHandle.DangerousGetHandle(),
                _synced.SafeWaitHandle.DangerousGetHandle());
            if (hr < 0 && !source.IsCancellationRequested) Log.Warn("standby", $"Volume listener: 0x{hr:X8}");
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public async Task StopFollowingAsync()
    {
        var source = _follow;
        if (source == null) return;
        _follow = null;
        source.Cancel();
        await _volumeTask;
        source.Dispose();
    }

    public async Task CloseAsync()
    {
        _stop.Cancel();
        await StopFollowingAsync();
        await _worker;
    }

    public bool Closed => _worker.IsCompleted;

    private async Task RunAsync()
    {
        try
        {
            _ = StartFrameOf(1); // Validate the clock before registering an output.
            using var server = new UsbIpServer();
            var info = UsbIp.DeviceInfo(Bus, Device, Config, 2);
            var (client, port) = await server.AttachAsync(Bus, info, CancellationToken.None).ConfigureAwait(false);
            try
            {
                using var stop = _stop.Token.Register(client.Dispose);
                if (!_stop.IsCancellationRequested) Serve(client);
            }
            finally
            {
                if (port > 0) UsbIpServer.Detach(port);
                client.Dispose();
            }
        }
        catch (Exception ex) { Log.Warn("standby", $"Endpoint ended: {ex.Message}"); }
    }

    [DllImport("kernelbase.dll", ExactSpelling = true)]
    private static extern void QueryInterruptTimePrecise(out ulong time);
    internal static uint StartFrameOf(int packets)
    {
        QueryInterruptTimePrecise(out ulong time);
        return (uint)(time / 10_000 - (uint)packets);
    }
    private byte[] Device { get; }
    private byte[] Config { get; }
    private const int Rate = 48000;
    private readonly Dictionary<byte, byte[]> _strings = [];
    private byte _alt, _configuration;
    private volatile bool _muted;
    private short _volume;
    private const short MinVolume = -60 * 256;

    public StandbyOutput(ulong address)
    {
        Address = address;
        Device = [18, 1, 16, 1, 0, 0, 0, 64, 9, 18, 2, 0, 0, 1, 1, 2, 3, 1];
        _strings[0] = UsbIp.EnglishLanguages;
        _strings[1] = UsbIp.StringDescriptor("AirPods Utility");
        _strings[2] = UsbIp.StringDescriptor("AirPods Standby");
        _strings[3] = UsbIp.StringDescriptor("APUStandby01");
        _strings[4] = UsbIp.StringDescriptor("Headphones");
        var b = new List<byte>();
        void A(params byte[] x) => b.AddRange(x);
        A(9, 0x02, 0, 0, 2, 1, 0, 0x80, 50);
        A(9, 0x04, 0, 0, 0, 0x01, 0x01, 0x00, 0);
        A(9, 0x24, 0x01, 0x00, 0x01, 40, 0, 1, 1);
        A(12, 0x24, 0x02, 1, 0x01, 0x01, 0, 2, 0x03, 0x00, 0, 0);
        A(9, 0x24, 0x03, 3, 0x02, 0x03, 0, 2, 4);
        A(10, 0x24, 0x06, 2, 1, 1, 0x03, 0, 0, 0);
        A(9, 0x04, 1, 0, 0, 0x01, 0x02, 0x00, 0);
        A(9, 0x04, 1, 1, 1, 0x01, 0x02, 0x00, 0);
        A(7, 0x24, 0x01, 1, 1, 0x01, 0x00);
        A(11, 0x24, 0x02, 1, 2, 2, 16, 1, 0x80, 0xBB, 0x00);
        A(9, 0x05, 0x01, 0x09, 196, 0, 1, 0, 0);
        A(7, 0x25, 0x01, 0x01, 0, 0, 0);
        Config = [.. b];
        BinaryPrimitives.WriteUInt16LittleEndian(Config.AsSpan(2), (ushort)Config.Length);
        _worker = Task.Run(RunAsync);
    }

    private void Serve(TcpClient client)
    {
        NetworkStream s = client.GetStream();
        var write = new Lock();
        var jobs = new BlockingCollection<(uint Seq, byte[] Descriptors, int Packets)>();
        var pending = new ConcurrentDictionary<uint, bool>();
        void Send(byte[] frame)
        {
            lock (write)
            {
                s.Write(frame);
            }
        }
        var pacer = new Thread(() =>
        {
            try
            {
                foreach (var job in jobs.GetConsumingEnumerable())
                {
                    if (!pending.ContainsKey(job.Seq)) continue;
                    // 10 ms transfers every 450 ms. A single multi-second hold
                    // invalidates the Windows endpoint on this controller.
                    // Bound the hold independently of paging, COM and UI stalls.
                    int budget = Math.Min(450, HoldRemaining(StartedAt, Environment.TickCount64));
                    if (budget > 0 && !_drain.IsSet) _drain.Wait(budget, _stop.Token);
                    else if (_stop.Token.WaitHandle.WaitOne(job.Packets)) return;
                    if (!pending.TryRemove(job.Seq, out _))
                    {
                        continue; // unlinked
                    }
                    var lengths = new int[job.Packets];
                    for (int i = 0; i < lengths.Length; i++)
                        lengths[i] = (int)UsbIp.U32(job.Descriptors, i * 16 + 4);
                    Send(UsbIp.RetIso(job.Seq, 0, StartFrameOf(job.Packets), job.Descriptors, job.Packets,
                        isIn: false, new IsoResult([], [], lengths, new int[job.Packets])));
                }
            }
            catch (Exception e)
            {
                if (!_stop.IsCancellationRequested) Log.Warn("standby", $"Clock stopped: {e.Message}");
                client.Dispose();
            }
        }) { IsBackground = true, Name = "standby clock" };
        pacer.Start();

        var header = new byte[48];
        try
        {
            while (true)
            {
                s.ReadExactly(header);
                uint cmd = UsbIp.U32(header, 0);
                uint seq = UsbIp.U32(header, 4);
                uint dir = UsbIp.U32(header, 12);
                uint ep = UsbIp.U32(header, 16);
                if (cmd == UsbIp.CmdUnlink)
                {
                    Send(UsbIp.RetUnlinkFrame(seq, pending.TryRemove(UsbIp.U32(header, 20), out _) ? UsbIp.ECONNRESET : 0));
                    continue;
                }
                if (cmd != UsbIp.CmdSubmit)
                {
                    throw new IOException($"unknown USB/IP command {cmd}");
                }
                uint length = UsbIp.U32(header, 24);
                uint packets = UsbIp.U32(header, 32);
                if (length > 65536 || (packets != UsbIp.NoIso && packets > 256))
                    throw new IOException("Invalid standby transfer size");
                byte[] outData = dir == 0 && length > 0 ? new byte[length] : [];
                s.ReadExactly(outData);
                byte[] descriptors = [];
                if (packets != UsbIp.NoIso && packets > 0)
                {
                    descriptors = new byte[16 * packets];
                    s.ReadExactly(descriptors);
                }
                if (ep == 0)
                {
                    (byte[]? data, int status) = Control(header.AsSpan(40, 8), outData);
                    if (data is not null && data.Length > length)
                    {
                        data = data[..(int)length];
                    }
                    uint actual = dir == 0 ? (status == 0 ? (uint)outData.Length : 0) : (uint)(data?.Length ?? 0);
                    Send(UsbIp.Ret(seq, status, actual, dir == 1 ? data ?? [] : []));
                    continue;
                }
                if (ep == 1 && dir == 0 && descriptors.Length > 0)
                {
                    pending[seq] = true;
                    jobs.Add((seq, descriptors, (int)packets));
                    continue;
                }
                Send(UsbIp.Ret(seq, UsbIp.EPIPE, 0, []));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or EndOfStreamException)
        {
            if (!_stop.IsCancellationRequested) Log.Info("standby", $"USB/IP connection ended: {e.Message}");
        }
        finally
        {
            jobs.CompleteAdding();
            client.Dispose();
            pacer.Join(1000);
            _configuration = 0;
            SetAlt(0);
        }
    }

    private (byte[]? Data, int Status) Control(ReadOnlySpan<byte> setup, byte[] outData)
    {
        byte rt = setup[0];
        byte req = setup[1];
        ushort value = BinaryPrimitives.ReadUInt16LittleEndian(setup[2..]);
        ushort index = BinaryPrimitives.ReadUInt16LittleEndian(setup[4..]);
        if ((rt & 0x60) == 0)
        {
            switch (req)
            {
                case 0x06:
                    {
                        int type = value >> 8;
                        if (type == 1)
                        {
                            return (Device, 0);
                        }
                        if (type == 2)
                        {
                            return (Config, 0);
                        }
                        return type == 3 && _strings.TryGetValue((byte)value, out byte[]? str) ? (str, 0) : (null, UsbIp.EPIPE);
                    }
                case 0x05:
                    return (null, 0);
                case 0x09:
                    _configuration = (byte)value;
                    SetAlt(0);
                    return (null, 0);
                case 0x08:
                    return ([_configuration], 0);
                case 0x0B:
                    if (index == 1)
                    {
                        SetAlt((byte)value);
                        return (null, 0);
                    }
                    return index == 0 && value == 0 ? (null, 0) : (null, UsbIp.EPIPE);
                case 0x0A:
                    return ([index == 1 ? _alt : (byte)0], 0);
                case 0x00:
                    return ([0, 0], 0);
                case 0x01:
                case 0x03:
                    return (null, 0);
                default:
                    return (null, UsbIp.EPIPE);
            }
        }
        int recipient = rt & 0x1F;
        if (recipient == 0x02 && (value >> 8) == 0x01 && (byte)index == 0x01)
        {
            // Endpoint sampling frequency: only 48 kHz.
            if (req == 0x01)
            {
                int rate = outData.Length >= 3 ? outData[0] | (outData[1] << 8) | (outData[2] << 16) : 0;
                return rate is Rate or 0 ? (null, 0) : (null, UsbIp.EPIPE);
            }
            if (req is 0x81 or 0x82 or 0x83)
            {
                return ([0x80, 0xBB, 0x00], 0);
            }
            if (req == 0x84)
            {
                return ([1, 0, 0], 0);
            }
        }
        if (recipient == 0x01 && (index >> 8) == 2)
        {
            // Feature unit 2: volume -60..0 dB with fine steps to preserve the Windows slider.
            int selector = value >> 8;
            if (selector == 1)
            {
                if (req == 0x01 && outData.Length >= 1)
                {
                    _muted = outData[0] != 0;
                }
                return req == 0x01 ? (null, 0) : ([_muted ? (byte)1 : (byte)0], 0);
            }
            if (selector == 2)
            {
                if (req == 0x01 && outData.Length >= 2)
                {
                    _volume = Math.Clamp(BinaryPrimitives.ReadInt16LittleEndian(outData), MinVolume, (short)0);
                }
                if (req == 0x01)
                {
                    return (null, 0);
                }
                short v = req switch { 0x81 => _volume, 0x82 => MinVolume, 0x84 => 16, _ => 0 };
                return ([(byte)v, (byte)(v >> 8)], 0);
            }
        }
        Log.Warn("standby", $"stall: control rt=0x{rt:X2} req=0x{req:X2} v=0x{value:X4} i=0x{index:X4}");
        return (null, UsbIp.EPIPE);
    }

}
