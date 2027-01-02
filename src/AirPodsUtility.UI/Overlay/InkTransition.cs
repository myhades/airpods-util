using System.Numerics;

namespace AirPodsUtility;

[Flags]
internal enum InkPart { None = 0, Art = 1, Title = 2, Detail = 4, Accessory = 8 }

// SwiftUI blurReplace(.downUp), measured with two 64 x 14 pt markers on
// macOS at 2x, 60 Hz. Opacity is integrated coverage / scaled marker area.
// Centroids move 10% toward the element centre. Blur is the edge spread in
// points, not a filter on the glass or on adjacent rows.
internal sealed class InkTransition
{
    internal const int Duration = 650;
    private static readonly float[] Opacity =
        [0, .067f, .138f, .215f, .294f, .372f, .442f, .516f, .575f, .622f,
         .667f, .718f, .748f, .793f, .820f, .846f, .866f, .887f, .905f, .920f,
         .932f, .941f, .952f, .958f, .965f, .972f, .976f, .980f, .983f, .985f,
         .987f, .991f, .992f, .994f, .995f, .996f, .997f, .998f, .999f, 1];
    private static readonly float[] Spread =
        [0, .70f, 1.36f, 2.0f, 2.67f, 3.25f, 3.82f, 4.43f, 4.9f, 5.1f, 5.2f];

    private static float Sample(float[] table, float index)
    {
        int i = Math.Clamp((int)index, 0, table.Length - 2);
        return table[i] + (table[i + 1] - table[i]) * Math.Clamp(index - i, 0, 1);
    }

    private readonly int _width, _height;
    private readonly byte[] _frame;
    private byte[] _from = [], _to = [];
    internal byte[] Frame => _frame;
    private Vector4[] _scaled = [], _temp = [], _mix = [];
    private readonly (InkPart Part, int X, int Y, int W, int H)[] _parts;
    private readonly double[] _started = new double[4];

    internal InkTransition(byte[] pixels, int width, int height)
    {
        _width = width;
        _height = height;
        _frame = pixels;
        int side = (int)Math.Round(height * 48d / 52), half = height / 2;
        _parts = [
            (InkPart.Art, 0, 0, side, height),
            (InkPart.Title, side, 0, width - side * 2, half),
            (InkPart.Detail, side, half, width - side * 2, height - half),
            (InkPart.Accessory, width - side, 0, side, height)
        ];
    }

    internal InkPart Active { get; private set; }

    // Only retarget the changed regions. An overlapping battery report must
    // neither restart a subtitle transition nor replace any stationary pixels.
    internal void Update(byte[] pixels, InkPart changes, double now, bool animate)
    {
        for (int n = 0; n < _parts.Length; ++n)
        {
            var (part, x, y, w, h) = _parts[n];
            if ((changes & part) == 0) continue;
            if (animate && _from.Length == 0)
            {
                _from = new byte[pixels.Length];
                _to = new byte[pixels.Length];
            }
            for (int j = y; j < y + h; j++)
            {
                int p = (j * _width + x) * 4;
                if (animate) Array.Copy(_frame, p, _from, p, w * 4);
                Array.Copy(pixels, p, animate ? _to : _frame, p, w * 4);
            }
            if (!animate) { Active &= ~part; continue; }
            _started[n] = now;
            Active |= part;
            if (w * h > _scaled.Length)
            {
                _scaled = new Vector4[w * h];
                _temp = new Vector4[w * h];
                _mix = new Vector4[w * h];
            }
        }
    }

    private BatteryArc? _battery;
    internal bool Animating => Active != InkPart.None || _battery is { Active: true };

    // The full gauge is one blurReplace layer. Its contents can keep moving
    // while it comes into focus, without resetting the replacement clock.
    internal void UpdateContent(byte[] pixels, InkPart changes, double now, bool animate,
        bool gauge, int? percent, bool light)
    {
        if (Animating) At(now);
        if ((changes & InkPart.Accessory) != 0)
        {
            if (gauge)
            {
                if (_battery != null) changes &= ~InkPart.Accessory;
                _battery ??= new BatteryArc(_width, _height, light);
                _battery.Update(pixels, percent, now, animate);
                if (ReferenceEquals(pixels, _frame))
                {
                    var (_, left, _, size, _) = _parts[3];
                    for (int row = 0; row < _height; ++row)
                        Array.Clear(_frame, (row*_width+left)*4, size*4);
                }
            }
            else _battery = null;
        }
        Update(pixels, changes, now, animate);
        if (_battery != null) At(now);
    }

