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

    public static void Start()
    {
        try
        {
            using var registration = Registry.LocalMachine.OpenSubKey(EndpointEffects.Com);
            var folder = Path.Combine(AppContext.BaseDirectory, "audio");
            if (registration?.GetValue("") is not string image || !File.Exists(image) ||
                !string.Equals(Path.GetDirectoryName(image), folder, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn("audio", "Endpoint effect registration missing or points outside the installation");
                return;
            }

            // Only the data file is writable. Never grant write access to
            // the audio engine's COM server or its parent directory.
            var page = new FileInfo(Path.Combine(folder, "pose.bin"));
            if (page.Length != 96 || (page.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                Log.Warn("audio", "Invalid spatial audio state file");
                return;
            }
            var acl = page.GetAccessControl();
            foreach (string sid in new[] { "S-1-5-32-545", "S-1-5-19", "S-1-5-20", "S-1-5-80-0" })
                acl.SetAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid),
                    FileSystemRights.Read | FileSystemRights.Write, AccessControlType.Allow));
            page.SetAccessControl(acl);
            // Bind an existing endpoint before the radio starts negotiating AVDTP.
            Update(new EndpointEffects(Registry.LocalMachine));
            Stopping.Reset();
            _worker = new Thread(Watch) { IsBackground = true, Name = "Audio endpoint registration" };
            _worker.Start();
        }
        catch (Exception ex) { Log.Warn("audio", $"Effect setup skipped: {ex.Message}"); }
    }

    static string? _last;
    static string? _endpoint;

    static void Update(EndpointEffects effects)
    {
        string? current = null;
        try { current = effects.Bind(); }
        catch (Exception ex) { Log.Warn("audio", $"Endpoint binding skipped: {ex.Message}"); }
        string? endpoint = effects.BoundEndpoint;
        if (current == _last && _endpoint == endpoint) return;
        EldOutput.Initialize(current);
        Log.Info("audio", $"Effect binding: {_endpoint ?? "none"} -> {endpoint ?? "none"}");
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
