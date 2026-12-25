using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using XivMediaPlayer.Harness.Analysis;
using MediaPlayerCore;

namespace XivMediaPlayer.Harness.Playback;

public sealed class PlaytestOptions
{
    public required string Source { get; init; }
    public string? Name { get; init; }
    public int StartTimeMs { get; init; }
    public bool Live { get; init; }
    public bool AudioOnly { get; init; }
    /// <summary>Route decoded audio to a WASAPI device (requires an audio endpoint).</summary>
    public bool SpatialAudio { get; init; }
    public int FirstFrameTimeoutSeconds { get; init; } = 25;
    public int WindowSeconds { get; init; } = 6;
    public int MinFrames { get; init; } = 15;
    /// <summary>null = auto: fail on any error for local files, tolerate transient errors for remote sources.</summary>
    public bool? FailOnError { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
}

public sealed class PlaytestErrorEntry
{
    public string Message { get; set; } = string.Empty;
    public int Count { get; set; }
    public DateTime FirstUtc { get; set; }
}

public sealed class PlaytestResult
{
    public string Source { get; set; } = string.Empty;
    public string? Name { get; set; }
    public bool IsLocal { get; set; }
    public DateTime StartedUtc { get; set; }
    public double DurationMs { get; set; }
    public double? TimeToFirstFrameMs { get; set; }
    public ulong FramesAtWindowStart { get; set; }
    public ulong FramesAtWindowEnd { get; set; }
    public ulong FramesDecoded { get; set; }
    public double Fps { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int TrueWidth { get; set; }
    public int TrueHeight { get; set; }
    public string? FinalVlcState { get; set; }
    public long? LengthMs { get; set; }
    public long? PositionMs { get; set; }
    public bool FinishedEarly { get; set; }
    public List<PlaytestErrorEntry> Errors { get; set; } = new();
    public bool Passed { get; set; }
    public List<string> FailureReasons { get; set; } = new();

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });
}

/// <summary>
/// Drives MediaPlayerCore headlessly (no FFXIV, no Dalamud, no window):
/// MediaManager + MediaObject decode via VLC and push frames into the LastFrame
/// buffer through callbacks, which this sandbox samples and asserts on.
/// </summary>
public sealed class PlaybackSandbox
{
    private readonly string _dependenciesDirectory;
    private readonly HarnessLogger _log;

    public PlaybackSandbox(string dependenciesDirectory, HarnessLogger log)
    {
        _dependenciesDirectory = dependenciesDirectory;
        _log = log;
    }

