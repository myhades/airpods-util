namespace AirPodsUtility.Host.Core;

// One notification source for connect, disconnect and passive observation.
// MMDevice callbacks only wake waiters. Never do COM work in the callback.
internal sealed class PlaybackEndpoints
{
    private readonly record struct Snapshot(Task? Changed, bool? Active);
    private readonly AudioOperation<Snapshot> _snapshots;
    private readonly AudioOperation<int> _requests = new("connect audio", -1);
    private readonly AudioOperation<bool> _diagnostic = new("endpoint diagnostic", false);
    private readonly Func<ulong, bool?> _active;
    private readonly Func<ulong, int> _request;
    private TaskCompletionSource _change = NewSignal();

    private readonly bool _diagnostics;
    internal PlaybackEndpoints() : this(DefaultOutputWatcher.HasActiveRender, Native.apu_bt_connect_audio)
        => _diagnostics = true;

    internal void Diagnose(ulong address, string reason)
    {
        if (!_diagnostics) return;
        long start = Environment.TickCount64;
        _ = _diagnostic.RunAsync(address, () =>
        {
            try
            {
                string state = DefaultOutputWatcher.DescribeRender(address);
                Log.Warn("playback", $"{Mac.Format(address)}: {reason}, render={state}, snapshot={Environment.TickCount64 - start}ms");
            }
            catch (Exception ex) { Log.Warn("playback", $"{reason}: snapshot failed 0x{ex.HResult:X8}"); }
            return true;
        });
    }

    internal PlaybackEndpoints(Func<ulong, bool?> active, Func<ulong, int> request, int readTimeoutMs = 2000)
    {
        _snapshots = new("render snapshot", default, shareReads: true, timeoutMs: readTimeoutMs);
        _active = active;
        _request = request;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task NextChange => Volatile.Read(ref _change).Task;
    internal void Notify() => Interlocked.Exchange(ref _change, NewSignal()).TrySetResult();
    internal async Task<bool?> ReadAsync(ulong address, CancellationToken ct)
    {
        // A shared read may have begun before this caller's notification.
        // Never apply that stale value, even to a newer session at the same address.
        var sample = await _snapshots.RunAsync(address, () => new(NextChange, _active(address)), ct, Notify)
            .ConfigureAwait(false);
        if (sample.Changed?.IsCompleted != true) return sample.Active;
        sample = await _snapshots.RunAsync(address, () => new(NextChange, _active(address)), ct, Notify)
            .ConfigureAwait(false);
        return sample.Changed?.IsCompleted == true ? null : sample.Active;
    }

    internal async Task<bool> WaitAsync(ulong address, bool active, TimeSpan budget, CancellationToken ct) =>
        await ObserveAsync(address, active, budget, ct).ConfigureAwait(false) == active;

    // Keep an unavailable MMDevice snapshot distinct from an unplugged endpoint.
    internal async Task<bool?> ObserveAsync(ulong address, bool active, TimeSpan budget, CancellationToken ct)
    {
        long end = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        while (true)
        {
            // Subscribe before reading to cover an event racing the snapshot.
            Task changed = NextChange;
            bool? snapshot = await ReadAsync(address, ct).ConfigureAwait(false);
            if (snapshot == active) return snapshot;
            if (budget == Timeout.InfiniteTimeSpan)
            {
                await changed.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            long left = end - Environment.TickCount64;
            if (left <= 0) return snapshot;
            try { await changed.WaitAsync(TimeSpan.FromMilliseconds(left), ct).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                // One final check covers a missed notification without idle polling.
                return await ReadAsync(address, ct).ConfigureAwait(false);
            }
        }
    }

    // Shares the driver slot with explicit Connect. No route selection,
    // playback, retry, repair or assumption of success from KsProperty.
    internal Task<int> PrepareAsync(ulong address, Func<bool> current) =>
        _requests.RunAsync(address, () =>
        {
            if (!current()) return -1;
            int hr = _request(address);
            Log.Info("playback", $"{Mac.Format(address)}: prepare profiles hr=0x{hr:X8}");
            return hr;
        }, default, Notify);

    // A new playback edge after a handoff allows one request. ACL and AAP can both be live
    // while the render endpoint is unplugged, including after a local Disconnect.
    internal async Task<bool> EnsureAsync(ulong address, bool linked, CancellationToken ct,
        int warmMs = 2000, int coldMs = 6000, int retryMs = 7000, bool once = false,
        Func<CancellationToken, Task>? repair = null, int settleMs = 800, Task<bool>? preparation = null)
    {
        // A silent request can still be inside the driver. Join its result
        // before taking the write slot. Only the promoted caller owns the deadline.
        if (preparation != null && await preparation.WaitAsync(ct).ConfigureAwait(false))
        {
            Log.Info("playback", $"{Mac.Format(address)}: joining accepted preconnection");
            return await WaitAsync(address, true, ct.CanBeCanceled ? Timeout.InfiniteTimeSpan :
                TimeSpan.FromMilliseconds(coldMs), ct).ConfigureAwait(false);
        }
        long start = Environment.TickCount64;
        bool accepted = linked && !once && repair != null;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            bool? before = await ReadAsync(address, ct).ConfigureAwait(false);
            if (before == true) return true;
            // Unknown from a blocked driver is not evidence that A2DP needs
            // connecting. Do not start a second request or a repair against it.
            if ((before == null && _snapshots.Busy(address)) || _requests.Busy(address)) return false;
            accepted &= before == false;
            int current = attempt;
            long sent = Environment.TickCount64;
            int hr = await _requests.RunAsync(address, () =>
            {
                int status = _request(address);
                Log.Info("playback", $"{Mac.Format(address)}: audio request {current}, linkUp={linked}, hr=0x{status:X8}, " +
                    $"duration={Environment.TickCount64 - sent}ms, late={ct.IsCancellationRequested}");
                return status;
            }, ct, Notify).ConfigureAwait(false);
            accepted &= hr == 0;
            if (attempt == 2 && accepted)
            {
                if (await WaitAsync(address, true, TimeSpan.FromMilliseconds(settleMs), ct).ConfigureAwait(false)) return true;
                if (await ReadAsync(address, ct).ConfigureAwait(false) == false)
                    await repair!(ct).ConfigureAwait(false);
            }
            // A single standby request follows the caller's renewable deadline.
            if (once && ct.CanBeCanceled)
            {
                while (!await WaitAsync(address, true, TimeSpan.FromMilliseconds(warmMs), ct).ConfigureAwait(false))
                    ct.ThrowIfCancellationRequested();
                return true;
            }
            int ms = attempt == 2 ? retryMs : linked ? warmMs : coldMs;
            if (await WaitAsync(address, true, TimeSpan.FromMilliseconds(ms), ct).ConfigureAwait(false))
            {
                Log.Info("playback", $"{Mac.Format(address)}: render active after {Environment.TickCount64 - start} ms");
                return true;
            }
            Diagnose(address, $"request {attempt} expired after {Environment.TickCount64 - start}ms");
            if (once) return false;
        }
        Log.Warn("playback", $"{Mac.Format(address)}: render not active after 2 requests");
        return false;
    }
}
