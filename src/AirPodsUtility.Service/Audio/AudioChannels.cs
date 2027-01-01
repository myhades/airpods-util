using System.Buffers.Binary;

namespace AirPodsUtility.Service;

// Per ACL link. Both hosts allocate identifiers independently. A late Disconnect
// Response may already refer to a reused pair and must not retire it.
internal sealed class AudioChannels
{
    internal enum Kind { Control, Signal, Media }
    internal enum Stage { Request, Response, Configure, ConfigResponse, Rejected, InvalidCid, Close }
    internal readonly record struct Change(Kind Channel, ushort Local, ushort Remote, Stage Phase,
        ushort Result = 0, ushort Status = 0, long ElapsedMs = 0)
    {
        internal bool Closing => Phase is Stage.Close or Stage.InvalidCid;
    }

    // One priority window per ACL. A completed or abandoned setup cannot
    // suspend an already running gateway on a subsequent stream reopen.
    private enum Startup { New, Waiting, Released }
    private Startup _startup;
    internal bool WaitingForProfiles => _startup == Startup.Waiting;
    internal bool BeginStartup(bool prioritizeWindows)
    {
        if (_startup != Startup.New) return false;
        _startup = prioritizeWindows && !ProfilesReady ? Startup.Waiting : Startup.Released;
        return WaitingForProfiles;
    }

    internal bool ReleaseAfter(Change edge)
    {
        if (!WaitingForProfiles) return false;
        if (!ProfilesReady && !edge.Closing && edge.Phase != Stage.Rejected &&
            !(edge.Phase == Stage.Response && edge.Result > 1)) return false;
        return ReleaseStartup();
    }

    // Only an actual outstanding L2CAP exchange can use the second
    // half of the budget. A passive or control-only host never waits for it.
    internal bool Negotiating => WaitingForProfiles && Pending;

    internal bool ReleaseStartup()
    {
        if (!WaitingForProfiles) return false;
        _startup = Startup.Released;
        return true;
    }

    private sealed class Channel(Kind kind, ushort local, ushort remote)
    {
        internal readonly Kind Kind = kind;
        internal readonly ushort Local = local, Remote = remote;
        internal bool WindowsConfigured, PeerConfigured;
        internal bool Ready => WindowsConfigured && PeerConfigured;
        internal void Set(bool windows, bool ready)
        {
            if (windows) WindowsConfigured = ready;
            else PeerConfigured = ready;
        }
    }

    private readonly record struct Request(Kind Kind, ushort Source, long At, Channel? Config = null, bool More = false);
    private readonly Dictionary<(bool Windows, byte Id), Request> _pending = [];
    private readonly Dictionary<(ushort Local, ushort Remote), Channel> _open = [];
    internal bool Pending => _pending.Count != 0 || _open.Values.Any(c => !c.Ready);
    internal bool Ready(Kind kind) => _open.Values.Any(c => c.Kind == kind && c.Ready);
    internal bool ProfilesReady => !Pending && Ready(Kind.Control) && Ready(Kind.Signal) && Ready(Kind.Media);

