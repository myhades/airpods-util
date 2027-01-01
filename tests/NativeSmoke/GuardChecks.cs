using AirPodsUtility.Host.Core;
using AirPodsUtility.Host.Ui;

internal static class GuardChecks
{
    private static void CheckRouting()
    {
        var route = new AirPodsUtility.Service.RoutingAnnouncement();
        if (route.Publish(true, 0, initial: true) != (true, false)) throw new Exception("Initial claim");
        route.BindStart(true);
        if (!route.ConfirmStart(true, true) || route.ConfirmStart(true, true))
            throw new Exception("Pre-control START must complete once");
        foreach (var reason in new[] { "laterPeer", "owner", "remote", "voice", "stop", "yield" })
        {
            var early = new AirPodsUtility.Service.RoutingAnnouncement();
            early.Publish(true, 0, initial: true);
            early.BindStart(reason != "laterPeer");
            if (reason == "owner") early.SetOwnership(true);
            if (reason == "stop") early.Publish(false, 1, windowsPause: true);
            if (reason == "yield") early.Yield();
            if (early.ConfirmStart(reason != "remote", reason != "voice") || early.ConfirmStart(true, true))
                throw new Exception($"Stale START after {reason}");
        }
        route.Yield();
        if (!route.Yielding || !route.Announced || route.Publish(false, 1) != (true, false))
            throw new Exception("Yield sent a second release");
        route.Request();
        route.Start(2);
        if (!route.TakeoverPending || !route.Advertised || route.Publish(true, 3) != (false, true))
            throw new Exception("Duplicate playback score");
        route.Publish(false, 4);
        route.Start(5);
        if (route.Publish(true, 6) != (true, true)) throw new Exception("Direct START");
        route.Yield();
        route.OwnershipRestored();
        if (!route.Announced || route.Yielding) throw new Exception("Ownership restoration");
        route.Publish(false, 7);
        route.Request();
        if (route.Publish(false, 8) != (true, false) || route.TakeoverPending) throw new Exception("Late grant");

        // A local SUSPEND ends media, not ownership. Replay the five starts
        // after the 14:39 reverse, with no new ownership message in between.
        route.BeginSwitch(10000, true);
        route.SetOwnership(true);
        foreach (long at in new long[] { 13619, 15709, 17362, 20176, 22470 })
        {
            if (!route.Start(at) || route.Publish(true, at + 300) != (true, false) ||
                route.Publish(false, at + 700, windowsPause: true) != (true, false) || route.Announced)
                throw new Exception("Repeated START sent a takeover or relinquished the selected device");
        }
        if (!route.ProtectsReturn(99999, 301) || route.ProtectsReturn(100000, 301) ||
            route.ProtectsReturn(10001, 501)) throw new Exception("Reverse scope or call priority");
        route.Yield();
        route.SetOwnership(false);
        if (route.ProtectsReturn(25000, 301) || route.Start(25000))
            throw new Exception("Peer manual selection must end protection");
        route.Publish(true, 25100);
        route.Publish(false, 25400);
        route.BeginSwitch(30000, false);
        if (route.ProtectsReturn(30001, 301) || route.Start(30100))
            throw new Exception("Toggle is not an arrow");
        route.Publish(true, 30200);
        route.Publish(false, 30300);
        route.BeginSwitch(40000, true);
        if (!route.Start(40010) || !route.Publish(true, 40200).SendOwnership)
            throw new Exception("Reverse already notified peer but still needs a local claim");
        route.SetOwnership(true);
        route.SetOwnership(false);
        if (route.ProtectsReturn(43000, 301)) throw new Exception("Ownership loss kept stale protection");
        route.PeerReversed(50000);
        if (!route.BlocksAutomatic(139999) || route.BlocksAutomatic(140000)) throw new Exception("Peer reverse timer");
        route.BeginSwitch(60000, false);
        if (route.BlocksAutomatic(60001)) throw new Exception("Explicit selection ignored");
        if (AudioRoute.CanNotifyReturn(true, true, false, true) ||
            AudioRoute.CanNotifyReturn(true, false, true, true) ||
            !AudioRoute.CanNotifyReturn(true, true, true, false) ||
            !AudioRoute.CanNotifyReturn(false, true, false, true))
            throw new Exception("Arrow requires the selected output and a local source, Toggle may be idle");
    }

