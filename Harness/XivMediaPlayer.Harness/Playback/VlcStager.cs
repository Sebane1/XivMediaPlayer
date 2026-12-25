namespace XivMediaPlayer.Harness.Playback;

/// <summary>
/// Ensures a libVLC runtime is available in the layout MediaObject expects:
///   &lt;dependenciesDir&gt;\libvlc\win-x64\libvlc.dll (+ plugins\)
/// MediaObject.Play computes Core.Initialize(libVLCPath + @"\libvlc\win-x64"),
/// so the harness stages a Dependencies-like directory and passes its parent as libVLCPath.
/// </summary>
public static class VlcStager
{
    public sealed class StagingResult
    {
        public required string DependenciesDirectory { get; init; }
        public required string VlcLocation { get; init; }
        public string? FfmpegPath { get; init; }
        public bool Staged { get; init; }
    }

    public static StagingResult EnsureStaged(HarnessConfig config, HarnessLogger log)
    {
        // Explicit override wins.
        if (!string.IsNullOrWhiteSpace(config.Playtest.VlcPath) && Directory.Exists(config.Playtest.VlcPath))
        {
            string overrideDir = Path.GetFullPath(config.Playtest.VlcPath!);
            string overrideVlc = Path.Combine(overrideDir, "libvlc", "win-x64");
            if (Directory.Exists(overrideVlc))
            {
                log.Info($"Using configured VLC path: {overrideVlc}");
                return new StagingResult
                {
                    DependenciesDirectory = overrideDir,
                    VlcLocation = overrideVlc,
                    FfmpegPath = ResolveFfmpeg(config, overrideDir, log),
                    Staged = false,
                };
            }

            log.Warning($"Configured VlcPath '{overrideDir}' does not contain libvlc\\win-x64; falling back to staging.");
        }

        string stagingDir = ExpandPath(config.Playtest.StagingDirectory);
        string vlcLocation = Path.Combine(stagingDir, "libvlc", "win-x64");
        string marker = Path.Combine(vlcLocation, ".harness-staged");

        if (File.Exists(Path.Combine(vlcLocation, "libvlc.dll")) && File.Exists(marker))
        {
            log.Debug($"VLC already staged at {vlcLocation}");
            return new StagingResult
            {
                DependenciesDirectory = stagingDir,
                VlcLocation = vlcLocation,
                FfmpegPath = ResolveFfmpeg(config, stagingDir, log),
                Staged = false,
            };
        }

        string? source = FindVlcSource(log);
        if (source == null)
        {
            throw new DirectoryNotFoundException(
                "Could not locate a libVLC runtime. Build the solution once (restore pulls VideoLAN.LibVLC.Windows) " +
                "or set playtest.vlcPath in harness.json to a directory containing libvlc\\win-x64.");
        }

        log.Info($"Staging libVLC from {source} -> {vlcLocation}");
        Directory.CreateDirectory(vlcLocation);
        CopyDirectory(source, vlcLocation, overwrite: false);
        File.WriteAllText(marker, $"staged={DateTime.UtcNow:O}{Environment.NewLine}source={source}{Environment.NewLine}");

        return new StagingResult
        {
            DependenciesDirectory = stagingDir,
            VlcLocation = vlcLocation,
            FfmpegPath = ResolveFfmpeg(config, stagingDir, log),
            Staged = true,
        };
    }

    private static string? FindVlcSource(HarnessLogger log)
    {
        var candidates = new List<string>();

        // 1. NuGet package cache (VideoLAN.LibVLC.Windows): runtime lives in build\x64 (or runtimes\win-x64\native).
        string nugetRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".nuget", "packages", "videolan.libvlc.windows");
        if (Directory.Exists(nugetRoot))
        {
            foreach (string versionDir in Directory.EnumerateDirectories(nugetRoot))
            {
                candidates.Add(Path.Combine(versionDir, "build", "x64"));
                candidates.Add(Path.Combine(versionDir, "runtimes", "win-x64", "native"));
            }
        }

        // 2. Plugin dependencies dir (if the plugin was ever run with this config dir).
        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "XivMediaPlayer", "Dependencies", "libvlc", "win-x64"));

        // 3. This harness's build output (native assets are copied flat for RID builds).
        candidates.Add(AppContext.BaseDirectory);
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native"));

        // 4. MediaPlayerCore build output in the repo.
        string repoRoot = RepoLocator.FindRepoRoot();
        candidates.Add(Path.Combine(repoRoot, "MediaPlayerCore", "bin", "x64", "Debug", "net7.0-windows"));

        foreach (string candidate in candidates)
        {
            try
            {
                if (Directory.Exists(candidate)
                    && File.Exists(Path.Combine(candidate, "libvlc.dll"))
                    && Directory.Exists(Path.Combine(candidate, "plugins")))
                {
                    log.Debug($"VLC source candidate ok: {candidate}");
                    return candidate;
                }
            }
            catch (Exception ex)
            {
                log.Debug($"VLC source candidate '{candidate}' unusable: {ex.Message}");
            }
        }

        return null;
    }

    private static string? ResolveFfmpeg(HarnessConfig config, string stagingDir, HarnessLogger log)
    {
        string? configured = config.Playtest.FfmpegPath;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return Path.GetFullPath(configured!);
        }

        string staged = Path.Combine(stagingDir, "ffmpeg.exe");
        if (File.Exists(staged))
        {
            return staged;
        }

        // Try to stage ffmpeg from the plugin dependencies dir or PATH.
        string pluginFfmpeg = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "XivMediaPlayer", "Dependencies", "ffmpeg.exe");
        if (File.Exists(pluginFfmpeg))
        {
            try
            {
                File.Copy(pluginFfmpeg, staged, overwrite: false);
                log.Info($"Staged ffmpeg.exe from plugin dependencies.");
                return staged;
            }
            catch (IOException)
            {
                // fall through
            }
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "where.exe",
                Arguments = "ffmpeg",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = System.Diagnostics.Process.Start(psi);
            if (process != null)
            {
                string? first = process.StandardOutput.ReadLine();
                process.WaitForExit(2000);
                if (!string.IsNullOrWhiteSpace(first) && File.Exists(first.Trim()))
                {
                    return first.Trim();
                }
            }
        }
        catch
        {
            // ffmpeg is optional.
        }

        log.Debug("ffmpeg.exe not found; FFmpeg-based playback tests will be unavailable.");
        return null;
    }

    private static void CopyDirectory(string sourceDir, string destDir, bool overwrite)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string dest = Path.Combine(destDir, Path.GetFileName(file));
            if (!File.Exists(dest) || overwrite)
            {
                File.Copy(file, dest, overwrite);
            }
        }

        foreach (string dir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)), overwrite);
        }
    }

    private static string ExpandPath(string path)
    {
        if (path.Contains('%'))
        {
            return Environment.ExpandEnvironmentVariables(path);
        }

        return path;
    }
}
