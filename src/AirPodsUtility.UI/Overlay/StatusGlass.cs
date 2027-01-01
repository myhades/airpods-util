using System.Runtime.InteropServices;

namespace AirPodsUtility;

internal sealed class StatusGlass : IDisposable
{
    internal delegate void MaterialReady();
    private readonly MaterialReady? _notify;
    internal bool VectorButton { get; set; }
    internal bool Actionable { get; set; }
    internal Action? Click { get; set; }
    internal Action? CloseClick { get; set; }
    private MaterialReady? _click, _close;
    private bool _hasBadge;

    [DllImport("StatusGlass", ExactSpelling = true)]
    private static extern int GlassClose(nint renderer, int alpha, MaterialReady? click);

    internal void CloseBadge(double opacity, bool interactive)
    {
        int alpha = (int)Math.Round(255 * Math.Clamp(opacity, 0, 1));
        if (_renderer == 0 || !_hasBadge && alpha == 0) return;
        _close ??= () => CloseClick?.Invoke();
        Marshal.ThrowExceptionForHR(GlassClose(_renderer, alpha, interactive ? _close : null));
        _hasBadge = alpha > 0;
    }

    private bool _enabled;

    [DllImport("StatusGlass", ExactSpelling = true)]
    private static extern int GlassAction(nint renderer, MaterialReady? click);
    internal StatusGlass(MaterialReady? notify = null) => _notify = notify;
    private nint _renderer;
    public float Focus { get; set; } = 1;
    internal static readonly bool Measure = Environment.GetCommandLineArgs().Contains("--measure-glass");

    [StructLayout(LayoutKind.Sequential)]
    private struct Statistics
    {
        public uint Acquired, Skipped, Draws, Timed;
        public double CopyUs, MaterialUs;
        public int Status;
        public uint TextureBytes, FullscreenFrames;
    }

    [DllImport("StatusGlass", ExactSpelling = true)]
    private static extern int GlassStart(int x, int y, int width, int height,
        int light, int hidden, int test, int measure, MaterialReady? notify, out nint renderer);
    [DllImport("StatusGlass", ExactSpelling = true)]
    private static extern void GlassStop(nint renderer, out Statistics statistics);
    [DllImport("StatusGlass", ExactSpelling = true)]
    private static extern int GlassPresent(nint renderer, byte[]? foreground, float scale, float y, int alpha, float focus, [Out] byte[]? preview, int vectorButton);

    private int _length;
    public void Start(int x, int y, int w, int h, bool light, bool testBar = false)
    {
        _length = checked(w * h * 4);
        int pattern = App.Capture && !Measure ? (testBar ? 2 : 1) : 0;
        Marshal.ThrowExceptionForHR(GlassStart(x, y, w, h, light ? 1 : 0,
            App.Capture ? 1 : 0, pattern, Measure ? 1 : 0, _notify, out _renderer));
    }

    public void Present(byte[]? foreground, double scale, double y, double opacity, byte[]? preview = null)
    {
        if (foreground != null && foreground.Length != _length || preview != null && preview.Length != _length)
            throw new ArgumentException("Unexpected status layer dimensions.");
        if (_renderer == 0) return;
        bool enable = Actionable && opacity > .25;
        if (_enabled != enable)
        {
            _click ??= () => Click?.Invoke();
            Marshal.ThrowExceptionForHR(GlassAction(_renderer, enable ? _click : null));
            _enabled = enable;
        }
        Marshal.ThrowExceptionForHR(GlassPresent(_renderer, foreground, (float)scale, (float)y,
            (int)Math.Round(255 * Math.Clamp(opacity, 0, 1)), Focus, preview, VectorButton ? 1 : 0));
    }

    [DllImport("StatusGlass", ExactSpelling = true)]
    private static extern uint GlassTiming(nint renderer, out double average, out double maximum);

    public void Dispose()
    {
        if (_renderer == 0) return;
        double average = 0, maximum = 0;
        uint presented = Measure ? GlassTiming(_renderer, out average, out maximum) : 0;
        GlassStop(_renderer, out var s);
        GC.KeepAlive(_notify); // GlassStop joins the capture thread before releasing its callback.
        _hasBadge = _enabled = false;
        _renderer = 0;
        if (Measure)
            App.Send(new { type = "glassStats", s.Acquired, s.Skipped, s.Draws, s.Timed, s.Status,
                s.TextureBytes, s.FullscreenFrames, s.CopyUs, s.MaterialUs, presented, meanAgeUs = average, maxAgeUs = maximum });
    }
}
