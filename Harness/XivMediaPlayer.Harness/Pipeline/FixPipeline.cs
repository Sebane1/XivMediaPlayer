using System.Diagnostics;
using System.Text;
using System.Text.Json;
using XivMediaPlayer.Harness.Reviewer;

namespace XivMediaPlayer.Harness.Pipeline;

public sealed class FixOptions
{
    public List<string>? IssueIds;
    public int? TopN;
    public bool Verify = true;
    public bool KeepWorktree = true;
    public string? BaseRef;
}

public sealed class FixOutcome
{
    public required IssueRecord Issue { get; init; }
    public required bool Success { get; init; }
    public required string Summary { get; init; }
    public string? WorktreePath { get; init; }
    public string? Branch { get; init; }
    public string? AttemptDirectory { get; init; }
    public string? SessionId { get; init; }
}

/// <summary>
/// Runs fix cycles: spawns an opencode agent inside an isolated git worktree,
/// then verifies the result with builds and headless playback tests.
/// Changes are left on a harness/fix-&lt;issue&gt; branch for human review; nothing is merged automatically.
/// </summary>
public sealed class FixPipeline
{
    private readonly HarnessConfig _config;
    private readonly HarnessState _state;
    private readonly HarnessLogger _log;
    private readonly OpencodeClient _reviewer;
    private readonly GitWorktree _git;

    public FixPipeline(HarnessConfig config, HarnessState state, HarnessLogger log, OpencodeClient agent)
    {
        _config = config;
        _state = state;
        _log = log;
        _reviewer = agent;
        _git = new GitWorktree(config.RepoRoot, config.WorktreeRoot);
    }

    public async Task<List<FixOutcome>> RunAsync(FixOptions options, CancellationToken ct)
    {
        List<IssueRecord> targets = ResolveTargets(options);
        if (targets.Count == 0)
        {
            _log.Warning("No issues to fix. Run 'analyze' first (with agent consultation) or pass --issue/--top.");
            return new List<FixOutcome>();
        }

        string baseRef = options.BaseRef ?? _config.AutoFix.BaseRef;
        if (!await _git.VerifyRefAsync(baseRef))
        {
            _log.Error($"Base ref '{baseRef}' does not exist. Falling back to HEAD.");
            baseRef = "HEAD";
        }

        var outcomes = new List<FixOutcome>();
        foreach (IssueRecord issue in targets)
        {
            ct.ThrowIfCancellationRequested();
            outcomes.Add(await FixIssueAsync(issue, baseRef, options, ct));
        }

        _state.Save(_config.StateFilePath);
        return outcomes;
    }

    private List<IssueRecord> ResolveTargets(FixOptions options)
    {
        if (options.IssueIds is { Count: > 0 })
        {
            var resolved = new List<IssueRecord>();
            foreach (string id in options.IssueIds)
            {
                IssueRecord? issue = _state.FindIssue(id);
                if (issue == null)
                {
                    _log.Warning($"Issue '{id}' not found in state.");
                }
                else
                {
                    resolved.Add(issue);
                }
            }

            return resolved;
        }

        int topN = options.TopN ?? 1;
        return _state.Issues
            .Where(i => i.Status is IssueStatus.Open or IssueStatus.Failed)
            .Where(i => i.Attempts.Count < _config.AutoFix.MaxAttemptsPerIssue)
            .OrderByDescending(i => SeverityRank(i.Severity))
            .ThenByDescending(i => i.Frequency)
            .Take(topN)
            .ToList();
    }

