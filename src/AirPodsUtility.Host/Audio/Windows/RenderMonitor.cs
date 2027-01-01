namespace AirPodsUtility.Host.Core;

internal enum RenderChange { Checked, Lost, Recovered, Available, Unavailable }

// One observer per attached address, across AAP-only retries. This never
// pages the pair or changes the Windows default. Deliver edges on the
// coordinator's serial context without waiting for any consumer to finish.
internal sealed class RenderMonitor(PlaybackEndpoints playback, ulong address) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    internal CancellationToken Token => _stop.Token;
    internal ulong Address => address;
    internal bool Checking { get; private set; } = true;
    internal bool Active { get; private set; }
    internal int Generation { get; private set; }

    internal async Task RunAsync(Func<bool> attached, Action<RenderMonitor, RenderChange> report)
    {
        var ct = Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Task changed = playback.NextChange;
                bool? active = await playback.ReadAsync(address, ct);
                ct.ThrowIfCancellationRequested();
                if (active != true && Checking)
                {
                    active = await playback.ObserveAsync(address, true, TimeSpan.FromSeconds(2), ct);
                }
                else if (active == false && Active)
                {
                    // Interrupt media immediately. Only debounce visible state.
                    Generation++;
                    report(this, RenderChange.Lost);
                    active = await playback.ObserveAsync(address, true, TimeSpan.FromMilliseconds(400), ct);
                    ct.ThrowIfCancellationRequested();
                    if (active == true && attached()) report(this, RenderChange.Recovered);
                    // A failed second snapshot cannot undo a confirmed loss.
                    active ??= false;
                }
                ct.ThrowIfCancellationRequested();
                bool first = Checking;
                Checking = false;
                if (active is bool available && available != Active && (!available || attached()))
                {
                    Active = available;
                    Generation++;
                    Log.Info("playback", $"{Mac.Format(address)}: render active={available}");
                    report(this, available ? RenderChange.Available : RenderChange.Unavailable);
                }
                else if (first) report(this, RenderChange.Checked);
                await changed.WaitAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
