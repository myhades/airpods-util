namespace AirPodsUtility.Host.Core;

internal enum Interruption { Disconnect, LinkLost, OutputLost, Handoff }

// One owner per physical connection. Each native handle owns the full session group.
// Replacing the AAP pipe neither pauses
// a player nor discards the proof that it was playing on this endpoint.
internal sealed class PlaybackGuard : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Func<ulong, nint> _capture;
    private readonly Func<nint, int> _pause;
    private readonly Action<nint> _release;
    private readonly AutoResetEvent? _changed;
    private readonly RegisteredWaitHandle? _registration;
    private nint _events;
    private bool _closed, _refreshEvents, _dirty;
    private Task? _worker;
    private Task<nint>? _player;
    // The retained transport may still point at an already paused player.
    // Keep playback evidence independent of the handle used for the arrow.
    private bool _playing;
    internal bool Playing { get { lock (_gate) return !_closed && _playing; } }
    private Task<bool>? _paused;
    private long _movedAt;
    internal ulong Address { get; }

    internal PlaybackGuard(ulong address) : this(address, Native.apu_watch_switch, Native.apu_pause_switch,
        handle => Native.apu_finish_switch(handle, 0, out _))
    {
        _changed = new(false);
        _registration = ThreadPool.RegisterWaitForSingleObject(_changed,
            (_, _) => Refresh(events: true), null, Timeout.Infinite, false);
        Refresh(events: true);
    }

    internal PlaybackGuard(ulong address, Func<ulong, nint> capture, Func<nint, int> pause, Action<nint> release)
    {
        Address = address;
        _capture = capture;
        _pause = pause;
        _release = release;
    }

    // GSMTC can publish Playing before WASAPI has a renderer. A source
    // report and an endpoint arrival are additional wakeups, not requirements.
    internal Task Refresh(bool events = false)
    {
        lock (_gate)
        {
            if (_closed) return Task.CompletedTask;
            _refreshEvents |= events;
            _dirty = true;
            if (_worker == null) StartSample();
            return _worker!;
        }
    }

    // Only the first in-flight capture can delay a pause. While refreshing
    // an existing player it stays available until a replacement is proven.
    private void StartSample()
    {
        bool subscribe = _refreshEvents;
        _refreshEvents = _dirty = false;
        var sample = Task.Run(async () =>
        {
            try
            {
                if (subscribe && _changed != null)
                {
                    nint fresh = Native.apu_player_events_open(_changed.SafeWaitHandle);
                    if (fresh != 0)
                    {
                        if (_events != 0) Native.apu_player_events_close(_events);
                        _events = fresh;
                    }
                }
                nint current = _capture(Address);
                if (current != 0)
                {
                    // A second app can publish Playing while only the first
                    // has opened WASAPI. Keep the first snapshot usable now.
                    if (subscribe) _ = RefreshAfterRenderAsync();
                    return current;
                }
                await Task.Delay(150).ConfigureAwait(false);
                lock (_gate) { if (_closed) return (nint)0; }
                return _capture(Address);
            }
            catch (Exception ex) { Log.Warn("playback", $"Player observation failed: {ex.Message}"); return (nint)0; }
        });
        bool first = _player == null;
        if (first)
        {
            _player = sample;
            _paused = null;
            _movedAt = 0;
        }
        var before = _player;
        _worker = Task.Run(async () =>
        {
            nint handle = await sample.ConfigureAwait(false);
            Task<nint>? release = null;
            lock (_gate)
            {
                _playing = handle != 0;
                if (first)
                {
                    if (handle == 0 && _player == sample) _player = null;
                }
                else if (handle != 0)
                {
                    if (!_closed && _player == before)
                    {
                        release = _player;
                        _player = sample;
                        _paused = null;
                        _movedAt = 0;
                    }
                    else release = sample;
                }
                _worker = null;
                if (_dirty && !_closed) StartSample();
            }
            if (release != null) await ReleaseAsync(release).ConfigureAwait(false);
        });
    }

    private async Task RefreshAfterRenderAsync()
    {
        await Task.Delay(150).ConfigureAwait(false);
        lock (_gate)
        {
            if (_closed || _paused != null || _worker != null) return;
            StartSample();
        }
    }

    internal Task<bool> Interrupt(Interruption reason)
    {
        lock (_gate)
        {
            if (_closed) return Task.FromResult(false);
            if (reason == Interruption.Handoff) _movedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_paused != null) return _paused;
            var player = _player;
            if (player == null)
            {
                Log.Info("playback", $"{reason}: no matching media on this output");
                return Task.FromResult(false);
            }
            var pause = _paused = Task.Run(async () =>
            {
                try
                {
                    nint handle = await player.ConfigureAwait(false);
                    if (handle == 0) return false;
                    int result = _pause(handle);
                    Log.Info("playback", $"{reason}: interrupted group pause={result}");
                    return result == 1;
                }
                catch (Exception ex) { Log.Warn("playback", $"Pause failed: {ex.Message}"); return false; }
            });
            // A native handle is borrowed during pause and consumed exactly
            // once by cleanup or an explicit arrow. Neither can race pause.
            async Task<nint> Retained()
            {
                await pause.ConfigureAwait(false);
                return await player.ConfigureAwait(false);
            }
            _player = Retained();
            return pause;
        }
    }

    internal (Task<nint>? Player, long MovedAt) TakeForArrow()
    {
        lock (_gate)
        {
            // The replacement connection may already have sampled its own
            // renderer. Only the player interrupted by a move can be resumed.
            if (_closed || _movedAt == 0) return default;
            var result = (_player, _movedAt);
            _player = null;
            _paused = null;
            _movedAt = 0;
            return result;
        }
    }

    private async Task ReleaseAsync(Task<nint> player)
    {
        nint handle = await player.ConfigureAwait(false);
        if (handle != 0) await Task.Run(() => _release(handle)).ConfigureAwait(false);
    }

    internal static async Task<nint> FinishTransportAsync(Task<nint>? player, long movedAt)
    {
        if (player == null) return 0;
        nint resumed = 0;
        try
        {
            nint watch = await player.ConfigureAwait(false);
            int result = await Task.Run(() => Native.apu_finish_switch(watch, movedAt, out resumed)).ConfigureAwait(false);
            if (movedAt != 0) Log.Info("route", $"Arrow resume: matched={watch != 0}, result={result}");
        }
        catch (Exception ex) { Log.Warn("route", $"Switch transport: {ex.Message}"); }
        return resumed;
    }

    public void Dispose()
    {
        Task? worker;
        Task<nint>? player;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            worker = _worker;
            player = _player;
            _player = null;
        }
        _registration?.Unregister(null);
        if (player != null) _ = ReleaseAsync(player);
        if (_changed != null) _ = Task.Run(async () =>
        {
            if (worker != null) await worker.ConfigureAwait(false);
            if (_events != 0) Native.apu_player_events_close(_events);
            _changed.Dispose();
        });
    }
}
