using System.Text;
using XivMediaPlayer.Harness.Reviewer;
using XivMediaPlayer.Harness.Analysis;

namespace XivMediaPlayer.Harness.Pipeline;

public sealed class AnalyzeOptions
{
    public int? WindowDays;
    public int? TopN;
    public bool ConsultReviewer = true;
    public bool ForceReviewer = false;
    public bool UpdateState = true;
    public string? MarkdownOutputPath;
    public string? JsonOutputPath;
}

public sealed class AnalyzeOutcome
{
    public required ErrorDigest Digest { get; init; }
    public required string MarkdownPath { get; init; }
    public required string JsonPath { get; init; }
    public int ParsedReportCount { get; init; }
    public int NewReportCount { get; init; }
    public bool ReviewerConsulted { get; init; }
    public string? ReviewerError { get; init; }
    public List<IssueRecord> OpenIssues { get; init; } = new();
}

/// <summary>
/// Parses diagnostic reports, aggregates error fingerprints, writes digests,
/// maintains harness state, and optionally consults the opencode agent to
/// condense fingerprints into actionable issues.
/// </summary>
public sealed class AnalysisPipeline
{
    private readonly HarnessConfig _config;
    private readonly HarnessState _state;
    private readonly HarnessLogger _log;
    private readonly OpencodeClient _reviewer;

    // Parse cache: path -> (length, lastWriteUtc, parsed report)
    private readonly Dictionary<string, (long Length, DateTime WriteUtc, DiagnosticReport Report)> _parseCache =
        new(StringComparer.OrdinalIgnoreCase);

    public AnalysisPipeline(HarnessConfig config, HarnessState state, HarnessLogger log, OpencodeClient agent)
    {
        _config = config;
        _state = state;
        _log = log;
        _reviewer = agent;
    }

    public async Task<AnalyzeOutcome> RunAsync(AnalyzeOptions options, CancellationToken ct)
    {
        int windowDays = options.WindowDays ?? _config.Analysis.WindowDays;
        int topN = options.TopN ?? _config.Analysis.TopErrorCount;

        List<DiagnosticReport> reports = LoadReportsInWindow(windowDays, ct);
        _log.Info($"Analyzed {reports.Count} report(s) in window {(windowDays > 0 ? $"last {windowDays}d" : "all time")}.");

        ErrorDigest digest = ErrorDigest.Build(reports, topN, windowDays);

        // Write digest artifacts.
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        string markdownPath = options.MarkdownOutputPath
            ?? Path.Combine(_config.ArtifactsDirectory, $"digest-{stamp}.md");
        string jsonPath = options.JsonOutputPath
            ?? Path.Combine(_config.ArtifactsDirectory, $"digest-{stamp}.json");
        Directory.CreateDirectory(_config.ArtifactsDirectory);
        await File.WriteAllTextAsync(markdownPath, digest.ToMarkdown(), ct);
        await File.WriteAllTextAsync(jsonPath, digest.ToJson(), ct);

        // Always keep a "latest" copy for easy reference.
        string latestMd = Path.Combine(_config.ArtifactsDirectory, "digest-latest.md");
        string latestJson = Path.Combine(_config.ArtifactsDirectory, "digest-latest.json");
        await File.WriteAllTextAsync(latestMd, digest.ToMarkdown(), ct);
        await File.WriteAllTextAsync(latestJson, digest.ToJson(), ct);

        _log.Info($"Digest written: {markdownPath}");

        int newReports = 0;
        if (options.UpdateState)
        {
            newReports = UpdateStateFromReports(reports);
            _state.LastAnalyzedUtc = DateTime.UtcNow;
            ReconcileIssueFrequencies();
        }

        bool reviewerConsulted = false;
        string? reviewerError = null;

        bool shouldConsult = options.ConsultReviewer
            && (options.ForceReviewer
                || (newReports > 0 && ConsultIntervalElapsed()));

        if (shouldConsult && digest.Fingerprints.Count > 0)
        {
            (bool ok, string? err) = await ConsultReviewerAsync(digest, ct);
            reviewerConsulted = ok;
            reviewerError = err;
            if (options.UpdateState)
            {
                _state.LastReviewerConsultUtc = DateTime.UtcNow;
            }
        }
        else if (options.ConsultReviewer && digest.Fingerprints.Count == 0)
        {
            _log.Info("No error fingerprints in digest; skipping agent consultation.");
        }

        if (options.UpdateState)
        {
            _state.Save(_config.StateFilePath);

            if (_config.Logs.ArchiveReviewed)
            {
                int archived = ReportArchiver.ArchiveProcessed(_config, _state, _log);
                if (archived > 0)
                {
                    _log.Info($"Archived {archived} reviewed report(s) to {ReportArchiver.ResolveArchiveDirectory(_config)}.");
                }
            }
        }

        List<IssueRecord> openIssues = _state.Issues
            .Where(i => i.Status is IssueStatus.Open or IssueStatus.Failed)
            .OrderByDescending(i => SeverityRank(i.Severity))
            .ThenByDescending(i => i.Frequency)
            .ToList();

        return new AnalyzeOutcome
        {
            Digest = digest,
            MarkdownPath = markdownPath,
            JsonPath = jsonPath,
            ParsedReportCount = reports.Count,
            NewReportCount = newReports,
            ReviewerConsulted = reviewerConsulted,
            ReviewerError = reviewerError,
            OpenIssues = openIssues,
        };
    }

