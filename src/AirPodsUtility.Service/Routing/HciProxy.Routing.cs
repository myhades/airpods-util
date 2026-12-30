using System.Buffers.Binary;

namespace AirPodsUtility.Service;

internal sealed partial class HciProxy
{
    internal sealed class RoutingState(ulong peer)
    {
        public readonly ulong Peer = peer;
        public bool Call;
        public bool Announced;
        public bool TakeoverPending;
        public long LastSwitch = -2000;
        public bool PeerStreaming, Advertised, Yielding, OwnsAudio;
        public int PeerScore;
        public long PeerUpdated, RequestedAt, ReversedUntil, LastRequestAt;
        public uint LastRequest;
        public bool MacLabel;
    }

    private int _playbackQuery;

    // 6,400 BR/EDR slots = 4 seconds. No keepalive traffic. Only adjust a
    // confirmed dual-host link with the observed default 20 second timeout.
    internal bool CanSetSupervision(Link link)
    {
        lock (_gate)
            return _links.TryGetValue(link.Handle, out var current) && current == link &&
                link.Did?.KeepHandsFreeControl == true && link.Central && link.Encrypted &&
                link.MediaReturn && link.SupervisionSlots == 0x7D00 && link.Routing is { Call: false } &&
                !link.CallAudio && !link.MicStreaming && !link.MicReported && link.Voice == null;
    }

    public void SetMediaReturn(AapChannel ch, bool enabled)
    {
        lock (_gate)
        {
            var link = ch.Link;
            if (link.Aap != ch || !ch.IsOpen || link.Did?.KeepHandsFreeControl != true) return;
            link.MediaReturn = enabled;
            if (enabled) TrySetSupervisionLocked(link);
        }
    }

    private void TrySetSupervisionLocked(Link link)
    {
        if (link.SupervisionRequested || _sendCommand == null || !CanSetSupervision(link)) return;
        link.SupervisionRequested = true;
        byte[] command = [0x37, 0x0C, 4, (byte)link.Handle, (byte)(link.Handle >> 8), 0x00, 0x19];
        _sendCommand(command, link);
        Log.Info("route", "Requested 4 s supervision on the selected dual-host link");
    }