    internal byte[] At(double now)
    {
        if (_battery != null)
        {
            var (_, left, _, size, _) = _parts[3];
            var dest = (Active & InkPart.Accessory) != 0 ? _to : _frame;
            _battery.Paint(dest, left, size, now);
        }
        for (int n = 0; n < _parts.Length; ++n)
        {
            var (part, x, y, w, h) = _parts[n];
            if ((Active & part) == 0) continue;
            double milliseconds = now - _started[n];
            const double duration = Duration;
            if (milliseconds >= duration)
            {
                for (int j = y; j < y + h; j++)
                {
                    int p = (j * _width + x) * 4;
                    Array.Copy(_to, p, _frame, p, w * 4);
                }
                Active &= ~part;
                continue;
            }
            if (milliseconds <= 0) continue;
            float progress = Sample(Opacity, (float)milliseconds * .06f);
            Array.Clear(_mix, 0, w * h);
            Draw(_from, x, y, w, h, 1 - progress, _height / 52f);
            Draw(_to, x, y, w, h, progress, _height / 52f);
            for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
            {
                int p = ((y + j) * _width + x + i) * 4;
                Vector4 v = Vector4.Clamp(_mix[j * w + i] + new Vector4(.5f), Vector4.Zero, new Vector4(255));
                _frame[p] = (byte)v.X;
                _frame[p + 1] = (byte)v.Y;
                _frame[p + 2] = (byte)v.Z;
                _frame[p + 3] = (byte)v.W;
            }
        }
        return _frame;
    }

    private static Vector4 Pixel(byte[] b, int i) => new(b[i], b[i + 1], b[i + 2], b[i + 3]);

    private void Draw(byte[] b, int left, int top, int w, int h, float alpha, float density)
    {
        float inv = 1 / (.9f + .1f * alpha);
        float sigma = Sample(Spread, 10 * (1 - alpha)) * density;
        for (int y = 0; y < h; y++)
        {
            float v = (y - (h - 1) * .5f) * inv + (h - 1) * .5f;
            int j = (int)MathF.Floor(v);
            for (int x = 0; x < w; x++)
            {
                float u = (x - (w - 1) * .5f) * inv + (w - 1) * .5f;
                int i = (int)MathF.Floor(u);
                int dst = y * w + x;
                if (i < 0 || j < 0 || i >= w - 1 || j >= h - 1) { _scaled[dst] = default; continue; }
                int p = ((j + top) * _width + i + left) * 4, q = p + _width * 4;
                _scaled[dst] = alpha * Vector4.Lerp(Vector4.Lerp(Pixel(b, p), Pixel(b, p + 4), u - i),
                    Vector4.Lerp(Pixel(b, q), Pixel(b, q + 4), u - i), v - j);
            }
        }

        // Three fractional box passes approximate a Gaussian in linear time.
        float variance = sigma * sigma / 3;
        int r = (int)((MathF.Sqrt(1 + 12 * variance) - 1) / 2);
        float wing = (2 * r + 1) * (variance - r * (r + 1) / 3f) / (2 * ((r + 1) * (r + 1) - variance));
        float norm = 1 / (2 * r + 1 + 2 * wing);
        if (sigma > .08f)
            for (int pass = 0; pass < 3; pass++)
            {
                Filter(_scaled, _temp, h, w, w, 1);
                Filter(_temp, _scaled, w, h, 1, w);
            }
        for (int i = 0; i < w * h; i++) _mix[i] += _scaled[i];

        void Filter(Vector4[] src, Vector4[] dst, int lines, int length, int step, int stride)
        {
            for (int line = 0; line < lines; line++)
            {
                int start = line * step;
                Vector4 sum = default;
                for (int i = 0; i <= r && i < length; i++) sum += src[start + i * stride];
                for (int i = 0, p = start; i < length; i++, p += stride)
                {
                    Vector4 edge = default;
                    if (i > r) edge += src[p - (r + 1) * stride];
                    if (i + r + 1 < length) edge += src[p + (r + 1) * stride];
                    dst[p] = (sum + wing * edge) * norm;
                    if (i >= r) sum -= src[p - r * stride];
                    if (i + r + 1 < length) sum += src[p + (r + 1) * stride];
                }
            }
        }
    }
}
