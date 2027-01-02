using AirPodsUtility;
using AirPodsUtility.Host.Core;
using AirPodsUtility.Service;
using Output = AirPodsUtility.Host.Core.AudioTransport.Output;
using Toggle = AirPodsUtility.Host.Core.AudioRouting.ToggleAction;

internal static class BoundaryChecks
{
    private const ulong Local = 1, Peer = 2, Third = 3;
    private static TiPiTable.Snapshot Hosts(bool owner, ulong peer = Peer) =>
        new(peer, false, 2, owner ? (byte)2 : (byte)0, 0, 0, Local, peer);

    private static void CheckPriorityHandoff()
    {
        if (!SmartRouting.PriorityList(0x010203040506, 0x112233445566).AsSpan()
                .SequenceEqual(Convert.FromHexString("04000400140002060504030201665544332211")))
            throw new Exception("Invalid priority list encoding");

        // Replay the 9B47 tables. A stale primary listed an unrelated offline
        // host, then the original phone joined without its TiPi bit.
        foreach (bool reverse in new[] { false, true })
        foreach (string scenario in new[] { "stale", "transient", "aligned", "other", "third", "expired",
                    "noRole", "noOwner", "call", "newChannel", "notListed", "offline" })
        {
            var link = new LinkRouting();
            byte side = reverse ? (byte)2 : (byte)1;
            byte[]? Observe(long time, params byte[] rows)
            {
                byte[] packet = new byte[9 + rows.Length / 3 * 8];
                packet[0] = packet[2] = 4;
                packet[4] = 46;
                packet[8] = (byte)(rows.Length / 3);
                for (int i = 0; i < packet[8]; i++)
                    rows.AsSpan(i * 3, 3).CopyTo(packet.AsSpan(14 + i * 8));
                var table = TiPiTable.Read(packet);
                var hosts = link.Describe(table, Local, time);
                link.ObserveHosts(hosts, packet.Length, time);
                var frame = link.ObservePriority(table, Local, time);
                link.Bind(hosts, true, time, Local);
                return frame;
            }
            link.ObserveRole([side,0,1,0], 1);
            if (Observe(2, 1,2,7, 2,2,scenario == "notListed" ? (byte)16 : (byte)17) != null ||
                Observe(3, 1,2,7, 2,0,17) != null || Observe(4, 1,2,7, 2,1,1) != null)
                throw new Exception("Priority sent before the primary changed");
            if (scenario != "noRole") link.ObserveRole([(byte)(3-side),0,1,1], 5);
            if (scenario == "newChannel") link.ControlLost();
            if (scenario == "call") link.ObserveSource(Local, 1, 6);
            if (Observe(7, 1,2,7, 3,0,1) != null) throw new Exception("Used offline history");
            if (scenario == "transient" && Observe(7, 1,2,7, 3,1,1) != null)
                throw new Exception("Targeted a different joining host");
            byte[] incoming = scenario switch
            {
                "other" => [1,2,7, 3,1,0],
                "third" => [1,2,7, 3,2,1, 2,1,0],
                "aligned" => [1,2,7, 2,1,1],
                "noOwner" => [1,2,5, 2,1,0],
                "offline" => [1,0,7, 2,1,0],
                _ => [1,2,7, 3,0,1, 2,1,0]
            };
            long at = scenario == "expired" ? 10000 : 8;
            var frame = Observe(at, incoming);
            if ((scenario is "stale" or "transient" ? frame == null || !frame.SequenceEqual(SmartRouting.PriorityList(Local, Peer))
                                      : frame != null) || Observe(at + 1, incoming) != null)
                throw new Exception($"Priority handoff {scenario}, reverse={reverse}");
        }
        Console.WriteLine("Passed primary handoff priority, stale peer and admission exclusions");
    }

