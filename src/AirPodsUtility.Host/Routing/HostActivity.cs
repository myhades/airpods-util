namespace AirPodsUtility.Host.Core;

// Desktop input, not a media category or an ownership claim. The first
// sample establishes a baseline, including when started by Windows login.
internal sealed class HostActivity
{
    private long? _lastInput;
    private long _criticalUntil;
    internal static volatile byte Score = 2;

    internal byte Sample(long now, uint age, bool available)
    {
        long input = now - age;
        if (_lastInput is long previous)
        {
            input = Math.Max(previous, input);
            if (available && input - previous >= 25_000) _criticalUntil = input + 5000;
        }
        _lastInput = input;
        if (!available)
        {
            _criticalUntil = 0;
            return 1;
        }
        if (now < _criticalUntil) return 7;
        if (now - input < 25_000) return 6;
        return now - input < 505_000 ? (byte)2 : (byte)1;
    }
}
