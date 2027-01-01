using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AirPodsUtility.Host.Nearby;

/// <summary>airpods_native.dll: passive BLE scan for Apple Proximity Pairing adverts.</summary>
internal static unsafe partial class NearbyNative
{
    /// <summary>Callback: (ctx, address, addressType 0 public / 1 random, rssi, payload after the company ID, length).</summary>
    [LibraryImport("airpods_native.dll")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    public static partial int apu_ble_start(delegate* unmanaged[Stdcall]<nint, ulong, byte, short, byte*, uint, void> callback, nint context);

    [LibraryImport("airpods_native.dll")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    public static partial void apu_ble_stop();

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW")]
    internal static partial nint OpenManager(nint machine, nint database, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint OpenService(nint manager, string name, uint access);

    [LibraryImport("advapi32.dll")]
    internal static partial int CloseServiceHandle(nint service);

    [LibraryImport("sechost.dll")]
    internal static partial uint SubscribeServiceChangeNotifications(nint service, int type,
        delegate* unmanaged[Stdcall]<uint, nint, void> callback, nint context, out nint subscription);

    [LibraryImport("sechost.dll")]
    internal static partial void UnsubscribeServiceChangeNotifications(nint subscription);
}