    private static void CheckBudReports()
    {
        CheckPriorityHandoff();
        foreach (bool left in new[] { true, false })
        {
            var routing = new LinkRouting();
            routing.ObserveRole([(byte)(left ? 1 : 2), 0, 1, 0], 1);
            routing.Bind(Hosts(false), true, 1, Local);
            routing.ObserveWear([0, 1]);
            if (routing.LossMarker(0x15, true, Local, 2) != 0) throw new Exception("Secondary removal");
            routing.ObserveWear([1, 0]);
            if (routing.LossMarker(0x15, true, Local, 2) != (left ? BudDeparture.Left : BudDeparture.Right))
                throw new Exception("Missing final table");
            routing.ObserveWear([0, 0]);
            byte[] loss = [4,0,4,0,46,0,1,0,2, 0,0,0,0,0,1,0,5, 0,0,0,0,0,2,2,19];
            routing.Bind(routing.Describe(TiPiTable.Read(loss), Local, 2), true, 2, Local);
            if (routing.LossMarker(0x15, false, Local, 3) != (left ? BudDeparture.Left : BudDeparture.Right)
                || routing.LossMarker(0x14, true, Local, 3) != 0)
                throw new Exception("Idle departure marker");
            foreach (string variant in new[] { "swap", "manual", "full", "case", "late" })
            {
                var cycle = new AirPodsUtility.Host.Nearby.CaseCycle();
                cycle.Linked();
                cycle.IdleDeparture(left, 3);
                object? Advert(bool primary, long now, byte stream = 4) =>
                    cycle.Observe(true, false, false, stream, scores: 1,
                        status: new AirPodsUtility.Host.Nearby.Proximity.BudStatus((byte)(primary ? 0x23 : 3)), now: now);
                if (Advert(left, 4) != null) throw new Exception("No role change");
                if (variant == "manual") cycle.ManualDisconnect();
                if (variant == "case") cycle.Observe(false, true, false, 0);
                if (variant == "full") Advert(!left, 10, 8);
                long now = variant == "late" ? 20003 : 1300;
                if ((Advert(!left, now) != null) != (variant == "swap") || Advert(!left, now + 1) != null)
                    throw new Exception($"Silent bud rejoin {variant}");
            }
        }
        byte[] report = [4,0,4,0,46,0,0,0,2, 0,0,0,0,0,1,2,7, 1,2,3,4,5,6,0,3];
        var hosts = TiPiTable.Read(report);
        if (!hosts[0].TiPiState || !hosts[0].Owner || !hosts[0].LastPlayer || hosts[1].Owner)
            throw new Exception("Offline history became a live owner");
        report[16] = 6;
        report[23] = 1;
        if (hosts[0].TiPiState || !hosts[0].Owner)
            throw new Exception("Priority and ownership are independent");

        // The same continuing ACL can lose dual mode and keep its active
        // source. A pending partner is not a new arbitration context.
        var link = new LinkRouting();
        link.Bind(Hosts(true, 0x010203040506), true, 1, Local);
        link.ObserveSource(Local, 2, 2);
        var joining = TiPiTable.Read(report).Describe(Local);
        link.ObserveHosts(joining, report.Length, 3);
        link.Bind(joining, true, 3, Local);
        if (!joining.Incoming || link.Current != null || link.Source != Local)
            throw new Exception("Joining peer changed the continuing source");
        report[23] = TiPiTable.Connected;
        var dual = TiPiTable.Read(report).Describe(Local);
        link.Bind(dual, true, 4, Local);
        if (link.Current is not { OwnsAudio: true } || link.InitialDual)
            throw new Exception("Host rejoin was mistaken for a new local connection");

        byte[] adv = [7,25,1,0x27,0x20,0];
        foreach (byte value in new byte[] { 0x0B, 0x09, 0x23, 0x2B, 0x29, 0x03, 0x4B, 0x6B })
        {
            adv[5] = value;
            if (AirPodsUtility.Host.Nearby.Proximity.IsBudInCase(adv))
                throw new Exception("Bud swap reported as docking");
        }
        foreach (byte value in new byte[] { 0x35, 0x55, 0x15, 0x75, 0x05, 0x11 })
        {
            adv[5] = value;
            if (!AirPodsUtility.Host.Nearby.Proximity.IsBudInCase(adv) ||
                AirPodsUtility.Host.Nearby.Proximity.AreBothInCase(adv) != (value is not (5 or 17)))
                throw new Exception("Docked bud count");
        }
        Console.WriteLine("Passed role changes, device links, activity masks, TiPi rows and proximity status");
    }

