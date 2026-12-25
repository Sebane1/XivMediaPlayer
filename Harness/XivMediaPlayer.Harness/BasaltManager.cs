using System.Diagnostics;
using System.Text.Json;

namespace XivMediaPlayer.Harness;

// Ensures the basalt server is up and loaded before the harness consults the reviewer
public static class BasaltManager
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private enum BasaltState
    {
        NotRunning,
        Loading,
        Ready
    }

    public static async Task EnsureRunningAsync(HarnessConfig config, HarnessLogger log, CancellationToken ct)
    {
        BasaltConfig basalt = config.Basalt;
        if (!basalt.Enabled)
        {
            return;
        }

        string? dir = ResolveDirectory(basalt, log);
        if (dir == null)
        {
            log.Error("basalt install folder not found set Basalt Directory in harness.json or place a basalt folder on the desktop");
            throw new DirectoryNotFoundException("basalt install folder not found");
        }

        string exe = Path.Combine(dir, "bin", "basalt.exe");
        if (!File.Exists(exe))
        {
            log.Error($"basalt executable not found at {exe}");
            throw new FileNotFoundException("basalt executable not found", exe);
        }

        BasaltState state = await ProbeAsync(basalt.Port, ct).ConfigureAwait(false);
        if (state == BasaltState.Ready)
        {
            log.Info($"basalt is already loaded on port {basalt.Port}");
            return;
        }

        if (state == BasaltState.NotRunning)
        {
            log.Info($"starting basalt from {dir}");
            Start(exe, dir, log);
        }
        else
        {
            log.Info("basalt is already starting waiting for the model to load");
        }

        await WaitForLoadedAsync(basalt, log, ct).ConfigureAwait(false);
    }

    // Use the configured folder when it exists otherwise auto detect a basalt folder on the desktop
    private static string? ResolveDirectory(BasaltConfig basalt, HarnessLogger log)
    {
        if (!string.IsNullOrWhiteSpace(basalt.Directory))
        {
            if (Directory.Exists(basalt.Directory))
            {
                return basalt.Directory;
            }
            log.Warning($"Basalt Directory '{basalt.Directory}' does not exist trying auto detect");
        }
        return DetectOnDesktop(log);
    }

    private static string? DetectOnDesktop(HarnessLogger log)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            if (!Directory.Exists(desktop))
            {
                return null;
            }
            string? best = null;
            foreach (string d in Directory.GetDirectories(desktop, "basalt*"))
            {
                if (!File.Exists(Path.Combine(d, "bin", "basalt.exe")))
                {
                    continue;
                }
                if (best == null || string.Compare(Path.GetFileName(d), Path.GetFileName(best), StringComparison.OrdinalIgnoreCase) > 0)
                {
                    best = d;
                }
            }
            if (best != null)
            {
                log.Info($"auto detected basalt at {best}");
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    // Launch basalt server from its own folder so the relative config path resolves
    private static void Start(string exe, string dir, HarnessLogger log)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add("basalt_config.json");
        try
        {
            Process p = Process.Start(psi);
            log.Info($"started basalt process id {p?.Id}");
        }
        catch (Exception ex)
        {
            log.Error($"failed to start basalt {ex.Message}");
            throw;
        }
    }

    // poll the health endpoint until basalt reports loaded or the timeout expires
    private static async Task WaitForLoadedAsync(BasaltConfig basalt, HarnessLogger log, CancellationToken ct)
    {
        int timeout = basalt.ReadyTimeoutSeconds > 0 ? basalt.ReadyTimeoutSeconds : 300;
        int poll = basalt.PollSeconds > 0 ? basalt.PollSeconds : 3;
        int waited = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            BasaltState state = await ProbeAsync(basalt.Port, ct).ConfigureAwait(false);
            if (state == BasaltState.Ready)
            {
                log.Info($"basalt is loaded and ready on port {basalt.Port}");
                return;
            }
            if (waited >= timeout)
            {
                log.Error($"basalt did not report loaded within {timeout} seconds");
                throw new TimeoutException($"basalt did not become ready within {timeout} seconds");
            }
            await Task.Delay(TimeSpan.FromSeconds(poll), ct).ConfigureAwait(false);
            waited += poll;
            log.Debug($"basalt is still loading {waited}s of {timeout}s");
        }
    }

    private static async Task<BasaltState> ProbeAsync(int port, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage resp = await Http.GetAsync($"http://127.0.0.1:{port}/health", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return BasaltState.Loading;
            }
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return IsLoaded(body) ? BasaltState.Ready : BasaltState.Loading;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return BasaltState.NotRunning;
        }
    }

    // Read the loaded field from the health json
    private static bool IsLoaded(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("loaded", out JsonElement el))
            {
                if (el.ValueKind == JsonValueKind.True)
                {
                    return true;
                }
                if (el.ValueKind == JsonValueKind.String)
                {
                    return string.Equals(el.GetString(), "true", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch
        {
        }
        return false;
    }
}
