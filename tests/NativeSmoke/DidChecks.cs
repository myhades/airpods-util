using AirPodsUtility.Service;
using System.Buffers.Binary;

internal static class DidChecks
{
    private static void CheckRouting()
    {
        if (!AirPodsUtility.Host.Core.Aap.SmartRoutingMode(true).AsSpan().SequenceEqual(Convert.FromHexString("0400040009002002000000")) ||
            AirPodsUtility.Host.Core.Aap.SmartRoutingMode(false)[7] != 1 ||
            !AirPodsUtility.Host.Core.Aap.RoutingScore(2, true).AsSpan().SequenceEqual(Convert.FromHexString("040004004400040002000308")) ||
            AirPodsUtility.Host.Core.Aap.RoutingScore(6, true)[11] != 8) throw new Exception("SRDisable mode and score");
        if (!AirPodsUtility.Host.Core.Aap.RoutingScore(2).AsSpan().SequenceEqual(Convert.FromHexString("040004004400040002000302")) ||
            AirPodsUtility.Host.Core.Aap.RoutingScore(6)[11] != 6 ||
            !AirPodsUtility.Host.Core.Aap.NowPlaying(true, 0x6B34E00A).AsSpan().SequenceEqual(Convert.FromHexString("0400040044000E000300010100000AE0346B00000000")) ||
            AirPodsUtility.Host.Core.Aap.NowPlaying(false, 0)[10] != 2)
            throw new InvalidOperationException("Host priority and playback updates");
        const ulong pc = 0x010203040506, mac = 0x112233445566;
        byte[] report = Convert.FromHexString("040004002E0001020201020304050602001122334455660216");
        if (SmartRouting.OtherHost(report, pc) != mac || SmartRouting.OtherHost(report, mac) != pc ||
            SmartRouting.OtherHost(report, 0x1234) != 0) throw new InvalidOperationException("Host selection");
        for (int i = 0; i < report.Length; ++i)
            if (SmartRouting.OtherHost(report.AsSpan(0, i), pc) != 0) throw new InvalidOperationException("Short host list");
        report[15] = 1;
        if (SmartRouting.OtherHost(report, pc) != 0) throw new InvalidOperationException("Pending host");
        // Anonymized Pro 3 reports during an iPhone / Mac / Windows slot change.
        const ulong phone = 0x212223242526;
        byte[] table = Convert.FromHexString("040004002E00010203212223242526021311223344556600050102030405060100");
        if (SmartRouting.OtherHost(table, pc) != 0) throw new InvalidOperationException("Windows joining");
        table[31] = 2;
        if (SmartRouting.OtherHost(table, pc) != phone || SmartRouting.OtherHost(table, phone) != pc ||
            SmartRouting.OtherHost(table, mac) != 0) throw new InvalidOperationException("Inactive third host");
        for (int i = 0; i < table.Length; ++i)
            if (SmartRouting.OtherHost(table.AsSpan(0, i), pc) != 0) throw new InvalidOperationException("Short table");
        table[23] = 2;
        if (SmartRouting.OtherHost(table, pc) != 0) throw new InvalidOperationException("Ambiguous hosts");
        table[15] = 0;
        if (SmartRouting.OtherHost(table, pc) != mac) throw new InvalidOperationException("New peer");
        table[31] = 0;
        if (SmartRouting.OtherHost(table, pc) != 0) throw new InvalidOperationException("Windows evicted");
        var handoff = new AirPodsUtility.Host.Core.Handoff();
        report[15] = 2;
        handoff.Observe(report, false, true, 0);
        var peerAudio = Convert.FromHexString("040004000E0066554433221102");
        if (handoff.Observe(peerAudio, false, true, 10) != 0) throw new InvalidOperationException("Initial peer");
        if (!handoff.ConsumeReturn() || handoff.ConsumeReturn()) throw new Exception("Duplicate Connected on playback");
        handoff.Observe(Convert.FromHexString("040004000E0006050403020102"), true, true, 20);
        handoff.Observe(Convert.FromHexString("040004000E0000000000000000"), false, true, 30);
        if (handoff.Observe(peerAudio, false, true, 40) != mac || handoff.Remote != mac ||
            handoff.Observe(peerAudio, false, true, 50) != 0) throw new InvalidOperationException("Source change");
        if (!handoff.RemotePlaying) throw new InvalidOperationException("Remote playback missing");
        handoff.Observe(Convert.FromHexString("040004000E0000000000000000"), false, true, 51);
        if (handoff.RemotePlaying || handoff.Remote != mac)
            throw new InvalidOperationException("Idle display and switch-back target differ");
        if (!handoff.ConsumeReturn() || handoff.ConsumeReturn()) throw new Exception("Idle Toggle must notify once");
        handoff.Observe(Convert.FromHexString("040004000E0006050403020102"), true, true, 52);
        if (handoff.RemotePlaying || handoff.Remote != 0 ||
            handoff.Observe(peerAudio, false, true, 53) != mac || !handoff.RemotePlaying)
            throw new InvalidOperationException("Second handoff");
        table[15] = 2;
        handoff.Observe(table, false, false, 60);
        if (handoff.Replacement(100) != phone || handoff.Replacement(6060) != 0)
            throw new InvalidOperationException("Stale third host");
        table[31] = 2;
        table.AsSpan(17, 6).CopyTo(table.AsSpan(9));
        if (SmartRouting.OtherHost(table, pc) != 0) throw new InvalidOperationException("Duplicate host");
        // The last table can show Windows as both owner and last player even
        // while a replacement host is already connecting.
        var move = new AirPodsUtility.Host.Core.Handoff();
        move.Observe(report, false, true, 0);
        move.Observe(Convert.FromHexString("040004000E0006050403020102"), true, true, 1);
        var third = Convert.FromHexString("040004002E00010003112233445566001101020304050602072122232425260100");
        move.Observe(third, true, false, 2);
        if (move.InterruptedBy(3) != phone || move.InterruptedBy(6002) != 0 || move.Remote != 0)
            throw new InvalidOperationException("Third host inference");
        // Four entries on the wire, only two connected. The idle tablet
        // can appear last and must never become the replacement target.
        byte[] history = [..report, 0x31,0x32,0x33,0x34,0x35,0x36,0,1, 0x21,0x22,0x23,0x24,0x25,0x26,0,1];
        history[8] = 4;
        if (SmartRouting.OtherHost(history, pc) != mac) throw new InvalidOperationException("Four-entry dual");
        byte[] longer = [..history, 0x41,0x42,0x43,0x44,0x45,0x46,0,1];
        longer[8] = 5;
        if (SmartRouting.OtherHost(longer, pc) != mac || SmartRouting.OtherHost(longer.AsSpan(0, longer.Length - 1), pc) != 0)
            throw new InvalidOperationException("Offline history length");
        move.Observe(history, true, true, 3);
        byte[] transfer = [..third, 0x31,0x32,0x33,0x34,0x35,0x36,0,1];
        transfer[8] = 4;
        move.Observe(transfer, true, false, 4);
        if (move.InterruptedBy(5) != phone) throw new InvalidOperationException("Idle tablet replaced joining phone");
        transfer[39] = 1;
        move.Observe(transfer, true, false, 6);
        if (move.Replacement(7) != 0) throw new InvalidOperationException("Two joining devices");
        third[15] = 2;
        move.Observe(third, true, false, 4);
        if (move.InterruptedBy(5) != 0) throw new InvalidOperationException("Idle third host");
        third[15] = third[31] = 0;
        move.Observe(third, true, false, 6);
        if (move.InterruptedBy(7) != 0) throw new InvalidOperationException("Absent replacement");
        third[31] = 1;
        move.Observe(third, true, false, 8);
        move.Observe(third.AsSpan(0, 29), true, false, 9);
        if (move.InterruptedBy(10) != 0) throw new InvalidOperationException("Invalid host table");
        move.Observe(report, true, true, 11);
        if (move.Manual(phone) || move.Manual(pc) || !move.Manual(mac) || move.Manual(mac) ||
            move.Remote != mac || move.RemotePlaying || move.Observe(peerAudio, false, true, 12) != 0)
            throw new InvalidOperationException("Manual output selection before playback");
        var joining = SmartRouting.ReadHosts(Convert.FromHexString(
            "040004002E00010203212223242526000101020304050602071122334455660100"), pc);
        if (!joining.Third || joining.Peer != 0 || joining.LocalState != 2 || joining.LocalFlags != 7 ||
            SmartRouting.LossMarker(0x14, false, joining.Third, joining.LocalState == 0) != 2 ||
            SmartRouting.LossMarker(0x14, true, false, false) != 2 ||
            SmartRouting.LossMarker(0x14, false, true, true) != 1 ||
            SmartRouting.LossMarker(0x14, false, false, false) != 0 ||
            SmartRouting.LossMarker(0x16, true, false, false) != 0)
            throw new InvalidOperationException("Standby return scope");
        foreach (byte reason in new byte[] { 0x08, 0x13, 0x14, 0x15, 0x16 })
        foreach (bool swapped in new[] { false, true })
        foreach (bool playing in new[] { false, true })
            if (SmartRouting.LossMarker(reason, !swapped, swapped, false, false, playing, swapped) !=
                (reason == 0x14 && swapped && playing ? 3 : 0))
                throw new InvalidOperationException("Standard must never authorize recovery");
        // Sole Windows owner, two offline records, Mac manually joining.
        var solo = new AirPodsUtility.Host.Core.Handoff();
        solo.Observe(Convert.FromHexString("040004000E0006050403020102"), true, false, 1);
        byte[] sole = Convert.FromHexString("040004002E000102042122232425260001313233343536000111223344556601000102030405060206");
        solo.Observe(sole, true, false, 2);
        if (!SmartRouting.ReadHosts(sole, pc).Incoming || solo.InterruptedBy(558) != mac ||
            solo.InterruptedBy(2002) != 0 || SmartRouting.LossMarker(0x14, false, false, false, true, true, true) != 3 ||
            SmartRouting.LossMarker(0x14, false, false, false, true, true, false) != 0)
            throw new InvalidOperationException("Manual join with a free slot");
        sole[31] = 0;
        solo.Observe(sole, true, false, 4);
        if (SmartRouting.ReadHosts(sole, pc) is { Incoming: true } or { Third: true } || solo.InterruptedBy(6) != 0)
            throw new InvalidOperationException("History is not an incoming source");
        // 14:40:29. Windows was the live source with flag 03. Mac
        // dropped first. iPhone was the sole joining device.
        var replay = new AirPodsUtility.Host.Core.Handoff();
        replay.Observe(report, false, true, 0);
        replay.Observe(Convert.FromHexString("040004000E0006050403020102"), true, true, 1);
        byte[] replacement = Convert.FromHexString("040004002E00010003112233445566001501020304050602032122232425260100");
        replay.Observe(replacement, true, false, 2);
        foreach (bool active in new[] { false, true })
        {
            var marker = SmartRouting.LossMarker(0x14, false, true, false, active, true,
                SmartRouting.ReadHosts(replacement, pc).Incoming);
            var outcome = replay.ClassifyLoss(marker, 874, true, true, true, active);
            if (outcome.Destination != phone || outcome.RecoveryAfter.HasValue != active ||
                replay.ClassifyLoss(marker, 874, false, true, true, active).Destination != 0 ||
                replay.ClassifyLoss(marker, 2002, true, true, true, active).Destination != 0)
                throw new InvalidOperationException("Live source with no LastPlayer flag");
        }
        replacement[24] = 1;
        replay.Observe(replacement, true, false, 3);
        if (replay.InterruptedBy(4) != 0) throw new Exception("Loss without ownership");
        CheckArbitration(pc, mac);
        byte[] swap = SmartRouting.TakeOver(mac);
        if (swap.Length != 112 || !swap.AsSpan().StartsWith(Convert.FromHexString("040004001000665544332211620001E5")) ||
            !swap.AsSpan().EndsWith(Convert.FromHexString("4B72656D6F746573636F7265A5")))
            throw new InvalidOperationException("Takeover frame");
        foreach (byte[] packet in new[] { SmartRouting.Identity(pc, mac, 900, false, 1), SmartRouting.Playback(pc, mac, true),
            SmartRouting.Playback(pc, mac, false) })
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(12)) != packet.Length - 14 ||
                packet.AsSpan().IndexOf("01:02:03:04:05:06"u8) < 0) throw new InvalidOperationException("Device info");
        }
        foreach (bool on in new[] { false, true })
        {
            var data = SmartRouting.Playback(pc, mac, on).AsSpan();
            if (data.IndexOf("hostStreamingState"u8) < 0 || data.IndexOf(on ? "YES"u8 : "NO"u8) < 0 ||
                data.IndexOf("playingApp"u8) < 0) throw new InvalidOperationException("Playback metadata");
        }
        var gate = new PlaybackGate();
        for (int i = 0; i < 10; ++i)
            if (gate.Accept(PlaybackIntent.SystemSound, i * 500)) throw new InvalidOperationException("System alert");
        if (gate.Accept(PlaybackIntent.Application, 5000) || gate.Accept(PlaybackIntent.Idle, 6300) ||
            gate.Accept(PlaybackIntent.Application, 6600) || gate.Accept(PlaybackIntent.Application, 7200) ||
            gate.Accept(PlaybackIntent.Application, 7800) || gate.Accept(PlaybackIntent.Application, 8200) ||
            !gate.Accept(PlaybackIntent.Application, 8600) || !new PlaybackGate().Accept(PlaybackIntent.Media, 1) ||
            !new PlaybackGate().Accept(PlaybackIntent.Fullscreen, 1)) throw new InvalidOperationException("Playback timing");
        var suspended = new PlaybackGate(waitForPause: true);
        if (suspended.Accept(PlaybackIntent.Media, 0) || suspended.Accept(PlaybackIntent.Fullscreen, 100) ||
            suspended.Accept(PlaybackIntent.Application, 200) || suspended.Accept(PlaybackIntent.Idle, 300) ||
            suspended.Accept(PlaybackIntent.SystemSound, 400) || !suspended.Accept(PlaybackIntent.Media, 500))
            throw new InvalidOperationException("Remote suspend requires a new playback edge");
        var game = new PlaybackGate(waitForPause: true);
        for (int i = 0; i < 250; ++i)
        {
            // Foreground changes alone do not constitute a fresh playback edge.
            if (game.Accept(i % 2 == 0 ? PlaybackIntent.Fullscreen : PlaybackIntent.Application, i * 400))
                throw new InvalidOperationException("Continuous game reclaimed a yielded route");
        }
        if (game.Accept(PlaybackIntent.Idle, 100000) || !game.Accept(PlaybackIntent.Fullscreen, 100400))
            throw new InvalidOperationException("Silent game did not rearm on foreground playback");
        var bursts = new PlaybackGate();
        for (int i = 0; i < 30; i++)
            if (bursts.Accept(i % 6 == 5 ? PlaybackIntent.Idle : PlaybackIntent.Application, i * 250))
                throw new InvalidOperationException("Separate alert bursts");
        Console.WriteLine("Passed Smart Routing host validation, wire format, alerts, media and games");
    }

    private static void CheckArbitration(ulong local, ulong peer)
    {
        // AudioArbitration dictionaries from Mac / iPhone exchanges, with synthetic hosts.
        void Check(byte[] frame, SmartRouting.Relay expected, string? captured = null)
        {
            if (captured != null && !frame.AsSpan(15).SequenceEqual(Convert.FromHexString(captured)))
                throw new InvalidOperationException($"Wire mismatch for {expected.Kind}");
            if (SmartRouting.Parse(frame, peer) != default) throw new InvalidOperationException("Accepted TX");
            frame[4] = 0x11;
            if (SmartRouting.Parse(frame, peer) != expected || SmartRouting.Parse(frame, local) != default)
                throw new InvalidOperationException($"Relay mismatch for {expected.Kind}");
            for (int n = 15; n < frame.Length; n++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(12), (ushort)(n - 14));
                if (SmartRouting.Parse(frame.AsSpan(0, n), peer) != default)
                    throw new InvalidOperationException("Truncated relay");
            }
        }
        if (!SmartRouting.AllowIncoming(301, 301) || SmartRouting.AllowIncoming(301, 300) ||
            !SmartRouting.AllowIncoming(100, 300) || SmartRouting.AllowIncoming(501, 301) ||
            SmartRouting.AllowIncoming(100, 100) || SmartRouting.AllowIncoming(301, 999))
            throw new InvalidOperationException("Smart Routing arbitration");
        var member = new RoutingState(peer);
        var host = new LinkRouting();
        var hello = new SmartRouting.Relay(SmartRouting.Kind.Activity, 2, Result: 1);
        if (member.AdmitActivity(hello with { Result = 0 }) ||
            !member.AdmitActivity(hello) || member.AdmitActivity(hello) ||
            !host.ObserveActivity(AirPodsUtility.Host.Core.Aap.RoutingScore(1), 100) ||
            host.ObserveActivity(AirPodsUtility.Host.Core.Aap.RoutingScore(1), 3000) ||
            host.ObserveActivity(AirPodsUtility.Host.Core.Aap.NowPlaying(true, 0), 4000))
            throw new Exception("Activity lifetime");
        Check(host.Identity(local, member, 5100, false), new(SmartRouting.Kind.Activity, 1, IdleSeconds: 5));
        Check(SmartRouting.Identity(local, peer, 0, true, 6), new(SmartRouting.Kind.Activity, 6, Result: 1));
        Check(SmartRouting.Identity(local, peer, 90, true, 1), new(SmartRouting.Kind.Activity, 1, Result: 1, IdleSeconds: 90));
        Check(SmartRouting.Identity(local, peer, 0, true, 7, false), new(SmartRouting.Kind.Activity, 7));
        const uint high = 0x996D0002, low = 0x18A10001;
        Check(SmartRouting.Request(peer, high), new(SmartRouting.Kind.Request, 301, high),
            "E359617564696F526F7574696E6748696A61636B526571756573740151617564696F526F7574696E6753636F7265312D0155617564696F526F7574696E675265717565737449443302006D9900000000");
        Check(SmartRouting.Answer(peer, high, 100, true), new(SmartRouting.Kind.Answer, 100, high, 1),
            "E34B72656D6F746573636F7265306455617564696F526F7574696E675265717565737449443302006D990000000058617564696F526F7574696E6748696A61636B416E7377657209");
        Check(SmartRouting.Answer(peer, low, 301, false), new(SmartRouting.Kind.Answer, 301, low, 3),
            "E34B72656D6F746573636F7265312D0155617564696F526F7574696E67526571756573744944320100A11858617564696F526F7574696E6748696A61636B416E737765720B");
        Check(SmartRouting.Reverse(peer), new(SmartRouting.Kind.Reverse),
            "E35F617564696F526F7574696E675365744F776E657273686970546F46616C73650159617564696F526F7574696E6753686F775265766572736555490146726561736F6E535265766572736542616E6E6572546170706564");
        Check(SmartRouting.TakeOver(peer), new(SmartRouting.Kind.Takeover, 301));
        Check(SmartRouting.TakeOver(peer, 301), new(SmartRouting.Kind.Takeover, 301));
        Check(SmartRouting.Playback(local, peer, true), new(SmartRouting.Kind.Playback, 301, Result: 1));
        Check(SmartRouting.Playback(local, peer, false, mac: true), new(SmartRouting.Kind.Playback, 100, Result: 2));
        var invalid = SmartRouting.TakeOver(peer);
        invalid[4] = 0x11;
        invalid[^1] = 0xB0; // forward reference
        if (SmartRouting.Parse(invalid, peer) != default) throw new InvalidOperationException("Invalid reference");
        Console.WriteLine("Passed captured arbitration dictionaries, host binding, references and truncation");
    }

    private static async Task CheckOpenAsync()
    {
        ChannelOpen pending = new();
        var wait = pending.WaitAsync(TimeSpan.FromMilliseconds(30), default);
        await Task.Delay(70);
        if (wait.IsCompleted) throw new InvalidOperationException("Unsent request timed out");
        pending.MarkSent();
        pending.Completion.SetResult(0);
        if (await wait != 0 || !pending.Sent) throw new InvalidOperationException("Late request");
        ChannelOpen lost = new();
        wait = lost.WaitAsync(TimeSpan.Zero, default);
        lost.Completion.SetResult(1167);
        if (await wait != 1167) throw new InvalidOperationException("Lost before encryption");
        using var gone = new CancellationTokenSource();
        wait = new ChannelOpen().WaitAsync(TimeSpan.Zero, gone.Token);
        gone.Cancel();
        try { await wait; throw new InvalidOperationException("Client exited"); }
        catch (OperationCanceledException) { }
        ChannelOpen sent = new();
        sent.MarkSent();
        try { await sent.WaitAsync(TimeSpan.Zero, default); throw new InvalidOperationException("No response"); }
        catch (TimeoutException) { }
        Console.WriteLine("Passed channel activation, pending ACL loss, client exit and sent timeout");
    }

    private static void CheckRadioStartup()
    {
        const string off = "Observe:112233445566";
        const ulong target = 0x112233445566;
        if (!DeviceIdentity.ProtectStartup(target, "Apple:112233445566", 0) ||
            !DeviceIdentity.ProtectStartup(target, off, 1) || DeviceIdentity.ProtectStartup(target, off, null) ||
            DeviceIdentity.ProtectStartup(target, off, 0) || DeviceIdentity.ProtectStartup(target + 1, off, 1) ||
            DeviceIdentity.ProtectStartup(target, null, 1)) throw new Exception("Startup policy isolation");
        StartupPages manual = new();
        object previous = new(), current = new();
        manual.Scan(true, 0);
        manual.Skip(2, false, false, 300);
        manual.BeginConnect(1, previous);
        manual.Complete(2, 5500, 4);
        if (manual.Skip(1, false, true, 5501) || manual.Skip(1, true, true, 5502) ||
            !manual.Skip(3, false, true, 5503))
            throw new InvalidOperationException("Queued client page must bypass only its own startup guard");
        manual.BeginConnect(1, current);
        manual.EndConnect(1, previous);
        if (manual.Skip(1, false, true, 5504)) throw new InvalidOperationException("Stale pipe close");
        manual.EndConnect(1, current);
        if (!manual.Skip(1, false, true, 5505)) throw new InvalidOperationException("Client exception leaked");
        StartupPages sweep = new();
        if (sweep.Skip(1, false, true, 0)) throw new InvalidOperationException("No startup");
        sweep.Scan(true, 1);
        if (sweep.Skip(2, false, false, 470)) throw new InvalidOperationException("Another headset");
        sweep.Complete(2, 5594);
        if (!sweep.Skip(1, false, true, 5595) || sweep.Skip(3, false, false, 5596))
            throw new InvalidOperationException("Windows page sweep");
        sweep.Complete(3, 10720);
        if (!sweep.Skip(1, true, true, 10721) || sweep.Skip(1, false, true, 10741))
            throw new InvalidOperationException("Name page / manual connection");
        sweep.Scan(true, 11000);
        if (sweep.Skip(1, false, true, 11001)) throw new InvalidOperationException("Scan mode update");
        sweep.Scan(false, 11500);
        sweep.Scan(true, 12000);
        if (!sweep.Skip(1, false, true, 12201) || !sweep.Skip(1, true, true, 12210) ||
            !sweep.Skip(1, false, true, 12220) || sweep.Skip(1, false, true, 15001))
            throw new InvalidOperationException("Repeated startup page after name query");
        sweep.Reset();
        sweep.Scan(true, 13000);
        if (!sweep.Skip(1, false, true, 14867) || sweep.Skip(1, false, true, 16001))
            throw new InvalidOperationException("Delayed first direct page then manual retry");
        sweep.Reset();
        sweep.Scan(true, 0);
        sweep.Scan(true, 2500);
        if (sweep.ShouldObserve(3001) || sweep.Skip(1, false, true, 3001))
            throw new InvalidOperationException("Scan mode update extended startup");
        sweep.Reset();
        sweep.Scan(true, 0);
        if (!sweep.ShouldObserve(3000) || !sweep.Skip(1, false, true, 3000))
            throw new InvalidOperationException("Startup boundary");
        sweep.Reset();
        // 02:32:05: another host's name lookup serialized a repeated audio page.
        foreach (bool suppressed in new[] { false, true })
        foreach (byte status in new byte[] { 0, 4 })
        {
            sweep.Reset();
            sweep.Scan(true, 0);
            if (suppressed) sweep.Skip(1, false, true, 225);
            if (sweep.Skip(2, true, false, 232)) throw new Exception("Blocked unrelated lookup");
            sweep.CompleteName(3, 5320, 4);
            if (sweep.ShouldObserve(5321)) throw new Exception("Wrong name peer");
            sweep.CompleteName(2, 5359, status);
            if (sweep.Skip(1, false, true, 5360) != (suppressed && status == 4) ||
                sweep.Skip(1, false, true, 5380)) throw new Exception("Name timeout sweep");
        }
        sweep.Reset();
        // Boot trace: first unrelated page at +1867 ms, timeout at +6990 ms.
        sweep.Scan(true, 0);
        if (!sweep.ShouldObserve(1867) || sweep.Skip(2, false, false, 1867))
            throw new InvalidOperationException("Late first peer must pass");
        sweep.Complete(2, 6990, 0x04);
        if (!sweep.Skip(1, false, true, 6990) || sweep.Skip(1, false, true, 7011))
            throw new InvalidOperationException("Delayed sweep then manual retry");
        foreach (byte status in new byte[] { 0, 0x04, 0x08 })
        {
            sweep.Reset();
            sweep.Scan(true, 0);
            sweep.Skip(2, false, false, 1867);
            sweep.Complete(2, 6990, status);
            if (sweep.Skip(1, false, true, status == 0x04 ? 7100 : 6990))
                throw new InvalidOperationException("Unrelated late connection");
        }
        sweep.Reset();
        sweep.Scan(true, 15000);
        sweep.End();
        if (sweep.Skip(1, false, true, 15020)) throw new InvalidOperationException("Incoming connection");
        byte[] echo = new byte[46];
        echo[0] = 44; echo[2] = 1; echo[4] = 5; echo[6] = 0x40; echo[10] = 0x19; echo[12] = 0x18;
        if (DeviceIdentity.FastConnectEcho(8, echo) != ((ushort)0x40, 0x180019u) ||
            DeviceIdentity.FastConnectEcho(9, echo) != null) throw new InvalidOperationException("Echo shape");
        var events = new List<string>();
        var monitor = DeviceIdentity.Select(0x112233445566, "Observe:112233445566", events.Add)!;
        monitor.Signal(false, 8, 7, echo);
        monitor.Signal(true, 8, 7, echo);
        monitor.Signal(true, 9, 7, echo);
        if (!events[^1].Contains("requestShape=True validReply=False"))
            throw new InvalidOperationException("Request echoed without negotiation");
        echo[2] = 2;
        monitor.Signal(true, 9, 7, echo.AsSpan(2, 42));
        if (!events[^1].Contains("matched=False")) throw new InvalidOperationException("Consumed probe reused");
        monitor.Signal(false, 9, 8, echo.AsSpan(2, 42));
        if (!events[^1].Contains("matched=False")) throw new InvalidOperationException("Wrong signaling id");
        monitor.Signal(false, 9, 7, echo.AsSpan(2, 42));
        if (!events[^1].Contains("matched=True common=00180019"))
            throw new InvalidOperationException("Crossed IDs lost direction");
        if (DeviceIdentity.FastConnectEcho(9, echo.AsSpan(2, 42)) == null)
            throw new InvalidOperationException("Response");
        for (int i = 0; i < 42; ++i)
            if (DeviceIdentity.FastConnectEcho(9, echo.AsSpan(2, i)) != null || DeviceIdentity.FastConnectEcho(8, echo.AsSpan(0, i)) != null)
                throw new InvalidOperationException("Truncated echo");
        byte[] response = [46, 0, 1, 0, 9, 7, 42, 0, .. echo.AsSpan(2, 42)];
        echo[2] = 1;
        byte[] probe = [50, 0, 1, 0, 8, 7, 46, 0, .. echo];
        for (int split = 4; split <= probe.Length; split++)
        {
            events.Clear();
            monitor.EchoStart(false, probe.AsSpan(0, split));
            for (int i = split; i < probe.Length; i++)
                monitor.EchoContinue(false, probe.AsSpan(i, 1));
            monitor.EchoStart(true, response.AsSpan(0, 16));
            monitor.EchoContinue(true, response.AsSpan(16));
            if (events.Count != 2 || !events[1].Contains("matched=True common=00180019"))
                throw new InvalidOperationException($"Echo split at {split}");
        }
        events.Clear();
        monitor.EchoStart(false, probe.AsSpan(0, 16));
        monitor.EchoStart(false, [0, 0, 0x40, 0]);
        monitor.EchoContinue(false, probe.AsSpan(16));
        if (events.Count != 0) throw new InvalidOperationException("Stale partial Echo");
        // A regular command and echo sharing a signaling PDU.
        monitor.EchoStart(true, [54, 0, 1, 0, 8, 6, 0, 0, .. probe.AsSpan(4)]);
        monitor.EchoStart(false, response);
        if (events.Count != 2 || !events[1].Contains("matched=True"))
            throw new InvalidOperationException("Compound Echo");
        Console.WriteLine("Passed Windows startup page sweep and FastConnect echo observations");
    }

    internal static void Run()
    {
        CheckRouting();
        CheckRadioStartup();
        CheckOpenAsync().GetAwaiter().GetResult();
        const ulong peer = 0x112233445566;
        const string apple = "Apple:112233445566";
        if (DeviceIdentity.ModeFor(peer, apple, false) != "Observe:112233445566" ||
            DeviceIdentity.ModeFor(peer, "Observe:112233445566", true) != apple ||
            DeviceIdentity.ModeFor(peer + 1, apple, false) != null || DeviceIdentity.ModeFor(peer, null, true) != null)
            throw new InvalidOperationException("Seamless mode must only toggle the enrolled pair");
        static DeviceIdentity? Select(string? mode) => DeviceIdentity.Select(peer, mode, _ => { });
        if (Select(null) != null || Select("Apple:*") != null || Select("Apple:112233445567") != null ||
            Select("Unknown:112233445566") != null) throw new InvalidOperationException("DID scope");

        if (Select(apple)?.KeepHandsFreeControl != true ||
            Select("Observe:112233445566")?.KeepHandsFreeControl != false)
            throw new InvalidOperationException("Standby gateway scope");
        foreach (bool outgoing in new[] { false, true })
        {
            var trace = new List<string>();
            var att = DeviceIdentity.Select(peer, apple, trace.Add)!;
            att.Signal(outgoing, 2, 9, [31, 0, 0x41, 0]);
            att.Signal(!outgoing, 3, 9, [0, 0, 0x41, 0, 1, 0, 0, 0]);
            att.Signal(!outgoing, 3, 9, [0x43, 0, 0x41, 0, 0, 0, 0, 0]);
            att.ObserveAtt(outgoing, 0x43, [2, 1, 2]);
            att.ObserveAtt(!outgoing, 0x41, [3, 3, 4]);
            att.Signal(outgoing, 6, 10, [0x43, 0, 0x41, 0]);
            att.ObserveAtt(outgoing, 0x43, [4, 5, 6]);
            if (!trace.Contains("ATT accepted") || trace.Count(t => t.Contains("opcode")) != 2 ||
                !trace[^1].StartsWith("ATT closed")) throw new InvalidOperationException("ATT tracking");
        }
        {
            var trace = new List<string>();
            var observe = DeviceIdentity.Select(peer, "Observe:112233445566", trace.Add)!;
            observe.Signal(false, 2, 1, [1, 0, 0x40, 0]);
            observe.Signal(true, 3, 1, [0x43, 0, 0x40, 0, 0, 0, 0, 0]);
            observe.Request(0x43, [6, 0, 2, 0, 9, 0x35, 3, 0x19, 0x18, 1]);
            observe.Signal(false, 2, 2, [31, 0, 0x41, 0]);
            observe.Signal(true, 3, 3, [0, 0, 0x41, 0, 2, 0, 0, 0]);
            observe.Signal(true, 3, 2, [0, 0, 0x41, 0, 2, 0, 0, 0]);
            observe.ObserveAtt(true, 0x41, [1, 0]);
            if (observe.KeepHandsFreeControl || !trace.Any(t => t.EndsWith("uuid=0x1801")) ||
                trace.Count(t => t == "ATT refused, result 2") != 1 || trace.Any(t => t.Contains("opcode")))
                throw new InvalidOperationException("Passive SDP and ATT observation");
        }
        foreach (bool peerFirst in new[] { true, false })
        {
            var att = new ClassicAtt(0x7F42, 0x0509);
            if (att.Receive([0x1D, 1, 0]) != null || att.ConfigurePeer([1, 2, 47, 0]) ||
                att.ConfigurePeer([1, 2, 48]) || att.ConfigurePeer([4, 9, 3, 0, 0, 0, 0, 0, 0, 0, 0]) ||
                !att.ConfigurePeer([1, 2, 0xA0, 2]) || att.Configured(peerFirst) != null ||
                att.Configured(!peerFirst) is not [16, 1, 0, 255, 255, 0, 40] ||
                att.Configured(peerFirst) != null)
                throw new InvalidOperationException("Classic ATT configuration");
            if (att.Receive([17, 6, 1, 0, 43, 0, 1, 24]) is not [16, 44, 0, 255, 255, 0, 40] ||
                att.Receive([0x1D, 2, 0]) is not [0x1E] ||
                att.Receive([0x52, 1, 0]) != null || att.Receive([18, 1, 0]) is not [1, 18, 0, 0, 6] ||
                att.Receive([16, 1, 0, 255, 255, 0, 40]) is not [1, 16, 1, 0, 10] ||
                att.Receive([17, 6, 44, 0, 87, 0, 1, 24]) is not [16, 88, 0, 255, 255, 0, 40])
                throw new InvalidOperationException("Classic ATT service ranges and response direction");
            if (att.Receive(peerFirst ? [1, 16, 88, 0, 10] : [17, 6, 44, 0, 87, 0, 1, 24]) != null ||
                att.Receive([17, 6, 88, 0, 99, 0, 1, 24]) != null)
                throw new InvalidOperationException("Classic ATT must stop on error or stale range");
            att.Closing = true;
            if (att.Receive([0x1D, 1, 0]) != null) throw new InvalidOperationException("Closed ATT");
        }
        Console.WriteLine("Passed classic ATT negotiation, discovery, malformed ranges and shutdown");
        var battery = new HandsFreeAg();
        if (battery.Feed("AT+IPHONEACCEV=1,1,8"u8, true).Count != 0 || !battery.PendingBattery ||
            battery.Feed("3"u8, true).Count != 0 || !battery.PendingBattery ||
            battery.Feed("\r"u8, true).Count != 1 || battery.PendingBattery ||
            battery.Feed("\r"u8, true).Count != 0) throw new InvalidOperationException("Split battery report");
        foreach (string partial in new[] { "AT+IPHONEACCEV=1,1,", "AT+IPHONEACCEV=1,1,101", "AT+IPHONEACCEV=1,2,45", "AT+BAC=1,2" })
        {
            var parser = new HandsFreeAg();
            parser.Feed(System.Text.Encoding.ASCII.GetBytes(partial), true);
            if (parser.PendingBattery) throw new InvalidOperationException("Premature AT reply");
        }
        var ag = new HandsFreeAg();
        if (ag.Feed("AT+BR"u8, true).Count != 0) throw new InvalidOperationException("Partial AT command");
        var exchange = ag.Feed("SF=1024\rAT+BAC=1,2\rAT+CIND=?\rAT+CIND?\rAT+CMER=3,0,0,1\r"u8, true);
        if (!ag.Connected || exchange.Count != 5 || exchange[^1].Event != AgEvent.Connected ||
            exchange.Any(r => !r.Reply.AsSpan().EndsWith("OK\r\n"u8)) || ag.Codec != 0)
            throw new InvalidOperationException("Control connection negotiation");
        var audio = ag.Feed("AT+BCC\rAT+BCS=2\rAT+BVRA=1\r"u8, true);
        if (audio.Count != 3 || audio.Any(r => !r.Reply.AsSpan().EndsWith("ERROR\r\n"u8)) ||
            ag.Codec != 0 || !ag.Connected) throw new InvalidOperationException("Audio on standby");
        ag.SelectCodec(2);
        if (ag.Feed("AT+BCS=2\r"u8).Single().Event != AgEvent.CodecConfirmed)
            throw new InvalidOperationException("HD Voice selection");
        Console.WriteLine("Passed standby HFP negotiation, peer isolation and audio separation");

        // Windows local SDP Device ID record, wrapped as a ServiceSearchAttributeResponse.
        byte[] source = Convert.FromHexString("071234009C0099359735950900000A000100000900013503191200090004350D350619010009000135031900010900053503191002090006350909656E09006A09010009010025184465766963652049442053657276696365205265636F726409010125184465766963652049442053657276696365205265636F7264090200090103090201090006090202090001090203090A00090204280109020509000100");
        byte[] query = Convert.FromHexString("061234000F3503191200FFFF");
        int vendor = source.AsSpan().IndexOf(Convert.FromHexString("090201090006")) + 5;
        static DeviceIdentity Open(string mode)
        {
            var trial = Select(mode)!;
            trial.Signal(false, 2, 9, [1, 0, 0x43, 0]);
            trial.Signal(true, 3, 9, [0x44, 0, 0x43, 0, 0, 0, 0, 0]);
            return trial;
        }
        void Check(DeviceIdentity trial, byte[] input, int change = -1, ushort cid = 0x43)
        {
            var copy = input.ToArray();
            trial.Response(cid, copy);
            var expected = input.ToArray();
            if (change >= 0) expected[change] = 0x4C;
            if (!copy.SequenceEqual(expected)) throw new InvalidOperationException("Unexpected SDP bytes");
        }
        var watch = Open("Observe:112233445566");
        watch.Request(0x44, query);
        Check(watch, source);
        var test = Open(apple);
        Check(test, source);
        test.Request(0x44, query);
        Check(test, source, cid: 0x45);
        var wrong = source.ToArray();
        wrong[2]++;
        Check(test, wrong);
        Check(test, source, vendor);
        Check(test, source);
        foreach (int i in new[] { 0, 4, 6, 8, 10, 24, vendor, source.Length - 2, source.Length - 1 })
        {
            var bad = source.ToArray();
            bad[i]++;
            test.Request(0x44, query);
            Check(test, bad);
        }
        for (int n = 0; n < source.Length; n++)
        {
            test.Request(0x44, query);
            Check(test, source[..n]);
        }
        byte[] single = [5, 0x12, 0x34, 0, 0, 0, 0, .. source[9..]];
        BinaryPrimitives.WriteUInt16BigEndian(single.AsSpan(3), (ushort)(single.Length - 5));
        BinaryPrimitives.WriteUInt16BigEndian(single.AsSpan(5), (ushort)(single.Length - 8));
        test.Request(0x44, [4, 0x12, 0x34, 0, 14, 0, 1, 0, 0]);
        Check(test, single, vendor - 2);
        test.Signal(false, 6, 3, [0x44, 0, 0x43, 0]);
        test.Request(0x44, query);
        Check(test, source);
        Console.WriteLine("Passed per-peer DID observation, exact substitution, transaction binding and malformed records");
    }
}
