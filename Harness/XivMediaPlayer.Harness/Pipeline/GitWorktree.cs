using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace XivMediaPlayer.Harness.Pipeline;

public sealed record GitResult(bool Success, int ExitCode, string StdOut, string StdErr)
{
    public string Combined => string.IsNullOrWhiteSpace(StdErr) ? StdOut : $"{StdOut}{Environment.NewLine}{StdErr}";
}

/// <summary>
/// Runs git commands and manages isolated fix worktrees.
/// </summary>
public sealed class GitWorktree
{
    private readonly string _repoRoot;
    private readonly string _worktreeRoot;

    public GitWorktree(string repoRoot, string worktreeRoot)
    {
        _repoRoot = repoRoot;
        _worktreeRoot = worktreeRoot;
    }

    public static async Task<GitResult> RunAsync(string workingDirectory, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(psi);
        if (process == null)
        {
            return new GitResult(false, -1, string.Empty, "Failed to start git.");
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return new GitResult(process.ExitCode == 0, process.ExitCode, stdout, stderr);
    }

    public async Task<bool> VerifyRefAsync(string rev)
    {
        GitResult result = await RunAsync(_repoRoot, $"rev-parse --verify --quiet \"{rev}\"").ConfigureAwait(false);
        return result.Success && !string.IsNullOrWhiteSpace(result.StdOut);
    }

    public string WorktreePathFor(string issueId) => Path.Combine(_worktreeRoot, $"fix-{issueId}");
    public string BranchFor(string issueId) => $"harness/fix-{issueId}";

    /// <summary>
    /// Creates (or recreates) an isolated worktree + branch from baseRef for the given issue.
    /// </summary>
    public async Task<GitResult> CreateWorktreeAsync(string issueId, string baseRef)
    {
        Directory.CreateDirectory(_worktreeRoot);
        string path = WorktreePathFor(issueId);
        string branch = BranchFor(issueId);

        // Remove any previous worktree/branch for this issue.
        await RemoveWorktreeAsync(path).ConfigureAwait(false);
        GitResult prune = await RunAsync(_repoRoot, "worktree prune").ConfigureAwait(false);

        if (await BranchExistsAsync(branch).ConfigureAwait(false))
        {
            GitResult branchDelete = await RunAsync(_repoRoot, $"branch -D \"{branch}\"").ConfigureAwait(false);
            if (!branchDelete.Success)
            {
                return branchDelete;
            }
        }

        // -B creates or resets the branch at baseRef.
        return await RunAsync(_repoRoot, $"worktree add -B \"{branch}\" \"{path}\" \"{baseRef}\"").ConfigureAwait(false);
    }

    public async Task<bool> BranchExistsAsync(string branch)
    {
        GitResult result = await RunAsync(_repoRoot, $"rev-parse --verify --quiet \"refs/heads/{branch}\"").ConfigureAwait(false);
        return result.Success && !string.IsNullOrWhiteSpace(result.StdOut);
    }

    public async Task<GitResult> RemoveWorktreeAsync(string path)
    {
        if (!Directory.Exists(path))
        {
            return new GitResult(true, 0, string.Empty, string.Empty);
        }

        GitResult result = await RunAsync(_repoRoot, $"worktree remove --force \"{path}\"").ConfigureAwait(false);
        if (!result.Success && Directory.Exists(path))
        {
            // Last resort: delete the directory and prune.
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Ignore; leave for manual cleanup.
            }

            await RunAsync(_repoRoot, "worktree prune").ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Diff of the worktree (committed + uncommitted) against the merge base with baseRef.</summary>
    public async Task<GitResult> GetDiffAsync(string worktreePath, string baseRef)
    {
        // Committed changes on the branch plus any uncommitted working tree changes.
        GitResult committed = await RunAsync(worktreePath, $"diff \"{baseRef}\"...HEAD").ConfigureAwait(false);
        GitResult uncommitted = await RunAsync(worktreePath, "diff HEAD").ConfigureAwait(false);

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(committed.StdOut))
        {
            sb.AppendLine(committed.StdOut);
        }

        if (!string.IsNullOrWhiteSpace(uncommitted.StdOut))
        {
            sb.AppendLine(uncommitted.StdOut);
        }

        string diff = sb.ToString();
        GitResult status = await RunAsync(worktreePath, "status --porcelain").ConfigureAwait(false);
        return new GitResult(true, 0, diff, status.StdOut);
    }

    public async Task<GitResult> GetDiffStatAsync(string worktreePath, string baseRef)
    {
        GitResult stat = await RunAsync(worktreePath, $"diff --stat \"{baseRef}\"...HEAD").ConfigureAwait(false);
        GitResult workStat = await RunAsync(worktreePath, "diff --stat HEAD").ConfigureAwait(false);
        string combined = stat.StdOut;
        if (!string.IsNullOrWhiteSpace(workStat.StdOut))
        {
            combined += workStat.StdOut;
        }

        return new GitResult(true, 0, combined, string.Empty);
    }

    /// <summary>Extracts changed file paths (relative to repo root) from a porcelain status + diff.</summary>
    public static IReadOnlyList<string> ExtractChangedPaths(string diffText, string statusPorcelain)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string line in statusPorcelain.Split('\n'))
        {
            string trimmed = line.TrimEnd('\r');
            if (trimmed.Length < 4)
            {
                continue;
            }

            string path = trimmed[3..].Trim();
            if (path.Contains(" -> ", StringComparison.Ordinal))
            {
                path = path.Split(" -> ")[^1];
            }

            if (path.Length > 0)
            {
                paths.Add(path.Replace('\\', '/'));
            }
        }

        foreach (Match match in Regex.Matches(diffText, @"^\+\+\+ b/(.+)$", RegexOptions.Multiline))
        {
            paths.Add(match.Groups[1].Value.Trim());
        }

        foreach (Match match in Regex.Matches(diffText, @"^diff --git a/(.+?) b/", RegexOptions.Multiline))
        {
            paths.Add(match.Groups[1].Value);
        }

        return paths.ToList();
    }
}
