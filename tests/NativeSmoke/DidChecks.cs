using AirPodsUtility.Service;
using System.Buffers.Binary;

internal static class DidChecks
{
    private static void CheckRouting()
    {
        if (!AirPodsUtility.Host.Core.Aap.RoutingScore(false).AsSpan().SequenceEqual(Convert.FromHexString("040004004400040002000302")) ||
            AirPodsUtility.Host.Core.Aap.RoutingScore(true)[11] != 6 ||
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
        CheckArbitration(pc, mac);
        byte[] swap = SmartRouting.TakeOver(mac);
        if (swap.Length != 112 || !swap.AsSpan().StartsWith(Convert.FromHexString("040004001000665544332211620001E5")) ||
            !swap.AsSpan().EndsWith(Convert.FromHexString("4B72656D6F746573636F7265A5")))
            throw new InvalidOperationException("Takeover frame");
        foreach (byte[] packet in new[] { SmartRouting.Identity(pc, mac, 900), SmartRouting.Playback(pc, mac, true),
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

    internal static void Run()
    {
        CheckRouting();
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
