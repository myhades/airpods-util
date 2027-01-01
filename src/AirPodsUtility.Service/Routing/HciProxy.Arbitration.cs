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
        switch (route.OnPlayback(now, link.Routes.Source ?? 0))
        {
            case RoutingState.Action.Start: return false;
            case RoutingState.Action.WaitForPlayback:
                WaitForNewEdgeLocked(link, ch, a);
                return true;
        }
        if (++_nextRequest == 0) _nextRequest = 65536;
        link.Start.Negotiate(route, _nextRequest);
        // The current owner uses these two frames to label its reverse banner.
        SendL2capLocked(link, ch.RemoteCid, link.Routes.Identity(_localAddress, route, now),
            ch.RemoteCid, SmartRouting.Playback(_localAddress, route.Peer, true, route.MacLabel));
        SendL2capLocked(link, ch.RemoteCid, SmartRouting.Request(route.Peer, link.Start.Negotiating));
        Log.Info("route", "Requested media arbitration");
        _ = ArbitrationTimeoutAsync(link, ch, a, route, link.Start.Negotiating);
        return true;
    }

    private async Task ArbitrationTimeoutAsync(Link link, AapChannel ch, AvdtpState a, RoutingState route, uint id)
    {
        await Task.Delay(ArbitrationMs).ConfigureAwait(false);
        lock (_gate)
        {
            if (!_links.TryGetValue(link.Handle, out var current) || current != link ||
                link.Avdtp != a || link.Start.Negotiating != id) return;
            if (link.Aap != ch || !ch.IsOpen || link.Routing != route)
            {
                link.Start.CancelStart();
                if (link.Aap is { IsOpen: true } active && (link.Routing != null || link.Routes.Call ||
                    link.Routes.HandoffUntil > Environment.TickCount64))
                    RestartGateLocked(link, active, a, link.Routes.Call);
                else ReleaseStartLocked(link, a, null);
                return;
            }
            FinishArbitrationLocked(link, ch, a, route, default);
        }
    }

    private void RestartGateLocked(Link link, AapChannel ch, AvdtpState a, bool waitForPause)
    {
        var gate = link.Start.Classify(waitForPause);
        _ = CheckPlaybackAsync(link, ch, a, gate);
    }

    private void WaitForNewEdgeLocked(Link link, AapChannel ch, AvdtpState a)
    {
        link.Start.CancelStart();
        if (link.Routing is { Advertised: true } route) AnnounceLocked(link, route, false);
        if (a.WindowsStreaming && !a.Streaming) RestartGateLocked(link, ch, a, true);
    }

    private void FinishArbitrationLocked(Link link, AapChannel ch, AvdtpState a, RoutingState route, SmartRouting.Relay reply)
    {
        long now = Environment.TickCount64;
        bool timeout = reply.Kind == SmartRouting.Kind.None;
        bool allow = link.Routes.AllowsPlayback(_localAddress, now) && route.CanStart(reply, CanSwitch(link, route), now);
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
            case SmartRouting.Kind.Activity:
                if (route.AdmitActivity(msg))
                {
                    // The peer has installed our entry. Do not echo newTipi.
                    SendL2capLocked(link, ch.RemoteCid, link.Routes.Identity(_localAddress, route, now, initial: false));
                    Log.Info("route", "Activity published at peer TiPi admission");
                }
                Log.Info("route", $"Peer activity score={msg.Score}, idleSeconds={msg.IdleSeconds}, newPair={msg.Result == 1}, bytes={length}");
                break;
            case SmartRouting.Kind.Playback:
                route.ObservePlayback(msg, now);
                Log.Info("route", $"Peer streaming={msg.Result == 1}, category={msg.Score}");
                break;
            case SmartRouting.Kind.Answer:
                if (link.Avdtp is { } a && link.Start.Matches(route, msg.Id))
                    FinishArbitrationLocked(link, ch, a, route, msg);
                else Log.Info("route", "Ignored stale arbitration answer");
                break;
            case SmartRouting.Kind.Request:
                bool voice = link.CallAudio || link.MicStreaming || link.MicReported || link.Voice != null;
                if (route.OnRequest(msg, now, CanSwitch(link, route), link.Routes.Source == _localAddress, voice)
                    is not { } answer) return;
                byte[]? release = answer.Release ? [4, 0, 4, 0, 9, 0, 6, 0, 0, 0, 0] : null;
                SendL2capLocked(link, ch.RemoteCid, SmartRouting.Answer(route.Peer, msg.Id, answer.Score, answer.Allow),
                    ch.RemoteCid, release);
                Log.Info("route", $"Incoming arbitration peer={msg.Score}, local={answer.Score}, allowed={answer.Allow}, arrowGuard={answer.Protected}");
                break;
            case SmartRouting.Kind.Reverse:
                // A user tapped the peer's reverse arrow. Don't reassert an interrupted stream.
                route.PeerReversed(now);
                if (link.Start.Negotiating != 0 && link.Avdtp is { } pending && link.Start.StartRoute == route)
                    WaitForNewEdgeLocked(link, ch, pending);
                goto case SmartRouting.Kind.Takeover;
            case SmartRouting.Kind.Manual:
                if (!CanSwitch(link, route)) return;
                // The user explicitly picked this output, even without starting
                // a player. Invalidate the in-flight ID before a late grant.
                if (link.Start.Negotiating != 0 && link.Avdtp is { } request && link.Start.StartRoute == route)
                    WaitForNewEdgeLocked(link, ch, request);
                if (link.Routes.Source == _localAddress && _localAddress != 0)
                    ch.SendManualRoute(route.Peer);
                goto case SmartRouting.Kind.Takeover;
            case SmartRouting.Kind.Proactive:
            case SmartRouting.Kind.Routed:
            case SmartRouting.Kind.Takeover:
                Log.Info("route", $"Peer ownership notice: {msg.Kind}");
                if (route.OnNotice(msg, CanSwitch(link, route), link.Routes.Source == _localAddress))
                    SendL2capLocked(link, ch.RemoteCid, [4, 0, 4, 0, 9, 0, 6, 0, 0, 0, 0]);
                break;
        }
    }
}