    private static void CheckPartnerGap()
    {
        foreach (byte side in new byte[] { 1, 2 })
        foreach (string variant in new[] { "return", "other", "sameSide", "late", "reset" })
        {
            var link = new LinkRouting();
            link.ObserveRole([side, 0, 1, 0], 0);
            link.Bind(Hosts(true), true, 1, Local);
            link.Current!.BeginSwitch(2, true);
            byte[] rows = [4,0,4,0,46,0,1,0,2, 0,0,0,0,0,1,2,7, 0,0,0,0,0,2,0,1];
            void Read(byte[] data, long ms)
            {
                var snapshot = link.Describe(TiPiTable.Read(data), Local, ms);
                link.ObserveHosts(snapshot, data.Length, ms);
                link.Bind(snapshot, true, ms, Local);
            }
            Read(rows, 800);
            byte next = variant == "sameSide" ? side : (byte)(3 - side);
            link.ObserveRole([next, 0, 1, 1], 1700);
            link.ObserveRole([next, 0, 1, 0], 1770);
            if (side == 1)
            {
                byte[] single = rows[..17];
                single[8] = 1;
                single[16] = 6;
                Read(single, 1780);
            }
            if (variant == "reset") link.ControlLost();
            long now = variant == "late" ? 8000 : 2100;
            link.ObserveSource(Local, 2, now);
            rows[23] = 1;
            if (variant == "other") rows[22] = (byte)Third;
            Read(rows, now);
            if (link.Current != null || link.LossMarker(0x14, true, Local, now + 250) !=
                (variant == "return" ? 0 : 3))
                throw new Exception($"Invalid bud return classification {side} {variant}");
            rows[23] = 2;
            Read(rows, now + 300);
            if (variant == "return" && link.Current?.ProtectsReturn(now + 301, 301) != true)
                throw new Exception("Bud swap lost reverse protection");
        }
        foreach (bool owner in new[] { true, false })
        foreach (string scenario in new[] { "rejoin", "other", "ownership", "explicit", "source", "call", "expired" })
        {
            var link = new LinkRouting();
            link.Bind(Hosts(owner), true, 1, Local);
            var pair = link.Current!;
            if (owner) pair.BeginSwitch(2, true);
            else pair.PeerReversed(2);
            byte[] table = [4,0,4,0,46,0,0,0,2, 0,0,0,0,0,1,2, (byte)(owner ? 7 : 5), 0,0,0,0,0,2,0,1];
            table = [.. table, 0,0,0,0,0,4,0,5];
            table[8] = 3;
            void Report(long now) => link.Bind(TiPiTable.Read(table).Describe(Local, link.Partner), true, now, Local);
            Report(3);
            if (link.Current != null) throw new Exception("Retained stale arbitration");
            table[23] = TiPiTable.Joining;
            if (scenario == "other") table[22] = (byte)Third;
            if (scenario == "ownership") table[16] ^= 2;
            Report(4);
            if (scenario == "explicit") link.ObserveOwnership(!owner);
            if (scenario == "source") link.ObserveSource(Third, 2, 5);
            if (scenario == "call") link.ObserveSource(Local, 1, 5);
            link.ObserveSource(0, 0, 6);
            long rejoin = scenario == "expired" ? 90002 : 90001;
            link.Bind(Hosts(owner), true, rejoin, Local);
            var fresh = link.Current!;
            if (fresh == pair || fresh.TakeoverPending || link.InitialDual ||
                (owner ? fresh.ProtectsReturn(rejoin, 301) : fresh.BlocksAutomatic(rejoin)) != (scenario == "rejoin") ||
                fresh.ProtectsReturn(90002, 301) || fresh.BlocksAutomatic(90002))
                throw new Exception($"Invalid reverse protection after {scenario} owner={owner}");
        }
    }

