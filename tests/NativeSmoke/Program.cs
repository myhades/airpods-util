using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Core;
using AirPodsUtility.Host.Ui;
using RepairPolicy = AirPodsUtility.Service.RenderRepair;

// Synthetic reports must never enter the running client's diagnostic log.
Log.SetLevel("off");
EndpointChecks.Run();

static async Task TestPlaybackAsync(CancellationToken ct)
{
    const ulong address = 123;
    bool? active = false;
    int requests = 0;
    var render = new PlaybackEndpoints(id => id == address ? active : true, id =>
    {
        if (id != address) throw new InvalidOperationException("Wrong device");
        Interlocked.Increment(ref requests);
        return 0;
    });
    async Task WaitForRequest()
    {
        while (Volatile.Read(ref requests) == 0) await Task.Delay(1, ct);
    }

    // Hold the real preparation write slot across the playback edge.
    using (var release = new ManualResetEventSlim())
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = new PlaybackEndpoints(_ => active, _ =>
        {
            Interlocked.Increment(ref requests);
            entered.TrySetResult();
            release.Wait(ct);
            return 0;
        });
        async Task<bool> Prepare() => await shared.PrepareAsync(address, () => true) == 0;
        var preparing = Prepare();
        await entered.Task.WaitAsync(ct);
        var playback = shared.EnsureAsync(address, false, ct, once: true, preparation: preparing);
        release.Set();
        if (!await preparing || playback.IsCompleted) throw new Exception("Accepted profiles are not render readiness");
        active = true;
        shared.Notify();
        if (!await playback || requests != 1) throw new Exception("Playback did not share the preparation");
        active = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var manual = shared.EnsureAsync(address, false, stop.Token, preparation: preparing);
        stop.Cancel();
        try { await manual; throw new Exception("Promoted wait ignored cancellation"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (requests != 1) throw new Exception("Manual promotion reissued an accepted preparation");
        requests = 0;
    }
    Console.WriteLine("Passed in-flight preconnection promotion, single driver request and cancellation");
    var frame = StandbyOutput.StartFrameOf(10);
    await Task.Delay(20, ct);
    if (unchecked(StandbyOutput.StartFrameOf(10) - frame) < 1)
        throw new InvalidOperationException("Standby USB clock did not advance");
    var migration = new MediaReturnGate(interrupted: true);
    if (migration.CanSample(260) || !migration.CanSample(1200) || migration.Accept(3) || migration.Accept(3) ||
        migration.Accept(0) || migration.Accept(0) || migration.Accept(3) || !migration.Accept(3))
        throw new InvalidOperationException("Migrated renderer is not a new playback edge");
    var pending = new MediaReturnCycle(address);
    pending.Prepared();
    pending.BeginWatch();
    int watch = pending.Return(6000);
    if (pending.CanRequest(100, false, -6000) || pending.Connecting || pending.CanRequest(6000, true, -6000))
        throw new InvalidOperationException("Stale proximity must not start a connection or HUD");
    if (!pending.CanRequest(5999, true, -6000) || pending.Deadline != 6000 ||
        !pending.StartConnection(watch, 5999) || pending.StartConnection(watch, 5999))
        throw new InvalidOperationException("Late proximity lost or repeated the playback edge");
    pending.Pause(watch);
    if (!pending.Connecting || pending.Restored(6001)) throw new InvalidOperationException("Late endpoint after timeout");
    pending.Arm(watch);
    if (pending.Connecting || pending.CanRequest(6002, true, -6000) || pending.StartConnection(watch, 6002))
        throw new InvalidOperationException("Revived a stopped player");
    var gate = new MediaReturnGate();
    foreach (int intent in new[] { 3, 3, 3, -1, 3, 3, 0, 0, 1, 2, 4, 3, 1, 3 })
        if (gate.Accept(intent)) throw new InvalidOperationException("False media return");
    if (!gate.Accept(3) || gate.Accept(3)) throw new InvalidOperationException("Media return edge");
    foreach (int intent in new[] { 0, 3, 3, 0, 0, 1, 1, 2, 2, 4, 3 })
        if (gate.Accept(intent)) throw new InvalidOperationException("Standby without a new media edge");
    if (!gate.Confirming || !gate.Accept(3) || gate.Confirming) throw new InvalidOperationException("Lost media after notification");
    using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
    {
        budget.CancelAfter(2000);
        var returning = render.EnsureAsync(address, false, budget.Token, warmMs: 15, coldMs: 15, once: true);
        await WaitForRequest();
        budget.CancelAfter(3000);
        await Task.Delay(50, ct);
        if (returning.IsCompleted || requests != 1) throw new InvalidOperationException("Reissued playback request");
        active = true;
        render.Notify();
        if (!await returning || requests != 1) throw new InvalidOperationException("Lost promoted request");
        active = false;
    }
    requests = 0;
    var warm = render.EnsureAsync(address, true, ct);
    await WaitForRequest();
    render.Notify(); // Another endpoint changed. An accepted request is not an active endpoint.
    await Task.Delay(25, ct);
    if (warm.IsCompleted) throw new InvalidOperationException("Premature connected state");
    active = true;
    render.Notify();
    if (!await warm || !await render.EnsureAsync(address, true, ct) || requests != 1)
        throw new InvalidOperationException("Warm link recovery or redundant request");
    var unplug = render.WaitAsync(address, false, TimeSpan.FromSeconds(1), ct);
    active = false;
    render.Notify();
    if (!await unplug) throw new InvalidOperationException("Missed render unplug");
    var passive = render.WaitAsync(address, true, Timeout.InfiniteTimeSpan, ct);
    render.Notify();
    await Task.Delay(25, ct);
    if (passive.IsCompleted || requests != 1) throw new InvalidOperationException("Reattached while audio was off");
    active = true;
    render.Notify();
    if (!await passive || requests != 1) throw new InvalidOperationException("Missed external reconnect");
    active = false;
    requests = 0;
    var retry = new PlaybackEndpoints(_ => active, _ =>
    {
        if (++requests == 2) active = true;
        return -1; // Endpoint state wins even if a concurrent OS reconnect won the race.
    });
    if (!await retry.EnsureAsync(address, false, ct, coldMs: 20) || requests != 2)
        throw new InvalidOperationException("Cold retry failed");
    active = null;
    requests = 0;
    if (await render.EnsureAsync(address, true, ct, warmMs: 15, retryMs: 15) || requests != 2)
        throw new InvalidOperationException("Missing endpoint treated as success");
    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
    requests = 0;
    var cancelled = render.EnsureAsync(address, true, cancel.Token);
    await WaitForRequest();
    cancel.Cancel();
    try { await cancelled; throw new InvalidOperationException("Cancellation ignored"); }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    if (requests != 1) throw new InvalidOperationException("Retried after cancellation");
    const string node = @"BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&2027\4&3C2240C&0&00000000007B_C00000000";
    byte[] report = [4,0,4,0,0x1d,0,0,0,0,0,0, .. "Left pair\0A3065\0"u8];
    var otherNode = node.Replace("2027","2014").Replace("007B_", "007C_");
    if (!RepairPolicy.Recognize(report) || RepairPolicy.Recognize(report.AsSpan(0, report.Length - 1)) ||
        RepairPolicy.Match(address+1, "{1}." + otherNode) != otherNode ||
        RepairPolicy.Match(address, "{1}." + node.Replace("2027","FFFF")) != null ||
        RepairPolicy.Match(address, "{1}." + node, false) != null)
        throw new InvalidOperationException("AirPods identification");
    if (RepairPolicy.Match(address, "{1}." + node) != node ||
        RepairPolicy.Match(address+1, "{1}." + node) != null ||
        RepairPolicy.Match(address, "{1}." + node.Replace("110B","111E")) != null ||
        RepairPolicy.Match(address, "{1}." + node.Replace("004C","8087")) != null ||
        RepairPolicy.Match(address, "{1}." + node.Replace("3C2240C","*")) != null ||
        !RepairPolicy.Stable(30000, 1000, 2000, true, 0, 29500) ||
        RepairPolicy.Stable(30000, 29000, 2000, false, 0, 29500) ||
        RepairPolicy.Stable(30000, 1000, 29000, true, 0, 29500) ||
        RepairPolicy.Stable(30000, 1000, 2000, false, 31000, 29500) ||
        RepairPolicy.Stable(30000, 1000, 2000, false, 0, 27000))
        throw new InvalidOperationException("Render repair constraints");
    foreach (string scenario in new[] { "healthy", "cold", "unknown", "standby", "failed", "late", "stuck" })
    {
        int calls = 0, repairs = 0;
        bool? ready = scenario == "unknown" ? null : scenario == "healthy";
        var endpoints = new PlaybackEndpoints(_ => ready, _ =>
        {
            if (++calls == 2 && scenario == "late") ready = true;
            return scenario == "failed" ? -1 : 0;
        });
        await endpoints.EnsureAsync(address, scenario != "cold", CancellationToken.None, 2, 2, 2,
            scenario == "standby", _ => { ++repairs; ready = true; return Task.CompletedTask; }, 2);
        if (repairs != (scenario == "stuck" ? 1 : 0)) throw new InvalidOperationException($"Unexpected repair: {scenario}");
    }
    Console.WriteLine("Passed targeted render repair, timing, isolation and playback exclusions");
    Console.WriteLine("Passed render activation, unplug, unrelated events, bounded retries and cancellation");
}

// Simulate the service with a private message-mode pipe. Never connect to the radio.
static async Task TestChannelAsync(SettingsStore store, CancellationToken ct)
{
    if (ConnectionManager.HandshakeBudget(0).TotalMilliseconds != 1000 ||
        ConnectionManager.HandshakeBudget(1).TotalMilliseconds != 500 ||
        ConnectionManager.HandshakeBudget(2).TotalSeconds != 10)
        throw new InvalidOperationException("Bad handshake fallback");

    string name = $"AirPodsTest-{Guid.NewGuid():N}";
    await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Message,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
    var connected = server.WaitForConnectionAsync(ct);
    await client.ConnectAsync(ct);
    await connected;
    client.ReadMode = PipeTransmissionMode.Message;
    var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var player = new PlaybackGuard(1, _ => 99, handle =>
    {
        if (handle == 99) interrupted.TrySetResult();
        return 1;
    }, _ => { });
    await player.Refresh();
    await using var session = new AapSession(1, client, store, 0, player);
    async Task Expect(byte[] request)
    {
        byte[] buffer = new byte[128];
        int n = await server.ReadAsync(buffer, ct);
        if (!buffer.Take(n).SequenceEqual(request)) throw new InvalidOperationException("Unexpected control packet");
    }

    session.Start(TimeSpan.FromSeconds(6));
    await Expect(Aap.Handshake);
    var enable = session.ConfigureReturnAsync(true);
    await Expect([ServicePipes.MediaReturn, 1]);
    await enable;
    await server.WriteAsync(new byte[] { ServicePipes.DualHost, 1 }, ct);
    await server.WriteAsync(new byte[] { ServicePipes.LocalSource, 1 }, ct);
    while (!session.WindowsPlaying) await Task.Delay(1, ct);
    if (!session.DualHost) throw new InvalidOperationException("Missing dual-host marker");
    await server.WriteAsync(new byte[] { ServicePipes.LocalSource, 0 }, ct);
    while (session.WindowsPlaying) await Task.Delay(1, ct);
    var disable = session.ConfigureReturnAsync(false);
    await Expect([ServicePipes.MediaReturn, 0]);
    await disable;
    var silent = session.ProbeAsync();
    await Expect([4, 0, 4, 0, 7, 0]);
    await Expect([4, 0, 4, 0, 5, 0]);
    if (await silent) throw new InvalidOperationException("A pipe write is not a reply");
    var live = session.ProbeAsync();
    await Expect([4, 0, 4, 0, 7, 0]);
    await server.WriteAsync(new byte[] { ServicePipes.AapPacket, 4, 0, 4, 0, 8, 0, 1, 0, 1, 0 }, ct);
    if (!await live || !await session.ProbeAsync()) throw new InvalidOperationException("Missed control reply");
    await Expect(Aap.FeatureFlags); // Reusing the fresh reply must not send another query.
    await Expect(Aap.RequestNotifications(store.GetEarDetection(1)));
    var down = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var delayed = session.WaitForLossAsync(session.LastInboundMs, down.Task, ct);
    await server.WriteAsync(new byte[] { ServicePipes.AapPacket, 4, 0, 4, 0, 8, 0, 1, 0, 1, 0 }, ct);
    if (await delayed) throw new InvalidOperationException("Late reply should abort reconnect");
    var lost = session.WaitForLossAsync(session.LastInboundMs, down.Task, ct);
    await server.WriteAsync(new byte[] { ServicePipes.AapEnded, 0x8F, 4, 0, 0 }, ct);
    await session.Completion.WaitAsync(ct);
    await interrupted.Task.WaitAsync(ct);
    if (lost.IsCompleted) throw new InvalidOperationException("Channel end alone is not link loss");
    down.SetResult();
    if (!await lost) throw new InvalidOperationException("Missed confirmed link loss");
    Console.WriteLine("Passed silent, live, recent, delayed reply and confirmed link-loss tests");
}

static void TestOverlayAlerts()
{
    var gate = new ListeningAlert();
    var state = new DeviceState(0, 0, PodSettings.None) { Status = SessionStatus.Ready };
    void Wear(byte a, byte b, long time)
    {
        Aap.Apply([4, 0, 4, 0, 6, 0, a, b], state);
        if (state.LastEarChangeMs == 0) throw new Exception("Missing wear transition");
        state.LastEarChangeMs = time;
    }
    bool Change(ListeningMode mode, long time, bool max = false)
    {
        Aap.ApplySetting(Aap.Setting(Aap.ListeningModeId, (byte)mode), state);
        return gate.Observe(state, max, time);
    }

    const ListeningMode anc = ListeningMode.NoiseCancellation, pass = ListeningMode.Transparency;
    if (Change(anc, 0) || Change(pass, 1)) throw new Exception("Announced unknown wear state");
    Wear(0, 0, 10);
    if (Change(anc, 100) || !Change(pass, 1200) || gate.Take(state, false, 1440) != pass)
        throw new Exception("Stable two-bud change was lost");
    if (!Change(anc, 2000)) throw new Exception("Missing pending mode");
    Wear(4, 0, 2050); // motion after the mode packet, before an out-of-ear report
    if (gate.Take(state, false, 2240) != null) throw new Exception("Announced automatic removal");
    Wear(1, 0, 2300);
    if (Change(pass, 4000)) throw new Exception("Announced one-bud change");
    Wear(0, 0, 5000);
    if (Change(anc, 5200) || gate.Observe(state, false, 7000) || gate.Take(state, false, 7300) != null)
        throw new Exception("Replayed suppressed reinsertion");
    Wear(0, 2, 8000);
    if (Change(pass, 9000)) throw new Exception("Announced with a bud in the case");
    gate.Reset();
    if (Change(pass, 9200, true) || !Change(anc, 9300, true) || gate.Take(state, true, 9300) != anc)
        throw new Exception("AirPods Max mode notification failed");

    void Conversation(byte level) => Aap.Apply([4,0,4,0,0x4B,0,2,0,1,level], state);
    Wear(0, 0, 0);
    long tick = Environment.TickCount64;
    if (!Change(pass, tick)) throw new Exception("Missing pending transparency");
    Conversation(1);
    Conversation(11);
    if (gate.Take(state, false, tick + 240) != null) throw new Exception("Announced conversation start");
    Conversation(8);
    Conversation(9);
    tick = Environment.TickCount64;
    if (Change(anc, tick) || !Change(pass, tick + 500) || gate.Take(state, false, tick + 740) != pass)
        throw new Exception("Conversation restoration or following manual change");
    Conversation(1);
    if (Change(anc, tick + 800)) throw new Exception("Announced mid-conversation mode");
    state.PushListeningMode((byte)pass);
    state.ReportListeningMode((byte)pass);
    if (!gate.Observe(state, false, tick + 900) || gate.Take(state, false, tick + 1140) != pass)
        throw new Exception("Suppressed an explicit listening request");
    Conversation(9);

    static Battery Bud(byte pct) => new(pct, BatteryStatus.Discharging);
    var full = new FullChargeAlert();
    static Battery Charging(byte n) => new(n, BatteryStatus.Charging);
    if (full.Observe(Bud(100), Bud(100), default) ||
        full.Observe(Charging(98), Charging(90), default) ||
        full.Observe(Charging(100), default, default) ||
        !full.Observe(Charging(100), Bud(100), default) ||
        full.Observe(Bud(100), Bud(100), default) ||
        full.Observe(default, default, Charging(99)) ||
        !full.Observe(default, default, Bud(100)))
        throw new InvalidOperationException("Charging completion transition");
    var low = new LowBatteryAlert();
    foreach (var (percent, alert) in new (byte, bool)[]
        { (22, false), (20, true), (20, false), (15, false), (10, true), (7, false), (5, true), (1, false) })
    {
        if (low.Observe(Bud(43), Bud(percent), default, default).HasValue != alert)
            throw new Exception($"Incorrect low battery transition at {percent}%");
    }
    low.Reset();
    if (low.Observe(Bud(15), new(8, BatteryStatus.Charging), default, default) != (false, 15) ||
        low.Observe(Bud(15), Bud(8), default, default) != (false, 8) ||
        low.Observe(Bud(9), Bud(7), default, default) != null ||
        low.Observe(Bud(9), Bud(7), default, Bud(5)) != (true, 5))
        throw new Exception("Low battery aggregation failed");
    low.Reset();
    if (low.Observe(default, default, Bud(9), default) != (false, 9))
        throw new Exception("AirPods Max low battery failed");
    if (low.Observe(default, default, default, Bud(20)) != (true, 20) ||
        low.Observe(default, default, default, Bud(4)) != (true, 4) ||
        low.Observe(default, default, default, new(5, BatteryStatus.Charging)) != null ||
        low.Observe(default, default, default, Bud(9)) != (true, 9))
        throw new Exception("Case charging or skipped battery threshold failed");
    Console.WriteLine("Passed listening alerts across wear transitions and aggregate battery alerts");
}
TestOverlayAlerts();

// Use the actual host's pipe, codec, device and microphone presets without starting a radio, service or tray.
if (args is ["--render-state", var pair] && pair.Length == 12 &&
    ulong.TryParse(pair, System.Globalization.NumberStyles.HexNumber, null, out var addressToInspect))
{
    Console.WriteLine(await Task.Run(() => DefaultOutputWatcher.DescribeRender(addressToInspect)));
    return;
}
if (args is ["--fc-replay", var filePath, var peerId, var sinceDate])
{
    FastConnectReplay.Run(filePath, peerId, DateTime.Parse(sinceDate, System.Globalization.CultureInfo.InvariantCulture));
    return;
}

if (args is ["--presence"])
{
    bool? present = null;
    using var listener = new HostWindow(() => { }, () => { }, _ => { }, score => present = score >= 6);
    long deadline = Environment.TickCount64 + 3000;
    while (present == null && Environment.TickCount64 < deadline)
    {
        System.Windows.Forms.Application.DoEvents();
        Thread.Sleep(10);
    }
    Console.WriteLine($"Session presence: {present}");
    if (!present.HasValue) throw new InvalidOperationException("Missing session presence notification");
    return;
}

if (args is ["--routing"])
{
    Log.SetLevel("off");
    DidChecks.Run();
    AudioChannelChecks.Run();
    var input = new AirPodsUtility.Host.Core.HostActivity();
    if (input.Sample(30000, 30000, true) != 2 || input.Sample(31000, 0, true) != 7 ||
        input.Sample(35999, 0, true) != 7 || input.Sample(36000, 0, true) != 6 ||
        input.Sample(61000, 25000, true) != 2 || input.Sample(541000, 505000, true) != 1)
        throw new Exception("Input score baseline / critical interval / inactivity");
    foreach (var (localScore, stream, scores, expected) in new (byte, byte, byte?, bool)[] {
        (6,4,0x06,true), (6,5,0x60,true), (6,4,0x11,false), (6,6,0x06,false),
        (6,8,0x11,true), (6,8,0x12,true), (6,8,0x22,true), (6,8,0x26,true),
        (6,8,0x66,false), (7,8,0x66,true), (7,8,0x67,false), (7,8,0x77,false),
        (6,9,0x16,true), (6,9,0x26,false), (7,9,0x66,false), (7,10,0x16,false),
        (2,8,0x11,false), (7,8,null,false), (7,8,0x06,false), (7,8,0xF1,false),
        (6,8,0x18,false), (7,12,0x16,false) })
    {
        byte? reversed = scores is byte v ? (byte)((v >> 4) | ((v & 15) << 4)) : null;
        foreach (byte? pairScore in new[] { scores, reversed })
        {
            var occupied = new AirPodsUtility.Host.Nearby.CaseCycle();
            object? Sight() => occupied.Observe(false, false, false, stream, true, localScore, pairScore);
            if (Sight() != null || Sight() != null) throw new Exception("Startup is not a request");
            occupied.Activity(true);
            if ((Sight() != null) != expected || Sight() != null)
                throw new Exception($"Qualification localScore={localScore}, stream={stream}, scores={pairScore:X2}");
        }
    }
    var waiting = new AirPodsUtility.Host.Nearby.CaseCycle();
    object? SamplePair(byte state, byte? scores, byte host = 6) =>
        waiting.Observe(false, false, false, state, true, host, scores);
    if (SamplePair(8, 0x66) != null || SamplePair(8, 0x26) == null || SamplePair(8, 0x62) != null)
        throw new Exception("High should join once when a peer falls to Low");
    SamplePair(8, null);
    if (waiting.Opportunity != null || SamplePair(8, 0x26) != null)
        throw new Exception("Uncertain report rearmed a previous request");
    SamplePair(9, 0x26);
    if (waiting.Opportunity != null || SamplePair(9, 0x16) == null)
        throw new Exception("A2DP with an idle peer");
    waiting.Linked();
    if (SamplePair(8, 0x12) != null || SamplePair(8, 0x66) != null || SamplePair(8, 0x16) != null)
        throw new Exception("Eviction triggered immediate re-entry");
    waiting.Activity(true);
    if (SamplePair(8, 0x67, 7) != null || SamplePair(8, 0x66, 7) == null)
        throw new Exception("Max should join after the other Max drops to High");
    Console.WriteLine("Passed Smart Routing score pairs, playback, sustained input and eviction");
    waiting.Activity(true);
    waiting.LostSight();
    if (SamplePair(8, 0x12) != null) throw new Exception("Visibility gap retained user intent");
    waiting.ManualDisconnect();
    SamplePair(8, 0x12);
    waiting.Activity(true);
    if (SamplePair(8, 0x12) != null) throw new Exception("Activity undid explicit disconnect");
    waiting = new AirPodsUtility.Host.Nearby.CaseCycle();
    if (SamplePair(4, 0x06) != null || SamplePair(4, 0x06) != null)
        throw new Exception("Startup preconnected to occupied device");
    waiting.LostSight();
    if (waiting.Observe(false, false, false, 5, true, 6, 0x06, activeArrival: true) == null ||
        SamplePair(5, 0x60) != null)
        throw new Exception("Sustained High should join a newly arrived single source once");
    var arrival = new AirPodsUtility.Host.Nearby.CaseCycle();
    if (arrival.Observe(true, false, false, 0, activeArrival: true) == null ||
        arrival.Observe(true, false, false, 0) != null)
        throw new Exception("Fresh open arrival must prepare exactly once");
    arrival.LostSight();
    if (arrival.Observe(false, false, false, 0, worn: true, activeArrival: true) == null)
        throw new Exception("New worn arrival missed");
    foreach (byte? state in new byte?[] { null, 1, 4, 8, 12 })
    {
        arrival.LostSight();
        if (arrival.Observe(true, false, false, state, worn: true, activeArrival: true) != null ||
            (arrival.Observe(true, false, false, 0, worn: true) != null) != (state == 4))
            throw new Exception("Only the departure of the sole other host may qualify independently");
    }
    arrival.ManualDisconnect();
    arrival.LostSight();
    if (arrival.Observe(true, false, false, 0, activeArrival: true) != null)
        throw new Exception("Arrival undid explicit disconnect");
    var opening = new AirPodsUtility.Host.Nearby.CaseCycle();
    if (opening.Observe(true, false, false, 0) != null)
        throw new InvalidOperationException("Startup sighting triggered preparation");
    foreach (byte? state in new byte?[] { null, 1, 4, 8, 12 })
    {
        opening.Observe(false, true, false, 0);
        if (opening.Observe(true, true, false, state) != null ||
            opening.Observe(true, false, false, 0) != null)
            throw new InvalidOperationException("Busy, ambiguous or later idle report triggered preparation");
    }
    opening.Observe(false, true, false, 0);
    if (opening.Observe(true, true, false, 0) == null ||
        opening.Observe(true, false, false, 0) != null)
        throw new InvalidOperationException("Expected one request per opening");
    opening.Observe(true, false, false, 4);
    if (opening.Opportunity != null) throw new InvalidOperationException("Stale opportunity after host joined");
    opening.Observe(false, true, false, 0);
    opening.Reset();
    if (opening.Observe(true, true, false, 0) != null) throw new InvalidOperationException("Radio restart");
    opening.Observe(false, true, true, 0);
    if (opening.Observe(true, true, true, 0) != null || opening.Observe(true, false, false, 0) != null)
        throw new InvalidOperationException("Drop after opening must not re-page");
    opening.Reset();
    opening.Observe(true, false, false, 0, worn: true, host: 1);
    opening.Activity(true);
    if (opening.Observe(true, false, false, 0, worn: true, host: 6) == null ||
        opening.Observe(true, false, false, 0, worn: true) != null)
        throw new InvalidOperationException("Host return should consume one fresh idle sighting");
    opening.Reset();
    opening.Observe(true, false, false, 0, worn: true, host: 1);
    opening.Activity(true);
    if (opening.Observe(true, false, false, 8, worn: true) != null ||
        opening.Observe(true, false, false, 0, worn: true) != null)
        throw new InvalidOperationException("Another source invalidates host return");
    opening.Reset();
    if (opening.Observe(true, true, false, 0) != null ||
        opening.Observe(true, false, false, 0, worn: true) == null)
        throw new InvalidOperationException("Wear after unseen closure");
    opening.Reset();
    if (opening.Observe(true, false, false, 4, worn: true) != null ||
        opening.Observe(true, false, false, 0, worn: true) == null)
        throw new InvalidOperationException("Sole remote host left");
    opening.Linked();
    opening.Observe(true, false, false, 4, worn: true);
    if (opening.Observe(true, false, false, 0, worn: true) != null)
        throw new InvalidOperationException("Local loss must not re-page");
    opening.ManualDisconnect();
    opening.Reset();
    opening.Observe(true, false, false, 0, worn: true, host: 1);
    opening.Activity(true);
    if (opening.Observe(true, false, false, 0, worn: true, host: 6) != null)
        throw new InvalidOperationException("Resume undid manual disconnect");
    opening.Observe(false, true, false, 0);
    if (opening.Observe(true, true, false, 0) == null)
        throw new InvalidOperationException("New case cycle did not release manual disconnect");
    var grace = new MediaReturnCycle(123);
    grace.Prepared();
    int retiring = grace.Retire();
    if (!grace.CanPrepare(false, true) || grace.CanPrepare(true, true) || grace.CanPrepare(false, false))
        throw new InvalidOperationException("Standby retirement confused a silent bud rejoin with ordinary preparation");
    if (!grace.CanFollowRender || !grace.BeginWatch() || grace.CanFollowRender)
        throw new InvalidOperationException("Volume owner lost during retirement or standby takeover");
    grace.Arm(retiring);
    if (grace.CanFollowRender) throw new InvalidOperationException("Stale retirement replaced active watch");
    grace.EndWatch();
    if (!grace.CanFollowRender) throw new InvalidOperationException("Physical volume listener not eligible");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await GuardChecks.RunAsync(deadline.Token);
    int observations = 0;
    var outage = new PlaybackEndpoints(_ => Interlocked.Increment(ref observations) == 1 ? false : null,
        _ => throw new InvalidOperationException());
    if (await outage.ObserveAsync(123, true, TimeSpan.FromMilliseconds(50), deadline.Token) != null)
        throw new InvalidOperationException("Failed final read must override an earlier inactive snapshot");
    var uncertain = new PlaybackEndpoints(_ => null, _ => throw new InvalidOperationException());
    if (await uncertain.ObserveAsync(123, true, TimeSpan.Zero, deadline.Token) != null ||
        await uncertain.WaitAsync(123, false, TimeSpan.Zero, deadline.Token))
        throw new InvalidOperationException("Failed snapshot was reported as unplugged");
    await TestPlaybackAsync(deadline.Token);
    return;
}
if (args is ["--battery-arc"])
{
    BatteryArcChecks.Run();
    return;
}
if (args is ["--spatial", ..])
{
    Log.SetLevel("off");
    await SpatialChecks.RunAsync(args[1..]);
    return;
}
if (args is ["--overlay-labels", var folder])
{
    var supported = Localization.Load(folder) ?? throw new Exception("Missing languages");
    if (!supported.Files.Keys.SequenceEqual(["de-DE", "en-US", "es-ES", "fr-FR", "ja-JP", "zh-CN", "zh-TW"]))
        throw new Exception("Unexpected UI language set");
    foreach (var (tag, expected) in new (string, string)[]
    {
        ("de_AT", "de-DE"), ("es-419", "es-ES"), ("es_MX", "es-ES"), ("fr-CA", "fr-FR"),
        ("ja", "ja-JP"), ("en-GB", "en-US"), ("zh", "zh-CN"), ("zh-SG", "zh-CN"),
        ("zh-Hans-HK", "zh-CN"), ("zh-Hant-CN", "zh-TW"), ("zh_Hant_TW", "zh-TW"),
        ("zh-HK", "zh-TW"), ("ZH_mo", "zh-TW"), ("it-IT", "en-US"), ("ar-SA", "en-US"),
        ("ko-KR", "en-US"), ("xx-ZZ", "en-US"), ("", "en-US")
    })
    {
        var resolved = supported.Resolve(tag);
        if (resolved.Code != expected || resolved.Rtl ||
            resolved.Text("lang.title") != supported.Resolve(expected).Text("lang.title") ||
            resolved.Overlay("Mac") != supported.Resolve(expected).Overlay("Mac"))
            throw new Exception($"Language mismatch for {tag}, expected {expected}");
    }
    if (!supported.SupportedLanguages(["it-IT", "fr-CA", "fr-FR", "zh-HK", "zh-MO", "en-AU", "en-US"])
        .SequenceEqual(["fr-FR", "zh-TW", "en-US"]))
        throw new Exception("Language picker did not filter or deduplicate regional variants");
    foreach (var code in supported.Files.Keys)
    {
        var language = supported.Resolve(code);
        foreach (var key in new[] { "low", "caseLow", "charged", "disconnected", "other", "iPhone", "Mac", "iPad", "Apple TV" })
        {
            string label = language.Overlay(key, "missing");
            if (string.IsNullOrWhiteSpace(label) || label == "missing" || label.EndsWith('…'))
                throw new Exception($"Missing or invalid overlay label {code}/{key}");
        }
        foreach (var key in new[] { "nc.off", "nc.adaptive", "nc.transparency", "nc.noiseCancellation" })
            if (language.Overlay(key, key) == key) throw new Exception($"Missing listening mode {code}/{key}");
    }
    if (supported.Resolve("zh-TW").Overlay("nc.adaptive") != "適應性模式" ||
        supported.Resolve("ja-JP").Overlay("Mac") != "Macに移動しました" ||
        supported.Resolve("en-US").Overlay("nc.off", "nc.off") != "Off")
        throw new Exception("Localized banner fallback failed");
    Console.WriteLine($"Passed overlay labels for {supported.Files.Count} locales");
    return;
}

var directory = Path.GetFullPath(args.Single());
foreach (int size in new[] { 16, 20, 24, 32, 40, 48, 64 })
{
    using var icon = TrayApp.LoadTrayIcon(directory, size);
    using var tray = new System.Windows.Forms.NotifyIcon { Icon = icon };
    if (tray.Visible || tray.Icon.Size != new System.Drawing.Size(size, size) || tray.Icon.Handle == 0)
        throw new InvalidOperationException($"Invalid tray icon at {size}px");
}
Console.WriteLine("Passed tray artwork at 100–400% scaling");
var presets = new[] { "gtcrn-vd", "dpdfnet2+appleInspired", "raw" };
if (!Enum.GetValues<MicMode>().Select(mode => MicPreset.For(mode).Id).SequenceEqual(presets)
    || MicPreset.For(MicMode.WideSpectrum).Create != null)
    throw new InvalidOperationException("Microphone preset mismatch");
var files = Directory.GetFiles(Path.Combine(directory, "models"), "*.onnx").Select(Path.GetFileName).Order().ToArray();
if (!files.SequenceEqual(["dpdfnet2_48khz_hr.onnx", "fevd_gtcrn_spec.onnx"]))
    throw new InvalidOperationException("Unexpected microphone model files");
Console.WriteLine("Passed fixed microphone presets and published model inventory");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
// Exercise shortcut serialization without claiming any of the user's global keys.
var locales = Localization.Load(Path.Combine(directory, "locales")) ?? throw new Exception("Missing languages");
if (!locales.SupportedLanguages(["en-US", "zh-Hans-CN", "de-DE", "zh-CN", "xx-ZZ"]).SequenceEqual(["en-US", "zh-CN", "de-DE"]))
    throw new Exception("Language filtering failed");
Console.WriteLine("System language choices: " + string.Join(", ", locales.PreferredLanguages()));
using var host = new HostWindow(() => { }, () => { }, _ => { }, _ => { });
var keys = new Hotkeys(host);
keys.Pause(true);
keys.SetDevices([0x1234567890AB, 0x1234567890AC]);
const string target = "connection:1234567890AC";
const string other = "connection:1234567890AB";
var normalized = keys.Effective(new HotkeyConfig(new Dictionary<string, Shortcut>
{
    [target + ".toggle"] = new(67, 9), ["conversation.on"] = new(72, 9), ["conversation.off"] = new(74, 9)
}));
if (normalized.Count != 3) throw new InvalidOperationException("Shortcut binding lost");
keys.Apply(new Dictionary<string, Shortcut> { [target + ".on"] = new(78, 9), [other + ".on"] = new(78, 9) });
if (keys.StatusOf(target + ".on") != HotkeyStatus.Conflict || keys.StatusOf(other + ".on") != HotkeyStatus.Conflict)
    throw new InvalidOperationException("Two pairs would use the same connection shortcut");
keys.Apply(normalized);
var shortcuts = new MessageWriter();
MessageWriter.WriteHotkeys(shortcuts.Begin("hotkeys"), keys);
var shortcutJson = shortcuts.End();
using var snapshot = JsonDocument.Parse(shortcutJson);
var actions = snapshot.RootElement.GetProperty("hotkeys").GetProperty("items").EnumerateArray()
    .ToDictionary(item => item.GetProperty("action").GetString()!);
if (snapshot.RootElement.GetProperty("hotkeys").TryGetProperty("sounds", out _)
    || actions.Count != 18 || !actions.Keys.ToHashSet().SetEquals(keys.Actions)
    || actions.Keys.Any(id => Hotkeys.SettingOf(id) is not ("noise" or "mic" or "conversation" or target or other))
    || actions[other + ".toggle"].TryGetProperty("vk", out _)
    || actions[target + ".toggle"].GetProperty("vk").GetInt32() != 67
    || !Hotkeys.IsToggle([target + ".toggle"]) || !Hotkeys.IsToggle([target + ".on", target + ".off"])
    || Hotkeys.IsToggle([target + ".off"]))
    throw new InvalidOperationException("Shortcut catalog or toggle handling failed");
Console.WriteLine("Passed shortcut migration, device isolation and two-device conflicts");

// Exercise settings migration and disconnected edits only in a unique, temporary store.
var sandbox = Directory.CreateTempSubdirectory("AirPodsUtility-");
try
{
    var file = Path.Combine(sandbox.FullName, "settings.json");
    File.WriteAllText(file, """{"ui":{"headless":true}}""");
    SettingsStore OpenStore() => new(sandbox.FullName);
    var store = OpenStore();
    if (!store.Ui.HideTray || !store.Ui.Overlay || store.Ui.OverlayPosition != "topRight" || store.LoadFailed)
        throw new InvalidOperationException($"Settings read failed {store.Ui}");
    const ulong address = 0x1234567890AB;
    if (!store.Ui.ExtraConnections) throw new InvalidOperationException("Connection alerts must default on");
    if (!store.Get(address).ChargingNotifications || store.Get(address).ReconnectOnPlayback) throw new InvalidOperationException("New devices should not opt in");
    store.Set(address, HostSettings.Default with { MicMode = MicMode.WideSpectrum, LowLatencyMic = true, ChargingNotificationPreference = false, ReconnectOnPlayback = true });
    store.SetEarDetection(address, false);
    store.SetMicSide(address, MicSide.Left);
    store.SetStemModes(address, StemModes.Transparency | StemModes.NoiseCancellation);
    foreach (string position in new[] { "taskbar", "topLeft", "topCenter", "topRight", "bottomLeft", "bottomCenter", "bottomRight" })
    {
        store.SetUi(store.Ui with { LogLevel = "warning", HideTray = false, OverlayDisabled = true, ExtraConnectionsDisabled = true, OverlayPosition = position });
        var loaded = OpenStore();
        if (loaded.Get(address).ChargingNotifications || !loaded.Get(address + 1).ChargingNotifications || !loaded.Get(address).ReconnectOnPlayback || loaded.Get(address + 1).ReconnectOnPlayback ||
            loaded.Ui != store.Ui || !loaded.Get(address).LowLatencyMic || File.ReadAllText(file).Contains("\"lowLatency\"") || loaded.Get(address).MicMode != MicMode.WideSpectrum ||
            loaded.GetEarDetection(address) || loaded.GetMicSide(address) != MicSide.Left ||
            loaded.GetStemModes(address) != (StemModes.Transparency | StemModes.NoiseCancellation) ||
            File.ReadAllText(file).Contains("\"mic\"", StringComparison.Ordinal))
            throw new InvalidOperationException("Offline preferences did not round-trip");
    }
    DidChecks.Run();
    await GuardChecks.RunAsync(timeout.Token);
    await TestPlaybackAsync(timeout.Token);
    await TestChannelAsync(store, timeout.Token);
    Console.WriteLine("Passed offline settings, microphone and independent tray/overlay preferences");
}
finally { sandbox.Delete(recursive: true); }

for (int i = 0; i < 2; i++)
{
    var messages = Channel.CreateUnbounded<PageMessage>();
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var view = new NativeView("--main --capture", new SynchronizationContext(),
        (_, message) => messages.Writer.TryWrite(message), _ => done.TrySetResult(), directory);
    try
    {
        if ((await messages.Reader.ReadAsync(timeout.Token)).Type != "ready")
            throw new InvalidOperationException("Missing ready");
        var writer = new MessageWriter();
        var w = writer.Begin("init");
        w.WriteString("theme", i == 0 ? "light" : "dark");
        w.WriteBoolean("hideTray", true);
        var caps = Models.FromModelNumber("A3063")!.Capabilities;
        var device = new KnownDevice(0x1234567890AB, "测试 AirPods", "A3063", true, true, true, caps, IdleReason.None,
            StemModes.Transparency | StemModes.NoiseCancellation);
        w.WriteStartArray("devices");
        MessageWriter.WriteDevice(w, device, "connected", null, HostSettings.Default, PodSettings.None, true, true, MicSide.Automatic);
        w.WriteEndArray();
        w.WriteString("attached", Mac.Format(device.Address));
        var state = new DeviceState(caps, caps, PodSettings.None) { Status = SessionStatus.Ready };
        Aap.Apply([4,0,4,0,0x1d,0,0,0,0,0,0, .."Test\0A3063\0Apple\0ABC\091.123.29\0v2\0rev\0updater\0left\0right\09503472\0"u8], state);
        Aap.Apply([4,0,4,0,0x63,0,5,0,1,2,40,50,60], state);
        Aap.Apply([4,0,4,0,0x63,0,5,0,1,1,250,0,0], state);
        Aap.Apply(Aap.Setting(0x24,0x20,2), state);
        Aap.Apply(Aap.Setting(0x23,0), state);
        Aap.Apply(Aap.Setting(0x23,4), state);
        Aap.Apply(Aap.Setting(0x25,1), state);
        Aap.Apply(Aap.Setting(0x35,2), state);
        if (Aap.Apply(Aap.Setting(0x31,1), state) != DeviceChange.None)
            throw new InvalidOperationException("Unsupported in-case tone surfaced");
        if (!Aap.SupportsHold("A3065") || Aap.SupportsHold(null) || Aap.SupportsHold("A3053") ||
            HostSettings.Default.CustomHold || !(HostSettings.Default with { LeftHoldConversation = true }).CustomHold ||
            !Aap.RawHold(3,true).SequenceEqual(Aap.Setting(0x39,11)) || Aap.RawHold(15,false)[7] != 7 ||
            Aap.LongPressLeft([4,0,4,0,0x19,0,8,1]) != true || Aap.LongPressLeft([4,0,4,0,0x19,0,8,2]) != false ||
            Aap.LongPressLeft([4,0,4,0,0x19,0,8,0]) != null || Aap.LongPressLeft([4,0,4,0,0x19,0,8]) != null ||
            Enumerable.Range(5,3).Any(n => Aap.LongPressLeft([4,0,4,0,0x19,0,(byte)n,1]) != null))
            throw new InvalidOperationException("Long press handling");
        Aap.Apply(Aap.Setting(0x3B,1), state);
        if (state.Equalizer != (true,40,50,60) || state.MuteTwice != true || state.CallFlags != 0x20 || state.SwipeInterval != 0 ||
            state.Swipe != true || state.SleepDetection != false || state.ChargeLimit != true ||
            state.Serial != "ABC" || state.Firmware != "9B47" || Aap.Rename("猫")?[7] != 3 || Aap.Rename("a\0b") != null)
            throw new InvalidOperationException("Device settings parser");
        var snapshotSettings = state.GetPodSettings(PodSettings.None);
        var cache = Directory.CreateTempSubdirectory("AirPodsFeatureCache-");
        PodSettings remembered;
        try
        {
            SettingsStore OpenCache() => new(cache.FullName);
            OpenCache().SetPodSettings(device.Address, snapshotSettings);
            remembered = OpenCache().GetPodSettings(device.Address);
            var custom = HostSettings.Default with { RightHoldConversation = true };
            OpenCache().Set(device.Address, custom);
            var reloaded = OpenCache();
            if (reloaded.Get(device.Address) is not { RightHoldConversation: true, LeftHoldConversation: false } ||
                reloaded.Get(device.Address ^ 1UL).CustomHold)
                throw new InvalidOperationException("Per-device long press persistence");
        }
        finally { cache.Delete(true); }
        if (remembered != snapshotSettings || remembered.Equalizer?.Low != 40 || remembered.SleepDetection != false ||
            remembered.SwipeInterval != 0 || remembered.ChargeLimit != true || remembered.MuteTwice != true)
            throw new InvalidOperationException("Offline feature persistence");
        MessageWriter.WriteState(w, state);
        view.Post(writer.End());
        view.Post("""{"type":"preview","page":"Device","testDevice":true}""");
        if ((await messages.Reader.ReadAsync(timeout.Token)).Type != "device") throw new InvalidOperationException("Device navigation");
        foreach (var section in new[] { "", "Audio & Routing", "Equalizer", "Controls & Gestures", "Accessibility", "Battery", "Advanced" })
            view.Post(JsonSerializer.Serialize(new { type = "preview", section }));
        view.Post("""{"type":"preview","page":"Hotkeys"}""");
        view.Post("""{"type":"preview","page":"Device"}""");
        var offline = writer.Begin("devices");
        offline.WriteStartArray("devices");
        MessageWriter.WriteDevice(offline, device, "notConnected", null, HostSettings.Default, remembered, true, true, MicSide.Automatic);
        offline.WriteEndArray();
        offline.WriteNull("attached");
        view.Post(writer.End());
        view.Post("""{"type":"preview","testOffline":true}""");
        if ((await messages.Reader.ReadAsync(timeout.Token)).Type != "offline") throw new InvalidOperationException("Offline navigation");
        view.Post("""{"type":"devices","devices":[],"attached":null}""");
        view.Post("""{"type":"preview","testWelcome":true}""");
        if ((await messages.Reader.ReadAsync(timeout.Token)).Type != "welcome") throw new InvalidOperationException("Welcome");
        view.Post(shortcutJson);
        view.Post("""{"type":"preview","page":"Hotkeys"}""");
        view.Post("""{"type":"preview","page":"Settings"}""");
        view.Post("""{"type":"preview","toggleTray":true}""");
        var reply = await messages.Reader.ReadAsync(timeout.Token);
        if (reply.Type != "setHideTray" || reply.Value.GetBoolean())
            throw new InvalidOperationException($"Unexpected command {reply.Type}");
    }
    finally { view.Close(); }
    await done.Task.WaitAsync(timeout.Token);
    Console.WriteLine($"Passed native host handshake, settings command and shutdown ({i + 1}/2)");
}
