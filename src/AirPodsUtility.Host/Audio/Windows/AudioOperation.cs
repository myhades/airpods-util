using System.Collections.Concurrent;

namespace AirPodsUtility.Host.Core;

// A driver call cannot be aborted safely. Limit it to one worker per device
// and operation. Cancellation releases the caller, never the native slot.
// Simultaneous reads may share a sample. Commands must never queue up for
// execution against a different endpoint after a hung call returns.
internal sealed class AudioOperation<T>(string name, T unavailable, bool shareReads = false,
    int timeoutMs = 6000)
{
    private readonly ConcurrentDictionary<ulong, Slot> _slots = new();
    private sealed class Slot
    {
        internal Call? Current;
    }

    private sealed class Call
    {
        internal required Task<T> Work;
        internal int Readers;
        internal bool Abandoned;
    }

    internal bool Busy(ulong id)
    {
        if (!_slots.TryGetValue(id, out var slot)) return false;
        lock (slot) return slot.Current is { Work.IsCompleted: false };
    }

    internal async Task<T> RunAsync(ulong address, Func<T> operation, CancellationToken ct = default,
        Action? refresh = null)
    {
        ct.ThrowIfCancellationRequested();
        var slot = _slots.GetOrAdd(address, static _ => new());
        Call call;
        lock (slot)
        {
            if (slot.Current is { Work.IsCompleted: false } running)
            {
                if (!shareReads || running.Abandoned) return unavailable;
                call = running;
            }
            else
            {
                call = slot.Current = new() { Work = Task.Run(() =>
                {
                    if (!shareReads && ct.IsCancellationRequested) return unavailable;
                    try { return operation(); }
                    catch (Exception ex)
                    {
                        Log.Warn("playback", $"{name} failed: 0x{ex.HResult:X8}");
                        return unavailable;
                    }
                }) };
            }
            call.Readers++;
        }
        bool timeout = false;
        try
        {
            T value = await call.Work.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (slot) return call.Abandoned ? unavailable : value;
        }
        catch (TimeoutException)
        {
            timeout = true;
            return unavailable;
        }
        finally
        {
            bool abandoned = false;
            lock (slot)
            {
                call.Readers--;
                // One cancelled waiter must not invalidate another reader.
                // A timed-out driver result is never usable, even by a later waiter.
                if (!call.Abandoned && (timeout || call.Readers == 0 && ct.IsCancellationRequested))
                    abandoned = call.Abandoned = true;
            }
            if (abandoned)
            {
                if (timeout) Log.Warn("playback", $"{Mac.Format(address)}: {name} timed out, awaiting driver completion");
                if (refresh != null) _ = call.Work.ContinueWith(_ => refresh(), TaskScheduler.Default);
            }
        }
    }
}
