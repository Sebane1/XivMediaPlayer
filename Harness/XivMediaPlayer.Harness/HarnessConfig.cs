using System.Text.Json;
using System.Text.Json.Serialization;

namespace XivMediaPlayer.Harness;

/// <summary>
/// Configuration for the diagnostics/verification harness.
/// Loaded from harness.json (searched next to the repo root) or built-in defaults.
/// </summary>
public sealed class HarnessConfig
{
    public LogConfig Logs { get; set; } = new();
    public AnalysisConfig Analysis { get; set; } = new();
    public OpencodeConfig Opencode { get; set; } = new();
    public AutoFixConfig AutoFix { get; set; } = new();
    public PlaytestConfig Playtest { get; set; } = new();
    public RemoteConfig Remote { get; set; } = new();
    public BasaltConfig Basalt { get; set; } = new();

    /// <summary>Absolute path of the config file this instance was loaded from (if any).</summary>
    [JsonIgnore]
    public string? SourcePath { get; set; }

    [JsonIgnore]
    public string RepoRoot { get; set; } = string.Empty;

    [JsonIgnore]
    public string ArtifactsDirectory { get; set; } = string.Empty;

    [JsonIgnore]
    public string StateFilePath { get; set; } = string.Empty;

    [JsonIgnore]
    public string WorktreeRoot { get; set; } = string.Empty;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static HarnessConfig Load(string? explicitPath)
    {
        string repoRoot = RepoLocator.FindRepoRoot();
        string? configPath = explicitPath;
        if (configPath == null)
        {
            string candidate = Path.Combine(repoRoot, "Harness", "harness.json");
            if (File.Exists(candidate))
            {
                configPath = candidate;
            }
        }

        HarnessConfig config = new();
        if (configPath != null && File.Exists(configPath))
        {
            try
            {
                config = JsonSerializer.Deserialize<HarnessConfig>(File.ReadAllText(configPath), JsonOptions) ?? new HarnessConfig();
                config.SourcePath = Path.GetFullPath(configPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[harness] Failed to parse config '{configPath}': {ex.Message}. Using defaults.");
            }
        }

        config.RepoRoot = repoRoot;
        config.ArtifactsDirectory = Path.GetFullPath(config.ArtifactsDirectoryOverride is { Length: > 0 } o ? o : Path.Combine(repoRoot, "Harness", "artifacts"));
        config.StateFilePath = Path.Combine(config.ArtifactsDirectory, "state.json");
        config.WorktreeRoot = Path.GetFullPath(config.WorktreesDirectoryOverride is { Length: > 0 } w ? w : Path.Combine(repoRoot, ".worktrees"));
        return config;
    }

    /// <summary>Optional override read directly from the json file (not part of the public schema).</summary>
    [JsonPropertyName("artifactsDirectory")]
    public string? ArtifactsDirectoryOverride { get; set; }

    [JsonPropertyName("worktreesDirectory")]
    public string? WorktreesDirectoryOverride { get; set; }
}

public sealed class RepoLocator
{
    public static string FindRepoRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "XivMediaPlayer.sln")))
                {
                    return dir.FullName;
                }
            }
        }

        return Environment.CurrentDirectory;
    }
}

public sealed class LogConfig
{
    /// <summary>Directory containing DiagnosticReports *.log files.</summary>
    public string Directory { get; set; } = @"C:\Users\Gaming\Documents\DiagnosticReports";

    /// <summary>File name pattern to consider.</summary>
    public string SearchPattern { get; set; } = "*.log";

    /// <summary>How often the watcher sweeps the directory (seconds).</summary>
    public int PollSeconds { get; set; } = 30;

    /// <summary>A file must be untouched for this long before it is considered complete (ms).</summary>
    public int DebounceMs { get; set; } = 2000;

    /// <summary>Whether the initial sweep treats pre-existing files as new (true) or just baselines them (false).</summary>
    public bool ProcessExistingOnStart { get; set; } = false;

    /// <summary>Move reports to this directory once they have been analyzed (default: &lt;Directory&gt;\reviewed).</summary>
    public string? ArchiveDirectory { get; set; }

    /// <summary>Automatically archive reviewed reports after analyze/watch runs.</summary>
    public bool ArchiveReviewed { get; set; } = true;
}

public sealed class AnalysisConfig
{
    /// <summary>Only consider reports newer than this many days (0 = all).</summary>
    public int WindowDays { get; set; } = 30;

    /// <summary>How many fingerprints to include in the digest.</summary>
    public int TopErrorCount { get; set; } = 15;

    /// <summary>Fingerprints with fewer occurrences than this are still counted but flagged as noise.</summary>
    public int MinCountForIssue { get; set; } = 2;

