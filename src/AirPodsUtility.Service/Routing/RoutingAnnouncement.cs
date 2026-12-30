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

    internal void Request() => State = Phase.Requested;
    internal void Start() => State = Advertised ? Phase.StartingAdvertised : Phase.Starting;
    internal void Yield() => State = Announced ? Phase.YieldingPlaying : Phase.YieldingIdle;
    internal void OwnershipRestored()
    {
        if (Yielding) State = Announced ? Phase.Playing : Phase.Idle;
    }

    // A freshly discovered peer needs our score, never a new ownership claim.
    internal (bool SendScore, bool SendOwnership) Publish(bool playing, bool initial = false)
    {
        bool score = !playing || !Advertised;
        bool change = !initial && !Yielding && Announced != playing;
        State = playing ? Phase.Playing : Phase.Idle;
        return (score, change);
    }
}
