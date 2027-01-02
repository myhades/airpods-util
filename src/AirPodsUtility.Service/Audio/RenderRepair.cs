using Microsoft.Win32;
using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Service;

// Resolve the render endpoint's own Bluetooth function, never the default
// output or the radio. Unknown, duplicated and disabled endpoints fail closed.
internal static class RenderRepair
{
    // AAP device information starts with NUL-terminated name and model.
    // Unknown reports veto the PID fallback (only used before the first report).
    internal static bool Recognize(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 18 || !packet.StartsWith("\x04\0\x04\0\x1D\0"u8)) return false;
        int n = packet[11..].IndexOf((byte)0);
        if (n < 0 || packet.Length < n + 18 || packet[n + 17] != 0) return false;
        return Models.FromModelNumber(System.Text.Encoding.ASCII.GetString(packet.Slice(n + 12, 5))) != null;
    }

    internal static string? Match(ulong address, string? value, bool? known = null) =>
        Match(address, value, known, out _);

    internal static string? Match(ulong address, string? value, bool? known, out AirPodsModel? model)
    {
        model = null;
        if (address is 0 or > 0xFFFFFFFFFFFF || value == null ||
            !value.StartsWith(@"{1}.BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&", StringComparison.OrdinalIgnoreCase) ||
            !value.EndsWith($"&{address:X12}_C00000000", StringComparison.OrdinalIgnoreCase) ||
            value.Split('\\').Length != 3 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && !"{}.\\&_-".Contains(c))) return null;
        int start = value.IndexOf("_PID&", StringComparison.OrdinalIgnoreCase) + 5;
        if (value[start + 4] != '\\' || !ushort.TryParse(value.AsSpan(start, 4),
            System.Globalization.NumberStyles.AllowHexSpecifier, null, out ushort product) ||
            known == false) return null;
        model = Models.FromProximityId(product);
        if (known == null && model == null) return null;
        return value[4..];
    }

    internal static string? Unplugged(ulong address, bool? known)
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render");
        if (root == null) return null;
        string? found = null;
        foreach (string key in root.GetSubKeyNames())
        {
            using var endpoint = root.OpenSubKey(key);
            using var properties = endpoint?.OpenSubKey("Properties");
            var id = Match(address, properties?.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},2") as string, known);
            if (id == null) continue;
            if (found != null || endpoint?.GetValue("DeviceState") is not 8) return null;
            using var node = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + id);
            if (!string.Equals(node?.GetValue("Service") as string, "BthA2dp", StringComparison.OrdinalIgnoreCase)) return null;
            found = id;
        }
        return found;
    }

    internal static bool Stable(long now, long opened, long changed, bool remote, long after, long request) =>
        request <= now && now - request is >= 0 and < 1200 && now >= after &&
        opened > 0 && now - Math.Max(opened, changed) >= (remote ? 15000 : 6000);
}
