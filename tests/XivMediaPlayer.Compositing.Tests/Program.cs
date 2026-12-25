// Headless reproduction/verification for the Discord CDN image texture issue.
//
// The plugin loads banner/branding images from URLs that can expire (Discord
// attachment links carry short-lived tokens). When the CDN answers 404/403 the
// texture cache used to surface a raw HttpRequestException warning and silently
// re-fetch the dead URL every 30 seconds for the lifetime of the client, while
// the image rendered blank.
//
// These scenarios exercise the real ImageTextureCache source (compiled into this
// assembly) against a loopback HTTP server that mimics the CDN behaviour.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace XivMediaPlayer.Compositing.Tests
{
    internal static class Program
    {
        private static async Task<int> Main()
        {
            // The retry-window scenario is slow; run everything concurrently.
            ScenarioOutcome[] results = await Task.WhenAll(
                RunAsync("discord-404-serves-placeholder", Discord404ServesPlaceholder),
                RunAsync("no-retry-storm-after-permanent-failure", NoRetryStormAfterPermanentFailure),
                RunAsync("invalidate-re-enables-failed-url", InvalidateReEnablesFailedUrl),
                RunAsync("transient-503-still-retries", Transient503StillRetries),
                RunAsync("expired-discord-attachment-detection", () => Task.FromResult(ExpiredDiscordAttachmentDetection())),
                RunAsync("expired-discord-link-never-fetched", ExpiredDiscordLinkNeverFetched));

            int failed = 0;
            Console.WriteLine();
            foreach (ScenarioOutcome result in results)
            {
                Console.WriteLine($"[{(result.Passed ? "PASS" : "FAIL")}] {result.Name}");
                if (!string.IsNullOrEmpty(result.Detail))
                {
                    Console.WriteLine($"       {result.Detail.Replace("\n", "\n       ")}");
                }

                if (!result.Passed)
                {
                    failed++;
                }
            }

            Console.WriteLine();
            Console.WriteLine(failed == 0
                ? "All image texture cache scenarios passed."
                : $"{failed} scenario(s) failed.");
            return failed == 0 ? 0 : 1;
        }

        /// <summary>
        /// A 404 from the CDN (expired attachment link) must not leave the image
        /// blank with raw exception spam: one concise warning, a placeholder
        /// texture, and a single request.
        /// </summary>
        private static async Task<ScenarioOutcome> Discord404ServesPlaceholder()
        {
            using var server = new TestHttpServer();
            server.SetResponder(_ => new TestResponse(404, "text/plain", Encoding.UTF8.GetBytes("Not Found")));

            var log = new RecordingPluginLog();
            using var cache = new ImageTextureCache(new FakeTextureProvider(), log, () => "ffmpeg.exe", Path.GetTempPath());

            string url = $"{server.BaseUrl}/attachments/123456789/987654321/photo.png?ex=5f000000&is=5f000000&hm=deadbeefdeadbeef";

            // The draw path calls RequestLoad once per frame until a texture shows up.
            cache.RequestLoad(url);
            await WaitForAsync(() => log.CountWarningsContaining("photo.png") > 0, TimeSpan.FromSeconds(10));

            var failures = new List<string>();

            int warnings = log.CountWarningsContaining("photo.png");
            if (warnings != 1)
            {
                failures.Add($"expected exactly 1 warning for the dead url, got {warnings}.");
            }

            if (server.RequestCount != 1)
            {
                failures.Add($"expected 1 request to the server, got {server.RequestCount}.");
            }

            // The placeholder is cached right after the warning is logged; allow for that ordering.
            await WaitForAsync(
                () => cache.TryGetTexture(url, out _, out int placeholderWidth, out int placeholderHeight) && placeholderWidth > 0 && placeholderHeight > 0,
                TimeSpan.FromSeconds(5));

            if (!cache.TryGetTexture(url, out IntPtr srv, out int width, out int height) || srv == IntPtr.Zero || width <= 0 || height <= 0)
            {
                failures.Add("no texture available for the failed url - the image would render blank.");
            }

            return new ScenarioOutcome(
                "discord-404-serves-placeholder",
                failures.Count == 0,
                failures.Count == 0
                    ? $"placeholder served ({width}x{height}), 1 warning, 1 request."
                    : string.Join("\n", failures) + "\nObserved log:\n" + log.Dump());
        }

        /// <summary>
        /// A permanently dead url must not be refetched (and re-warned) every
        /// 30 seconds forever. After the failed-retry window passes, the draw
        /// path keeps calling RequestLoad every frame; none of it may reach the
        /// server again.
        /// </summary>
        private static async Task<ScenarioOutcome> NoRetryStormAfterPermanentFailure()
        {
            using var server = new TestHttpServer();
            server.SetResponder(_ => new TestResponse(404, "text/plain", Array.Empty<byte>()));

            var log = new RecordingPluginLog();
            using var cache = new ImageTextureCache(new FakeTextureProvider(), log, () => "ffmpeg.exe", Path.GetTempPath());

            string url = $"{server.BaseUrl}/attachments/1/2/dead.png?ex=5f000000&is=5f000000&hm=deadbeef";
            cache.RequestLoad(url);
            await WaitForAsync(() => log.CountWarningsContaining("dead.png") > 0, TimeSpan.FromSeconds(10));

            int requestsAfterFirstFailure = server.RequestCount;
            int warningsAfterFirstFailure = log.CountWarningsContaining("dead.png");

            // Wait past the 30s failed-retry window, like a long-lived client would.
            await Task.Delay(TimeSpan.FromSeconds(32));

            // Simulate the draw path hammering RequestLoad every frame.
            for (int i = 0; i < 5; i++)
            {
                cache.RequestLoad(url);
            }

            await Task.Delay(TimeSpan.FromSeconds(3));

            var failures = new List<string>();
            int requests = server.RequestCount;
            int warnings = log.CountWarningsContaining("dead.png");

            if (requests != requestsAfterFirstFailure)
            {
                failures.Add($"dead url was refetched after the retry window: {requests} total requests, expected {requestsAfterFirstFailure}.");
            }

            if (warnings != warningsAfterFirstFailure)
            {
                failures.Add($"warning spam: {warnings} warnings for the dead url, expected {warningsAfterFirstFailure}.");
            }

            return new ScenarioOutcome(
                "no-retry-storm-after-permanent-failure",
                failures.Count == 0,
                failures.Count == 0
                    ? $"still {requests} request(s) and {warnings} warning(s) after the retry window."
                    : string.Join("\n", failures) + "\nObserved log:\n" + log.Dump());
        }

        /// <summary>
        /// Invalidating a permanently failed url (e.g. the user pastes a fresh
        /// link or re-applies the placement) must allow the image to load again.
        /// </summary>
        private static async Task<ScenarioOutcome> InvalidateReEnablesFailedUrl()
        {
            using var server = new TestHttpServer();
            server.SetResponder(_ => new TestResponse(404, "text/plain", Array.Empty<byte>()));

            var log = new RecordingPluginLog();
            using var cache = new ImageTextureCache(new FakeTextureProvider(), log, () => "ffmpeg.exe", Path.GetTempPath());

            string url = $"{server.BaseUrl}/attachments/1/2/recover.png?ex=5f000000&is=5f000000&hm=deadbeef";
            cache.RequestLoad(url);
            await WaitForAsync(() => log.CountWarningsContaining("recover.png") > 0, TimeSpan.FromSeconds(10));

            // The link gets refreshed / the server starts serving the real image.
            server.SetResponder(_ => new TestResponse(200, "image/png", OnePixelPng));

            cache.Invalidate(url);
            cache.RequestLoad(url);
            await WaitForAsync(
                () => cache.TryGetTexture(url, out _, out int width, out int height) && width == 1 && height == 1,
                TimeSpan.FromSeconds(10));

            var failures = new List<string>();

            if (!cache.TryGetTexture(url, out IntPtr srv, out int width2, out int height2) || srv == IntPtr.Zero || width2 != 1 || height2 != 1)
            {
                failures.Add("url did not recover to the real image after Invalidate.");
            }

            if (server.RequestCount != 2)
            {
                failures.Add($"expected 2 requests (original + recovery), got {server.RequestCount}.");
            }

            return new ScenarioOutcome(
                "invalidate-re-enables-failed-url",
                failures.Count == 0,
                failures.Count == 0
                    ? "recovered to the real 1x1 image after Invalidate; 2 requests total."
                    : string.Join("\n", failures) + "\nObserved log:\n" + log.Dump());
        }

        /// <summary>
        /// Transient server errors (5xx) keep the existing behaviour: a warning
        /// is surfaced and the url stays retryable - no placeholder is cached,
        /// because the image may still load on a later attempt.
        /// </summary>
        private static async Task<ScenarioOutcome> Transient503StillRetries()
        {
            using var server = new TestHttpServer();
            server.SetResponder(_ => new TestResponse(503, "text/plain", Array.Empty<byte>()));

            var log = new RecordingPluginLog();
            using var cache = new ImageTextureCache(new FakeTextureProvider(), log, () => "ffmpeg.exe", Path.GetTempPath());

            string url = $"{server.BaseUrl}/flaky-banner.png";
            cache.RequestLoad(url);
            await WaitForAsync(() => log.Records.Any(r => r.Level == "Warning" && r.Message.Contains("flaky-banner.png")), TimeSpan.FromSeconds(10));

            var failures = new List<string>();

            if (!log.Records.Any(r => r.Level == "Warning" && r.Message.Contains("flaky-banner.png")))
            {
                failures.Add("transient failure should still surface a warning.");
            }

            if (cache.TryGetTexture(url, out _, out _, out _, 0f))
            {
                failures.Add("transient failure should not cache a placeholder; the image may still load on retry.");
            }

            if (server.RequestCount != 1)
            {
                failures.Add($"expected 1 request, got {server.RequestCount}.");
            }

            return new ScenarioOutcome(
                "transient-503-still-retries",
                failures.Count == 0,
                failures.Count == 0
                    ? "warning surfaced, no placeholder cached, retryable."
                    : string.Join("\n", failures) + "\nObserved log:\n" + log.Dump());
        }

        /// <summary>
        /// Discord attachment links carry an 'ex' expiry (hex Unix timestamp).
        /// Known-expired links must be recognised locally; other hosts, future
        /// expiries, missing or garbage parameters must not be skipped.
        /// </summary>
        private static ScenarioOutcome ExpiredDiscordAttachmentDetection()
        {
            var now = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
            var failures = new List<string>();

            // 0x5f000000 = 2020-07-04 and 0x65700000 = 2023-12-06: both in the past.
            if (!ImageUrlUtility.IsExpiredDiscordAttachment("https://cdn.discordapp.com/attachments/1/2/f.png?ex=5f000000&is=5f000000&hm=abc", now))
            {
                failures.Add("an expired ex on cdn.discordapp.com was not detected.");
            }

            if (!ImageUrlUtility.IsExpiredDiscordAttachment("https://media.discordapp.net/attachments/1/2/f.png?ex=65700000&is=1&hm=abc", now))
            {
                failures.Add("an expired ex on media.discordapp.net was not detected.");
            }

            // 0x99999999 = 2051: still valid.
            if (ImageUrlUtility.IsExpiredDiscordAttachment("https://cdn.discordapp.com/attachments/1/2/f.png?ex=99999999&is=1&hm=abc", now))
            {
                failures.Add("a future ex was treated as expired.");
            }

            // Non-Discord hosts must never be skipped, even with an ex parameter.
            if (ImageUrlUtility.IsExpiredDiscordAttachment("https://example.com/f.png?ex=5f000000&hm=abc", now))
            {
                failures.Add("a non-Discord host was treated as an expired Discord attachment.");
            }

            // Missing or garbage ex: unknown, must not skip the fetch.
            if (ImageUrlUtility.IsExpiredDiscordAttachment("https://cdn.discordapp.com/attachments/1/2/f.png", now))
            {
                failures.Add("a missing ex was treated as expired.");
            }

            if (ImageUrlUtility.IsExpiredDiscordAttachment("https://cdn.discordapp.com/attachments/1/2/f.png?ex=zzzz&hm=abc", now))
            {
                failures.Add("an unparseable ex was treated as expired.");
            }

            return new ScenarioOutcome(
                "expired-discord-attachment-detection",
                failures.Count == 0,
                failures.Count == 0
                    ? "hex ex parsed; host-gated; future/missing/garbage ex handled."
                    : string.Join("\n", failures));
        }

        /// <summary>
        /// A Discord attachment link whose 'ex' expiry has passed must be
        /// recognised locally: the warning must explain the expiry (proving no
        /// CDN request was made) and the placeholder must be served.
        /// </summary>
        private static async Task<ScenarioOutcome> ExpiredDiscordLinkNeverFetched()
        {
            var log = new RecordingPluginLog();
            using var cache = new ImageTextureCache(new FakeTextureProvider(), log, () => "ffmpeg.exe", Path.GetTempPath());

            // 0x5f000000 = 2020-07-04: long expired. The host is real, but the
            // expiry check must short-circuit before any network access.
            string url = "https://cdn.discordapp.com/attachments/123/456/expired.png?ex=5f000000&is=5f000000&hm=deadbeef";
            cache.RequestLoad(url);
            await WaitForAsync(() => log.CountWarningsContaining("expired.png") > 0, TimeSpan.FromSeconds(10));

            var failures = new List<string>();

            int warnings = log.CountWarningsContaining("expired.png");
            if (warnings != 1)
            {
                failures.Add($"expected exactly 1 warning, got {warnings}.");
            }

            if (!log.Records.Any(r => r.Level == "Warning" && r.Message.Contains("Discord attachment link has expired", StringComparison.Ordinal)))
            {
                failures.Add("the warning should explain that the Discord link has expired (proving the local check fired instead of a CDN request).");
            }

            if (!cache.TryGetTexture(url, out IntPtr srv, out int width, out int height) || srv == IntPtr.Zero || width <= 0 || height <= 0)
            {
                failures.Add("no placeholder texture for the expired link.");
            }

            // Hammer RequestLoad like the draw path does; nothing new may happen.
            for (int i = 0; i < 5; i++)
            {
                cache.RequestLoad(url);
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
            if (log.CountWarningsContaining("expired.png") != 1)
            {
                failures.Add("the expired link was processed again on subsequent frames.");
            }

            return new ScenarioOutcome(
                "expired-discord-link-never-fetched",
                failures.Count == 0,
                failures.Count == 0
                    ? "expired link recognised locally: 1 warning, placeholder served, no refetches."
                    : string.Join("\n", failures) + "\nObserved log:\n" + log.Dump());
        }

        private static async Task<ScenarioOutcome> RunAsync(string name, Func<Task<ScenarioOutcome>> run)
        {
            try
            {
                return await run();
            }
            catch (Exception ex)
            {
                return new ScenarioOutcome(name, false, $"scenario threw:\n{ex}");
            }
        }

        private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < timeout)
            {
                if (condition())
                {
                    return true;
                }

                await Task.Delay(50);
            }

            return condition();
        }

        // 1x1 PNG, used as a real image payload for the recovery scenario.
        private static readonly byte[] OnePixelPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

        private readonly record struct ScenarioOutcome(string Name, bool Passed, string Detail);

        private sealed class RecordingPluginLog : Dalamud.Plugin.Services.IPluginLog
        {
            private readonly object _lock = new();
            private readonly List<LogRecord> _records = new();

            internal IReadOnlyList<LogRecord> Records
            {
                get { lock (_lock) return _records.ToArray(); }
            }

            public int CountWarningsContaining(string fragment) =>
                Records.Count(r => r.Level == "Warning" && r.Message.Contains(fragment, StringComparison.Ordinal));

            public string Dump() =>
                Records.Count == 0
                    ? "(no log records)"
                    : string.Join("\n", Records.Select(r => $"  {r.Level}: {r.Message}"));

            public void Debug(string message) => Add("Debug", message, null);

            public void Debug(Exception exception, string message) => Add("Debug", message, exception);

            public void Info(string message) => Add("Info", message, null);

            public void Info(Exception exception, string message) => Add("Info", message, exception);

            public void Warning(string message) => Add("Warning", message, null);

            public void Warning(Exception exception, string message) => Add("Warning", message, exception);

            public void Error(string message) => Add("Error", message, null);

            public void Error(Exception exception, string message) => Add("Error", message, exception);

            private void Add(string level, string message, Exception? exception)
            {
                lock (_lock)
                {
                    _records.Add(new LogRecord(level, message, exception));
                }
            }

            internal readonly record struct LogRecord(string Level, string Message, Exception? Exception);
        }

        private sealed class FakeTextureProvider : Dalamud.Plugin.Services.ITextureProvider
        {
            private readonly object _lock = new();
            private readonly List<FakeTexture> _created = new();

            public IReadOnlyList<FakeTexture> Created
            {
                get { lock (_lock) return _created.ToArray(); }
            }

            public Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap? CreateFromRaw(
                Dalamud.Interface.Textures.RawImageSpecification specification,
                byte[] rawData)
            {
                var texture = new FakeTexture(specification.Width, specification.Height, rawData);
                lock (_lock)
                {
                    _created.Add(texture);
                }

                return texture;
            }
        }

        private sealed class FakeTexture : Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap
        {
            private static int s_nextHandle;

            private readonly nint _handle;

            public FakeTexture(int width, int height, byte[] rawData)
            {
                Width = width;
                Height = height;
                RawData = rawData;
                _handle = (nint)System.Threading.Interlocked.Increment(ref s_nextHandle) * 0x1000;
            }

            public int Width { get; }

            public int Height { get; }

            public byte[] RawData { get; }

            public bool IsDisposed { get; private set; }

            public Dalamud.Bindings.ImGui.ImTextureID Handle => new(_handle);

            public void Dispose() => IsDisposed = true;
        }
    }
}