using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace AirPodsUtility.Diagnostics;

internal enum Severity : byte { Debug, Info, Warning, Error, Off }

internal sealed class DiagnosticLog
{
    private const int QueueLimit = 8192;
    private const int Archives = 6;
    private readonly record struct Entry(DateTime Time, int Thread, Severity Level, string Area, string Text);
    private readonly ConcurrentQueue<Entry> _queue = new();
    private readonly AutoResetEvent _pending = new(false);
    private readonly Lock _lock = new();
    private readonly string _file;
    private readonly long _limit;
    private int _queued, _dropped;
    private StreamWriter? _writer;
    private DateTime _day;
    internal volatile Severity Minimum = Severity.Info;

    internal DiagnosticLog(string file, long limit, int interval)
    {
        _file = file;
        _limit = limit;
        new Thread(() =>
        {
            while (true)
            {
                _pending.WaitOne();
                Thread.Sleep(interval);
                Flush();
            }
        }) { IsBackground = true, Name = "Diagnostic log", Priority = ThreadPriority.BelowNormal }.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Flush();
    }

    internal void Write(Severity level, string area, string text)
    {
        if (level < Minimum) return;
        if (Interlocked.Increment(ref _queued) > QueueLimit)
        {
            Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref _dropped);
            return;
        }
        _queue.Enqueue(new(DateTime.Now, Environment.CurrentManagedThreadId, level, area, text));
        _pending.Set();
    }

    internal void Flush()
    {
        lock (_lock)
        {
            try
            {
                while (_queue.TryDequeue(out var entry))
                {
                    Interlocked.Decrement(ref _queued);
                    if (_writer == null || _day != entry.Time.Date || _writer.BaseStream.Position >= _limit)
                        Open(entry.Time.Date);
                    int lost = Interlocked.Exchange(ref _dropped, 0);
                    if (lost > 0) WriteLine(entry.Time, 0, Severity.Warning, "log", $"Dropped {lost} entries");
                    WriteLine(entry.Time, entry.Thread, entry.Level, entry.Area, entry.Text);
                }
                _writer?.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                try { _writer?.Dispose(); } catch (IOException) { }
                _writer = null;
                Interlocked.Increment(ref _dropped);
            }
        }
    }

    private void WriteLine(DateTime time, int thread, Severity level, string area, string text)
    {
        string name = level switch { Severity.Debug => "DEBUG", Severity.Info => "INFO", Severity.Warning => "WARN", _ => "ERROR" };
        string line = text.ReplaceLineEndings(" | ");
        _writer!.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{time:yyyy-MM-dd HH:mm:ss.fff} {name} [{area}] [T{thread}] {line}"));
    }

    private void Open(DateTime day)
    {
        bool changed = _writer != null && day != _day;
        _writer?.Dispose();
        _writer = null;
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var file = new FileInfo(_file);
        if (file.Exists && file.Length > 0 && (changed || file.LastWriteTime.Date != day || file.Length >= _limit))
        {
            for (int i = Archives; i > 0; --i)
            {
                string from = i == 1 ? _file : $"{_file}.{i - 1}";
                if (File.Exists(from)) File.Move(from, $"{_file}.{i}", overwrite: true);
            }
        }
        _writer = new StreamWriter(new FileStream(_file, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete), new UTF8Encoding(false));
        _day = day;
    }
}
