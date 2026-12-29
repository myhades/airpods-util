using AirPodsUtility.Service;
using System.Buffers.Binary;

internal static class DidChecks
{
    internal static void Run()
    {
        const ulong peer = 0x112233445566;
        const string apple = "Apple:112233445566";
        static DeviceIdentity? Select(string? mode) => DeviceIdentity.Select(peer, mode, _ => { });
        if (Select(null) != null || Select("Apple:*") != null || Select("Apple:112233445567") != null ||
            Select("Unknown:112233445566") != null) throw new InvalidOperationException("DID scope");

        // Windows local SDP Device ID record, wrapped as a ServiceSearchAttributeResponse.
        byte[] source = Convert.FromHexString("071234009C0099359735950900000A000100000900013503191200090004350D350619010009000135031900010900053503191002090006350909656E09006A09010009010025184465766963652049442053657276696365205265636F726409010125184465766963652049442053657276696365205265636F7264090200090103090201090006090202090001090203090A00090204280109020509000100");
        byte[] query = Convert.FromHexString("061234000F3503191200FFFF");
        int vendor = source.AsSpan().IndexOf(Convert.FromHexString("090201090006")) + 5;
        static DeviceIdentity Open(string mode)
        {
            var trial = Select(mode)!;
            trial.Signal(false, 2, 9, [1, 0, 0x43, 0]);
            trial.Signal(true, 3, 9, [0x44, 0, 0x43, 0, 0, 0, 0, 0]);
            return trial;
        }
        void Check(DeviceIdentity trial, byte[] input, int change = -1, ushort cid = 0x43)
        {
            var copy = input.ToArray();
            trial.Response(cid, copy);
            var expected = input.ToArray();
            if (change >= 0) expected[change] = 0x4C;
            if (!copy.SequenceEqual(expected)) throw new InvalidOperationException("Unexpected SDP bytes");
        }
        var watch = Open("Observe:112233445566");
        watch.Request(0x44, query);
        Check(watch, source);
        var test = Open(apple);
        Check(test, source);
        test.Request(0x44, query);
        Check(test, source, cid: 0x45);
        var wrong = source.ToArray();
        wrong[2]++;
        Check(test, wrong);
        Check(test, source, vendor);
        Check(test, source);
        foreach (int i in new[] { 0, 4, 6, 8, 10, 24, vendor, source.Length - 2, source.Length - 1 })
        {
            var bad = source.ToArray();
            bad[i]++;
            test.Request(0x44, query);
            Check(test, bad);
        }
        for (int n = 0; n < source.Length; n++)
        {
            test.Request(0x44, query);
            Check(test, source[..n]);
        }
        byte[] single = [5, 0x12, 0x34, 0, 0, 0, 0, .. source[9..]];
        BinaryPrimitives.WriteUInt16BigEndian(single.AsSpan(3), (ushort)(single.Length - 5));
        BinaryPrimitives.WriteUInt16BigEndian(single.AsSpan(5), (ushort)(single.Length - 8));
        test.Request(0x44, [4, 0x12, 0x34, 0, 14, 0, 1, 0, 0]);
        Check(test, single, vendor - 2);
        test.Signal(false, 6, 3, [0x44, 0, 0x43, 0]);
        test.Request(0x44, query);
        Check(test, source);
        Console.WriteLine("Passed per-peer DID observation, exact substitution, transaction binding and malformed records");
    }
}
