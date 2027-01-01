using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

// A mode packet can precede the ear packet that caused it. Check wear both when
// the mode changes and after a short delay, then drop changes during reinsertion.
internal sealed class ListeningAlert
{
    internal const int DelayMs = 240;
    private const int SettleMs = 800;
    private ListeningMode? _last, _pending;

    internal void Reset() => _last = _pending = null;

    internal bool Observe(DeviceState state, bool max, long now)
    {
        if (state.Status != SessionStatus.Ready || state.ListeningMode is not { } mode)
        {
            Reset();
            return false;
        }
        var previous = _last;
        _last = mode; // Suppressed changes still advance the baseline.
        if (previous == null || previous == mode) return false;
        _pending = !ConversationTransition(state, now) && (max || Stable(state, now)) ? mode : null;
        return _pending.HasValue;
    }

    internal ListeningMode? Take(DeviceState state, bool max, long now)
    {
        var mode = _pending;
        _pending = null;
        return state.Status == SessionStatus.Ready && mode == state.ListeningMode &&
            !ConversationTransition(state, now) && (max || Stable(state, now)) ? mode : null;
    }

    // A restoration report can arrive on either side of the mode packet.
    // Reuse the existing notification coalescing interval, without delaying audio.
    private static bool ConversationTransition(DeviceState state, long now) =>
        !state.ListeningModeRequestedHere && (state.ConversationActive ||
            (state.ConversationEndedAt >= 0 && now - state.ConversationEndedAt is >= 0 and <= DelayMs));

    private static bool Stable(DeviceState state, long now) =>
        !state.EarInMotion && state.PrimaryEar == EarStatus.InEar && state.SecondaryEar == EarStatus.InEar &&
        now - state.LastEarChangeMs >= SettleMs;
}

// Only announce a witnessed charging cycle. A first snapshot at 100%, a
// missing bud and an optimized charge hold below 100% are not completion.
internal sealed class FullChargeAlert
{
    private bool _charging;

    internal bool Observe(Battery left, Battery right, Battery headphone)
    {
        bool single = headphone.Percent.HasValue;
        bool full = single ? headphone.Percent == 100 : left.Percent == 100 && right.Percent == 100;
        if (full)
        {
            bool notify = _charging;
            _charging = false;
            return notify;
        }
        static bool Charging(Battery b) => b.Status == BatteryStatus.Charging && b.Percent < 100;
        if (single ? Charging(headphone) : Charging(left) || Charging(right)) _charging = true;
        else if (single || left.Percent is < 100 || right.Percent is < 100) _charging = false;
        return false;
    }
}

internal sealed class LowBatteryAlert
{
    private int _buds, _case;

    internal void Reset() => _buds = _case = 0;

    // A report may skip a threshold. Announce only the current level, once per band.
    private static bool Crossed(ref int last, int? percent, bool charging)
    {
        if (charging)
        {
            last = 0;
            return false;
        }
        if (percent == null) return false;
        int band = percent switch { <= 5 => 3, <= 10 => 2, <= 20 => 1, _ => 0 };
        bool crossed = band > last;
        last = band;
        return crossed;
    }

    internal (bool Case, int Percent)? Observe(Battery left, Battery right, Battery headphone, Battery box)
    {
        // A bud in the charger does not determine the low-battery alert for the one in use.
        static int? Active(Battery b) => b.Status is BatteryStatus.Charging or BatteryStatus.Disconnected ? null : b.Percent;
        int? l = Active(left), r = Active(right);
        int? level = Active(headphone) ?? (l.HasValue && r.HasValue ? Math.Min(l.Value, r.Value) : l ?? r);
        bool charging = level == null && (left.Status == BatteryStatus.Charging ||
            right.Status == BatteryStatus.Charging || headphone.Status == BatteryStatus.Charging);
        bool budsLow = Crossed(ref _buds, level, charging);
        bool caseLow = Crossed(ref _case, Active(box), box.Status == BatteryStatus.Charging);
        if (budsLow && (!caseLow || level <= box.Percent)) return (false, level!.Value);
        if (caseLow) return (true, box.Percent!.Value);
        return null;
    }
}