    private static void CheckSourceEvidence()
    {
        static ValueTask<bool> Unexpected() => throw new Exception("Observation issued a command");
        var route = new AudioRoute((_, _, _) => Unexpected(), _ => Unexpected()) { DualHost = true };
        route.BindPeer(0x112233445566, false);
        if (route.SelectionPeer != 0x112233445566 || route.Handoff.RemotePlaying || route.Handoff.Remote != 0 ||
            route.OwnsAudio || route.LocalSource) throw new Exception("Idle peer confused with player");
        if (!route.ObserveSource(true) || route.ObserveSource(true)) throw new Exception("Duplicate source edge");
        route.Observe(Convert.FromHexString("040004000E0006050403020102"), out _, out _);
        route.ObserveSource(false);
        if (!route.Observe(Convert.FromHexString("040004000E0066554433221102"), out var peer, out bool changed)
            || !changed || peer != 0x112233445566 || !route.Handoff.RemotePlaying)
            throw new Exception("Missing remote source");
        route.TakingBack = true;
        route.Observe(Convert.FromHexString("040004000E0066554433221100"), out _, out _);
        route.Observe(Aap.Setting(6, 1), out _, out _);
        if (!route.IdleOwner(peer) || route.LocalSource || route.CanNotifyTakeover ||
            !route.Handoff.ReturnPending) throw new Exception("Idle ownership acknowledged media");
        route.ObserveSource(true);
        route.Observe(Convert.FromHexString("040004000E0006050403020102"), out _, out _);
        route.TakingBack = false;
        if (!route.CanNotifyTakeover || !route.Handoff.ConsumeReturn() || route.Handoff.ConsumeReturn())
            throw new Exception("Expected exactly one connected notification per return");
    }

    // Replay 14:39:32. The peer became the source, then the ACL went
    // down 1193 ms later. A link callback can run before the last AAP frame.
    private static async Task CheckMoveThenLossAsync(CancellationToken ct)
    {
        const ulong buds = 7, peer = 0x112233445566;
        var handoff = new Handoff();
        handoff.Observe(Convert.FromHexString("040004000E0006050403020102"), true, true, 0);
        if (handoff.Observe(Convert.FromHexString("040004000E0066554433221102"), false, true, 5) != peer)
            throw new Exception("Missing original move");
        var loss = handoff.ClassifyLoss(2, 1198, false, true, true, false);
        if (loss.Destination != 0 || loss.RecoveryAfter != null || handoff.ReturnPeer(0) != peer)
            throw new Exception("Lost the first move or started a Standard return");
        using var sessions = new MediaSessions();
        bool playing = true;
        using (var probe = new PlaybackGuard(buds, _ => playing ? 42 : 0, _ => 1, _ => { }))
        {
            await probe.Refresh();
            playing = false;
            await probe.Refresh();
            if (probe.Playing) throw new Exception("Retained player counted as current playback");
        }
        int pauses = 0;
        using var guard = new PlaybackGuard(buds, _ => 99, _ => Interlocked.Increment(ref pauses), _ => { });
        var media = new MediaPlayback(buds, guard, ct);
        await guard.Refresh();
        if (!media.Playing) throw new Exception("Playing group missed on move");
        media.Interrupt(true);
        await guard.Interrupt(Interruption.LinkLost);
        media.Interrupt(false);
        sessions.RememberMove(buds, handoff.ReturnPeer(0), media);
        guard.Dispose();
        if (sessions.TakeDisplaced(buds + 1, peer).Player != null ||
            sessions.TakeDisplaced(buds, peer + 1).Player != null)
            throw new Exception("Unrelated connection acquired the stopped player");
        await sessions.BeginReturn(buds, peer, media, false).FinishAsync(false);
        var original = sessions.TakeDisplaced(buds, peer);
        if (pauses != 1 || original.Player == null || await original.Player != 99 || original.MovedAt == 0 ||
            sessions.TakeDisplaced(buds, peer).Player != null)
            throw new Exception("Move did not retain a single interrupted group");
        handoff.ConsumeReturn();
        if (handoff.ReturnPeer(0) != 0) throw new Exception("Reused a consumed return");
        Console.WriteLine("Passed move before ACL loss, peer isolation and single-use media resume");
    }

    private static void CheckRecovery()
    {
        var cycle = new MediaReturnCycle(7);
        cycle.Prepared();
        int retire = cycle.Retire();
        if (!cycle.BeginWatch()) throw new Exception("Lost during retirement");
        cycle.Arm(retire);
        if (cycle.Promote(0) || cycle.State != MediaReturnCycle.Phase.Watching)
            throw new Exception("Idle watch must not dial");
        if (!cycle.CanWatch(null, false) || !cycle.CanWatch(7, false) ||
            cycle.CanWatch(8, false) || cycle.CanWatch(7, true))
            throw new Exception("Standby must track the returning pair through control attachment");
        int play = cycle.Return(MediaReturnCycle.TimeoutMs);
        if (cycle.CanWatch(7, false)) throw new Exception("Duplicate standby edge while returning");
        cycle.EndWatch();
        if (!cycle.Current(play) || cycle.BeginWatch() || cycle.Deadline != 6000 || cycle.Return(9000) >= 0)
            throw new Exception("Overlapping playback extended deadline");
        if (cycle.Promote(6000) || cycle.Restored(6000)) throw new Exception("Restore at deadline");
        cycle.Pause(play);
        if (cycle.Restored(6001) || !cycle.Result.IsCompletedSuccessfully || cycle.Result.Result)
            throw new Exception("Reconnected after pause won");
        if (cycle.Deadline != 0 || cycle.State != MediaReturnCycle.Phase.Pausing) throw new Exception("Pause");
        cycle.Arm(play);
        if (cycle.Promoted || !cycle.BeginWatch()) throw new Exception("Stale connection");
        int next = cycle.Return(9600);
        cycle.Arm(play);
        if (!cycle.Current(next)) throw new Exception("Stale completion");
        if (!cycle.Promote(9400) || cycle.Deadline != 15400 || cycle.Promote(9500) ||
            cycle.Deadline != 15400 || !cycle.Current(next)) throw new Exception("Manual promotion budget");
        if (!cycle.Restored(15399)) throw new Exception("Restore before deadline");
        cycle.Pause(next);
        if (!cycle.Result.Result || cycle.State == MediaReturnCycle.Phase.Pausing)
            throw new Exception("Late timeout overrode successful return");
        cycle.Close();
        cycle.Arm(next);
        if (cycle.BeginWatch() || cycle.State != MediaReturnCycle.Phase.Closed) throw new Exception("Reopened");
        Console.WriteLine("Passed claim, yield, stale retirement, manual promotion, deadline and cancellation");
    }