    private bool ConsultIntervalElapsed()
    {
        if (_state.LastReviewerConsultUtc == null)
        {
            return true;
        }

        return (DateTime.UtcNow - _state.LastReviewerConsultUtc.Value).TotalMinutes >= _config.Opencode.ConsultIntervalMinutes;
    }

    /// <summary>
    /// Recomputes each issue's frequency from cumulative fingerprint counts so
    /// stale or mismatched keys surface as zero-frequency instead of lying.
    /// </summary>
    private void ReconcileIssueFrequencies()
    {
        foreach (IssueRecord issue in _state.Issues)
        {
            if (issue.FingerprintKeys.Count == 0)
            {
                continue;
            }

            int freq = issue.FingerprintKeys.Sum(k =>
                _state.Fingerprints.TryGetValue(k, out FingerprintStats? stats) ? stats.Count : 0);
            issue.Frequency = freq;
        }
    }

    private List<DiagnosticReport> LoadReportsInWindow(int windowDays, CancellationToken ct)
    {
        string dir = _config.Logs.Directory;
        if (!Directory.Exists(dir))
        {
            _log.Warning($"Log directory does not exist: {dir}");
            return new List<DiagnosticReport>();
        }

        DateTime cutoff = windowDays > 0 ? DateTime.UtcNow.AddDays(-windowDays) : DateTime.MinValue;
        var reports = new List<DiagnosticReport>();

        foreach (string file in Directory.EnumerateFiles(dir, _config.Logs.SearchPattern, SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();

            FileInfo info;
            try
            {
                info = new FileInfo(file);
            }
            catch (IOException)
            {
                continue;
            }

            // Cheap pre-filter using the filename timestamp (yyyyMMdd_HHmmss_...).
            string name = Path.GetFileName(file);
            if (windowDays > 0 && name.Length >= 15
                && DateTime.TryParseExact(name[..15], "yyyyMMdd_HHmmss",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out DateTime fileDate)
                && fileDate < cutoff)
            {
                continue;
            }

            try
            {
                DiagnosticReport report = ParseWithCache(file, info);
                if (windowDays > 0 && report.ReportDateUtc < cutoff)
                {
                    continue;
                }

                reports.Add(report);
            }
            catch (Exception ex)
            {
                _log.Warning($"Failed to parse report '{file}': {ex.Message}");
            }
        }

        return reports;
    }

    private DiagnosticReport ParseWithCache(string file, FileInfo info)
    {
        if (_parseCache.TryGetValue(file, out var cached)
            && cached.Length == info.Length
            && cached.WriteUtc == info.LastWriteTimeUtc)
        {
            return cached.Report;
        }

        DiagnosticReport report = DiagnosticReport.Parse(file);
        _parseCache[file] = (info.Length, info.LastWriteTimeUtc, report);
        return report;
    }

    /// <summary>
    /// Marks newly seen reports as processed and folds their fingerprints into
    /// cumulative state stats. Returns the number of genuinely new reports.
    /// </summary>
    private int UpdateStateFromReports(IReadOnlyList<DiagnosticReport> reports)
    {
        int newCount = 0;
        foreach (DiagnosticReport report in reports)
        {
            string key = Path.GetFullPath(report.FilePath);
            bool isNew = !_state.ProcessedReports.TryGetValue(key, out ProcessedReport? prev)
                || prev.Length != report.FileLength
                || prev.LastWriteUtc != report.FileWriteUtc;

            _state.ProcessedReports[key] = new ProcessedReport
            {
                FilePath = key,
                Length = report.FileLength,
                LastWriteUtc = report.FileWriteUtc,
                ProcessedUtc = DateTime.UtcNow,
                ReportId = report.ReportId,
                PluginVersion = report.PluginVersion,
                EntryCount = report.Entries.Count,
            };

            if (!isNew)
            {
                continue;
            }

            newCount++;
            foreach (string entry in report.Entries)
            {
                FingerprintHit? hit = ErrorFingerprinter.HitFromEntry(entry);
                if (hit == null)
                {
                    continue;
                }

                if (!_state.Fingerprints.TryGetValue(hit.Key, out FingerprintStats? stats))
                {
                    stats = new FingerprintStats
                    {
                        Key = hit.Key,
                        Category = hit.Category,
                        FirstSeenUtc = report.ReportDateUtc,
                        Sample = SecretRedactor.Redact(hit.RawLine.Length > 400 ? hit.RawLine[..400] : hit.RawLine),
                        Status = "new",
                    };
                    _state.Fingerprints[hit.Key] = stats;
                }

                stats.Count++;
                stats.LastSeenUtc = report.ReportDateUtc;
                if (!string.IsNullOrEmpty(report.PluginVersion) && !stats.PluginVersions.Contains(report.PluginVersion))
                {
                    stats.PluginVersions.Add(report.PluginVersion);
                }

                if (!string.IsNullOrEmpty(report.OwnerId))
                {
                    string owner = ErrorFingerprinter.ShortOwner(report.OwnerId);
                    if (!stats.Owners.Contains(owner))
                    {
                        stats.Owners.Add(owner);
                    }
                }
            }
        }

        return newCount;
    }

    private async Task<(bool Ok, string? Error)> ConsultReviewerAsync(ErrorDigest digest, CancellationToken ct)
    {
        string digestMarkdown = digest.ToMarkdown();
        string digestPath = Path.Combine(_config.ArtifactsDirectory, $"digest-agent-{DateTime.UtcNow:yyyyMMdd-HHmmss}.md");
        await File.WriteAllTextAsync(digestPath, digestMarkdown, ct);

        string prompt = BuildSummarizePrompt(digest, digestMarkdown);
        int maxPromptBytes = _config.Analysis.MaxPromptBytes;
        string? attach = null;
        if (Encoding.UTF8.GetByteCount(prompt) > maxPromptBytes)
        {
            // Keep the prompt small; the full digest is attached as a file instead.
            prompt = TruncateForPrompt(digest, maxPromptBytes / 2);
            attach = digestPath;
        }

        _log.Info("Consulting opencode agent to condense errors into issues...");
        AgentRunResult result = await _reviewer.RunAsync(new AgentRunOptions
        {
            Title = $"harness-summarize-{DateTime.UtcNow:yyyyMMdd-HHmmss}",
            Prompt = prompt,
            Timeout = TimeSpan.FromMinutes(_config.Opencode.SummarizeTimeoutMinutes),
            AttachFile = attach,
            WorkingDirectory = _config.RepoRoot,
        }, ct);

        string outDir = Path.Combine(_config.ArtifactsDirectory, "agent");
        Directory.CreateDirectory(outDir);
        await File.WriteAllTextAsync(Path.Combine(outDir, $"summarize-{DateTime.UtcNow:yyyyMMdd-HHmmss}.txt"),
            result.Text + Environment.NewLine + Environment.NewLine + "--- STDERR ---" + Environment.NewLine + result.StdErr, ct);

        if (!result.Success)
        {
            string error = result.TimedOut
                ? $"Reviewer timed out after {_config.Opencode.SummarizeTimeoutMinutes} minutes."
                : result.ErrorMessage ?? $"Reviewer exited with code {result.ExitCode}: {Truncate(result.StdErr, 500)}";
            _log.Warning($"Reviewer consultation failed: {error}. Falling back to heuristic issues.");
            MergeHeuristicIssues(digest);
            return (false, error);
        }

        List<ReviewerIssue> issues = ReviewerIssueParser.ParseIssues(result.Text);
        if (issues.Count == 0)
        {
            _log.Warning("Reviewer returned no parseable issues; falling back to heuristic issues.");
            MergeHeuristicIssues(digest);
            return (false, "Reviewer response contained no parseable JSON issues.");
        }

        MergeReviewerIssues(digest, issues);
        _log.Info($"Reviewer condensed digest into {issues.Count} issue(s). Session: {result.SessionId ?? "n/a"}");
        return (true, null);
    }

    private string BuildSummarizePrompt(ErrorDigest digest, string digestMarkdown)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are triaging error reports submitted by users of XivMediaPlayer, a Windows plugin that adds video players to Final Fantasy XIV (FFXIV).");
        sb.AppendLine();
        sb.AppendLine("STRICT RULES — read first:");
        sb.AppendLine("- DO NOT use any tools. Do not read files, do not run commands, do not search the repository.");
        sb.AppendLine("- The digest below contains everything you need. Answer immediately from the digest alone.");
        sb.AppendLine("- Copy fingerprint keys verbatim from the backticked strings in the digest table.");
        sb.AppendLine();
        sb.AppendLine($"The digest aggregates {digest.ReportCount} diagnostic reports covering the recent window. Each fingerprint is a normalized error signature with an occurrence count.");
        sb.AppendLine();
        sb.AppendLine("Context about the codebase (for grounding hypotheses — do NOT explore it):");
        sb.AppendLine("- MediaPlayerCore/MediaObject.cs — VLC playback per media object (video callbacks into LastFrame buffer, audio callbacks, SABR resume seeks)");
        sb.AppendLine("- MediaPlayerCore/MediaManager.cs — stream lifecycle, volumes, error aggregation");
        sb.AppendLine("- MediaPlayerCore/StreamProxy.cs — local stream proxy (127.0.0.1 proxy_media URLs in errors come from here)");
        sb.AppendLine("- MediaPlayerCore/FFmpegMediaObject.cs — ffmpeg-based playback (emulation mode)");
        sb.AppendLine("- MediaPlayerCore/YtDlp/YtDlpManager.cs — yt-dlp integration, YouTube SABR buffering");
        sb.AppendLine("- XivMediaPlayer/Plugin.cs — Dalamud plugin entry point, UI, commands");
        sb.AppendLine("- XivMediaPlayer.Server — report collection server (writes these DiagnosticReports files)");
        sb.AppendLine();
        sb.AppendLine("Task: condense the digest into the most common underlying errors (at most 8 issues).");
        sb.AppendLine("Group related fingerprints into distinct issues. Do not invent issues not supported by the digest.");
        sb.AppendLine("Prefer issues that are actionable in the codebase listed above.");
        sb.AppendLine();
        sb.AppendLine("Respond with ONLY a JSON object — no markdown fences, no commentary — matching exactly:");
        sb.AppendLine("{\"issues\":[{\"id\":\"kebab-case-slug\",\"title\":\"short human title\",\"category\":\"playback|network|ytdlp|rendering|audio|exception|browser|crash|other\",\"severity\":\"high|medium|low\",\"fingerprintKeys\":[\"<verbatim fingerprint key from the digest>\"],\"hypothesis\":\"likely root cause in the codebase\",\"suggestedFix\":\"concrete minimal fix approach referencing files/symbols\",\"reproHint\":\"how to reproduce, e.g. a playtest command\"}]}");
        sb.AppendLine();
        sb.AppendLine($"Rules:");
        sb.AppendLine($"- Every fingerprint with count >= {_config.Analysis.MinCountForIssue} must be covered by exactly one issue (its key listed verbatim in fingerprintKeys).");
        sb.AppendLine("- fingerprintKeys must be copied VERBATIM from the full backticked key under each '### N.' heading in the 'Fingerprint details' section — NOT from the summary table (table cells may be truncated with '...').");
        sb.AppendLine("- severity: high = media cannot play / plugin crashes; medium = degraded experience; low = cosmetic or rare.");
        sb.AppendLine();
        sb.AppendLine("=== DIGEST ===");
        sb.AppendLine(digestMarkdown);
        return sb.ToString();
    }

