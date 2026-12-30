using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Core;
using AirPodsUtility.Host.Ui;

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

    var frame = StandbyOutput.StartFrameOf(10);
    await Task.Delay(20, ct);
    if (unchecked(StandbyOutput.StartFrameOf(10) - frame) < 1)
        throw new InvalidOperationException("Standby USB clock did not advance");
    var migration = new MediaReturnGate(interrupted: true);
    if (migration.CanSample(260) || !migration.CanSample(1200) || migration.Accept(3) || migration.Accept(3) ||
        migration.Accept(0) || migration.Accept(0) || migration.Accept(3) || !migration.Accept(3))
        throw new InvalidOperationException("Migrated renderer is not a new playback edge");
    var pending = new MediaReturnGate();
    foreach (int i in new[] { 0, 0, 3, 3, 3 })
        if (pending.Accept(i, nearby: false)) throw new InvalidOperationException("Stale proximity return");
    if (!pending.Confirming || !pending.Accept(3) || pending.Accept(3))
        throw new InvalidOperationException("Late proximity lost or repeated the playback edge");
    foreach (int i in new[] { 0, 0, 3, 3, 0 })
        if (pending.Accept(i, nearby: false)) throw new InvalidOperationException("No fresh proximity");
    if (pending.Accept(0) || pending.Accept(3)) throw new InvalidOperationException("Revived a stopped player");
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
using var host = new HostWindow(() => { }, () => { }, _ => { });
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
    store.Set(address, HostSettings.Default with { MicMode = MicMode.WideSpectrum, LowLatency = true, ChargingNotificationPreference = false, ReconnectOnPlayback = true });
    store.SetEarDetection(address, false);
    store.SetMicSide(address, MicSide.Left);
    store.SetStemModes(address, StemModes.Transparency | StemModes.NoiseCancellation);
    foreach (string position in new[] { "taskbar", "topLeft", "topCenter", "topRight", "bottomLeft", "bottomCenter", "bottomRight" })
    {
        store.SetUi(store.Ui with { HideTray = false, OverlayDisabled = true, ExtraConnectionsDisabled = true, OverlayPosition = position });
        var loaded = OpenStore();
        if (loaded.Get(address).ChargingNotifications || !loaded.Get(address + 1).ChargingNotifications || !loaded.Get(address).ReconnectOnPlayback || loaded.Get(address + 1).ReconnectOnPlayback ||
            loaded.Ui != store.Ui || !loaded.Get(address).LowLatency || loaded.Get(address).MicMode != MicMode.WideSpectrum ||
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
        Aap.Apply(Aap.Setting(0x3B,1), state);
        if (state.Equalizer != (true,40,50,60) || state.MuteTwice != true || state.CallFlags != 0x20 || state.SwipeInterval != 0 ||
            state.Swipe != true || state.SleepDetection != false || state.ChargeLimit != true ||
            state.Serial != "ABC" || state.Firmware != "9B47" || Aap.Rename("猫")?[7] != 3 || Aap.Rename("a\0b") != null)
            throw new InvalidOperationException("Device settings parser");
        MessageWriter.WriteState(w, state);
        view.Post(writer.End());
        view.Post("""{"type":"preview","page":"Devices","testDevice":true}""");
        if ((await messages.Reader.ReadAsync(timeout.Token)).Type != "device") throw new InvalidOperationException("Device navigation");
        foreach (var section in new[] { "", "Audio & Routing", "Equalizer", "Controls & Gestures", "Accessibility", "Battery", "Advanced" })
            view.Post(JsonSerializer.Serialize(new { type = "preview", section }));
        view.Post("""{"type":"preview","page":"Hotkeys"}""");
        view.Post("""{"type":"preview","page":"Devices"}""");
        var offline = writer.Begin("devices");
        offline.WriteStartArray("devices");
        MessageWriter.WriteDevice(offline, device, "notConnected", null, HostSettings.Default, PodSettings.None, true, true, MicSide.Automatic);
        offline.WriteEndArray();
        offline.WriteNull("attached");
        view.Post(writer.End());
        view.Post("""{"type":"preview","testOffline":true}""");
        if ((await messages.Reader.ReadAsync(timeout.Token)).Type != "offline") throw new InvalidOperationException("Offline navigation");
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
