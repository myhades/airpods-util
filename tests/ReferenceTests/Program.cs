using System.Numerics;
using AirPodsUtility.Host.Core;

foreach (ulong step in new ulong[] { 10_000, 20_000 })
{
    foreach (var axis in new[] { Vector3.UnitX, Vector3.UnitZ })
    {
        ListeningReference reference = new();
        ulong now = 100;
        reference.Reset(Quaternion.Identity, now);

        void Hold(float degrees, int ms)
        {
            Quaternion pose = Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);
            for (ulong i = 0; i < (ulong)ms * 1000; i += step)
            {
                now += step;
                reference.Update(pose, now, step);
            }
        }

        void Check(float min, float max)
        {
            float angle = 360 * MathF.Acos(Math.Min(1, Math.Abs(reference.Center.W))) / MathF.PI;
            if (!(angle >= min && angle <= max))
                throw new InvalidOperationException($"Expected {min}..{max}, got {angle} at {now}");
        }

        // A small offset is still perceptible 3.2 s after BTZ entry.
        Hold(22, 8200);
        Check(12, 15);
        Hold(22, 2200);
        Check(21.9f, 22.1f);
        reference.Reset(Quaternion.Identity, now);
        Hold(25, 5900);
        Check(5.8f, 6.4f);
        Hold(25, 1800);
        Check(18, 19);
        reference.Reset(Quaternion.Identity, now);
        Hold(55, 5260);
        Check(24, 30);
        Hold(55, 300);
        Check(54.9f, 55.1f);
        reference.Reset(Quaternion.Identity, now);
        Hold(45, 3500);
        Hold(63, 4900);
        Check(0, .1f);
        Hold(63, 800);
        Check(62.9f, 63.1f);
        Hold(0, 5700);
        Check(0, .1f);
        Hold(25, 6600);
        Check(10, 15);
        Hold(60, 200);
        Check(10, 15);
        Hold(60, 3400);
        reference.Update(Quaternion.CreateFromAxisAngle(axis, MathF.PI / 3), now += 2_000_000, 2_000_000);
        Hold(60, 1000);
        Check(10, 15);
    }
}
Console.WriteLine("Reference reset, interruption, gaps and return passed at 50 and 100 Hz.");
