namespace AirPodsUtility.Host.Nearby;

// A preparation acquires a connection slot only. The scores do not identify
// the last source or confer permission to route audio.
internal sealed class CaseCycle
{
    private bool _closed, _awaitWear, _resumed, _otherOnly;
    private bool _manualDisconnect, _localLink;
    private bool? _eligible;
    internal object? Opportunity { get; private set; }

    // macOS keeps the idle buddy context for 20 s. Never schedule a retry.
    private bool? _oldLeft;
    private long _until;
    internal bool Restoring { get; private set; }

    internal void IdleDeparture(bool left, long now)
    {
        if (_manualDisconnect) return;
        _oldLeft = left;
        _until = now + 20000;
    }

    internal bool RestoringAt(long now) => Restoring && now < _until;

    internal void Linked()
    {
        Reset();
        _localLink = true;
    }

    internal void LostSight()
    {
        // Keep a physical closure and opt-outs across a visibility gap.
        _otherOnly = _resumed = _awaitWear = false;
        _eligible = null;
        _oldLeft = null;
        Restoring = false;
        Opportunity = null;
    }

    internal void ManualDisconnect()
    {
        Reset();
        _manualDisconnect = true;
    }

    internal void Activity(bool resumed)
    {
        _resumed = resumed;
        if (!resumed) Opportunity = null;
    }

    // Pro 3: upper bits count sources, low bits distinguish idle and A2DP.
    // Unknown, transitional, call and ambiguous combinations never qualify.
    internal static bool CanJoin(byte host, byte? stream, byte? scores) =>
        Evaluate(host, stream, scores) == true;

    private static bool SinglePeer(byte? stream, byte? scores) =>
        stream is 4 or 5 && scores is 1 or 2 or 6 or 7 or 0x10 or 0x20 or 0x60 or 0x70;

    // Null means the report cannot establish a change in eligibility.
    private static bool? Evaluate(byte host, byte? stream, byte? scores)
    {
        if (stream == 0) return false;
        if (scores is not byte pair) return null;
        int a = pair >> 4, b = pair & 15;
        int low = Math.Min(a, b), high = Math.Max(a, b);
        if (high is not (1 or 2 or 6 or 7)) return null;
        if (stream is 4 or 5) return SinglePeer(stream, scores) ? host is 6 or 7 : null;
        if (stream is not (8 or 9) || low is not (1 or 2 or 6 or 7)) return null;
        if (host is not (6 or 7) || high == 7) return false;
        // During playback only the observed High + Idle pair is established.
        if (stream == 9) return low == 1 && high == 6;
        // High joined High + Low, Max joined High + High. Max + High was refused.
        return low < host;
    }

    internal object? Observe(bool open, bool bothInCase, bool linked, byte? stream,
        bool worn = false, byte host = 2, byte? scores = null, bool activeArrival = false,
        Proximity.BudStatus? status = null, long now = 0)
    {
        if (bothInCase) _manualDisconnect = _localLink = false;
        if (_manualDisconnect) return null;
        if (_oldLeft.HasValue && (bothInCase || now >= _until || stream is 0 or >= 6 || status?.InCase == true))
            _oldLeft = null;
        if (!linked && _oldLeft is bool old && status is { PrimaryLocation: 1 } bud &&
            bud.PrimaryLeft != old && SinglePeer(stream, scores))
        {
            _oldLeft = null;
            Restoring = true;
            return Opportunity = new object();
        }
        if (Restoring)
        {
            if (Opportunity != null && !linked && now < _until && status is { PrimaryLocation: 1, InCase: false } &&
                SinglePeer(stream, scores)) return null;
            Restoring = false;
            Opportunity = null;
        }
        bool resume = _resumed && !linked && host >= 6;
        _resumed = false;
        // An eviction must not become a fresh invitation on the next advert.
        if (resume) _localLink = false;
        bool free = !linked && stream == 0;
        bool released = _otherOnly && worn;
        _otherOnly = !_localLink && !linked && stream == 4 && worn && host != 1;

        bool? allowed = Evaluate(host, stream, scores);
        bool join = !linked && !_localLink && worn && allowed == true;
        bool becameEligible = join && _eligible == false;
        // An unknown report cancels a queued write. It must not turn a
        // repeated score into a second invitation or bootstrap a first scan.
        if (allowed.HasValue) _eligible = join;
        bool usable = (free && host != 1 && (open || worn)) || join;
        if (!usable) Opportunity = null;
        if (!open && bothInCase)
        {
            _closed = true;
            _awaitWear = false;
            return null;
        }

        bool opening = (_closed || activeArrival) && (open || worn);
        if (opening) _closed = false;
        bool removed = _awaitWear && worn;
        if (!free || worn || opening) _awaitWear = false;
        if (open && bothInCase && free && !opening && Opportunity == null)
            _awaitWear = true;

        // A startup snapshot establishes the baseline. A fresh report after
        // input or a transition into eligibility can issue one silent request.
        bool trigger = free ? opening || removed || released || resume && worn
                            : join && (opening || resume || becameEligible);
        if (!usable || !trigger || Opportunity != null) return null;
        return Opportunity = new object();
    }

    internal void Reset()
    {
        _closed = false;
        LostSight();
    }
}
