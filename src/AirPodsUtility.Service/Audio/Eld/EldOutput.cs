using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Diagnostics;

namespace AirPodsUtility.Service;

// Page-file backed, never pose.bin. Only LocalSystem and the audio engine
// (LocalService) may map the endpoint's post-effect stereo samples.
internal sealed unsafe class EldOutput : IDisposable
{
    const string Key = EndpointEffects.Config;
    static readonly Lock Binding = new();
    const int Capacity = 8192;
    const int Bytes = 64 + Capacity * 8;
    static nint _map;
    static long* _page;
    static ulong _pair;
    static int _mode;
    static int _owner;
    readonly nint _encoder;
    long _cursor;
    bool _primed;
    int _emptyBlocks;
    public int Nonzero;
    public int Underruns, Overruns, Frames;
    public int AvailableFrames;
    public double ClockTrim;
    readonly short[] _pcm = new short[960];
    readonly byte[] _au = new byte[1024];

    [StructLayout(LayoutKind.Sequential)]
    struct Security { public int Length; public nint Descriptor; public int Inherit; }
    [DllImport("advapi32", CharSet = CharSet.Unicode)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, int revision, out nint descriptor, nint size);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern nint CreateFileMappingW(nint file, ref Security sa, uint protect, uint hi, uint lo, string name);
    [DllImport("kernel32")] static extern nint MapViewOfFile(nint handle, uint access, uint hi, uint lo, nuint bytes);
    [DllImport("kernel32")] static extern nint LocalFree(nint p);
    [DllImport("kernel32")] static extern bool CloseHandle(nint h);
    [DllImport("airpods_native.dll")] static extern nint apu_eld_create();
    [DllImport("airpods_native.dll")] static extern void apu_eld_release(nint h);
    [DllImport("airpods_native.dll")] static extern int apu_eld_encode(nint h, short[] pcm, [Out] byte[] au);

    internal static bool Ready => _page != null && _pair != 0;

    internal static void Initialize(string? binding)
    {
        lock (Binding) InitializeLocked(binding);
    }

