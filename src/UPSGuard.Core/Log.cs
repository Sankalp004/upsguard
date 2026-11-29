using System.Text;

namespace UPSGuard.Core;

public enum LogLevel
{
    Debug = 10,
    Info = 20,
    Warn = 30,
    Error = 40,
}

/// <summary>
/// Append-only text log plus an in-memory tail the UI can show. Every write is
/// best-effort: logging must never take the monitor down.
/// </summary>
public sealed class Log
{
    private readonly object _gate = new();
    private readonly Queue<string> _tail = new();
    private readonly int _tailLimit;

    public string FilePath { get; }
    public LogLevel Minimum { get; set; } = LogLevel.Info;
    public event Action<string>? LineWritten;

    public Log(string? path = null, int tailLimit = 500)
    {
        FilePath = path ?? AppPaths.LogFile;
        _tailLimit = tailLimit;
    }

    public IReadOnlyList<string> Tail()
    {
        lock (_gate)
            return _tail.ToArray();
    }

    public void Debug(string message) => Write(LogLevel.Debug, message);
    public void Info(string message) => Write(LogLevel.Info, message);
    public void Warn(string message) => Write(LogLevel.Warn, message);
    public void Error(string message) => Write(LogLevel.Error, message);

    public void Error(string message, Exception ex) =>
        Write(LogLevel.Error, $"{message}: {ex.GetType().Name}: {ex.Message}");

    private void Write(LogLevel level, string message)
    {
        if (level < Minimum)
            return;

        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {Tag(level)}  {message}";
        lock (_gate)
        {
            _tail.Enqueue(line);
            while (_tail.Count > _tailLimit)
                _tail.Dequeue();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                using var stream = new FileStream(
                    FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
                stream.Write(bytes, 0, bytes.Length);
            }
            catch (IOException)
            {
                // A locked or full disk must not break monitoring.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        LineWritten?.Invoke(line);
    }

    private static string Tag(LogLevel level) => level switch
    {
        LogLevel.Debug => "DEBUG",
        LogLevel.Info => "INFO ",
        LogLevel.Warn => "WARN ",
        _ => "ERROR",
    };
}