    private static void CheckControl()
    {
        var acl = new BluetoothLink.LinkLifetime { Up = true };
        var firstLink = acl.Link;
        if (!acl.End(firstLink) || acl.Up || acl.End(firstLink)) throw new Exception("Duplicate link loss");
        acl.Up = true;
        if (acl.End(firstLink) || !acl.Up) throw new Exception("Late 1167 retired a new ACL");
        var secondLink = acl.Link;
        acl.Up = false;
        if (acl.End(secondLink)) throw new Exception("HCI loss followed by 1167 notified twice");

        var pc = new LinkRouting { LastConnectedOnly = true };
        if (!pc.AllowsPlayback(Local, 0)) throw new Exception("Single-host playback blocked");
        pc.Bind(Hosts(false), true, 1, Local);
        if (pc.AllowsPlayback(Local, 2)) throw new Exception("Unknown owner assumed local");
        pc.Bind(Hosts(true), true, 3, Local);
        if (!pc.AllowsPlayback(Local, 4)) throw new Exception("Idle local owner blocked");
        pc.ObserveSource(Peer, 2, 5);
        if (pc.AllowsPlayback(Local, 6)) throw new Exception("Stale owner overrode current peer");
        pc.Current!.BeginSwitch(7, false);
        if (!pc.AllowsPlayback(Local, 8)) throw new Exception("Explicit switch blocked");
        pc.Current.Yield();
        if (pc.AllowsPlayback(Local, 9)) throw new Exception("Yield ignored");
        pc.LastConnectedOnly = false;
        if (!pc.AllowsPlayback(Local, 10)) throw new Exception("Automatic policy changed");
        var active = new HostSettings { ReconnectOnPlayback = true };
        if (!active.AllowPlaybackReturn || (active with { LastConnectedOnly = true }).AllowPlaybackReturn)
            throw new Exception("Standby bypassed policy");

        var stream = new AvdtpState
        {
            SignalLocal = 64, SignalRemote = 65, MediaLocal = 66, MediaRemote = 67,
            Seid = 1, LocalSeid = 2, MediaOpenedAt = 9000, LastWindowsLabel = 3, OwnSignal = 0, OwnSent = 0
        };
        stream.WindowsStart();
        if (!stream.WindowsStreaming || stream.Streaming) throw new Exception("Premature sink confirmation");
        var link = new LinkRouting();
        link.Bind(Hosts(true), true, 9000, Local);
        var original = link.Current!;
        original.BeginSwitch(10000, true);
        link.ObserveSource(Local, 2, 10001);
        var transaction = new StreamStart();
        transaction.Classify(false);
        transaction.Query = 12;
        transaction.Negotiate(original, 9);
        if (transaction.Gate != null || transaction.Query != 0 || !transaction.Matches(original, 9))
            throw new Exception("Overlapping playback query and arbitration");
        link.ControlLost();
        if (link.Current != null || link.Source != null || !stream.WindowsStreaming)
            throw new Exception("Control loss changed the transport or retained a source");
        link.Bind(Hosts(true), true, 20000, Local);
        var fresh = link.Current!;
        if (fresh == original || transaction.Matches(fresh, 9) || fresh.TakeoverPending ||
            !fresh.ProtectsReturn(99999, 301) || fresh.ProtectsReturn(100000, 301) || fresh.ProtectsReturn(20001, 501))
            throw new Exception("Session replacement extended a deadline or accepted an old reply");
        transaction.BeginStart(fresh);
        if (!transaction.Starting || transaction.Negotiating != 0 || transaction.Matches(original, 9))
            throw new Exception("Late arbitration grant");
        stream.SinkChanged(true);
        if (!stream.Streaming || !stream.WindowsStreaming || link.Source != null)
            throw new Exception("START inferred ownership");
        transaction.AwaitMedia = transaction.SwitchAfterSuspend = fresh;
        transaction.Reset();
        if (transaction.StartPending || transaction.AwaitMedia != null || transaction.SwitchAfterSuspend != null)
            throw new Exception("Old media channel retained START");
        stream.WindowsStop();
        if (!stream.Streaming || stream.WindowsStreaming) throw new Exception("Lost draining state");
        stream.SinkChanged(false);
        if (stream.Streaming || stream.WindowsStreaming) throw new Exception("Sink did not stop");

        fresh.PeerReversed(50000);
        link.ControlLost();
        link.ObserveSource(Peer, 2, 50001);
        link.Bind(Hosts(false), true, 50002, Local);
        if (!link.Current!.BlocksAutomatic(139999) || link.Current.BlocksAutomatic(140000))
            throw new Exception("Peer reverse not retained with its original deadline");
        foreach (var (peer, source, owner, state) in new[]
        {
            (Third, Local, true, 2), (Peer, Third, true, 2), (Peer, Peer, true, 2),
            (Peer, Local, false, 2), (Peer, Local, true, 1)
        })
        {
            var test = new LinkRouting();
            test.Bind(Hosts(true), true, 1, Local);
            test.Current!.BeginSwitch(2, true);
            test.ControlLost();
            test.ObserveSource(source, state, 3);
            test.Bind(Hosts(owner, peer), true, 4, Local);
            if (test.Current!.ProtectsReturn(5, 301)) throw new Exception("Conflicting protection");
        }
    }

