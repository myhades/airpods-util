namespace AirPodsUtility.Host.Core;

// One AAP session. Only protocol evidence changes the source and owner.
// Endpoint notifications neither grant nor revoke a Bluetooth claim.
internal sealed class AudioRoute(
    Func<ulong, CancellationToken, bool, ValueTask<bool>> switchBack,
    Func<CancellationToken, ValueTask<bool>> claimOwnership)
{
    internal readonly Handoff Handoff = new();
    internal volatile bool DualHost, TakingBack;
    private volatile bool _source, _owner;
    // A silent peer has a slot even before its first source notification.
    // Use this only for explicit selection, never as evidence of playback.
    private long _boundPeer;
    internal ulong SelectionPeer => DualHost ?
        (Volatile.Read(ref _boundPeer) is > 0 and var peer ? (ulong)peer : Handoff.Remote) : 0;
    internal void BindPeer(ulong peer, bool owner)
    {
        Volatile.Write(ref _boundPeer, (long)peer);
        _owner = owner;
        DualHost = peer != 0;
    }

    internal bool LocalSource => _source;
    internal bool OwnsAudio => _owner;
    internal bool CanNotifyTakeover => DualHost && !TakingBack && Handoff.ReturnPending;

    internal bool ObserveSource(bool selected)
    {
        bool started = selected && !_source;
        _source = selected;
        return started;
    }

    // Audio ownership, active remote media and the destination of a move
    // are separate. A control packet by itself never starts a player.
    internal bool Observe(ReadOnlySpan<byte> packet, out ulong destination, out bool changed)
    {
        destination = 0;
        changed = false;
        if (Aap.IsSetting(packet) && packet[6] == 6)
        {
            _owner = packet[7] == 1;
            if (TakingBack) Log.Info("route", $"Switch back ownership={OwnsAudio}");
        }
        if (packet.Length < 6 || packet[4] is not (14 or 46)) return false;
        ulong previous = Handoff.RemotePlaying ? Handoff.Remote : 0;
        destination = Handoff.Observe(packet, LocalSource, DualHost, Environment.TickCount64);
        changed = previous != (Handoff.RemotePlaying ? Handoff.Remote : 0);
        return true;
    }

    internal static bool CanNotifyReturn(bool arrow, bool selected, bool localSource, bool idleOwner) =>
        selected && (localSource || !arrow && idleOwner);

    internal bool IdleOwner(ulong peer) =>
        DualHost && peer != 0 && OwnsAudio && !Handoff.RemotePlaying && SelectionPeer == peer;

    internal async Task<bool> ClaimAsync(ulong peer, bool arrow, Func<bool> current, CancellationToken ct)
    {
        if (!current() || !DualHost || peer == 0 || SelectionPeer != peer) return false;
        Log.Info("route", $"Switch back requested on local endpoint, arrow={arrow}");
        if (!await switchBack(peer, ct, arrow)) return false;
        bool claimed = !arrow && !Handoff.RemotePlaying && !OwnsAudio && !LocalSource;
        if (claimed && !await claimOwnership(ct)) return false;
        long start = Environment.TickCount64;
        while (current() && !LocalSource && DualHost && SelectionPeer == peer &&
            Environment.TickCount64 - start < 2300)
        {
            if (IdleOwner(peer)) break;
            if (!claimed && Environment.TickCount64 - start >= 250 && Handoff.RemotePlaying && !OwnsAudio)
            {
                claimed = true;
                Log.Info("route", "Switch back: requesting idle ownership");
                if (!await claimOwnership(ct)) return false;
            }
            await Task.Delay(25, ct);
        }
        return current() && (LocalSource || IdleOwner(peer));
    }

    internal async Task WaitForSourceAsync(ulong peer, Func<bool> current, CancellationToken ct)
    {
        // The player creates START. Do not send another takeover on a timer.
        while (current() && !LocalSource && IdleOwner(peer))
            await Task.Delay(25, ct);
    }
}
