using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace XivMediaPlayer.Harness.Reviewer;

public sealed class AgentRunOptions
{
    public required string Title { get; init; }
    public required string Prompt { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? Model { get; init; }
    public string? Agent { get; init; }
    public bool AutoApprove { get; init; } = true;
    public bool ArchiveSession { get; init; } = true;
    public bool JsonFormat { get; init; } = true;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>File attached to the message via --file (for large digests).</summary>
    public string? AttachFile { get; init; }
}

public sealed class AgentRunResult
{
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    /// <summary>Concatenated assistant text output.</summary>
    public string Text { get; init; } = string.Empty;
    /// <summary>Raw stdout (NDJSON when --format json).</summary>
    public string RawOutput { get; init; } = string.Empty;
    public string? SessionId { get; init; }
    public string StdErr { get; init; } = string.Empty;
    public TimeSpan Elapsed { get; init; }
    public bool TimedOut { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Runs the opencode CLI non-interactively (`opencode run`) and parses its NDJSON event stream.
/// </summary>
public sealed class OpencodeClient
{
    private readonly HarnessConfig _config;
    private readonly HarnessLogger _log;

    public OpencodeClient(HarnessConfig config, HarnessLogger log)
    {
        _config = config;
        _log = log;
    }

    public async Task<AgentRunResult> RunAsync(AgentRunOptions options, CancellationToken ct = default)
    {
        var opencode = _config.Opencode;
        var psi = new ProcessStartInfo
        {
            FileName = opencode.Binary,
            WorkingDirectory = options.WorkingDirectory ?? _config.RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        psi.ArgumentList.Add("run");
        if (opencode.AutoApprove || options.AutoApprove)
        {
            psi.ArgumentList.Add("--auto");
        }

        if (options.JsonFormat)
        {
            psi.ArgumentList.Add("--format");
            psi.ArgumentList.Add("json");
        }

        if (options.ArchiveSession && opencode.ArchiveSessions)
        {
            psi.ArgumentList.Add("--archived");
        }

        psi.ArgumentList.Add("--title");
        psi.ArgumentList.Add(options.Title);

        if (!string.IsNullOrWhiteSpace(options.Model) || !string.IsNullOrWhiteSpace(opencode.Model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(!string.IsNullOrWhiteSpace(options.Model) ? options.Model! : opencode.Model!);
        }

        if (!string.IsNullOrWhiteSpace(opencode.Agent))
        {
            psi.ArgumentList.Add("--agent");
            psi.ArgumentList.Add(opencode.Agent);
        }

        if (!string.IsNullOrWhiteSpace(options.AttachFile) && File.Exists(options.AttachFile))
        {
            psi.ArgumentList.Add("--file");
            psi.ArgumentList.Add(options.AttachFile!);
        }

        psi.ArgumentList.Add(options.Prompt);

        _log.Debug($"opencode run: {string.Join(' ', psi.ArgumentList.Select((a, i) => i == 0 ? a : QuoteIfNeeded(a)))} (cwd: {psi.WorkingDirectory})");

        var stopwatch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new AgentRunResult
            {
                Success = false,
                ErrorMessage = $"Failed to start '{opencode.Binary}': {ex.Message}. Is opencode installed and on PATH?",
                Elapsed = stopwatch.Elapsed,
            };
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(options.Timeout);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var texts = new List<string>();
        string? sessionId = null;

        Task stdoutTask = Task.Run(async () =>
        {
            StreamReader reader = process.StandardOutput;
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                stdout.AppendLine(line);
                ParseEventLine(line, texts, ref sessionId);
            }
        });

        Task stderrTask = Task.Run(async () =>
        {
            StreamReader reader = process.StandardError;
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                stderr.AppendLine(line);
            }
        });

        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try
            {
                process.Kill(true);
            }
            catch
            {
                // Process may have already exited.
            }
        }

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Streams may not drain cleanly after a kill; keep what we have.
        }

        stopwatch.Stop();

        if (timedOut)
        {
            _log.Warning($"opencode run '{options.Title}' timed out after {options.Timeout}.");
        }

        return new AgentRunResult
        {
            Success = !timedOut && process.ExitCode == 0,
            ExitCode = timedOut ? -1 : process.ExitCode,
            Text = texts.Count > 0 ? string.Join(Environment.NewLine, texts) : stdout.ToString(),
            RawOutput = stdout.ToString(),
            SessionId = sessionId,
            StdErr = stderr.ToString(),
            Elapsed = stopwatch.Elapsed,
            TimedOut = timedOut,
        };
    }

    private static void ParseEventLine(string line, List<string> texts, ref string? sessionId)
    {
        if (line.Length == 0 || line[0] != '{')
        {
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("sessionID", out JsonElement sid) && sid.ValueKind == JsonValueKind.String)
            {
                sessionId ??= sid.GetString();
            }

            if (root.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String
                && type.GetString() == "text")
            {
                if (root.TryGetProperty("part", out JsonElement part) && part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
                {
                    string? value = text.GetString();
                    if (!string.IsNullOrEmpty(value))
                    {
                        texts.Add(value);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON lines on stdout are ignored.
        }
    }

    private static string QuoteIfNeeded(string arg)
        => arg.Contains(' ') ? $"\"{arg}\"" : arg;
}
