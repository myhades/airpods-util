using AirPodsUtility.Diagnostics;

namespace AirPodsUtility.Service;

internal static class Log
{
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AirPodsUtility", "logs");
    private static readonly DiagnosticLog Sink = new(Path.Combine(Folder, "service.log"), 20L * 1024 * 1024, 200);

    public static void SetLevel(byte value)
    {
        if (value <= (byte)Severity.Off) Sink.Minimum = (Severity)value;
    }

    public static void Debug(string category, string message) => Sink.Write(Severity.Debug, category, message);
    public static void Info(string category, string message) => Sink.Write(Severity.Info, category, message);
    public static void Warn(string category, string message) => Sink.Write(Severity.Warning, category, message);
    public static void Error(string category, string message, Exception? ex = null) =>
        Sink.Write(Severity.Error, category, ex == null ? message : $"{message} | {ex}");
    public static void Flush() => Sink.Flush();
}