    private void ObserveRoutingLocked(Link link, AapChannel ch, ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 6 || !packet.StartsWith("\x04\0\x04\0"u8)) return;
        ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
        if (opcode == 0x2E)
        {
            var hosts = SmartRouting.ReadHosts(packet, _localAddress);
            link.IncomingUntil = hosts.Incoming ? Environment.TickCount64 + TiPiTable.IncomingMs : 0;
            ulong peer = hosts.Peer;
            long stamp = ((long)packet.Length << 24) | ((long)hosts.LocalState << 16) |
                ((long)hosts.LocalFlags << 8) | hosts.PeerFlags;
            if (stamp != link.LastTiPi)
            {
                link.LastTiPi = stamp;
                Log.Info("route", $"TiPi dual={peer != 0}, third={hosts.Third}, local={hosts.LocalState}/{hosts.LocalFlags:X2}, peerFlags={hosts.PeerFlags:X2}, localAudio={link.MediaSource == _localAddress}");
            }
            if (peer == (link.Routing?.Peer ?? 0))
            {
                if (link.Routing is { } current)
                    SetOwnership(current, (hosts.LocalFlags & 2) != 0);
                if (peer == 0 && !hosts.Third) link.HandoffUntil = 0;
                if (peer == 0 && hosts.Third && hosts.LocalState == 0 && link.HandoffUntil != 0)
                    link.YieldedSlot = true;
                return;
            }
            // The final table before resource loss can still say Windows is connected.
            link.HandoffUntil = peer == 0 && link.Routing is { Call: false } && hosts.Third
                ? Environment.TickCount64 + TiPiTable.SwapMs : 0;
            link.YieldedSlot = link.HandoffUntil != 0 && hosts.LocalState == 0;
            if (link.Did?.KeepHandsFreeControl == true && link.AapDevice)
                ch.SendDualHost(peer != 0);
            // An answer from the previous peer must never start playback
            // against a different host, including during the no-peer gap.
            if (link.Avdtp is { Negotiating: > 0 } pending && pending.StartRoute == link.Routing)
            {
                pending.StartRoute = null;
                pending.Negotiating = 0;
                if (pending.WindowsStreaming && !pending.Streaming) RestartGateLocked(link, ch, pending, true);
            }
            link.Routing = null;
            if (peer == 0 || !link.AapDevice) return;
            var route = link.Routing = new RoutingState(peer)
            {
                MacLabel = link.Did?.MacLabel == true,
                OwnsAudio = (hosts.LocalFlags & 2) != 0,
                Call = link.SourceCall
            };
            bool playing = !route.Call && link.MediaSource != peer &&
                link.Avdtp is { Streaming: true, WindowsStreaming: true };
            Log.Info("route", $"Two connected hosts confirmed. Mac label={route.MacLabel}");
            SendL2capLocked(link, ch.RemoteCid, SmartRouting.Identity(_localAddress, peer, 0, route.MacLabel, playing));
            // Synchronize the score without issuing another ownership claim.
            // A new peer can be a manual route while the old stream drains.
            route.Announced = playing;
            AnnounceLocked(link, route, playing);
            TrySetSupervisionLocked(link);
        }
        else if (opcode == 9 && packet.Length == 11 && packet[6] == 6 && packet[7] <= 1 &&
            link.Routing is { } owner)
        {
            SetOwnership(owner, packet[7] == 1);
        }
        else if (opcode == 0x11 && link.Routing is { } pair && ch.IsOpen)
        {
            OnRelayLocked(link, ch, pair, SmartRouting.Parse(packet, pair.Peer), packet.Length);
        }
        else if (opcode == 0x0E && packet.Length == 13)
        {
            ulong source = ReadAddress(packet[6..]);
            int state = packet[12] & 0x1F;
            // The first source report can precede the peer table after paging.
            if (link.Did?.KeepHandsFreeControl == true)
                ch.SendLocalSource(_localAddress != 0 && source == _localAddress && state == 2);
            link.MediaSource = state == 2 ? source : 0;
            link.SourceCall = state is not (0 or 2);
            if (link.Routing is not { } current) return;
            current.Call = link.SourceCall;
            if (state == 2 && source == current.Peer && current.Announced)
                AnnounceLocked(link, current, false);
        }
    }

    private static void SetOwnership(RoutingState route, bool owned)
    {
        if (owned && !route.OwnsAudio) route.Yielding = false;
        route.OwnsAudio = owned;
    }

    private void AnnounceLocked(Link link, RoutingState route, bool playing)
    {
        if (link.Aap is not { IsOpen: true } ch) return;
        bool changed = route.Announced != playing;
        bool alreadySent = playing && route.Advertised;
        route.Advertised = false;
        route.TakeoverPending = false;
        route.Announced = playing;
        // Change ownership only on an actual local stream transition, never on a new idle connection.
        byte[]? ownership = changed && !route.Yielding ? [4, 0, 4, 0, 9, 0, 6, playing ? (byte)1 : (byte)0, 0, 0, 0] : null;
        route.Yielding = false;
        if (!alreadySent)
            SendL2capLocked(link, ch.RemoteCid, SmartRouting.Playback(_localAddress, route.Peer, playing, route.MacLabel),
                ch.RemoteCid, ownership);
        else if (ownership != null) SendL2capLocked(link, ch.RemoteCid, ownership);
        Log.Info("route", playing ? "Windows playing" : "Windows idle");
    }

    // A render client can remain open while the other host takes the buds.
    // In that case opening a second WASAPI stream generates no new START.
    // Bind the explicit request to the current pair, peer and media channel.
    private static bool CanSwitch(Link link, RoutingState route) =>
        link.Did?.KeepHandsFreeControl == true && link.AapDevice && !route.Call &&
        !link.CallAudio && !link.MicStreaming && !link.MicReported && link.Voice == null &&
        link.VoiceWanted == null && !link.A2dpHeld && link.Decline?.Gateway is { Connected: true };

    public void SwitchBack(AapChannel ch, ulong peer, bool arrow = false)
    {
        lock (_gate)
        {
            var link = ch.Link;
            if (link.Aap != ch || !ch.IsOpen || link.Routing is not { } route || route.Peer != peer ||
                !CanSwitch(link, route) || route.Announced || route.TakeoverPending ||
                link.Avdtp is not { MediaRemote: > 0, SignalRemote: > 0, Seid: > 0, OwnLabel: < 0, Starting: false } a)
            {
                Log.Info("route", "Switch back skipped: route changed, busy or already local");
                return;
            }
            long now = Environment.TickCount64;
            if (now - route.LastSwitch < 1500) return;
            route.LastSwitch = now;
            route.ReversedUntil = 0;
            // Apple starts a long backoff on receipt. Only emit for a real tap in the opt-in trial.
            if (arrow && link.Did?.ReverseBanner == true && link.MediaSource == peer)
            {
                SendL2capLocked(link, ch.RemoteCid, SmartRouting.Reverse(peer));
                Log.Info("route", "Sent ReverseBannerTapped");
            }
            Log.Info("route", $"Switch back: Windows={a.WindowsStreaming}, sink={a.Streaming}, gated={a.Gate != null}, recent media={now - a.LastMediaAt < 500}");
            if (a.Streaming && a.WindowsStreaming)
            {
                // Restart only this A2DP stream. Do not disturb the ACL or HFP.
                a.SwitchAfterSuspend = route;
                SendOwnAvdtpLocked(link, a, AvdtpSuspend);
            }
            else if (!a.Streaming && (a.WindowsStreaming || now - a.LastMediaAt < 500))
            {
                // A remote SUSPEND can race with continued outgoing RTP.
                a.WindowsStreaming = true;
                ReleaseStartLocked(link, a, route);
            }
            else
            {
                // No evidence of a running stream. Allow a short window for
                // the first actual media packet, without inventing playback.
                a.AwaitMedia = route;
            }
        }
    }

    private void EndRouteLocked(Link link, AvdtpState a)
    {
        if (a.Gate != null) Log.Info("route", "Ended without taking audio");
        a.SwitchAfterSuspend = a.AwaitMedia = null;
        a.LastMediaAt = -1000;
        a.Negotiating = 0;
        a.StartRoute = null;
        a.Gate = null;
        a.Starting = false;
        // Even if SUSPEND beat the START acknowledgement, the other host has
        // already seen our takeover. Clear its playback score without claiming ownership.
        if (link.Routing is { } route && (route.Announced || route.TakeoverPending))
            AnnounceLocked(link, route, false);
    }

    // Forwarding the remote suspend can leave the Windows source unable to
    // restart for ~10 s. Acknowledge only a complete, single-SEID request for
    // the negotiated active source. Hold RTP until Windows stops or a new
    // playback edge is observed. Calls, closes and aborts stay transparent.
    private bool ObserveRemoteStreamLocked(Link link, ReadOnlySpan<byte> data, bool complete)
    {
        if (data.Length < 2 || (data[0] & 15) != 0 ||
            (data[1] & 63) is not (AvdtpSuspend or AvdtpClose or 0x0A)) return false;
        var a = link.Avdtp!;
        bool hold = complete && data.Length == 3 && data[1] == AvdtpSuspend &&
            a.LocalSeid is > 0 and < 63 && data[2] == a.LocalSeid << 2 &&
            a.WindowsStreaming && a.Streaming && a.OwnLabel < 0 && !a.Starting &&
            link.Routing is { } route && CanSwitch(link, route) && _send != null &&
            link.Aap is { IsOpen: true } && a.SignalRemote != 0 && a.MediaRemote != 0;
        Log.Info("route", $"Remote AVDTP command={data[1]}, proxy suspend={hold}");
        a.Streaming = false;
        a.WindowsStreaming = hold;
        if (hold)
            SendL2capLocked(link, a.SignalRemote, [(byte)(data[0] | 2), AvdtpSuspend]);
        EndRouteLocked(link, a);
        if (hold) RestartGateLocked(link, link.Aap!, a, true);
        return hold;
    }

    private bool GateStartLocked(Link link, AvdtpState a, byte label)
    {
        if (link.Routing == null || link.Aap is not { IsOpen: true } ch ||
            link.Decline?.Gateway is not { Connected: true } || a.Seid == 0 || a.MediaRemote == 0 ||
            link.CallAudio || link.MicStreaming || link.MicReported || link.Voice != null ||
            a.Streaming || a.OwnLabel >= 0) return false;
        AnswerWindowsLocked(link, a, label, AvdtpStart);
        if (a.Gate == null && a.Negotiating == 0)
        {
            Log.Info("route", "Windows START pending playback classification");
            RestartGateLocked(link, ch, a, false);
        }
        return true;
    }

    private async Task CheckPlaybackAsync(Link link, AapChannel ch, AvdtpState a, PlaybackGate gate)
    {
        int delay = 0;
        while (true)
        {
            int id;
            lock (_gate)
            {
                if (link.Avdtp != a || a.Gate != gate || !_links.TryGetValue(link.Handle, out var current) || current != link)
                    return;
                // A TiPi host swap can leave a transient three-entry table. Keep
                // classifying the same Windows stream across the swap. A host change
                // alone must never release a notification as audible playback.
                if (link.Aap != ch || !ch.IsOpen || link.A2dpHeld)
                {
                    ReleaseStartLocked(link, a, null);
                    return;
                }
                id = a.Query = ++_playbackQuery;
                ch.QueryPlayback(id);
            }
            await Task.Delay(delay = Math.Min(400, delay + 80)).ConfigureAwait(false);
            lock (_gate)
            {
                if (link.Avdtp != a || a.Gate != gate) return;
                if (a.Query != id) continue;
            }
            // Slow media provider or older client. Bound the wait and let audio through.
            await Task.Delay(750).ConfigureAwait(false);
            lock (_gate)
            {
                if (link.Avdtp != a || a.Gate != gate || !_links.TryGetValue(link.Handle, out var current) || current != link)
                    return;
                if (a.Query != id) continue;
                if (link.SourceCall || gate.WaitingForPause && link.Routing != null) continue;
                Log.Warn("route", "Playback query timed out, releasing stream");
                ReleaseStartLocked(link, a, null);
                return;
            }
        }
    }

    public void OnPlaybackReply(AapChannel ch, ReadOnlySpan<byte> message)
    {
        if (message.Length != 6 || message[5] > (byte)PlaybackIntent.Unavailable) return;
        lock (_gate)
        {
            var link = ch.Link;
            if (link.Aap != ch || !ch.IsOpen || link.Avdtp is not { Gate: { } gate } a ||
                a.Query == 0 || a.Query != BinaryPrimitives.ReadInt32LittleEndian(message[1..])) return;
            a.Query = 0;
            var intent = (PlaybackIntent)message[5];
            if (a.PreviousIntent != intent)
            {
                Log.Info("route", $"Playback session: {intent}");
                a.PreviousIntent = intent;
            }
            if (!gate.Accept(intent, Environment.TickCount64) || link.SourceCall || link.CallAudio ||
                link.MicStreaming || link.MicReported || link.Voice != null || link.VoiceWanted != null ||
                link.Routing is { Call: true }) return;
            var route = intent == PlaybackIntent.Unavailable ? null : link.Routing;
            if (route != null && !CanSwitch(link, route)) route = null;
            if (route != null && TryNegotiateLocked(link, ch, a, route)) return;
            ReleaseStartLocked(link, a, route);
        }
    }

    private void ReleaseStartLocked(Link link, AvdtpState a, RoutingState? route, int previousScore = 100)
    {
        a.AwaitMedia = null;
        a.Negotiating = 0;
        a.Gate = null;
        if (!a.WindowsStreaming || link.A2dpHeld || a.OwnLabel >= 0 || a.Streaming) return;
        byte[]? takeover = null;
        if (route != null && link.Aap is { IsOpen: true })
        {
            route.Yielding = false;
            a.StartRoute = route;
            takeover = SmartRouting.TakeOver(route.Peer, previousScore);
            route.TakeoverPending = true;
            Log.Info("route", "Queuing ownership notification and START together");
        }
        a.Starting = true;
        SendOwnAvdtpLocked(link, a, AvdtpStart, takeover);
    }
}
