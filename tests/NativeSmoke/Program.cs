using System.Text.Json;
using System.Threading.Channels;
using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Core;
using AirPodsUtility.Host.Ui;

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
    store.Set(address, HostSettings.Default with { MicMode = MicMode.WideSpectrum, LowLatency = true });
    store.SetEarDetection(address, false);
    store.SetMicSide(address, MicSide.Left);
    store.SetStemModes(address, StemModes.Transparency | StemModes.NoiseCancellation);
    foreach (string position in new[] { "taskbar", "topLeft", "topCenter", "topRight", "bottomLeft", "bottomCenter", "bottomRight" })
    {
        store.SetUi(store.Ui with { HideTray = false, OverlayDisabled = true, OverlayPosition = position });
        var loaded = OpenStore();
        if (loaded.Ui != store.Ui || !loaded.Get(address).LowLatency || loaded.Get(address).MicMode != MicMode.WideSpectrum ||
            loaded.GetEarDetection(address) || loaded.GetMicSide(address) != MicSide.Left ||
            loaded.GetStemModes(address) != (StemModes.Transparency | StemModes.NoiseCancellation) ||
            File.ReadAllText(file).Contains("\"mic\"", StringComparison.Ordinal))
            throw new InvalidOperationException("Offline preferences did not round-trip");
    }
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
        MessageWriter.WriteState(w, new DeviceState(caps, caps, PodSettings.None) { Status = SessionStatus.Ready });
        view.Post(writer.End());
        view.Post("""{"type":"preview","page":"Headphones","expanded":true}""");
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
