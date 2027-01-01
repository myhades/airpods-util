namespace AirPodsUtility.Service;

// Bound to one media channel. Routing owns this transaction. AVDTP
// only tracks the two stream ends and controller request/response labels.
internal sealed class StreamStart
{
    public RoutingState? SwitchAfterSuspend, AwaitMedia;
    // Exactly one outstanding START phase. Replacing the phase invalidates
    // all earlier callbacks (gate identity, arbitration ID and peer).
    private abstract record Pending;
    private sealed record Classifying(PlaybackGate Value) : Pending;
    private sealed record Requesting(RoutingState Peer, uint Id) : Pending;
    private sealed record Sending(RoutingState? Peer) : Pending;
    private Pending? _pending;
    public bool StartPending => _pending != null;
    public bool Starting => _pending is Sending;
    public PlaybackGate? Gate => (_pending as Classifying)?.Value;
    public uint Negotiating => (_pending as Requesting)?.Id ?? 0;
    public RoutingState? StartRoute => _pending switch
    {
        Requesting request => request.Peer,
        Sending start => start.Peer,
        _ => null
    };
    public int Query;
    public PlaybackIntent? PreviousIntent;
    public void CancelStart() { _pending = null; Query = 0; PreviousIntent = null; }
    public PlaybackGate Classify(bool wait)
    {
        CancelStart();
        var gate = new PlaybackGate(wait);
        _pending = new Classifying(gate);
        return gate;
    }
    public void Negotiate(RoutingState peer, uint id)
    {
        CancelStart();
        _pending = new Requesting(peer, id);
    }
    public void BeginStart(RoutingState? peer)
    {
        CancelStart();
        _pending = new Sending(peer);
    }

    internal bool Matches(RoutingState route, uint id) =>
        _pending is Requesting request && request.Peer == route && request.Id == id;

    internal void Reset()
    {
        SwitchAfterSuspend = AwaitMedia = null;
        CancelStart();
    }
}
