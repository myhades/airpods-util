using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AirPodsUtility.Host.Nearby;

/// <summary>airpods_native.dll: passive BLE scan for Apple Proximity Pairing adverts and the KS one-shot connect.</summary>
internal static unsafe partial class NearbyNative
{
    /// <summary>Callback: (ctx, address, addressType 0 public / 1 random, rssi, payload after the company ID, length).</summary>
    [LibraryImport("airpods_native.dll")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    public static partial int apu_ble_start(delegate* unmanaged[Stdcall]<nint, ulong, byte, short, byte*, uint, void> callback, nint context);

    [LibraryImport("airpods_native.dll")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    public static partial void apu_ble_stop();

    [LibraryImport("airpods_native.dll")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    public static partial int apu_bt_connect_audio(ulong btAddress);
}
