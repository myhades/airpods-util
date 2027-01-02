using System.Buffers.Binary;

namespace AirPodsUtility.Service;

internal sealed partial class HciProxy
{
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

    public void SetMediaReturn(AapChannel ch, bool enabled, bool lastOnly)
    {
        lock (_gate)
        {
            var link = ch.Link;
            if (link.Aap != ch || !ch.IsOpen || link.Did?.KeepHandsFreeControl != true) return;
            link.Routes.LastConnectedOnly = lastOnly;
            link.MediaReturn = enabled;
            Log.Info("route", $"Playback policy: lastOnly={lastOnly}, standby={enabled}");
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
        // Observe safety signals even with Seamless Connection off. Only
        // opted-in links may send routing messages or change ownership.
        if (opcode == 0x1D)
        {
            ch.KnownAirPods = RenderRepair.Recognize(packet);
            return;
        }
        bool participate = link.Did?.KeepHandsFreeControl == true;
        if (!participate && opcode is not (0x2E or 0x0E)) return;
        if (opcode == 0x06)
        {
            link.Routes.ObserveWear(packet[6..]);
            return;
        }
        if (opcode == 0x08)
        {
            link.Routes.ObserveRole(packet[6..], Environment.TickCount64);
            return;
        }
        if (opcode == 0x2E)
        {
            var table = TiPiTable.Read(packet);
            if (table.Count == 0 || _localAddress == 0) return;
            long now = Environment.TickCount64;
            var hosts = link.Routes.Describe(table, _localAddress, now);
            ulong peer = hosts.Peer;
            if (link.Routes.ObserveHosts(hosts, packet.Length, now))
                Log.Info("route", $"TiPi dual={peer != 0}, rows={table.Count}, incoming={hosts.Incoming}, third={hosts.Third}, local={hosts.LocalState}/{hosts.LocalFlags:X2}, peerFlags={hosts.PeerFlags:X2}, localAudio={link.Routes.Source == _localAddress}");
            if (!participate || !link.AapDevice) return;
            if (link.Routes.ObservePriority(table, _localAddress, now) is { } priority)
            {
                Log.Info("route", "Restoring the returning peer to the priority list after a primary change");
                SendL2capLocked(link, ch.RemoteCid, priority);
            }
            bool wasOwner = link.Routing?.OwnsAudio == true;
            bool rebound = link.Routes.Bind(hosts, link.Did?.MacLabel == true, now, _localAddress);
            bool ownerNow = link.Routing?.OwnsAudio == true;
            if (rebound || wasOwner != ownerNow) ch.SendDualHost(peer, ownerNow);
            if (!rebound) return;
            // An answer from the previous peer must never start playback
            // against a different host, including during the no-peer gap.
            if (link.Start.Negotiating != 0 && link.Avdtp is { } pending)
            {
                bool newPeer = link.Start.StartRoute?.Peer != peer;
                link.Start.CancelStart();
                if (pending.WindowsStreaming && !pending.Streaming) RestartGateLocked(link, ch, pending, newPeer);
            }
            if (link.Routing is not { } route) return;
            bool playing = !route.Call && link.Routes.Source != peer &&
                link.Avdtp is { Streaming: true, WindowsStreaming: true };
            Log.Info("route", $"Two connected hosts confirmed. Mac label={route.MacLabel}");
            SendL2capLocked(link, ch.RemoteCid, link.Routes.Identity(_localAddress, route, now));
            // Synchronize the score without issuing another ownership claim.
            // A new peer can be a manual route while the old stream drains.
            AnnounceLocked(link, route, playing, initial: true);
            route.BindStart(playing && link.Routes.InitialDual && !link.Routes.LastConnectedOnly);
            if (link.Routes.Source == _localAddress && _localAddress != 0)
                ConfirmBoundStartLocked(link, ch, route, true);
            TrySetSupervisionLocked(link);
        }
        else if (opcode == 9 && packet.Length == 11 && packet[6] == 6 && packet[7] <= 1)
        {
            if (link.Routing is { } owner)
                Log.Info("route", $"Ownership report: local={packet[7] == 1}, previous={owner.OwnsAudio}");
            link.Routes.ObserveOwnership(packet[7] == 1);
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
            if (link.Routing is { } observed)
                Log.Info("route", $"Source report: state={state}, local={source == _localAddress}, peer={source == observed.Peer}, owned={observed.OwnsAudio}, phase={observed.State}");
            link.Routes.ObserveSource(source, state, Environment.TickCount64);
            if (!participate || link.Routing is not { } current) return;
            if (state != 0)
                ConfirmBoundStartLocked(link, ch, current, state == 2 && source == _localAddress && source != 0);
            if (state == 2 && source == current.Peer && !current.TakeoverPending && !current.Switching(Environment.TickCount64))
            {
                current.Yield();
                current.SetOwnership(false);
                if (current.Announced) AnnounceLocked(link, current, false);
            }
        }
    }

    private void ConfirmBoundStartLocked(Link link, AapChannel ch, RoutingState route, bool local)
    {
        if (!route.ConfirmStart(local, CanSwitch(link, route) && !link.Routes.LastConnectedOnly &&
            link.Avdtp is { Streaming: true, WindowsStreaming: true } && !link.Start.StartPending &&
            !route.BlocksAutomatic(Environment.TickCount64))) return;
        Log.Info("route", "Completing pre-control START on confirmed local source");
        SendL2capLocked(link, ch.RemoteCid, [4, 0, 4, 0, 9, 0, 6, 1, 0, 0, 0]);
    }

    private void AnnounceLocked(Link link, RoutingState route, bool playing, bool initial = false, bool windowsPause = false)
    {
        if (link.Aap is not { IsOpen: true } ch) return;
        var (score, claim) = route.Publish(playing, Environment.TickCount64, initial, windowsPause);
        byte[]? ownership = claim ? [4, 0, 4, 0, 9, 0, 6, playing ? (byte)1 : (byte)0, 0, 0, 0] : null;
        if (score)
            SendL2capLocked(link, ch.RemoteCid, SmartRouting.Playback(_localAddress, route.Peer, playing, route.MacLabel),
                ch.RemoteCid, ownership);
        else if (ownership != null) SendL2capLocked(link, ch.RemoteCid, ownership);
        Log.Info("route", playing ? $"Windows playing: initial={initial}, claimed={claim}, owned={route.OwnsAudio}" : $"Windows idle: localSuspend={windowsPause}, release={claim}");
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
                link.Avdtp is not { MediaRemote: > 0, SignalRemote: > 0, Seid: > 0, OwnLabel: < 0 } a || link.Start.Starting)
            {
                Log.Info("route", "Switch back skipped: route changed, busy or already local");
                return;
            }
            long now = Environment.TickCount64;
            if (route.Switching(now)) return;
            bool reverse = arrow && (link.Routes.Source == peer || link.Routes.Source == 0 && !route.OwnsAudio);
            route.BeginSwitch(now, reverse);
            // Only a tap for this peer, including an idle gap after it took ownership.
            if (reverse)
            {
                SendL2capLocked(link, ch.RemoteCid, SmartRouting.Reverse(peer));
                Log.Info("route", "Sent ReverseBannerTapped");
            }
            Log.Info("route", $"Switch back: Windows={a.WindowsStreaming}, sink={a.Streaming}, gated={link.Start.Gate != null}, recent media={now - a.LastMediaAt < 500}");
            if (a.Streaming && a.WindowsStreaming)
            {
                // Restart only this A2DP stream. Do not disturb the ACL or HFP.
                link.Start.SwitchAfterSuspend = route;
                SendOwnAvdtpLocked(link, a, AvdtpSuspend);
            }
            else if (!a.Streaming && (a.WindowsStreaming || now - a.LastMediaAt < 500))
            {
                // A remote SUSPEND can race with continued outgoing RTP.
                a.WindowsStart();
                ReleaseStartLocked(link, a, route);
            }
            else
            {
                // No evidence of a running stream. Allow a short window for
                // the first actual media packet, without inventing playback.
                link.Start.AwaitMedia = route;
            }
        }
    }

    private void EndRouteLocked(Link link, AvdtpState a, bool windowsPause = false)
    {
        if (link.Start.Gate != null) Log.Info("route", "Ended without taking audio");
        link.Start.Reset();
        a.LastMediaAt = -1000;
        // Even if SUSPEND beat the START acknowledgement, the other host has
        // already seen our takeover. Clear its playback score without claiming ownership.
        if (link.Routing is { } route && (route.Announced || route.TakeoverPending))
            AnnounceLocked(link, route, false, windowsPause: windowsPause);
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
            a.WindowsStreaming && a.Streaming && a.OwnLabel < 0 && !link.Start.Starting &&
            link.Routing is { } route && CanSwitch(link, route) && _send != null &&
            link.Aap is { IsOpen: true } && a.SignalRemote != 0 && a.MediaRemote != 0;
        Log.Info("route", $"Remote AVDTP command={data[1]}, proxy suspend={hold}");
        a.StopStream(hold);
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
        if (link.Start.Gate == null && link.Start.Negotiating == 0)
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
                if (link.Avdtp != a || link.Start.Gate != gate || !_links.TryGetValue(link.Handle, out var current) || current != link)
                    return;
                // A TiPi host swap can leave a transient three-entry table. Keep
                // classifying the same Windows stream across the swap. A host change
                // alone must never release a notification as audible playback.
                if (link.Aap != ch && link.Aap is { IsOpen: true } replacement && !link.A2dpHeld)
                {
                    RestartGateLocked(link, replacement, a, gate.WaitingForPause);
                    return;
                }
                if (link.Aap != ch || !ch.IsOpen || link.A2dpHeld)
                {
                    ReleaseStartLocked(link, a, null);
                    return;
                }
                id = link.Start.Query = ++_playbackQuery;
                ch.QueryPlayback(id);
            }
            await Task.Delay(delay = Math.Min(400, delay + 80)).ConfigureAwait(false);
            lock (_gate)
            {
                if (link.Avdtp != a || link.Start.Gate != gate) return;
                if (link.Start.Query != id) continue;
            }
            // Slow media provider or older client. Bound the wait and let audio through.
            await Task.Delay(750).ConfigureAwait(false);
            lock (_gate)
            {
                if (link.Avdtp != a || link.Start.Gate != gate || !_links.TryGetValue(link.Handle, out var current) || current != link)
                    return;
                if (link.Start.Query != id) continue;
                if (link.Aap != ch || link.Routes.Call || gate.WaitingForPause && link.Routing != null) continue;
                if (!link.Routes.AllowsPlayback(_localAddress, Environment.TickCount64)) continue;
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
            if (link.Aap != ch || !ch.IsOpen || link.Avdtp is not { } a || link.Start.Gate is not { } gate ||
                link.Start.Query == 0 || link.Start.Query != BinaryPrimitives.ReadInt32LittleEndian(message[1..])) return;
            link.Start.Query = 0;
            var intent = (PlaybackIntent)message[5];
            if (link.Start.PreviousIntent != intent)
            {
                Log.Info("route", $"Playback session: {intent}");
                link.Start.PreviousIntent = intent;
            }
            if (!gate.Accept(intent, Environment.TickCount64) || link.Routes.Call || link.CallAudio ||
                link.MicStreaming || link.MicReported || link.Voice != null || link.VoiceWanted != null ||
                link.Routing is { Call: true }) return;
            if (!link.Routes.AllowsPlayback(_localAddress, Environment.TickCount64))
            {
                Log.Info("route", "When Last Connected: keeping peer route");
                WaitForNewEdgeLocked(link, ch, a);
                return;
            }
            var route = intent == PlaybackIntent.Unavailable ? null : link.Routing;
            if (route != null && !CanSwitch(link, route)) route = null;
            if (route != null && TryNegotiateLocked(link, ch, a, route)) return;
            ReleaseStartLocked(link, a, route);
        }
    }

    private void ReleaseStartLocked(Link link, AvdtpState a, RoutingState? route, int previousScore = 100)
    {
        link.Start.AwaitMedia = null;
        if (!a.WindowsStreaming || link.A2dpHeld || a.OwnLabel >= 0 || a.Streaming)
        {
            EndRouteLocked(link, a);
            return;
        }
        byte[]? takeover = null;
        if (route != null && link.Aap is { IsOpen: true })
        {
            if (route.Start(Environment.TickCount64, _localAddress != 0 && link.Routes.Source == _localAddress))
                Log.Info("route", "Local route START without a new takeover");
            else
            {
                takeover = SmartRouting.TakeOver(route.Peer, previousScore);
                Log.Info("route", "Queuing ownership notification and START together");
            }
        }
        link.Start.BeginStart(link.Aap is { IsOpen: true } ? route : null);
        SendOwnAvdtpLocked(link, a, AvdtpStart, takeover);
    }
}