    // Caller supplies the whole fixed header. Configuration options may be
    // longer than the ACL preview and are deliberately never copied or logged.
    internal Change? Observe(bool windows, byte code, byte id, ReadOnlySpan<byte> data)
    {
        if (id == 0 || data.Length < 2) return null;
        long now = Environment.TickCount64;
        ushort first = BinaryPrimitives.ReadUInt16LittleEndian(data);
        var key = (windows, id);
        var reply = (!windows, id);
        if (code == 1 && _pending.TryGetValue(reply, out var failed))
        {
            // An unanswered connect can succeed after Windows has given up.
            // A matched Invalid CID reject of the peer's configuration confirms
            // this pair is dead, even if neither side sends DISCONNECT.
            if (first == 2 && failed.Config is { } invalid)
            {
                if (data.Length != 6) return null;
                ushort destination = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
                ushort source = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
                if (destination != (windows ? invalid.Local : invalid.Remote) ||
                    source != 0 && source != failed.Source) return null;
                Retire(invalid);
                if (invalid.Kind == Kind.Signal) RemoveStream();
                return new(invalid.Kind, invalid.Local, invalid.Remote, Stage.InvalidCid, first, 0, now - failed.At);
            }
            _pending.Remove(reply);
            return new(failed.Kind, failed.Config?.Local ?? 0, failed.Config?.Remote ?? 0,
                Stage.Rejected, first, 0, now - failed.At);
        }
        if (data.Length < 4) return null;
        ushort second = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        if (code == 2 && data.Length == 4)
        {
            _pending.Remove(key);
            if (first is not (0x17 or 0x19) || second < 0x40) return null;
            Kind kind = first == 0x17 ? Kind.Control :
                _open.Values.Any(c => c.Kind == Kind.Signal) && !_open.Values.Any(c => c.Kind == Kind.Media)
                    ? Kind.Media : Kind.Signal;
            _pending[key] = new(kind, second, now);
            return new(kind, windows ? second : (ushort)0, windows ? (ushort)0 : second, Stage.Request);
        }
        if (code == 4)
        {
            _pending.Remove(key);
            foreach (var c in _open.Values)
            {
                if ((windows ? c.Remote : c.Local) != first) continue;
                c.Set(windows, false);
                _pending[key] = new(c.Kind, windows ? c.Local : c.Remote, now, c, (second & 1) != 0);
                return new(c.Kind, c.Local, c.Remote, Stage.Configure, 0, second);
            }
            return null;
        }
        if (code == 6 && data.Length == 4)
        {
            var pair = windows ? (second, first) : (first, second);
            if (!_open.TryGetValue(pair, out var closing)) return null;
            Retire(closing);
            if (closing.Kind == Kind.Signal) RemoveStream();
            return new(closing.Kind, closing.Local, closing.Remote, Stage.Close);
        }
        if (!_pending.TryGetValue(reply, out var request)) return null;
        long elapsed = now - request.At;
        if (code == 5 && data.Length >= 6 && request.Config is { } config && first == request.Source)
        {
            ushort status = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
            // Pending keeps the same transaction. Continuation requires a
            // subsequent request. Both directions must finish independently.
            if (status != 4) _pending.Remove(reply);
            config.Set(!windows, status == 0 && !request.More && (second & 1) == 0);
            return new(config.Kind, config.Local, config.Remote, Stage.ConfigResponse, status, second, elapsed);
        }
        if (code != 3 || data.Length != 8 || request.Config != null) return null;
        ushort result = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        ushort detail = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
        if (result is 0 or 1 && second != request.Source) return null;
        if (result != 1) _pending.Remove(reply);
        ushort local = windows ? first : second, remote = windows ? second : first;
        if (result == 0)
        {
            if (first < 0x40 || _open.ContainsKey((local, remote))) return null;
            if (request.Kind == Kind.Signal) RemoveStream();
            _open[(local, remote)] = new(request.Kind, local, remote);
        }
        return new(request.Kind, local, remote, Stage.Response, result, detail, elapsed);
    }

    private void Retire(Channel channel)
    {
        _open.Remove((channel.Local, channel.Remote));
        foreach (var (key, value) in _pending)
            if (value.Config == channel) _pending.Remove(key);
    }

    // The receive path only peeks at the first 12 bytes. Identify single
    // AVCTP SetAbsoluteVolume packets without retaining payload or level.
    internal bool IsAbsoluteVolume(bool windows, ushort cid, ReadOnlySpan<byte> data)
    {
        if (data.Length < 10 || data[9] != 0x50 || (data[0] & 0x0D) != 0 ||
            data[1] != 0x11 || data[2] != 0x0E || data[5] != 0 ||
            data[6] != 0 || data[7] != 0x19 || data[8] != 0x58) return false;
        foreach (var (pair, kind) in _open)
            if (kind.Kind == Kind.Control && (windows ? pair.Remote : pair.Local) == cid) return true;
        return false;
    }

    private void RemoveStream()
    {
        foreach (var channel in _open.Values)
            if (channel.Kind != Kind.Control) Retire(channel);
    }
}
