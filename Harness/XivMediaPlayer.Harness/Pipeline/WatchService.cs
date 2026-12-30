using XivMediaPlayer.Harness.Watch;

namespace XivMediaPlayer.Harness.Pipeline;

/// <summary>
/// Continuous mode: watches the DiagnosticReports directory, re-analyzes on a cadence,
/// consults the agent when new material arrives, and (optionally) launches fix cycles.
/// </summary>
public sealed class WatchService
{
    private readonly HarnessConfig _config;
    private readonly HarnessState _state;
    private readonly HarnessLogger _log;
    private readonly AnalysisPipeline _analysis;
    private readonly FixPipeline _fix;

    private DateTime _lastRemotePullUtc = DateTime.MinValue;

    public WatchService(
        HarnessConfig config,
        HarnessState state,
        HarnessLogger log,
        AnalysisPipeline analysis,
        FixPipeline fix)
    {
        _config = config;
        _state = state;
        _log = log;
        _analysis = analysis;
        _fix = fix;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _log.Info($"Watching {_config.Logs.Directory} for report files (poll {_config.Logs.PollSeconds}s).");
        _log.Info($"Artifacts: {_config.ArtifactsDirectory}");

        var newReportFiles = new List<string>();
        var newReportLock = new object();

        using var watcher = new ReportWatcher(
            _config.Logs.Directory,
            _config.Logs.SearchPattern,
            _config.Logs.PollSeconds,
            _config.Logs.DebounceMs,
            _config.Logs.ProcessExistingOnStart,
            message => _log.Info(message),
            batch =>
            {
                lock (newReportLock)
                {
                    newReportFiles.AddRange(batch);
                }

                return Task.CompletedTask;
            });

        watcher.Start();

        // Baseline analysis on startup so state and fingerprints are populated.
        await SafeAnalyzeAsync(new AnalyzeOptions { ConsultReviewer = false }, ct).ConfigureAwait(false);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(10, _config.Logs.PollSeconds)));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            // Remote share pulls stage new files into the watch directory, the local
            // watcher picks them up on its next sweep, so no extra bookkeeping here.
            TryPullRemote();

            int pending;
            lock (newReportLock)
            {
                pending = newReportFiles.Count;
            }

            if (pending == 0)
            {
                continue;
            }

            List<string> batch;
            lock (newReportLock)
            {
                batch = newReportFiles.ToList();
                newReportFiles.Clear();
            }

            _log.Info($"Processing batch of {batch.Count} report file(s): {string.Join(", ", batch.Select(Path.GetFileName).Take(5))}{(batch.Count > 5 ? ", ..." : string.Empty)}");

            AnalyzeOutcome? outcome = await SafeAnalyzeAsync(new AnalyzeOptions { ConsultReviewer = true }, ct).ConfigureAwait(false);

            if (outcome != null && _config.AutoFix.Enabled)
            {
                await TryAutoFixAsync(outcome, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<AnalyzeOutcome?> SafeAnalyzeAsync(AnalyzeOptions options, CancellationToken ct)
    {
        try
        {
            return await _analysis.RunAsync(options, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error($"Analysis failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Pull new reports from the remote share when the remote cadence elapses.</summary>
    private void TryPullRemote()
    {
        if (!_config.Remote.Enabled)
        {
            return;
        }

        double interval = Math.Max(30, _config.Remote.PollSeconds);
        if ((DateTime.UtcNow - _lastRemotePullUtc).TotalSeconds < interval)
        {
            return;
        }

        _lastRemotePullUtc = DateTime.UtcNow;
        try
        {
            RemoteLogPuller.PullOutcome outcome = RemoteLogPuller.PullNew(_config, _state, _log);
            if (outcome.ShareError != null)
            {
                _log.Warning($"Remote pull skipped: {outcome.ShareError}");
                return;
            }

            if (outcome.Copied.Count > 0)
            {
                _log.Info($"Remote pull: {outcome.Copied.Count} new report(s) staged from {_config.Remote.SharePath}; the local watcher will pick them up on its next sweep.");
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"Remote pull failed: {ex.Message}");
        }
    }

    private async Task TryAutoFixAsync(AnalyzeOutcome outcome, CancellationToken ct)
    {
        string minSeverity = _config.AutoFix.MinSeverity.ToLowerInvariant();
        int threshold = minSeverity switch
        {
            "high" => 3,
            "medium" => 2,
            "low" => 1,
            _ => int.MaxValue,
        };

        List<IssueRecord> candidates = outcome.OpenIssues
            .Where(i => i.Status is IssueStatus.Open)
            .Where(i => SeverityRank(i.Severity) >= threshold)
            .Where(i => i.Attempts.Count < _config.AutoFix.MaxAttemptsPerIssue)
            .OrderByDescending(i => SeverityRank(i.Severity))
            .ThenByDescending(i => i.Frequency)
            .ToList();

        if (candidates.Count == 0)
        {
            return;
        }

        IssueRecord target = candidates[0];
        _log.Info($"Auto-fix eligible issue found: [{target.Id}] '{target.Title}' (severity={target.Severity}, frequency={target.Frequency}).");

        try
        {
            List<FixOutcome> results = await _fix.RunAsync(new FixOptions
            {
                IssueIds = new List<string> { target.Id },
                Verify = _config.AutoFix.Verify,
            }, ct).ConfigureAwait(false);

            foreach (FixOutcome result in results)
            {
                _log.Info($"Auto-fix [{result.Issue.Id}]: {(result.Success ? "success" : "incomplete")} — {result.Summary}");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error($"Auto-fix cycle failed: {ex.Message}");
        }
    }

    private static int SeverityRank(string severity) => severity.ToLowerInvariant() switch
    {
        "high" => 3,
        "medium" => 2,
        "low" => 1,
        _ => 0,
    };
}
