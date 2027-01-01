using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using AirPodsUtility.Service;

// Offline reproduction of the fixed fields consumed by AudioChannels. Missing
// configuration options and payloads are never inferred or put on the wire.
internal static class FastConnectReplay
{
    private static readonly Regex Edge = new(
        @"^(Windows|Peer) (Signal|Control|Media) (request|response|configure|configresponse) id=(\d+) result=(\d+) local=([\dA-F]{4}) remote=([\dA-F]{4}) status=(\d+) ", RegexOptions.CultureInvariant);

    internal static void Run(string path, string address, DateTime since)
    {
        if (!Regex.IsMatch(address, "^[0-9A-F]{12}$")) throw new ArgumentException("Expected 12 hex digits");
        var wire = Convert.ToHexString(Convert.FromHexString(address).Reverse().ToArray());
        var marker = "[a2dp] " + address + ": ";
        var windows = false;
        AudioChannels? state = null;
        DateTime? encryption = null, first = null;
        var count = 0;
        var incomplete = 0;
        var delays = new List<int>();
        var spans = new List<int>();
        DateTime? released = null, configured = null;
        var aapSetup = new List<int>();
        var gatewayWait = new List<int>();
        var overlaps = 0;
        var echoes = 0;
        var localCids = new HashSet<ushort>();
        var remoteCids = new HashSet<ushort>();
        var ids = new HashSet<byte>();
        var cut = since.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length < 24 || string.CompareOrdinal(line, 0, cut, 0, 23) < 0) continue;
            if (line.Contains("[service] start") || line.Contains("[service] stop") || line.Contains("link state reset"))
            {
                windows = false;
                released = configured = null;
                state = null;
            }
            if (line.Contains("command 0x0405 " + wire)) windows = true;
            if (line.Contains("command 0x0409 " + wire) || line.Contains("command 0x0408 " + wire) ||
                line.Contains("[boot] " + address + ": suppressed startup 0x0405")) windows = false;
            if (released != null && line.Contains("[aap] Waiting for Hands-Free control before AAP handshake"))
                configured ??= Time();
            if (!line.Contains(address)) continue;
            if (line.Contains("ACL link ")) released = configured = null;
            if (released != null && line.Contains("[aap] " + address + ": channel open"))
            {
                if (configured != null)
                {
                    aapSetup.Add((int)(configured.Value - released.Value).TotalMilliseconds);
                    gatewayWait.Add((int)(Time() - configured.Value).TotalMilliseconds);
                }
                released = configured = null;
            }
            if (line.Contains("ACL link ") && line.Contains(" to " + address))
            {
                state = windows && !line.Contains("closed") ? new AudioChannels() : null;
                if (state != null) incomplete++;
                windows = false;
                encryption = first = null;
            }
            if (line.Contains("[did] " + address + ": FastConnect ")) echoes++;
            if (state == null) continue;
            DateTime Time() => DateTime.ParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            if (line.Contains("[setup] " + address + ": encrypted")) encryption ??= Time();
            int pos = line.IndexOf(marker, StringComparison.Ordinal);
            if (pos < 0) continue;
            var text = line[(pos + marker.Length)..];
            if (text.Contains(" close ") || text.Contains(" rejected ") || text.Contains(" invalidcid "))
            {
                state = null;
                continue;
            }
            var m = Edge.Match(text);
            if (!m.Success) continue;
            var fields = m.Groups;
            bool host = fields[1].Value == "Windows";
            string kind = fields[2].Value;
            ushort Value(int i) => ushort.Parse(fields[i].Value, CultureInfo.InvariantCulture);
            ushort local = Convert.ToUInt16(fields[6].Value, 16), remote = Convert.ToUInt16(fields[7].Value, 16);
            ushort destination = host ? remote : local, source = host ? local : remote;
            byte code = fields[3].Value switch { "request" => 2, "response" => 3, "configure" => 4, _ => 5 };
            if (first == null && (code != 2 || !host || kind != "Signal")) { state = null; continue; }
            first ??= Time();
            var data = code switch
            {
                2 => Words((ushort)(kind == "Control" ? 0x17 : 0x19), source),
                3 => Words(source, destination, Value(5), Value(8)),
                4 => Words(destination, Value(8)),
                _ => Words(destination, Value(8), Value(5))
            };
            var id = byte.Parse(fields[4].Value, CultureInfo.InvariantCulture);
            if (local != 0) localCids.Add(local);
            if (remote != 0) remoteCids.Add(remote);
            if (host && code is 2 or 4) ids.Add(id);
            var edge = state.Observe(host, code, id, data);
            if (edge == null || edge.Value.Channel.ToString() != kind ||
                edge.Value.Local != local || edge.Value.Remote != remote)
            {
                state = null;
                continue;
            }
            if (!state.ProfilesReady) continue;
            released = Time();
            count++;
            incomplete--;
            spans.Add((int)(Time() - first.Value).TotalMilliseconds);
            if (encryption != null) delays.Add((int)(first.Value - encryption.Value).TotalMilliseconds);
            if (state.Ready(AudioChannels.Kind.Control) && state.Ready(AudioChannels.Kind.Signal) &&
                state.Ready(AudioChannels.Kind.Media)) overlaps++;
            state = null;
        }
        Console.WriteLine($"Complete native setups={count}, incomplete or excluded={incomplete}, native control+signal+media={overlaps}, logged FastConnect frames={echoes}");
        Console.WriteLine($"Native local CIDs={localCids.Count}, remote CIDs={remoteCids.Count}, local in 7F40..7FFF={localCids.Count(cid => cid is >= 0x7F40 and <= 0x7FFF)}");
        Console.WriteLine($"Distinct native signaling IDs={ids.Count}, in C0..FF={ids.Count(id => id >= 0xC0)}");
        Print("Encryption to first native request", delays);
        Print("First request to all native channels ready", spans);
        Print("Native ready to AAP configured (gateway pending, single peer)", aapSetup);
        Print("AAP configured to handshake release (gateway pending, single peer)", gatewayWait);
        if (count == 0) throw new InvalidOperationException("No comparable native link");

        static byte[] Words(params ushort[] values)
        {
            var bytes = new byte[values.Length * 2];
            for (int i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2 * i), values[i]);
            return bytes;
        }

        static void Print(string label, List<int> times)
        {
            if (times.Count == 0) return;
            times.Sort();
            int n = times.Count;
            Console.WriteLine($"{label} (ms): n={n}, min={times[0]}, median={(times[(n-1)/2]+times[n/2])/2.0}, max={times[^1]}");
        }
    }
}
