namespace AirPodsUtility.Host.Core;

// Only an idle -> media edge qualifies. Do not treat endpoint creation,
// notification sounds, unavailable snapshots or an existing video as intent.
internal sealed class MediaReturnGate(bool interrupted = false)
{
    // A renderer often migrates after endpoint removal. Ignore the teardown
    // gap, then require either a stopped standby stream or two idle snapshots.
    private enum Phase { WaitingForIdle, IdleSample, Armed, Confirming }
    private Phase _phase;
    internal bool CanSample(long elapsed) => !interrupted || elapsed >= 1200;
    internal bool Confirming => _phase == Phase.Confirming;
    internal void StreamStopped() => _phase = Phase.Armed;

    // Detect media even without a sighting. The return cycle owns both
    // proximity checks and the six-second limit on silent playback.
    internal bool Accept(int intent)
    {
        if (intent == 3 && Confirming)
        {
            _phase = Phase.WaitingForIdle;
            return true;
        }
        _phase = (intent, _phase) switch
        {
            (< 0, _) => Phase.WaitingForIdle,
            (3, Phase.Armed or Phase.Confirming) => Phase.Confirming,
            (_, Phase.Armed or Phase.Confirming) => Phase.Armed,
            (0 or 1, Phase.IdleSample) => Phase.Armed,
            (0 or 1, _) => Phase.IdleSample,
            _ => Phase.WaitingForIdle,
        };
        return false;
    }
}
