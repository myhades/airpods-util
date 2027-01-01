using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Audio;

// A silent USB Audio Class 1 endpoint. Complete transfers at normal speed
// while Windows reconnects. Never store or replay the discarded audio.
internal sealed class StandbyOutput(ulong address)
    : UsbRenderOutput("1-97", 2, "AirPods Standby", "APUStandby01", null)
{
    public ulong Address { get; } = address;
    protected override Task StoppingAsync() => StopFollowingAsync();

    private CancellationTokenSource? _follow;
    private Task _volumeTask = Task.CompletedTask;
    private readonly ManualResetEvent _synced = new(false);
    public bool VolumeSynced => _synced.WaitOne(0);
    public bool RetireRequested { get; set; }
    public bool WasDefault { get; set; }

    // Only the active side writes. The connected listener sleeps on a Core
    // Audio notification; while detached the virtual volume is authoritative.
    public void FollowVolume()
    {
        if (!_volumeTask.IsCompleted || _stop.IsCancellationRequested) return;
        _follow?.Dispose();
        _synced.Reset();
        var source = _follow = new CancellationTokenSource();
        _volumeTask = Task.Factory.StartNew(() =>
        {
            int hr = Native.apu_standby_volume(Address, source.Token.WaitHandle.SafeWaitHandle.DangerousGetHandle(),
                _synced.SafeWaitHandle.DangerousGetHandle());
            if (hr < 0 && !source.IsCancellationRequested) Log.Warn("standby", $"Volume listener: 0x{hr:X8}");
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public async Task<bool> StopFollowingAsync()
    {
        var source = _follow;
        if (source == null) return true;
        source.Cancel();
        try { await _volumeTask.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException)
        {
            // Keep its event handles alive. FollowVolume refuses a second
            // worker until the original listener has actually returned.
            Log.Warn("standby", "Volume listener still stopping, skipping sync");
            return false;
        }
        if (_follow == source)
        {
            _follow = null;
            source.Dispose();
        }
        return _follow == null;
    }
}
