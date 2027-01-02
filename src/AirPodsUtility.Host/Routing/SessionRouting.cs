namespace AirPodsUtility.Host.Core;

// Ordered on this session's AAP reader. Only report transitions here.
// Native media work runs in MediaPlayback, never on the packet reader.
internal sealed class SessionRouting
{
    private readonly AapSession _pair;
    private readonly SettingsStore _settings;
    internal bool Enabled { get; }
    private readonly Func<ulong, bool>? _priming;
    private readonly RoutingPresence _presence;
    internal AudioRoute Route { get; }
    internal MediaPlayback Media { get; }
    internal ulong ReplacedBy { get; private set; }
    internal event Action<AapSession, ulong>? Moved;
    internal event Action<AapSession>? LocalTakeover;
    internal event Action<AapSession, long?, ulong>? RemoteLoss;
    internal event Action<ulong, bool>? IdleDeparture;

    internal SessionRouting(AapSession pair, SettingsStore settings, PlaybackGuard? playback,
        Func<ulong, bool>? priming, CancellationToken lifetime,
        Func<ulong, CancellationToken, bool, ValueTask<bool>> switchBack,
        Func<ReadOnlyMemory<byte>, ValueTask<bool>> publish,
        Func<CancellationToken, ValueTask<bool>> claim)
    {
        _pair = pair;
        _settings = settings;
        Enabled = HostSettings.SupportsSeamless(pair.Address);
        _priming = priming;
        Route = new(switchBack, claim);
        Media = new(pair.Address, playback, lifetime);
        _presence = new(lifetime,
            () => Enabled && pair.State.Status == SessionStatus.Ready && !pair.CallAudio, Media.IsPlayingAsync, publish);
    }

    internal void SetDualHost(bool dual) => Route.DualHost = dual;

    internal void Source(bool local)
    {
        if (Route.ObserveSource(local))
        {
            Media.OnSourceStarted();
            if (Route.CanNotifyTakeover) LocalTakeover?.Invoke(_pair);
        }
        PublishPresence();
    }

    private volatile bool _lastOnly;
    internal void SetRoutingMode(bool lastOnly)
    {
        _lastOnly = lastOnly;
        PublishPresence();
    }

    internal void PublishPresence() => _ = _presence.ReportAsync(Route.LocalSource, _lastOnly);

    internal Task<int> PlaybackIntentAsync() =>
        _priming?.Invoke(_pair.Address) == true ? Task.FromResult(3) : Media.QueryAsync();

    internal void Manual(ulong peer)
    {
        if (Enabled && Route.DualHost && Route.LocalSource && Route.Handoff.Manual(peer)) Move(peer);
    }

    // Freeze evidence before pause or endpoint teardown changes the live state.
    internal bool MoveHadPlayback { get; private set; }
    private void InterruptForMove(bool moved)
    {
        if (moved) MoveHadPlayback = Media.Playing || _pair.EndpointAudible;
        Media.Interrupt(moved);
    }

    private void Move(ulong peer)
    {
        InterruptForMove(true);
        Moved?.Invoke(_pair, peer);
    }

    internal bool Observe(ReadOnlySpan<byte> packet, out bool changed)
    {
        changed = false;
        if (!Enabled || !Route.Observe(packet, out ulong peer, out changed)) return false;
        if (peer != 0) Move(peer);
        return true;
    }

    internal void LinkLost(byte marker)
    {
        var state = _pair.State;
        if (Enabled && state.Status == SessionStatus.Ready &&
            marker is BudDeparture.Left or BudDeparture.Right)
            IdleDeparture?.Invoke(_pair.Address, marker == BudDeparture.Left);
        var loss = Route.Handoff.ClassifyLoss(marker, Environment.TickCount64, Route.LocalSource,
            Enabled && state.Status == SessionStatus.Ready,
            state.PrimaryEar == EarStatus.InEar && state.SecondaryEar == EarStatus.InEar,
            _settings.Get(_pair.Address).AllowPlaybackReturn);
        ReplacedBy = loss.Destination;
        InterruptForMove(loss.Interrupted);
        ulong peer = Route.Handoff.ReturnPeer(ReplacedBy);
        if (peer != 0 || loss.RecoveryAfter != null) RemoteLoss?.Invoke(_pair, loss.RecoveryAfter, peer);
    }
}
