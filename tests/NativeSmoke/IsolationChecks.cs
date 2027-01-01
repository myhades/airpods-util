using AirPodsUtility.Host.Core;
using AirPodsUtility.Service;
using Kind = AirPodsUtility.Service.SmartRouting.Kind;

internal static class IsolationChecks
{
    internal static async Task RunAsync(CancellationToken ct)
    {
        await BlockedDriverAsync(ct);
        await InvalidatedReadAsync(ct);
        await CancelledWriteAsync(ct);
        await FlappingRendererAsync(ct);
        await VolumeAsync(ct);
        await PrimeAsync(ct);
        await SelectionAsync(ct);
        await AlreadyMigratedAsync(ct);
        Console.WriteLine("Passed coalesced volume writes, standby prime shutdown and unknown selection");
        Console.WriteLine("Passed blocked MMDevice, arbitration during outage, late completion, cancellation and renderer churn");
    }

    private static async Task AlreadyMigratedAsync(CancellationToken ct)
    {
        int writes = 0, primed = 0, media = 0;
        var windows = new WindowsAudio(new(), (_, action) =>
        {
            if (action != 0) Interlocked.Increment(ref writes);
            return 1;
        }, (_, _) => Interlocked.Increment(ref primed));
        using var audio = new AudioTransport(windows);
        bool confirmed = false;
        var done = audio.CompleteTransferAsync(7, 1, true, () => !ct.IsCancellationRequested,
            () => Volatile.Read(ref confirmed), () => Task.FromResult(++media > 0));
        if (done.IsCompleted || media != 0) throw new Exception("Endpoint alone completed media return");
        Volatile.Write(ref confirmed, true);
        if (!await done.WaitAsync(ct) || writes != 0 || primed != 0 || media != 1)
            throw new Exception("Re-selected standby after Windows migrated the stream");
    }

    private static void Arbitrate()
    {
        var route = new AudioRoute((_, _, _) => throw new Exception("Unrequested switch"),
            _ => throw new Exception("Unrequested claim")) { DualHost = true };
        route.ObserveSource(true);
        route.Observe(Convert.FromHexString("040004000E0006050403020102"), out _, out _);
        route.ObserveSource(false);
        route.Observe(Convert.FromHexString("040004000E0066554433221102"), out ulong peer, out bool changed);
        if (!changed || peer != 0x112233445566 || !route.Handoff.ReturnPending || route.LocalSource)
            throw new Exception("Blocked render probe lost source transition");

        var state = new RoutingState(peer);
        state.SetOwnership(true);
        state.BeginSwitch(10000, true);
        if (state.OnRequest(new(Kind.Request, 301, 1), 99999, true, true, false)
            is not { Allow: false, Protected: true }) throw new Exception("Early peer takeover");
        if (state.OnRequest(new(Kind.Request, 301, 2), 100000, true, true, false)
            is not { Allow: true, Release: true }) throw new Exception("Protection did not expire");
        if (state.OnRequest(new(Kind.Request, 301, 2), 100010, true, true, false) != null)
            throw new Exception("Duplicate request handled twice");
        state = new(peer);
        state.SetOwnership(true);
        state.BeginSwitch(10000, true);
        if (state.OnRequest(new(Kind.Request, 501, 3), 10010, true, true, false)
            is not { Allow: true, Release: true }) throw new Exception("Blocked call");
        state = new(peer);
        if (state.OnPlayback(20000, peer) != RoutingState.Action.AskPeer) throw new Exception("Missing request");
        state.ObservePlayback(new(Kind.Playback, 501, Result: 1), 20010);
        if (state.CanStart(new(Kind.Answer, 301, Result: 1), true, 20011) ||
            state.OnPlayback(20012, peer) != RoutingState.Action.WaitForPlayback)
            throw new Exception("Stale reply overrode call");
    }

    private static async Task BlockedDriverAsync(CancellationToken ct)
    {
        int reads = 0, requests = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var endpoints = new PlaybackEndpoints(id =>
        {
            if (id == 2) return true;
            if (Interlocked.Increment(ref reads) != 1) return false;
            started.TrySetResult();
            release.Wait(ct);
            return true;
        }, _ => Interlocked.Increment(ref requests), readTimeoutMs: 120);
        var audio = new WindowsAudio(endpoints, (_, _) => 1);
        var refreshed = endpoints.NextChange;
        try
        {
            var first = endpoints.ReadAsync(1, ct);
            await started.Task.WaitAsync(ct);
            var second = endpoints.ReadAsync(1, ct);
            Arbitrate();
            if (await first != null || await second != null || reads != 1 || refreshed.IsCompleted)
                throw new Exception("Unresponsive endpoint mistaken for a device transition");
            if (!await audio.IsSelectedAsync(2, ct)) throw new Exception("Unrelated pair stalled");
            if (await endpoints.EnsureAsync(1, true, ct, warmMs: 1, retryMs: 1,
                repair: _ => throw new Exception("Spurious repair")) || requests != 0 || reads != 1)
                throw new Exception("Blocked probe caused paging or new workers");
        }
        finally { release.Set(); }
        await refreshed.WaitAsync(ct);
        if (await endpoints.ReadAsync(1, ct) != false || reads != 2)
            throw new Exception("Late success used as live render state");
        var broken = new PlaybackEndpoints(_ => throw new InvalidOperationException(), _ => 0);
        if (await broken.ReadAsync(1, ct) != null) throw new Exception("COM failure treated as unplug");
    }

