using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32;

namespace AirPodsUtility.Host.Core;

// One opt-in endpoint per trial installation. Never send audio over this page.
internal sealed unsafe class SpatialEndpoint : IDisposable
{
    private readonly MemoryMappedViewAccessor _view;
    private byte* _data;
    private readonly object _monitor = new();
    private System.Threading.Timer? _timer;

    internal static string Latency(ulong address)
    {
        try
        {
            return Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\AirPodsUtility\Spatial",
                $"Latency-{address:X12}", null) switch { 60 => "standard", 30 => "enhanced", _ => "disabled" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return "disabled"; }
    }

    internal static bool Installed(ulong address)
    {
        try
        {
            return Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\AirPodsUtility\Spatial", "Pair", null)
                as string == address.ToString("X12");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static SpatialEndpoint? Open(ulong address)
    {
        try
        {
            if (!Installed(address)) return null;
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "AirPods Utility Spatial", "pose.bin");
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (file.Length != 96) return null;
            using var map = MemoryMappedFile.CreateFromFile(file, null, file.Length, MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, true);
            return new(map.CreateViewAccessor());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Warn("motion", ex.Message);
            return null;
        }
    }

    private SpatialEndpoint(MemoryMappedViewAccessor view)
    {
        _view = view;
        byte* data = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref data);
        _data = data;
        Publish(0, 0, false);
    }

    // No audio device polling. This is a counter on the opt-in endpoint's
    // shared page. The audio thread never waits for the observer.
    internal void Watch(Action<bool> changed)
    {
        lock (_monitor)
        {
            if (_data == null || _timer != null) return;
            uint last = Volatile.Read(ref *(uint*)(_data + 76));
            int ticks = 0;
            bool active = false;
            _timer = new System.Threading.Timer(_ =>
            {
                lock (_monitor)
                {
                    if (_data == null) return;
                    uint current = Volatile.Read(ref *(uint*)(_data + 76));
                    bool signal = current != last;
                    last = current;
                    if (signal == active) { ticks = 0; return; }
                    // Require sustained material, bridge brief speech gaps.
                    if (++ticks < (signal ? 2 : 8)) return;
                    ticks = 0;
                    active = signal;
                    changed(active);
                }
            }, null, 100, 100);
        }
    }

    // Called only under HeadTracking's gate. stamp is the commit marker.
    internal void Publish(float yaw, float speed, bool valid, float elevation = 0, float verticalSpeed = 0, bool stationary = false)
    {
        Interlocked.Exchange(ref *(long*)_data, -1);
        *(float*)(_data + 8) = yaw;
        *(float*)(_data + 12) = speed;
        *(float*)(_data + 68) = verticalSpeed;
        *(float*)(_data + 84) = elevation;
        long stamp = valid ? Stopwatch.GetTimestamp() : 0L;
        Volatile.Write(ref *(long*)_data, stationary ? -stamp : stamp);
    }

    public void Dispose()
    {
        lock (_monitor)
        {
            if (_data == null) return;
            _timer?.Dispose();
            Publish(0, 0, false);
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _data = null;
            _view.Dispose();
        }
    }
}
