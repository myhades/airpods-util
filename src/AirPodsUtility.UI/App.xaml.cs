global using Microsoft.UI.Xaml;
global using Microsoft.UI.Xaml.Controls;
global using Microsoft.UI.Xaml.Media;
global using System.Text.Json.Nodes;
global using static AirPodsUtility.Elements;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using WinRT.Interop;

namespace AirPodsUtility;

public partial class App : Application
{
    private Window? _window;
    private static readonly StreamWriter Output = new(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
    internal static readonly bool Capture = Environment.GetCommandLineArgs().Contains("--capture");

    public App()
    {
        InitializeComponent();
        if (Capture) UnhandledException += (_, e) => Send(new { type = "error", error = e.Exception.ToString() });
    }

    internal static void Send(object message)
    {
        try { Output.WriteLine(JsonSerializer.Serialize(message)); }
        catch (IOException) { Current.Exit(); }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        string mode = Environment.GetCommandLineArgs().ElementAtOrDefault(1) ?? "";
        if (mode is not ("--main" or "--notification"))
        {
            Exit();
            return;
        }
        // The tray can prepare its snapshot while WinUI constructs the window.
        bool main = mode == "--main" && !Capture;
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        var layout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (main) ReadMessages();
        _window = mode == "--main" ? new Dashboard() : new Banner();
        if (main)
        {
            _window.Activate();
            queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => layout.TrySetResult());
        }
        else
        {
            _window.AppWindow.IsShownInSwitchers = false;
            int cloak = 1;
            Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(WindowNative.GetWindowHandle(_window), 13, ref cloak, 4));
            _window.AppWindow.Move(new(-16000, -16000));
            layout.SetResult();
            ReadMessages();
        }

        void ReadMessages() => _ = Task.Run(async () =>
        {
            try
            {
                Output.WriteLine(JsonSerializer.Serialize(new { type = "ready" }));
                using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
                while (await input.ReadLineAsync() is { } line)
                {
                    if (JsonNode.Parse(line) is not JsonObject message) continue;
                    // A fresh dashboard activates itself. Do not let the tray¡¯s initial
                    // activate command block reading the snapshot on the same pipe.
                    if (main && !layout.Task.IsCompleted && message.S("type") == "activate") continue;
                    // Keep the first snapshot and all subsequent updates in pipe order.
                    await layout.Task;
                    queue.TryEnqueue(() => Receive(message));
                }
            }
            catch (IOException) { /* Tray closed its pipe during startup or shutdown. */ }
            finally
            {
                await layout.Task;
                queue.TryEnqueue(() => _window?.Close());
            }
        });
    }

    private async void Receive(JsonObject message)
    {
        if (Capture && message.S("type") == "capture")
        {
            int width, height;
            byte[] pixels;
            if (_window is Banner hud) (width, height, pixels) = await hud.SnapshotAsync();
            else
            {
                await Task.Delay(350);
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(_window!.Content);
                pixels = (await bitmap.GetPixelsAsync()).ToArray();
                (width, height) = (bitmap.PixelWidth, bitmap.PixelHeight);
            }
            using (var file = File.Create(message.S("file")))
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)width, (uint)height, 96, 96, pixels);
                await encoder.FlushAsync();
            }
            Send(new { type = "captured" });
            return;
        }
        if (_window is Dashboard dashboard) dashboard.Receive(message);
        else if (_window is Banner banner) banner.Receive(message);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(nint hwnd);

    public static double Scale(Window window) => GetDpiForWindow(WindowNative.GetWindowHandle(window)) / 96d;
}