    private static async Task CancelledWriteAsync(CancellationToken ct)
    {
        int writes = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var audio = new WindowsAudio(new PlaybackEndpoints(_ => true, _ => 0), (_, action) =>
        {
            if (action == 0) return 1;
            Interlocked.Increment(ref writes);
            started.TrySetResult();
            release.Wait(ct);
            return 1;
        });
        var completed = audio.Endpoints.NextChange;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var select = audio.SelectAsync(1, cancel.Token);
            await started.Task.WaitAsync(ct);
            cancel.Cancel();
            try { await select; throw new Exception("Cancelled write reported success"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            if (await audio.RestoreAsync(1) != -1 || writes != 1 || !await audio.IsSelectedAsync(1, ct))
                throw new Exception("Selection blocked reads or replayed a command");
        }
        finally { release.Set(); }
        await completed.WaitAsync(ct);
        if (!await audio.SelectAsync(1, ct) || writes != 2) throw new Exception("Slot not released");
    }

    private static async Task FlappingRendererAsync(CancellationToken ct)
    {
        int reads = 0;
        var endpoints = new PlaybackEndpoints(_ => Interlocked.Increment(ref reads) != 2, _ => 0);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<RenderChange>();
        var render = new RenderMonitor(endpoints, 1);
        var watch = render.RunAsync(() => true, (_, change) =>
        {
            events.Add(change);
            if (change == RenderChange.Available) endpoints.Notify();
            if (change == RenderChange.Recovered) ready.TrySetResult();
        });
        try { await ready.Task.WaitAsync(ct); }
        finally { render.Dispose(); }
        await watch.WaitAsync(ct);
        if (!events.SequenceEqual([RenderChange.Available, RenderChange.Lost, RenderChange.Recovered]) ||
            !render.Active || render.Checking) throw new Exception("Endpoint churn generated a new connection");
    }

    private static async Task VolumeAsync(CancellationToken ct)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var applied = new List<int>();
        var levels = new VolumeWrites((id, value) =>
        {
            if (id == 1)
            {
                started.TrySetResult();
                release.Wait(ct);
                applied.Add(value);
            }
            return (value, true);
        });
        var first = levels.SetAsync(1, 21);
        await started.Task.WaitAsync(ct);
        try
        {
            if (levels.SetAsync(1, 22) != first || levels.SetAsync(1, 23) != first ||
                await levels.SetAsync(2, 45) != (45, true)) throw new Exception("Slider crossed endpoints");
        }
        finally { release.Set(); }
        if (await first != (23, true) || !applied.SequenceEqual([21, 23]))
            throw new Exception("Last slider value dropped");
    }

    private static async Task PrimeAsync(CancellationToken ct)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var windows = new WindowsAudio(new PlaybackEndpoints(_ => true, _ => 0), (_, _) => 2, (_, _) =>
        {
            started.TrySetResult();
            release.Wait(ct);
            return 0;
        });
        var prime = windows.TryPrime(1) ?? throw new Exception("Missing prime");
        try
        {
            await started.Task.WaitAsync(ct);
            if (!windows.IsPriming(1) || windows.IsPriming(2)) throw new Exception("Prime leaked");
            prime.EndIntent();
            if (windows.IsPriming(1)) throw new Exception("Prime impersonates migrated media");
            prime.Dispose();
            if (windows.TryPrime(1) != null || await windows.OutputAsync(2, ct) != 2)
                throw new Exception("A hanging prime must neither duplicate nor block queries");
        }
        finally { prime.Dispose(); release.Set(); }
        while (!prime.Finished) await Task.Delay(1, ct);
    }

    private static async Task SelectionAsync(CancellationToken ct)
    {
        int changes = 0;
        var windows = new WindowsAudio(new PlaybackEndpoints(_ => true, _ => 0), (_, action) =>
        {
            if (action != 0) changes++;
            return -1;
        });
        if (await windows.SelectionAsync(3, ct) != null || changes != 0)
            throw new Exception("Default unavailable treated as a route change");
        var routing = new AudioRouting(windows.IsSelectedAsync);
        var route = new AudioRoute((_, _, _) => ValueTask.FromResult(true),
            _ => ValueTask.FromResult(true)) { DualHost = true };
        route.ObserveSource(true);
        route.Observe(Convert.FromHexString("040004000E0006050403020102"), out _, out _);
        route.ObserveSource(false);
        route.Observe(Convert.FromHexString("040004000E0066554433221102"), out var peer, out _);
        route.ObserveSource(true);
        route.Observe(Convert.FromHexString("040004000E0006050403020102"), out _, out _);
        if (await routing.TakeBackAsync(3, route, peer, true, new(default), () => true, ct)
            || !route.LocalSource || route.TakingBack || !route.Handoff.ReturnPending)
            throw new Exception("Unknown output mutated Bluetooth ownership or consumed the banner");
    }

    private static async Task InvalidatedReadAsync(CancellationToken ct)
    {
        int reads = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var endpoints = new PlaybackEndpoints(_ =>
        {
            if (Interlocked.Increment(ref reads) != 1) return false;
            started.TrySetResult();
            release.Wait(ct);
            return true;
        }, _ => 0);
        var first = endpoints.ReadAsync(1, ct);
        await started.Task.WaitAsync(ct);
        endpoints.Notify();
        var second = endpoints.ReadAsync(1, ct);
        release.Set();
        if (await first != false || await second != false)
            throw new Exception("Stale render snapshot crossed a notification");
    }
}
