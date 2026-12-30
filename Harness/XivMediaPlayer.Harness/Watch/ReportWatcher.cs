namespace XivMediaPlayer.Harness.Watch;

/// <summary>
/// Polling-based watcher for the DiagnosticReports directory.
/// Emits batches of report files once they are "stable" (unchanged for the debounce window).
/// Polling is deliberately used instead of FileSystemWatcher: the directory is written by
/// another process (XivMediaPlayer.Server) and FSW events are unreliable for files that
/// are still being written.
/// </summary>
public sealed class ReportWatcher : IDisposable
{
    private readonly string _directory;
    private readonly string _searchPattern;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _debounce;
    private readonly bool _processExistingOnStart;
    private readonly Func<IReadOnlyList<string>, Task> _onBatch;
    private readonly Action<string> _log;

    private readonly Dictionary<string, long> _announcedLengths = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _startupFiles;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public ReportWatcher(
        string directory,
        string searchPattern,
        int pollSeconds,
        int debounceMs,
        bool processExistingOnStart,
        Action<string> log,
        Func<IReadOnlyList<string>, Task> onBatch)
    {
        _directory = directory;
        _searchPattern = searchPattern;
        _pollInterval = TimeSpan.FromSeconds(Math.Max(5, pollSeconds));
        _debounce = TimeSpan.FromMilliseconds(Math.Max(250, debounceMs));
        _processExistingOnStart = processExistingOnStart;
        _log = log;
        _onBatch = onBatch;
    }

    public void Start()
    {
        _startupFiles = SnapshotExisting();
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    private HashSet<string> SnapshotExisting()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(_directory))
            {
                foreach (string file in Directory.EnumerateFiles(_directory, _searchPattern, SearchOption.TopDirectoryOnly))
                {
                    set.Add(file);
                }
            }
        }
        catch (IOException)
        {
            // Directory momentarily unavailable, treat as empty.
        }
        catch (UnauthorizedAccessException)
        {
        }

        return set;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"Watcher sweep failed: {ex.Message}");
            }

            try
            {
                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        DateTime nowUtc = DateTime.UtcNow;
        var batch = new List<string>();

        foreach (string file in Directory.EnumerateFiles(_directory, _searchPattern, SearchOption.TopDirectoryOnly))
        {
            FileInfo info;
            try
            {
                info = new FileInfo(file);
            }
            catch (IOException)
            {
                continue;
            }

            // Skip files still being written.
            if (nowUtc - info.LastWriteTimeUtc < _debounce)
            {
                continue;
            }

            bool firstSeen = !_announcedLengths.ContainsKey(file);
            if (firstSeen)
            {
                _announcedLengths[file] = info.Length;
                bool existedAtStart = _startupFiles != null && _startupFiles.Contains(file);
                if (existedAtStart && !_processExistingOnStart)
                {
                    continue; // Quietly baseline files that were already there at startup.
                }
            }
            else if (_announcedLengths[file] == info.Length)
            {
                continue; // Unchanged since last announcement.
            }

            _announcedLengths[file] = info.Length;
            batch.Add(file);
        }

        if (batch.Count > 0)
        {
            _log($"Watcher detected {batch.Count} new/changed report file(s).");
            await _onBatch(batch).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown races.
        }

        _cts?.Dispose();
    }
}
