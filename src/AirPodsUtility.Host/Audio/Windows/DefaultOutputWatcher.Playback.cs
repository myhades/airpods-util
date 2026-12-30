using System.Runtime.InteropServices;

namespace AirPodsUtility.Host.Core;

public sealed partial class DefaultOutputWatcher
{
    // Use a worker-local enumerator, never the UI apartment's COM pointer.
    // null means Windows couldn't answer. A different default output is perfectly valid.
    internal static bool? HasActiveRender(ulong address) => WithRender(address, null);

    internal static unsafe int? EndpointVolume(ulong address, int? requested)
    {
        int? result = null;
        WithRender(address, ptr =>
        {
            void* endpoint = (void*)ptr;
            void* volume = null;
            Guid iid = new("5CDF2C82-841E-4546-9722-0CF74078229A");
            if (((delegate* unmanaged<void*, Guid*, uint, void*, void**, int>)Slot(endpoint, 3))
                (endpoint, &iid, ClsctxInprocServer, null, &volume) < 0) return;
            try
            {
                if (requested is >= 0 and <= 100 &&
                    ((delegate* unmanaged<void*, float, Guid*, int>)Slot(volume, 7))(volume, requested.Value / 100f, null) < 0) return;
                float level;
                if (((delegate* unmanaged<void*, float*, int>)Slot(volume, 9))(volume, &level) >= 0)
                    result = (int)Math.Round(level * 100);
            }
            finally { Release(volume); }
        });
        return result;
    }

    private static unsafe bool? WithRender(ulong address, Action<nint>? visit)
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
                (enumerator, RenderFlow, 1, &devices) < 0) return null;
            uint count;
            if (((delegate* unmanaged<void*, uint*, int>)Slot(devices, 3))(devices, &count) < 0) return null;
            for (uint i = 0; i < count; ++i)
            {
                void* endpoint = null;
                if (((delegate* unmanaged<void*, uint, void**, int>)Slot(devices, 4))(devices, i, &endpoint) < 0) continue;
                try
                {
                    if (RenderContainer(endpoint) != target) continue;
                    visit?.Invoke((nint)endpoint);
                    return true;
                }
                finally { Release(endpoint); }
            }
            return false;
        }
        finally
        {
            if (devices != null) Release(devices);
            if (enumerator != null) Release(enumerator);
            CoUninitialize();
        }
    }

    private static unsafe Guid? RenderContainer(void* endpoint)
    {
        // IMMDevice::OpenPropertyStore(STGM_READ), IPropertyStore::GetValue
        void* store;
        if (((delegate* unmanaged<void*, uint, void**, int>)Slot(endpoint, 4))(endpoint, 0, &store) < 0) return null;
        PropertyKey key = new() { FormatId = Native.ContainerFormat, PropertyId = 2 };
        PropVariant value = default;
        try
        {
            int hr = ((delegate* unmanaged<void*, PropertyKey*, PropVariant*, int>)Slot(store, 5))(store, &key, &value);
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
