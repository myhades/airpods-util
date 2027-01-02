namespace AirPodsUtility.Host.Core;

// Per application. MMDevice and default-device policy live here, independent
// of AAP session lifetime. No COM call on a Bluetooth callback or UI thread.
internal sealed class WindowsAudio
{
    internal PlaybackEndpoints Endpoints { get; }
    private readonly Func<ulong, int, int> _route;
    private readonly AudioOperation<int> _output = new("default output", -1, shareReads: true);
    private readonly AudioOperation<int> _selection = new("select output", -1);
    private readonly AudioOperation<int> _volumeSync = new("standby volume", -1);
    private readonly AudioOperation<int> _disconnect = new("disconnect audio", -1);
    private readonly AudioOperation<int> _default = new("check default", -1, shareReads: true);
    private readonly AudioOperation<(int? Level, bool Applied)> _levels = new("volume", (null, false), shareReads: true);
    private readonly VolumeWrites _writes = new();
    private readonly Func<ulong, nint, int> _startPrime;
    private volatile Prime? _prime;

    internal Task<int> IsDefaultAsync(ulong id) =>
        _default.RunAsync(id, () => DefaultOutputWatcher.apu_audio_is_default_output(id));

    internal WindowsAudio() : this(new(), Native.apu_standby_route) { }

    internal WindowsAudio(PlaybackEndpoints endpoints, Func<ulong, int, int> route, Func<ulong, nint, int>? startPrime = null)
    {
        _startPrime = startPrime ?? Native.apu_standby_prime;
        Endpoints = endpoints;
        _route = route;
    }

    internal bool IsPriming(ulong address) => _prime?.Qualifies(address) == true;
    internal Task<int> OutputAsync(ulong id, CancellationToken ct = default) =>
        _output.RunAsync(id, () => _route(id, 0), ct, Endpoints.Notify);

    private Task<int> ChangeAsync(ulong id, int action, CancellationToken ct = default) =>
        _selection.RunAsync(id, () => _route(id, action), ct, Endpoints.Notify);

    internal Task<int> ArmStandbyAsync(ulong id) => ChangeAsync(id, 1);
    internal Task<int> RestoreAsync(ulong id) => ChangeAsync(id, 2);
    internal Task<int> SelectStandbyAsync(ulong id, CancellationToken ct) => ChangeAsync(id, 3, ct);

    internal async Task<bool?> SelectionAsync(ulong address, CancellationToken ct)
    {
        bool? active = await Endpoints.ReadAsync(address, ct).ConfigureAwait(false);
        if (active != true) return active;
        int target = await OutputAsync(address, ct).ConfigureAwait(false);
        return target < 0 ? null : target == 1;
    }

    internal async Task<bool> IsSelectedAsync(ulong address, CancellationToken ct) =>
        await SelectionAsync(address, ct).ConfigureAwait(false) == true;

    internal async Task<bool> SelectAsync(ulong address, CancellationToken ct) =>
        await ChangeAsync(address, 5, ct).ConfigureAwait(false) == 1 &&
        await IsSelectedAsync(address, ct).ConfigureAwait(false);

    internal async Task<AudioTransport.DisconnectResult> DisconnectAsync(ulong address, Task linkDown, Func<bool> stillRequested)
    {
        for (int attempt = 1; attempt <= 2 && stillRequested(); attempt++)
        {
            var command = _disconnect.RunAsync(address, () => Native.apu_bt_disconnect_audio(address), refresh: Endpoints.Notify);
            if (await Task.WhenAny(linkDown, command).ConfigureAwait(false) == linkDown) return AudioTransport.DisconnectResult.LinkDown;
            int hr = await command.ConfigureAwait(false);
            Log.Info("playback", $"{Mac.Format(address)}: audio disconnect {attempt}/2 hr=0x{hr:X8}");
            if (hr < 0) continue;
            // Windows can remove A2DP while keeping the ACL alive.
            using var wait = new CancellationTokenSource();
            var unplugged = Endpoints.WaitAsync(address, false, TimeSpan.FromSeconds(3), wait.Token);
            if (await Task.WhenAny(linkDown, unplugged).ConfigureAwait(false) == linkDown)
            {
                wait.Cancel();
                return AudioTransport.DisconnectResult.LinkDown;
            }
            if (await unplugged.ConfigureAwait(false)) return AudioTransport.DisconnectResult.RenderInactive;
        }
        return AudioTransport.DisconnectResult.Failed;
    }

    internal Task<bool> ConnectAsync(ulong address, bool linked, bool once, CancellationToken ct,
        Task<bool>? preparation, Func<CancellationToken, Task<bool>>? verifyControl)
    {
        async Task Repair(CancellationToken token)
        {
            if (verifyControl == null || !await verifyControl(token).ConfigureAwait(false)) return;
            Log.Info("playback", $"{Mac.Format(address)}: requesting guarded render repair");
            await ServiceStatus.RepairRenderAsync(address, token).WaitAsync(token).ConfigureAwait(false);
        }
        return Endpoints.EnsureAsync(address, linked, ct, once: once, repair: verifyControl == null ? null : Repair,
            preparation: preparation);
    }

    internal void Detach(ulong address) => _writes.Detach(address);

    internal Task<(int? Level, bool Applied)> VolumeAsync(ulong address, int? requested) =>
        requested == null ? _levels.RunAsync(address, () => DefaultOutputWatcher.EndpointVolume(address, null))
                          : _writes.SetAsync(address, requested.Value);

    internal async Task SyncLevelAsync(ulong address)
    {
        int hr = await _volumeSync.RunAsync(address, () => Native.apu_standby_volume(address, 0, 0));
        if (hr < 0) Log.Warn("standby", $"Volume restore: 0x{hr:X8}");
    }

    // The fallback device is unique. Its silent stream has two lifetimes:
    // qualifying the initial START, then keeping that stream open until a
    // real player migrates. Cleanup owns its stop handle until WASAPI exits.
    internal Prime? TryPrime(ulong address)
    {
        if (_prime is { Finished: false }) return null;
        return _prime = new Prime(address, _startPrime);
    }

    internal sealed class Prime : IDisposable
    {
        private readonly ManualResetEvent _stop = new(false);
        private readonly Task<int> _work;
        private int _disposed;
        private ulong _address;
        internal bool Finished => _work.IsCompleted;
        internal bool Qualifies(ulong id) => id != 0 && Volatile.Read(ref _address) == id && !Finished;
        internal void EndIntent() => Volatile.Write(ref _address, 0);

        internal Prime(ulong id, Func<ulong, nint, int> start)
        {
            _address = id;
            _work = Task.Run(() => _stop.WaitOne(0) ? -1 : start(id, _stop.SafeWaitHandle.DangerousGetHandle()));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            EndIntent();
            _stop.Set();
            _ = FinishAsync();
        }

        private async Task FinishAsync()
        {
            try
            {
                int hr = await _work.ConfigureAwait(false);
                if (hr < 0) Log.Warn("standby", $"A2DP priming: 0x{hr:X8}");
            }
            catch (Exception ex) { Log.Warn("standby", $"A2DP prime: {ex.Message}"); }
            finally { _stop.Dispose(); }
        }
    }
}
