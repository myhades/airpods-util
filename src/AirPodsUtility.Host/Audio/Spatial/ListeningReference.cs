using System.Numerics;

namespace AirPodsUtility.Host.Core;

// Empirical stationary-listener model. Sensor time only; interrupting a
// transition preserves the reference reached so far, not its final target.
internal struct ListeningReference
{
    private Quaternion _anchor, _start, _target;
    private ulong _anchorUs, _stillUs, _transitionUs;
    private float _seconds;
    private bool _settled, _averaging;
    private Quaternion _mean, _meanAnchor;
    private ulong _meanSince;
    internal Quaternion Center { get; private set; }

    private static float Distance(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Min(1, Math.Abs(Quaternion.Dot(a, b))));

    internal void Reset(Quaternion q, ulong us)
    {
        this = default;
        Center = _anchor = _mean = _meanAnchor = q;
        _meanSince = us;
        _anchorUs = _stillUs = us;
    }

    internal void Update(Quaternion q, ulong us, ulong elapsed)
    {
        // A missing interval is never evidence of a stable heading.
        if (elapsed > 150_000)
        {
            _mean = _meanAnchor = _anchor = q;
            _meanSince = _stillUs = _anchorUs = us;
            _transitionUs = 0;
            _settled = _averaging = false;
            return;
        }

        // Preserve the measured still-head timing. In parallel track a
        // bounded average so small rhythmic steps need not restart it.
        bool moved = Distance(q, _anchor) > .018f;
        if (moved) _stillUs = us;
        if (moved || us - _anchorUs >= 100_000)
        {
            _anchor = q;
            _anchorUs = us;
        }
        _mean = Quaternion.Slerp(_mean, q, 1 - MathF.Exp(-(elapsed / 350_000f)));
        bool turned = Distance(q, _mean) > .16f || Distance(_mean, _meanAnchor) > .05f;
        if (turned)
        {
            _meanAnchor = _mean;
            _meanSince = us;
        }
        // Slow pans can stay below the short-window threshold indefinitely.
        if (turned && us - _stillUs >= 2_000_000) _stillUs = us;
        if (turned || (!_averaging && moved))
        {
            _transitionUs = 0;
            _settled = false;
        }
        if (_settled) return;
        if (_transitionUs == 0)
        {
            _averaging = us - _stillUs < 5_000_000;
            if (_averaging && us - _meanSince < 5_000_000) return;
            if (_averaging) q = _mean;
            float degrees = Distance(Center, q) * (180 / MathF.PI);
            _start = Center;
            _target = q;
            _transitionUs = us;
            // Generic-profile Mac captures: a 22 deg hold was still moving
            // after 3.2 s, 25-27 deg took ~3-4 s, 53-67 deg ~0.5 s.
            // Interpolate in log space and bound extrapolation outside the data.
            _seconds = Math.Clamp(3.65f * MathF.Pow(25f / Math.Max(22f, degrees), 2.7f), .5f, 5.2f);
        }
        float t = Math.Min(1, (us - _transitionUs) / (1_000_000 * _seconds));
        Center = Quaternion.Slerp(_start, _target, t);
        _settled = t >= 1;
    }
}
