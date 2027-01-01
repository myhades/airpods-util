namespace AirPodsUtility.Host.Core;

// A physical link can outlive several control sessions. Only Attach,
// Detach and Dispose require the connection gate.
// Notifications can race teardown. They only affect the specified pair.
internal sealed class MediaSessions : IDisposable
{
    private PlaybackGuard? _current;
    private PlaybackGuard? For(ulong address) =>
        Volatile.Read(ref _current) is { } player && player.Address == address ? player : null;

    internal PlaybackGuard Attach(ulong address)
    {
        if (For(address) is { } existing) return existing;
        var player = new PlaybackGuard(address);
        Interlocked.Exchange(ref _current, player)?.Dispose();
        return player;
    }

    internal void OutputReady(ulong address) => _ = For(address)?.Refresh();
    internal void OutputLost(ulong address) => _ = For(address)?.Interrupt(Interruption.OutputLost);
    internal void LinkLost(ulong address) => _ = For(address)?.Interrupt(Interruption.LinkLost);

    internal async Task BeforeDisconnectAsync(ulong address)
    {
        if (For(address) is not { } player) return;
        // Last chance to capture a player started since the last source event.
        using var deadline = new CancellationTokenSource(MediaReturnCycle.TimeoutMs);
        try
        {
            await player.Refresh().WaitAsync(deadline.Token).ConfigureAwait(false);
            if (For(address) == player)
                await player.Interrupt(Interruption.Disconnect).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Log.Warn("playback", "Media provider did not respond before disconnect");
        }
    }

    internal void Detach(ulong address)
    {
        if (For(address) is { } player && Interlocked.CompareExchange(ref _current, null, player) == player)
            player.Dispose();
    }

    // A transfer can precede physical eviction. Keep only the group marked
    // by that transfer, scoped to both devices and the original pause time.
    private sealed record Displaced(ulong Address, ulong Peer, Task<nint> Player, long MovedAt);
    private Displaced? _displaced;

    internal void RememberMove(ulong address, ulong peer, MediaPlayback media)
    {
        if (peer == 0) return;
        var (player, movedAt) = media.TakeForArrow();
        if (player == null) return;
        var pending = new Displaced(address, peer, player, movedAt);
        Release(Interlocked.Exchange(ref _displaced, pending));
        _ = ExpireAsync(pending);
    }

    private async Task ExpireAsync(Displaced pending)
    {
        // Use the same expiry as apu_finish_switch. A disconnect cannot
        // renew the window of an earlier interruption.
        long left = pending.MovedAt + 13_000 - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (left > 0) await Task.Delay((int)Math.Min(left, 13_000)).ConfigureAwait(false);
        if (ReferenceEquals(Interlocked.CompareExchange(ref _displaced, null, pending), pending))
            Release(pending);
    }

    private static void Release(Displaced? pending)
    {
        if (pending != null) _ = PlaybackGuard.FinishTransportAsync(pending.Player, 0);
    }

    internal (Task<nint>? Player, long MovedAt) TakeDisplaced(ulong address, ulong peer)
    {
        var pending = Volatile.Read(ref _displaced);
        if (pending == null || pending.Address != address || pending.Peer != peer ||
            !ReferenceEquals(Interlocked.CompareExchange(ref _displaced, null, pending), pending))
            return default;
        return (pending.Player, pending.MovedAt);
    }

    internal MediaPlayback.Return BeginReturn(ulong address, ulong peer, MediaPlayback media, bool arrow)
    {
        if (!arrow) return new(default);
        var group = media.TakeForArrow();
        if (group.Player == null) group = TakeDisplaced(address, peer);
        else Release(Interlocked.Exchange(ref _displaced, null));
        return new(group);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _current, null)?.Dispose();
        Release(Interlocked.Exchange(ref _displaced, null));
    }
}

// Per control session. The underlying player group belongs to the physical
// connection and survives a control-only reconnect. No output selection here.
internal sealed class MediaPlayback(ulong address, PlaybackGuard? guard, CancellationToken lifetime)
{
    private static readonly AudioOperation<int> Queries = new("media intent", -1, shareReads: true);
    internal static int Intent(ulong endpoint) => Native.apu_audio_intent(endpoint);
    internal Task<int> QueryAsync() => Queries.RunAsync(address, () => Intent(address), lifetime);
    internal async Task<bool> IsPlayingAsync() => await QueryAsync().ConfigureAwait(false) == 3;
    internal static int CaptureStandby(out nint player) => Native.apu_return_intent(out player);
    internal static int FinishStandby(nint player, bool pause) => Native.apu_finish_return(player, pause ? 2 : 0);
    internal void OnSourceStarted() => _ = guard?.Refresh();
    internal bool Playing => guard?.Playing == true;
    internal void Interrupt(bool moved) =>
        _ = guard?.Interrupt(moved ? Interruption.Handoff : Interruption.LinkLost);
    internal (Task<nint>? Player, long MovedAt) TakeForArrow() => guard?.TakeForArrow() ?? default;

    // Own the native watch through pause, resume and (only on a failed
    // audio route) rollback of the exact sessions that were resumed.
    internal sealed class Return((Task<nint>? Player, long MovedAt) captured)
    {
        private nint _resumed;
        internal bool Resumed => _resumed != 0;
        internal async Task ResumeAsync()
        {
            var watch = captured;
            captured = default;
            _resumed = await PlaybackGuard.FinishTransportAsync(watch.Player, watch.MovedAt);
        }
        internal async Task FinishAsync(bool confirmed)
        {
            await PlaybackGuard.FinishTransportAsync(captured.Player, 0);
            captured = default;
            nint resumed = Interlocked.Exchange(ref _resumed, 0);
            if (resumed == 0) return;
            int result = await Task.Run(() => Native.apu_finish_return(resumed, confirmed ? 0 : 1));
            if (!confirmed) Log.Warn("route", $"Arrow resume without local source, pause result={result}");
        }
    }
}
