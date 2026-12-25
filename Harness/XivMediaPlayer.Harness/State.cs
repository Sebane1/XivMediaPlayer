using System.Text.Json;
using System.Text.Json.Serialization;

namespace XivMediaPlayer.Harness;

public sealed class ProcessedReport
{
    public string FilePath { get; set; } = string.Empty;
    public long Length { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public DateTime ProcessedUtc { get; set; }
    public string? ReportId { get; set; }
    public string? PluginVersion { get; set; }
    public int EntryCount { get; set; }
}

public sealed class FingerprintStats
{
    public string Key { get; set; } = string.Empty;
    public int Count { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public string Category { get; set; } = "other";
    public string Sample { get; set; } = string.Empty;
    public List<string> PluginVersions { get; set; } = new();
    public List<string> Owners { get; set; } = new();
    /// <summary>new | known | fixed-candidate (set when an issue referencing it is fixed).</summary>
    public string Status { get; set; } = "new";
}

public static class IssueStatus
{
    public const string Open = "open";
    public const string Fixing = "fixing";
    public const string Fixed = "fixed";
    public const string Failed = "failed";
    public const string WontFix = "wontfix";
}

public sealed class FixAttempt
{
    public DateTime Utc { get; set; }
    public string BaseRef { get; set; } = string.Empty;
    public string? Branch { get; set; }
    public string? WorktreePath { get; set; }
    public string? SessionId { get; set; }
    public bool ReviewerSucceeded { get; set; }
    public bool BuildSucceeded { get; set; }
    public bool PlaytestSucceeded { get; set; }
    public bool PlaytestSkipped { get; set; }
    /// <summary>Whether the fix branch was merged into the integration branch after verification.</summary>
    public bool MergedToIntegration { get; set; }
    /// <summary>Name of the integration branch the fix was merged into (if any).</summary>
    public string? IntegrationBranch { get; set; }
    public string? Summary { get; set; }
    public string? ArtifactsDirectory { get; set; }
    public TimeSpan Duration { get; set; }
}

public sealed class IssueRecord
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = "other";
    public string Severity { get; set; } = "medium";
    public List<string> FingerprintKeys { get; set; } = new();
    public string Hypothesis { get; set; } = string.Empty;
    public string SuggestedFix { get; set; } = string.Empty;
    public string ReproHint { get; set; } = string.Empty;
    public int Frequency { get; set; }
    public string Status { get; set; } = IssueStatus.Open;
    public DateTime FirstReportedUtc { get; set; }
    public DateTime LastReportedUtc { get; set; }
    public List<FixAttempt> Attempts { get; set; } = new();
    public string? Source { get; set; } // agent | heuristic
}

public sealed class PlaytestRecord
{
    public DateTime Utc { get; set; }
    public string Source { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public double TimeToFirstFrameMs { get; set; }
    public ulong FrameCount { get; set; }
    public List<string> FailureReasons { get; set; } = new();
}

public sealed class HarnessState
{
    public int SchemaVersion { get; set; } = 1;
    public DateTime LastAnalyzedUtc { get; set; }
    public DateTime? LastReviewerConsultUtc { get; set; }
    public Dictionary<string, ProcessedReport> ProcessedReports { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, FingerprintStats> Fingerprints { get; set; } = new(StringComparer.Ordinal);
    public List<IssueRecord> Issues { get; set; } = new();
    public List<PlaytestRecord> Playtests { get; set; } = new();

    [JsonIgnore]
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static HarnessState Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                HarnessState? state = JsonSerializer.Deserialize<HarnessState>(File.ReadAllText(path), JsonOptions);
                if (state != null)
                {
                    return state;
                }
            }
        }
        catch
        {
            // Corrupt state: start fresh rather than crashing.
        }

        return new HarnessState();
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    public IssueRecord? FindIssue(string id)
    {
        return Issues.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
    }
}
