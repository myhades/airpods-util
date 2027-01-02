using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Nearby;

public enum OfferState
{
    Offer,
    Connecting,
    Connected,
    /// <summary>Windows rejected the connect request, no link within 10 s, or attaching failed; Retry = connect again.</summary>
    Failed,
}

/// <summary>One nearby pair offered for connecting.</summary>
public sealed record NearbyOffer(ulong Address, string Name, AirPodsModel Model, PodBatteries Batteries, OfferState State);

/// <summary>
/// Mac-like nearby popup logic. Always scans passively; an advert counts only when its address resolves with the IRK
/// of a paired AirPods that has proximity keys and whose link to Windows is down. An offer appears when that pair's lid
/// opens (first advert with the lid open after closed or unseen) with at least one bud in the case; closing the lid
/// removes it unless it is connecting. <see cref="Dismiss"/> removes it, and only the next opening shows it again.
/// Single-battery models (AirPods Max) have no lid or case signal: their offer appears when the pair starts advertising
/// after being gone, and a dismissal lasts until it is gone again. 45 s without adverts = gone (offer removed, lid state forgotten).
/// <see cref="OffersChanged"/> fires on thread-pool threads (BLE, CM notification, timer or connect continuation),
/// only on a real change; handlers must not block and should read <see cref="Offers"/>.
/// </summary>
public sealed class NearbyService : IDisposable
{
    private const long GoneMs = 45_000;
    private const short LostRssi = -127;
    private const long MissLogIntervalMs = 10_000;
    private const int MaxResolvedAddresses = 256;

    private readonly ConnectionManager _connections;
    // _scanLock is never taken while holding _lock: apu_ble_stop waits for running callbacks, which take _lock.
    private readonly Lock _lock = new();
    private readonly Lock _scanLock = new();
    private readonly Lock _refreshLock = new();
    private readonly Dictionary<ulong, Pair> _pairs = [];
    // Advertising address -> pair, null = not ours. RPAs rotate about every 15 min, so hits stay cached.
    private readonly Dictionary<ulong, Pair?> _resolved = [];
    private readonly System.Threading.Timer _expiry;
    private GCHandle _self;
    private nint _radioNotify, _service, _subscription;
    private volatile bool _scanStopped = true;
    private int _scanId;
    private long _scanStart;
    private int _receivedAdvert;
    private bool _expiryArmed;
    private bool _disposed;
    private int _generation;
    private NearbyOffer[] _offers = [];
    // Under _lock: valid proximity adverts that resolve to no paired AirPods, logged as one count per 10 s.
    private int _misses;
    private long _missWindowStart;
    // Under _lock: adverts of a paired AirPods dropped because the encrypted block does not confirm them, same logging.
    private int _drops;
    private long _dropWindowStart;

