using System.Runtime.InteropServices;

namespace AirPodsUtility.Host.Core;

public sealed partial class DefaultOutputWatcher
{
    // Use a worker-local enumerator, never the UI apartment's COM pointer.
    // null means Windows couldn't answer. A different default output is perfectly valid.
    internal static bool? HasActiveRender(ulong address) => WithRender(address, null);

    internal static string DescribeRender(ulong address)
    {
        var matches = new List<string>();
        bool? result = WithRender(address, ptr => matches.Add(EndpointState(ptr)), 15);
        return result == null ? $"incomplete [{string.Join(",", matches)}]" :
            matches.Count == 0 ? "absent" : string.Join(",", matches);
    }

    private static unsafe string EndpointState(nint ptr)
    {
        void* endpoint = (void*)ptr;
        uint state = 0;
        int hr = ((delegate* unmanaged<void*, uint*, int>)Slot(endpoint, 6))(endpoint, &state);
        string label = hr < 0 ? $"GetState=0x{hr:X8}" : state switch
        {
            1 => "Active", 2 => "Disabled", 4 => "NotPresent", 8 => "Unplugged", _ => $"state={state}"
        };
        char* id = null;
        if (((delegate* unmanaged<void*, char**, int>)Slot(endpoint, 5))(endpoint, &id) < 0) return label;
        try { return $"{new string(id)} {label}"; }
        finally { Marshal.FreeCoTaskMem((nint)id); }
    }

    internal static unsafe (int? Level, bool Applied) EndpointVolume(ulong address, int? requested)
    {
        int? result = null;
        bool applied = false;
        var found = WithRender(address, ptr =>
        {
            void* endpoint = (void*)ptr;
            void* volume = null;
            Guid iid = new("5CDF2C82-841E-4546-9722-0CF74078229A");
            int hr = ((delegate* unmanaged<void*, Guid*, uint, void*, void**, int>)Slot(endpoint, 3))
                (endpoint, &iid, ClsctxInprocServer, null, &volume);
            if (hr < 0) { Log.Warn("volume", $"Activate failed 0x{hr:X8}"); return; }
            try
            {
                if (requested is >= 0 and <= 100)
                {
                    long start = Environment.TickCount64;
                    hr = ((delegate* unmanaged<void*, float, Guid*, int>)Slot(volume, 7))(volume, requested.Value / 100f, null);
                    long elapsed = Environment.TickCount64 - start;
                    if (hr < 0)
                    {
                        // Failed hardware writes can still update Windows' scalar cache.
                        // A readback or sending the same value again cannot confirm delivery.
                        string detail = hr == unchecked((int)0x80070006) ? " (invalid handle)" : "";
                        string state = EndpointState(ptr);
                        uint hw = 0;
                        int caps = ((delegate* unmanaged<void*, uint*, int>)Slot(volume, 19))(volume, &hw);
                        float cached = 0;
                        int read = ((delegate* unmanaged<void*, float*, int>)Slot(volume, 9))(volume, &cached);
                        Log.Warn("volume", $"Set failed 0x{hr:X8}{detail} on {Mac.Format(address)} {state}, " +
                            $"elapsed={elapsed}ms hardware={hw}/0x{caps:X8} read=0x{read:X8} " +
                            $"cacheMatches={read >= 0 && Math.Abs(cached * 100 - requested.Value) < .5f}");
                        return;
                    }
                    applied = true;
                    Log.Info("volume", $"{Mac.Format(address)}: scalar accepted locally in {elapsed}ms");
                }
                float level;
                hr = ((delegate* unmanaged<void*, float*, int>)Slot(volume, 9))(volume, &level);
                if (hr >= 0) result = (int)Math.Round(level * 100);
                else Log.Warn("volume", $"Read failed 0x{hr:X8}");
            }
            finally { Release(volume); }
        });
        if (found != true && requested.HasValue)
            Log.Warn("volume", $"{Mac.Format(address)}: lookup={found?.ToString() ?? "unknown"} {DescribeRender(address)}");
        return (result, applied);
    }

    private static unsafe bool? WithRender(ulong address, Action<nint>? visit, uint mask = 1)
    {
        if (Native.DeviceContainer(address) is not Guid target) return null;
        int hr = CoInitializeEx(null, 0);
        if (hr < 0) return null;
        void* enumerator = null;
        void* devices = null;
        try
        {
            if (CoCreateInstance(MmDeviceEnumeratorClass, null, ClsctxInprocServer,
                    MmDeviceEnumeratorInterface, &enumerator) < 0) return null;
            // IMMDeviceEnumerator::EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE)
            if (((delegate* unmanaged<void*, int, uint, void**, int>)Slot(enumerator, 3))
                (enumerator, RenderFlow, mask, &devices) < 0) return null;
            uint count;
            if (((delegate* unmanaged<void*, uint*, int>)Slot(devices, 3))(devices, &count) < 0) return null;
            bool complete = true;
            bool matched = false;
            for (uint i = 0; i < count; ++i)
            {
                void* endpoint = null;
                if (((delegate* unmanaged<void*, uint, void**, int>)Slot(devices, 4))(devices, i, &endpoint) < 0)
                {
                    complete = false;
                    continue;
                }
                try
                {
                    if (RenderContainer(endpoint, ref complete) != target) continue;
                    visit?.Invoke((nint)endpoint);
                    if (mask == 1) return true;
                    matched = true;
                }
                finally { Release(endpoint); }
            }
            return complete ? matched : null;
        }
        finally
        {
            if (devices != null) Release(devices);
            if (enumerator != null) Release(enumerator);
            CoUninitialize();
        }
    }

    private static unsafe Guid? RenderContainer(void* endpoint, ref bool complete)
    {
        // IMMDevice::OpenPropertyStore(STGM_READ), IPropertyStore::GetValue
        void* store;
        if (((delegate* unmanaged<void*, uint, void**, int>)Slot(endpoint, 4))(endpoint, 0, &store) < 0)
        {
            complete = false;
            return null;
        }
        PropertyKey key = new() { FormatId = Native.ContainerFormat, PropertyId = 2 };
        PropVariant value = default;
        try
        {
            int hr = ((delegate* unmanaged<void*, PropertyKey*, PropVariant*, int>)Slot(store, 5))(store, &key, &value);
            if (hr < 0) complete = false;
            return hr >= 0 && value.Kind == 72 && value.Id != null ? *value.Id : null; // VT_CLSID
        }
        finally
        {
            PropVariantClear(&value);
            Release(store);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private unsafe struct PropVariant
    {
        [FieldOffset(0)] public ushort Kind;
        [FieldOffset(8)] public Guid* Id;
    }

    [LibraryImport("ole32.dll")]
    private static unsafe partial int PropVariantClear(PropVariant* value);

    [LibraryImport("ole32.dll")]
    private static unsafe partial int CoInitializeEx(void* reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();
}
