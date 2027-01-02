using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AirPodsUtility.Service;

internal static class AudioInstallation
{
    static readonly ManualResetEvent Stopping = new(false);
    static Thread? _worker;

    [DllImport("advapi32.dll")]
    static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree, uint filter,
        SafeWaitHandle signal, bool asynchronous);

    static bool _effectsAvailable;

    public static void Start()
    {
        _effectsAvailable = PrepareProcessor();
        Stopping.Reset();
        Update(new EndpointEffects(Registry.LocalMachine));
        _worker = new Thread(Watch) { IsBackground = true, Name = "Audio endpoint registration" };
        _worker.Start();
    }

    static bool PrepareProcessor()
    {
        try
        {
            using var registration = Registry.LocalMachine.OpenSubKey(EndpointEffects.Com);
            var folder = Path.Combine(AppContext.BaseDirectory, "audio");
            if (registration?.GetValue("") is not string image || !File.Exists(image) ||
                !string.Equals(Path.GetDirectoryName(image), folder, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn("audio", "Endpoint effect registration missing or points outside the installation");
                return false;
            }

            // Only the data file is writable. Never grant write access to
            // the audio engine's COM server or its parent directory.
            var page = new FileInfo(Path.Combine(folder, "pose.bin"));
            if (page.Length != 96 || (page.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                Log.Warn("audio", "Invalid spatial audio state file");
                return false;
            }
            var acl = page.GetAccessControl();
            foreach (string sid in new[] { "S-1-5-32-545", "S-1-5-19", "S-1-5-20", "S-1-5-80-0" })
                acl.SetAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid),
                    FileSystemRights.Read | FileSystemRights.Write, AccessControlType.Allow));
            page.SetAccessControl(acl);
            return true;
        }
        catch (Exception ex) { Log.Warn("audio", $"Effect setup skipped: {ex.Message}"); return false; }
    }

    static string? _status;
    static string? _last;
    static string? _endpoint;

    static void Update(EndpointEffects effects)
    {
        try
        {
            string? current = effects.Bind(_effectsAvailable);
            Apply(effects, current);
        }
        catch (Exception ex) { Log.Warn("audio", $"Endpoint binding skipped: {ex.Message}"); }
    }

    static void Apply(EndpointEffects effects, string? current)
    {
        string? endpoint = effects.BoundEndpoint;
        if (current == _last && _endpoint == endpoint && _status == effects.Status) return;
        EldOutput.Initialize(effects.EldSupported ? current : null);
        using var config = Registry.LocalMachine.CreateSubKey(EndpointEffects.Config);
        if (current != null && EldOutput.Ready) config.SetValue("EldPair", current);
        else config.DeleteValue("EldPair", false);
        Log.Info("audio", $"Effect binding: {_endpoint ?? "none"} -> {endpoint ?? "none"} ({_status}, ELD={EldOutput.Ready})");
        _status = effects.Status;
        _endpoint = endpoint;
        _last = current;
    }

    static void Watch()
    {
        try
        {
            using var render = Registry.LocalMachine.OpenSubKey(EndpointEffects.Render);
            if (render == null) return;
            using var changed = new AutoResetEvent(false);
            WaitHandle[] signals = [Stopping, changed];
            var effects = new EndpointEffects(Registry.LocalMachine);
            do
            {
                // Arm before enumerating, including the first pairing after setup.
                int error = RegNotifyChangeKeyValue(render.Handle, true, 1 | 4, changed.SafeWaitHandle, true);
                Update(effects);
                if (error != 0) { Log.Warn("audio", $"Endpoint notification error {error}"); break; }
            } while (WaitHandle.WaitAny(signals) == 1);
        }
        catch (Exception ex) { Log.Warn("audio", $"Endpoint monitor: {ex.Message}"); }
    }

    public static void Stop()
    {
        Stopping.Set();
        _worker?.Join();
    }

    public static void Remove()
    {
        try { new EndpointEffects(Registry.LocalMachine).Remove(); }
        catch (Exception ex) { Log.Warn("audio", $"Effect removal: {ex.Message}"); }
    }
}
