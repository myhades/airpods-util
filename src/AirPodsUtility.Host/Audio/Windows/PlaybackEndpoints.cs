using AirPodsUtility.Host.Nearby;

namespace AirPodsUtility.Host.Core;

// One notification source for connect, disconnect and passive observation.
// MMDevice callbacks only wake waiters. Never do COM work in the callback.
internal sealed class PlaybackEndpoints
{
    private readonly Func<ulong, bool?> _active;
    private readonly Func<ulong, int> _request;
    private TaskCompletionSource _change = NewSignal();

    internal PlaybackEndpoints() : this(DefaultOutputWatcher.HasActiveRender, NearbyNative.apu_bt_connect_audio) { }

    internal PlaybackEndpoints(Func<ulong, bool?> active, Func<ulong, int> request)
    {
        _active = active;
        _request = request;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task NextChange => Volatile.Read(ref _change).Task;
    internal void Notify() => Interlocked.Exchange(ref _change, NewSignal()).TrySetResult();
    internal Task<bool?> ReadAsync(ulong address, CancellationToken ct) =>
        Task.Run(() => _active(address), ct).WaitAsync(ct);

    internal async Task<bool> WaitAsync(ulong address, bool active, TimeSpan budget, CancellationToken ct)
    {
        long end = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        while (true)
        {
            // Subscribe before reading to cover an event racing the snapshot.
            Task changed = NextChange;
            if (await ReadAsync(address, ct).ConfigureAwait(false) == active) return true;
            if (budget == Timeout.InfiniteTimeSpan)
            {
                await changed.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            long left = end - Environment.TickCount64;
            if (left <= 0) return false;
            try { await changed.WaitAsync(TimeSpan.FromMilliseconds(left), ct).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                // One final check covers a missed notification without idle polling.
                return await ReadAsync(address, ct).ConfigureAwait(false) == active;
            }
        }
    }

    // A new playback edge after a handoff allows one request. ACL and AAP can both be live
    // while the render endpoint is unplugged, including after a local Disconnect.
    internal async Task<bool> EnsureAsync(ulong address, bool linked, CancellationToken ct,
        int warmMs = 2000, int coldMs = 6000, int retryMs = 7000, bool once = false)
    {
        long start = Environment.TickCount64;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            if (await ReadAsync(address, ct).ConfigureAwait(false) == true) return true;
            int hr = await Task.Run(() => _request(address), ct).WaitAsync(ct).ConfigureAwait(false);
            Log.Info("playback", $"{Mac.Format(address)}: audio request {attempt}, linkUp={linked}, hr=0x{hr:X8}");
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
            if (once) return false;
        }
        Log.Warn("playback", $"{Mac.Format(address)}: render not active after 2 requests");
        return false;
    }
}
