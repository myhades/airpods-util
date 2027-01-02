using System.Diagnostics;
using System.Numerics;
using AirPodsUtility.Host.Audio;
using AirPodsUtility.Host.Core;

internal static class SpatialChecks
{
    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    internal static async Task RunAsync(string[] files)
    {
        var fixture = Directory.CreateTempSubdirectory("spatial-mode-");
        string path = Path.Combine(fixture.FullName, "settings.json");
        try
        {
            File.WriteAllText(path, """{"devices":{"0123456789AB":{"duckPercent":35}}}""");
            var stored = new SettingsStore(fixture.FullName);
            const ulong address = 0x0123456789AB;
            Check(stored.Get(address).DuckPercent == 35 && stored.Get(address).SpatialMode == "headTracked", "missing spatial mode");
            stored.Set(address, stored.Get(address) with { SpatialMode = "fixed" });
            Check(new SettingsStore(fixture.FullName).Get(address).SpatialMode == "fixed", "fixed mode reload");
        }
        finally
        {
            File.Delete(path);
            fixture.Delete();
        }
        var center = Quaternion.Normalize(new Quaternion(-.5f,-.55f,.01f,.67f));
        var forward = HeadTracking.ScreenDirection(center);
        foreach (float nod in new[] { -.523599f, .523599f })
        {
            var delta = center * Quaternion.CreateFromAxisAngle(-Vector3.UnitZ, nod) * Quaternion.Conjugate(center);
            Check(Math.Abs(HeadTracking.SourceElevation(forward, delta) + nod) < .02f, "nod reverses source elevation");
        }
        Check(HeadTracking.SourceElevation(forward, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1)) == 0, "yaw has no elevation");
        foreach (bool turning in new[] { false, true })
        {
            ListeningReference reference = new();
            reference.Reset(Quaternion.Identity, 0);
            for (ulong i=1; i<=1100; ++i)
            {
                float t = i*.01f;
                float heading = turning ? t*.08f : .65f;
                var pose = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, heading + .07f*MathF.Sin(t*11))
                    * Quaternion.CreateFromAxisAngle(Vector3.UnitX,.04f*MathF.Cos(t*11));
                reference.Update(i%2==0 ? pose : -pose, i*10000, 10000);
            }
            var expected = Quaternion.CreateFromAxisAngle(Vector3.UnitZ,turning ? 0 : .65f);
            Check(Math.Abs(Quaternion.Dot(reference.Center, expected)) > .9998f, "Walking reference or ongoing turn");
        }
        HeadTracking fixedMode = new(_ => throw new InvalidOperationException("unexpected request"));
        await fixedMode.Update(true,true,true,false,mode:"fixed");
        await fixedMode.Update(true,true,true,false,mode:"off");
        Check(fixedMode.Samples==0, "fixed does not subscribe");
        List<bool> commands = [];
        TaskCompletionSource<bool> first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HeadTracking state = new(start =>
        {
            commands.Add(start);
            return commands.Count == 1 ? new(first.Task) : new(true);
        });
        await state.Update(false, true, true, false);
        await state.Update(true, false, true, false);
        await state.Update(true, true, false, false);
        Check(commands.Count == 0, "inactive subscription");
        var starting = state.Update(true, true, true, false);
        var stop = state.Update(true, true, false, false);
        var restart = state.Update(true, true, true, false);
        first.SetResult(true);
        await Task.WhenAll(starting, stop, restart);
        await state.Update(true, true, true, false);
        state.Sample(10, Quaternion.Identity, 100);
        state.Sample(20, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1), 110);
        state.Sample(19, Quaternion.Identity, 111);
        Check(state.TryYaw(115, out float yaw) && Math.Abs(yaw - 1) < 0.001f, "yaw or timestamp");
        Check(!state.TryYaw(261, out _), "stale");
        await state.Update(true, true, true, true);
        Check(!state.TryYaw(120, out _), "call");
        await state.Update(true, true, true, false);
        state.Sample(1, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -1), 130);
        Check(state.TryYaw(130, out yaw) && yaw == 0, "recenter");
        await state.Update(false, false, false, false, close: true);
        await state.Update(true, true, true, false);
        Check(commands.SequenceEqual(new[] { true, false, true, false, true, false }), "subscription order");
        Check(Convert.ToHexString(Aap.MotionStream(129, true)) == "040004001700000010000F000801420B081010021A050110270000", "start bytes");
        Check(Aap.MotionStream(0, false).AsSpan(23).SequenceEqual(new byte[4]), "stop bytes");
        await TestPacketsAsync();
        List<bool> issued = [];
        HeadTracking takeover = new(start => { issued.Add(start); return new(true); });
        byte[] report = [4,0,4,0,23,0,0,0,16,0,4,0,98,2,8,16];
        await takeover.Update(true,true,true,false);
        Aap.ReadMotion(report, takeover, 0);
        Aap.ReadMotion(report, takeover, 1);
        await takeover.Update(true,true,false,false);
        Aap.ReadMotion(report, takeover, 2);
        await takeover.Update(true,true,true,false);
        report[12] = 74;
        Aap.ReadMotion(report, takeover, 3);
        report[12] = 98;
        Aap.ReadMotion(report, takeover, 4);
        await takeover.Update(true,true,false,false);
        Check(issued.SequenceEqual(new[]{true,true,false,true,false}), "motion service change vs confirmed or idle");
        Console.WriteLine("Subscription, call, stale, re-center and close passed");
        foreach (var file in files)
        {
            HeadTracking replay = new(_ => new(true));
            await replay.Update(true, true, true, false);
            float min = 0, max = 0;
            int samples = 0;
            List<long> parseTicks = [];
            foreach (var line in File.ReadLines(file).Skip(1))
            {
                if (line.StartsWith("stop", StringComparison.Ordinal)) continue;
                var parts = line.Split(' ');
                long now = long.Parse(parts[0]) / 10000;
                byte[] packet = Convert.FromHexString(parts[1]);
                Check(!Aap.ReadMotion(packet.AsSpan(0, packet.Length - 1), replay, now), "truncated");
                long start = Stopwatch.GetTimestamp();
                if (!Aap.ReadMotion(packet, replay, now)) continue;
                parseTicks.Add(Stopwatch.GetTimestamp() - start);
                samples += (packet.Length - 12) / 64;
                if (!replay.TryYaw(now, out yaw)) continue;
                min = Math.Min(min, yaw);
                max = Math.Max(max, yaw);
            }
            Check(replay.Samples > 0 && replay.Samples <= samples && samples - replay.Samples < 35, "replay");
            parseTicks.Sort();
            double Us(double p) => parseTicks[(int)((parseTicks.Count - 1) * p)] * 1e6 / Stopwatch.Frequency;
            Console.WriteLine($"Packet decode + pose (no IPC) us p50={Us(.5):F2} p95={Us(.95):F2} p99={Us(.99):F2}");
            Console.WriteLine($"{Path.GetFileName(file)} valid={replay.Samples}/{samples} yaw={min * 180 / Math.PI:F2}..{max * 180 / Math.PI:F2}");
        }
    }

    private static async Task TestPacketsAsync()
    {
        HeadTracking tracking = new(_ => new(true));
        await tracking.Update(true, true, true, false);
        static byte[] Report(byte service, byte time)
        {
            byte[] data = new byte[58];
            data[12] = time;
            data[21] = 32;
            return [58, 62, 8, service, 26, 58, .. data];
        }
        byte[] header = [4, 0, 4, 0, 23, 0, 0, 0, 16, 0, 130, 0, 16, 1];
        byte[] batch = [.. header, .. Report(16, 1), .. Report(16, 2)];
        Check(Aap.ReadMotion(batch, tracking, 100) && tracking.Samples == 2, "batched poses");
        byte[] mixed = [.. header, .. Report(16, 3), .. Report(19, 4)];
        Check(!Aap.ReadMotion(mixed, tracking, 110) && tracking.Samples == 3, "pass other sensor through");
        mixed[79] = 127;
        Check(!Aap.ReadMotion(mixed, tracking, 120) && tracking.Samples == 3, "invalid field length");
        await tracking.Update(true, true, false, false);
    }
}