    internal static async Task RunAsync(CancellationToken ct)
    {
        await BoundaryChecks.RunAsync();
        CheckRouting();
        await IsolationChecks.RunAsync(ct);
        CheckSourceEvidence();
        await CheckMoveThenLossAsync(ct);
        CheckRecovery();
        foreach (var first in Enum.GetValues<Interruption>())
        {
            int calls = 0;
            var released = new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var guard = new PlaybackGuard(7, id => id == 7 ? 11 : 0, handle =>
            {
                Interlocked.Increment(ref calls);
                return handle == 11 ? 1 : 0;
            }, value => released.TrySetResult(value));
            await guard.Refresh();
            Task<bool> pause = guard.Interrupt(first);
            foreach (var duplicate in Enum.GetValues<Interruption>())
                if (pause != guard.Interrupt(duplicate)) throw new InvalidOperationException("Duplicate pause");
            guard.Dispose();
            if (!await pause || await released.Task.WaitAsync(ct) != 11 || calls != 1)
                throw new InvalidOperationException("Interrupted player lifetime");
        }
        int attempts = 0;
        using (var guard = new PlaybackGuard(1, _ => ++attempts == 1 ? 0 : 17, p => p == 17 ? 1 : 0, _ => { }))
        {
            await guard.Refresh();
            if (!await guard.Interrupt(Interruption.LinkLost) || attempts != 2)
                throw new InvalidOperationException("Renderer was late");
        }
        int unrelated = 0;
        using (var guard = new PlaybackGuard(1, _ => 0, _ => ++unrelated, _ => { }))
        {
            await guard.Refresh();
            if (await guard.Interrupt(Interruption.Disconnect) || unrelated != 0)
                throw new InvalidOperationException("No matching player");
        }
        using (var guard = new PlaybackGuard(1, _ => 7, _ => 1, _ => { }))
        {
            await guard.Refresh();
            await guard.Interrupt(Interruption.LinkLost);
            if (guard.TakeForArrow().Player != null) throw new InvalidOperationException("Plain loss must not resume");
            await guard.Interrupt(Interruption.Handoff);
            var (player, moved) = guard.TakeForArrow();
            if (player == null || await player != 7 || moved == 0 || guard.TakeForArrow().Player != null)
                throw new InvalidOperationException("Resume ownership");
        }
        var handoff = new Handoff();
        handoff.Observe(Convert.FromHexString("040004000E0006050403020102"), true, false, 1);
        handoff.Observe(Convert.FromHexString("040004002E0001020211223344556601000102030405060206"), true, false, 2);
        foreach (byte marker in new byte[] { 0, 1, 2, 3, 255 })
        foreach (bool worn in new[] { false, true })
        foreach (bool active in new[] { false, true })
        foreach (bool ready in new[] { false, true })
        {
            var loss = handoff.ClassifyLoss(marker, 3, true, ready, worn, active);
            bool recovery = active && worn && ready && marker is 1 or 2;
            if (loss.RecoveryAfter.HasValue != recovery ||
                loss.Interrupted != (ready && marker is 1 or 2 or 3) ||
                loss.Destination != (loss.Interrupted ? 0x112233445566UL : 0))
                throw new InvalidOperationException("Destination and recovery are independent");
        }
        // Mac remained the owner, Windows was idle, another device joined.
        handoff.Observe(Convert.FromHexString("040004002E0001020201020304050602051122334455660213"), false, true, 4);
        handoff.Observe(Convert.FromHexString("040004002E00010203112233445566021301020304050600052122232425260100"), false, false, 5);
        var idle = handoff.ClassifyLoss(1, 6, false, true, true, true);
        if (idle.Destination != 0 || idle.Interrupted || idle.RecoveryAfter != 0)
            throw new InvalidOperationException("Idle eviction is not a media handoff");
        var cycle = new MediaReturnCycle(7);
        cycle.Prepared();
        cycle.BeginWatch();
        cycle.Return(9000);
        if (cycle.CanRequest(5999, true, 0) || !cycle.CanRequest(6000, true, 0) ||
            cycle.CanRequest(6001, false, 0) || !cycle.Promote(6001) || !cycle.CanRequest(6002, false, 0))
            throw new InvalidOperationException("Cooldown consumed or repeated playback");
        Console.WriteLine("Passed interruption order, late renderer, exact player, 40 loss policies and return cooldown");
    }
}
