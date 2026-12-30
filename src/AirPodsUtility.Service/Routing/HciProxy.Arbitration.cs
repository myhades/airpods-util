namespace AirPodsUtility.Service;

internal sealed partial class HciProxy
{
    // One exchange per new playback edge. A peer can be asleep or unable to
    // answer. Only a missing response can use the previous START path.
    // A real iPhone answer took 2153 ms. This is a ceiling, not a delay:
    // START follows a matching answer immediately. Its own timer starts later.
    private const int ArbitrationMs = 2450;
    private uint _nextRequest = (uint)Random.Shared.Next(65536, int.MaxValue);

    private bool TryNegotiateLocked(Link link, AapChannel ch, AvdtpState a, RoutingState route)
    {
        long now = Environment.TickCount64;
        if (now - route.LastSwitch < 1500) return false; // explicit switch
        bool fresh = now - route.PeerUpdated < 3000 && route.PeerStreaming;
        if (route.ReversedUntil > now || fresh && route.PeerScore >= 500)
        {
            WaitForNewEdgeLocked(link, ch, a);
            return true;
        }
        if (link.MediaSource != route.Peer && !(fresh && route.PeerScore >= 200)) return false;
        if (++_nextRequest == 0) _nextRequest = 65536;
        a.Gate = null;
        a.Query = 0;
        a.Negotiating = _nextRequest;
        a.StartRoute = route;
        route.RequestedAt = now;
        route.TakeoverPending = route.Advertised = true;
        // The current owner uses these two frames to label its reverse banner.
        SendL2capLocked(link, ch.RemoteCid, SmartRouting.Identity(_localAddress, route.Peer, 0, route.MacLabel),
            ch.RemoteCid, SmartRouting.Playback(_localAddress, route.Peer, true, route.MacLabel));
        SendL2capLocked(link, ch.RemoteCid, SmartRouting.Request(route.Peer, a.Negotiating));
        Log.Info("route", "Requested media arbitration");
        _ = ArbitrationTimeoutAsync(link, ch, a, route, a.Negotiating);
        return true;
    }

    private async Task ArbitrationTimeoutAsync(Link link, AapChannel ch, AvdtpState a, RoutingState route, uint id)
    {
        await Task.Delay(ArbitrationMs).ConfigureAwait(false);
        lock (_gate)
        {
            if (!_links.TryGetValue(link.Handle, out var current) || current != link ||
                link.Avdtp != a || a.Negotiating != id) return;
            if (link.Aap != ch || !ch.IsOpen || link.Routing != route)
            {
                a.Negotiating = 0;
                a.StartRoute = null;
                if (link.Aap is { IsOpen: true } active && (link.Routing != null || link.SourceCall ||
                    link.HandoffUntil > Environment.TickCount64))
                    RestartGateLocked(link, active, a, link.SourceCall);
                else ReleaseStartLocked(link, a, null);
                return;
            }
            FinishArbitrationLocked(link, ch, a, route, default);
        }
    }

    private void RestartGateLocked(Link link, AapChannel ch, AvdtpState a, bool waitForPause)
    {
        a.Query = 0;
        a.PreviousIntent = null;
        a.Gate = new PlaybackGate(waitForPause);
        _ = CheckPlaybackAsync(link, ch, a, a.Gate);
    }

    private void WaitForNewEdgeLocked(Link link, AapChannel ch, AvdtpState a)
    {
        a.Negotiating = 0;
        a.StartRoute = null;
        if (link.Routing is { Advertised: true } route) AnnounceLocked(link, route, false);
        if (a.WindowsStreaming && !a.Streaming) RestartGateLocked(link, ch, a, true);
    }

    private void FinishArbitrationLocked(Link link, AapChannel ch, AvdtpState a, RoutingState route, SmartRouting.Relay reply)
    {
        long now = Environment.TickCount64;
        bool timeout = reply.Kind == SmartRouting.Kind.None;
        bool allow = (timeout || reply.Result == 1) && CanSwitch(link, route) && route.ReversedUntil <= now &&
            reply.Score < 500 && !(route.PeerUpdated >= route.RequestedAt && route.PeerStreaming && route.PeerScore >= 500);
        Log.Info("route", $"Arbitration answer={reply.Result}, timeout={timeout}, score={reply.Score}, start={allow}, elapsed={now - route.RequestedAt} ms");
        if (!allow) WaitForNewEdgeLocked(link, ch, a);
        else ReleaseStartLocked(link, a, route, reply.Score >= 100 ? reply.Score : 100);
    }

