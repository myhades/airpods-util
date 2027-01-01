using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace AirPodsUtility.Host.Core;

// IMMNotificationClient callbacks only signal observers. Coalesce the
// per-role notifications and invalidate older decisions before dispatch.
public sealed partial class DefaultOutputWatcher : IDisposable
{
    private const int ClsctxInprocServer = 0x1;
    private const int RenderFlow = 0; // eRender
    private const int ConsoleRole = 0; // eConsole
    private const int MultimediaRole = 1; // eMultimedia

    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(250);
    private static readonly Guid MmDeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid MmDeviceEnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");

    private readonly Func<Func<bool>, Task> _follow;
    private readonly WindowsAudio _windows;
    private readonly Lock _lock = new();
    private long _version;
    // Created and released on the MTA, never on a Bluetooth or UI thread.
    private unsafe void* _enumerator;
    private unsafe void* _client;
    // Under _lock.
    private bool _pending;
    private bool _running;
    private bool _disposed;

    internal DefaultOutputWatcher(WindowsAudio windows, Func<Func<bool>, Task> follow)
    {
        _windows = windows;
        _follow = follow;
        _ = Task.Run(Register);
    }

    internal void CheckDefault() => OnDefaultDeviceChanged(RenderFlow, ConsoleRole);

    private unsafe void Register()
    {
        void* enumerator;
        int hr = CoCreateInstance(MmDeviceEnumeratorClass, null, ClsctxInprocServer, MmDeviceEnumeratorInterface, &enumerator);
        if (hr < 0)
        {
            Log.Warn("follow", $"default output not followed: MMDeviceEnumerator error 0x{hr:X8}");
            return;
        }
        void* client = ComInterfaceMarshaller<IMMNotificationClient>.ConvertToUnmanaged(new NotificationClient(this));
        // IMMDeviceEnumerator::RegisterEndpointNotificationCallback
        hr = ((delegate* unmanaged<void*, void*, int>)Slot(enumerator, 6))(enumerator, client);
        if (hr < 0)
        {
            ComInterfaceMarshaller<IMMNotificationClient>.Free(client);
            Release(enumerator);
            Log.Warn("follow", $"default output not followed: register error 0x{hr:X8}");
            return;
        }
        lock (_lock)
        {
            if (!_disposed)
            {
                _enumerator = enumerator;
                _client = client;
                _windows.Endpoints.Notify();
                Log.Info("follow", "following the default output");
                return;
            }
        }
        Unregister(enumerator, client);
    }

    public unsafe void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Interlocked.Increment(ref _version);
        }
        if (_enumerator != null) _ = Task.Run(() => Unregister(_enumerator, _client));
    }

    private static unsafe void Unregister(void* enumerator, void* client)
    {
        // IMMDeviceEnumerator::UnregisterEndpointNotificationCallback
        int hr = ((delegate* unmanaged<void*, void*, int>)Slot(enumerator, 7))(enumerator, client);
        ComInterfaceMarshaller<IMMNotificationClient>.Free(client);
        Release(enumerator);
        Log.Info("follow", $"stopped, unregister 0x{hr:X8}");
    }

    /// <summary>1 if the pair is the default console render endpoint, 0 if not, &lt;0 HRESULT. Synchronous; not on the UI thread.</summary>
    [LibraryImport("airpods_native.dll")]
    internal static partial int apu_audio_is_default_output(ulong btAddress);

    // On an audio service thread: flag and return at once.
    private void OnDefaultDeviceChanged(int flow, int role)
    {
        if (flow != RenderFlow || (role != ConsoleRole && role != MultimediaRole))
        {
            return;
        }
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            Interlocked.Increment(ref _version);
            _pending = true;
            if (_running)
            {
                return;
            }
            _running = true;
        }
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            await Task.Delay(CoalesceDelay).ConfigureAwait(false);
            while (TakePending())
            {
                long version = Volatile.Read(ref _version);
                await _follow(() => version == Volatile.Read(ref _version)).ConfigureAwait(false);
            }
        }
        finally
        {
            // A change that came after the last pass (or after a failed one) starts a new worker.
            bool again;
            lock (_lock)
            {
                again = _pending && !_disposed;
                _running = again;
            }
            if (again)
            {
                _ = Task.Run(RunAsync);
            }
        }
    }

    private bool TakePending()
    {
        lock (_lock)
        {
            if (!_pending || _disposed)
            {
                return false;
            }
            _pending = false;
            return true;
        }
    }

    private static unsafe void* Slot(void* instance, int slot) => (*(void***)instance)[slot];

    private static unsafe void Release(void* instance) => ((delegate* unmanaged<void*, uint>)Slot(instance, 2))(instance);

    [LibraryImport("ole32.dll")]
    private static unsafe partial int CoCreateInstance(in Guid classId, void* outer, int context, in Guid interfaceId, void** instance);

    // PROPERTYKEY, passed by value; never read.
    internal readonly struct PropertyKey
    {
        public Guid FormatId { get; init; }
        public uint PropertyId { get; init; }
    }

    [GeneratedComInterface]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    internal partial interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged(nint deviceId, uint newState);

        [PreserveSig]
        int OnDeviceAdded(nint deviceId);

        [PreserveSig]
        int OnDeviceRemoved(nint deviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(int flow, int role, nint defaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged(nint deviceId, PropertyKey key);
    }

    [GeneratedComClass]
    private sealed partial class NotificationClient(DefaultOutputWatcher owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(nint deviceId, uint newState) => Signal();
        public int OnDeviceAdded(nint deviceId) => Signal();
        public int OnDeviceRemoved(nint deviceId) => Signal();

        private int Signal()
        {
            owner._windows.Endpoints.Notify();
            return 0;
        }

        public int OnDefaultDeviceChanged(int flow, int role, nint defaultDeviceId)
        {
            if (flow == RenderFlow) owner._windows.Endpoints.Notify();
            owner.OnDefaultDeviceChanged(flow, role);
            return 0;
        }

        public int OnPropertyValueChanged(nint deviceId, PropertyKey key) => 0;
    }
}
