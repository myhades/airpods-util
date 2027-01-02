using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media.Imaging;
using static AirPodsUtility.App;

namespace AirPodsUtility;

// WinUI only lays out the foreground off screen. A separate layered window owns
// every visible pixel, including the transparent corners and the fade envelope.
internal sealed partial class Banner : Window
{
    private readonly Grid _root = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly StatusGlass _glass;
    private readonly DispatcherTimer _deadline = new();
    private int _queued;
    private readonly Stopwatch _motion = new();
    // Independent of the dwell timer, which restarts on a new status.
    private readonly Stopwatch _contentClock = Stopwatch.StartNew();
    private bool _running, _rendering, _animate;
    private readonly Windows.UI.ViewManagement.UISettings _settings = new();
    private JsonObject? _last;
    private string _position = "topRight";
    private (int X, int Y, int Width, int Height, bool Light)? _key;
    private int _revision;
    private bool _closed, _play, _ready, _holdOnly;
    private bool _fromBottom;
    private double _entryOffset;
    private double? _clickedAt;
    private (double Scale, double Y, double Alpha, float Focus) _exitPose;
    private JsonObject? _afterExit;
    private StatusHud.Content _shown;
    private bool _dismissed;
    private (double Scale, double Y, double Alpha, float Focus)? _resume;
    private InkTransition? _ink;
    private double _scale = 1, _dy, _opacity;
    // A listening-mode change starts to dismiss at four seconds. Keep the
    // longer connection and battery notifications on their original schedule.
    private double _dwell;
    // A connection has its own deadline in the client. A static pending
    // banner needs neither a render loop nor a second dismissal timer.
    private bool Pending => _last?.S("kind") == "connecting" && _clickedAt == null;
    private double ExitStart => _clickedAt ?? (Pending || _hovered ? double.PositiveInfinity : _dwell);
    private double Lifetime => ExitStart + (_animate ? StatusHud.FadeOutMs : 0);
    // Wake ahead of the exit so timer granularity cannot skip its first frames.
    private double ExitWake => ExitStart - 32;