    private void OnRelayLocked(Link link, AapChannel ch, RoutingState route, SmartRouting.Relay msg, int length)
    {
        long now = Environment.TickCount64;
        switch (msg.Kind)
        {
            case SmartRouting.Kind.None:
                // Unknown dictionaries are common (including proximity metadata).
                // Never log arbitrary bytes, app names, or device identifiers.
                if (length is 92 or 95 or 87 or 88 or 83 or 84)
                    Log.Info("route", $"Unrecognized arbitration envelope ({length} bytes)");
                break;
            case SmartRouting.Kind.Playback:
                route.PeerScore = msg.Score;
                route.PeerStreaming = msg.Result == 1;
                route.PeerUpdated = now;
                Log.Info("route", $"Peer streaming={route.PeerStreaming}, category={msg.Score}");
                break;
            case SmartRouting.Kind.Answer:
                if (link.Avdtp is { Negotiating: > 0 } a && a.StartRoute == route && a.Negotiating == msg.Id)
                    FinishArbitrationLocked(link, ch, a, route, msg);
                else Log.Info("route", "Ignored stale arbitration answer");
                break;
            case SmartRouting.Kind.Request:
                // Apple reuses IDs across distinct requests. Deduplicate only a short burst.
                if (route.LastRequest == msg.Id && now - route.LastRequestAt < 500) return;
                route.LastRequest = msg.Id;
                route.LastRequestAt = now;
                bool busy = !CanSwitch(link, route);
                bool local = route.Announced || link.MediaSource == _localAddress;
                int score = route.Call || link.CallAudio || link.MicStreaming || link.MicReported || link.Voice != null
                    ? 501 : local || route.TakeoverPending ? 301 : 100;
                bool allow = !busy && !route.TakeoverPending && SmartRouting.AllowIncoming(score, msg.Score);
                byte[]? release = null;
                // An idle owner can still need to yield. Do not inflate its playback score.
                if (allow && (local || route.OwnsAudio) && !route.Yielding)
                {
                    release = [4, 0, 4, 0, 9, 0, 6, 0, 0, 0, 0];
                    route.Yielding = true;
                }
                SendL2capLocked(link, ch.RemoteCid, SmartRouting.Answer(route.Peer, msg.Id, score, allow), ch.RemoteCid, release);
                Log.Info("route", $"Incoming arbitration peer={msg.Score}, local={score}, allowed={allow}");
                break;
            case SmartRouting.Kind.Reverse:
                // A user tapped the peer's reverse arrow. Don't reassert an interrupted stream.
                route.ReversedUntil = now + 90_000;
                if (link.Avdtp is { Negotiating: > 0 } pending && pending.StartRoute == route)
                    WaitForNewEdgeLocked(link, ch, pending);
                goto case SmartRouting.Kind.Takeover;
            case SmartRouting.Kind.Manual:
                if (!CanSwitch(link, route)) return;
                // The user explicitly picked this output, even without starting
                // a player. Invalidate the in-flight ID before a late grant.
                if (link.Avdtp is { Negotiating: > 0 } request && request.StartRoute == route)
                    WaitForNewEdgeLocked(link, ch, request);
                if (link.MediaSource == _localAddress && _localAddress != 0)
                    ch.SendManualRoute(route.Peer);
                goto case SmartRouting.Kind.Takeover;
            case SmartRouting.Kind.Proactive:
            case SmartRouting.Kind.Routed:
            case SmartRouting.Kind.Takeover:
                Log.Info("route", $"Peer ownership notice: {msg.Kind}");
                if (!route.Yielding && !route.TakeoverPending && CanSwitch(link, route) &&
                    (route.Announced || route.OwnsAudio || link.MediaSource == _localAddress) &&
                    (msg.Kind is SmartRouting.Kind.Reverse or SmartRouting.Kind.Manual ||
                     msg.Kind == SmartRouting.Kind.Takeover && msg.Score >= 301))
                {
                    route.Yielding = true;
                    SendL2capLocked(link, ch.RemoteCid, [4, 0, 4, 0, 9, 0, 6, 0, 0, 0, 0]);
                }
                break;
        }
    }
}
