namespace AirPodsUtility.Host.Core;

// Advertisements belong to one AAP session. The player supplies only
// evidence of real playback, independently of the transport's silent prime.
internal sealed class RoutingPresence(CancellationToken lifetime, Func<bool> canPublish,
    Func<Task<bool>> hasMedia, Func<ReadOnlyMemory<byte>, ValueTask<bool>> publish)
{
    // Input transitions must not restart the player publication delay.
    // Short sounds and ownership probes must not advertise a media player.
    private readonly object _presenceLock = new();
    private byte _score;
    private bool? _playing;
    private bool _publishedPlayer;
    private int _sourceEpoch;
    private long _lastPause = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal async Task ReportAsync(bool playing, bool lastOnly)
    {
        if (!canPublish()) return;
        try
        {
            int epoch;
            ValueTask<bool> score;
            lock (_presenceLock)
            {
                byte activity = lastOnly ? (byte)8 : HostActivity.Score;
                bool unchanged = _score == activity;
                bool sourceChanged = _playing != playing;
                if (unchanged && !sourceChanged) return;
                _score = activity;
                _playing = playing;
                epoch = sourceChanged ? ++_sourceEpoch : 0;
                score = unchanged ? ValueTask.FromResult(true) : publish(Aap.RoutingScore(activity));
            }
            if (!await score.ConfigureAwait(false) || epoch == 0) return;
            if (playing)
            {
                await Task.Delay(3250, lifetime).ConfigureAwait(false);
                if (!canPublish() || !await hasMedia().ConfigureAwait(false)) return;
            }
            ValueTask<bool> update;
            lock (_presenceLock)
            {
                if (epoch != _sourceEpoch || !canPublish() ||
                    lifetime.IsCancellationRequested || _publishedPlayer == playing) return;
                if (!playing) _lastPause = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                _publishedPlayer = playing;
                update = publish(Aap.NowPlaying(playing, _lastPause));
            }
            if (await update.ConfigureAwait(false))
                Log.Info("route", $"Now Playing={playing}");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e) { Log.Warn("route", $"Presence update failed: {e.Message}"); }
    }
}
