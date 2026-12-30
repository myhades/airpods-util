using System.Numerics;

namespace AirPodsUtility;

// Outline traced from the 2x macOS HUD, in the coordinates of the 48 px disk.
// White coverage spans x=13..34, y=14..35, with a 3.12 px horizontal stem.
internal static class ReturnArrow
{
    private static readonly Vector2[] Outline = Trace();

    private static Vector2[] Trace()
    {
        List<Vector2> points = [new(20.48f, 13.88f)];
        void Line(double x, double y) => points.Add(new((float)x, (float)y));
        void Curve(double x1, double y1, double x2, double y2, double x, double y)
        {
            Vector2 a = points[^1], b = new((float)x1, (float)y1);
            Vector2 c = new((float)x2, (float)y2), d = new((float)x, (float)y);
            for (int i = 1; i <= 16; ++i)
            {
                float t = i / 16f, s = 1 - t;
                points.Add(s * s * s * a + 3 * s * s * t * b + 3 * s * t * t * c + t * t * t * d);
            }
        }
        Curve(21.86, 13.88, 22.53, 15.55, 21.49, 16.61);
        Line(18.22, 19.77);
        Line(26.02, 19.77);
        Curve(30.92, 19.77, 34.02, 22.81, 34.02, 27.42);
        Curve(34.02, 32.03, 30.87, 34.98, 26.04, 34.98);
        Line(23.40, 34.98);
        Curve(21.31, 34.98, 21.31, 31.87, 23.40, 31.87);
        Line(26.00, 31.87);
        Curve(29.09, 31.87, 30.96, 30.17, 30.96, 27.42);
        Curve(30.96, 24.56, 29.07, 22.89, 26.00, 22.89);
        Line(18.08, 22.89);
        Line(21.55, 26.11);
        Curve(22.91, 27.48, 20.86, 29.78, 19.37, 28.36);
        Line(13.49, 22.54);
        Curve(12.81, 21.88, 12.81, 20.86, 13.49, 20.19);
        Line(19.36, 14.35);
        Curve(19.68, 14.04, 20.06, 13.88, 20.48, 13.88);
        return points.ToArray();
    }

    // One rasterization per content update, independent of the animation.
    // Integrate exact horizontal coverage at 16 vertical samples per pixel.
    internal static void Paint(byte[] pixels, int width, int height)
    {
        const int samples = 16;
        float scale = height / 104f;
        int size = (int)Math.Round(48 * scale);
        int left = width - (height + size) / 2, top = (height - size) / 2;
        scale = size / 48f;
        Span<float> intersections = stackalloc float[Outline.Length];
        Span<float> coverage = stackalloc float[size * 2];
        var disk = coverage[..size];
        var arrow = coverage[size..];
        for (int row = 0; row < size; ++row)
        {
            coverage.Clear();
            for (int j = 0; j < samples; ++j)
            {
                float y = (row + (j + .5f) / samples) / scale;
                float r = MathF.Sqrt(Math.Max(0, 576 - (y - 24) * (y - 24)));
                Add(disk, (24 - r) * scale, (24 + r) * scale);
                int count = 0;
                for (int i = 1; i < Outline.Length; ++i)
                {
                    Vector2 a = Outline[i - 1], b = Outline[i];
                    if ((a.Y > y) == (b.Y > y)) continue;
                    intersections[count++] = (a.X + (b.X - a.X) * (y - a.Y) / (b.Y - a.Y)) * scale;
                }
                intersections[..count].Sort();
                for (int i = 1; i < count; i += 2)
                    Add(arrow, intersections[i - 1], intersections[i]);
            }
            for (int col = 0; col < size; ++col)
            {
                int p = ((top + row) * width + left + col) * 4;
                float alpha = disk[col] / samples, white = arrow[col] / samples;
                pixels[p] = pixels[p + 3] = (byte)Math.Round(255 * alpha);
                pixels[p + 1] = (byte)Math.Round(122 * alpha + 133 * white);
                pixels[p + 2] = (byte)Math.Round(255 * white);
            }
        }

        static void Add(Span<float> line, float start, float end)
        {
            for (int x = Math.Max(0, (int)start); x < end && x < line.Length; ++x)
                line[x] += Math.Min(x + 1, end) - Math.Max(x, start);
        }
    }
}
