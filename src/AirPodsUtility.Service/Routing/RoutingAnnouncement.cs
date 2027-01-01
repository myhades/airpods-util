namespace AirPodsUtility.Service;

// This is our claim to the peer. Neither AVDTP traffic nor a claim is
// proof that the headphones selected Windows (reported separately by 0x0E).
internal class RoutingAnnouncement
{
    internal enum Phase { Idle, Requested, Starting, StartingAdvertised, Playing, YieldingIdle, YieldingPlaying }
    internal Phase State { get; private set; }
    internal bool Announced => State is Phase.Playing or Phase.YieldingPlaying;
    internal bool TakeoverPending => State is Phase.Requested or Phase.Starting or Phase.StartingAdvertised;
    internal bool Advertised => State is Phase.Requested or Phase.StartingAdvertised;
    internal bool Yielding => State is Phase.YieldingIdle or Phase.YieldingPlaying;

    private const int SwitchWindowMs = 1500;
    internal long LastSwitch { get; private set; } = -SwitchWindowMs;
    // Tied to this pair of hosts. An explicit selection or a confirmed
    // change of owner supersedes the last reverse. A stream restart does not.
    private const int ReverseMs = 90_000;
    private long _selectedUntil, _blockedUntil;
    internal readonly record struct Protection(long SelectedUntil, long BlockedUntil);
    internal Protection Deadlines => new(_selectedUntil, _blockedUntil);
    internal void RestoreProtection(Protection saved)
    {
        // A fresh table must agree with the direction of the previous reverse.
        _selectedUntil = OwnsAudio ? saved.SelectedUntil : 0;
        _blockedUntil = OwnsAudio ? 0 : saved.BlockedUntil;
    }

    public bool OwnsAudio { get; private set; }
    internal bool Switching(long now) => now - LastSwitch < SwitchWindowMs;
    internal bool ProtectsReturn(long now, int score) => score < 500 && now < _selectedUntil;
    internal bool BlocksAutomatic(long now) => now < _blockedUntil;

    internal void BeginSwitch(long now, bool reverse)
    {
        LastSwitch = now;
        _blockedUntil = 0;
        _selectedUntil = reverse ? now + ReverseMs : 0;
    }

    internal void EndProtection()
    {
        _selectedUntil = _blockedUntil = 0;
        LastSwitch = -SwitchWindowMs;
    }

    internal void PeerReversed(long now)
    {
        _blockedUntil = now + ReverseMs;
        _initialStart = false;
        _selectedUntil = 0;
        LastSwitch = -SwitchWindowMs;
    }

    internal void SetOwnership(bool owned)
    {
        if (owned) _initialStart = false;
        if (owned && !OwnsAudio) OwnershipRestored();
        if (!owned && OwnsAudio) _selectedUntil = 0;
        OwnsAudio = owned;
    }

    // Transport may already be running when the first two-host table arrives.
    // Finish that START only on an explicit local source report, once per binding.
    private bool _initialStart;
    internal void BindStart(bool eligible) => _initialStart = eligible && !OwnsAudio;
    internal bool ConfirmStart(bool localSource, bool available)
    {
        if (!_initialStart) return false;
        _initialStart = false;
        return localSource && available && !OwnsAudio && State == Phase.Playing;
    }

    internal void Request() => State = Phase.Requested;

    // START is transport. Hijackv2 is only for a transfer between owners.
    internal bool Start(long now, bool localSource = false)
    {
        bool alreadyLocal = !Advertised && !Yielding && (OwnsAudio || localSource || now < _selectedUntil);
        State = Advertised ? Phase.StartingAdvertised : Phase.Starting;
        return alreadyLocal;
    }

    internal void Yield()
    {
        _initialStart = false;
        _selectedUntil = 0;
        LastSwitch = -SwitchWindowMs;
        State = Announced ? Phase.YieldingPlaying : Phase.YieldingIdle;
    }

    internal void OwnershipRestored()
    {
        if (Yielding) State = Announced ? Phase.Playing : Phase.Idle;
    }

    // A media pause changes the advertised priority only. Ownership is
    // surrendered on a peer transfer or transport teardown, never per song.
    internal (bool SendScore, bool SendOwnership) Publish(bool playing, long now, bool initial = false, bool windowsPause = false)
    {
        if (!initial) _initialStart = false;
        bool score = !playing || !Advertised;
        bool change = !initial && !Yielding && Announced != playing &&
            (playing ? !OwnsAudio : !windowsPause);
        State = playing ? Phase.Playing : Phase.Idle;
        return (score, change);
    }
}