    public async Task<PlaytestResult> RunAsync(PlaytestOptions options, CancellationToken ct)
    {
        var result = new PlaytestResult
        {
            Source = options.Source,
            Name = options.Name,
            IsLocal = TestMedia.IsLocalFile(options.Source),
            StartedUtc = DateTime.UtcNow,
        };

        bool failOnError = options.FailOnError ?? result.IsLocal;

        var player = new FakeMediaGameObject("harness-player");
        var camera = new FakeMediaGameObject("harness-camera");

        var errors = new Dictionary<string, PlaytestErrorEntry>(StringComparer.Ordinal);
        bool finishedEarly = false;

        MediaManager? manager = null;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            manager = new MediaManager(player, camera, _dependenciesDirectory);
            manager.OnErrorReceived += (_, e) =>
            {
                string message = e.Exception?.Message ?? "unknown error";
                lock (errors)
                {
                    string key = ErrorFingerprinter.Normalize(message);
                    if (errors.TryGetValue(key, out PlaytestErrorEntry? entry))
                    {
                        entry.Count++;
                    }
                    else
                    {
                        errors[key] = new PlaytestErrorEntry
                        {
                            Message = message.Length > 400 ? message[..400] : message,
                            Count = 1,
                            FirstUtc = DateTime.UtcNow,
                        };
                    }
                }

                _log.Debug($"[playtest] Media error: {message}");
            };
            manager.OnPlaybackFinished += (_, _) =>
            {
                finishedEarly = true;
            };

            _log.Info($"[playtest] Playing '{Truncate(options.Source, 120)}' (live={options.Live}, audioOnly={options.AudioOnly}, spatial={options.SpatialAudio})");

            manager.PlayStream(
                player,
                options.Source,
                spatialAllowed: options.SpatialAudio,
                startTimeMs: options.StartTimeMs,
                httpHeaders: options.Headers,
                audioOnly: options.AudioOnly,
                isLiveStream: options.Live);

            // Phase 1: wait for playback to actually produce output.
            double firstFrameTimeoutMs = options.FirstFrameTimeoutSeconds * 1000.0;
            double? timeToFirstFrame = null;

            if (!options.AudioOnly)
            {
                while (stopwatch.ElapsedMilliseconds < firstFrameTimeoutMs && !ct.IsCancellationRequested)
                {
                    if (HasVideoFrame(manager))
                    {
                        timeToFirstFrame = stopwatch.Elapsed.TotalMilliseconds;
                        break;
                    }

                    if (finishedEarly)
                    {
                        break;
                    }

                    await Task.Delay(200, ct).ConfigureAwait(false);
                }

                result.TimeToFirstFrameMs = timeToFirstFrame;
                if (timeToFirstFrame == null)
                {
                    result.FailureReasons.Add($"no-first-frame-within-{options.FirstFrameTimeoutSeconds}s");
                }
                else
                {
                    _log.Info($"[playtest] First frame after {timeToFirstFrame.Value:F0} ms.");
                }
            }
            else
            {
                // Audio-only: wait for the stream to reach a playing state.
                double audioWaitMs = Math.Min(firstFrameTimeoutMs, 15000);
                while (stopwatch.ElapsedMilliseconds < audioWaitMs && !ct.IsCancellationRequested)
                {
                    MediaObject? stream = manager.ActiveStream;
                    if (stream != null && stream.PlaybackState == NAudio.Wave.PlaybackState.Playing)
                    {
                        break;
                    }

                    if (finishedEarly)
                    {
                        break;
                    }

                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
            }

            // Phase 2: sample the playback window.
            ulong framesAtStart = ReadFrameCount(manager);
            DateTime sampleStart = DateTime.UtcNow;
            DateTime windowEnd = sampleStart.AddSeconds(options.WindowSeconds);
            var stateTransitions = new List<string>();

            while (DateTime.UtcNow < windowEnd && !ct.IsCancellationRequested)
            {
                MediaObject? stream = manager.ActiveStream;
                if (stream != null)
                {
                    string vlcState = stream.VlcState.ToString();
                    if (stateTransitions.Count == 0 || stateTransitions[^1] != vlcState)
                    {
                        stateTransitions.Add(vlcState);
                        _log.Debug($"[playtest] VLC state: {vlcState}");
                    }
                }

                if (finishedEarly)
                {
                    break;
                }

                await Task.Delay(400, ct).ConfigureAwait(false);
            }

            ulong framesAtEnd = ReadFrameCount(manager);
            double sampledSeconds = Math.Max(0.25, (DateTime.UtcNow - sampleStart).TotalSeconds);

            // Collect final metrics.
            lock (manager.FrameLock)
            {
                result.FramesAtWindowStart = framesAtStart;
                result.FramesAtWindowEnd = framesAtEnd;
                result.Width = manager.LastFrameWidth;
                result.Height = manager.LastFrameHeight;
                result.TrueWidth = manager.LastFrameTrueWidth;
                result.TrueHeight = manager.LastFrameTrueHeight;
            }

            result.FramesDecoded = framesAtEnd >= framesAtStart ? framesAtEnd - framesAtStart : 0;
            result.Fps = Math.Round(result.FramesDecoded / sampledSeconds, 2);
            result.FinishedEarly = finishedEarly;

            MediaObject? active = manager.ActiveStream;
            if (active != null)
            {
                result.FinalVlcState = active.VlcState.ToString();
                result.LengthMs = active.Length > 0 ? active.Length : null;
                result.PositionMs = active.Time;
            }

            lock (errors)
            {
                result.Errors = errors.Values
                    .OrderByDescending(e => e.Count)
                    .ThenBy(e => e.Message, StringComparer.Ordinal)
                    .Take(30)
                    .ToList();
            }

            // Evaluate pass/fail.
            if (!options.AudioOnly)
            {
                if (result.TimeToFirstFrameMs == null && !finishedEarly)
                {
                    // already recorded
                }
                else if (result.TimeToFirstFrameMs == null && finishedEarly && result.FramesDecoded == 0)
                {
                    result.FailureReasons.Add("playback-finished-without-frames");
                }

                if (result.TimeToFirstFrameMs != null && result.FramesDecoded < (ulong)options.MinFrames && !finishedEarly)
                {
                    result.FailureReasons.Add($"insufficient-frames ({result.FramesDecoded} < {options.MinFrames})");
                }
                else if (result.FramesDecoded == 0 && result.TimeToFirstFrameMs != null && !finishedEarly)
                {
                    result.FailureReasons.Add("no-frame-progress");
                }
            }

            if (result.Errors.Count > 0 && failOnError)
            {
                result.FailureReasons.Add($"errors-detected ({result.Errors.Sum(e => e.Count)} total)");
            }

            result.Passed = result.FailureReasons.Count == 0;
        }
        catch (OperationCanceledException)
        {
            result.FailureReasons.Add("cancelled");
            result.Passed = false;
        }
        catch (Exception ex)
        {
            _log.Error($"[playtest] Sandbox exception: {ex}");
            result.FailureReasons.Add($"sandbox-exception: {ex.Message}");
            result.Passed = false;
        }
        finally
        {
            stopwatch.Stop();
            result.DurationMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1);

            if (manager != null)
            {
                // VLC teardown can block; give it a bounded window on a background thread.
                MediaManager managerRef = manager;
                _ = Task.Run(() =>
                {
                    try
                    {
                        managerRef.StopStream();
                        managerRef.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _log.Debug($"[playtest] Cleanup exception (ignored): {ex.Message}");
                    }
                });
            }
        }

        _log.Info($"[playtest] {(result.Passed ? "PASS" : "FAIL")} {result.Source} — " +
            $"firstFrame={result.TimeToFirstFrameMs?.ToString("F0") ?? "n/a"}ms, " +
            $"frames={result.FramesDecoded}, fps={result.Fps}, size={result.TrueWidth}x{result.TrueHeight}, " +
            $"state={result.FinalVlcState ?? "n/a"}, errors={result.Errors.Sum(e => e.Count)}" +
            (result.FailureReasons.Count > 0 ? $", reasons={string.Join("; ", result.FailureReasons)}" : string.Empty));

        return result;
    }

    private static bool HasVideoFrame(MediaManager manager)
    {
        lock (manager.FrameLock)
        {
            return manager.LastFrameCount > 0 && manager.LastFrame.Length > 0;
        }
    }

    private static ulong ReadFrameCount(MediaManager manager)
    {
        lock (manager.FrameLock)
        {
            return manager.LastFrameCount;
        }
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "...";
}
