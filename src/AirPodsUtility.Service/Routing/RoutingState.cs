namespace AirPodsUtility.Service;

// One confirmed pair of hosts. This object decides who may own audio.
// The transport validates channels, binds reply IDs and writes the frames.
internal sealed class RoutingState(ulong peer) : RoutingAnnouncement
{
    internal ulong Peer { get; } = peer;
    // A connected ACL can precede TiPi membership on the other host.
    private bool _admitted;
    internal bool AdmitActivity(SmartRouting.Relay report)
    {
        if (_admitted || report is not { Kind: SmartRouting.Kind.Activity, Result: 1 }) return false;
        _admitted = true;
        return true;
    }

    internal bool Call { get; set; }
    internal bool MacLabel { get; init; }
    internal long RequestedAt { get; private set; }
    internal bool PeerStreaming { get; private set; }
    private int _score;
    private long _updated, _lastRequestAt;
    private uint? _lastRequest;

    internal enum Action { Start, WaitForPlayback, AskPeer }
    internal readonly record struct Answer(int Score, bool Allow, bool Release, bool Protected);

    internal void ObservePlayback(SmartRouting.Relay report, long now)
    {
        _score = report.Score;
        PeerStreaming = report.Result == 1;
        _updated = now;
    }

    internal Action OnPlayback(long now, ulong source)
    {
        if (Switching(now)) return Action.Start;
        bool fresh = PeerStreaming && now - _updated < 3000;
        if (BlocksAutomatic(now) || fresh && _score >= 500) return Action.WaitForPlayback;
        if (source != Peer && (OwnsAudio && !Yielding || !fresh || _score < 200)) return Action.Start;
        RequestedAt = now;
        Request();
        return Action.AskPeer;
    }

    internal bool CanStart(SmartRouting.Relay answer, bool available, long now) =>
        (answer.Kind == SmartRouting.Kind.None || answer.Result == 1) &&
        available && !BlocksAutomatic(now) && answer.Score < 500 &&
        !(_updated >= RequestedAt && PeerStreaming && _score >= 500);

    internal Answer? OnRequest(SmartRouting.Relay request, long now, bool available, bool localSource, bool voice)
    {
        // IDs may be reused across requests. Filter only immediate duplicates.
        if (_lastRequest == request.Id && now - _lastRequestAt < 500) return null;
        _lastRequest = request.Id;
        _lastRequestAt = now;
        bool local = Announced || localSource;
        int score = Call || voice ? 501 : local || TakeoverPending ? 301 : 100;
        bool guard = ProtectsReturn(now, request.Score);
        bool allow = available && !TakeoverPending && !guard && SmartRouting.AllowIncoming(score, request.Score);
        bool release = allow && (local || OwnsAudio) && !Yielding;
        if (release) Yield();
        return new(score, allow, release, guard);
    }

    // A committed peer transfer is distinct from a request for permission.
    internal bool OnNotice(SmartRouting.Relay notice, bool available, bool localSource)
    {
        if (notice.Kind == SmartRouting.Kind.Manual) EndProtection();
        if (Yielding || TakeoverPending || !available || !(Announced || OwnsAudio || localSource)) return false;
        if (notice.Kind is not (SmartRouting.Kind.Reverse or SmartRouting.Kind.Manual) &&
            !(notice.Kind == SmartRouting.Kind.Takeover && notice.Score >= 301)) return false;
        Yield();
        return true;
    }
}
