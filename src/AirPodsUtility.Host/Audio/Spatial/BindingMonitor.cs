using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace AirPodsUtility.Host.Core;

// Subscribe once per host. A device can be enrolled after the dashboard opens.
internal sealed class BindingMonitor : IDisposable
{
    private readonly AutoResetEvent _changed = new(false);
    private RegistryKey? _key;
    private RegisteredWaitHandle? _wait;
    private readonly Lock _gate = new();

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree, uint filter,
        SafeWaitHandle signal, bool asynchronous);

    internal void Start(Action refresh, RegistryKey? root = null)
    {
        try
        {
            _key = (root ?? Registry.LocalMachine).OpenSubKey(@"SOFTWARE\AirPodsUtility");
            if (_key == null) return;
            _wait = ThreadPool.RegisterWaitForSingleObject(_changed, (_, _) =>
            {
                try
                {
                    lock (_gate)
                    {
                        if (_key == null) return;
                        Arm();
                    }
                    refresh();
                }
                catch (Exception ex) { Log.Warn("features", ex.Message); }
            }, null, Timeout.Infinite, false);
            Arm();
        }
        catch (Exception ex) { Log.Warn("features", ex.Message); }
    }

    private void Arm()
    {
        // THREAD_AGNOSTIC | NAME | LAST_SET
        int result = RegNotifyChangeKeyValue(_key!.Handle, true, 0x10000005, _changed.SafeWaitHandle, true);
        if (result != 0) Log.Warn("features", $"Binding notification failed ({result})");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _wait?.Unregister(null);
            _key?.Dispose();
            _key = null;
            _changed.Dispose();
        }
    }
}
