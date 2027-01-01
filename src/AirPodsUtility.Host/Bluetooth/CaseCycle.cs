namespace AirPodsUtility.Host.Nearby;

// A new case cycle, actual wear, local user return or the only other
// source leaving can qualify. Never initiate on a startup snapshot.
internal sealed class CaseCycle
{
    private bool _closed, _awaitWear, _resumed, _idleWorn;
    private bool _manualDisconnect, _localLink, _otherOnly;

    internal void Linked()
    {
        Reset();
        _localLink = true;
    }

    internal void LostSight()
    {
        // Preserve a physical closure across silence, but never compare
        // source counts or in-ear samples across a visibility gap.
        _otherOnly = _idleWorn = _resumed = _awaitWear = false;
        Opportunity = null;
    }

    internal void ManualDisconnect()
    {
        Reset();
        _manualDisconnect = true;
    }

    internal object? Opportunity { get; private set; }

    internal void Activity(bool resumed)
    {
        _resumed = resumed && _idleWorn && Opportunity == null;
        if (!resumed) Opportunity = null;
    }

    internal object? Observe(bool open, bool bothInCase, bool linked, byte? stream,
        bool worn = false, bool active = true, byte? scores = null)
    {
        // Only a new physical case cycle revokes a manual opt-out.
        if (bothInCase) _manualDisconnect = _localLink = false;
        if (_manualDisconnect) return null;
        bool free = !linked && stream == 0;
        // Source count alone cannot show whether either incumbent is idle.
        // On this model plain[10] carries their two independent TiPi scores.
        bool quiet = !linked && worn && stream is 0 or 4 or 8;
        bool room = quiet && (free ||
            stream == 4 && scores is 0x01 or 0x02 or 0x10 or 0x20 ||
            stream == 8 && scores is 0x11 or 0x12 or 0x21);
        bool usable = free && (open || worn) || room && (_resumed || Opportunity != null);
        bool released = _otherOnly && worn;
        _otherOnly = !_localLink && !linked && stream == 4 && worn && active;
        bool resume = _resumed && room;
        // A peer can drop from High to Idle during this user session.
        // Never carry intent through playback, ambiguity or a host loss.
        _resumed = _resumed && active && quiet && !room && scores != null;
        _idleWorn = quiet;
        if (!usable || !active) Opportunity = null;
        if (!open && bothInCase)
        {
            _closed = true;
            _awaitWear = false;
            return null;
        }

        bool opening = _closed && (open || worn);
        if (opening) _closed = false;
        bool removed = _awaitWear && worn;
        if (!free || worn || opening) _awaitWear = false;
        // First sighting may already be open. Wait for actual wear in that
        // case. Never reuse an earlier opening after a competing source.
        if (open && bothInCase && free && !opening && Opportunity == null)
            _awaitWear = true;
        if (!usable || !active || Opportunity != null || !(resume || free && (opening || removed || released))) return null;
        return Opportunity = new object();
    }

    internal void Reset()
    {
        _closed = _otherOnly = _awaitWear = _resumed = _idleWorn = false;
        Opportunity = null;
    }
}
