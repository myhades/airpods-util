using System.Buffers.Binary;

namespace AirPodsUtility.Service;

internal sealed partial class HciProxy
{
    // On the selected Apple-identity link Windows repeatedly answers the
    // incoming request after 15 s with PSM not supported. Never initiate it:
    // opening the same bearer from the host caused remote ACL loss on 9B47.
    private static bool WantsAtt(Link link) =>
        !link.Le && link.Encrypted && link.AapDevice &&
        link.Did is { KeepHandsFreeControl: true, NativeAtt: false };

    private bool AttSignalLocked(Link link, byte code, byte id, ReadOnlySpan<byte> d)
    {
        static ushort Word(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        if (code == 2 && d.Length == 4 && Word(d) == ClassicAtt.Psm && WantsAtt(link))
        {
            ushort remote = Word(d[2..]);
            if (remote < 0x40 || link.Att != null)
            {
                SendCommandLocked(link, 3, id, [.. Cids(0, remote), 4, 0, 0, 0]);
                return true;
            }
            var channel = link.Att = new ClassicAtt(NextCidLocked(), remote);
            Log.Info("did", $"{link.Address:X12}: ATT requested by peer");
            SendCommandLocked(link, 3, id, [.. Cids(channel.Local, remote), 0, 0, 0, 0]);
            SignalLocked(link, null, 4, [.. Cids(remote, 0), 1, 2,
                unchecked((byte)ClassicAtt.Mtu), ClassicAtt.Mtu >> 8], channel.Local);
            return true;
        }

        if (link.Att is not { } att) return false;
        if (code is 1 or 5 or 7)
        {
            if (!link.Ids.TryGetValue(id, out var request) || request.Cid != att.Local) return false;
            if (code == 5 && d.Length >= 6 && Word(d[4..]) == 4) return true; // pending
            link.Ids.Remove(id);
            if (code == 7 || request.Code == 6)
            {
                DropAtt(link, att);
                return true;
            }
            if (code != 5 || d.Length < 6 || Word(d[2..]) != 0 || Word(d[4..]) != 0)
            {
                CloseAttLocked(link, att);
                return true;
            }
        }
        else if (code == 6 && d.Length == 4 && Word(d) == att.Local && Word(d[2..]) == att.Remote)
        {
            SendCommandLocked(link, 7, id, d);
            DropAtt(link, att);
            return true;
        }
        else if (code == 4 && d.Length >= 4 && Word(d) == att.Local)
        {
            if (!link.Encrypted || Word(d[2..]) != 0 || !att.ConfigurePeer(d[4..]))
            {
                SendCommandLocked(link, 5, id, [.. Cids(att.Remote, 0), 2, 0]);
                CloseAttLocked(link, att);
                return true;
            }
            SendCommandLocked(link, 5, id, [.. Cids(att.Remote, 0), 0, 0]);
        }
        // Never let a malformed request for our CID fall through to AAP.
        else return code is 4 or 6 && d.Length >= 2 && Word(d) == att.Local;

        if (link.Encrypted && att.Configured(fromPeer: code == 4) is { } discovery)
        {
            Log.Info("did", $"{link.Address:X12}: ATT configured by service");
            SendL2capLocked(link, att.Remote, discovery);
        }
        return true;
    }

    private void CloseAttLocked(Link link, ClassicAtt att)
    {
        if (att.Closing) return;
        att.Closing = true;
        SignalLocked(link, null, 6, Cids(att.Remote, att.Local));
    }

    private static void DropAtt(Link link, ClassicAtt att)
    {
        foreach (var (id, request) in link.Ids)
            if (request.Cid == att.Local) link.Ids.Remove(id);
        link.Att = null;
        Log.Info("did", $"{link.Address:X12}: ATT closed");
    }

    private void AttPacketLocked(Link link, ClassicAtt att, ReadOnlySpan<byte> payload)
    {
        if (link.Encrypted && att.Receive(payload) is { } answer)
            SendL2capLocked(link, att.Remote, answer);
    }
}
