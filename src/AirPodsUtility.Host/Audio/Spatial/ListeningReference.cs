using System.Numerics;

namespace AirPodsUtility.Host.Core;

// Empirical stationary-listener model. Sensor time only; interrupting a
// transition preserves the reference reached so far, not its final target.
internal struct ListeningReference
{
    private Quaternion _anchor, _start, _target;
    private ulong _anchorUs, _stillUs, _transitionUs;
    private float _seconds;
    private bool _settled;
    internal Quaternion Center { get; private set; }

    private static float Distance(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Min(1, Math.Abs(Quaternion.Dot(a, b))));

    internal void Reset(Quaternion q, ulong us)
    {
        this = default;
        Center = _anchor = q;
        _anchorUs = _stillUs = us;
    }

    internal void Update(Quaternion q, ulong us, ulong elapsed)
    {
        // Reject sensor jitter over 100 ms. A missing interval is not stillness.
        if (elapsed > 150_000 || Distance(q, _anchor) > .018f)
        {
            _stillUs = _anchorUs = us;
            _anchor = q;
            _transitionUs = 0;
            _settled = false;
            return;
        }
        if (us - _anchorUs >= 100_000)
        {
            _anchor = q;
            _anchorUs = us;
        }
        if (_settled || us - _stillUs < 5_000_000) return;
        if (_transitionUs == 0)
        {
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
