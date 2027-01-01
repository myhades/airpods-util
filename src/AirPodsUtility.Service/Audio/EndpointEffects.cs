using Microsoft.Win32;
using System.Security.AccessControl;
using System.Globalization;

namespace AirPodsUtility.Service;

// The renderer has one pose page and one stereo ring. Never share either
// across two headphones or replace an OEM effect.
internal sealed class EndpointEffects(RegistryKey root)
{
    internal const string Config = @"SOFTWARE\AirPodsUtility\Spatial";
    internal const string Render = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render";
    internal const string Id = "{9D842D04-758B-4AB7-838C-71D46394378E}";
    internal const string Com = @"SOFTWARE\Classes\CLSID\" + Id + @"\InprocServer32";
    internal const string Function = "{b3f8fa53-0004-438e-9003-51a46e139bfc},2";
    internal const string Effect = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7";
    internal const string Chain = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},15";
    internal const string Modes = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},7";
    internal const string Default = "{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}";

    static bool Ours(RegistryKey key) => string.Equals(key.GetValue(Effect) as string, Id, StringComparison.OrdinalIgnoreCase);
    static bool Standard(RegistryKey key) => key.GetValue(Modes) is string[] modes && modes is [Default];

    RegistryKey? Open(string endpoint) => root.OpenSubKey($@"{Render}\{endpoint}\FxProperties",
        RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ReadKey | RegistryRights.SetValue);

    void Detach(RegistryKey config)
    {
        if (config.GetValue("Endpoint") is string old && Guid.TryParseExact(old, "B", out _))
        {
            using var fx = Open(old);
            if (fx != null && Ours(fx))
            {
                fx.DeleteValue(Effect);
                if (config.GetValue("OwnModes") is 1 && Standard(fx)) fx.DeleteValue(Modes);
            }
        }
        foreach (var name in new[] { "Pair", "Endpoint", "OwnModes" }) config.DeleteValue(name, false);
    }

    public void Remove()
    {
        using (var config = root.OpenSubKey(Config, true))
        {
            if (config == null) return;
            Detach(config);
            foreach (var name in config.GetValueNames())
                if (name.StartsWith("Latency-", StringComparison.Ordinal) && name.Length == 20 &&
                    name.AsSpan(8).IndexOfAnyExcept("0123456789ABCDEF") < 0) config.DeleteValue(name);
            if (config.ValueCount != 0 || config.SubKeyCount != 0) return;
        }
        root.DeleteSubKey(Config, false);
    }

    internal string? BoundEndpoint { get; private set; }

    public string? Bind()
    {
        BoundEndpoint = null;
        using var endpoints = root.OpenSubKey(Render);
        if (endpoints == null) return null;
        using var config = root.CreateSubKey(Config);
        var previous = config.GetValue("Endpoint") as string;
        var pair = config.GetValue("Pair") as string;
        var choices = new List<(string Endpoint, string Pair)>();
        foreach (string name in endpoints.GetSubKeyNames())
        {
            if (!Guid.TryParseExact(name, "B", out _)) continue;
            using var device = endpoints.OpenSubKey(name);
            if (device?.GetValue("DeviceState") is not (1 or 8)) continue;
            using var properties = device.OpenSubKey("Properties");
            if (properties?.GetValue(Function) is not string path ||
                !path.Contains(@"_PID&2027\", StringComparison.OrdinalIgnoreCase) || path.Length < 23 ||
                !ulong.TryParse(path.AsSpan(path.Length - 22, 12), NumberStyles.HexNumber, null, out var address) ||
                RenderRepair.Match(address, path) == null) continue;
            choices.Add((name, $"{address:X12}"));
        }
        if (choices.Count > 1) choices.RemoveAll(c => c.Pair != pair);
        if (choices.Count != 1)
        {
            if (previous != null || pair != null) Detach(config);
            return null;
        }
        var target = choices[0];
        if (previous != target.Endpoint || pair != target.Pair) Detach(config);
        using var key = Open(target.Endpoint);
        if (key == null || key.GetValue(Chain) != null ||
            (key.GetValue(Effect) != null && !Ours(key)) || (key.GetValue(Modes) != null && !Standard(key)))
        {
            if (previous == target.Endpoint) Detach(config);
            return null;
        }
        if (previous == target.Endpoint && pair == target.Pair && Ours(key) && Standard(key))
        {
            BoundEndpoint = target.Endpoint;
            return pair;
        }
        bool addModes = key.GetValue(Modes) == null;
        bool addEffect = !Ours(key);
        try
        {
            config.SetValue("Endpoint", target.Endpoint);
            config.SetValue("OwnModes", addModes ? 1 : 0);
            if (addModes) key.SetValue(Modes, new[] { Default }, RegistryValueKind.MultiString);
            if (addEffect) key.SetValue(Effect, Id);
            config.SetValue("Pair", target.Pair);
            BoundEndpoint = target.Endpoint;
            return target.Pair;
        }
        catch
        {
            if (addEffect && Ours(key)) key.DeleteValue(Effect);
            if (addModes && Standard(key)) key.DeleteValue(Modes);
            config.DeleteValue("Pair", false);
            throw;
        }
    }
}