    internal Banner()
    {
        var queue = DispatcherQueue;
        _glass = new StatusGlass(() =>
        {
            // The capture thread only signals a new material. Never queue a
            // backlog, wait on the UI thread, or access XAML from that thread.
            if (Interlocked.Exchange(ref _queued, 1) != 0) return;
            queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
            {
                Interlocked.Exchange(ref _queued, 0);
                if (_running && !_rendering) Refresh();
            });
        });
        _glass.Click = () => queue.TryEnqueue(DismissArrow);
        _glass.CloseClick = () => queue.TryEnqueue(() =>
        {
            if (!_closed && _ready && !_dismissed && _hovered) DismissStatus();
        });
        _pointer.Tick += (_, _) => CheckPointer();
        _deadline.Tick += (_, _) =>
        {
            _deadline.Stop();
            if (_running) Refresh();
        };
        Content = _root;
        AppWindow.IsShownInSwitchers = false;
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        Closed += (_, _) =>
        {
            _closed = true;
            StopClock();
            _glass.Dispose();
        };
    }

    private void DismissArrow()
    {
        if (_closed || _dismissed || !_ready || _last?.S("kind") != "moved" || _shown.Accessory != "return") return;
        Send(new { type = "takeBack", id = _last.S("id"), serial = _last.N("serial") });
        DismissStatus();
    }

    private void DismissStatus()
    {
        if (!_ready) { Finish(); return; }
        _dismissed = true;
        // On click the Mac badge is gone on the first new frame. Only
        // ordinary pointer leave plays the 350 ms badge fade.
        _glass.CloseBadge(0, false);
        _pointer.Stop();
        _glass.Actionable = false;
        ++_revision;
        if (!_animate) { Finish(); return; }
        if (_motion.Elapsed.TotalMilliseconds < ExitStart)
        {
            _exitPose = (_scale, _dy, _opacity, _glass.Focus);
            _clickedAt = _motion.Elapsed.TotalMilliseconds;
        }
        _motion.Start();
        _deadline.Stop();
        _running = true;
        Refresh();
    }

    private void StartClock()
    {
        _running = true;
        if (!Capture && !_dismissed) _pointer.Start();
        Schedule(_motion.Elapsed.TotalMilliseconds);
    }

    private void StopClock()
    {
        _pointer.Stop();
        if (!_running) return;
        _running = false;
        _deadline.Stop();
        SetRendering(false);
    }

    private void SetRendering(bool active)
    {
        if (_rendering == active) return;
        _rendering = active;
        if (active) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, object args)
    {
        if (_rendering) Refresh();
    }

    private void Schedule(double ms)
    {
        // Only animate on compositor frames. The deadline wakes a static HUD
        // for its exit and also bounds its lifetime if rendering is suspended.
        bool entering = _animate && !_holdOnly && ms + _entryOffset < StatusHud.FadeInMs;
        bool exiting = _animate && ms >= ExitWake;
        bool active = entering || exiting || CloseAnimating || _ink is { Animating: true };
        if (active == _rendering && _deadline.IsEnabled) return;
        SetRendering(active);
        double until = !_animate || exiting ? Lifetime : ExitWake;
        _deadline.Stop();
        if (double.IsPositiveInfinity(until)) return;
        _deadline.Interval = TimeSpan.FromMilliseconds(Math.Max(1, until - ms));
        _deadline.Start();
    }

    private void Refresh()
    {
        try { Tick(); }
        catch (System.Runtime.InteropServices.COMException e)
        {
            Send(new { type = "error", error = e.ToString() });
            Finish();
        }
    }

    private readonly List<double> _entryFrames = [], _exitFrames = [];
    private void Frame(double ms, bool exit, byte[]? foreground = null)
    {
        (_scale, _dy, _opacity) = exit ? StatusHud.ExitAt(ms) : StatusHud.EntryAt(ms);
        if (_fromBottom) _dy = -_dy;
        // The text resolves after the artwork, reaching full contrast at ~300 ms.
        _glass.Focus = exit ? 1 : (float)Math.Clamp((ms - 65) / 235, 0, 1);
        if (!exit && _resume is { } start)
        {
            var progress = _opacity;
            _scale = start.Scale + (1 - start.Scale) * progress;
            _dy = start.Y * (1 - progress);
            _opacity = start.Alpha + (1 - start.Alpha) * progress;
            _glass.Focus = start.Focus + (1 - start.Focus) * (float)progress;
            if (progress >= 1) _resume = null;
        }
        if (exit && _clickedAt.HasValue)
        {
            // A click during entry starts at the last presented pose.
            double remaining = (_scale - .9) / .1;
            _scale = .9 + (_exitPose.Scale - .9) * remaining;
            _dy = _exitPose.Y * remaining + (_fromBottom ? 3.6 : -3.6) * (1 - remaining);
            _opacity *= _exitPose.Alpha;
            _glass.Focus = _exitPose.Focus;
        }
        double now = _contentClock.Elapsed.TotalMilliseconds;
        if (_ink is { Animating: true }) foreground = _ink.At(now);
        _glass.Present(foreground, _scale, _dy, _opacity);
        if (!_dismissed) _glass.CloseBadge(CloseAlpha * _opacity, _hovered && !Capture);
        if (_play && (exit || ms < StatusHud.FadeInMs))
            (exit ? _exitFrames : _entryFrames).Add(_motion.Elapsed.TotalMilliseconds);
    }

    // Average premultiplied glyph and vector coverage once when the content
    // changes. The live desktop and all animation frames stay at native DPI.
    private static byte[] Resolve(byte[] source, int sw, int sh, int width, int height, bool light, bool moved, bool han, bool caseBattery)
    {
        // RenderAsync takes whole DIPs. At fractional scale factors its output
        // can differ by one pixel, so use the actual sample footprint.
        var result = new byte[width * height * 4];
        double sx = (double)sw / width, sy = (double)sh / height;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            double left = x * sx, right = left + sx, top = y * sy, bottom = top + sy;
            double b = 0, g = 0, r = 0, a = 0;
            for (int j = (int)top; j < bottom && j < sh; j++)
            for (int i = (int)left; i < right && i < sw; i++)
            {
                int p = (j * sw + i) * 4;
                if (source[p + 3] == 0) continue;
                double weight = (Math.Min(i + 1, right) - Math.Max(i, left)) *
                    (Math.Min(j + 1, bottom) - Math.Max(j, top)) / (sx * sy);
                b += weight * source[p];
                g += weight * source[p + 1];
                r += weight * source[p + 2];
                a += weight * source[p + 3];
            }
            // Only the buds need the measured lift. The case artwork
            // already carries its own light and dark appearance shading.
            if (!caseBattery && x < height * .92 && a > 0)
            {
                b += .53 * b * (1 - b / a);
                g += .53 * g * (1 - g / a);
                r += .53 * r * (1 - r / a);
            }
            // Secondary ink is a signed offset from the glass, encoded as
            // RGB with zero attenuation. The arc retains ordinary alpha.
            bool secondary = y >= height / 2 && x > height * .92 && x < width - height * .92;
            if ((secondary || !moved && x >= width - height * .92) &&
                Math.Abs(r - g) < .5 && Math.Abs(g - b) < .5)
            {
                // Match the measured grayscale coverage curve on glyph
                // edges. Keep solid strokes, the battery track and glass
                // unchanged. The gauge text fits inside its inner radius.
                double dx = (x + .5 - width) * 52 / height + 26;
                double dy = (y + .5) * 52 / height - 26;
                if (secondary || dx * dx + dy * dy < 13 * 13)
                {
                    double correction = secondary && han ? .35 : light ? .46 : .80;
                    double coverage = Math.Clamp(a / (light ? 102 : 77), 0, 1);
                    a *= 1 + correction * (1 - coverage);
                }
                r = g = b = a;
                a = 0;
            }
            int dst = (y * width + x) * 4;
            result[dst] = (byte)Math.Round(b);
            result[dst + 1] = (byte)Math.Round(g);
            result[dst + 2] = (byte)Math.Round(r);
            result[dst + 3] = (byte)Math.Round(a);
        }
        return result;
    }

    private void Tick()
    {
        double ms = _motion.Elapsed.TotalMilliseconds;
        if (ms >= Lifetime)
        {
            Frame(StatusHud.FadeOutMs, true);
            Finish();
            return;
        }
        if (ms >= ExitStart) Frame(ms - ExitStart, true);
        else Frame(!_animate || _holdOnly ? StatusHud.FadeInMs : ms + _entryOffset, false);
        Schedule(ms);
    }

    private void Finish()
    {
        StopClock();
        if (_play)
        {
            var intervals = _entryFrames.Zip(_entryFrames.Skip(1), (a, b) => b - a)
                .Concat(_exitFrames.Zip(_exitFrames.Skip(1), (a, b) => b - a)).Order().ToArray();
            Send(new { type = "motionComplete", elapsed = _motion.ElapsedMilliseconds,
                entry = _entryFrames.Count, exit = _exitFrames.Count,
                medianMs = intervals.ElementAtOrDefault(intervals.Length / 2),
                p95Ms = intervals.ElementAtOrDefault(intervals.Length * 95 / 100) });
            _entryFrames.Clear();
            _exitFrames.Clear();
        }
        if (!Capture && _last?.S("kind") == "moved")
            Send(new { type = "retireMove", id = _last.S("id"), serial = _last.N("serial") });
        _hovered = false;
        _closeFrom = 0;
        _closeChanged = -CloseDuration;
        _motion.Reset();
        ++_revision;
        _ready = _holdOnly = _play = false;
        _last = null;
        _ink = null;
        _clickedAt = null;
        _dismissed = false;
        _resume = null;
        _entryOffset = 0;
        _key = null;
        _root.Children.Clear();
        _glass.Dispose();
        var next = _afterExit;
        _afterExit = null;
        if (next != null && !_closed) Receive(next);
    }

    internal (int, int, byte[]) Snapshot()
    {
        var key = _key ?? throw new InvalidOperationException("No status layer");
        var pixels = new byte[key.Width * key.Height * 4];
        _glass.Present(null, _scale, _dy, _opacity, pixels);
        int lastRow = (key.Height - 1) * key.Width * 4;
        if (pixels[3] != 0 || pixels[key.Width * 4 - 1] != 0 || pixels[lastRow + 3] != 0 || pixels[^1] != 0 ||
            (_opacity == 0 && pixels.Any(p => p != 0)))
            throw new InvalidOperationException("Status layer leaked color outside the capsule");
        return (key.Width, key.Height, pixels);
    }

    private Task _captureReady = Task.CompletedTask;

    internal async Task<(int, int, byte[])> SnapshotAsync()
    {
        // An off-screen XAML render can take longer than one capture request,
        // especially during cold startup. Never return the preceding banner.
        Task render;
        do
        {
            render = _captureReady;
            await render;
        } while (render != _captureReady);
        // An animated capture starts at zero opacity. Sample inside
        // the entrance as the original playback test did.
        if (_play) await Task.Delay(350);
        return Snapshot();
    }

    internal async void Receive(JsonObject message)
    {
        var render = ReceiveAsync(message);
        if (Capture && message.S("type") is "status" or "battery" or "display" or "prefs")
            _captureReady = render;
        await render;
    }

    private async Task ReceiveAsync(JsonObject message)
    {
        string type = message.S("type");
        if (type == "dismissHome")
        {
            if (_afterExit?.S("id") == message.S("id")) _afterExit = null;
            if (!_dismissed && _last?.S("id") == message.S("id")) DismissStatus();
            return;
        }
        if (type == "endConnecting")
        {
            JsonObject? Terminal(JsonObject pending)
            {
                if (message.S("failure").Length == 0) return null;
                var failed = pending.DeepClone().AsObject();
                failed["kind"] = "connectionFailed";
                failed["detail"] = message.S("failure");
                return failed;
            }
            if (_afterExit?.S("kind") == "connecting" && _afterExit.S("id") == message.S("id"))
                _afterExit = Terminal(_afterExit);
            if (!_dismissed && Pending && _last?.S("id") == message.S("id"))
            {
                if (Terminal(_last) is { } failed) Receive(failed);
                else DismissStatus();
            }
            return;
        }
        if (Capture && type == "testGlass")
        {
            if (!StatusHud.NeedsGap('的', 'M') || !StatusHud.NeedsGap('s', '的') ||
                !StatusHud.NeedsGap('量', '2') || StatusHud.NeedsGap('的', ' ') ||
                StatusHud.NeedsGap('的', '，') || StatusHud.NeedsGap('降', '噪'))
                throw new InvalidOperationException("Unexpected Han/Latin spacing");
            foreach (string kind in new[] { "connected", "listening", "lowBattery", "charged", "connecting", "connectionFailed", "disconnected" })
            {
                var sample = new JsonObject { ["kind"] = kind, ["pct"] = 8,
                    ["battery"] = new JsonObject { ["left"] = new JsonObject { ["pct"] = 88 } } };
                bool ring = StatusHud.Create(sample, false).Children.OfType<ContentControl>().Any(c => c.Content is Grid);
                if (ring != (kind is not ("connecting" or "connectionFailed" or "disconnected"))) throw new InvalidOperationException($"Unexpected battery ring for {kind}");
            }
            var low = new JsonObject { ["kind"] = "lowBattery", ["pct"] = 10, ["art"] = "AirPods Pro 3",
                ["battery"] = new JsonObject { ["left"] = new JsonObject { ["pct"] = 82 } } };
            var buds = StatusHud.Describe(low);
            low["caseBattery"] = true;
            var box = StatusHud.Describe(low);
            if (!box.CaseBattery || box.Percent != 10 || box.Accessory != "gauge" ||
                box.Changes(buds) != InkPart.Art || buds.Changes(box) != InkPart.Art)
                throw new InvalidOperationException("Case battery source lost in banner");
            foreach (string model in new[] { "AirPods 1", "AirPods 2", "AirPods 3", "AirPods 4",
                "AirPods Pro 1", "AirPods Pro 2", "AirPods Pro 3" })
            {
                _ = new HudBuds(model, true, true);
                _ = new HudBuds(model, true, false);
            }
            if (StatusHud.Create(new JsonObject { ["kind"] = "connected" }, false).Children.OfType<ContentControl>().Any())
                throw new InvalidOperationException("Empty battery gauge before first report");
            var bounds = new Windows.Graphics.RectInt32(0, 0, 2560, 1600);
            var work = new Windows.Graphics.RectInt32(180, 0, 2380, 1600);
            string[] anchors = ["topLeft", "topCenter", "topRight", "bottomLeft", "bottomCenter", "bottomRight", "taskbar"];
            var points = anchors.Select(a => StatusHud.Position(a, bounds, work, 470, 104, 2)).ToArray();
            if (points.Distinct().Count() != 6 || points[6] != points[3] || points[1].X != 1135 ||
                points[0] != (205, 27) || points[5] != (2065, 1469) ||
                points.Any(p => p.X < 180 || p.X + 470 > 2560 || p.Y < 0 || p.Y + 104 > 1600))
                throw new InvalidOperationException("Bad work-area alignment");
            foreach (bool vertical in new[] { false, true })
            foreach (bool start in new[] { false, true })
            {
                var shown = StatusHud.TaskbarInset(bounds, vertical, start, 72);
                var hidden = StatusHud.TaskbarInset(bounds, vertical, start, 0);
                var a = StatusHud.Position(shown.Anchor, bounds, shown.Work, 470, 104, 2);
                var b = StatusHud.Position(hidden.Anchor, bounds, hidden.Work, 470, 104, 2);
                int delta = start ? 72 : -72;
                if (shown.Anchor != (vertical && start ? "bottomLeft" : !vertical && start ? "topRight" : "bottomRight"))
                    throw new InvalidOperationException("Bad clock corner");
                foreach (string center in new[] { "topCenter", "bottomCenter" })
                {
                    var c = StatusHud.Position(center, bounds, shown.Work, 470, 104, 2);
                    var d = StatusHud.Position(center, bounds, hidden.Work, 470, 104, 2);
                    if (c.X - d.X != (vertical ? delta / 2 : 0) || d.X != 1045)
                        throw new InvalidOperationException("Bad taskbar center");
                }
                if ((a.X-b.X, a.Y-b.Y) != (vertical ? (delta,0) : (0,delta)))
                    throw new InvalidOperationException("Bad taskbar reveal inset");
            }
            var entry = StatusHud.EntryAt(100);
            if (StatusHud.EntryAt(0).Alpha != 0 || Math.Abs(StatusHud.EntryAt(0).Y + 3.6) > .001 ||
                entry.Scale is < .93 or > .94 || entry.Alpha is < .26 or > .30 ||
                entry.Y is <= -3.6 or >= 0 || StatusHud.ExitAt(StatusHud.FadeOutMs).Alpha != 0 ||
                StatusHud.EntryAt(StatusHud.FadeInMs) != (1, 0, 1))
                throw new InvalidOperationException("Bad directional entrance");
            using var test = new StatusGlass();
            test.Start(40, 40, 470, 104, true);
            var pixels = new byte[470 * 104 * 4];
            foreach (double alpha in new[] { 1, .5, 0 })
            {
                test.Present(null, 1, 0, alpha, pixels);
                if (pixels[3] != 0 || pixels[^1] != 0 || pixels[(52 * 470 + 235) * 4 + 3] != Math.Round(alpha * 255) ||
                    (alpha == 0 && pixels.Any(p => p != 0))) throw new InvalidOperationException("Invalid layer alpha");
            }
            test.Present(null, 1, 0, 1, pixels);
            using var crossing = new StatusGlass();
            crossing.Start(40, 40, 470, 104, true, testBar: true);
            var moved = new byte[pixels.Length];
            crossing.Present(null, 1, 0, 1, moved);
            int middle = (52 * 470 + 235) * 4;
            if (pixels.AsSpan(middle, 3).SequenceEqual(moved.AsSpan(middle, 3)))
                throw new InvalidOperationException("Moving background did not reach the lens");
            for (int row = 16; row < 88; ++row)
            {
                int start = (row * 470 + 40) * 4;
                if (!pixels.AsSpan(start, 80 * 4).SequenceEqual(moved.AsSpan(start, 80 * 4)))
                    throw new InvalidOperationException("Centre movement changed a stationary part of the glass");
            }
            Send(new { type = "glass" });
            return;
        }
        if (StatusGlass.Measure && type == "stopMeasure") { Finish(); return; }
        if (Capture && type == "previewMotion")
        {
            Frame(message.N("ms"), message.B("exit"));
            return;
        }
        if (Capture && type == "testInk")
        {
            await _captureReady;
            Send(new { type = "ink", active = _ink?.Active.ToString(), detail = _shown.Detail });
            return;
        }
        if (Capture && type == "testArrow") { DismissArrow(); return; }
        if (Capture && type == "testHover") { Hover(message.B("hover")); return; }
        if (Capture && type == "testClose") { DismissStatus(); return; }
        if (_dismissed)
        {
            // A fast handoff can confirm before the 550 ms click exit ends.
            if (type == "status") _afterExit = message;
            if (type == "battery" && _afterExit != null && _afterExit.S("id") == message.S("id"))
                _afterExit["battery"] = message["battery"]?.DeepClone();
            return;
        }
        if (type == "battery")
        {
            if (_last == null || _last.S("id") != message.S("id") || _last.S("kind") is "lowBattery" or "charged" or "connecting" or "connectionFailed" or "disconnected" or "moved") return;
            var prior = StatusHud.Describe(_last);
            _last["battery"] = message["battery"]?.DeepClone();
            if (prior == StatusHud.Describe(_last))
                return;
        }
        else if (type == "status")
        {
            if (message.S("kind") is not ("connected" or "connecting" or "connectionFailed" or "disconnected" or "lowBattery" or "charged" or "listening" or "moved")) return;
            _last = message;
            _play = Capture && message.B("play");
        }
        else if (type is not ("display" or "prefs")) return;
        if (_last == null || _closed) return;
        int revision = ++_revision;
        if (message["position"] != null) _position = message.S("position");
        if (message["theme"] != null) _root.RequestedTheme = Theme(message.S("theme"));
        bool light = _root.RequestedTheme == ElementTheme.Light ||
            (_root.RequestedTheme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Light);
        var area = DisplayArea.Primary;
        double scale = Scale(this);
        int width = (int)Math.Round(StatusHud.Width * scale), height = (int)Math.Round(StatusHud.Height * scale);
        var (corner, workArea) = StatusHud.TaskbarArea(area.OuterBounds, area.WorkArea);
        string anchor = _position == "taskbar" ? corner : _position;
        var (x, y) = StatusHud.Position(anchor, area.OuterBounds, workArea, width, height, scale);
        _fromBottom = y > workArea.Y + workArea.Height / 2;
        // Continue presentation during layout. Hold a nearly expired banner
        // until its replacement is ready, so Finish cannot discard the new status.
        if (type == "status" && _ready && _motion.Elapsed.TotalMilliseconds + StatusHud.FadeOutMs >= ExitStart)
        {
            StopClock();
            _motion.Stop();
        }
        // Lay out at the sampling resolution before rasterisation. Enlarging
        // a small bitmap afterwards cannot recover the original glyph edges.
        _root.Width = StatusHud.Width * 4;
        _root.Height = StatusHud.Height * 4;
        AppWindow.ResizeClient(new((int)(_root.Width * Scale(this)), (int)(_root.Height * Scale(this))));
        AppWindow.Move(new(-16000, -16000));
        _root.Children.Clear();
        var content = StatusHud.Describe(_last);
        var face = StatusHud.Create(content, light);
        face.Width = StatusHud.Width;
        _root.Children.Add(new Viewbox { Child = face });
        if (!_ready) AppWindow.Show(false);
        _root.UpdateLayout();
        var bitmap = new RenderTargetBitmap();
        try
        {
            await bitmap.RenderAsync(_root, (int)_root.Width, (int)_root.Height);
            var buffer = await bitmap.GetPixelsAsync();
            if (_closed || revision != _revision) return;
            var ink = Resolve(buffer.ToArray(), bitmap.PixelWidth, bitmap.PixelHeight, width, height, light, _last.S("kind") == "moved",
                content.Detail.Any(StatusHud.Han), content.CaseBattery);
            _glass.VectorButton = content.Accessory == "return";
            if (_glass.VectorButton) ReturnArrow.Paint(ink, width, height);
            bool newSurface = _key != (x, y, width, height, light);
            if (newSurface)
            {
                _glass.Dispose();
                _glass.Start(x, y, width, height, light);
                _key = (x, y, width, height, light);
            }
            _animate = Capture ? _play : _settings.AnimationsEnabled;
            double previous = _motion.Elapsed.TotalMilliseconds;
            if (!_ready || type == "status" || !_running)
            {
                bool continueEntry = _ready && !_holdOnly && previous + _entryOffset < StatusHud.FadeInMs;
                _entryOffset = continueEntry ? previous + _entryOffset : 0;
                _holdOnly = _ready && !continueEntry && _opacity >= .9999 && _scale >= .9999;
                if (!continueEntry)
                    _resume = _ready && !_holdOnly ? (_scale, _dy, _opacity, _glass.Focus) : null;
                _dwell = _last.S("kind") switch { "listening" => 4000, "connectionFailed" => 3000, _ => 8533 };
                _motion.Restart();
            }
            double time = _motion.Elapsed.TotalMilliseconds;
            double now = _contentClock.Elapsed.TotalMilliseconds;
            if (newSurface || _ink == null)
            {
                _ink = new InkTransition(ink, width, height);
                if (content.Accessory == "gauge")
                    _ink.UpdateContent(ink, InkPart.Accessory, now, _animate, true, content.Percent, light);
            }
            else
                _ink.UpdateContent(ink, _shown.Changes(content), now, _animate,
                    content.Accessory == "gauge", content.Percent, light);
            _shown = content;
            _glass.Actionable = content.Accessory == "return" && !Capture;
            bool leaving = _animate && time >= ExitStart;
            Frame(leaving ? time - ExitStart : _animate && !_holdOnly ? time + _entryOffset : StatusHud.FadeInMs,
                leaving, _ink.Frame);
            _ready = true;
            if (!Capture || _play || StatusGlass.Measure) StartClock();
            if (StatusGlass.Measure) Send(new { type = "running", x, y, width, height });
        }
        catch (Exception e)
        {
            if (_closed || revision != _revision) return;
            Send(new { type = "error", error = e.ToString() });
            Finish();
        }
    }
}
