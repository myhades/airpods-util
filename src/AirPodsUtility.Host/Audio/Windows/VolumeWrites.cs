using System.Collections.Concurrent;

namespace AirPodsUtility.Host.Core;

// A slider can outpace endpoint writes. Keep only the last position, and
// discard pending positions if the driver times out or the session changes.
internal sealed class VolumeWrites
{
    private readonly Func<ulong, int, (int? Level, bool Applied)> _apply;
    internal VolumeWrites(Func<ulong, int, (int?, bool)>? apply = null) =>
        _apply = apply ?? ((address, level) => DefaultOutputWatcher.EndpointVolume(address, level));

    private readonly AudioOperation<(int? Level, bool Applied)> _writes = new("set volume", (null, false));
    private readonly ConcurrentDictionary<ulong, Slider> _sliders = new();

    private sealed class Slider
    {
        internal TaskCompletionSource<(int?, bool)>? Pending;
        internal int Level;
    }

    internal Task<(int?, bool)> SetAsync(ulong id, int value)
    {
        var slider = _sliders.GetOrAdd(id, static _ => new());
        lock (slider)
        {
            slider.Level = value;
            if (slider.Pending != null) return slider.Pending.Task;
            var next = slider.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = DrainAsync(id, slider, next, value);
            return next.Task;
        }
    }

    internal void Detach(ulong id)
    {
        if (!_sliders.TryRemove(id, out var slider)) return;
        lock (slider)
        {
            slider.Pending?.TrySetResult((null, false));
            slider.Pending = null;
        }
    }

    private async Task DrainAsync(ulong id, Slider slider, TaskCompletionSource<(int?, bool)> pending, int value)
    {
        while (true)
        {
            var result = await _writes.RunAsync(id, () => _apply(id, value)).ConfigureAwait(false);
            lock (slider)
            {
                if (slider.Pending != pending) return;
                if (slider.Level == value || _writes.Busy(id))
                {
                    slider.Pending = null;
                    pending.TrySetResult(result);
                    return;
                }
                value = slider.Level;
            }
        }
    }
}
