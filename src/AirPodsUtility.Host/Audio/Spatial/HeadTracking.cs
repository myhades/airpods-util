using System.Numerics;

namespace AirPodsUtility.Host.Core;

// Per AAP connection. Control transitions are rare, pose packets arrive at
// ~100 Hz. No audio samples cross the process boundary.
internal sealed class HeadTracking(Func<bool, ValueTask<bool>> send, SpatialEndpoint? endpoint = null)
{
    private readonly object _gate = new();
    private Task _pending = Task.CompletedTask;
    private bool _requested, _receiving, _closed;
    private bool _confirmed, _reissued;
    private long _requestedAt;
    private int _epoch;
    private ListeningReference _reference;
    private Vector3 _forward;
    private System.Threading.Timer? _fixedHeartbeat;
    private ulong _lastUs;
    private long _snapshot;
    private float _priorYaw, _velocity;
    private float _priorElevation, _verticalSpeed;
    internal int Samples { get; private set; }

    internal Task Update(bool supported, bool ready, bool playing, bool call, bool close = false, string mode = "headTracked")
    {
        lock (_gate)
        {
            _closed |= close;
            bool active = !_closed && supported && ready && playing && !call;
            bool next = active && mode == "headTracked";
            bool stationary = active && mode == "fixed" && endpoint != null;
            if (stationary != (_fixedHeartbeat != null))
            {
                _fixedHeartbeat?.Dispose();
                _fixedHeartbeat = stationary ? new System.Threading.Timer(_ =>
                {
                    lock (_gate)
                    {
                        if (_fixedHeartbeat != null) endpoint?.Publish(0, 0, true, stationary: true);
                    }
                }, null, 500, 500) : null;
                endpoint?.Publish(0, 0, stationary, stationary: stationary);
            }
            if (next == _requested) return _pending;
            _requested = next;
            _receiving = false;
            _confirmed = _reissued = false;
            _requestedAt = Environment.TickCount64;
            _lastUs = 0;
            _velocity = _verticalSpeed = 0;
            if (!stationary) endpoint?.Publish(0, 0, false);
            Interlocked.Exchange(ref _snapshot, 0);
            return _pending = Transition(_pending, next, ++_epoch);
        }
    }

    // On A3065 a source change can produce a service-16 announcement
    // (field 12) after START, without the usual field 9 response. Only
    // reassert an outstanding request on that edge, never on a timer.
    internal void SensorReport(bool confirmed, bool announced)
    {
        lock (_gate)
        {
            if (!_requested || _closed) return;
            _confirmed |= confirmed;
            if (!announced || _confirmed || _reissued || !_receiving || _lastUs != 0) return;
            _reissued = true;
            Log.Info("motion", $"service 16 announced before response, epoch={_epoch}");
            _pending = Transition(_pending, true, _epoch, reissue: true);
        }
    }

    private async Task Transition(Task previous, bool start, int epoch, bool reissue = false)
    {
        await previous.ConfigureAwait(false);
        lock (_gate)
        {
            if (start && (epoch != _epoch || (reissue && (_confirmed || _lastUs != 0)))) return;
        }
        try
        {
            bool sent = await send(start).ConfigureAwait(false);
            lock (_gate)
            {
                if (epoch == _epoch && !reissue) _receiving = start && sent;
            }
            Log.Info("motion", $"subscribe={start} sent={sent} samples={Samples}");
        }
        catch (Exception e) { Log.Warn("motion", e.Message); }
    }

    // A3065 nod trial: positive head pitch is about sensor -Z. Project
    // onto the horizontal plane so the initial earbud tilt is immaterial.
    internal static Vector3 ScreenDirection(Quaternion center)
    {
        var forward = Vector3.Cross(Vector3.UnitZ, Vector3.Transform(-Vector3.UnitZ, center));
        return forward.LengthSquared() < .01f ? Vector3.UnitY : Vector3.Normalize(forward);
    }

    internal static float SourceElevation(Vector3 forward, Quaternion delta) =>
        MathF.Asin(Math.Clamp(Vector3.Transform(forward, Quaternion.Conjugate(delta)).Z, -1f, 1f));

    private static float Velocity(float current, float previous, float history, float scale)
    {
        float speed = MathF.IEEERemainder(current - previous, 2 * MathF.PI) * scale;
        return Math.Abs(speed) < .06f || speed * history < 0 ? 0 : .6f * speed + .4f * history;
    }

    internal void Sample(ulong us, Quaternion q, long now)
    {
        lock (_gate)
        {
            if (!_receiving || us <= _lastUs) return;
            if (_lastUs == 0)
            {
                _reference.Reset(q, us);
                _forward = ScreenDirection(q);
                Log.Info("motion", $"center acquired epoch={_epoch} after {Environment.TickCount64 - _requestedAt} ms, confirmed={_confirmed}, reissued={_reissued}");
            }
            ulong elapsed = us - _lastUs;
            Samples++;
            // World-frame rotation. Measured +Z for a left turn.
            // Predict physical motion only, never the synthesized reference shift.
            Quaternion d = q * Quaternion.Conjugate(_reference.Center);
            Vector3 source = Vector3.Transform(_forward, Quaternion.Conjugate(d));
            float yaw = MathF.Atan2(Vector3.Dot(source, Vector3.Cross(_forward, Vector3.UnitZ)),
                Vector3.Dot(source, _forward));
            float elevation = SourceElevation(_forward, d);
            // Sensor time avoids treating several samples arriving together as a fast turn.
            float scale = _lastUs != 0 && elapsed is >= 5000 and <= 30000 ? 1_000_000f / elapsed : 0;
            _velocity = Velocity(yaw, _priorYaw, _velocity, scale);
            _verticalSpeed = Velocity(elevation, _priorElevation, _verticalSpeed, scale);
            _lastUs = us;
            _priorYaw = yaw;
            _priorElevation = elevation;
            var before = _reference.Center;
            _reference.Update(q, us, elapsed);
            if (_reference.Center != before)
            {
                _forward = ScreenDirection(_reference.Center);
                d = q * Quaternion.Conjugate(_reference.Center);
                source = Vector3.Transform(_forward, Quaternion.Conjugate(d));
                _priorYaw = yaw = MathF.Atan2(Vector3.Dot(source, Vector3.Cross(_forward, Vector3.UnitZ)),
                    Vector3.Dot(source, _forward));
                _priorElevation = elevation = SourceElevation(_forward, d);
            }
            endpoint?.Publish(yaw, _velocity, true, elevation, _verticalSpeed);
            Interlocked.Exchange(ref _snapshot, (now << 32) | BitConverter.SingleToUInt32Bits(yaw));
        }
    }

    internal bool TryYaw(long now, out float radians)
    {
        long packed = Interlocked.Read(ref _snapshot);
        // Longest observed delivery gap was 113 ms. Never hold a frozen pose.
        bool valid = packed != 0 && unchecked((uint)(now - (packed >> 32))) <= 150;
        radians = valid ? BitConverter.UInt32BitsToSingle((uint)packed) : 0;
        return valid;
    }
}
