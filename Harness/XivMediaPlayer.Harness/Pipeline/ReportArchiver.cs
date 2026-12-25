namespace XivMediaPlayer.Harness.Pipeline;

/// <summary>
/// Moves diagnostic reports that have already been processed (tracked in
/// state.json) out of the watched log directory into an archive directory,
/// keeping the watch directory small and "unreviewed" unambiguous.
/// </summary>
public static class ReportArchiver
{
    /// <summary>Archive directory: the configured one, or "&lt;logs directory&gt;\reviewed" by default.</summary>
    public static string ResolveArchiveDirectory(HarnessConfig config)
    {
        string configured = config.Logs.ArchiveDirectory ?? string.Empty;
        string dir = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(config.Logs.Directory, "reviewed")
            : Environment.ExpandEnvironmentVariables(configured);
        return Path.GetFullPath(dir);
    }

    /// <summary>
    /// Moves every state-processed report that still sits in the log directory
    /// and whose content has not changed since it was reviewed. Returns the
    /// number of files moved (or that would be moved, in dry-run mode).
    /// </summary>
    public static int ArchiveProcessed(HarnessConfig config, HarnessState state, HarnessLogger log, bool dryRun = false)
    {
        if (!Directory.Exists(config.Logs.Directory))
        {
            return 0;
        }

        string logsDir = Path.GetFullPath(config.Logs.Directory);
        string logsPrefix = logsDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string archiveDir = ResolveArchiveDirectory(config);

        if (string.Equals(archiveDir, logsDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            log.Warning("Archive directory is the log directory itself; not archiving.");
            return 0;
        }

        int moved = 0;
        foreach (KeyValuePair<string, ProcessedReport> entry in state.ProcessedReports)
        {
            string source = entry.Key;
            if (!source.StartsWith(logsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue; // Not under the watched directory (e.g. old config); leave it alone.
            }

            try
            {
                if (!File.Exists(source))
                {
                    continue;
                }

                FileInfo info = new(source);
                if (info.Length != entry.Value.Length || info.LastWriteTimeUtc != entry.Value.LastWriteUtc)
                {
                    continue; // Changed since review — it will be re-analyzed; do not archive.
                }

                string target = UniqueTarget(archiveDir, Path.GetFileName(source));
                if (dryRun)
                {
                    _ = target;
                    moved++;
                    continue;
                }

                Directory.CreateDirectory(archiveDir);
                try
                {
                    File.Move(source, target);
                }
                catch (IOException)
                {
                    // Different volume: fall back to copy + delete.
                    File.Copy(source, target);
                    File.Delete(source);
                }

                moved++;
            }
            catch (Exception ex)
            {
                log.Warning($"Failed to archive '{source}': {ex.Message}");
            }
        }

        return moved;
    }

    private static string UniqueTarget(string dir, string fileName)
    {
        string candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        string name = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; i < 10000; i++)
        {
            candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(dir, $"{name}-{Guid.NewGuid():N}{ext}");
    }
}