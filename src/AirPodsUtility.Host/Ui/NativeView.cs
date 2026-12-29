using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

// The child only inherits two anonymous pipes. No listening endpoint or shared state files.
internal sealed class NativeView
{
    private readonly Process _process;
    private readonly Channel<string> _output = Channel.CreateBounded<string>(256);
    private readonly SynchronizationContext _ui;
    public bool Ready { get; set; }
    public bool Alive => !_process.HasExited;

    public NativeView(string mode, SynchronizationContext ui, Action<NativeView, PageMessage> receive, Action<NativeView> ended, string? baseDirectory = null)
    {
        _ui = ui;
        string folder = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, "native-ui");
        _process = Process.Start(new ProcessStartInfo(Path.Combine(folder, "AirPodsUtility.exe"), mode)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        })!;
        _ = Task.Run(() => PumpAsync(receive, ended));
    }

    private async Task PumpAsync(Action<NativeView, PageMessage> receive, Action<NativeView> ended)
    {
        Task writing = WriteAsync();
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (JsonSerializer.Deserialize(line, PageJson.Default.PageMessage) is { } message)
                    _ui.Post(_ => receive(this, message), null);
            }
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            Log.Warn("ui", e.Message);
        }
        finally
        {
            Close();
            await writing;
            await _process.WaitForExitAsync();
            _ui.Post(_ =>
            {
                if (_process.ExitCode != 0) Log.Warn("ui", $"WinUI exited with {_process.ExitCode}");
                ended(this);
                _process.Dispose();
            }, null);
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            using StreamWriter stream = _process.StandardInput;
            stream.AutoFlush = true;
            await foreach (string line in _output.Reader.ReadAllAsync())
                await stream.WriteLineAsync(line);
        }
        catch (IOException) { } // Window closed while a state update was in flight.
    }

    public void Post(string json)
    {
        if (!_output.Writer.TryWrite(json)) Close();
    }

    public void Activate(bool toggle = false)
    {
        NativeUi.AllowSetForegroundWindow(_process.Id);
        Post(toggle ? """{"type":"toggle"}""" : """{"type":"activate"}""");
    }

    public void Close() => _output.Writer.TryComplete();
}