    static void InitializeLocked(string? binding)
    {
        if (binding != null && _page != null && binding == $"{_pair:X12}") return;
        Volatile.Write(ref _mode, 0);
        _pair = 0;
        if (binding == null) return;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(Key);
            if (k?.GetValue("Pair") as string != binding || !ulong.TryParse(binding, System.Globalization.NumberStyles.HexNumber,
                null, out _pair) || _pair == 0) return;
            if (_page != null)
            {
                Volatile.Write(ref _mode, ReadMode(k!));
                return;
            }
            var test = apu_eld_create();
            if (test == 0) return;
            apu_eld_release(test);
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("D:P(A;;GA;;;SY)(A;;0x0006;;;LS)(A;;0x0006;;;S-1-5-80-2676549577-1911656217-2625096541-4178041876-1366760775)S:(ML;;NW;;;ME)", 1, out var sd, 0)) return;
            try
            {
                var security = new Security { Length = sizeof(Security), Descriptor = sd };
                _map = CreateFileMappingW(-1, ref security, 4, 0, Bytes, @"Global\AirPodsUtility.Eld.v1");
                if (_map == 0) return;
                _page = (long*)MapViewOfFile(_map, 6, 0, 0, Bytes);
                if (_page == null) { CloseHandle(_map); return; }
                Volatile.Write(ref _page[0], 0);
                Volatile.Write(ref _mode, ReadMode(k!));
                Log.Info("eld", $"endpoint bridge ready, target={_mode}");
            }
            finally { LocalFree(sd); }
        }
        catch (Exception ex) { Log.Warn("eld", $"endpoint bridge disabled: {ex.Message}"); }
    }

    static int ReadMode(RegistryKey key) =>
        key.GetValue($"Latency-{_pair:X12}") switch { 60 => 60, 30 => 30, _ => 0 };

    internal static bool SetMode(ulong address, byte value)
    {
        lock (Binding) return SetModeLocked(address, value);
    }

    static bool SetModeLocked(ulong address, byte value)
    {
        if (address != _pair || address == 0 || value is not (0 or 30 or 60) || (value != 0 && _page == null)) return false;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(Key, true);
            if (k?.GetValue("Pair") as string != $"{address:X12}") return false;
            k!.SetValue($"Latency-{address:X12}", (int)value, RegistryValueKind.DWord);
            Volatile.Write(ref _mode, value);
            return true;
        }
        catch (Exception e) { Log.Warn("eld", e.Message); return false; }
    }

    internal static int Target(ulong address) => address == _pair && _page != null ? Volatile.Read(ref _mode) : 0;

    public EldOutput()
    {
        if (_page == null || Interlocked.CompareExchange(ref _owner, 1, 0) != 0)
            throw new IOException("ELD endpoint busy");
        _encoder = apu_eld_create();
        if (_encoder == 0) { Volatile.Write(ref _owner, 0); throw new IOException("ELD encoder unavailable"); }
        _cursor = Volatile.Read(ref _page[1]);
        Volatile.Write(ref _page[0], Environment.TickCount64 + 500);
    }

    public ReadOnlySpan<byte> Pull(int missedBlocks)
    {
        Volatile.Write(ref _page[0], Environment.TickCount64 + 500);
        long end = Volatile.Read(ref _page[1]);
        // Advance the read cursor on the same timeline as RTP. Preserve a
        // complete current block and never read past the post-mix writer.
        if (missedBlocks > 0 && end > _cursor)
            _cursor += Math.Min((long)missedBlocks, Math.Max(0, (end - _cursor) / 480 - 1)) * 480;
        long available = end - _cursor;
        if (available > 2400 || available < 0)
        {
            _cursor = Math.Max(0, end - 960);
            available = end - _cursor;
            Overruns++;
        }
        AvailableFrames = (int)available;
        if (available >= (_primed ? 480 : 960))
        {
            // Keep PCM age bounded without changing RTP timestamps or the
            // sampling rate. Limit trim to 0.2% beyond normal block jitter.
            ClockTrim = available < 720 ? .02 : available > 1440 ? -.02 : 0;
            if (Frames == 0 || _emptyBlocks >= 100)
                Log.Info("eld", $"Post-mix PCM available after {_emptyBlocks} empty blocks");
            _emptyBlocks = 0;
            _primed = true;
            float* input = (float*)(_page + 8);
            for (int i = 0; i < 960; ++i)
            {
                float v = input[(int)((_cursor * 2 + i) & (Capacity * 2 - 1))];
                _pcm[i] = (short)Math.Clamp(v * 32768f, -32768f, 32767f);
            }
            _cursor += 480;
            Frames++;
            if (_pcm.AsSpan().ContainsAnyExcept((short)0)) Nonzero++;
        }
        else
        {
            if (_primed) { Underruns++; Log.Debug("eld", $"PCM underrun at block {Frames}"); }
            if (++_emptyBlocks == 100)
                Log.Warn("eld", $"No post-mix PCM for 1 s, blocks={Frames} signal={Nonzero} writer={end} reader={_cursor}");
            _primed = false;
            ClockTrim = 0;
            Array.Clear(_pcm);
        }
        int size = apu_eld_encode(_encoder, _pcm, _au);
        if (size is < 1 or > 321) throw new IOException("ELD frame length invalid");
        return _au.AsSpan(0, size);
    }

    public void Dispose()
    {
        Volatile.Write(ref _page[0], 0);
        new Span<byte>(_page + 8, Capacity * 8).Clear();
        apu_eld_release(_encoder);
        Volatile.Write(ref _owner, 0);
        Log.Info("eld", $"post-mix blocks={Frames} signal={Nonzero} underruns={Underruns} overruns={Overruns}");
    }
}
