namespace AirPodsUtility;

// Separate clocks for digits and charge. The critically damped response is
// evaluated at presentation time, including on frames skipped by the compositor.
internal sealed class BatteryArc(int width, int height, bool light)
{
    private struct Motion
    {
        private double _from, _to, _start, _rate, _velocity;
        internal bool Active { get; private set; }

        internal double At(double now)
        {
            if (!Active) return _to;
            double t = Math.Max(0, now - _start) * _rate;
            if (t >= 10) { Active = false; return _to; }
            return _to + ((_from - _to) * (1 + t) + _velocity * t) * Math.Exp(-t);
        }

        internal void Target(double value, double now, double rate, bool animate)
        {
            if (animate && value == _to) return;
            double t = Math.Max(0, now - _start) * _rate;
            double current = At(now);
            double speed = Active ? (_velocity*(1-t) + (_to-_from)*t)*Math.Exp(-t)*_rate/rate : 0;
            // Keep momentum towards a new target without overshooting it.
            double delta = value - current;
            _velocity = Math.Clamp(speed, Math.Min(0,delta), Math.Max(0,delta));
            _from = current;
            _start = now;
            _rate = rate;
            _to = value;
            Active = animate && _from != value;
        }
    }

    private Motion _charge, _red;
    private byte[]? _digits, _from, _to;
    private double _started;
    internal bool Active => _charge.Active || _red.Active || _to != null;
    internal double Percent(double now) => _charge.At(now);

    internal void Update(byte[] pixels, int? percent, double now, bool animate)
    {
        _charge.Target(Math.Clamp(percent ?? 0, 0, 100), now, .016, animate);
        _red.Target(percent <= 20 ? 1 : 0, now, .020, animate && _digits != null);
        if (_digits == null || !animate)
        {
            // The input can also be the surface's initial presentation buffer.
            _digits = (byte[])pixels.Clone();
            _to = null;
            return;
        }
        _from = (byte[])_digits.Clone();
        _to = pixels;
        _started = now;
    }

    internal void Paint(byte[] dest, int left, int size, double now)
    {
        double t = Math.Clamp((now - _started) / 240, 0, 1);
        double alphaDigits = t*t*(3-2*t);
        for (int y = 0; y < height; ++y)
        {
            int start = (y*width+left)*4;
            if (_to != null)
                for (int i = start; i < start+size*4; ++i)
                    _digits![i] = (byte)Math.Round(_from![i]+(_to[i]-_from[i])*alphaDigits);
            Array.Copy(_digits!, start, dest, start, size*4);
        }
        if (t >= 1) _from = _to = null;
        double red = _red.At(now), value = Percent(now);
        double scale = height / 52d, radius = 16 * scale;
        double angle = value * Math.PI / 50;
        double ex = Math.Sin(angle) * radius, ey = -Math.Cos(angle) * radius;
        int extent = (int)Math.Ceiling(19 * scale + .5);
        for (int y = Math.Max(0, height/2 - extent); y < Math.Min(height, height/2 + extent + 1); ++y)
        for (int x = Math.Max(0, width - height/2 - extent - 1); x < Math.Min(width, width - height/2 + extent); ++x)
        {
            double dx = x + .5 - width + height*.5, dy = y + .5 - height*.5;
            double distance = Math.Abs(Math.Sqrt(dx*dx + dy*dy) - radius);
            double coverage = Math.Clamp(2*scale + .5 - distance, 0, 1);
            if (coverage == 0) continue;
            double theta = Math.Atan2(dx, -dy);
            if (theta < 0) theta += Math.Tau;
            double arc = coverage;
            if (theta > angle)
            {
                double d2 = Math.Min(dx*dx + (dy+radius)*(dy+radius), (dx-ex)*(dx-ex) + (dy-ey)*(dy-ey));
                arc = Math.Clamp(2*scale + .5 - Math.Sqrt(d2), 0, coverage);
            }
            arc *= Math.Min(1, value);
            double track = (coverage - arc) * (light ? 64 : 38);
            int i = (y*width+x)*4;
            int alpha = (int)Math.Round(255*arc);
            if (alpha == 0)
                dest[i] = dest[i+1] = dest[i+2] = (byte)Math.Round(track);
            else
            {
                dest[i] = (byte)Math.Round(arc * (88 - red*(light ? 28 : 19)));
                dest[i+1] = (byte)Math.Round(arc * (209 - red*(light ? 154 : 144)));
                dest[i+2] = (byte)Math.Round(arc * (47 + red*208));
            }
            dest[i+3] = (byte)alpha;
        }
    }
}