    private static void CheckClient()
    {
        if (AudioTransport.Decode(-1) != Output.Unavailable || AudioTransport.Decode(7) != Output.Unavailable ||
            AudioTransport.Decode(0) != Output.Other || AudioTransport.Decode(1) != Output.Physical ||
            AudioTransport.Decode(2) != Output.Standby) throw new Exception("Output identity");
        if (AudioRouting.DecideToggle(null, true, true, false, true) != Toggle.Unavailable ||
            AudioRouting.DecideToggle(false, true, true, false, true) != Toggle.TakeBack ||
            AudioRouting.DecideToggle(true, false, false, false, false) != Toggle.TakeBack ||
            AudioRouting.DecideToggle(true, true, true, true, true) != Toggle.TakeBack ||
            AudioRouting.DecideToggle(true, true, true, false, true) != Toggle.Disconnect)
            throw new Exception("Toggle used link presence alone");

        static bool Arm(bool seamless = true, bool active = true, bool dual = true,
            EarStatus right = EarStatus.InEar, ulong render = Local) =>
            ActiveReturn.CanArm(seamless, active, dual, EarStatus.InEar, right, Local, render);
        if (!Arm() || Arm(active: false) || Arm(seamless: false) || Arm(dual: false) ||
            Arm(right: EarStatus.OutOfEar) || Arm(render: Peer))
            throw new Exception("Standby escaped the active dual-host pair");
        if (!ActiveReturn.KeepForWear(EarStatus.OutOfEar, EarStatus.InEar) ||
            !ActiveReturn.KeepForWear(EarStatus.InEar, EarStatus.OutOfEar) ||
            ActiveReturn.KeepForWear(EarStatus.InCase, EarStatus.InEar) ||
            ActiveReturn.KeepForWear(EarStatus.OutOfEar, EarStatus.OutOfEar))
            throw new Exception("Standby one-ear lifetime");
        var attempts = new ConnectionAttempts();
        long deadline = ConnectionCoordinator.NewDeadline();
        using var request = attempts.Begin(Local, deadline)!;
        attempts.Renew(Local, deadline + 100);
        if (attempts.Begin(Local, deadline) != null || attempts.Pending.Count != 1 || request.IsCancellationRequested)
            throw new Exception("Duplicate connect");
        attempts.Cancel(Local);
        if (!request.IsCancellationRequested || !attempts.End(Local)) throw new Exception("Cancellation lost");
        using var retry = attempts.Begin(Local, deadline)!;
        attempts.Abort(Local);
        if (!retry.IsCancellationRequested || attempts.End(Local) || ConnectionAttempts.Remaining(0) != 0)
            throw new Exception("Abort classified as manual disconnect");
    }

    internal static async Task RunAsync()
    {
        CheckBudReports();
        CheckPartnerGap();
        CheckControl();
        CheckClient();
        static AudioRoute Route() => new((_, _, _) => new(false), _ => new(false));
        var cycle = new MediaReturnCycle(Local);
        cycle.Prepared();
        cycle.BeginWatch();
        int calls = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Transfer() { calls++; return ready.Task; }
        var route = Route();
        var first = cycle.RestoreAsync(route, Transfer);
        if (cycle.RestoreAsync(route, Transfer) != first || calls != 1) throw new Exception("Duplicate fallback transfer");
        var next = Route();
        var replacement = cycle.RestoreAsync(next, Transfer);
        if (calls != 1 || replacement.IsCompleted) throw new Exception("Two simultaneous endpoint transfers");
        ready.SetResult();
        await Task.WhenAll(first, replacement);
        if (calls != 2) throw new Exception("New AAP session inherited completed restoration");
        cycle.EndWatch();
        cycle.BeginWatch();
        await cycle.RestoreAsync(next, Transfer);
        cycle.Close();
        await cycle.RestoreAsync(Route(), Transfer);
        if (calls != 3) throw new Exception("Restore crossed standby lifetimes");
        Console.WriteLine("Passed control renewal, stream separation, reverse deadlines, Toggle and serialized Active return");
    }
}
