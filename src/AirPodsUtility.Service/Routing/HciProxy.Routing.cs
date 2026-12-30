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
            ulong peer = SmartRouting.OtherHost(packet, _localAddress);
            if (peer == (link.Routing?.Peer ?? 0)) return;
            // A third host can be announced just before the controller drops us.
            link.HandoffUntil = peer == 0 && link.Routing is { Call: false } &&
                packet.Length == 33 && packet[8] == 3 ? Environment.TickCount64 + 6000 : 0;
            link.YieldedSlot = false;
            if (link.HandoffUntil != 0)
                for (int i = 9; i < packet.Length; i += 8)
                    if ((BinaryPrimitives.ReadUInt64BigEndian(packet[i..]) >> 16) == _localAddress && packet[i + 6] == 0)
                        link.YieldedSlot = true;
            if (link.Did?.KeepHandsFreeControl == true && link.AapDevice)
                ch.SendDualHost(peer != 0);
            link.Routing = null;
            if (peer == 0 || !link.AapDevice) return;
            var route = link.Routing = new RoutingState(peer);
            bool playing = link.Avdtp is { Streaming: true, WindowsStreaming: true };
            Log.Info("route", "Two connected hosts confirmed. Sending Windows device information");
            SendL2capLocked(link, ch.RemoteCid, SmartRouting.Identity(_localAddress, peer, 0));
            AnnounceLocked(link, route, playing);
            TrySetSupervisionLocked(link);
        }
        else if (opcode == 0x0E && packet.Length == 13)
        {
            ulong source = ReadAddress(packet[6..]);
            int state = packet[12] & 0x1F;
            // The first source report can precede the peer table after paging.
            if (link.Did?.KeepHandsFreeControl == true)
                ch.SendLocalSource(_localAddress != 0 && source == _localAddress && state == 2);
            if (link.Routing is not { } current) return;
            current.Call = state is not (0 or 2);
            if (state == 2 && source == current.Peer && current.Announced)
                AnnounceLocked(link, current, false);
        }
    }

    private void AnnounceLocked(Link link, RoutingState route, bool playing)
    {
        if (link.Aap is not { IsOpen: true } ch) return;
        bool changed = route.Announced != playing;
        route.TakeoverPending = false;
        route.Announced = playing;
        // Change ownership only on an actual local stream transition, never on a new idle connection.
        byte[]? ownership = changed ? [4, 0, 4, 0, 9, 0, 6, playing ? (byte)1 : (byte)0, 0, 0, 0] : null;
        SendL2capLocked(link, ch.RemoteCid, SmartRouting.Playback(_localAddress, route.Peer, playing),
            ch.RemoteCid, ownership);
        Log.Info("route", playing ? "Windows playing" : "Windows idle");
    }

    // A render client can remain open while the other host takes the buds.
    // In that case opening a second WASAPI stream generates no new START.
    // Bind the explicit request to the current pair, peer and media channel.
    private static bool CanSwitch(Link link, RoutingState route) =>
        link.Did?.KeepHandsFreeControl == true && link.AapDevice && !route.Call &&
        !link.CallAudio && !link.MicStreaming && !link.MicReported && link.Voice == null &&
        link.VoiceWanted == null && !link.A2dpHeld && link.Decline?.Gateway is { Connected: true };

    public void SwitchBack(AapChannel ch, ulong peer)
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
        if (hold)
        {
            a.PreviousIntent = null;
            a.Gate = new PlaybackGate(waitForPause: true);
            _ = CheckPlaybackAsync(link, link.Aap!, a, a.Gate);
        }
        return hold;
    }

    private bool GateStartLocked(Link link, AvdtpState a, byte label)
    {
        if (link.Routing == null || link.Aap is not { IsOpen: true } ch ||
            link.Decline?.Gateway is not { Connected: true } || a.Seid == 0 || a.MediaRemote == 0 ||
            link.CallAudio || link.MicStreaming || link.MicReported || link.Voice != null ||
            a.Streaming || a.OwnLabel >= 0) return false;
        AnswerWindowsLocked(link, a, label, AvdtpStart);
        if (a.Gate == null)
        {
            a.PreviousIntent = null;
            a.Gate = new PlaybackGate();
            Log.Info("route", "Windows START pending playback classification");
            _ = CheckPlaybackAsync(link, ch, a, a.Gate);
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
            if (!gate.Accept(intent, Environment.TickCount64) || link.Routing is { Call: true }) return;
            ReleaseStartLocked(link, a, intent == PlaybackIntent.Unavailable ? null : link.Routing);
        }
    }

    private void ReleaseStartLocked(Link link, AvdtpState a, RoutingState? route)
    {
        a.AwaitMedia = null;
        a.Gate = null;
        if (!a.WindowsStreaming || link.A2dpHeld || a.OwnLabel >= 0 || a.Streaming) return;
        byte[]? takeover = null;
        if (route != null && link.Aap is { IsOpen: true })
        {
            takeover = SmartRouting.TakeOver(route.Peer);
            route.TakeoverPending = true;
            Log.Info("route", "Queuing ownership notification and START together");
        }
        a.Starting = true;
        SendOwnAvdtpLocked(link, a, AvdtpStart, takeover);
    }
}
