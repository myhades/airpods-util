namespace AirPodsUtility.Host.Core;

// Decide when protocol evidence and the physical output agree. This layer
// owns no device handles and never writes an observed source or owner.
internal sealed class AudioRouting(Func<ulong, CancellationToken, Task<bool>> selectedOutput)
{
    internal enum ToggleAction { Unavailable, TakeBack, Disconnect }

    internal static ToggleAction DecideToggle(bool? selected, bool renderActive, bool knownPeer,
        bool peerPlaying, bool ownsAudio)
    {
        if (selected == null) return ToggleAction.Unavailable;
        return !selected.Value || !renderActive || knownPeer && (peerPlaying || !ownsAudio)
            ? ToggleAction.TakeBack : ToggleAction.Disconnect;
    }

    internal async Task<bool> TakeBackAsync(ulong id, AudioRoute route, ulong peer, bool arrow,
        MediaPlayback.Return media, Func<bool> current, CancellationToken ct)
    {
        long start = Environment.TickCount64;
        bool confirmed = false;
        route.TakingBack = true;
        try
        {
            if (!await route.ClaimAsync(peer, arrow, current, ct)) return false;
            if (arrow)
            {
                if (!await selectedOutput(id, ct) || !current()) return false;
                await media.ResumeAsync();
                if (media.Resumed) await route.WaitForSourceAsync(peer, current, ct);
            }
            bool selected = await selectedOutput(id, ct) && current();
            confirmed = selected && route.LocalSource;
            return AudioRoute.CanNotifyReturn(arrow, selected, route.LocalSource, route.IdleOwner(peer));
        }
        finally
        {
            route.TakingBack = false;
            Log.Info("route", $"Switch back confirmed={confirmed}, owner={route.OwnsAudio}, resumed={media.Resumed}, elapsed={Environment.TickCount64 - start} ms");
            await media.FinishAsync(confirmed);
        }
    }
}
