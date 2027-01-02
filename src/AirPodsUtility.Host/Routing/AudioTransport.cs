using AirPodsUtility.Host.Audio;

namespace AirPodsUtility.Host.Core;

// Device-independent render API. This is the only layer where a Windows
// output code becomes a transport decision. A usable endpoint is not a
// source acknowledgement and must never commit a peer transfer.
internal sealed class AudioTransport(WindowsAudio windows) : IDisposable
{
    internal enum Output { Unavailable = -1, Other, Physical, Standby }
    internal enum DisconnectResult { Failed, LinkDown, RenderInactive }

    private DefaultOutputWatcher? _defaults;
    internal RenderMonitor? Monitor { get; private set; }
    internal ulong ReadyAddress => Monitor is { Active: true } render ? render.Address : 0;
    internal bool Checking => Monitor?.Checking == true;

    internal void FollowDefaults(Func<Func<bool>, Task> follow) => _defaults = new(windows, follow);
    internal void CheckDefault() => _defaults?.CheckDefault();
    internal void Observe(ulong id, Func<bool> attached, Action<RenderMonitor, RenderChange> report)
    {
        if (Monitor?.Address == id) return;
        Monitor?.Dispose();
        Monitor = id == 0 ? null : new RenderMonitor(windows.Endpoints, id);
        if (Monitor != null) _ = Monitor.RunAsync(attached, report);
    }

    internal bool IsPriming(ulong id) => windows.IsPriming(id);

    internal async Task<ulong> FindDefaultAsync(IEnumerable<ulong> linked, Func<bool> current)
    {
        foreach (ulong id in linked)
        {
            if (!current()) break;
            int result = await windows.IsDefaultAsync(id).ConfigureAwait(false);
            if (!current()) break;
            if (result > 0) return id;
            if (result < 0) Log.Warn("follow", $"{Mac.Format(id)}: default output check error 0x{result:X8}");
        }
        return 0;
    }

    internal void Detach(ulong id) => windows.Detach(id);
    internal Task<int> PrepareAsync(ulong id, Func<bool> current) => windows.Endpoints.PrepareAsync(id, current);
    internal void Refresh() => windows.Endpoints.Notify();
    internal void Diagnose(ulong id, string reason) => windows.Endpoints.Diagnose(id, reason);
    internal Task<bool> EnsureReadyAsync(ulong id, bool linked, bool once, CancellationToken ct,
        Task<bool>? preparation, Func<CancellationToken, Task<bool>>? verifyControl) =>
        windows.ConnectAsync(id, linked, once, ct, preparation, verifyControl);
    internal async Task<bool> IsReadyAsync(ulong id, CancellationToken ct = default) =>
        await windows.Endpoints.ReadAsync(id, ct).ConfigureAwait(false) == true;
    internal Task<bool> WaitAsync(ulong id, bool active, TimeSpan budget, CancellationToken ct) =>
        windows.Endpoints.WaitAsync(id, active, budget, ct);
    internal Task<bool?> SelectionAsync(ulong id, CancellationToken ct) => windows.SelectionAsync(id, ct);
    internal Task<bool> IsSelectedAsync(ulong id, CancellationToken ct) => windows.IsSelectedAsync(id, ct);
    internal Task<bool> SelectAsync(ulong id, CancellationToken ct) => windows.SelectAsync(id, ct);
    internal Task<int> IsDefaultAsync(ulong id) => windows.IsDefaultAsync(id);
    internal Task<(int? Level, bool Applied)> VolumeAsync(ulong id, int? requested) => windows.VolumeAsync(id, requested);
    internal Task<DisconnectResult> DisconnectAsync(ulong id, Task down, Func<bool> current) =>
        windows.DisconnectAsync(id, down, current);
    internal async Task<Output> OutputAsync(ulong id, CancellationToken ct = default) =>
        Decode(await windows.OutputAsync(id, ct).ConfigureAwait(false));
    internal async Task<bool> ArmStandbyAsync(ulong id, Func<bool> current)
    {
        // Wait for Windows to enumerate the newly created fallback endpoint.
        for (int i = 0; i < 40 && current(); i++)
        {
            await Task.Delay(125);
            if (!current()) return false;
            var route = Decode(await windows.ArmStandbyAsync(id));
            if (route != Output.Unavailable) return route == Output.Physical && current();
        }
        return false;
    }
    internal async Task<bool> SelectStandbyAsync(ulong id, CancellationToken ct) =>
        await windows.SelectStandbyAsync(id, ct).ConfigureAwait(false) == 2;
    internal async Task<bool> RestorePhysicalAsync(ulong id) => await windows.RestoreAsync(id).ConfigureAwait(false) == 1;
    internal static Output Decode(int code) => code is 0 or 1 or 2 ? (Output)code : Output.Unavailable;

    public void Dispose()
    {
        Monitor?.Dispose();
        Monitor = null;
        _defaults?.Dispose();
    }

    // Windows may migrate the player before AAP is ready. Never pull it
    // back to Standby. Only prime when the stream is still on the fallback.
    internal async Task<bool> RestoreAsync(StandbyOutput output, bool returning, Func<bool> current,
        Func<bool> localSource, Func<Task<bool>> hasMedia)
    {
        ulong id = output.Address;
        bool stopped = await output.StopFollowingAsync();
        if (!current()) return false;
        int target = await windows.OutputAsync(id);
        if (target is not (1 or 2) || !current()) return false;
        if (stopped && output.VolumeSynced) await windows.SyncLevelAsync(id);
        if (!current()) return false;
        return await CompleteTransferAsync(id, target, returning, current, localSource, hasMedia);
    }

    internal async Task<bool> CompleteTransferAsync(ulong id, int target, bool returning, Func<bool> current,
        Func<bool> localSource, Func<Task<bool>> hasMedia)
    {
        if (!current()) return false;
        using var prime = returning && target == 2 ? windows.TryPrime(id) : null;
        if (returning)
        {
            if (target == 2 && prime == null) return false;
            while (current() && prime?.Finished != true && !localSource()) await Task.Delay(25);
            Log.Info("standby", $"Source confirmed={localSource()}, initial output={Decode(target)}");
            if (!current() || !localSource()) return false;
        }
        if (target == 2)
        {
            if (!current() || returning && !localSource()) return false;
            prime?.EndIntent();
            target = await windows.RestoreAsync(id);
        }
        if (target != 1 || !current()) return false;
        if (!returning) return true;
        while (current() && localSource())
        {
            if (await windows.OutputAsync(id) != 1 || !current()) return false;
            if (await hasMedia())
            {
                Log.Info("standby", "Playback migrated to physical endpoint");
                return current() && localSource();
            }
            await Task.Delay(50);
        }
        return false;
    }
}