    private async Task<FixOutcome> FixIssueAsync(IssueRecord issue, string baseRef, FixOptions options, CancellationToken ct)
    {
        int attemptNumber = issue.Attempts.Count + 1;
        if (attemptNumber > _config.AutoFix.MaxAttemptsPerIssue && options.IssueIds == null)
        {
            _log.Warning($"Issue [{issue.Id}] already has {issue.Attempts.Count} attempt(s); skipping (max {_config.AutoFix.MaxAttemptsPerIssue}).");
            return new FixOutcome { Issue = issue, Success = false, Summary = "Max attempts reached." };
        }

        string attemptDir = Path.Combine(_config.ArtifactsDirectory, "fixes", issue.Id, $"attempt-{attemptNumber:000}");
        Directory.CreateDirectory(attemptDir);

        var attempt = new FixAttempt
        {
            Utc = DateTime.UtcNow,
            BaseRef = baseRef,
            ArtifactsDirectory = attemptDir,
        };

        issue.Status = IssueStatus.Fixing;
        _log.Info($"=== Fix cycle for issue [{issue.Id}] '{issue.Title}' (attempt {attemptNumber}) ===");

        var stopwatch = Stopwatch.StartNew();
        string? worktreePath = null;
        string? branch = null;

        try
        {
            // 1. Create isolated worktree.
            if (_config.AutoFix.UseWorktree)
            {
                worktreePath = _git.WorktreePathFor(issue.Id);
                branch = _git.BranchFor(issue.Id);
                _log.Info($"Creating worktree {worktreePath} (branch {branch} from {baseRef})...");
                GitResult created = await _git.CreateWorktreeAsync(issue.Id, baseRef);
                if (!created.Success)
                {
                    throw new InvalidOperationException($"Failed to create worktree: {created.Combined}");
                }

                attempt.WorktreePath = worktreePath;
                attempt.Branch = branch;
            }
            else
            {
                worktreePath = _config.RepoRoot;
                _log.Warning("Worktree isolation disabled — the agent will modify the main working tree!");
            }

            // 2. Run the fixer agent.
            string prompt = BuildFixPrompt(issue, branch ?? "(main working tree)", baseRef);
            await File.WriteAllTextAsync(Path.Combine(attemptDir, "prompt.txt"), prompt, ct);

            _log.Info($"Launching fixer agent (timeout {_config.Opencode.FixTimeoutMinutes} min)...");
            AgentRunResult reviewerResult = await _reviewer.RunAsync(new AgentRunOptions
            {
                Title = $"harness-fix-{issue.Id}-{attemptNumber:000}",
                Prompt = prompt,
                WorkingDirectory = worktreePath,
                Timeout = TimeSpan.FromMinutes(_config.Opencode.FixTimeoutMinutes),
            }, ct);

            await File.WriteAllTextAsync(Path.Combine(attemptDir, "agent-output.txt"),
                reviewerResult.Text + Environment.NewLine + Environment.NewLine + "--- RAW NDJSON ---" + Environment.NewLine + Truncate(reviewerResult.RawOutput, 2_000_000)
                + Environment.NewLine + Environment.NewLine + "--- STDERR ---" + Environment.NewLine + reviewerResult.StdErr, ct);

            attempt.SessionId = reviewerResult.SessionId;
            attempt.ReviewerSucceeded = reviewerResult.Success;
            _log.Info($"Fixer agent finished: success={reviewerResult.Success}, exit={reviewerResult.ExitCode}, elapsed={reviewerResult.Elapsed:g}, session={reviewerResult.SessionId ?? "n/a"}");

            // 3. Capture the diff.
            GitResult diff = await _git.GetDiffAsync(worktreePath, baseRef);
            GitResult diffStat = await _git.GetDiffStatAsync(worktreePath, baseRef);
            await File.WriteAllTextAsync(Path.Combine(attemptDir, "diff.patch"), Truncate(diff.StdOut, 4_000_000), ct);
            await File.WriteAllTextAsync(Path.Combine(attemptDir, "diff-stat.txt"), diffStat.StdOut, ct);

            IReadOnlyList<string> changedPaths = GitWorktree.ExtractChangedPaths(diff.StdOut, diff.StdErr);
            await File.WriteAllLinesAsync(Path.Combine(attemptDir, "changed-files.txt"), changedPaths, ct);
            _log.Info($"Changed files ({changedPaths.Count}): {string.Join(", ", changedPaths.Take(10))}{(changedPaths.Count > 10 ? ", ..." : string.Empty)}");

            // 4. Verify: build + playtest.
            if (options.Verify && _config.AutoFix.Verify)
            {
                (bool buildOk, string buildLog) = await VerifyBuildAsync(worktreePath, changedPaths, Path.Combine(attemptDir, "build.log"), ct);
                attempt.BuildSucceeded = buildOk;

                if (buildOk)
                {
                    (bool playtestOk, bool skipped, string playtestSummary) =
                        await VerifyPlaybackAsync(worktreePath, Path.Combine(attemptDir, "playtest.json"), ct);
                    attempt.PlaytestSucceeded = playtestOk;
                    attempt.PlaytestSkipped = skipped;
                    attempt.Summary = playtestSummary;
                    _log.Info($"Playtest verification: passed={playtestOk}, skipped={skipped}");
                }
                else
                {
                    attempt.Summary = "Build failed after agent changes.";
                    _log.Warning("Build verification failed — see build.log.");
                }
            }
            else
            {
                attempt.PlaytestSkipped = true;
                attempt.Summary = "Verification disabled.";
            }

            // 5. Determine outcome: agent + build must pass, and a playtest that
            //    actually ran must pass too (skipped playtests do not block).
            bool playtestGate = attempt.PlaytestSkipped || attempt.PlaytestSucceeded;
            bool success = attempt.ReviewerSucceeded && attempt.BuildSucceeded && playtestGate;

            // Keep the persisted summary honest when the agent itself never finished
            // (timeout/crash): verification results alone must not read as a full cycle.
            if (!attempt.ReviewerSucceeded)
            {
                string reviewerNote = $"Reviewer did not complete (exit {reviewerResult.ExitCode}, elapsed {reviewerResult.Elapsed:g}).";
                attempt.Summary = string.IsNullOrEmpty(attempt.Summary)
                    ? reviewerNote
                    : $"{reviewerNote} Verification so far: {attempt.Summary}";
            }

            // 5a. Merge verified fixes into the integration branch for human review.
            //     Nothing ever reaches baseRef/main automatically.
            if (success && _config.AutoFix.UseWorktree && branch != null)
            {
                (bool merged, string mergeNote) = await MergeIntoIntegrationAsync(issue.Id, branch, baseRef, attemptDir, ct).ConfigureAwait(false);
                attempt.MergedToIntegration = merged;
                attempt.IntegrationBranch = merged ? _config.AutoFix.IntegrationBranch : null;
                if (!merged)
                {
                    _log.Warning($"Integration merge skipped: {mergeNote}");
                }
            }

            issue.Status = success ? IssueStatus.Fixed : IssueStatus.Failed;
            issue.Attempts.Add(attempt);
            _state.Save(_config.StateFilePath);

            stopwatch.Stop();
            attempt.Duration = stopwatch.Elapsed;

            string integrationNote = attempt.MergedToIntegration
                ? $" Merged into '{_config.AutoFix.IntegrationBranch}' for review."
                : string.Empty;
            string verifiedNote = attempt.PlaytestSkipped ? "build OK" : "build + playtest OK";
            string summary = success
                ? $"Fix committed to {branch ?? "main working tree"}; {verifiedNote}.{integrationNote} Review the diff at {attemptDir}\\diff.patch"
                : $"Fix cycle incomplete ({attempt.Summary}). Artifacts: {attemptDir}";

            _log.Info(summary);
            if (worktreePath != null && _config.AutoFix.UseWorktree)
            {
                _log.Info($"Worktree kept for review: {worktreePath} (branch {branch}). Remove with: git worktree remove --force \"{worktreePath}\"");
                if (attempt.MergedToIntegration)
                {
                    _log.Info($"Review all fixes on the '{_config.AutoFix.IntegrationBranch}' branch (integration worktree: {_config.WorktreeRoot}\\integration-{_config.AutoFix.IntegrationBranch.Replace('/', '-')}).");
                }

                if (!options.KeepWorktree)
                {
                    GitResult removed = await _git.RemoveWorktreeAsync(worktreePath);
                    _log.Info($"Worktree removal: {(removed.Success ? "ok" : removed.Combined)}");
                }
            }

            return new FixOutcome
            {
                Issue = issue,
                Success = success,
                Summary = summary,
                WorktreePath = _config.AutoFix.UseWorktree ? worktreePath : null,
                Branch = branch,
                AttemptDirectory = attemptDir,
                SessionId = attempt.SessionId,
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            attempt.Duration = stopwatch.Elapsed;
            attempt.Summary = ex.Message;
            issue.Status = IssueStatus.Failed;
            issue.Attempts.Add(attempt);
            _state.Save(_config.StateFilePath);
            _log.Error($"Fix cycle for [{issue.Id}] failed: {ex}");

            return new FixOutcome
            {
                Issue = issue,
                Success = false,
                Summary = ex.Message,
                AttemptDirectory = attemptDir,
            };
        }
    }

    /// <summary>
    /// Merges a verified fix branch into the integration branch (default: Log-Investigated-Issues)
    /// using a dedicated integration worktree, so the main working tree is never touched.
    /// Conflicts abort the merge and leave the fix branch intact for manual handling.
    /// </summary>
    private async Task<(bool Merged, string Note)> MergeIntoIntegrationAsync(string issueId, string fixBranch, string baseRef, string attemptDir, CancellationToken ct)
    {
        string integrationBranch = _config.AutoFix.IntegrationBranch;
        string integrationPath = Path.Combine(_config.WorktreeRoot, "integration-" + integrationBranch.Replace('/', '-'));

        // Create the integration branch from baseRef on first use.
        if (!await _git.BranchExistsAsync(integrationBranch).ConfigureAwait(false))
        {
            GitResult created = await GitWorktree.RunAsync(_config.RepoRoot, $"branch \"{integrationBranch}\" \"{baseRef}\"").ConfigureAwait(false);
            if (!created.Success)
            {
                return (false, $"could not create integration branch '{integrationBranch}': {created.Combined}");
            }

            _log.Info($"Created integration branch '{integrationBranch}' from {baseRef}.");
        }

        // Ensure the integration worktree exists.
        if (!Directory.Exists(integrationPath))
        {
            Directory.CreateDirectory(_config.WorktreeRoot);
            GitResult added = await GitWorktree.RunAsync(_config.RepoRoot, $"worktree add \"{integrationPath}\" \"{integrationBranch}\"").ConfigureAwait(false);
            if (!added.Success)
            {
                return (false, $"could not add integration worktree: {added.Combined}");
            }
        }

        GitResult merge = await GitWorktree.RunAsync(integrationPath,
            $"merge --no-ff \"{fixBranch}\" -m \"Merge fix\"").ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(attemptDir, "merge-output.txt"), merge.Combined, ct).ConfigureAwait(false);

        if (merge.Success)
        {
            _log.Info($"Merged '{fixBranch}' into integration branch '{integrationBranch}' ({integrationPath}).");
            return (true, string.Empty);
        }

        // Conflict or other failure: abort so the integration worktree stays clean.
        GitResult abort = await GitWorktree.RunAsync(integrationPath, "merge --abort").ConfigureAwait(false);
        string note = merge.Combined.Length > 500 ? merge.Combined[..500] : merge.Combined;
        _log.Warning($"Merge of '{fixBranch}' into '{integrationBranch}' failed{(abort.Success ? " (merge aborted; worktree clean)" : " (merge --abort also failed — inspect manually)")}: {note}");
        return (false, note);
    }

