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
