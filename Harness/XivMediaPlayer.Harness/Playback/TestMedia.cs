namespace XivMediaPlayer.Harness.Playback;

/// <summary>
/// Resolves local test media: explicit files, staged downloads, or synthetic generation.
/// </summary>
public static class TestMedia
{
    public static bool IsLocalFile(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return false;
        }

        return File.Exists(source) || Directory.Exists(source);
    }

    /// <summary>
    /// Downloads a sample video into the staging directory if none is configured.
    /// Returns the local file path, or null when no download succeeded.
    /// </summary>
    public static async Task<string?> EnsureSampleVideoAsync(HarnessConfig config, HarnessLogger log, CancellationToken ct)
    {
        // Path.GetFullPath does not expand environment variables; expand first.
        string staging = Environment.ExpandEnvironmentVariables(config.Playtest.StagingDirectory);
        if (!Path.IsPathRooted(staging))
        {
            staging = Path.GetFullPath(staging);
        }

        Directory.CreateDirectory(staging);

        string configured = config.Playtest.SampleVideoFile ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (File.Exists(configured))
            {
                return Path.GetFullPath(configured);
            }

            log.Warning($"Configured sampleVideoFile '{configured}' does not exist.");
        }

        // Reuse a previously downloaded sample.
        string cached = Path.Combine(staging, "sample-video.mp4");
        if (File.Exists(cached) && new FileInfo(cached).Length > 10_000)
        {
            log.Debug($"Reusing cached sample video: {cached}");
            return cached;
        }

        foreach (string url in config.Playtest.SampleVideoUrls)
        {
            log.Info($"Downloading sample video from {url} ...");
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("XivMediaPlayerHarness/0.1");
                byte[] bytes = await http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                if (bytes.Length < 10_000)
                {
                    log.Warning($"Downloaded {bytes.Length} bytes from {url}; too small, trying next candidate.");
                    continue;
                }

                await File.WriteAllBytesAsync(cached, bytes, ct).ConfigureAwait(false);
                log.Info($"Sample video ready: {cached} ({bytes.Length:N0} bytes).");
                return cached;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                log.Warning($"Download failed for {url}: {ex.Message}");
            }
        }

        return null;
    }
}
