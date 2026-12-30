using AirPodsUtility.Host.Core;
using AirPodsUtility.Host.Ui;

internal static class GuardChecks
{
    private static void CheckRouting()
    {
        var route = new AirPodsUtility.Service.RoutingAnnouncement();
        if (route.Publish(true, initial: true) != (true, false)) throw new Exception("Initial claim");
        route.Yield();
        if (!route.Yielding || !route.Announced || route.Publish(false) != (true, false))
            throw new Exception("Yield sent a second release");
        route.Request();
        route.Start();
        if (!route.TakeoverPending || !route.Advertised || route.Publish(true) != (false, true))
            throw new Exception("Duplicate playback score");
        route.Publish(false);
        route.Start();
        if (route.Publish(true) != (true, true)) throw new Exception("Direct START");
        route.Yield();
        route.OwnershipRestored();
        if (!route.Announced || route.Yielding) throw new Exception("Ownership restoration");
        route.Publish(false);
        route.Request();
        if (route.Publish(false) != (true, false) || route.TakeoverPending) throw new Exception("Late grant");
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
        int play = cycle.Return(MediaReturnCycle.TimeoutMs);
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
        CheckRouting();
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
        var gate = new MediaReturnGate();
        gate.StreamStopped();
        if (gate.Accept(3) || gate.Accept(3, false) || !gate.Confirming || !gate.Accept(3) || gate.Accept(3))
            throw new InvalidOperationException("Cooldown consumed or repeated playback");
        Console.WriteLine("Passed interruption order, late renderer, exact player, 40 loss policies and return cooldown");
    }
}
