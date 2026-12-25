namespace XivMediaPlayer.Harness;

public enum HarnessLogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

/// <summary>
/// Minimal console + file logger. Writes to artifacts/logs/harness-yyyyMMdd.log.
/// </summary>
public sealed class HarnessLogger
{
    private readonly string? _filePath;
    private readonly object _lock = new();
    private readonly HarnessLogLevel _minLevel;

    public HarnessLogger(string? artifactsDirectory, HarnessLogLevel minLevel = HarnessLogLevel.Info)
    {
        _minLevel = minLevel;
        if (artifactsDirectory != null)
        {
            try
            {
                string logDir = Path.Combine(artifactsDirectory, "logs");
                Directory.CreateDirectory(logDir);
                _filePath = Path.Combine(logDir, $"harness-{DateTime.UtcNow:yyyyMMdd}.log");
            }
            catch
            {
                _filePath = null;
            }
        }
    }

    public void Debug(string message) => Write(HarnessLogLevel.Debug, message);
    public void Info(string message) => Write(HarnessLogLevel.Info, message);
    public void Warning(string message) => Write(HarnessLogLevel.Warning, message);
    public void Error(string message) => Write(HarnessLogLevel.Error, message);

    public void Info(string format, params object[] args) => Write(HarnessLogLevel.Info, string.Format(format, args));
    public void Warning(string format, params object[] args) => Write(HarnessLogLevel.Warning, string.Format(format, args));
    public void Error(string format, params object[] args) => Write(HarnessLogLevel.Error, string.Format(format, args));

    private void Write(HarnessLogLevel level, string message)
    {
        if (level < _minLevel)
        {
            return;
        }

        string line = $"{DateTime.Now:HH:mm:ss.fff} [{level.ToString().ToUpperInvariant(),-7}] {message}";
        lock (_lock)
        {
            ConsoleColor previous = Console.ForegroundColor;
            try
            {
                Console.ForegroundColor = level switch
                {
                    HarnessLogLevel.Debug => ConsoleColor.DarkGray,
                    HarnessLogLevel.Warning => ConsoleColor.Yellow,
                    HarnessLogLevel.Error => ConsoleColor.Red,
                    _ => ConsoleColor.Gray,
                };
                Console.WriteLine(line);
            }
            finally
            {
                Console.ForegroundColor = previous;
            }

            if (_filePath != null)
            {
                try
                {
                    File.AppendAllText(_filePath, $"{DateTime.UtcNow:O} {line}{Environment.NewLine}");
                }
                catch
                {
                    // Logging must never crash the harness.
                }
            }
        }
    }
}