    public NearbyService(ConnectionManager connections)
    {
        _connections = connections;
        _expiry = new System.Threading.Timer(static state => ((NearbyService)state!).OnExpiry(), this, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Current offers (immutable snapshot).</summary>
    public IReadOnlyList<NearbyOffer> Offers => Volatile.Read(ref _offers);

    public event Action? OffersChanged;

    /// <summary>
    /// <see cref="IsNearby"/> changed for some pair. Same threading as <see cref="OffersChanged"/>; handlers must not
    /// block and should call <see cref="IsNearby"/>.
    /// </summary>
    public event Action? NearbyChanged;

    /// <summary>
    /// A paired AirPods' case lid opened, or a bud left the case (proximity adverts), whatever the link state. Raised on
    /// the BLE thread on the edge only; handlers must not block. Not raised for single-battery models (no case signal).
    /// </summary>
    public event Action<ulong>? CaseOpened;
    internal event Action<ulong, object>? PreparationOffered;
    internal void IdleDeparture(ulong address, bool left)
    {
        lock (_lock)
            if (_pairs.TryGetValue(address, out var pair))
                pair.Cycle.IdleDeparture(left, Environment.TickCount64);
    }

    internal void ManualDisconnect(ulong address)
    {
        lock (_lock)
            if (_pairs.TryGetValue(address, out var pair)) pair.Cycle.ManualDisconnect();
    }

    private byte? _hostScore;
    internal void SessionActivity(byte score)
    {
        bool active = score >= 6;
        Log.Debug("nearby", $"Host activity score={score}");
        if (_connections.Session is { State.Status: SessionStatus.Ready } session)
            session.Routing.PublishPresence();
        lock (_lock)
        {
            if (_disposed) return;
            bool resumed = active && _hostScore is < 6;
            bool wasActive = _hostScore is >= 6;
            _hostScore = score;
            if (active && wasActive) return;
            foreach (var pair in _pairs.Values)
                pair.Cycle.Activity(resumed && pair.Present && !pair.LinkUp);
            Log.Debug("nearby", $"session active={active}, resumed={resumed}");
        }
    }

    internal bool Restoring(ulong address, object opportunity)
    {
        lock (_lock)
            return _pairs.TryGetValue(address, out var pair) && pair.Cycle.Opportunity == opportunity &&
                pair.Cycle.RestoringAt(Environment.TickCount64);
    }

    internal bool StillOpen(ulong address, object opportunity)
    {
        lock (_lock)
            return !_disposed && _pairs.TryGetValue(address, out var pair) && pair.Present &&
                !pair.LinkUp && pair.Cycle.Opportunity == opportunity &&
                (pair.Cycle.RestoringAt(Environment.TickCount64) || pair.Stream == 0 || CaseCycle.CanJoin(_hostScore ?? 2, pair.Stream, pair.Scores));
    }
    internal event Action<ulong, PodBatteries>? BatteryChanged;

    /// <summary>
    /// "Connected to another device": the pair's proximity adverts are seen (resolved with its keys, last one less
    /// than 45 s ago) while its link to Windows is down, unless the last one said both buds are in the closed case.
    /// </summary>
    internal bool CanReturn(ulong address, long after = 0)
    {
        lock (_lock)
        {
            return _pairs.TryGetValue(address, out Pair? pair) && pair.Present && !pair.BudInCase &&
                !pair.InClosedCase && pair.LastSeen > after && Environment.TickCount64 - pair.LastSeen < GoneMs;
        }
    }

    public bool IsNearby(ulong address)
    {
        lock (_lock)
        {
            return _pairs.TryGetValue(address, out Pair? pair) && pair.Nearby;
        }
    }

    public unsafe void Start()
    {
        Log.Info("nearby", "start");
        _self = GCHandle.Alloc(this);
        _connections.LinkChanged += OnLinkChanged;
        _connections.DevicesChanged += Refresh;
        Refresh();
        // A radio that is switched back on (or plugged in) re-arrives as an interface; the helper's watcher has stopped by then.
        // Observe the broker, never start or stop it. A radio may stay
        // present while the Windows BLE subscription has been lost.
        nint manager = NearbyNative.OpenManager(0, 0, 1); // SC_MANAGER_CONNECT
        if (manager != 0)
        {
            _service = NearbyNative.OpenService(manager, "bthserv", 4); // SERVICE_QUERY_STATUS
            NearbyNative.CloseServiceHandle(manager);
            if (_service != 0 && NearbyNative.SubscribeServiceChangeNotifications(
                _service, 2, &OnBrokerChange, GCHandle.ToIntPtr(_self), out var sub) == 0)
                _subscription = sub;
        }
        if (_subscription == 0) Log.Warn("nearby", "Bluetooth service notification unavailable");
        _radioNotify = Native.RegisterInterfaceNotification(Native.RadioInterface, GCHandle.ToIntPtr(_self), &OnRadioNotify);
        RestartScan("startup");
    }

    // Own the offer and its cancellation only. All entry points use the
    // coordinator's same link, render and control-session sequence.
    internal async Task<bool> AcceptAsync(ulong address, Func<CancellationToken, Task<bool>> connect, CancellationToken ct)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Pair? pair;
        lock (_lock)
        {
            if (!_pairs.TryGetValue(address, out pair) || pair.Offer is not { State: OfferState.Offer or OfferState.Failed } offer)
            {
                Log.Info("nearby", $"connect {Mac.Format(address)}: ignored, offer state={pair?.Offer?.State.ToString() ?? "none"}");
                return false;
            }
            pair.Attempt = attempt;
            pair.Offer = offer with { State = OfferState.Connecting };
            Log.Info("nearby", $"connect {Mac.Format(address)}: offer {offer.State} -> Connecting, linkUp={pair.LinkUp}");
            Publish();
        }
        OffersChanged?.Invoke();
        OfferState result = OfferState.Failed;
        try
        {
            if (await connect(attempt.Token).ConfigureAwait(false)) result = OfferState.Connected;
        }
        catch (OperationCanceledException)
        {
            // Cancelled or dismissed; the offer was already updated.
            Log.Info("nearby", $"connect {Mac.Format(address)}: link wait cancelled");
        }
        catch (Exception e)
        {
            // Anything else (e.g. detaching the old session) fails the connect; the offer must not stay Connecting.
            Log.Error("nearby", $"connect {Mac.Format(address)} failed", e);
        }
        bool changed;
        lock (_lock)
        {
            changed = pair.Attempt == attempt && pair.Offer is not null;
            if (changed)
            {
                pair.Attempt = null;
                pair.Offer = pair.Offer! with { State = result };
                Publish();
            }
            Log.Info("nearby", $"connect {Mac.Format(address)}: result {result}{(changed ? "" : " (offer already changed, not applied)")}");
        }
        if (changed)
        {
            OffersChanged?.Invoke();
        }
        return result == OfferState.Connected;
    }

    /// <summary>Stops waiting for every connect in progress; those offers go back to <see cref="OfferState.Offer"/>.</summary>
    public void CancelConnect()
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (Pair pair in _pairs.Values)
            {
                if (pair.Attempt is not null && pair.Offer is { } offer)
                {
                    pair.CancelConnect();
                    pair.Offer = offer with { State = OfferState.Offer };
                    changed = true;
                    Log.Info("nearby", $"connect {Mac.Format(pair.Address)} cancelled: offer {offer.State} -> Offer");
                }
            }
            if (changed)
            {
                Publish();
            }
        }
        if (changed)
        {
            OffersChanged?.Invoke();
        }
    }

    /// <summary>"Not now" (or the UI closing a Connected offer): hides the offer until the lid closes and opens again.</summary>
    public void Dismiss(ulong address)
    {
        bool changed;
        lock (_lock)
        {
            changed = _pairs.TryGetValue(address, out Pair? pair) && pair.Offer is not null;
            if (changed)
            {
                Log.Info("nearby", $"offer {Mac.Format(address)} dismissed (was {pair!.Offer!.State})");
                pair.CancelConnect();
                pair.Offer = null;
                Publish();
            }
        }
        if (changed)
        {
            OffersChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        Log.Info("nearby", "dispose");
        _connections.LinkChanged -= OnLinkChanged;
        _connections.DevicesChanged -= Refresh;
        if (_subscription != 0) NearbyNative.UnsubscribeServiceChangeNotifications(_subscription);
        if (_service != 0) NearbyNative.CloseServiceHandle(_service);
        if (_radioNotify != 0)
        {
            Native.CM_Unregister_Notification(_radioNotify);
        }
        lock (_scanLock)
        {
            _disposed = true;
            NearbyNative.apu_ble_stop();
        }
        lock (_lock)
        {
            _expiry.Dispose();
            foreach (Pair pair in _pairs.Values)
            {
                pair.CancelConnect();
                pair.Dispose();
            }
            _pairs.Clear();
            _resolved.Clear();
        }
        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    // Helper DLL: serialized calls on WinRT thread-pool threads.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void OnAdvert(nint context, ulong address, byte addressType, short rssi, byte* data, uint length)
    {
        // Windows reports a device it stopped hearing (~60 s after its last advert) with RSSI -127 and that advert's old
        // payload: not an advert.
        try
        {
            if (data == null && length == 0 && GCHandle.FromIntPtr(context).Target is NearbyService owner)
            {
                owner._scanStopped = true;
                Log.Warn("nearby", $"BLE watcher stopped, status={addressType}, BluetoothError={rssi}, scan={owner._scanId}, elapsed={Environment.TickCount64 - owner._scanStart}ms, received={owner._receivedAdvert != 0}");
                return;
            }
            if (rssi != LostRssi && GCHandle.FromIntPtr(context).Target is NearbyService self)
            {
                if (Volatile.Read(ref self._receivedAdvert) == 0 && Interlocked.Exchange(ref self._receivedAdvert, 1) == 0)
                    Log.Info("nearby", $"BLE first filtered advert before pair matching, scan={self._scanId}, elapsed={Environment.TickCount64 - self._scanStart}ms");
                self.HandleAdvert(address, addressType, new ReadOnlySpan<byte>(data, (int)length));
            }
        }
        catch (Exception e)
        {
            // An exception escaping an unmanaged callback ends the process unlogged.
            Log.Error("nearby", "advert handler failed", e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe uint OnRadioNotify(nint notify, nint context, int action, byte* data, uint size)
    {
        if (action == Native.CmNotifyActionInterfaceArrival && GCHandle.FromIntPtr(context).Target is NearbyService self)
        {
            ThreadPool.QueueUserWorkItem(static s => s.RestartScan("radio arrival"), self, preferLocal: false);
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnBrokerChange(uint change, nint context)
    {
        if (GCHandle.FromIntPtr(context).Target is not NearbyService self) return;
        if ((change & 1) != 0) self._scanStopped = true; // SERVICE_NOTIFY_STOPPED
        if ((change & 8) != 0 && self._scanStopped) // SERVICE_NOTIFY_RUNNING
            ThreadPool.QueueUserWorkItem(static s => s.RestartScan("broker running"), self, preferLocal: false);
    }

    // Start can succeed before Windows asynchronously aborts the scan.
    // A failed start (no radio) is retried on the next radio arrival or link-up.
    private unsafe void RestartScan(string reason)
    {
        lock (_scanLock)
        {
            if (_disposed)
            {
                return;
            }
            NearbyNative.apu_ble_stop();
            lock (_lock)
                foreach (var pair in _pairs.Values) pair.Cycle.Reset();
            _scanStopped = false;
            _scanId++;
            _receivedAdvert = 0;
            _scanStart = Environment.TickCount64;
            int hr = NearbyNative.apu_ble_start(&OnAdvert, GCHandle.ToIntPtr(_self));
            if (hr < 0) _scanStopped = true;
            Log.Info("nearby", $"BLE watcher requested, hr=0x{hr:X8}, scan={_scanId}, reason={reason}");
        }
    }

    private void HandleAdvert(ulong address, byte addressType, ReadOnlySpan<byte> data)
    {
        if (!Proximity.IsValid(address, addressType, data))
        {
            return;
        }
        bool changed;
        bool nearbyChanged;
        ulong caseOpened = 0;
        ulong prepare = 0;
        object? opportunity = null;
        ulong batteryAddress = 0;
        PodBatteries report = default;
        lock (_lock)
        {
            if (!_resolved.TryGetValue(address, out Pair? pair))
            {
                pair = Resolve(address);
                if (_resolved.Count >= MaxResolvedAddresses)
                {
                    _resolved.Clear();
                }
                _resolved.Add(address, pair);
            }
            if (pair is null)
            {
                CountAndLog(ref _misses, ref _missWindowStart, "matched no paired AirPods");
                return;
            }
            // The resolved address never expires and bytes 5-8 are clear: an advert counts only when its encrypted
            // levels confirm the clear ones, so a captured advert with flipped bits does nothing.
            AirPodsModel model = pair.Offer?.Model ?? Models.FromProximityId(Proximity.ModelId(data)) ?? Models.FromModelNumber(pair.ModelNumber) ?? Models.Unknown;
            if (Proximity.ReadBatteries(data, pair.EncCipher, model.SingleBattery, pair.Offer?.Batteries ?? default, out byte? stream, out byte? scores) is not { } batteries)
            {
                CountAndLog(ref _drops, ref _dropWindowStart, "dropped (encrypted levels do not confirm the clear ones)");
                return;
            }
            bool wasNearby = pair.Nearby;
            bool wasOpen = pair.LidOpen;
            bool wasBudInCase = pair.BudInCase;
            bool streamChanged = pair.Stream != stream || pair.Scores != scores;
            pair.Scores = scores;
            pair.Stream = stream;
            // The same absence interval used for expiry must have elapsed under
            // this scan. A startup snapshot or a repeated packet is not an arrival.
            bool activeArrival = !pair.Present && _hostScore is >= 6 && Environment.TickCount64 - _scanStart >= GoneMs;
            changed = Update(pair, data, model, batteries);
            opportunity = pair.Cycle.Observe(pair.LidOpen, Proximity.AreBothInCase(data), pair.LinkUp, stream,
                worn: new Proximity.BudStatus(data[5]).BothWorn && !pair.BudInCase, host: _hostScore ?? 2, scores: scores,
                activeArrival: activeArrival, status: Proximity.HasRoleLocations(data)
                    ? new Proximity.BudStatus(data[5]) : null, now: Environment.TickCount64);
            if (opportunity != null && pair.Cycle.Restoring)
                Log.Info("nearby", "Primary changed after idle departure, offering silent rejoin");
            if (opportunity != null) prepare = pair.Address;
            if (streamChanged || opportunity != null)
                Log.Info("nearby", $"{Mac.Format(pair.Address)}: sources={stream >> 2}, audio={stream & 3}, scores={scores:X2}, host={_hostScore}, activeArrival={activeArrival}, prepare={opportunity != null}");
            // Reuse verified advertisements even when a closed lid hides the connection offer.
            if (!pair.LinkUp && pair.LastBattery != batteries)
            {
                batteryAddress = pair.Address;
                pair.LastBattery = report = batteries;
            }
            if (pair.LinkUp) pair.LastBattery = default;
            nearbyChanged = pair.Nearby != wasNearby || wasBudInCase != pair.BudInCase;
            if (((!wasOpen && pair.LidOpen) || (wasBudInCase && !pair.BudInCase)) && Models.FromModelNumber(pair.ModelNumber)?.SingleBattery != true)
            {
                caseOpened = pair.Address;
            }
            if (changed)
            {
                Publish();
            }
        }
        Raise(changed, nearbyChanged);
        if (opportunity != null) PreparationOffered?.Invoke(prepare, opportunity);
        if (batteryAddress != 0) BatteryChanged?.Invoke(batteryAddress, report);
        if (caseOpened != 0)
        {
            CaseOpened?.Invoke(caseOpened);
        }
    }

    // Under _lock.
    private static void CountAndLog(ref int count, ref long windowStart, string what)
    {
        long now = Environment.TickCount64;
        if (count++ == 0)
        {
            windowStart = now;
        }
        if (now - windowStart >= MissLogIntervalMs)
        {
            Log.Info("nearby", $"{count} proximity adverts {what} in the last {now - windowStart} ms");
            count = 0;
        }
    }

    private Pair? Resolve(ulong address)
    {
        foreach (Pair pair in _pairs.Values)
        {
            if (Proximity.Resolves(pair.IrkCipher, address))
            {
                return pair;
            }
        }
        return null;
    }

    // Under _lock. model and batteries come from HandleAdvert's check of the advert.
    private bool Update(Pair pair, ReadOnlySpan<byte> data, AirPodsModel model, PodBatteries batteries)
    {
        pair.LastSeen = Environment.TickCount64;
        bool arrived = !pair.Present;
        if (arrived)
        {
            Log.Info("nearby", $"{Mac.Format(pair.Address)} arrived (adverts seen), linkUp={pair.LinkUp}");
            pair.Present = true;
            // Every other present pair expires earlier, so an armed timer is already due first.
            if (!_expiryArmed)
            {
                _expiryArmed = true;
                _expiry.Change(GoneMs, Timeout.Infinite);
            }
        }
        bool wasOpen = pair.LidOpen;
        pair.LidOpen = Proximity.IsLidOpen(data);
        bool budInCase = Proximity.IsBudInCase(data);
        if (arrived || wasOpen != pair.LidOpen || pair.LastBudStatus != data[5])
        {
            pair.LastBudStatus = data[5];
            var status = new Proximity.BudStatus(data[5]);
            string roles = Proximity.HasRoleLocations(data)
                ? $", sender={(status.SenderLeft ? "L" : "R")}, primary={(status.PrimaryLeft ? "L" : "R")}, locations={status.PrimaryLocation}/{status.SecondaryLocation}"
                : "";
            Log.Info("nearby", $"{Mac.Format(pair.Address)} lid bit={(pair.LidOpen ? "open" : "closed")}, bud in case={budInCase}, linkUp={pair.LinkUp}, status={data[5]:X2}, lid={data[8]:X2}, stream={data[10]:X2}{roles}");
        }
        pair.BudInCase = budInCase;
        pair.InClosedCase = !pair.LidOpen && Proximity.AreBothInCase(data);
        if (pair.Offer is { } offer)
        {
            if (!offer.Model.SingleBattery && !pair.LidOpen && offer.State != OfferState.Connecting)
            {
                Log.Info("nearby", $"offer {Mac.Format(pair.Address)} removed: lid closed (was {offer.State})");
                pair.Offer = null;
                return true;
            }
            if (pair.LinkUp || batteries == offer.Batteries)
            {
                return false;
            }
            pair.Offer = offer with { Batteries = batteries };
            return true;
        }
        if (pair.LinkUp)
        {
            return false;
        }
        // AirPods Max have no lid or case signal: offered on arrival (after 45 s unseen). Others: lid opening with a bud in the case.
        if (model.SingleBattery ? !arrived : (!pair.LidOpen || wasOpen || !budInCase))
        {
            return false;
        }
        pair.Offer = new NearbyOffer(pair.Address, pair.Name, model, batteries, OfferState.Offer);
        Log.Info("nearby", $"offer {Mac.Format(pair.Address)} created ({model.Name})");
        return true;
    }

    private void OnExpiry()
    {
        bool changed = false;
        bool nearbyChanged = false;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            long next = long.MaxValue;
            foreach (Pair pair in _pairs.Values)
            {
                if (!pair.Present)
                {
                    continue;
                }
                long due = pair.LastSeen + GoneMs;
                if (due > now)
                {
                    next = Math.Min(next, due);
                    continue;
                }
                nearbyChanged |= pair.Nearby;
                pair.Present = false;
                pair.Cycle.LostSight();
                pair.LidOpen = false;
                Log.Info("nearby", $"{Mac.Format(pair.Address)} gone (no adverts for 45 s), offer={pair.Offer?.State.ToString() ?? "none"}");
                if (pair.Offer is { State: OfferState.Offer or OfferState.Failed })
                {
                    pair.Offer = null;
                    changed = true;
                }
            }
            _expiryArmed = next != long.MaxValue;
            if (_expiryArmed)
            {
                _expiry.Change(next - now, Timeout.Infinite);
            }
            if (changed)
            {
                Publish();
            }
        }
        Raise(changed, nearbyChanged);
    }

    // CM notification thread.
    private void OnLinkChanged(ulong address, bool up)
    {
        bool changed = false;
        bool nearbyChanged = false;
        lock (_lock)
        {
            if (_pairs.TryGetValue(address, out Pair? pair))
            {
                bool wasNearby = pair.Nearby;
                changed = SetLinkUp(pair, up);
                nearbyChanged = pair.Nearby != wasNearby;
            }
            if (changed)
            {
                Publish();
            }
        }
        Raise(changed, nearbyChanged);
        // Keep a healthy watcher across ACL transitions.
        if (up && _scanStopped)
        {
            ThreadPool.QueueUserWorkItem(static s => s.RestartScan("link up"), this, preferLocal: false);
        }
    }

    // Under _lock. A link that comes up ends a connect wait; an idle or failed offer disappears (connected to Windows).
    private static bool SetLinkUp(Pair pair, bool up)
    {
        if (pair.LinkUp != up)
        {
            Log.Info("nearby", $"{Mac.Format(pair.Address)} link {(up ? "up" : "down")}, connect waiting={pair.Attempt is not null}, offer={pair.Offer?.State.ToString() ?? "none"}");
        }
        // Refresh can repeat an unchanged link while the case is already closed.
        if (up && !pair.LinkUp) pair.Cycle.Linked();
        pair.LinkUp = up;
        if (!up)
        {
            return false;
        }
        if (pair.Offer is { State: OfferState.Offer or OfferState.Failed } offer)
        {
            Log.Info("nearby", $"offer {Mac.Format(pair.Address)} removed: link up (was {offer.State})");
            pair.Offer = null;
            return true;
        }
        return false;
    }

    // Pairs = paired AirPods with proximity keys. Serialized so an older device list never overwrites a newer one.
    private void Refresh()
    {
        bool changed = false;
        bool nearbyChanged = false;
        lock (_refreshLock)
        {
            List<KnownDevice> devices = _connections.GetDevices();
            lock (_lock)
            {
                int generation = ++_generation;
                bool keysChanged = false;
                foreach (KnownDevice device in devices)
                {
                    if (_connections.Settings.GetKeys(device.Address) is not { } keys)
                    {
                        continue;
                    }
                    if (!_pairs.TryGetValue(device.Address, out Pair? pair))
                    {
                        Log.Info("nearby", $"pair {Mac.Format(device.Address)} added (has keys), linkUp={device.LinkUp}");
                        pair = new Pair(device.Address);
                        _pairs.Add(device.Address, pair);
                    }
                    if (pair.SetKeys(keys))
                    {
                        keysChanged = true;
                    }
                    pair.Generation = generation;
                    pair.ModelNumber = device.ModelNumber;
                    if (pair.Name != device.Name)
                    {
                        pair.Name = device.Name;
                        if (pair.Offer is { } offer)
                        {
                            pair.Offer = offer with { Name = device.Name };
                            changed = true;
                        }
                    }
                    bool wasNearby = pair.Nearby;
                    changed |= SetLinkUp(pair, device.LinkUp);
                    nearbyChanged |= pair.Nearby != wasNearby;
                }
                foreach (Pair pair in _pairs.Values)
                {
                    if (pair.Generation != generation)
                    {
                        Log.Info("nearby", $"pair {Mac.Format(pair.Address)} removed (unpaired or keys gone)");
                        _pairs.Remove(pair.Address);
                        pair.CancelConnect();
                        pair.Dispose();
                        changed |= pair.Offer is not null;
                        nearbyChanged |= pair.Nearby;
                        keysChanged = true;
                    }
                }
                if (keysChanged)
                {
                    _resolved.Clear();
                }
                if (changed)
                {
                    Publish();
                }
            }
        }
        Raise(changed, nearbyChanged);
    }

    // Outside _lock.
    private void Raise(bool offersChanged, bool nearbyChanged)
    {
        if (offersChanged)
        {
            OffersChanged?.Invoke();
        }
        if (nearbyChanged)
        {
            NearbyChanged?.Invoke();
        }
    }

    // Under _lock.
    private void Publish()
    {
        int count = 0;
        foreach (Pair pair in _pairs.Values)
        {
            if (pair.Offer is not null)
            {
                count++;
            }
        }
        var offers = new NearbyOffer[count];
        int i = 0;
        foreach (Pair pair in _pairs.Values)
        {
            if (pair.Offer is { } offer)
            {
                offers[i++] = offer;
            }
        }
        Volatile.Write(ref _offers, offers);
    }

    // All members are used under _lock.
    private sealed class Pair(ulong address) : IDisposable
    {
        private ProximityKeys? _keys;

        public ulong Address { get; } = address;
        public Aes IrkCipher { get; private set; } = null!;
        public Aes EncCipher { get; private set; } = null!;
        public string Name { get; set; } = "";
        public string? ModelNumber { get; set; }
        public bool LinkUp { get; set; }
        public bool Present { get; set; }
        public bool LidOpen { get; set; }
        public byte? LastBudStatus { get; set; }
        /// <summary>Last advert's bud-in-case flag.</summary>
        public bool BudInCase { get; set; }
        /// <summary>Last advert: lid closed with both buds in the case (the case sends a short burst, then goes silent).</summary>
        public bool InClosedCase { get; set; }
        public long LastSeen { get; set; }
        public int Generation { get; set; }
        public NearbyOffer? Offer { get; set; }
        public PodBatteries LastBattery { get; set; }
        public byte? Stream { get; set; }
        public byte? Scores { get; set; }
        public CaseCycle Cycle { get; } = new();
        public bool Nearby => Present && !LinkUp && !InClosedCase && Stream != 0;
        public CancellationTokenSource? Attempt { get; set; }

        /// <summary>False when <paramref name="keys"/> is the instance already in use (SettingsStore replaces it on change).</summary>
        public bool SetKeys(ProximityKeys keys)
        {
            if (ReferenceEquals(_keys, keys))
            {
                return false;
            }
            Dispose();
            Cycle.Reset();
            _keys = keys;
            IrkCipher = Proximity.CreateIrkCipher(keys.Irk);
            EncCipher = Proximity.CreateCipher(keys.EncKey);
            return true;
        }

        public void CancelConnect()
        {
            Attempt?.Cancel();
            Attempt = null;
        }

        public void Dispose()
        {
            IrkCipher?.Dispose();
            EncCipher?.Dispose();
        }
    }
}