    private string TruncateForPrompt(ErrorDigest digest, int maxBytes)
    {
        // Shrink the prompt by halving the number of fingerprint details until it fits.
        int count = digest.Fingerprints.Count;
        string prompt = BuildSummarizePrompt(digest, digest.ToMarkdown());
        while (Encoding.UTF8.GetByteCount(prompt) > maxBytes && count > 1)
        {
            count = Math.Max(1, count / 2);
            ErrorDigest trimmed = new()
            {
                GeneratedUtc = digest.GeneratedUtc,
                WindowDays = digest.WindowDays,
                ReportCount = digest.ReportCount,
                EntryCount = digest.EntryCount,
                TotalErrorHits = digest.TotalErrorHits,
                Fingerprints = digest.Fingerprints.Take(count).ToList(),
            };
            prompt = BuildSummarizePrompt(trimmed, trimmed.ToMarkdown());
        }

        if (Encoding.UTF8.GetByteCount(prompt) > maxBytes)
        {
            prompt = prompt[..maxBytes];
        }

        return prompt;
    }

    private void MergeReviewerIssues(ErrorDigest digest, List<ReviewerIssue> reviewerIssues)
    {
        Dictionary<string, int> countsByKey = digest.Fingerprints.ToDictionary(f => f.Key, f => f.Count, StringComparer.Ordinal);

        foreach (ReviewerIssue ai in reviewerIssues)
        {
            IssueRecord? existing = _state.FindIssue(ai.Id);
            if (existing == null && ai.FingerprintKeys.Count > 0)
            {
                existing = _state.Issues.FirstOrDefault(i =>
                    i.FingerprintKeys.Count > 0 &&
                    i.FingerprintKeys.Intersect(ai.FingerprintKeys, StringComparer.Ordinal).Count() >=
                        Math.Min(2, ai.FingerprintKeys.Count));
            }

            if (existing == null)
            {
                existing = new IssueRecord
                {
                    Id = ai.Id,
                    Status = IssueStatus.Open,
                    FirstReportedUtc = DateTime.UtcNow,
                    Source = "agent",
                };
                _state.Issues.Add(existing);
                _log.Info($"New issue: [{existing.Id}] {ai.Title}");
            }
            else if (existing.Status == IssueStatus.Fixed && RecurredAfterFix(existing))
            {
                _log.Warning($"Issue [{existing.Id}] was previously fixed but new reports postdate the fix — marking open again.");
                existing.Status = IssueStatus.Open;
            }

            existing.Title = ai.Title;
            existing.Category = ai.Category;
            existing.Severity = ai.Severity;
            existing.Hypothesis = ai.Hypothesis;
            existing.SuggestedFix = ai.SuggestedFix;
            existing.ReproHint = ai.ReproHint;
            existing.LastReportedUtc = DateTime.UtcNow;
            existing.Source ??= "agent";

            // Union fingerprint keys, resolving each agent-supplied key to the
            // canonical digest key (agents sometimes copy truncated table cells).
            var merged = new List<string>(existing.FingerprintKeys);
            foreach (string rawKey in ai.FingerprintKeys)
            {
                string? canonical = ResolveFingerprintKey(rawKey, countsByKey);
                if (canonical == null)
                {
                    _log.Warning($"Reviewer key for [{ai.Id}] did not match any digest fingerprint: '{Truncate(rawKey, 120)}'");
                    canonical = rawKey;
                }
                else if (!string.Equals(canonical, rawKey, StringComparison.Ordinal))
                {
                    _log.Debug($"Resolved agent key to canonical fingerprint: '{Truncate(rawKey, 80)}' -> '{Truncate(canonical, 80)}'");
                }

                if (!merged.Contains(canonical, StringComparer.Ordinal))
                {
                    merged.Add(canonical);
                }
            }

            existing.FingerprintKeys = merged;
            existing.Frequency = merged.Sum(k => countsByKey.GetValueOrDefault(k, 0));

            foreach (string key in merged)
            {
                if (_state.Fingerprints.TryGetValue(key, out FingerprintStats? stats))
                {
                    stats.Status = "known";
                }
            }
        }
    }

