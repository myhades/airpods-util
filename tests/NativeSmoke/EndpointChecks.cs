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
            Check(effects.Bind() == null, "empty machine");
            using var changes = new AutoResetEvent(false);
            using var monitor = new AirPodsUtility.Host.Core.BindingMonitor();
            using (root.CreateSubKey(Fx.Preferences)) { }
            monitor.Start(() => changes.Set(), root);
            using var other = Add(Id(), address, 1, "FFFF");
            using var disabled = Add(Id(), address, 2);
            Check(effects.Bind() == null, "unsupported and disabled");
            using (var empty = root.OpenSubKey(Fx.Preferences))
                Check(empty?.GetValue($"Routing-{address}") == null, "no registration for unknown or disabled nodes");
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
            Check(changes.WaitOne(2000), "host notified after pairing");
            changes.Reset();
            config.SetValue("EldPair", address);
            Check(changes.WaitOne(2000), "host notified of late audio bridge");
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
            using var duplicate = Add(Id(), address, 1);
            Check(effects.Bind() == null && duplicate.ValueCount == 0, "ambiguous endpoint");
            effects.Remove();
            effects.Remove();
            using var policy = root.OpenSubKey(Fx.Preferences, true)!;
            Check((string?)policy.GetValue($"Routing-{address}") == $"Observe:{address}", "default off");
            const string second = "112233445566";
            string pro = Id();
            using var pod = Add(pro, second, 1, "2014");
            using var older = Add(Id(), "123456789ABC", 1, "200E");
            Check(effects.Bind(false) == null && (string?)policy.GetValue($"Routing-{second}") == $"Observe:{second}" &&
                policy.GetValue("Routing-123456789ABC") == null, "routing without an audio processor");
            policy.SetValue($"Routing-{second}", $"Apple:{second}");
            using (var device = root.OpenSubKey($@"{Fx.Render}\{pro}", true)) device!.SetValue("DeviceState", 8);
            Check(effects.Bind() == null, "two active duplicate endpoints");
            using (var device = root.OpenSubKey($@"{Fx.Render}\{id}", true)) device!.SetValue("DeviceState", 4);
            using (var render = root.OpenSubKey(Fx.Render, true))
                foreach (var name in render!.GetSubKeyNames())
                {
                    using var device = render.OpenSubKey(name, true)!;
                    device.SetValue("DeviceState", name == pro ? 1 : 8);
                }
            Check(effects.Bind() == second && effects.EldSupported && pod.GetValue(Fx.Effect) is string &&
                (string?)policy.GetValue($"Routing-{address}") == $"Observe:{address}" &&
                (string?)policy.GetValue($"Routing-{second}") == $"Apple:{second}", "Pro 2 Lightning and isolated preferences");
            const string usb = "ABCDEF012345";
            string usbId = Id();
            using (var fx = Add(usbId, usb, 1, "2024")) { }
            using (var device = root.OpenSubKey($@"{Fx.Render}\{usbId}", true)) device!.DeleteSubKey("FxProperties");
            Check(effects.Bind() == second, "two active pairs retain current");
            using (var device = root.OpenSubKey($@"{Fx.Render}\{pro}", true)) device!.SetValue("DeviceState", 8);
            Check(effects.Bind() == usb && effects.EldSupported && pod.ValueCount == 0 &&
                (string?)policy.GetValue($"Routing-{usb}") == $"Observe:{usb}", "Pro 2 USB-C first pairing, late FX");
            effects.Remove();
            foreach (var number in new[] {"A2931","A2699","A2698","A3047","A3048","A3049","A3063","A3064","A3065"})
                Check(AirPodsUtility.Host.Core.Models.FromModelNumber(number) is
                    { Spatial: true, Motion: true, SmartRouting: true, Eld: true }, number);
            Console.WriteLine("Passed isolated endpoint installation, upgrade, replacement, conflicts and removal");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(sandbox, false); }
    }
}