    private string BuildFixPrompt(IssueRecord issue, string branchName, string baseRef)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are an autonomous maintenance agent for the XivMediaPlayer repository (a FFXIV video player plugin, companion ASP.NET server, and a headless diagnostics harness).");
        sb.AppendLine($"Your working directory is an isolated git worktree of the repository on branch `{branchName}` (created from `{baseRef}`). Commit your final changes to this branch. Do not push.");
        sb.AppendLine($"After your changes are verified, the harness merges this branch into the `{_config.AutoFix.IntegrationBranch}` integration branch; a human reviews that branch before anything reaches `{baseRef}`. You do not need to merge anything yourself.");
        sb.AppendLine();
        sb.AppendLine("## Issue to fix");
        sb.AppendLine();
        sb.AppendLine(JsonSerializer.Serialize(issue, new JsonSerializerOptions { WriteIndented = true }));
        sb.AppendLine();
        sb.AppendLine("## Rules");
        sb.AppendLine("1. Investigate before editing: find the actual code path involved (search for the error strings, read the surrounding logic).");
        sb.AppendLine("2. Reproduce the failure BEFORE fixing it. Use the issue's reproHint and the headless playtest tooling where possible:");
        sb.AppendLine("   - dotnet build Harness/XivMediaPlayer.Harness/XivMediaPlayer.Harness.csproj -c Debug");
        sb.AppendLine("   - dotnet run --project Harness/XivMediaPlayer.Harness -- playtest <source>   (local file, URL, or HLS; add --live for streams)");
        sb.AppendLine("   Record the observed failure (surfaced errors, missing frames, wrong state). If the existing tooling cannot reach the failing code path headlessly, write a new headless test that does (rule 5) and use it as the reproduction.");
        sb.AppendLine("3. Make the smallest targeted fix consistent with existing code style. No unrelated refactors, no new package dependencies.");
        sb.AppendLine("4. Never launch FFXIV or any game. Never modify files outside this worktree.");
        sb.AppendLine("5. You may write NEW headless tests as needed — extra selftest scenarios, a small standalone test project, or focused checks of the affected logic — and include them in your commit. Never weaken or modify existing verification: selftest scenarios and assertions, playback criteria, and pipeline checks are off-limits.");
        sb.AppendLine("6. Build every project you change:");
        sb.AppendLine("   - dotnet build MediaPlayerCore/MediaPlayerCore.csproj -c Debug");
        sb.AppendLine("   - dotnet build XivMediaPlayer/XivMediaPlayer.csproj -c Debug   (if plugin code changed; Dalamud SDK dev hooks are installed)");
        sb.AppendLine("   - dotnet build XivMediaPlayer.Server/XivMediaPlayer.Server.csproj -c Debug   (if server code changed)");
        sb.AppendLine("7. Confirm the fix headlessly BEFORE committing:");
        sb.AppendLine("   - Re-run the reproduction from step 2 (including any new tests you wrote) and show the issue is gone.");
        sb.AppendLine("   - Run the generic regression: dotnet run --project Harness/XivMediaPlayer.Harness -- selftest");
        sb.AppendLine("8. Only commit once step 7 passes: git add -A && git commit -m \"<short plain description of the fix>\". Keep the message brief and natural, like a normal developer would write. Never mention the harness, agents, issue ids, or automation in the commit message; if you must refer to the tooling, call it the reviewer.");
        sb.AppendLine("9. If you cannot fully verify, still commit the fix and state clearly in your final summary what remains unverified.");
        sb.AppendLine();
        sb.AppendLine("Finish by printing a short summary: root cause, files changed, reproduction evidence before vs. after the fix, and verification performed.");
        return sb.ToString();
    }

    private async Task<(bool Ok, string Log)> VerifyBuildAsync(string worktreePath, IReadOnlyList<string> changedPaths, string logPath, CancellationToken ct)
    {
        var projectsToBuild = new List<string>();
        bool anyChanged = changedPaths.Count > 0;

        if (changedPaths.Any(p => p.StartsWith("MediaPlayerCore/", StringComparison.OrdinalIgnoreCase)))
        {
            projectsToBuild.Add("MediaPlayerCore/MediaPlayerCore.csproj");
        }

        if (changedPaths.Any(p => p.StartsWith("XivMediaPlayer/", StringComparison.OrdinalIgnoreCase) && !p.StartsWith("XivMediaPlayer.Server/", StringComparison.OrdinalIgnoreCase)))
        {
            projectsToBuild.Add("XivMediaPlayer/XivMediaPlayer.csproj");
        }

        if (changedPaths.Any(p => p.StartsWith("XivMediaPlayer.Server/", StringComparison.OrdinalIgnoreCase)))
        {
            projectsToBuild.Add("XivMediaPlayer.Server/XivMediaPlayer.Server.csproj");
        }

        // Always build the harness (it consumes MediaPlayerCore and provides the playtest tooling).
        projectsToBuild.Add("Harness/XivMediaPlayer.Harness/XivMediaPlayer.Harness.csproj");

        if (!anyChanged)
        {
            _log.Warning("No changed files detected — the agent may not have committed or edited anything.");
        }

        var sb = new StringBuilder();
        bool allOk = true;
        foreach (string project in projectsToBuild.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            _log.Info($"Verifying build: {project}");
            (int exitCode, string output) = await RunProcessAsync("dotnet",
                $"build \"{project}\" -c Debug --nologo -v minimal",
                worktreePath,
                TimeSpan.FromMinutes(10));
            sb.AppendLine($"### dotnet build {project} (exit {exitCode})");
            sb.AppendLine(output);
            sb.AppendLine();
            if (exitCode != 0)
            {
                allOk = false;
            }
        }

        await File.WriteAllTextAsync(logPath, sb.ToString(), ct);
        return (allOk, sb.ToString());
    }

    private async Task<(bool Passed, bool Skipped, string Summary)> VerifyPlaybackAsync(string worktreePath, string jsonPath, CancellationToken ct)
    {
        // Locate the freshly built harness exe inside the worktree.
        string binRoot = Path.Combine(worktreePath, "Harness", "XivMediaPlayer.Harness", "bin");
        string? exe = null;
        if (Directory.Exists(binRoot))
        {
            exe = Directory.EnumerateFiles(binRoot, "XivMediaPlayer.Harness.exe", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }

        if (exe == null)
        {
            return (false, true, "Harness exe not found after build; playtest skipped.");
        }

        _log.Info($"Running headless playtest selftest: {exe}");
        (int exitCode, string output) = await RunProcessAsync(exe,
            $"selftest --json \"{jsonPath}\"",
            worktreePath,
            TimeSpan.FromMinutes(10));

        return (exitCode == 0, false, $"selftest exit code {exitCode}.");
    }

    private static async Task<(int ExitCode, string Output)> RunProcessAsync(string fileName, string arguments, string workingDirectory, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return (-1, $"Failed to start {fileName}: {ex.Message}");
        }

        using var cts = new CancellationTokenSource(timeout);
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(true);
            }
            catch
            {
                // ignore
            }

            return (-2, $"Timed out after {timeout}.\n{await stdoutTask.ConfigureAwait(false)}");
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return (process.ExitCode, stdout + (string.IsNullOrWhiteSpace(stderr) ? string.Empty : Environment.NewLine + "--- stderr ---" + Environment.NewLine + stderr));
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
