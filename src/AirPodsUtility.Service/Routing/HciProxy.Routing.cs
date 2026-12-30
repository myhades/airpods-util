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

    private void EndRouteLocked(Link link, AvdtpState a)
    {
        if (a.Gate != null) Log.Info("route", "Ended without taking audio");
        a.Gate = null;
        a.Starting = false;
        // Even if SUSPEND beat the START acknowledgement, the other host has
        // already seen our takeover. Clear its playback score without claiming ownership.
        if (link.Routing is { } route && (route.Announced || route.TakeoverPending))
            AnnounceLocked(link, route, false);
    }

    private void ObserveRemoteStreamLocked(Link link, ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || (data[0] & 15) != 0 ||
            (data[1] & 63) is not (AvdtpSuspend or AvdtpClose or 0x0A)) return;
        var a = link.Avdtp!;
        a.Streaming = a.WindowsStreaming = false;
        EndRouteLocked(link, a);
    }

    // Acknowledge locally first so the mixer actually starts its sessions. Only a real playback
    // decision releases START to the buds. Never block the radio or poll when no stream is pending.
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
