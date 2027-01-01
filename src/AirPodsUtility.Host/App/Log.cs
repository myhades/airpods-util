using AirPodsUtility.Diagnostics;

namespace AirPodsUtility.Host.Core;

internal static class Log
{
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirPodsUtility", "logs");
    private static readonly DiagnosticLog Sink = new(Path.Combine(Folder, "airpods-util.log"), 10L * 1024 * 1024, 500);

    public static void SetLevel(string value) => Sink.Minimum = Parse(value);
    internal static Severity Parse(string value) => value switch
    {
        "debug" => Severity.Debug, "warning" => Severity.Warning, "error" => Severity.Error,
        "off" => Severity.Off, _ => Severity.Info
    };

    public static void Packet(bool outbound, ReadOnlySpan<byte> packet)
    {
        if (Sink.Minimum != Severity.Debug) return;
        // Never dump pairing data, microphone frames or personal metadata.
        string opcode = packet.Length >= 6 ? Convert.ToHexString(packet.Slice(4, 2)) : "unknown";
        Debug("aap", $"{(outbound ? "TX" : "RX")} opcode={opcode} bytes={packet.Length}");
    }

    public static void Debug(string category, string message) => Sink.Write(Severity.Debug, category, message);
    public static void Info(string category, string message) => Sink.Write(Severity.Info, category, message);
    public static void Warn(string category, string message) => Sink.Write(Severity.Warning, category, message);
    public static void Error(string category, string message, Exception? ex = null) =>
        Sink.Write(Severity.Error, category, ex == null ? message : $"{message} | {ex}");
    public static void Flush() => Sink.Flush();
}
