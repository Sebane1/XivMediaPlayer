using System.Text.Json;
using XivMediaPlayer.Harness.Reviewer;
using XivMediaPlayer.Harness.Analysis;
using XivMediaPlayer.Harness.Pipeline;
using XivMediaPlayer.Harness.Playback;

namespace XivMediaPlayer.Harness;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 2;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args.Skip(1).ToArray();

        HarnessConfig config = HarnessConfig.Load(FindConfigArg(rest));
        HarnessLogger log = new(config.ArtifactsDirectory);
        Directory.CreateDirectory(config.ArtifactsDirectory);

        log.Debug($"Repo root: {config.RepoRoot}");
        log.Debug($"Artifacts: {config.ArtifactsDirectory}");
        if (config.SourcePath != null)
        {
            log.Debug($"Config: {config.SourcePath}");
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            log.Warning("Cancellation requested; shutting down...");
            cts.Cancel();
        };

        try
        {
            return command switch
            {
                "analyze" => await RunAnalyzeAsync(config, log, rest, cts.Token),
                "archive" => RunArchive(config, log, rest),
                "pull" => RunPull(config, log, rest),
                "watch" => await RunWatchAsync(config, log, cts.Token),
                "fix" => await RunFixAsync(config, log, rest, cts.Token),
                "playtest" => await RunPlaytestAsync(config, log, rest, cts.Token),
                "selftest" => await RunSelfTestAsync(config, log, rest, cts.Token),
                "help" or "--help" or "-h" => PrintUsageExit(),
                _ => Unknown(command),
            };
        }
        catch (OperationCanceledException)
        {
            log.Warning("Cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            log.Error($"Fatal: {ex}");
            return 1;
        }
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return 2;
    }

    private static int PrintUsageExit()
    {
        PrintUsage();
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
XivMediaPlayer.Harness — diagnostics + headless playback verification harness

Usage:
  XivMediaPlayer.Harness <command> [options]

Commands:
  analyze                Parse diagnostic reports, build an error digest, consult the agent.
    --days N               Only reports from the last N days (default from harness.json).
    --top N                Number of fingerprints in the digest.
    --no-agent             Skip the opencode agent consultation.
    --force-agent          Consult the agent even without new reports.
    --markdown PATH        Digest markdown output path.
    --json PATH            Digest JSON output path.

  archive                Move already-reviewed reports to the archive directory
                         (default <logs directory>\reviewed; see logs.archiveDirectory).
    --dry-run              Only report what would be moved.

  pull                   Copy new reports from the remote share into the watch directory.
                         Dedupes by name+size against processed/archived reports, so
                         re-pulling an unchanged corpus is a no-op.
    --share UNC          Override remote.sharePath for this run.

  watch                  Continuously watch the report directory and re-analyze.
                         (Optional auto-fix per harness.json autofix section.)

  fix                    Run an agent fix cycle for the top open issue(s).
    --issue ID             Fix a specific issue (repeatable).
    --top N                Number of issues to fix (default 1).
    --no-verify            Skip build/playtest verification.
    --keep-worktree        Keep the worktree after the cycle (default).
    --remove-worktree      Remove the worktree after the cycle.
    --base-ref REF         Base branch/ref for new worktrees (default from harness.json).

  playtest <source>      Headless playback verification of a local file or URL.
                         No FFXIV required; frames are decoded via VLC callbacks.
    --name NAME            Label for the test.
    --start-ms N           Start offset in milliseconds.
    --live                 Treat source as a live stream.
    --audio-only           Audio-only playback (no video frame assertions).
    --spatial-audio        Route audio to a WASAPI device (needs an audio endpoint).
    --first-frame-timeout S  Seconds to wait for the first frame (default 25).
    --window S             Sampling window in seconds (default 6).
    --min-frames N         Minimum frames decoded in the window (default 15).
    --allow-errors         Do not fail on surfaced media errors.
    --fail-on-errors       Fail on any surfaced media error (even remote sources).
    --header "K: V"        Extra HTTP header (repeatable).
    --json PATH            Write the result JSON to a file.
  Exit codes: 0 = passed, 1 = failed, 2 = usage/config error.

  selftest               Built-in playback regression (local video + bad source + remote).
    --json PATH            Write the self-test report JSON to a file.

Config: Harness/harness.json (or --config PATH). Artifacts land in Harness/artifacts/.
""");
    }

    private static string? FindConfigArg(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--config")
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static int RunArchive(HarnessConfig config, HarnessLogger log, string[] args)
    {
        bool dryRun = args.Contains("--dry-run");
        HarnessState state = HarnessState.Load(config.StateFilePath);
        int moved = ReportArchiver.ArchiveProcessed(config, state, log, dryRun);
        string archiveDir = ReportArchiver.ResolveArchiveDirectory(config);
        log.Info(dryRun
            ? $"Dry run: {moved} report(s) would be archived to {archiveDir}."
            : $"Archived {moved} report(s) to {archiveDir}.");
        return 0;
    }

    private static int RunPull(HarnessConfig config, HarnessLogger log, string[] args)
    {
        string? shareOverride = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--share" && i + 1 < args.Length)
            {
                shareOverride = args[++i];
            }
            else
            {
                log.Warning($"Ignoring unknown pull option '{args[i]}'.");
            }
        }

        if (!config.Remote.Enabled && shareOverride == null)
        {
            log.Error("Remote pull is disabled (set remote.enabled = true in harness.json, or pass --share UNC).");
            return 2;
        }

        HarnessState state = HarnessState.Load(config.StateFilePath);
        RemoteLogPuller.PullOutcome outcome = RemoteLogPuller.PullNew(config, state, log, shareOverride);

        if (outcome.ShareError != null)
        {
            log.Error(outcome.ShareError);
            return 1;
        }

        log.Info($"Pulled {outcome.Copied.Count} new report(s) from share " +
                 $"(scanned {outcome.Scanned}: {outcome.SkippedKnown} already processed, " +
                 $"{outcome.SkippedArchived} archived, {outcome.SkippedStaged} already staged, " +
                 $"{outcome.SkippedFresh} too fresh).");
        foreach (string copied in outcome.Copied)
        {
            log.Info($"  {Path.GetFileName(copied)}");
        }

        return 0;
    }

    private static async Task<int> RunAnalyzeAsync(HarnessConfig config, HarnessLogger log, string[] args, CancellationToken ct)
    {
        var options = new AnalyzeOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--days" when i + 1 < args.Length && int.TryParse(args[++i], out int days):
                    options.WindowDays = days;
                    break;
                case "--top" when i + 1 < args.Length && int.TryParse(args[++i], out int top):
                    options.TopN = top;
                    break;
                case "--no-agent":
                    options.ConsultReviewer = false;
                    break;
                case "--force-agent":
                    options.ConsultReviewer = true;
                    options.ForceReviewer = true;
                    break;
                case "--markdown" when i + 1 < args.Length:
                    options.MarkdownOutputPath = args[++i];
                    break;
                case "--json" when i + 1 < args.Length:
                    options.JsonOutputPath = args[++i];
                    break;
                default:
                    log.Warning($"Ignoring unknown analyze option '{args[i]}'.");
                    break;
            }
        }

        if (options.ConsultReviewer)
        {
            try
            {
                await BasaltManager.EnsureRunningAsync(config, log, ct);
            }
            catch (Exception ex)
            {
                log.Warning($"basalt not available ({ex.Message}) continuing with heuristic issues");
            }
        }

        HarnessState state = HarnessState.Load(config.StateFilePath);
        var agent = new OpencodeClient(config, log);
        var pipeline = new AnalysisPipeline(config, state, log, agent);

        AnalyzeOutcome outcome = await pipeline.RunAsync(options, ct).ConfigureAwait(false);

        Console.WriteLine();
        Console.WriteLine($"Reports parsed:    {outcome.ParsedReportCount}");
        Console.WriteLine($"New reports:       {outcome.NewReportCount}");
        Console.WriteLine($"Error hits:        {outcome.Digest.TotalErrorHits:N0}");
        Console.WriteLine($"Fingerprints:      {outcome.Digest.Fingerprints.Count}");
        Console.WriteLine($"Digest (markdown): {outcome.MarkdownPath}");
        Console.WriteLine($"Digest (json):     {outcome.JsonPath}");
        if (outcome.ReviewerConsulted)
        {
            Console.WriteLine("Reviewer:           consulted; issues merged into state.");
        }
        else if (outcome.ReviewerError != null)
        {
            Console.WriteLine($"Reviewer:           FAILED ({outcome.ReviewerError}); heuristic issues used.");
        }

        if (outcome.OpenIssues.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Open issues (highest first):");
            foreach (IssueRecord issue in outcome.OpenIssues.Take(10))
            {
                Console.WriteLine($"  [{issue.Id}] ({issue.Severity}/{issue.Category}, freq {issue.Frequency}, attempts {issue.Attempts.Count}) {issue.Title}");
            }
        }

        return 0;
    }

    private static async Task<int> RunWatchAsync(HarnessConfig config, HarnessLogger log, CancellationToken ct)
    {
        await BasaltManager.EnsureRunningAsync(config, log, ct);

        HarnessState state = HarnessState.Load(config.StateFilePath);
        var agent = new OpencodeClient(config, log);
        var analysis = new AnalysisPipeline(config, state, log, agent);
        var fix = new FixPipeline(config, state, log, agent);
        var watch = new WatchService(config, state, log, analysis, fix);

        log.Info("Starting watch mode. Press Ctrl+C to stop.");
        await watch.RunAsync(ct).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RunFixAsync(HarnessConfig config, HarnessLogger log, string[] args, CancellationToken ct)
    {
        var options = new FixOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--issue" when i + 1 < args.Length:
                    options.IssueIds ??= new List<string>();
                    options.IssueIds.Add(args[++i]);
                    break;
                case "--top" when i + 1 < args.Length && int.TryParse(args[++i], out int top):
                    options.TopN = top;
                    break;
                case "--no-verify":
                    options.Verify = false;
                    break;
                case "--keep-worktree":
                    options.KeepWorktree = true;
                    break;
                case "--remove-worktree":
                    options.KeepWorktree = false;
                    break;
                case "--base-ref" when i + 1 < args.Length:
                    options.BaseRef = args[++i];
                    break;
                default:
                    log.Warning($"Ignoring unknown fix option '{args[i]}'.");
                    break;
            }
        }

        HarnessState state = HarnessState.Load(config.StateFilePath);
        if (state.Issues.Count == 0)
        {
            log.Error("No issues in state. Run 'analyze' first to build the digest and issue list.");
            return 2;
        }

        await BasaltManager.EnsureRunningAsync(config, log, ct);

        var agent = new OpencodeClient(config, log);
        var pipeline = new FixPipeline(config, state, log, agent);

        List<FixOutcome> outcomes = await pipeline.RunAsync(options, ct).ConfigureAwait(false);
        if (outcomes.Count == 0)
        {
            return 1;
        }

        bool allOk = outcomes.All(o => o.Success);
        foreach (FixOutcome outcome in outcomes)
        {
            Console.WriteLine($"[{(outcome.Success ? "OK  " : "FAIL")}] {outcome.Issue.Id}: {outcome.Summary}");
        }

        return allOk ? 0 : 1;
    }

    private static async Task<int> RunPlaytestAsync(HarnessConfig config, HarnessLogger log, string[] args, CancellationToken ct)
    {
        string? source = null;
        string? name = null;
        int startTimeMs = 0;
        bool live = false;
        bool audioOnly = false;
        bool spatialAudio = false;
        int firstFrameTimeout = config.Playtest.FirstFrameTimeoutSeconds;
        int windowSeconds = config.Playtest.SampleWindowSeconds;
        int minFrames = config.Playtest.MinFrames;
        bool? failOnError = null;
        Dictionary<string, string>? headers = null;
        string? jsonPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--name" when i + 1 < args.Length:
                    name = args[++i];
                    break;
                case "--start-ms" when i + 1 < args.Length && int.TryParse(args[++i], out int startMs):
                    startTimeMs = startMs;
                    break;
                case "--live":
                    live = true;
                    break;
                case "--audio-only":
                    audioOnly = true;
                    break;
                case "--spatial-audio":
                    spatialAudio = true;
                    break;
                case "--first-frame-timeout" when i + 1 < args.Length && int.TryParse(args[++i], out int fft):
                    firstFrameTimeout = fft;
                    break;
                case "--window" when i + 1 < args.Length && int.TryParse(args[++i], out int window):
                    windowSeconds = window;
                    break;
                case "--min-frames" when i + 1 < args.Length && int.TryParse(args[++i], out int mf):
                    minFrames = mf;
                    break;
                case "--allow-errors":
                    failOnError = false;
                    break;
                case "--fail-on-errors":
                    failOnError = true;
                    break;
                case "--header" when i + 1 < args.Length:
                    string header = args[++i];
                    int colon = header.IndexOf(':');
                    if (colon > 0 && colon < header.Length - 1)
                    {
                        headers ??= new Dictionary<string, string>();
                        headers[header[..colon].Trim()] = header[(colon + 1)..].Trim();
                    }
                    else
                    {
                        log.Warning($"Ignoring malformed --header '{header}' (expected 'Name: Value').");
                    }

                    break;
                case "--json" when i + 1 < args.Length:
                    jsonPath = args[++i];
                    break;
                default:
                    if (!args[i].StartsWith("--", StringComparison.Ordinal) && source == null)
                    {
                        source = args[i];
                    }
                    else
                    {
                        log.Warning($"Ignoring unknown playtest option '{args[i]}'.");
                    }

                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            Console.Error.WriteLine("playtest requires a source: a local file path or http(s)/rtsp URL.");
            return 2;
        }

        var options = new PlaytestOptions
        {
            Source = source,
            Name = name,
            StartTimeMs = startTimeMs,
            Live = live,
            AudioOnly = audioOnly,
            SpatialAudio = spatialAudio,
            FirstFrameTimeoutSeconds = firstFrameTimeout,
            WindowSeconds = windowSeconds,
            MinFrames = minFrames,
            FailOnError = failOnError,
            Headers = headers,
        };

        VlcStager.StagingResult staging;
        try
        {
            staging = VlcStager.EnsureStaged(config, log);
        }
        catch (Exception ex)
        {
            log.Error(ex.Message);
            return 2;
        }

        var sandbox = new PlaybackSandbox(staging.DependenciesDirectory, log);
        PlaytestResult result = await sandbox.RunAsync(options, ct).ConfigureAwait(false);

        string json = result.ToJson();
        if (jsonPath != null)
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(jsonPath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllTextAsync(jsonPath, json, ct).ConfigureAwait(false);
            log.Info($"Result JSON written: {Path.GetFullPath(jsonPath)}");
        }
        else
        {
            Console.WriteLine(json);
        }

        return result.Passed ? 0 : 1;
    }

    private static async Task<int> RunSelfTestAsync(HarnessConfig config, HarnessLogger log, string[] args, CancellationToken ct)
    {
        string? jsonPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--json" && i + 1 < args.Length)
            {
                jsonPath = args[++i];
            }
        }

        HarnessState state = HarnessState.Load(config.StateFilePath);
        SelfTestReport report = await SelfTestRunner.RunAsync(config, state, log, ct).ConfigureAwait(false);

        string json = SelfTestRunner.ToJson(report);
        if (jsonPath != null)
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(jsonPath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllTextAsync(jsonPath, json, ct).ConfigureAwait(false);
            log.Info($"Self-test JSON written: {Path.GetFullPath(jsonPath)}");
        }
        else
        {
            Console.WriteLine(json);
        }

        foreach (SelfTestScenarioResult scenario in report.Scenarios)
        {
            log.Info($"  [{scenario.Outcome.ToUpperInvariant(),-13}] {scenario.Name}: {scenario.Detail}");
        }

        return report.Passed ? 0 : 1;
    }
}
