using Microsoft.Win32;
using Fx = AirPodsUtility.Service.EndpointEffects;

internal static class EndpointChecks
{
    public static void Run()
    {
        string sandbox = @"Software\AirPodsUtilityTests-" + Guid.NewGuid().ToString("N");
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(sandbox);
            var effects = new Fx(root);
            const string address = "A1234567890B";
            static void Check(bool success, string label)
            {
                if (!success) throw new InvalidOperationException("Endpoint " + label);
            }
            RegistryKey Add(string id, string pair, int state = 8, string pid = "2027")
            {
                using var device = root.CreateSubKey($@"{Fx.Render}\{id}");
                device.SetValue("DeviceState", state);
                using var properties = device.CreateSubKey("Properties");
                properties.SetValue(Fx.Function, @"{1}.BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&" + pid + @"\4&E7A6467&0&" + pair + "_C00000000");
                return device.CreateSubKey("FxProperties");
            }
            static string Id() => Guid.NewGuid().ToString("B");
            using var other = Add(Id(), address, 1, "2014");
            using var disabled = Add(Id(), address, 2);
            Check(effects.Bind() == null, "unsupported and disabled");
            string id = Id();
            using var first = Add(id, address);
            first.SetValue(Fx.Chain, new[] { Id() });
            Check(effects.Bind() == null, "OEM chain");
            first.DeleteValue(Fx.Chain);
            first.SetValue(Fx.Effect, "OEM");
            Check(effects.Bind() == null && (string?)first.GetValue(Fx.Effect) == "OEM", "OEM effect");
            first.DeleteValue(Fx.Effect);
            Check(effects.Bind() == address && effects.Bind() == address, "install and upgrade");
            using var config = root.OpenSubKey(Fx.Config, true)!;
            config.SetValue("Latency-" + address, 60);
            using (var device = root.OpenSubKey($@"{Fx.Render}\{id}", true)) device!.SetValue("DeviceState", 4);
            using var next = Add(Id(), address, 1);
            next.SetValue(Fx.Modes, new[] { Fx.Default });
            Check(effects.Bind() == address && first.ValueCount == 0 && config.GetValue("Latency-" + address) is 60, "rebind");
            effects.Remove();
            Check(next.GetValue(Fx.Modes) != null && next.GetValue(Fx.Effect) == null, "preserve pre-existing modes");
            Check(effects.Bind() == address, "reinstall");
            next.SetValue(Fx.Effect, "Replacement");
            effects.Remove();
            Check((string?)next.GetValue(Fx.Effect) == "Replacement", "uninstall after third-party changes");
            using var duplicate = Add(Id(), address);
            Check(effects.Bind() == null && duplicate.ValueCount == 0, "ambiguous endpoint");
            effects.Remove();
            effects.Remove();
            Console.WriteLine("Passed isolated endpoint installation, upgrade, replacement, conflicts and removal");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(sandbox, false); }
    }
}
