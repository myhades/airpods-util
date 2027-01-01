using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Core;
using AirPodsUtility.Host.Nearby;
using AirPodsUtility.Host.Ui;

namespace AirPodsUtility.Host;

internal static class Program
{
    /// <summary>A second instance asked this one to show itself. Fires on a thread-pool thread.</summary>
    public static event Action? ActivationRequested;

    [STAThread]
    private static void Main(string[] args)
    {
        bool startup = false;
        foreach (string arg in args)
        {
            if (arg.Equals("--register-startup", StringComparison.OrdinalIgnoreCase))
            {
                // Setup's "Start AirPods Utility when I sign in": register and exit at once, no UI.
                StartupRegistration.SetEnabled(true);
                return;
            }
            if (arg.Equals("--startup", StringComparison.OrdinalIgnoreCase))
            {
                startup = true;
            }
        }

        using var instance = new Mutex(initiallyOwned: true, @"Local\AirPodsUtility", out bool firstInstance);
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AirPodsUtility.Activate");
        if (!firstInstance)
        {
            if (startup)
            {
                return;
            }
            NativeUi.AllowSetForegroundWindow(-1);
            activation.Set();
            return;
        }
        RegisteredWaitHandle activationWait = ThreadPool.RegisterWaitForSingleObject(
            activation, static (_, _) => OnActivationRequested(), null, Timeout.Infinite, executeOnlyOnce: false);

        Log.Info("app", $"start AirPods Utility {Application.ProductVersion} on Windows {Environment.OSVersion.Version} args=[{string.Join(' ', args)}] pid={Environment.ProcessId}");
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => Log.Flush();
        TaskScheduler.UnobservedTaskException += static (_, e) => Log.Error("app", "unobserved task exception", e.Exception);
        Application.ThreadException += OnThreadException;

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        TrayMenu.AllowDarkMode();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (Localization.Load(Path.Combine(AppContext.BaseDirectory, "locales")) is not { } locales)
        {
            Log.Error("app", "no locales found");
            Log.Flush();
            MessageBox.Show("No locales found", "AirPods Utility", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        Log.Info("app", $"locales loaded: {string.Join(',', locales.Files.Keys)}");

        var settings = new SettingsStore();
        Log.SetLevel(settings.Ui.LogLevel);
        var transport = new AudioTransport(new WindowsAudio());
        using var media = new MediaSessions();
        var connections = new ConnectionManager(settings, media, transport.IsPriming);
        var mic = new MicPipeline(connections);
        var ducker = new ConversationDucker(connections, mic);
        _ = new EarPause(connections, transport);
        var nearby = new NearbyService(connections);
        // Opening the case releases a pair the user disconnected while Windows still has its link up.
        nearby.CaseOpened += connections.OnCaseOpened;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        var coordinator = new ConnectionCoordinator(connections, nearby, mic, transport, media, SynchronizationContext.Current!);
        var app = new TrayApp(settings, connections, coordinator, nearby, mic, ducker, locales, startHidden: startup);
        connections.Start();
        nearby.Start();
        Application.Run(app);

        activationWait.Unregister(null);
        if (app.RestartRequested)
        {
            // Release the single-instance handle before starting the normal UI.
            instance.Dispose();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath)
                { UseShellExecute = false })?.Dispose();
        }
        Log.Info("app", "exit");
        Log.Flush();
    }

    private static void OnActivationRequested()
    {
        Log.Info("app", "second instance asked to show the window");
        ActivationRequested?.Invoke();
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Log.Error("app", $"unhandled exception (terminating={e.IsTerminating})", e.ExceptionObject as Exception);
        Log.Flush();
    }

    // Subscribing replaces WinForms' default handling, so this logs and then does what the default does: the
    // standard exception dialog, and Abort ends the process.
    private static void OnThreadException(object sender, ThreadExceptionEventArgs e)
    {
        Log.Error("app", "UI thread exception", e.Exception);
        Log.Flush();
        if (!SystemInformation.UserInteractive)
        {
            return;
        }
        using var dialog = new ThreadExceptionDialog(e.Exception);
        if (dialog.ShowDialog() == DialogResult.Abort)
        {
            Environment.Exit(0);
        }
    }
}
