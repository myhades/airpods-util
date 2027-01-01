using System.Runtime.InteropServices;
using Windows.Graphics;

namespace AirPodsUtility;

internal sealed partial class Banner
{
    // The lens is click-through. Poll only while visible, including when
    // a stationary pointer is already inside a newly presented notification.
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointInt32 point);
    private readonly DispatcherTimer _pointer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private bool _hovered;
    private const double CloseDuration = 350;
    private double _closeChanged = -CloseDuration, _closeFrom;
    private double CloseElapsed => _contentClock.Elapsed.TotalMilliseconds - _closeChanged;
    private bool CloseAnimating => _animate && CloseElapsed < CloseDuration;
    private double CloseAlpha
    {
        get
        {
            double target = _hovered ? 1 : 0;
            if (!CloseAnimating) return target;
            // Opacity sampled from the 2x Mac capture. No size bounce.
            ReadOnlySpan<double> samples = [0,.038,.076,.139,.215,.278,.354,.43,.506,.57,.63,
                .696,.747,.78,.823,.873,.90,.924,.95,.97,.99,1];
            double frame = Math.Clamp(CloseElapsed / CloseDuration, 0, 1) * (samples.Length - 1);
            int i = Math.Min((int)frame, samples.Length - 2);
            double progress = samples[i] + (frame - i) * (samples[i+1] - samples[i]);
            return _closeFrom + (target - _closeFrom) * progress;
        }
    }

    private void CheckPointer()
    {
        if (!_ready || _dismissed || _key is not { } k || !GetCursorPos(out var point)) return;
        double x = ((point.X - k.X) * StatusHud.Width / (double)k.Width - 117.5) / _scale + 117.5;
        double y = ((point.Y - k.Y) * StatusHud.Height / (double)k.Height - 26 - _dy) / _scale + 26;
        double dx = x - Math.Clamp(x, 26, 209);
        Hover(dx*dx + (y-26)*(y-26) <= 26*26 ||
            (_hovered || CloseAnimating) && (x-7)*(x-7) + (y-7)*(y-7) <= 9*9);
    }

    private void Hover(bool inside)
    {
        if (_hovered == inside || !_running || _dismissed) return;
        double now = _motion.Elapsed.TotalMilliseconds;
        if (now >= ExitStart) return;
        _closeFrom = CloseAlpha;
        _closeChanged = _contentClock.Elapsed.TotalMilliseconds;
        _hovered = inside;
        // Only the final two seconds are held. Leaving early adds no time.
        if (!inside) _dwell = Math.Max(_dwell, now + 2000);
        _deadline.Stop();
        Refresh();
    }
}
