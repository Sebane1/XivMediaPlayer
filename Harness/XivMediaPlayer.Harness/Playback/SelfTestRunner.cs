using System.Text.Json;
using XivMediaPlayer.Harness.Analysis;

namespace XivMediaPlayer.Harness.Playback;

public sealed class SelfTestScenarioResult
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    /// <summary>passed | failed | skipped | informational</summary>
    public string Outcome { get; set; } = "skipped";
    public string? Detail { get; set; }
    public PlaytestResult? Playtest { get; set; }
}

public sealed class SelfTestReport
{
    public DateTime GeneratedUtc { get; set; }
    public bool Passed { get; set; }
    public List<SelfTestScenarioResult> Scenarios { get; set; } = new();
}

/// <summary>
/// Built-in regression: exercises the headless playback pipeline end-to-end.
/// Scenarios:
///   1. local-video   — a real local file must produce first frame + steady frames.
///   2. bad-source    — a missing file must never produce frames (error reporting sanity).
///   3. remote-video  — optional network check (informational; skipped offline).
/// </summary>
public static class SelfTestRunner
{
    public static async Task<SelfTestReport> RunAsync(
        HarnessConfig config,
        HarnessState? state,
        HarnessLogger log,
        CancellationToken ct)
    {
        var report = new SelfTestReport { GeneratedUtc = DateTime.UtcNow };

        VlcStager.StagingResult staging;
        try
        {
            staging = VlcStager.EnsureStaged(config, log);
        }
        catch (Exception ex)
        {
            report.Passed = false;
            report.Scenarios.Add(new SelfTestScenarioResult
            {
                Name = "vlc-staging",
                Description = "Stage a libVLC runtime for headless playback.",
                Outcome = "failed",
                Detail = ex.Message,
            });
            return report;
        }

        var sandbox = new PlaybackSandbox(staging.DependenciesDirectory, log);

        // Scenario 1: local sample video.
        string? sample = await TestMedia.EnsureSampleVideoAsync(config, log, ct).ConfigureAwait(false);
        if (sample == null)
        {
            report.Scenarios.Add(new SelfTestScenarioResult
            {
                Name = "local-video",
                Description = "Play a local sample video headlessly.",
                Outcome = "skipped",
                Detail = "No sample video available (set playtest.sampleVideoFile or allow downloads).",
            });
        }
        else
        {
            PlaytestResult result = await sandbox.RunAsync(new PlaytestOptions
            {
                Source = sample,
                Name = "local-video",
                FirstFrameTimeoutSeconds = config.Playtest.FirstFrameTimeoutSeconds,
                WindowSeconds = Math.Min(config.Playtest.SampleWindowSeconds, 4),
                MinFrames = config.Playtest.MinFrames,
                FailOnError = false, // transient decoder warnings are tolerated; frame criteria decide.
            }, ct).ConfigureAwait(false);

            bool passed = result.Passed || result.FinishedEarly;
            report.Scenarios.Add(new SelfTestScenarioResult
            {
                Name = "local-video",
                Description = $"Play '{Path.GetFileName(sample)}' and verify frames arrive.",
                Outcome = passed ? "passed" : "failed",
                Detail = passed
                    ? $"first frame {result.TimeToFirstFrameMs:F0} ms, {result.FramesDecoded} frames in window."
                    : string.Join("; ", result.FailureReasons),
                Playtest = result,
            });
        }

        // Scenario 2: bad source must not fabricate frames.
        string missing = Path.Combine(staging.DependenciesDirectory, "definitely-missing-" + Guid.NewGuid().ToString("N") + ".mp4");
        PlaytestResult badResult = await sandbox.RunAsync(new PlaytestOptions
        {
            Source = missing,
            Name = "bad-source",
            FirstFrameTimeoutSeconds = 8,
            WindowSeconds = 2,
            MinFrames = 1,
            FailOnError = false,
        }, ct).ConfigureAwait(false);

        bool badOk = badResult.TimeToFirstFrameMs == null;
        report.Scenarios.Add(new SelfTestScenarioResult
        {
            Name = "bad-source",
            Description = "A missing file must produce no frames (error surface sanity).",
            Outcome = badOk ? "passed" : "failed",
            Detail = badOk
                ? $"no frames as expected; errors surfaced: {badResult.Errors.Sum(e => e.Count)}."
                : $"unexpected first frame after {badResult.TimeToFirstFrameMs:F0} ms.",
            Playtest = badResult,
        });

        // Scenario 3: remote/HLS check (informational).
        string? remote = config.Playtest.SampleHlsUrl;
        if (!string.IsNullOrWhiteSpace(remote))
        {
            try
            {
                using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                probe.DefaultRequestHeaders.UserAgent.ParseAdd("XivMediaPlayerHarness/0.1");
                using var resp = await probe.GetAsync(remote, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                }
            }
            catch (Exception ex)
            {
                report.Scenarios.Add(new SelfTestScenarioResult
                {
                    Name = "remote-stream",
                    Description = "Network playback check (informational).",
                    Outcome = "skipped",
                    Detail = $"Remote probe failed ({ex.Message}); skipping network playback.",
                });
                remote = null;
            }
        }

        if (remote != null)
        {
            PlaytestResult remoteResult = await sandbox.RunAsync(new PlaytestOptions
            {
                Source = remote,
                Name = "remote-stream",
                Live = true,
                FirstFrameTimeoutSeconds = Math.Max(config.Playtest.FirstFrameTimeoutSeconds, 30),
                WindowSeconds = 4,
                MinFrames = 5,
                FailOnError = false,
            }, ct).ConfigureAwait(false);

            bool remoteOk = remoteResult.TimeToFirstFrameMs != null && remoteResult.FramesDecoded > 0;
            report.Scenarios.Add(new SelfTestScenarioResult
            {
                Name = "remote-stream",
                Description = "Play a remote HLS stream headlessly (informational).",
                Outcome = remoteOk ? "passed" : "failed",
                Detail = remoteOk
                    ? $"first frame {remoteResult.TimeToFirstFrameMs:F0} ms, {remoteResult.FramesDecoded} frames."
                    : string.Join("; ", remoteResult.FailureReasons.Count > 0 ? remoteResult.FailureReasons : new[] { "no frames within window" }),
                Playtest = remoteResult,
            });
        }

        report.Passed = report.Scenarios
            .Where(s => s.Outcome is "passed" or "failed")
            .All(s => s.Outcome == "passed");

        // Record history in state.
        if (state != null)
        {
            foreach (SelfTestScenarioResult scenario in report.Scenarios.Where(s => s.Playtest != null))
            {
                state.Playtests.Add(new PlaytestRecord
                {
                    Utc = DateTime.UtcNow,
                    Source = scenario.Playtest!.Source,
                    Passed = scenario.Outcome == "passed",
                    TimeToFirstFrameMs = scenario.Playtest.TimeToFirstFrameMs ?? 0,
                    FrameCount = scenario.Playtest.FramesDecoded,
                    FailureReasons = scenario.Playtest.FailureReasons,
                });
            }

            while (state.Playtests.Count > 200)
            {
                state.Playtests.RemoveAt(0);
            }

            state.Save(config.StateFilePath);
        }

        return report;
    }

    public static string ToJson(SelfTestReport report)
        => JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
}
