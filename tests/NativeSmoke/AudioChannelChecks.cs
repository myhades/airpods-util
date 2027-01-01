using AirPodsUtility.Service;
using Kind = AirPodsUtility.Service.AudioChannels.Kind;

internal static class AudioChannelChecks
{
    internal static void Run()
    {
        static void Check(bool ok)
        {
            if (!ok) throw new InvalidOperationException("Audio channel lifecycle mismatch");
        }
        var bypass = new AudioChannels();
        Check(!bypass.BeginStartup(false) && !bypass.BeginStartup(true) && !bypass.ReleaseStartup());
        var deadline = new AudioChannels();
        Check(deadline.BeginStartup(true) && !deadline.Negotiating && deadline.ReleaseStartup() && !deadline.ReleaseStartup());
        Check(!deadline.BeginStartup(true));
        var a = new AudioChannels();
        a.Observe(true, 2, 12, [25,0,64,0]);
        a.Observe(false, 1, 12, [0,0]);
        Check(!a.Pending);
        a.Observe(true, 2, 1, [25,0,64,0]);
        a.Observe(false, 2, 1, [23,0,68,0]);
        Check(a.Observe(true, 3, 1, [66,0,68,0,0,0,0,0]) is { Channel: Kind.Control, Local: 66 } && a.Pending);
        Check(a.Observe(false, 3, 1, [69,0,65,0,0,0,0,0]) == null && a.Pending);
        Check(a.Observe(false, 3, 1, [69,0,64,0,1,0,0,0]) is { Result: 1 } && a.Pending);
        Check(a.Observe(false, 3, 1, [69,0,64,0,0,0,0,0]) is { Channel: Kind.Signal, Local: 64 } && a.Pending);
        // Long options are optional. Confirm both directions independently,
        // including a pending response, stale CID and continuation.
        a.Observe(true, 4, 20, [69,0,0,0,1,2,0,4]);
        a.Observe(false, 5, 20, [64,0,0,0,4,0]);
        Check(a.Observe(false, 5, 20, [66,0,0,0,0,0]) == null);
        a.Observe(false, 5, 20, [64,0,0,0,0,0]);
        a.Observe(false, 4, 20, [64,0,1,0]);
        a.Observe(true, 5, 20, [69,0,1,0,0,0]);
        Check(!a.Ready(Kind.Signal));
        a.Observe(false, 4, 21, [64,0,0,0]);
        a.Observe(true, 5, 21, [69,0,0,0,0,0]);
        Check(a.Ready(Kind.Signal) && a.Pending);
        static void Configure(AudioChannels channels, byte local, byte remote)
        {
            channels.Observe(true, 4, 30, [remote,0,0,0]);
            channels.Observe(false, 4, 30, [local,0,0,0]);
            channels.Observe(false, 5, 30, [local,0,0,0,0,0]);
            channels.Observe(true, 5, 30, [remote,0,0,0,0,0]);
        }
        // Replay a late AVCTP success, a Windows Invalid CID reject and
        // a peer-initiated replacement without a disconnect for the old pair.
        var late = new AudioChannels();
        Check(late.BeginStartup(true));
        late.Observe(true, 2, 5, [23,0,66,0]);
        late.Observe(false, 3, 5, [14,24,66,0,1,0,1,0]);
        late.Observe(false, 3, 5, [14,24,66,0,0,0,0,0]);
        late.Observe(false, 4, 18, [66,0,0,0]);
        Check(late.Observe(true, 1, 18, [2,0,69,0,0,0]) == null && late.Pending);
        var rejected = late.Observe(true, 1, 18, [2,0,66,0,0,0]);
        Check(rejected is { Closing: true, Result: 2 } && late.ReleaseAfter(rejected.Value) && !late.Negotiating);
        Check(!late.Pending && !late.Ready(Kind.Control));
        late.Observe(false, 2, 24, [23,0,16,28]);
        late.Observe(true, 3, 24, [69,0,16,28,0,0,0,0]);
        late.Observe(true, 4, 9, [16,28,0,0]);
        late.Observe(false, 4, 25, [69,0,0,0]);
        late.Observe(true, 5, 25, [16,28,0,0,0,0]);
        late.Observe(false, 5, 9, [69,0,0,0,0,0]);
        Check(!late.Pending && late.Ready(Kind.Control));
        Configure(a, 66, 68);
        Check(!a.Pending && !a.ProfilesReady);
        a.Observe(false, 2, 72, [23,0,71,0]);
        Check(a.Observe(true, 3, 72, [67,0,71,0,1,0,2,0]) is { Status: 2 } && a.Pending);
        Check(a.Observe(true, 3, 72, [0,0,0,0,2,0,0,0]) is { Result: 2 } && !a.Pending && a.Ready(Kind.Control));
        a.Observe(false, 2, 2, [25,0,70,0]);
        Check(a.Observe(true, 3, 2, [0,0,70,0,4,0,0,0]) is { Result: 4 } && !a.Pending);
        Check(a.BeginStartup(true));
        var requested = a.Observe(false, 2, 3, [25,0,70,0]);
        Check(requested != null && !a.ReleaseAfter(requested.Value) && a.Negotiating);
        Check(a.Observe(true, 3, 3, [65,0,70,0,0,0,0,0]) is { Channel: Kind.Media });
        a.Observe(true, 4, 30, [70,0,0,0]);
        a.Observe(false, 4, 30, [65,0,0,0]);
        var oneWay = a.Observe(false, 5, 30, [65,0,0,0,0,0]);
        Check(oneWay != null && !a.ReleaseAfter(oneWay.Value) && a.Negotiating);
        var ready = a.Observe(true, 5, 30, [70,0,0,0,0,0]);
        Check(a.ProfilesReady && ready != null && a.ReleaseAfter(ready.Value) && !a.ReleaseAfter(ready.Value) && !a.Negotiating);
        a.Observe(true, 4, 24, [70,0,0,0]);
        Check(!a.ProfilesReady);
        Check(a.Observe(true, 6, 4, [65,0,70,0]) == null);
        Check(a.Observe(false, 6, 4, [65,0,70,0]) is { Channel: Kind.Media, Closing: true });
        Check(!a.Pending && a.Observe(false, 5, 24, [65,0,0,0,0,0]) == null);
        a.Observe(true, 2, 5, [25,0,65,0]);
        Check(a.Observe(false, 3, 5, [70,0,65,0,0,0,0,0]) is { Channel: Kind.Media });
        Check(a.Observe(true, 7, 4, [65,0,70,0]) == null);
        Check(a.Observe(true, 6, 6, [70,0,65,0]) is { Channel: Kind.Media });
        Check(a.Observe(true, 6, 7, [69,0,64,0]) is { Channel: Kind.Signal });
        a.Observe(true, 2, 8, [25,0,64,0]);
        Check(a.Observe(false, 3, 8, [69,0,64,0,0,0,0,0]) is { Channel: Kind.Signal });
        byte[] volume = [0x30,0x11,0x0e,0,0x48,0,0,0x19,0x58,0x50,0,0,1,51];
        Check(a.IsAbsoluteVolume(true, 68, volume) && !a.IsAbsoluteVolume(true, 69, volume));
        volume[0] |= 2;
        Check(a.IsAbsoluteVolume(false, 66, volume.AsSpan(0,12)));
        a.Observe(true, 6, 9, [68,0,66,0]);
        Check(!a.IsAbsoluteVolume(false, 66, volume));
        Console.WriteLine("Passed AVCTP volume identification, concurrent signaling and media reopen");
    }
}
