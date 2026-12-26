namespace XivMediaPlayer.Harness.Pipeline;

/// <summary>
/// Pulls new reports from a remote share (e.g. \\SERVER\DiagnosticReports) into the
/// local watch directory. Dedupe is by file name + size: report names carry GUIDs,
/// so a name match across machines is a solid identity signal. This keeps a pulled
/// corpus from re-counting fingerprints or colliding with the reviewed archive.
/// Remote files are left in place — pulling is a copy, not a move.
/// </summary>
public static class RemoteLogPuller
{
    public sealed class PullOutcome
    {
        /// <summary>Files copied into the watch directory (full local paths).</summary>
        public List<string> Copied { get; } = new();

        /// <summary>Share files skipped because the same name+size was already processed.</summary>
        public int SkippedKnown { get; set; }

        /// <summary>Share files skipped because the same name is already staged in the watch directory.</summary>
        public int SkippedStaged { get; set; }

        /// <summary>Share files skipped because the same name is already in the reviewed archive.</summary>
        public int SkippedArchived { get; set; }

        /// <summary>Share files skipped because they were written too recently (possibly mid-write).</summary>
        public int SkippedFresh { get; set; }

        /// <summary>Total share files examined.</summary>
        public int Scanned { get; set; }

        /// <summary>Set when the share could not be read at all (offline, auth, missing share).</summary>
        public string? ShareError { get; set; }
    }

    public static PullOutcome PullNew(HarnessConfig config, HarnessState state, HarnessLogger log, string? shareOverride = null)
    {
        var outcome = new PullOutcome();
        string share = shareOverride ?? config.Remote.SharePath;

        if (string.IsNullOrWhiteSpace(share))
        {
            outcome.ShareError = "No remote share configured (remote.sharePath).";
            return outcome;
        }

        string watchDir = config.Logs.Directory;
        string pattern = config.Remote.SearchPattern;

        // Identity sets built once per pull: names already processed (state), already
        // staged locally (watch dir), or already archived (reviewed dir).
        var known = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, ProcessedReport> entry in state.ProcessedReports)
        {
            known[Path.GetFileName(entry.Key)] = entry.Value.Length;
        }

        var staged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        TryAddNames(staged, watchDir, config.Logs.SearchPattern);

        var archived = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string archiveDir = ReportArchiver.ResolveArchiveDirectory(config);
            if (Directory.Exists(archiveDir))
            {
                TryAddNames(archived, archiveDir, config.Logs.SearchPattern);
            }
        }
        catch (Exception ex)
        {
            log.Warning($"Could not scan archive directory: {ex.Message}");
        }

        List<string> remoteFiles;
        try
        {
            Directory.CreateDirectory(watchDir);
            remoteFiles = Directory.EnumerateFiles(share, pattern).ToList();
        }
        catch (Exception ex)
        {
            outcome.ShareError = $"Cannot read share '{share}': {ex.Message}";
            return outcome;
        }

        DateTime freshCutoff = DateTime.UtcNow.AddSeconds(-Math.Max(0, config.Remote.MinAgeSeconds));

        foreach (string remote in remoteFiles)
        {
            outcome.Scanned++;
            string name = Path.GetFileName(remote);

            FileInfo info;
            try
            {
                info = new FileInfo(remote);
            }
            catch (Exception ex)
            {
                log.Warning($"Cannot stat '{name}' on share: {ex.Message}");
                continue;
            }

            long length = info.Length;

            // Skip files that may still be mid-write; a later pull cycle picks them up.
            // (Share mtimes come from the server's clock; LAN drift is negligible here.)
            if (info.LastWriteTimeUtc > freshCutoff)
            {
                outcome.SkippedFresh++;
                continue;
            }

            if (staged.Contains(name))
            {
                outcome.SkippedStaged++;
                continue;
            }

            if (archived.Contains(name))
            {
                outcome.SkippedArchived++;
                continue;
            }

            if (known.TryGetValue(name, out long knownLength))
            {
                if (knownLength == length)
                {
                    outcome.SkippedKnown++;
                    continue;
                }

                // Same report name but a different size: treat it as an updated report and
                // pull it. Analysis sees the length change against the state entry and
                // counts its fingerprints again — which is the point of an update.
                log.Warning($"'{name}' is known at a different size ({knownLength} vs {length}); pulling as an updated report.");
            }

            CopyIn(remote, Path.Combine(watchDir, name), outcome, log);
        }

        return outcome;
    }

    private static void TryAddNames(HashSet<string> target, string directory, string pattern)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, pattern))
            {
                target.Add(Path.GetFileName(file));
            }
        }
        catch (IOException)
        {
            // Directory missing or momentarily locked: nothing to add.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void CopyIn(string source, string dest, PullOutcome outcome, HarnessLogger log)
    {
        try
        {
            File.Copy(source, dest, overwrite: false);
            outcome.Copied.Add(dest);
        }
        catch (IOException)
        {
            // Race: the file appeared locally between the scan and the copy. Skip.
        }
        catch (Exception ex)
        {
            log.Warning($"Failed to copy '{Path.GetFileName(source)}': {ex.Message}");
        }
    }
}