    /// <summary>Max fingerprint keys / sample lines handed to the reviewer.</summary>
    public int MaxPromptBytes { get; set; } = 48 * 1024;
}

public sealed class OpencodeConfig
{
    public string Binary { get; set; } = "opencode";
    public string? Model { get; set; }
    public string? Agent { get; set; }
    public bool AutoApprove { get; set; } = true;
    public bool ArchiveSessions { get; set; } = true;
    public int SummarizeTimeoutMinutes { get; set; } = 10;
    public int FixTimeoutMinutes { get; set; } = 45;

    /// <summary>Minimum minutes between reviewer consultations in watch mode.</summary>
    public int ConsultIntervalMinutes { get; set; } = 10;
}

public sealed class AutoFixConfig
{
    /// <summary>Whether watch mode may automatically launch fix sessions.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Lowest severity that triggers auto-fix: high | medium | low | none.</summary>
    public string MinSeverity { get; set; } = "medium";

    public int MaxAttemptsPerIssue { get; set; } = 2;

    /// <summary>Run fixer agents inside isolated git worktrees (recommended).</summary>
    public bool UseWorktree { get; set; } = true;

    /// <summary>Base branch new fix worktrees are created from.</summary>
    public string BaseRef { get; set; } = "main";

    /// <summary>Run build + playtest verification after the agent finishes.</summary>
    public bool Verify { get; set; } = true;

    /// <summary>
    /// Verified fix branches are merged into this integration branch (created from
    /// baseRef on first use) for human review before anything reaches baseRef/main.
    /// </summary>
    public string IntegrationBranch { get; set; } = "Log-Investigated-Issues";
}

public sealed class PlaytestConfig
{
    /// <summary>Directory that receives staged libvlc\win-x64 (and ffmpeg.exe). Mirrors the plugin Dependencies layout.</summary>
    public string StagingDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XivMediaPlayerHarness");

    /// <summary>Optional explicit path to a directory already containing libvlc\win-x64 (skips staging).</summary>
    public string? VlcPath { get; set; }

    /// <summary>Optional explicit ffmpeg.exe path (staged next to libvlc for FFmpeg playback tests).</summary>
    public string? FfmpegPath { get; set; }

    public int FirstFrameTimeoutSeconds { get; set; } = 25;
    public int SampleWindowSeconds { get; set; } = 6;
    public int MinFrames { get; set; } = 15;

    /// <summary>Candidate URLs used by selftest when no local sample video is configured.</summary>
    public List<string> SampleVideoUrls { get; set; } = new()
    {
        "https://commondatastorage.googleapis.com/gtv-videos-bucket/sample/ForBiggerBlazes.mp4",
        "https://www.w3schools.com/html/mov_bbb.mp4",
    };

    /// <summary>Known-good HLS stream used by selftest for network playback checks (null disables).</summary>
    public string? SampleHlsUrl { get; set; } = "https://test-streams.mux.dev/x36xhzz/x36xhzz.m3u8";

    /// <summary>Local sample video override. When missing, selftest downloads one into the staging dir.</summary>
    public string? SampleVideoFile { get; set; }
}

public sealed class RemoteConfig
{
    /// <summary>Whether the harness pulls new reports from a remote share (pull command + watch mode).</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>UNC path of the remote share holding reports (e.g. \\SERVER\DiagnosticReports).</summary>
    public string SharePath { get; set; } = string.Empty;

    /// <summary>File name pattern to consider on the share.</summary>
    public string SearchPattern { get; set; } = "*.log";

    /// <summary>How often watch mode checks the share for new reports (seconds).</summary>
    public int PollSeconds { get; set; } = 300;

    /// <summary>
    /// Skip share files written more recently than this (seconds): a file still being
    /// written would be copied in a partial state and never re-pulled. Too-fresh files
    /// are picked up on a later pull cycle.
    /// </summary>
    public int MinAgeSeconds { get; set; } = 30;
}

public sealed class BasaltConfig
{
    // Whether the harness makes sure the basalt LLM server is up before it consults the reviewer
    public bool Enabled { get; set; } = true;

    // Basalt install folder that holds the bin directory and the server config
    // When empty the harness looks for a basalt folder on the desktop
    public string Directory { get; set; } = string.Empty;

    // Port basalt serves on and the harness health checks
    public int Port { get; set; } = 1234;

    // Seconds to wait for basalt to report loaded before giving up
    public int ReadyTimeoutSeconds { get; set; } = 300;

    // Seconds between health polls while waiting for basalt to load
    public int PollSeconds { get; set; } = 3;
}