    /// <summary>
    /// True when any of the issue's fingerprints was last seen in a report newer
    /// than the most recent successful fix attempt. Re-analyzing history must not
    /// reopen an issue based on reports that predate the fix.
    /// </summary>
    private bool RecurredAfterFix(IssueRecord issue)
    {
        DateTime? lastFixUtc = null;
        foreach (FixAttempt attempt in issue.Attempts)
        {
            if (attempt.ReviewerSucceeded && attempt.BuildSucceeded
                && (lastFixUtc == null || attempt.Utc > lastFixUtc.Value))
            {
                lastFixUtc = attempt.Utc;
            }
        }

        if (lastFixUtc == null)
        {
            return true;
        }

        foreach (string key in issue.FingerprintKeys)
        {
            if (_state.Fingerprints.TryGetValue(key, out FingerprintStats? stats)
                && stats.LastSeenUtc > lastFixUtc.Value)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Maps an agent-supplied fingerprint key onto a canonical digest key.
    /// Handles exact matches, truncated copies (table cells end in "..."), and prefixes.
    /// </summary>
    private static string? ResolveFingerprintKey(string agentKey, Dictionary<string, int> countsByKey)
    {
        if (countsByKey.ContainsKey(agentKey))
        {
            return agentKey;
        }

        string candidate = agentKey.TrimEnd();
        if (candidate.EndsWith("...", StringComparison.Ordinal))
        {
            candidate = candidate[..^3].TrimEnd();
        }

        if (candidate.Length == 0)
        {
            return null;
        }

        foreach (string key in countsByKey.Keys)
        {
            if (key.StartsWith(candidate, StringComparison.Ordinal)
                || candidate.StartsWith(key, StringComparison.Ordinal))
            {
                return key;
            }
        }

        return null;
    }

    /// <summary>Fallback issue generation when the agent is unavailable: one issue per hot category.</summary>
    private void MergeHeuristicIssues(ErrorDigest digest)
    {
        var groups = digest.Fingerprints
            .GroupBy(f => f.Category, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Sum(f => f.Count) >= _config.Analysis.MinCountForIssue)
            .OrderByDescending(g => g.Sum(f => f.Count))
            .ToList();

        foreach (var group in groups)
        {
            string id = $"heuristic-{group.Key.ToLowerInvariant()}";
            IssueRecord? issue = _state.FindIssue(id);
            if (issue == null)
            {
                issue = new IssueRecord { Id = id, Status = IssueStatus.Open, FirstReportedUtc = DateTime.UtcNow, Source = "heuristic" };
                _state.Issues.Add(issue);
            }

            var keys = group.Select(f => f.Key).ToList();
            issue.Title = $"{group.Key} errors ({keys.Count} fingerprint group)";
            issue.Category = ReviewerIssueParser.NormalizeCategory(group.Key);
            issue.FingerprintKeys = keys;
            issue.Frequency = group.Sum(f => f.Count);
            issue.Severity = issue.Frequency >= 20 ? "high" : issue.Frequency >= 5 ? "medium" : "low";
            issue.Hypothesis = "Heuristic grouping (agent unavailable).";
            issue.SuggestedFix = "Investigate the sampled errors for this category.";
            issue.LastReportedUtc = DateTime.UtcNow;
        }
    }

    private static int SeverityRank(string severity) => severity.ToLowerInvariant() switch
    {
        "high" => 3,
        "medium" => 2,
        "low" => 1,
        _ => 0,
    };

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max] + "...";
}
